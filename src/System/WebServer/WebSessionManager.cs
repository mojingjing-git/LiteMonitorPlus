using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LiteMonitor.WebServer;

namespace LiteMonitor.src.WebServer
{
    /// <summary>
    /// Web 有效数据需求的一次性快照（同一把锁内读取，保证连接数与租期状态不撕裂）。
    /// </summary>
    public readonly struct WebDemandSnapshot
    {
        public int AuthenticatedConnections { get; }
        public bool HasHttpLease { get; }

        public WebDemandSnapshot(int authenticatedConnections, bool hasHttpLease)
        {
            AuthenticatedConnections = authenticatedConnections;
            HasHttpLease = hasHttpLease;
        }

        public bool HasAnyDemand => AuthenticatedConnections > 0 || HasHttpLease;
    }

    /// <summary>
    /// Web 有效数据需求状态（线程安全，单调时钟驱动）。
    /// </summary>
    public sealed class WebDemandState
    {
        public static readonly TimeSpan DefaultHttpLease = TimeSpan.FromSeconds(2);

        private readonly object _gate = new();
        private readonly TimeProvider _time;
        private readonly long _httpLeaseTicks;

        private int _authenticatedConnections;
        private long _httpLeaseExpiry;

        public WebDemandState(TimeProvider? timeProvider = null, TimeSpan? httpLease = null)
        {
            _time = timeProvider ?? TimeProvider.System;
            TimeSpan lease = httpLease ?? DefaultHttpLease;
            if (lease < TimeSpan.Zero) lease = TimeSpan.Zero;
            long ticks = (long)Math.Round(_time.TimestampFrequency * lease.TotalSeconds);
            _httpLeaseTicks = ticks > 0 ? ticks : 0;
        }

        public int AuthenticatedConnectionCount { get { lock (_gate) return _authenticatedConnections; } }
        public bool HasHttpLease { get { lock (_gate) return LeaseValidLocked(); } }
        public bool HasAnyDemand { get { lock (_gate) return _authenticatedConnections > 0 || LeaseValidLocked(); } }

        public WebDemandSnapshot GetSnapshot()
        {
            lock (_gate)
            {
                bool lease = LeaseValidLocked();
                return new WebDemandSnapshot(_authenticatedConnections, lease);
            }
        }

        public void AddAuthenticatedConnection() { lock (_gate) _authenticatedConnections++; }

        public void RemoveAuthenticatedConnection()
        {
            lock (_gate)
            {
                if (_authenticatedConnections > 0) _authenticatedConnections--;
            }
        }

        public void GrantHttpLease()
        {
            if (_httpLeaseTicks <= 0) return;
            lock (_gate) _httpLeaseExpiry = _time.GetTimestamp() + _httpLeaseTicks;
        }

        public void Clear()
        {
            lock (_gate)
            {
                _authenticatedConnections = 0;
                _httpLeaseExpiry = 0;
            }
        }

        private bool LeaseValidLocked()
        {
            long expiry = _httpLeaseExpiry;
            if (expiry == 0) return false;
            if (_time.GetTimestamp() < expiry) return true;
            _httpLeaseExpiry = 0;
            return false;
        }
    }

    public delegate Task<bool> WebSamplingRequester(CancellationToken cancellationToken);

    /// <summary>
    /// Web 需求同步器：把聚合后的 Web 数据需求同步到采集层。
    /// </summary>
    public sealed class WebDemandSynchronizer
    {
        public static readonly TimeSpan DefaultMonitorInterval = TimeSpan.FromMilliseconds(200);

        private readonly Func<bool> _demandProvider;
        private readonly Func<bool, bool> _applyDemand;
        private readonly Func<object?>? _targetProvider;
        private readonly object _gate = new();

        private bool _hasApplied;
        private bool _appliedValue;
        private object? _appliedTarget;
        private bool _running;
        private CancellationTokenSource? _monitorCts;

        public WebDemandSynchronizer(
            Func<bool> demandProvider,
            Func<bool, bool> applyDemand,
            Func<object?>? targetProvider = null)
        {
            _demandProvider = demandProvider ?? throw new ArgumentNullException(nameof(demandProvider));
            _applyDemand = applyDemand ?? throw new ArgumentNullException(nameof(applyDemand));
            _targetProvider = targetProvider;
        }

        public bool CurrentDemand => _demandProvider();
        public bool AppliedValue { get { lock (_gate) return _appliedValue; } }
        public bool HasApplied { get { lock (_gate) return _hasApplied; } }

        public bool SyncNow()
        {
            lock (_gate)
            {
                bool demand = _demandProvider();
                object? target = _targetProvider?.Invoke();
                if (_hasApplied && _appliedValue == demand && ReferenceEquals(_appliedTarget, target))
                {
                    return demand;
                }

                bool applied = false;
                try { applied = _applyDemand(demand); }
                catch (Exception ex) { Debug.WriteLine("Web 需求同步失败: " + ex.Message); }

                if (applied)
                {
                    _appliedValue = demand;
                    _appliedTarget = target;
                    _hasApplied = true;
                }
                return demand;
            }
        }

        public void Start(TimeSpan? interval = null)
        {
            TimeSpan period = interval ?? DefaultMonitorInterval;
            if (period <= TimeSpan.Zero) period = DefaultMonitorInterval;

            lock (_gate)
            {
                if (_running) return;
                _running = true;
            }

            var cts = new CancellationTokenSource();
            var old = Interlocked.Exchange(ref _monitorCts, cts);
            try { old?.Cancel(); } catch { }
            try { old?.Dispose(); } catch { }

            var token = cts.Token;
            _ = Task.Run(() => MonitorLoopAsync(period, token));
        }

        public void Stop()
        {
            lock (_gate) { _running = false; }
            var cts = Interlocked.Exchange(ref _monitorCts, null);
            try { cts?.Cancel(); } catch { }
        }

        private async Task MonitorLoopAsync(TimeSpan interval, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    SyncNow();
                    await Task.Delay(interval, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Debug.WriteLine("Web 需求监视循环异常: " + ex.Message); }
        }
    }

    /// <summary>
    /// Web 会话与实时推送门面：编排连接生命周期、共享采样广播、会话状态及模块化 HTTP/WS 路由。
    /// </summary>
    public class WebSessionManager
    {
        private readonly ConcurrentDictionary<TcpClient, WsClientBinding> _wsClients = new();
        private readonly Action<Utf8JsonWriter> _dataProvider;
        private readonly Func<Utf8JsonWriter, CancellationToken, Task>? _asyncDataProvider;
        private readonly WebSamplingRequester? _samplingRequester;
        private readonly WebDemandState _demand;
        private readonly TimeProvider _time;
        private readonly object _clientsGate = new();

        private readonly WebAuthSessionStore _authStore;
        private readonly WebRequestAuthorityResolver _authorityResolver = new();
        private readonly WebStaticAssetHandler _staticAssets = new();
        private readonly WebApiRouter _apiRouter;

        private volatile bool _isRunning;
        private int _generation;
        private CancellationTokenSource? _broadcastCts;
        private CancellationTokenSource? _lifetimeCts;
        private CancellationToken _lifetimeToken = CancellationToken.None;

        public static readonly TimeSpan SamplingWaitTimeout = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan DefaultHeaderReadTimeout = TimeSpan.FromSeconds(5);

        internal int? ListenPort { get; set; }
        internal TimeSpan HeaderReadTimeout { get; set; } = DefaultHeaderReadTimeout;
        internal IWebRemoteControlHost? RemoteControlHost { get; set; }

        internal static readonly TimeSpan SessionAbsoluteTtl = TimeSpan.FromMinutes(30);
        internal static readonly TimeSpan SessionIdleTtl = TimeSpan.FromMinutes(2);
        internal static readonly TimeSpan TicketTtl = TimeSpan.FromSeconds(30);
        internal const string SessionCookieName = WebHttpCodec.SessionCookieName;
        internal const string CsrfHeaderName = WebAuthSessionStore.CsrfHeaderName;
        internal const string CsrfMessage = WebAuthSessionStore.CsrfMessage;
        internal const int MaxRequestBodyBytes = WebHttpCodec.MaxRequestBodyBytes;

        private static readonly Action<Utf8JsonWriter> NoSnapshotProvider = _ => { };

        public WebSessionManager(Action<Utf8JsonWriter> dataProvider, WebDemandState? demandState = null, TimeProvider? timeProvider = null)
            : this(dataProvider, null, demandState, timeProvider, null)
        {
        }

        public WebSessionManager(
            Func<Utf8JsonWriter, CancellationToken, Task> asyncDataProvider,
            WebDemandState? demandState = null,
            TimeProvider? timeProvider = null,
            WebSamplingRequester? samplingRequester = null)
            : this(null, asyncDataProvider, demandState, timeProvider, samplingRequester)
        {
        }

        private WebSessionManager(
            Action<Utf8JsonWriter>? dataProvider,
            Func<Utf8JsonWriter, CancellationToken, Task>? asyncDataProvider,
            WebDemandState? demandState,
            TimeProvider? timeProvider,
            WebSamplingRequester? samplingRequester)
        {
            if (dataProvider == null && asyncDataProvider == null)
                throw new ArgumentException("必须提供快照序列化回调（同步或可等待形态任选其一）。", nameof(dataProvider));

            _dataProvider = dataProvider ?? NoSnapshotProvider;
            _asyncDataProvider = asyncDataProvider;
            _samplingRequester = samplingRequester;
            _time = timeProvider ?? TimeProvider.System;
            _demand = demandState ?? new WebDemandState(timeProvider);
            _authStore = new WebAuthSessionStore(_time, SessionAbsoluteTtl, SessionIdleTtl, TicketTtl);
            _apiRouter = new WebApiRouter(_authStore, _authorityResolver, _staticAssets);
        }

        public WebDemandState Demand => _demand;
        public int AuthenticatedConnectionCount => _demand.AuthenticatedConnectionCount;
        public bool HasHttpLease => _demand.HasHttpLease;
        public bool HasWebDataDemand => _demand.HasAnyDemand;
        public WebDemandSnapshot GetDemandSnapshot() => _demand.GetSnapshot();
        public Action? DemandChanged { get; set; }
        public int Generation => Volatile.Read(ref _generation);

        internal Action? HttpLeaseCheckTestHook { get; set; }
        internal Action? HttpLeaseGrantTestHook { get; set; }
        internal Func<bool>? RemoteControlEnabledOverride { get; set; }

        internal static string ComputeCsrfToken(string sessionId) => WebAuthSessionStore.ComputeCsrfToken(sessionId);

        // 保留既有静态私有接缝供反射测试验证状态码短语映射
        private static string GetReasonPhrase(int code) => WebHttpCodec.GetReasonPhrase(code);

        public void Start()
        {
            if (_isRunning) return;

            int generation;
            lock (_clientsGate)
            {
                if (_isRunning) return;
                _isRunning = true;
                generation = Interlocked.Increment(ref _generation);
            }

            var cts = new CancellationTokenSource();
            var old = Interlocked.Exchange(ref _broadcastCts, cts);
            try { old?.Dispose(); } catch { }

            var lifetime = new CancellationTokenSource();
            var oldLifetime = Interlocked.Exchange(ref _lifetimeCts, lifetime);
            try { oldLifetime?.Cancel(); } catch { }
            _lifetimeToken = lifetime.Token;

            var token = cts.Token;
            Task.Run(() => BroadcastLoop(generation, token));
        }

        public void Stop()
        {
            try { _lifetimeCts?.Cancel(); } catch { }
            _lifetimeToken = CancellationToken.None;

            lock (_clientsGate)
            {
                _isRunning = false;
                Interlocked.Increment(ref _generation);
                foreach (var client in _wsClients.Keys) { try { client.Close(); } catch { } }
                _wsClients.Clear();
                _demand.Clear();
            }

            _authStore.ClearAll();
            try { _broadcastCts?.Cancel(); } catch { }
            NotifyDemandChanged();
        }

        public async Task HandleClientAsync(TcpClient client)
        {
            int connectionGeneration = Volatile.Read(ref _generation);
            IPAddress? peerAddress = null;
            try { peerAddress = (client.Client.RemoteEndPoint as IPEndPoint)?.Address; }
            catch { peerAddress = null; }

            CancellationToken lifetimeToken = _lifetimeToken;
            byte[]? buffer = null;
            try
            {
                var stream = client.GetStream();
                stream.WriteTimeout = WebHttpCodec.StreamWriteTimeoutMs;
                buffer = ArrayPool<byte>.Shared.Rent(8192);

                int bytesRead;
                int headerEnd;
                using (var headerReadCts = new CancellationTokenSource(HeaderReadTimeout))
                {
                    (bytesRead, headerEnd) = await WebHttpCodec.ReadHeaderAsync(stream, buffer, headerReadCts.Token).ConfigureAwait(false);
                }

                if (bytesRead == 0) { client.Close(); return; }

                int headerLength = headerEnd > 0 ? headerEnd : bytesRead;
                string requestStr = Encoding.UTF8.GetString(buffer, 0, headerLength);
                byte[] leftoverBody = headerEnd > 0 && bytesRead > headerEnd
                    ? WebHttpCodec.SliceOf(buffer, headerEnd, bytesRead - headerEnd)
                    : Array.Empty<byte>();

                HttpRequestInfo info = WebHttpCodec.ParseRequest(requestStr);
                UpgradeDecision decision = WebSocketTransport.ClassifyUpgrade(info, out int upgradeStatus, out string upgradeReason);

                if (decision == UpgradeDecision.Handshake)
                {
                    var (handshakeOk, wsSessionId) = await WebSocketTransport.HandshakeAsync(
                        stream, info, peerAddress, _authorityResolver, _authStore, ListenPort, lifetimeToken).ConfigureAwait(false);
                    if (handshakeOk)
                    {
                        AddClientWithSession(client, connectionGeneration, wsSessionId);
                        await ReceiveLoop(client).ConfigureAwait(false);
                    }
                    else
                    {
                        try { client.Close(); }
                        catch (Exception ex) { Debug.WriteLine("关闭被拒绝的 WebSocket 连接失败: " + ex.Message); }
                    }
                }
                else if (decision == UpgradeDecision.Reject)
                {
                    await WebHttpCodec.SendErrorResponseAsync(
                        stream, upgradeStatus, upgradeReason, info, _authorityResolver.BuildAccessPolicy(ListenPort), lifetimeToken).ConfigureAwait(false);
                    try { client.Close(); }
                    catch (Exception ex) { Debug.WriteLine("关闭被拒绝的升级请求失败: " + ex.Message); }
                }
                else
                {
                    await _apiRouter.RouteHttpRequestAsync(
                        stream,
                        info,
                        leftoverBody,
                        connectionGeneration,
                        peerAddress,
                        ListenPort,
                        HeaderReadTimeout,
                        CreateSessionCore,
                        TryGetSessionCore,
                        RevokeSessionCore,
                        ProduceHttpSnapshotAsync,
                        RemoteControlHost,
                        RemoteControlEnabledOverride,
                        lifetimeToken).ConfigureAwait(false);
                    client.Close();
                }
            }
            catch (OperationCanceledException)
            {
                RemoveClient(client);
                try { client.Close(); } catch { }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Client Error: {ex.Message}");
                RemoveClient(client);
                try { client.Close(); } catch { }
            }
            finally
            {
                if (buffer != null) ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private WebSessionRecord CreateSessionCore(string passwordFingerprint)
        {
            WebSessionRecord record = _authStore.CreateSession(passwordFingerprint, _authorityResolver.CurrentPolicyGeneration, out List<string> pruned);
            foreach (string id in pruned) CloseSessionWebSockets(id);
            return record;
        }

        private (bool Valid, WebSessionRecord? Session) TryGetSessionCore(string sessionId, string passwordFingerprint)
        {
            bool ok = _authStore.TryGetSession(
                sessionId,
                passwordFingerprint,
                _authorityResolver.CurrentPolicyGeneration,
                out WebSessionRecord record,
                out bool revokeAll,
                out bool sessionGone);

            if (revokeAll)
            {
                RevokeAllAuthState();
                return (false, null);
            }
            if (sessionGone) CloseSessionWebSockets(sessionId);
            return ok ? (true, record) : (false, null);
        }

        private void RevokeSessionCore(string sessionId)
        {
            _authStore.RevokeSession(sessionId);
            CloseSessionWebSockets(sessionId);
        }

        private void RevokeAllAuthState()
        {
            _authStore.ClearAll();
            foreach (var client in _wsClients.Keys) { try { client.Close(); } catch { } }
            _wsClients.Clear();
            _demand.Clear();
            NotifyDemandChanged();
        }

        private void CloseSessionWebSockets(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return;
            var victims = _wsClients.Where(e => string.Equals(e.Value.SessionId, sessionId, StringComparison.Ordinal)).Select(e => e.Key).ToList();
            foreach (var client in victims)
            {
                RemoveClient(client);
                try { client.Close(); } catch { }
            }
        }

        private async Task<byte[]> ProduceHttpSnapshotAsync(int connectionGeneration, CancellationToken cancellationToken)
        {
            HttpLeaseCheckTestHook?.Invoke();
            bool leaseGranted = false;
            lock (_clientsGate)
            {
                if (_isRunning && connectionGeneration == Volatile.Read(ref _generation))
                {
                    HttpLeaseGrantTestHook?.Invoke();
                    _demand.GrantHttpLease();
                    leaseGranted = true;
                }
            }
            if (leaseGranted) NotifyDemandChanged();

            await RequestSharedSamplingWithTimeoutAsync(cancellationToken).ConfigureAwait(false);
            using var ms = new MemoryStream();
            using var writer = new Utf8JsonWriter(ms);
            await WriteSnapshotAsync(writer, cancellationToken).ConfigureAwait(false);
            writer.Flush();
            return ms.ToArray();
        }

        // 保留既有私有接缝供 WebSamplingDemandTests 反射调用
        private void AddClient(TcpClient client, int connectionGeneration) => AddClientWithSession(client, connectionGeneration, "");

        private void AddClientWithSession(TcpClient client, int connectionGeneration, string sessionId)
        {
            bool registered = false;
            lock (_clientsGate)
            {
                if (!_isRunning || connectionGeneration != Volatile.Read(ref _generation))
                {
                    try { client.Close(); } catch { }
                    return;
                }

                if (_wsClients.TryAdd(client, new WsClientBinding
                {
                    Generation = connectionGeneration,
                    SessionId = sessionId ?? "",
                    PolicyGeneration = _authorityResolver.CurrentPolicyGeneration
                }))
                {
                    _demand.AddAuthenticatedConnection();
                    registered = true;
                }
            }
            if (registered) NotifyDemandChanged();
        }

        private void RemoveClient(TcpClient client)
        {
            bool removed = false;
            lock (_clientsGate)
            {
                if (_wsClients.TryRemove(client, out _))
                {
                    _demand.RemoveAuthenticatedConnection();
                    removed = true;
                }
            }
            if (removed) NotifyDemandChanged();
        }

        private void CloseWebSocketClient(TcpClient client)
        {
            RemoveClient(client);
            try { client.Close(); } catch { }
        }

        private void NotifyDemandChanged()
        {
            try { DemandChanged?.Invoke(); }
            catch (Exception ex) { Debug.WriteLine("Web 需求变化通知失败: " + ex.Message); }
        }

        private bool IsGenerationCurrent(int generation, CancellationToken token) =>
            _isRunning && !token.IsCancellationRequested && generation == Volatile.Read(ref _generation);

        private async Task<bool> ProducePayloadAsync(Utf8JsonWriter writer, int generation, CancellationToken cancellationToken)
        {
            await RequestSharedSamplingWithTimeoutAsync(cancellationToken).ConfigureAwait(false);
            if (!IsGenerationCurrent(generation, cancellationToken)) return false;
            await WriteSnapshotAsync(writer, cancellationToken).ConfigureAwait(false);
            return IsGenerationCurrent(generation, cancellationToken);
        }

        private async Task<bool> RequestSharedSamplingWithTimeoutAsync(CancellationToken cancellationToken)
        {
            if (_samplingRequester == null) return false;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task<bool> sampling = RequestSharedSamplingAsync(cts.Token);
            Task timeout = Task.Delay(SamplingWaitTimeout, _time, cts.Token);
            Task finished = await Task.WhenAny(sampling, timeout).ConfigureAwait(false);
            try { cts.Cancel(); } catch { }
            return finished == sampling && await sampling.ConfigureAwait(false);
        }

        private async Task<bool> RequestSharedSamplingAsync(CancellationToken cancellationToken)
        {
            var requester = _samplingRequester;
            if (requester == null) return false;
            try { return await requester(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex) { Debug.WriteLine("Web 共享采样请求失败: " + ex.Message); return false; }
        }

        private Task WriteSnapshotAsync(Utf8JsonWriter writer, CancellationToken cancellationToken)
        {
            if (_asyncDataProvider != null) return _asyncDataProvider(writer, cancellationToken);
            _dataProvider(writer);
            return Task.CompletedTask;
        }

        private async Task BroadcastLoop(int generation, CancellationToken token)
        {
            var payloadWriter = new ArrayBufferWriter<byte>(32 * 1024);
            using var jsonWriter = new Utf8JsonWriter(payloadWriter);
            try
            {
                while (IsGenerationCurrent(generation, token))
                {
                    if (_wsClients.IsEmpty)
                    {
                        await Task.Delay(2000, token).ConfigureAwait(false);
                        continue;
                    }

                    try
                    {
                        payloadWriter.Clear();
                        jsonWriter.Reset(payloadWriter);

                        bool payloadValid = await ProducePayloadAsync(jsonWriter, generation, token).ConfigureAwait(false);
                        if (!payloadValid) break;
                        jsonWriter.Flush();

                        int payloadLen = payloadWriter.WrittenCount;
                        int headerLen = payloadLen >= 65536 ? 10 : (payloadLen >= 126 ? 4 : 2);
                        int totalLen = headerLen + payloadLen;

                        if (!IsGenerationCurrent(generation, token)) break;

                        byte[] frameBuffer = ArrayPool<byte>.Shared.Rent(totalLen);
                        try
                        {
                            int payloadOffset = WebSocketTransport.EncodeFrameHeader(payloadLen, frameBuffer);
                            payloadWriter.WrittenSpan.CopyTo(frameBuffer.AsSpan(payloadOffset));

                            var tasks = new List<Task>(_wsClients.Count);
                            int policyGen = _authorityResolver.CurrentPolicyGeneration;
                            foreach (var entry in _wsClients)
                            {
                                if (entry.Value.Generation != generation) continue;
                                var client = entry.Key;
                                if (entry.Value.PolicyGeneration != policyGen ||
                                    !_authStore.TryTouchSessionForWebSocket(entry.Value.SessionId, policyGen))
                                {
                                    CloseWebSocketClient(client);
                                    continue;
                                }
                                if (!client.Connected)
                                {
                                    RemoveClient(client);
                                    continue;
                                }
                                tasks.Add(SendFrameSafeAsync(client, frameBuffer, totalLen));
                            }

                            if (tasks.Count > 0) await Task.WhenAll(tasks).ConfigureAwait(false);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(frameBuffer);
                        }

                        if (!IsGenerationCurrent(generation, token)) break;
                    }
                    catch (Exception ex) { Debug.WriteLine($"Broadcast Error: {ex.Message}"); }

                    await Task.Delay(1000, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Debug.WriteLine($"Broadcast Loop Error: {ex.Message}"); }
        }

        private async Task SendFrameSafeAsync(TcpClient client, byte[] buffer, int length)
        {
            try
            {
                var stream = client.GetStream();
                using var cts = new CancellationTokenSource(2000);
                await stream.WriteAsync(buffer, 0, length, cts.Token).ConfigureAwait(false);
            }
            catch
            {
                RemoveClient(client);
                try { client.Close(); } catch { }
            }
        }

        private async Task ReceiveLoop(TcpClient client)
        {
            byte[]? buffer = null;
            try
            {
                var stream = client.GetStream();
                buffer = ArrayPool<byte>.Shared.Rent(1024);
                while (client.Connected && _wsClients.ContainsKey(client))
                {
                    int bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                    if (bytesRead == 0) break;
                    if ((buffer[0] & 0x0F) == 0x08) break;
                }
            }
            catch { }
            finally
            {
                if (buffer != null) ArrayPool<byte>.Shared.Return(buffer);
                RemoveClient(client);
                try { client.Close(); } catch { }
            }
        }
    }
}
