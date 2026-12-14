using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LiteMonitor;
using LiteMonitor.src.SystemServices.InfoService;
using LiteMonitor.src.Plugins.Native;
using LiteMonitor.src.Core;

namespace LiteMonitor.src.Plugins
{
    /// <summary>
    /// 插件执行引擎 (Refactored)
    /// 负责执行 API 请求、链式步骤、数据处理和结果注入
    /// </summary>
    public class PluginExecutor : IDisposable
    {
        // ★ 默认 HttpClient：构造函数里**直接**赋值（原实现把赋值放在 InitializeDefaultClient() 里，
        //   编译器无法证明"构造函数结束时该字段已赋值" ⇒ CS8618）。
        //   重建客户端的路径不变：ResetNetworkClients() 仍调用 InitializeDefaultClient()。
        private HttpClient _http;

        /// <summary>
        /// [C3] 在途租约表。
        /// <para>key = 请求身份摘要（见 <see cref="RequestIdentity"/>）；value = <c>Lazy&lt;Task&lt;string&gt;&gt;</c>，
        /// 以 <see cref="LazyThreadSafetyMode.ExecutionAndPublication"/> 保证**同一身份下任意时刻只有一条
        /// HTTP 请求在途**，且 <c>GetOrAdd</c> 的 valueFactory 不会直接启动请求。</para>
        /// <para>条目**不绑定**任何 <see cref="HttpClient"/> 实例：客户端被替换时本字典不受影响，
        /// 在途请求也不会被主动取消。</para>
        /// </summary>
        private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _inflightRequests = new();
        private readonly object _httpLock = new object();

        // Key = 实例ID | 目标索引 | 步骤ID | 请求身份摘要
        private class CacheItem
        {
            // ★ 缓存条目写入时总会带上正文（唯一创建点 726 行显式赋值）⇒ 给一个安全默认值，
            //   既消除"未在构造函数赋值"的 CS8618，也让读取处（617 行）拿到确定的非空字符串。
            public string RawResponse { get; set; } = string.Empty;
            public DateTime Timestamp { get; set; }
        }

        private readonly ConcurrentDictionary<string, CacheItem> _stepCache = new();
        // ★ 租约槽：运行期允许"当前没有租约"（standalone 路径先判空再回填）⇒ 值类型必须可空。
        private readonly AsyncLocal<PluginPublicationLease?> _publication = new();
        private readonly object _standalonePublicationGate = new();

        /// <summary>
        /// [F13] 可注入时钟。
        /// <para>生产用系统时钟（<see cref="TimeProvider.System"/>）；测试可注入固定时钟，
        /// 使"本地兜底"类原生处理器的跨年 / 闰年 / 时区行为可被**确定性**断言。</para>
        /// <para>★ 只有需要"今天是哪天"的原生处理器（<c>native://newyear</c>）会读它；
        /// 网络请求与重试退避仍走各自既有的单调 / 墙钟口径，本包不改动。</para>
        /// </summary>
        internal TimeProvider Clock { get; set; } = TimeProvider.System;

        // Test barriers run before the gate. Identity validation and writes stay together.
        // ★ 可选钩子：构造函数不赋值、由外部（测试屏障）注入 ⇒ 声明为可空；
        //   使用点（PreparePublicationAsync）本来就用 `?.` 判空，语义不变。
        internal Func<string, string, Task>? BeforePublicationAsync { get; set; }

        private Task PreparePublicationAsync(string instanceId, string kind)
            => BeforePublicationAsync?.Invoke(instanceId, kind) ?? Task.CompletedTask;

        private bool CommitPublication(Action commit)
        {
            var lease = _publication.Value;
            if (lease != null) return lease.TryCommit(commit);
            lock (_standalonePublicationGate) { commit(); return true; }
        }


        // ★ 返回值可空：已经有租约时**不接管**（返回 null，调用方 `using var` 直接跳过）⇒ 真实的"无租约"状态。
        private IDisposable? EnterStandalonePublication(CancellationToken token)
        {
            if (_publication.Value != null) return null;
            _publication.Value = new PluginPublicationLease(_standalonePublicationGate, token);
            return new PublicationContext(_publication);
        }

        private sealed class PublicationContext : IDisposable
        {
            // ★ 槽位类型可空：Dispose() 的语义就是把槽位**清空**（= 没有租约）⇒ 槽位必须允许 null。
            private readonly AsyncLocal<PluginPublicationLease?> _context;
            internal PublicationContext(AsyncLocal<PluginPublicationLease?> context) => _context = context;
            public void Dispose() => _context.Value = null;
        }

        public PluginExecutor()
        {
            // ★ 构造函数里**直接**给 _http 赋值（否则编译器无法证明字段已初始化 ⇒ CS8618）。
            //   客户端参数与 InitializeDefaultClient() 完全一致（同一个工厂方法），行为不变。
            _http = CreateDefaultClient();

            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        }

        /// <summary>
        /// 创建一次执行所用的<b>实例级沙箱作用域</b>。
        /// <para>[LM-044] 这是<b>生产入口唯一</b>的沙箱作用域创建点 ⇒ 回归测试可通过覆写本方法
        /// 观测"生产路径实际使用的上限"，而无需在生产代码里保留进程级全局状态。</para>
        /// <para>默认实现使用<b>默认构造</b> ⇒ 时长取 <see cref="PluginSandboxScope.DefaultExecutionDuration"/>
        /// （= 契约值 <see cref="PluginSandboxLimits.MaxExecutionDurationMs"/>）。
        /// 覆写本方法时必须保持与生产默认<b>同口径</b>，否则该覆写即等价于改变生产语义。</para>
        /// </summary>
        protected virtual PluginSandboxScope CreateScope(System.Threading.CancellationToken token) =>
            new PluginSandboxScope(token);

        private void InitializeDefaultClient()
        {
            lock (_httpLock)
            {
                _http = CreateDefaultClient();
            }
        }

        // ★ 默认客户端的唯一构造点（构造函数与 ResetNetworkClients 共用）⇒ 参数只此一份，不会走偏。
        private static HttpClient CreateDefaultClient()
        {
            var client = new HttpClient(new SocketsHttpHandler
            {
                // 关键修复：允许 HttpClient 自动识别并解压 GZip 或 Deflate 数据
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
                // 【安全】[LM-045] 关闭自动重定向：自动跳转会在**来不及复核目标主机**的情况下
                // 把请求发到下一跳（凭据头、Cookie 会随跳转外泄，未声明主机的响应也会进入流水线）。
                // 重定向必须由 FetchRawAsync 逐跳处理、逐跳复核。
                AllowAutoRedirect = false,
                // 【安全】不设置自定义证书校验回调：TLS 校验按系统信任链进行。
                // 插件内容随取随执行，关闭校验等于允许中间人下发任意插件脚本。
                // 企业 TLS 拦截/自签代理环境应引导用户导入根证书，而不是关闭校验。
                // [Fix] Reduce pooled connection lifetime to ensure timely DNS updates and socket release
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                // [Fix] Limit connections per server to prevent ephemeral port exhaustion
                MaxConnectionsPerServer = 20
            });
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.Add("User-Agent", "LiteMonitor++/1.0");
            return client;
        }

        /// <summary>[C5 #4] 全局重置冷却窗口：同一窗口内至多执行一次**真正**的客户端重置。</summary>
        private static readonly TimeSpan NetworkResetCooldown = TimeSpan.FromSeconds(60);

        private DateTime _lastNetworkReset = DateTime.MinValue;

        /// <summary>
        /// [C5] 客户端代次：每次真正重置 +1。
        /// 用于把"客户端被替换/释放导致的在途中止"识别成**普通异常**并给出可诊断分类，
        /// 而不是触发递归重置或放大成重置风暴。
        /// </summary>
        private int _clientGeneration;

        /// <summary>读取当前客户端代次（线程安全）。</summary>
        private int GetClientGeneration()
        {
            lock (_httpLock) return _clientGeneration;
        }

        /// <summary>
        /// [C5] 重置全局网络客户端（替换并释放 <see cref="HttpClient"/>）。
        /// <para><b>公开签名不可变</b>：调用点在 <c>PluginManager.cs</c>（另一个步骤的 ownership），
        /// 节流逻辑必须实现在本方法内部。</para>
        /// <para><b>上限规则（C5 #4）</b>：重置是**全局**动作而失败计数是**按实例**的，
        /// 因此用**全局冷却窗口**限流 —— 60 秒窗口内至多真正重置一次，
        /// 窗口内的重复调用是幂等空操作（不替换客户端、不释放资源、不递归重置）。
        /// 这样"单个实例连续失败"最多在窗口内引发一次全局重置，不会形成重置风暴。</para>
        /// <para><b>与在途请求的关系（C5 #1/#2）</b>：本方法**不清空**在途字典、
        /// **不主动取消**在途请求；在途条目不绑定 <see cref="HttpClient"/> 实例。
        /// 被释放客户端上的在途请求允许自然失败，失败走普通异常路径返回给等待者。</para>
        /// </summary>
        public void ResetNetworkClients()
        {
            lock (_httpLock)
            {
                // [Fix] Throttle resets to prevent resource exhaustion (e.g. during system sleep/wake cycle)
                // [C5 #4] 上限规则：同一时间窗内至多一次真正重置；窗口内重复调用是幂等空操作。
                if (_lastNetworkReset != DateTime.MinValue && (DateTime.Now - _lastNetworkReset) < NetworkResetCooldown) return;
                _lastNetworkReset = DateTime.Now;

                ResetNetworkClientsLocked();
            }
        }

        /// <summary>
        /// [S02a] 锁内核心：重建默认客户端、清空代理池、复位原生解析器、延迟释放旧客户端。
        /// 调用方必须已持有 <see cref="_httpLock"/>；冷却节流由 <see cref="ResetNetworkClients"/> 负责。
        /// 授权变更路径（<see cref="EnsureNetworkPolicyCurrent"/>）为即时生效会**绕过冷却**直接调用本方法。
        /// </summary>
        private void ResetNetworkClientsLocked()
        {
            // [Fix] Properly dispose old clients to release sockets
            var oldHttp = _http;
            var oldProxies = new List<HttpClient>(_proxyClients.Values);

            // [C5] 代次推进：正在途的请求据此把中止归类为"客户端被替换"，走普通异常路径。
            _clientGeneration++;

            InitializeDefaultClient();

            // [Optimized] Clear proxy clients dictionary but do NOT dispose them.
            // Other threads might be using them. Removing them from the dictionary ensures
            // new requests get fresh clients, while old requests can finish (or fail safely).
            _proxyClients.Clear();

            // [Fix] Also reset native resolvers that might hold network state or cache
            CityCodeResolver.ResetClient();
            CryptoNative.ResetClient();

            // [Fix] Delay dispose old clients to allow inflight requests to complete (or timeout)
            // This prevents ObjectDisposedException while ensuring Sockets are eventually released
            Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30));
                try
                {
                    oldHttp?.Dispose();
                    foreach (var c in oldProxies) c.Dispose();
                }
                catch { }
            });
        }

        public void Dispose()
        {
            _http?.Dispose();
            foreach (var client in _proxyClients.Values)
            {
                client.Dispose();
            }
            _proxyClients.Clear();
            _stepCache.Clear();
        }

        // ★ instanceId 可空：调用方允许"不传"（= 清全部缓存）⇒ 默认值 null 必须如实标注；
        //   函数体用 string.IsNullOrEmpty 判空，对 null 与 "" 的处理逐字相同，行为不变。
        public void ClearCache(string? instanceId = null)
        {
            if (string.IsNullOrEmpty(instanceId))
            {
                _stepCache.Clear();
            }
            else
            {
                // [C4] 缓存键格式 = 实例ID | 目标索引 | 步骤ID | 摘要。
                // 用"实例ID + 分隔符"做前缀匹配：既能按实例清理，又不会把
                // 实例 "AB" 的条目误当成实例 "A" 的条目一起清掉。
                string prefix = instanceId + "|";
                var keysToRemove = _stepCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
                foreach (var k in keysToRemove) _stepCache.TryRemove(k, out _);
            }
        }

        /// <summary>
        /// [LM-009] 执行一个插件实例。
        /// <para>实例级沙箱作用域在这里创建：覆盖**整个实例执行**（所有 target、所有步骤），
        /// 其中**总时长上限跨 target 累计**（即 <see cref="PluginSandboxLimits.MaxExecutionDurationMs"/>），
        /// **目标展开数也按实例累计**；**步骤数上限按 target 计**（每个 target 至多
        /// <see cref="PluginSandboxLimits.MaxStepsPerExecution"/> 步，见
        /// <see cref="PluginSandboxScope.BeginTarget"/>）。</para>
        /// </summary>
        public async Task<bool> ExecuteInstanceAsync(PluginInstanceConfig inst, PluginTemplate tmpl, System.Threading.CancellationToken token = default)
            => await ExecuteLeasedAsync(inst, tmpl, token,
                new PluginPublicationLease(_standalonePublicationGate, token)).ConfigureAwait(false);

        internal async Task<bool> ExecuteLeasedAsync(PluginInstanceConfig inst, PluginTemplate tmpl,
            CancellationToken token, PluginPublicationLease lease)
        {
            if (inst == null || tmpl == null) return false;
            var previous = _publication.Value;
            _publication.Value = lease;
            try
            {
            if (!lease.IsCurrent) return false;

            // [LM-009] 实例级沙箱作用域：步骤数 / 目标展开数 / 单次执行总时长 / 并发槽位都收在这里。
            // [LM-044] 经 CreateScope 创建 ⇒ 生产入口实际使用的上限可被回归测试直接观测。
            using var scope = CreateScope(token);

            // 声明主机集合：同一实例的模板固定，入口算一次，向下逐层传递（避免每一步重复计算）。
            var declaredHosts = PluginProcessor.GetDeclaredHosts(tmpl, inst.Id);

            return await ExecuteInstanceWithScopeAsync(inst, tmpl, token, scope, declaredHosts).ConfigureAwait(false);
            }
            finally { _publication.Value = previous; }
        }

        /// <summary>
        /// [LM-009] 带沙箱作用域的实例执行体（生产入口与测试走**同一条**路径：
        /// 作用域、上限判定、凭据校验都在这里生效）。
        /// </summary>
        private async Task<bool> ExecuteInstanceWithScopeAsync(PluginInstanceConfig inst, PluginTemplate tmpl, System.Threading.CancellationToken token, PluginSandboxScope scope, HashSet<string> declaredHosts)
        {
            using var publication = EnterStandalonePublication(token);
            var targets = inst.Targets != null && inst.Targets.Count > 0 ? inst.Targets : new List<Dictionary<string, string>> { new Dictionary<string, string>() };

            // [LM-009] 目标展开数上限：在发起任何请求之前判定，超限即明确失败（原因码 LM009_TARGET_LIMIT）。
            scope.EnsureTargetsAllowed(targets.Count);

            if (targets.Count == 1)
            {
                if (token.IsCancellationRequested) return false;

                var mergedInputs = new Dictionary<string, string>(inst.InputValues);
                foreach (var kv in targets[0]) mergedInputs[kv.Key] = kv.Value;

                if (tmpl.Inputs != null)
                {
                    foreach (var input in tmpl.Inputs)
                    {
                        if (!mergedInputs.ContainsKey(input.Key)) mergedInputs[input.Key] = input.DefaultValue;
                    }
                }

                string keySuffix = (inst.Targets != null && inst.Targets.Count > 0) ? ".0" : "";
                using var targetScope = scope.BeginTarget();
                try
                {
                    return await ExecuteSingleTargetAsync(inst, tmpl, mergedInputs, keySuffix, token, targetScope, declaredHosts);
                }
                catch (OperationCanceledException) { return false; }
            }

            var tasks = new List<Task<bool>>(targets.Count);
            for (int i = 0; i < targets.Count; i++)
            {
                if (token.IsCancellationRequested) break;

                var idx = i; 
                // Explicitly specify Task<bool> to avoid ambiguity
                tasks.Add(Task.Run<bool>(async () => 
                {
                    if (token.IsCancellationRequested) return false;

                    if (idx > 0) 
                    {
                        try { await Task.Delay(idx * 50, token); } catch (OperationCanceledException) { return false; }
                    }

                    var mergedInputs = new Dictionary<string, string>(inst.InputValues);
                    foreach (var kv in targets[idx]) mergedInputs[kv.Key] = kv.Value;
                    
                    if (tmpl.Inputs != null)
                    {
                        foreach (var input in tmpl.Inputs)
                        {
                            if (!mergedInputs.ContainsKey(input.Key)) mergedInputs[input.Key] = input.DefaultValue;
                        }
                    }

                    string keySuffix = (inst.Targets != null && inst.Targets.Count > 0) ? $".{idx}" : "";

                    // [LM-009] 步骤数**按目标计**（S3.4）：每个 target 开一个独立的步骤计数窗口。
                    // 目标级作用域与实例级作用域共享**总时长截止时刻 / 取消令牌 / 目标展开数累计**
                    // （这三项仍按实例计），只有步骤计数是独立的 ⇒ 目标数 × 每目标步数
                    // 不再互相放大，单条链的长度仍被 ≤ 16 步限制住。
                    using var targetScope = scope.BeginTarget();

                    return await ExecuteSingleTargetAsync(inst, tmpl, mergedInputs, keySuffix, token, targetScope, declaredHosts);
                }, token));
            }
            try
            {
                var results = await Task.WhenAll(tasks);
                // If any target succeeded, we consider it a partial success (or maybe we require all? let's be lenient for retry logic)
                // If ALL failed, return false to trigger fast retry.
                return results.Any(x => x);
            }
            catch (OperationCanceledException) { return false; }
        }

        /// <summary>
        /// [LM-009] 执行单个目标（一个 target 的完整步骤链）。
        /// <para><paramref name="scope"/> 是**目标级**沙箱作用域（由实例级作用域
        /// <see cref="PluginSandboxScope.BeginTarget"/> 开启）：**步骤数在该目标内累计**
        /// （跨 target 不累计），**总时长与目标展开数仍按实例计**（与实例级作用域共享）；
        /// <paramref name="declaredHosts"/> 是插件显式声明的目标主机集合
        /// （带凭据的请求只允许发往其中的主机）。</para>
        /// </summary>
        private async Task<bool> ExecuteSingleTargetAsync(PluginInstanceConfig inst, PluginTemplate tmpl, Dictionary<string, string> inputs, string keySuffix, System.Threading.CancellationToken token, PluginSandboxScope scope, HashSet<string> declaredHosts)
        {
            try
            {
                if (token.IsCancellationRequested) return false;

                string url = PluginProcessor.ResolveTemplate(tmpl.Execution.Url, inputs);
                string body = PluginProcessor.ResolveTemplate(tmpl.Execution.Body ?? "", inputs);

                string resultRaw = "";
                // Handle legacy execution types by mapping them to steps internally or executing directly
                if (tmpl.Execution.Type == "api_json" || tmpl.Execution.Type == "api_text")
                {
                    // Convert legacy single-request to a "step" concept for consistent execution
                    var step = new PluginExecutionStep
                    {
                        Url = url,
                        Body = body,
                        Method = tmpl.Execution.Method,
                        Headers = tmpl.Execution.Headers
                        // ★ 不再显式写 ResponseEncoding = null：模型里该属性是非空 string（默认 "utf-8"），
                        //   写 null 既是 CS8625，也会让读取点被判定为"可能为 null"。
                        //   行为等价：FetchRawAsync 体内 `encoding?.ToLower() == "gbk"` 对 null 与 "utf-8"
                        //   判定完全相同（都不是 gbk）⇒ 都走 UTF8 解码。
                    };

                    // [LM-009] legacy 直接取数路径也算**一步**（步骤数在**该目标内**累计）。
                    scope.EnsureStepAllowed();
                    scope.EnsureNotExpired();

                    // Direct fetch (no caching logic for legacy root level yet, or use step logic?)
                    // For simplicity and backward compatibility, we execute directly here but reuse Fetch helper
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var resolvedHeaders = ResolveHeaders(step.Headers, inputs);
                    resultRaw = await FetchRawAsync(step.Method, url, body, resolvedHeaders, step.ResponseEncoding, token, null, scope, declaredHosts, instanceId: inst.Id);
                    sw.Stop();
                    inputs["__latency__"] = sw.ElapsedMilliseconds.ToString();
                }

                if (tmpl.Execution.Type == "api_json" || tmpl.Execution.Type == "chain")
                {
                    if (tmpl.Execution.Type == "chain")
                    {
                        if (tmpl.Execution.Steps != null)
                        {
                            foreach (var step in tmpl.Execution.Steps)
                            {
                                if (token.IsCancellationRequested) return false;
                                // [F13] 走带兜底语义的入口：continue_on_error 的步骤失败后仍可继续下一步。
                                await ExecuteStepWithFallbackAsync(inst, step, inputs, keySuffix, token, scope, declaredHosts);
                            }
                        }
                    }
                    else
                    {
                        // Legacy api_json processing
                        ParseAndExtract(resultRaw, tmpl.Execution.Extract, inputs, "json");
                    }

                    // [LM-009] 变换循环必须能被总时长上限打断（改用带 CancellationToken 的重载）。
                    // ★ ApplyTransforms 的形参在 PluginProcessor.cs 里声明为非空，但函数体首行
                    //   就是 `if (transforms == null) return;`（运行期本就容忍 null）。
                    //   本文件不能改那个文件 ⇒ 这里先取到局部变量再判空，语义与原调用逐字一致。
                    var legacyTransforms = tmpl.Execution.Process;
                    if (legacyTransforms != null)
                    {
                        PluginProcessor.ApplyTransforms(legacyTransforms, inputs, scope.Token);
                    }
                    
                    if (tmpl.Outputs != null)
                    {
                        Action publish = PrepareOutputs(inst, tmpl, inputs, keySuffix);
                        await PreparePublicationAsync(inst.Id, "outputs").ConfigureAwait(false);
                        CommitPublication(publish);
                    }
                }
                else
                {
                     // api_text
                     string injectKey = inst.Id + keySuffix;
                     await PreparePublicationAsync(inst.Id, "api_text").ConfigureAwait(false);
                     CommitPublication(() => InfoService.Instance.InjectValue(injectKey, resultRaw));
                }
                return true;
            }
            catch (OperationCanceledException opEx) 
            {
                if (token.IsCancellationRequested) return false;
                
                // If token is NOT cancelled, it's a timeout. Treat as error to trigger reset logic.
                await PublishExecutionErrorAsync(inst, tmpl, inputs, keySuffix, opEx).ConfigureAwait(false);
                return false;
            }
            catch (Exception ex)
            {
                 await PublishExecutionErrorAsync(inst, tmpl, inputs, keySuffix, ex).ConfigureAwait(false);

                 // [LM-009] 沙箱失败必须**可判定地传播**：原因码不得被宽泛 catch 吞掉后
                 // 变成"看不出原因的普通失败"。失败语义不变（仍是失败，界面照旧显示错误状态），
                 // 只是把带原因码的异常继续往上抛，让调用方能区分"沙箱上限"与"网络故障"。
                 if (ex is PluginSandboxException) throw;

                 return false;
            }
        }

        /// <summary>
        /// 执行单一步骤（不带实例作用域的入口）。
        /// <para>[LM-009] 没有模板上下文时取不到"插件显式声明的目标主机集合"，
        /// 这里用**步骤自身的字面量 URL** 作为声明集合 —— 与生产路径同口径：
        /// 主机来自模板（<c>{{...}}</c>）时<b>不</b>构成声明。</para>
        /// </summary>
        private async Task ExecuteStepAsync(PluginInstanceConfig inst, PluginExecutionStep step, Dictionary<string, string> context, string keySuffix, System.Threading.CancellationToken token)
        {
            using var scope = CreateScope(token);

            var declaredHosts = PluginProcessor.GetDeclaredHosts(new PluginTemplate
            {
                Execution = new PluginExecution
                {
                    // ★ 不用 `step?.Url`：step 形参声明为非空，条件访问会把它的 null-state
                    //   置为"可能为 null"，紧接着 446 行的 List.Add(step) 就会报 CS8604。
                    Url = step.Url,
                    Steps = new List<PluginExecutionStep> { step }
                }
            }, inst.Id);

            await ExecuteStepWithFallbackAsync(inst, step, context, keySuffix, token, scope, declaredHosts);
        }

        /// <summary>
        /// [F13] 步骤执行入口（带**步骤级失败兜底**语义）。
        ///
        /// <para><b>默认路径</b>（<c>continue_on_error = false</c>）与既有行为**逐字一致**：
        /// 步骤失败即把异常照旧向上抛，由外层统一发布错误状态。</para>
        ///
        /// <para><b>可回退路径</b>（<c>continue_on_error = true</c>）：
        /// ① 用<b>临时 context</b> 执行该步骤，<b>只有成功</b>才把变量合并回链上下文
        ///    ⇒ 失败不会留下半成品（❓ / ❌）误触发后续步骤的 <c>skip_if_set</c>；
        /// ② 只有<b>业务可恢复失败</b>（请求失败 / 无有效数据 / 字段提取失败 / 单请求超时）
        ///    会被吞掉并继续下一步；
        /// ③ <b>外层取消、单次执行总时长耗尽、沙箱违规</b>（并发 / 响应体 / 步数 / 目标数 /
        ///    凭据目标 / 重定向）一律**不可吞** —— 它们照旧中断整条链，
        ///    绝不被降级成"看起来正常的备用值"。</para>
        /// </summary>
        private async Task ExecuteStepWithFallbackAsync(PluginInstanceConfig inst, PluginExecutionStep step,
            Dictionary<string, string> context, string keySuffix, System.Threading.CancellationToken token,
            PluginSandboxScope scope, HashSet<string> declaredHosts)
        {
            if (step == null) return;

            if (!step.ContinueOnError)
            {
                await ExecuteStepWithScopeAsync(inst, step, context, keySuffix, token, scope, declaredHosts);
                return;
            }

            // 可回退的步骤只在成功后合并变量，避免部分结果或错误标记阻止备用步骤。
            var stepContext = new Dictionary<string, string>(context);
            try
            {
                token.ThrowIfCancellationRequested();
                await ExecuteStepWithScopeAsync(inst, step, stepContext, keySuffix, token, scope, declaredHosts);
                token.ThrowIfCancellationRequested();
                foreach (var kv in stepContext) context[kv.Key] = kv.Value;
            }
            catch (OperationCanceledException oce)
            {
                // 外层取消 ⇒ 不可吞（调用方要看到取消语义，而不是"降级成功"）。
                if (token.IsCancellationRequested) throw;

                // 单次执行总时长耗尽 ⇒ 不可吞（内核已转成带原因码的 PluginSandboxException；
                // 这里再判一次令牌状态，防止竞态把它降级成"可恢复失败"）。
                if (scope != null && scope.Token.IsCancellationRequested) throw;

                // 走到这里，取消只可能来自**单请求期限**（HttpClient.Timeout / 正文读取期限）
                // ⇒ 单请求超时是业务可恢复失败，允许进入备用步骤。
                LogRecoverableStepFailure(step, oce);
            }
            catch (Exception ex)
            {
                if (!IsRecoverableStepFailure(ex)) throw;
                LogRecoverableStepFailure(step, ex);
            }
        }

        /// <summary>
        /// [F13] 该异常是否是**业务可恢复失败**（允许 <c>continue_on_error</c> 的步骤吞掉并继续下一步）。
        /// <para><b>可恢复</b>：请求失败（网络故障 / 非 2xx 状态码）、响应体不是合法 JSON、
        /// 字段提取失败（提取值为 ❓ / ❌）、网络客户端被重置导致的在途中止。</para>
        /// <para><b>不可恢复</b>：沙箱违规（<see cref="PluginSandboxException"/> 的任何原因码）、
        /// 外层取消、单次执行总时长耗尽，以及任何**未列入上面**的异常类型 ——
        /// 未知的失败不允许被降级成"看起来正常的备用值"。</para>
        /// </summary>
        private static bool IsRecoverableStepFailure(Exception ex)
        {
            // 沙箱违规（并发 / 响应体 / 步数 / 目标数 / 总截止 / 凭据目标 / 重定向）⇒ 不可吞。
            if (ex is PluginSandboxException) return false;
            // 网络客户端被替换 / 释放导致在途中止 ⇒ 瞬时故障，可回退。
            if (ex is PluginClientDisposedException) return true;
            // 字段提取失败（提取值为 ❓ / ❌）⇒ 可回退。
            if (ex is PluginStepDataException) return true;
            // 请求失败：网络故障 / 非 2xx 状态码 ⇒ 可回退。
            if (ex is HttpRequestException) return true;
            // 响应体不是合法 JSON ⇒ 可回退。
            if (ex is JsonException) return true;
            return false;
        }

        /// <summary>[F13] 记录一次被兜底吞掉的步骤失败（只补诊断，不改变任何数据状态）。</summary>
        private static void LogRecoverableStepFailure(PluginExecutionStep step, Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[F13] Step {step?.Id} failed but continue_on_error is set, falling back to the next step: {ex?.Message}");
        }

        /// <summary>
        /// [LM-009] 带沙箱作用域的单步执行（生产路径与测试共用同一条路径）。
        /// <para>步骤数上限在这里判定（每步开始前一次，**按目标计**，native:// 步骤同样计入）；
        /// 总时长到期 → 明确失败（原因码 <see cref="PluginSandboxReasons.DeadlineExceeded"/>）；
        /// 并发槽位与响应体字节上限由取数路径在作用域内完成。</para>
        /// </summary>
        private async Task ExecuteStepWithScopeAsync(PluginInstanceConfig inst, PluginExecutionStep step, Dictionary<string, string> context, string keySuffix, System.Threading.CancellationToken token, PluginSandboxScope scope, HashSet<string> declaredHosts)
        {
            using var publication = EnterStandalonePublication(token);
            try {
                // 0. Check Skip Condition
                if (!string.IsNullOrEmpty(step.SkipIfSet))
                {
                    if (context.TryGetValue(step.SkipIfSet, out var val) && !string.IsNullOrEmpty(val))
                    {
                        return; // Skip this step
                    }
                }

                // [LM-009] 步骤数上限：每步开始前判定一次（**按目标计**：目标级作用域内累计）。
                scope.EnsureStepAllowed();
                // [LM-009] 总时长上限：已到期则明确失败，而不是继续发请求。
                scope.EnsureNotExpired();

                string url = PluginProcessor.ResolveTemplate(step.Url, context);

                // [Fix] Check for invalid parameters in URL (e.g. "?") to prevent downstream errors
                if (url.Contains(PluginConstants.STATUS_UNKNOWN) || url.Contains(PluginConstants.STATUS_ERROR))
                {
                     throw new Exception($"Step {step.Id} blocked: URL contains invalid parameter. URL: {url}");
                }

                string body = PluginProcessor.ResolveTemplate(step.Body ?? "", context);

                // [C1] 代理与请求头必须**先于**缓存/在途判定解析出来：
                // 它们是请求身份的一部分（凭据/代理串用正是从这里来的）。
                string proxy = step.Proxy ?? "";
                if (proxy.Contains("{{"))
                {
                    proxy = PluginProcessor.ResolveTemplate(proxy, context);
                }
                // 1. 先解析 Header 中的占位符 (例如 Authorization: Bearer {{token}})
                var resolvedHeaders = ResolveHeaders(step.Headers, context);

                // Validate this caller's raw targets before cache lookup or in-flight reuse.
                PluginHostPolicy.ValidateRequestUrl(url);
                if (url.StartsWith("native://", StringComparison.OrdinalIgnoreCase))
                {
                    var nativeAllowed = GetNativeAllowedHosts(step.Url, declaredHosts);
                    foreach (var target in ParseNativeArgs(new Uri(url)).Values)
                        if (IsAbsoluteHttpUrl(target)) EnsureNativeTargetAllowed(target, resolvedHeaders, nativeAllowed, declaredHosts);
                }
                else
                {
                    // ★ 不再判 `declaredHosts != null`：该集合的唯一来源是
                    //   PluginProcessor.GetDeclaredHosts(tmpl)（恒返回非 null 集合），
                    //   测试反射调用也全部传非 null ⇒ 这个判空是死代码。
                    //   而且它会把 declaredHosts 的 null-state 置为"可能为 null"，
                    //   连带把下游 635/663 行的传参变成 CS8604 误报。
                    // [S02a] "是否允许发请求"与"是否允许带凭据"分离：未声明未授权的
                    // 目标不发出请求（无论是否带凭据），在缓存/租约查找之前履责。
                    PluginSandbox.EnsureCredentialTargetAllowed(url, resolvedHeaders, declaredHosts);
                    PluginSandbox.EnsureRequestTargetAllowed(url, declaredHosts);
                }

                // [C1] 请求身份：实例ID / 目标索引 / 步骤ID 沿用现行键里的三个维度，
                // 摘要则覆盖**全部影响响应**的字段（方法 / 规范化URL / 请求体 /
                // 全部步骤级Header / 代理 / 响应编码）。
                var identity = new RequestIdentity(inst.Id, keySuffix, step.Id, step.Method, url, body,
                                                  resolvedHeaders, proxy, step.ResponseEncoding);

                // [C4] 缓存键保留实例前缀（ClearCache(inst.Id) 依旧按实例清理）；
                //       在途键只用摘要 —— 摘要相同即"同请求同响应"，允许跨实例合并。
                string cacheKey = $"{identity.InstanceId}|{identity.TargetIndex}|{identity.StepId}|{identity.Digest}";
                string inflightKey = identity.Digest;

                bool hit = false;
                string resultRaw = "";

                if (step.CacheMinutes > 0)
                {
                    await PreparePublicationAsync(inst.Id, "cache-read").ConfigureAwait(false);
                    if (!CommitPublication(() =>
                    {
                        if (_stepCache.TryGetValue(cacheKey, out var cached))
                        {
                            if (DateTime.Now - cached.Timestamp < TimeSpan.FromMinutes(step.CacheMinutes))
                            {
                                resultRaw = cached.RawResponse;
                                hit = true;
                            }
                            else _stepCache.TryRemove(cacheKey, out _);
                        }
                    })) return;
                }

                if (!hit)
                {
                    // [Feature] Support Native Native Handlers (Weather, Crypto)
                    // [LM-039] 原生步骤与 HTTP 步骤走**同一套**沙箱闸门：
                    // 进程级并发槽位 / 响应体 2 MiB 上限 / 总时长可中止 / 允许目标校验。
                    if (url.StartsWith("native://"))
                    {
                        // [LM-082] 原生在途去重的**作用域键** = **执行作用域标识**（不是实例 ID）：
                        // 同一实例的**不同代次**（不同执行作用域）**不共享**在途请求 ⇒
                        // "一个代次到期"不会连带打断另一个代次正在复用的同一请求。
                        resultRaw = await ExecuteNativeAsync(url, context, step, scope, declaredHosts,
                            NativeInflightScopeKey(scope), inst.Id);
                    }
                    else
                    {
                        // [C3] 在途租约：同一身份共享同一条请求。
                        // valueFactory 只创建未求值的 Lazy，不在这里启动 HTTP 请求；
                        // 共享请求以 CancellationToken.None 启动 —— 取消单个等待者
                        // 不会取消共享任务，也不影响其他等待者。
                        // [LM-009] 共享请求**不**绑定实例作用域令牌：C1 契约要求"取消一个等待者
                        // 不得取消共享任务"，若把 scope.Token 绑进去，一个实例的到期会连带
                        // 打断其他等待者正在复用的请求。总时长改由**等待者侧**监听 scope.Token 约束。
                        // [LM-078] **调用侧**凭据目标校验：每个调用方在**加入租约之前**，
                        // 用**自己的** declaredHosts 各校验一次。
                        // 原缺陷：凭据目标校验只发生在 FetchRawAsync（唯一 HTTP 出网点）内部，
                        // 而它**只对创建租约的那个调用方**执行 —— 命中已有租约时自己的
                        // valueFactory 永不被求值（见 GetOrStartInflight 的注释：
                        // "落败的 factory 产物永不被求值"）⇒ 白名单更严的第二个调用方
                        // **直接复用**别人的响应，自己的白名单从未被检查（fail-open）。
                        // 修法（**不改键、不改摘要**）：把"按调用方策略"的校验**前移到调用侧** ——
                        // 每个等待者各自履责，共享任务本体不变（S1.0 契约 C3.4）。
                        // 契约 C1/C2/C4 与 PluginRequestIdentityTests.I7 锁死"在途键逐字等于摘要"，
                        // 因此**不得**把允许目标/凭据策略塞进在途键或摘要里。
                        // ★ 同上：declaredHosts 恒非 null（GetDeclaredHosts 保证），不再判空。
                        // [S02a] "允许发请求"与凭据检查同构：每个等待者在加入租约前各自履责
                        // ——共享在途命中时自己的目标授权仍被检查，杜绝 fail-open。
                        PluginSandbox.EnsureRequestTargetAllowed(url, declaredHosts);
                        PluginSandbox.EnsureCredentialTargetAllowed(url, resolvedHeaders, declaredHosts);

                        var task = GetOrStartInflight(inflightKey, () =>
                            FetchRawAsync(step.Method, url, body, resolvedHeaders, step.ResponseEncoding, System.Threading.CancellationToken.None, proxy, scope, declaredHosts, scopeCancelsRequest: false, instanceId: inst.Id));

                        await PreparePublicationAsync(inst.Id, "inflight-wait").ConfigureAwait(false);

                        // 等待者取消只释放自己：不触碰在途条目、不取消共享任务。
                        // 条目的移除由共享任务终结时的延续驱动（见 ReleaseInflight），
                        // 等待者的 finally 一律不参与移除。
                        // [LM-009] 等待者同时监听作用域令牌：总时长到期时**本等待者**立即放弃
                        // （共享请求继续跑完，不影响其他等待者）。
                        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                        using (token.Register(() => tcs.TrySetCanceled()))
                        using (scope.Token.Register(() => tcs.TrySetCanceled()))
                        {
                            var sw = System.Diagnostics.Stopwatch.StartNew();
                            var finishedTask = await Task.WhenAny(task, tcs.Task);
                            if (finishedTask == tcs.Task)
                            {
                                // 调用方主动取消：保持取消语义原样上抛。
                                if (token.IsCancellationRequested) throw new OperationCanceledException(token);

                                // [LM-009] 总时长到期 → 明确失败（带原因码），不是普通取消。
                                throw new PluginSandboxException(
                                    PluginSandboxReasons.DeadlineExceeded,
                                    $"单次执行总时长超过上限（{PluginSandboxLimits.MaxExecutionDurationMs} ms）");
                            }
                            resultRaw = await task;
                            sw.Stop();
                            context["__latency__"] = sw.ElapsedMilliseconds.ToString();
                        }
                    }
                }

                // Parse
                ParseAndExtract(resultRaw, step.Extract, context, step.ResponseFormat);
                
                // Process
                // [LM-009] 变换循环必须能被总时长上限打断（改用带 CancellationToken 的重载）。
                // ★ ApplyTransforms 的形参在 PluginProcessor.cs 里声明为非空，但函数体首行
                //   就是 `if (transforms == null) return;`（运行期本就容忍 null）。
                //   本文件不能改那个文件 ⇒ 这里先取到局部变量再判空，语义与原调用逐字一致。
                var stepTransforms = step.Process;
                if (stepTransforms != null)
                {
                    PluginProcessor.ApplyTransforms(stepTransforms, context, scope.Token);
                }

                // [Fix] Validate extracted data before caching
                // If critical data is missing (Unknown/Error), THROW exception to prevent downstream steps from executing with bad data
                if (step.Extract != null)
                {
                    foreach (var kv in step.Extract)
                    {
                        // ★ out 形参声明为可空：Dictionary.TryGetValue 的 out 带 [MaybeNullWhen(false)]，
                        //   命中分支内值确定非空（下面的比较与抛异常都用它），未命中时为 null。
                        if (context.TryGetValue(kv.Key, out string? val))
                        {
                            if (val == PluginConstants.STATUS_UNKNOWN || val == PluginConstants.STATUS_ERROR)
                            {
                                // [Fix] Fail fast if critical extraction failed
                                // [F13] 改用**专用异常类型**：它是"业务可恢复失败"的一种
                                // （continue_on_error 的步骤可吞掉它并进入备用步骤），
                                // 但它**绝不会被当成正常值发布** —— 消息与既有实现逐字一致。
                                throw new PluginStepDataException(step.Id, kv.Key, val);
                            }
                        }
                    }
                }

                // [Fix] Update Cache AFTER successful parsing and processing
                // This ensures we don't cache invalid data (e.g. HTML error pages that passed HTTP check but failed JSON parse)
                // ★ 用 string.IsNullOrEmpty(resultRaw) 取代 `resultRaw == null`：
                //   判定逐字等价（null 与 "" 都算"可缓存"），但 `== null` 会把 resultRaw 的
                //   null-state 置为"可能为 null"，紧接着的 CacheItem.RawResponse 赋值就报 CS8601。
                if (!hit && step.CacheMinutes != 0 && (string.IsNullOrEmpty(resultRaw) || resultRaw.Length <= 500 * 1024))
                {
                    if (_stepCache.Count > 100)
                    {
                        EvictOldestStepCacheEntries(20);
                    }
                    var candidate = new CacheItem { RawResponse = resultRaw, Timestamp = DateTime.Now };
                    await PreparePublicationAsync(inst.Id, "cache-write").ConfigureAwait(false);
                    CommitPublication(() => { _stepCache[cacheKey] = candidate; });
                }
            }
            catch (OperationCanceledException) when (scope != null && scope.Token.IsCancellationRequested && !token.IsCancellationRequested)
            {
                // [LM-009] 总时长到期导致的中止 → 明确失败（带原因码），不是普通取消。
                // 判据用**令牌状态**而不是墙钟（scope.IsExpired）：令牌定时器可能比墙钟 deadline
                // 早一瞬触发，用墙钟会漏判、把"明确的失败"降级成普通取消。
                throw new PluginSandboxException(
                    PluginSandboxReasons.DeadlineExceeded,
                    $"单次执行总时长超过上限（{PluginSandboxLimits.MaxExecutionDurationMs} ms）");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Step {step.Id} Error: {ex.Message}");
                throw; 
            }
        }

        // Proxy Client Cache: Key = "host:port" or "http://host:port"
        private readonly ConcurrentDictionary<string, HttpClient> _proxyClients = new();

        // [S02a] 已生效的网络授权策略版本：与 PluginNetworkPolicy.Version 不一致 ⇒
        // 连接池与响应缓存立即失效（授权收紧即时生效，不等 60 秒冷却窗口）。
        private static long s_appliedPolicyVersion;

        private HttpClient GetClient(string proxy, string? instanceId = null)
        {
            EnsureNetworkPolicyCurrent();

            if (string.IsNullOrEmpty(proxy))
            {
                lock (_httpLock) return _http;
            }

            // [S02a] 插件模板指定的代理端点必须经用户确认（实例+端点），端点字符串变化
            // 即视为新端点。系统代理不经过本检查。instanceId 缺失的兼容路径（既有测试
            // 直调 FetchRawAsync 不传实例）不做此检查；生产路径恒有实例 ID。
            if (!string.IsNullOrWhiteSpace(instanceId) &&
                !PluginProxyAuthorizer.Default.IsAuthorized(instanceId, proxy))
            {
                throw new PluginSandboxException(
                    PluginSandboxReasons.PluginProxyNotAuthorized,
                    $"插件指定的代理端点 '{proxy.Trim()}' 未经用户确认，请求未发送。请在插件管理页确认该代理。");
            }

            return _proxyClients.GetOrAdd(proxy.Trim(), p =>
            {
                var handler = new SocketsHttpHandler();
                handler.Proxy = new System.Net.WebProxy(p);
                handler.UseProxy = true;
                // 【安全】[LM-045] 代理路径同样**关闭自动重定向**：
                // 否则经代理的重定向会绕过逐跳目标主机复核（凭据外泄 + 响应注入）。
                handler.AllowAutoRedirect = false;
                // 补上这一行，确保代理请求也能解压缩
                handler.AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate;
                // 【安全】不设置自定义证书校验回调：TLS 校验按系统信任链进行。
                // [Fix] Limit pooled connections for proxies too
                handler.PooledConnectionLifetime = TimeSpan.FromMinutes(2);
                handler.MaxConnectionsPerServer = 20;

                var client = new HttpClient(handler);
                client.Timeout = TimeSpan.FromSeconds(10);
                client.DefaultRequestHeaders.Add("User-Agent", "LiteMonitor++/1.0");
                return client;
            });
        }

        /// <summary>
        /// [S02a] 授权（凭据目标/本地网络/代理确认）发生任何写入后，连接池与响应缓存
        /// 立即失效。复用 <see cref="ResetNetworkClientsLocked"/> 的完整重置语义
        /// （重建默认客户端、清空代理池、复位原生解析器），但**绕过冷却节流**，
        /// 因为授权收紧必须即时生效，不能等 60 秒窗口。
        /// </summary>
        private void EnsureNetworkPolicyCurrent()
        {
            if (Interlocked.Read(ref s_appliedPolicyVersion) == PluginNetworkPolicy.Version) return;

            lock (_httpLock)
            {
                if (Interlocked.Read(ref s_appliedPolicyVersion) == PluginNetworkPolicy.Version) return;
                ResetNetworkClientsLocked();
                _stepCache.Clear(); // 授权变更前缓存的响应不再可信，一并失效。
                Interlocked.Exchange(ref s_appliedPolicyVersion, PluginNetworkPolicy.Version);
            }
        }

        /// <summary>
        /// [LM-039] <c>native://</c> 步骤的执行入口（与 HTTP 步骤**共用同一套**沙箱闸门）。
        /// <para>闸门：</para>
        /// <list type="bullet">
        /// <item><b>允许目标</b>：native 参数里的绝对 URL（<c>fallback</c> 等）必须落在插件
        /// <b>显式声明</b>的主机集合内 —— 校验发生在<b>任何请求发出之前</b>，
        /// 不通过时一个请求都不会发出（用户填的任意 URL 不会被取回）。</item>
        /// <item><b>并发槽位</b>：原生处理器的每个网络请求都占用进程级槽位（上限 8）。</item>
        /// <item><b>响应体字节上限</b>：≤ 2 MiB（同一原语、同一原因码）。</item>
        /// <item><b>总时长</b>：绑定 <see cref="PluginSandboxScope.Token"/> ⇒ 30 s 截止时刻可中止。</item>
        /// <item><b>凭据目标校验</b>：带凭据头的 native 步骤，其目标必须通过
        /// <see cref="PluginSandbox.EnsureCredentialTargetAllowed"/>（与 HTTP 路径同一口径）。</item>
        /// </list>
        /// </summary>
        /// <param name="url">已解析模板的 native URL（<c>native://host?k=v</c>）。</param>
        /// <param name="step">步骤定义（用于取**模板** URL 与请求头）。</param>
        /// <param name="scope">沙箱作用域（令牌 / 字节上限）。</param>
        /// <param name="declaredHosts">插件显式声明的主机集合。</param>
        /// <param name="inflightScopeKey">原生在途去重的作用域键（避免跨作用域互相打断）。</param>
        /// <param name="instanceId">发起请求的插件实例 ID（[S02a] 地址预检的本地网络授权主体）。</param>
        private async Task<string> ExecuteNativeAsync(string url, Dictionary<string, string> context,
            PluginExecutionStep step, PluginSandboxScope scope, HashSet<string> declaredHosts, string inflightScopeKey,
            string? instanceId = null)
        {
            // url: native://citycode?province=...
            var uri = new Uri(url);

            // Simple Query Parse
            var args = ParseNativeArgs(uri);

            // [LM-039] 允许目标主机集合：插件**显式声明**的主机（口径同 HTTP 步骤路径）。
            // ★ 不用 `step?.Url` / `step?.Headers`：step 形参声明为非空（唯一调用方传的是非空步骤），
            //   条件访问会把 step 的 null-state 置为"可能为 null"，让下面的传参变成 CS8604 误报。
            var allowedHosts = GetNativeAllowedHosts(step.Url, declaredHosts);

            // [LM-039] 用户可控目标（fallback 等绝对 URL 参数）必须在**请求发出之前**校验。
            foreach (var kv in args)
            {
                if (IsAbsoluteHttpUrl(kv.Value))
                {
                    EnsureNativeTargetAllowed(kv.Value, step.Headers, allowedHosts, declaredHosts);
                }
            }

            // [LM-039] 总时长：原生请求绑定作用域令牌 ⇒ 截止时刻可被中止。
            var nativeToken = scope?.Token ?? System.Threading.CancellationToken.None;
            int maxResponseBytes = EffectiveMaxResponseBytes;

            if (uri.Host.Equals("citycode", StringComparison.OrdinalIgnoreCase))
            {
                string p = args.TryGetValue("province", out var pv) ? pv : "";
                string c = args.TryGetValue("city", out var cv) ? cv : "";
                string d = args.TryGetValue("district", out var dv) ? dv : "";
                return await CityCodeResolver.ResolveAsync(p, c, d, nativeToken, maxResponseBytes).ConfigureAwait(false);
            }
            else if (uri.Host.Equals("crypto", StringComparison.OrdinalIgnoreCase))
            {
                string s = args.TryGetValue("symbol", out var sv) ? sv : "BTC";
                string fb = args.TryGetValue("fallback", out var fv) ? fv : "";
                // ★ 发布租约：原生步骤一定跑在 ExecuteStepWithScopeAsync 的作用域内，
                //   那里已用 EnterStandalonePublication 装好租约（外层已有租约时沿用外层的）⇒ 这里必然非空。
                //   显式守卫而不是 `!`：真为空说明执行上下文被破坏，必须立刻失败，
                //   不能像 null 那样静默跳过"缓存落盘提交"。
                var publication = _publication.Value
                    ?? throw new InvalidOperationException("插件执行缺少发布租约，原生步骤无法落盘。");
                return await CryptoNative.FetchLeasedAsync(s, fb, nativeToken, maxResponseBytes, allowedHosts,
                    inflightScopeKey, publication, instanceId).ConfigureAwait(false);
            }
            else if (uri.Host.Equals("newyear", StringComparison.OrdinalIgnoreCase))
            {
                // [F13] 元旦倒计时**本地兜底**：纯本地计算，不触网 ⇒ 不占并发槽位、不产生响应体。
                // 只按本机日期算"距离元旦还有多少天"，**不推测调休安排**、不冒充法定节假日数据。
                // 时钟可注入（Clock）⇒ 跨年 / 闰年 / 时区可被确定性测试覆盖。
                return NewYearNative.GetCountdownJson(Clock);
            }

            throw new Exception($"Unknown native host: {uri.Host}");
        }

        /// <summary>
        /// [LM-082] 原生在途去重的**作用域键**：**执行作用域标识**（<see cref="PluginSandboxScope.ScopeId"/>）。
        /// <para>★ 口径：按**执行作用域**归并，而不是按**实例 ID**归并 ——
        /// 同一实例的两次执行（两个代次）各有各的作用域标识 ⇒ 它们的在途请求**不共享** ⇒
        /// "一个代次到期"不会连带打断另一个代次正在复用的同一请求。</para>
        /// <para>没有作用域（生产路径不会出现）时用一次性标识 ⇒ 绝不与别的调用共享在途请求
        /// （宁可多发一条，也不得跨作用域互相取消）。</para>
        /// </summary>
        private static string NativeInflightScopeKey(PluginSandboxScope scope)
            => scope?.ScopeId ?? ("no-scope-" + Guid.NewGuid().ToString("N"));

        /// <summary>[LM-039] 解析 native:// URL 的查询参数（键不区分大小写）。</summary>
        private static Dictionary<string, string> ParseNativeArgs(Uri uri)
        {
            var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (uri == null || string.IsNullOrEmpty(uri.Query)) return args;

            var q = uri.Query.TrimStart('?');
            foreach (var part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split(new[] { '=' }, 2);
                if (kv.Length == 2)
                {
                    args[kv[0]] = System.Net.WebUtility.UrlDecode(kv[1]);
                }
            }
            return args;
        }

        /// <summary>
        /// [LM-039] native:// 步骤的**允许目标主机集合**。
        /// <para>口径与 HTTP 步骤路径一致（<see cref="PluginProcessor.GetDeclaredHosts"/>）：
        /// 只认插件**显式声明**（模板里写死）的主机；主机来自模板变量（<c>{{...}}</c>）时<b>不</b>构成声明。</para>
        /// <para>native:// 的 URL 形态是 <c>native://handler?k=v&amp;fallback=https://host/path</c> ——
        /// 内嵌的绝对 URL（<c>fallback</c> 等）同样是插件在模板里写死的目标，
        /// 因此把它们的<b>字面量</b>主机并入允许集合（否则内置插件 <c>Crypto.json</c> 的回退源会被误杀）。
        /// 用户能改的只是路径与查询串，<b>改不动主机</b>。</para>
        /// </summary>
        internal static HashSet<string> GetNativeAllowedHosts(string urlTemplate, HashSet<string> declaredHosts)
        {
            var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (declaredHosts != null)
            {
                foreach (var h in declaredHosts)
                {
                    if (!string.IsNullOrWhiteSpace(h)) hosts.Add(h.Trim());
                }
            }

            foreach (var embedded in ExtractEmbeddedUrls(urlTemplate))
            {
                if (TryExtractLiteralHost(embedded, out var host)) hosts.Add(host);
            }

            return hosts;
        }

        /// <summary>[LM-039] 取出模板里内嵌的绝对 URL（<c>http://</c> / <c>https://</c> 开头）。</summary>
        private static IEnumerable<string> ExtractEmbeddedUrls(string urlTemplate)
            => PluginHostPolicy.EmbeddedHttpUrls(urlTemplate);

        private static bool TryExtractLiteralHost(string url, out string host)
            => PluginHostPolicy.TryGetDeclaredHost(url, out host);

        private static bool IsAbsoluteHttpUrl(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)) return false;
            return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
        }

        /// <summary>
        /// [LM-039] 校验 native 步骤的**用户可控目标**（<c>fallback</c> 等绝对 URL 参数）。
        /// <para>与 HTTP 步骤路径同一口径：目标主机必须在插件**显式声明**的允许集合内；
        /// 带凭据头的步骤额外走 <see cref="PluginSandbox.EnsureCredentialTargetAllowed"/>。</para>
        /// </summary>
        // ★ headers 可空：步骤级请求头（PluginExecutionStep.Headers）本身可空，
        //   函数体里 `headers != null` 就是为此准备的判空（无请求头 = 不带凭据）。
        private static void EnsureNativeTargetAllowed(string targetUrl, Dictionary<string, string>? headers,
            HashSet<string> allowedHosts, HashSet<string> declaredHosts)
        {
            string host = PluginHostPolicy.RequireHttpHost(targetUrl);
            if (string.IsNullOrEmpty(host) || !HostInAllowedSet(host, allowedHosts))
            {
                throw new PluginSandboxException(
                    PluginSandboxReasons.CredentialTargetNotAllowed,
                    $"原生步骤的目标主机 '{host}' 不在插件显式声明的允许目标集合内，请求未发出");
            }

            // 带凭据的原生步骤：与 HTTP 步骤路径**同一口径** —— 凭据只允许发往声明的主机。
            if (headers != null && PluginSandbox.HasCredentialHeader(headers))
            {
                PluginSandbox.EnsureCredentialTargetAllowed(targetUrl, headers, declaredHosts);
            }
        }

        /// <summary>主机是否在允许集合内（忽略端口、大小写不敏感）。</summary>
        private static bool HostInAllowedSet(string host, IEnumerable<string> allowedHosts)
            => PluginHostPolicy.HostInSet(host, allowedHosts);

        private const int DefaultMaxResponseBytes = 8 * 1024 * 1024;

        /// <summary>
        /// [LM-003a] 响应体字节上限（实例级）。设为 &lt;= 0 时回落到默认值。
        /// </summary>
        private int _maxResponseBytes = DefaultMaxResponseBytes;

        /// <summary>
        /// 唯一的 HTTP 出网点。
        /// <para>[LM-009] 这里接入沙箱：</para>
        /// <list type="bullet">
        /// <item><b>凭据目标校验</b>：带凭据的请求只允许发往插件**显式声明**的主机，
        /// 校验发生在**请求发出之前** —— 不通过时请求根本不会被发出，凭据不会外泄。</item>
        /// <item><b>并发闸门</b>：占用进程级槽位（<see cref="PluginSandboxLimits.MaxConcurrentRequests"/>），
        /// 槽位在请求发出**之前**占用，因此闸门限的是"在途请求数"。</item>
        /// <item><b>总时长</b>：网络等待受作用域令牌约束（到期可中止 HTTP 等待）。</item>
        /// <item><b>响应体字节上限</b>：见 <see cref="EffectiveMaxResponseBytes"/>。</item>
        /// </list>
        /// <para>[LM-045] <b>重定向</b>：自动重定向已关闭（见 <see cref="InitializeDefaultClient"/> 与
        /// <see cref="GetClient"/>），重定向由本方法**逐跳**处理：每一跳都重建请求、**逐跳复核目标主机**。
        /// 复核不通过时**该跳请求根本不发出**（凭据不外泄，未声明主机的响应也不进入流水线）。</para>
        /// </summary>
        /// <param name="scope">沙箱作用域；为 null 表示不在沙箱内（仅兼容旧的直调路径）。</param>
        /// <param name="allowedHosts">插件显式声明的目标主机集合；为 null 表示无声明上下文（不做凭据校验）。</param>
        /// <param name="scopeCancelsRequest">是否让作用域令牌中止本请求。
        /// 共享在途请求必须传 false（C1 契约：取消一个等待者不得取消共享任务）。</param>
        // ★ proxy / scope / allowedHosts 是**可选参数**（默认值就是 null）：
        //   如实标成可空，调用侧与函数体都已按"可能没有"处理（proxy 空串=无代理；
        //   scope 为空=不绑作用域令牌；allowedHosts 为空=无声明上下文，不做凭据校验）。
        // ★ encoding 可空：来源是插件 JSON 里的 "response_encoding"，JSON 显式写 null 时
        //   反序列化会真的给出 null ⇒ 函数体的 `encoding?.ToLower() == "gbk"` 是必要的空值保护。
        private async Task<string> FetchRawAsync(string methodStr, string url, string body, Dictionary<string, string> headers, string? encoding, System.Threading.CancellationToken token, string? proxy = null, PluginSandboxScope? scope = null, HashSet<string>? allowedHosts = null, bool scopeCancelsRequest = true, string? instanceId = null)
        {
            PluginHostPolicy.RequireHttpHost(url);
            // 方法解析：**只支持 GET / POST / HEAD**，其余一律回落 GET（既有行为，逐字不变）。
            // ★ LM-081 的判据对齐**不**扩大插件可发的方法面：第三方插件仍只能发
            //   GET / POST / HEAD（插件市场里的插件是第三方代码，扩大方法面属于需要
            //   单独评估与授权的安全变更，不搭车进缺陷修复）。
            HttpMethod method = HttpMethod.Get;
            if (methodStr?.ToUpper() == "POST") method = HttpMethod.Post;
            else if (methodStr?.ToUpper() == "HEAD") method = HttpMethod.Head;

            // Log($"[Start] {method} {url} Proxy:{proxy ?? "None"}");

            // [LM-009] 凭据目标校验：**必须在请求发出之前**。
            // 目标主机不在插件显式声明集合内 ⇒ 直接拒绝，请求不会被发出，凭据不会发送。
            // [S02a] "是否允许发请求"与"是否允许带凭据"分离：**不带凭据**的首跳同样
            // 必须落在声明/授权集合内（EnsureRequestTargetAllowed 自带 allowedHosts 判空，
            // 与调用侧检查同构，此处是共享在途创建者路径的兜底复核）。
            // ★ 顺序：凭据校验先于请求校验 —— 带凭据且目标未声明时保持既有
            // CredentialTargetNotAllowed 原因码合同；请求校验兜底无凭据场景。
            if (allowedHosts != null)
            {
                PluginSandbox.EnsureCredentialTargetAllowed(url, headers, allowedHosts);
                PluginSandbox.EnsureRequestTargetAllowed(url, allowedHosts);
            }

            // [LM-045] 逐跳复核所需的两组事实：
            //   · 是否带凭据（带凭据 ⇒ 每一跳都必须落在**声明主机集合**内，凭据不得随跳转外泄）；
            //   · 不带凭据时的允许集合 = 声明主机集合 ∪ {原始直连目标主机}。
            bool hasCredential = PluginSandbox.HasCredentialHeader(headers);
            HashSet<string> hopAllowedHosts = BuildHopAllowedHosts(allowedHosts, url, hasCredential);

            // ★ proxy 可空（可选参数）：无代理时用空串交给 GetClient ——
            //   GetClient 体内用 string.IsNullOrEmpty 判空，对 null 与 "" 的处理逐字相同。
            //   [S02a] instanceId 用于插件显式代理的用户确认闸门。
            var client = GetClient(proxy ?? string.Empty, instanceId);
            int generation = GetClientGeneration();
            try
            {
                // [LM-003a] 响应必须被释放；正文读取有字节上限。
                // 用 ResponseHeadersRead + 自己的期限，使"正文读取"仍在客户端超时预算内
                // （HttpClient.Timeout 只覆盖到响应头，因此这里用同长的链接令牌补齐总期限，
                //  用户可见的超时语义不变）。
                // [LM-045] 该期限覆盖**整条重定向链**（链接令牌在循环外创建）。
                using var deadline = new CancellationTokenSource(client.Timeout);

                // [LM-009] 作用域令牌：单次执行总时长到期时可中止 HTTP 等待
                // （不再只受 client.Timeout 的 10 s 约束）。
                // 共享在途请求不绑定作用域令牌（C1 契约），由等待者侧负责放弃等待。
                var scopeToken = (scope != null && scopeCancelsRequest) ? scope.Token : System.Threading.CancellationToken.None;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token, scopeToken);

                // [LM-009] 并发槽位：只占**一个**槽位（作用域内的闸门），不在外层重复占用。
                // [LM-045] 槽位覆盖**整条重定向链**：循环**前**获取一次、链结束后释放（不逐跳获取/释放）。
                // ★ 槽位可空：没有作用域时**不占**槽位（不获取）⇒ 变量必须允许 null。
                IDisposable? slot = null;
                try
                {
                    if (scope != null)
                    {
                        var slotToken = scopeCancelsRequest ? scope.Token : System.Threading.CancellationToken.None;
                        slot = await PluginSandbox.AcquireRequestSlotAsync(slotToken);
                    }

                    // [LM-045] 逐跳跟随重定向（镜像 PluginMarket.DownloadBytesAsync 这个仓内同构先例）：
                    // 自动重定向已关闭 ⇒ 每一跳都由本循环显式发起、显式复核目标主机。
                    // ★ current 可空：URL 解析失败时就是 null（此时按"没有基址"处理，
                    //   相对 Location 会在下面被拒绝）。
                    Uri? current = null;
                    Uri.TryCreate(url, UriKind.Absolute, out current);
                    string requestTarget = url;          // 首跳用原始字符串（与既有行为一致）
                    HttpMethod currentMethod = method;
                    string currentBody = body;

                    for (int hop = 0; ; hop++)
                    {
                        // [LM-045] 本跳目标复核：**不通过 ⇒ 这一跳请求根本不发出**。
                        if (current != null)
                        {
                            EnsureHopTargetAllowed(current, allowedHosts, hopAllowedHosts, headers, hasCredential);

                            // [S02a] 连接前地址预检：解析 + 整组分类判定，**每一跳重做**
                            // （重定向跳与首跳同一策略；重定向到内网/元数据地址在发送前拒绝）。
                            await PluginAddressPreflight.EnsureAddressPolicyAsync(current, proxy, instanceId, linked.Token);
                        }

                        // 每一跳都**重建**请求（StringContent 正文不可复用）。
                        using var request = new HttpRequestMessage(currentMethod, requestTarget);
                        if (currentMethod == HttpMethod.Post && !string.IsNullOrEmpty(currentBody))
                        {
                            request.Content = new StringContent(currentBody, Encoding.UTF8, "application/json");
                        }
                        // ★ 不再判 `headers != null`：headers 形参声明为非空，
                        //   两个调用点传的都是 ResolveHeaders 的结果（恒非 null 集合）⇒ 该判空是死代码。
                        //   而且它位于**循环体内**，循环回边合并会把 headers 的 null-state
                        //   置为"可能为 null"，导致上一行 EnsureHopTargetAllowed 的传参变成 CS8604 误报。
                        foreach (var h in headers) request.Headers.TryAddWithoutValidation(h.Key, h.Value);

                        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
                        // Log($"[End] {url} Status:{response.StatusCode}");

                        if (!IsRedirectStatus(response.StatusCode))
                        {
                            // [Fix] Enforce success status code to prevent caching error pages (e.g. 404/500 HTML)
                            response.EnsureSuccessStatusCode();

                            // [Optimization] HEAD request optimization
                            if (currentMethod == HttpMethod.Head) return "";

                            return await ReadBodyWithLimitAsync(response, encoding, linked.Token);
                        }

                        // [LM-045] 重定向：跳数上限 → Location → 目标解析 → scheme/降级复核 → 方法语义。
                        if (hop >= MaxRedirectHops)
                        {
                            throw new PluginSandboxException(
                                PluginSandboxReasons.RedirectLimit,
                                $"重定向次数超过上限（{MaxRedirectHops} 次）");
                        }

                        var location = response.Headers.Location;
                        if (location == null)
                        {
                            throw new PluginSandboxException(
                                PluginSandboxReasons.RedirectTargetNotAllowed,
                                "重定向响应没有 Location 头，重定向链终止");
                        }

                        // 相对 Location ⇒ 以当前 URI 解析；绝对 Location 直接采用。
                        PluginHostPolicy.ValidateRedirectLocation(location, current);
                        Uri next;
                        if (location.IsAbsoluteUri) next = location;
                        else if (current != null) next = new Uri(current, location);
                        else
                        {
                            throw new PluginSandboxException(
                                PluginSandboxReasons.RedirectTargetNotAllowed,
                                "相对 Location 缺少基准 URI，重定向链终止");
                        }

                        EnsureRedirectSchemeAllowed(current, next);

                        // [LM-045][LM-081] 方法/正文语义（严格对齐 .NET 原生重定向的**逐状态码**实测）：
                        //   301/302 ⇒ **只有 POST** 被降级为 GET（并丢弃正文）；
                        //              PUT / DELETE / HEAD 等其他方法**保持原方法与正文**；
                        //   303     ⇒ **非 GET/HEAD** 一律降级为 GET（并丢弃正文）；GET/HEAD 保持；
                        //   307/308 ⇒ 全部保持原方法与正文。
                        // 修复前只看状态码 ⇒ HEAD 也被改写；第一次修复仍把 301/302 上的
                        // PUT / DELETE 改写掉 ⇒ 两者都是"自称与 .NET 一致而实际不一致"的同一类残留。
                        if (RewritesMethodOnRedirect(response.StatusCode, currentMethod))
                        {
                            currentMethod = HttpMethod.Get;
                            // ★ 丢弃正文用空串表示：currentBody 的唯一消费点是
                            //   `!string.IsNullOrEmpty(currentBody)` —— null 与 "" 在那里逐字等价（都表示"没有正文"）。
                            currentBody = string.Empty;
                        }

                        current = next;
                        requestTarget = next.AbsoluteUri;
                    }
                }
                finally
                {
                    slot?.Dispose();
                }
            }
            catch (OperationCanceledException) when (scope != null && scopeCancelsRequest && scope.Token.IsCancellationRequested && !token.IsCancellationRequested)
            {
                // [LM-009] 单次执行总时长到期 → 明确失败（带原因码），不是普通取消。
                // 判据用**令牌状态**而不是墙钟（scope.IsExpired）：令牌定时器可能比墙钟 deadline
                // 早一瞬触发，用墙钟会漏判。共享在途请求不绑作用域令牌，由等待者侧判定。
                throw new PluginSandboxException(
                    PluginSandboxReasons.DeadlineExceeded,
                    $"单次执行总时长超过上限（{PluginSandboxLimits.MaxExecutionDurationMs} ms）");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // 调用方主动取消：保持取消语义原样上抛（不归类为客户端被替换）。
                Debug.WriteLine($"[Cancel] {url}");
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Error] {url} {ex.Message}");
                // Log($"[Error] {url} {ex.Message}");

                // [C5 #3] 客户端被重置/释放导致的中止：**走普通异常路径**返回给等待者，
                // 只补一个可诊断分类，绝不触发递归重置、绝不放大成重置风暴。
                if (GetClientGeneration() != generation)
                {
                    throw new PluginClientDisposedException(url, ex);
                }
                throw;
            }
        }

        // ==========================================================
        // [LM-045] 重定向：逐跳处理所需的常量与判定
        // ==========================================================

        /// <summary>
        /// [LM-045] 单次请求允许的**最大重定向跳数**。
        /// <para>与仓内同构先例 <c>PluginMarket.MaxDownloadRedirects</c>（= 5）对齐。</para>
        /// </summary>
        private const int MaxRedirectHops = 5;

        /// <summary>[LM-045] 是否是重定向状态码（301 / 302 / 303 / 307 / 308）。</summary>
        private static bool IsRedirectStatus(System.Net.HttpStatusCode status)
            => status == System.Net.HttpStatusCode.MovedPermanently
               || status == System.Net.HttpStatusCode.Found
               || status == System.Net.HttpStatusCode.SeeOther
               || status == System.Net.HttpStatusCode.TemporaryRedirect
               || status == System.Net.HttpStatusCode.PermanentRedirect;

        /// <summary>
        /// [LM-045][LM-081] 该重定向状态码是否**改写方法**。
        /// <para>★ 口径 = .NET 原生重定向的**本机实测**、**逐状态码**
        /// （.NET SDK 8.0.426，裸 TcpListener 自写 HTTP/1.1 响应，只监听回环）：
        /// <list type="bullet">
        /// <item><b>301 / 302</b>：<b>只有 POST</b> 被降级为 GET（并丢弃正文）；
        /// <b>PUT / DELETE / HEAD 等其他方法一律保持原方法</b>（正文也保留并重发）。</item>
        /// <item><b>303</b>：<b>非 GET / HEAD</b> 的方法一律降级为 GET（并丢弃正文）；
        /// GET / HEAD 保持。</item>
        /// <item><b>307 / 308</b>：全部方法保持原方法与正文。</item>
        /// </list>
        /// </para>
        /// <para>★ 修复历史（同一缺陷的两轮残留）：
        /// ① 原实现**只看状态码** ⇒ HEAD 也被改成 GET（LM-081 首发缺陷）；
        /// ② 第一次修复放宽成"非 GET/HEAD 即降级" ⇒ 301/302 上的 PUT / DELETE 仍被改写掉
        /// （主审补测 .NET 原生后发现）—— 两者都是"自称与 .NET 一致而实际不一致"的同一类残留。</para>
        /// </summary>
        private static bool RewritesMethodOnRedirect(System.Net.HttpStatusCode status, HttpMethod currentMethod)
        {
            // 301 / 302：只有 POST 被降级为 GET（并丢弃正文）；其他方法保持原方法与正文。
            if (status == System.Net.HttpStatusCode.MovedPermanently ||
                status == System.Net.HttpStatusCode.Found)
            {
                return currentMethod == HttpMethod.Post;
            }

            // 303：非 GET / HEAD 一律降级为 GET（并丢弃正文）。
            if (status == System.Net.HttpStatusCode.SeeOther)
            {
                return currentMethod != HttpMethod.Get && currentMethod != HttpMethod.Head;
            }

            // 307 / 308：全部保持原方法与正文。
            return false;
        }

        /// <summary>
        /// [LM-045] 逐跳复核用的**允许主机集合**。
        /// <para>· <b>带凭据</b>：只保留插件**显式声明**的主机（凭据不得随重定向外泄，
        /// "原始直连目标主机"这一例外**不适用**）。</para>
        /// <para>· <b>不带凭据</b>：声明主机集合 ∪ {原始直连目标主机} ——
        /// 后者让**同主机**重定向（换路径 / 换查询串 / http→https 升级）继续可用。</para>
        /// </summary>
        // ★ declaredHosts 可空：函数体第一件事就是 `if (declaredHosts != null)`（无声明上下文即不额外收紧），
        //   而调用方传的 allowedHosts 允许为 null（= 无声明上下文）⇒ 如实标成可空。
        private static HashSet<string> BuildHopAllowedHosts(HashSet<string>? declaredHosts, string directUrl, bool hasCredential)
        {
            var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (declaredHosts != null)
            {
                foreach (var h in declaredHosts)
                {
                    if (!string.IsNullOrWhiteSpace(h)) hosts.Add(h.Trim());
                }
            }

            if (!hasCredential)
            {
                if (Uri.TryCreate((directUrl ?? "").Trim(), UriKind.Absolute, out var direct) && !string.IsNullOrEmpty(direct.Host))
                {
                    hosts.Add(PluginHostPolicy.RequireHttpHost(directUrl));
                }
            }

            return hosts;
        }

        /// <summary>
        /// [LM-045] **逐跳**复核目标主机。不通过 ⇒ **该跳请求根本不发出**。
        /// <list type="bullet">
        /// <item><b>带凭据</b>：每一跳都必须在**声明主机集合**内 ⇒ 失败原因为
        /// <see cref="PluginSandboxReasons.CredentialTargetNotAllowed"/>（凭据未发送）。</item>
        /// <item><b>不带凭据</b>：每一跳都必须在（声明主机集合 ∪ {原始直连目标主机}）内 ⇒
        /// 失败原因为 <see cref="PluginSandboxReasons.RedirectTargetNotAllowed"/>。</item>
        /// </list>
        /// <para>无声明上下文（<paramref name="declaredHosts"/> 为 null）时不做主机复核
        /// —— 与既有"无声明上下文即不做凭据校验"的口径保持一致。</para>
        /// </summary>
        // ★ target / declaredHosts 可空：函数体开头就是 `if (target == null) return;`
        //   与 `if (declaredHosts == null) return;`（无声明上下文即不做主机复核）⇒ 如实标成可空。
        private static void EnsureHopTargetAllowed(Uri? target, HashSet<string>? declaredHosts, HashSet<string> hopAllowedHosts,
            Dictionary<string, string> headers, bool hasCredential)
        {
            if (target == null) return;
            string host = PluginHostPolicy.RequireHttpHost(target.OriginalString, PluginSandboxReasons.RedirectTargetNotAllowed);
            if (declaredHosts == null) return;
            if (string.IsNullOrEmpty(host)) return;

            if (hasCredential)
            {
                // 带凭据：与首跳同一原语、同一口径 —— 每一跳都必须在声明主机集合内。
                PluginSandbox.EnsureCredentialTargetAllowed(target.OriginalString, headers, declaredHosts);
                return;
            }

            if (!HostInAllowedSet(host, hopAllowedHosts))
            {
                throw new PluginSandboxException(
                    PluginSandboxReasons.RedirectTargetNotAllowed,
                    $"重定向目标主机 '{host}' 不在允许的目标集合内，该跳请求未发出");
            }
        }

        /// <summary>
        /// [LM-045] 重定向目标的**协议**复核：必须仍是 http/https，且**不允许 https → http 降级**。
        /// <para>降级意味着凭据 / 正文会从加密信道掉到明文信道 ⇒ 直接终止重定向链。</para>
        /// </summary>
        // ★ current / next 可空：函数体本来就用 `next?.Scheme ?? ""` 与 `current != null` 判空
        //   （缺基址 / 缺目标 URI 都要能安全处理）⇒ 如实标成可空，行为不变。
        private static void EnsureRedirectSchemeAllowed(Uri? current, Uri? next)
        {
            string scheme = next?.Scheme ?? "";
            bool isHttp = string.Equals(scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
            bool isHttps = string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

            if (!isHttp && !isHttps)
            {
                throw new PluginSandboxException(
                    PluginSandboxReasons.RedirectTargetNotAllowed,
                    $"重定向目标的协议 '{scheme}' 不是 http/https，重定向链终止");
            }

            if (current != null && isHttp &&
                string.Equals(current.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new PluginSandboxException(
                    PluginSandboxReasons.RedirectTargetNotAllowed,
                    "重定向把请求从 https 降级到 http，重定向链终止");
            }
        }

        /// <summary>
        /// [LM-009] **生效**的响应体字节上限 = min(实例级上限, 沙箱硬天花板)。
        /// <para>沙箱是硬天花板：实例级配置可以更严（如 1024 字节），但**不能突破**
        /// <see cref="PluginSandboxLimits.MaxResponseBytes"/>（2 MiB）。
        /// 实例级上限（LM-003a，用户可配）先触发时仍抛
        /// <see cref="PluginResponseTooLargeException"/>，沙箱上限触发时抛同一个异常类型
        /// （它继承自 <see cref="PluginSandboxException"/>），两条路径的原因码口径一致。</para>
        /// </summary>
        private int EffectiveMaxResponseBytes
        {
            get
            {
                int instanceLimit = _maxResponseBytes > 0 ? _maxResponseBytes : DefaultMaxResponseBytes;
                return Math.Min(instanceLimit, PluginSandboxLimits.MaxResponseBytes);
            }
        }

        /// <summary>
        /// [LM-003a] 带**字节上限**的正文读取。
        /// <list type="bullet">
        /// <item>声明长度已知且超限 → 立即明确失败（不截断、不静默丢数据）。</item>
        /// <item>边读边计数，实际字节数超限 → 同样明确失败。</item>
        /// <item>超限时 <see cref="HttpResponseMessage"/> 仍由 using 释放 → 连接被归还，不会泄漏。</item>
        /// </list>
        /// <para>[LM-009] 上限取 <see cref="EffectiveMaxResponseBytes"/>（实例级与沙箱取 min）。</para>
        /// </summary>
        private void EvictOldestStepCacheEntries(int maxRemove)
        {
            if (_stepCache.Count <= 100 || maxRemove <= 0) return;

            var oldest = new List<(string Key, DateTime Timestamp)>(maxRemove);
            foreach (var kv in _stepCache)
            {
                if (oldest.Count < maxRemove)
                {
                    oldest.Add((kv.Key, kv.Value.Timestamp));
                }
                else
                {
                    int newestIdx = 0;
                    for (int i = 1; i < oldest.Count; i++)
                    {
                        if (oldest[i].Timestamp > oldest[newestIdx].Timestamp) newestIdx = i;
                    }
                    if (kv.Value.Timestamp < oldest[newestIdx].Timestamp)
                    {
                        oldest[newestIdx] = (kv.Key, kv.Value.Timestamp);
                    }
                }
            }

            for (int i = 0; i < oldest.Count; i++)
            {
                _stepCache.TryRemove(oldest[i].Key, out _);
            }
        }

        private async Task<string> ReadBodyWithLimitAsync(HttpResponseMessage response, string? encoding, CancellationToken token)
        {
            int limit = EffectiveMaxResponseBytes;
            string? url = response.RequestMessage?.RequestUri?.ToString();

            long? declared = response.Content.Headers.ContentLength;
            if (declared.HasValue && declared.Value > limit)
            {
                throw new PluginResponseTooLargeException(url, declared.Value, limit);
            }

            using var stream = await response.Content.ReadAsStreamAsync(token);
            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(8192);
            int initialCapacity = declared is > 0 and <= 65536 ? (int)declared.Value : 0;
            using var ms = new MemoryStream(initialCapacity);
            long total = 0;
            try
            {
                while (true)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token);
                    if (read <= 0) break;
                    total += read;
                    if (total > limit)
                    {
                        throw new PluginResponseTooLargeException(url, total, limit);
                    }
                    ms.Write(buffer, 0, read);
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }

            return DecodeResponseBody(ms, encoding);
        }

        private static string DecodeResponseBody(MemoryStream ms, string? encoding)
        {
            ReadOnlySpan<byte> span = ms.GetBuffer().AsSpan(0, (int)ms.Length);
            if (string.Equals(encoding, "gbk", StringComparison.OrdinalIgnoreCase))
            {
                return Encoding.GetEncoding("GBK").GetString(span);
            }
            return Encoding.UTF8.GetString(span);
        }

        private void ParseAndExtract(string resultRaw, Dictionary<string, string> extractRules, Dictionary<string, string> context, string format = "json")
        {
            if (extractRules == null || extractRules.Count == 0) return;

            string json = resultRaw.Trim();
            string fmt = format?.ToLower() ?? "json";
            
            if (fmt == "jsonp")
            {
                if (json.StartsWith("(") && json.EndsWith(")"))
                {
                    json = json.Substring(1, json.Length - 2);
                }
            }
            
            if (fmt == "json" || fmt == "jsonp")
            {
                if (json.StartsWith("{") || json.StartsWith("["))
                {
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    foreach (var kv in extractRules)
                    {
                        // Support dynamic paths like "rates.{{to}}"
                        string resolvedPath = PluginProcessor.ResolveTemplate(kv.Value, context);
                        context[kv.Key] = PluginProcessor.ExtractJsonValue(root, resolvedPath);
                    }
                }
            }
            else if (fmt == "text")
            {
                foreach (var kv in extractRules)
                {
                    if (kv.Value == "$")
                    {
                        context[kv.Key] = resultRaw;
                    }
                }
            }
        }

        private Action PrepareOutputs(PluginInstanceConfig inst, PluginTemplate tmpl,
            Dictionary<string, string> inputs, string keySuffix)
        {
            var values = new List<KeyValuePair<string, string>>(tmpl.Outputs.Count * 5);
            List<KeyValuePair<string, LiteMonitor.Core.PluginVisualState>>? visuals = null;
            List<KeyValuePair<string, PluginOutputKeys>>? newKeys = null;
            foreach (var output in tmpl.Outputs)
            {
                string cacheLookupKey = keySuffix + "." + output.Key;
                PluginOutputKeys prepared;
                string item;
                if (inst.KeyCache.TryGetValue(cacheLookupKey, out PluginOutputKeys? cachedKeys))
                {
                    prepared = cachedKeys;
                    item = PluginConstants.DASH_PREFIX + prepared.InjectKey;
                }
                else
                {
                    string raw = inst.Id + cacheLookupKey;
                    item = PluginConstants.DASH_PREFIX + raw;
                    prepared = new PluginOutputKeys
                    {
                        InjectKey = raw, InjectColorKey = raw + ".Color", InjectUnitKey = raw + ".Unit",
                        PropLabelKey = "PROP.Label." + item, PropShortKey = "PROP.ShortLabel." + item
                    };
                    (newKeys ??= new List<KeyValuePair<string, PluginOutputKeys>>()).Add(new KeyValuePair<string, PluginOutputKeys>(cacheLookupKey, prepared));
                }

                string value = PluginProcessor.ResolveTemplate(output.Format, inputs);
                values.Add(new(prepared.InjectKey, string.IsNullOrEmpty(value) ? PluginConstants.STATUS_EMPTY : value));
                string? resolvedColor = null;
                if (!string.IsNullOrEmpty(output.Color))
                {
                    resolvedColor = PluginProcessor.ResolveTemplate(output.Color, inputs);
                    values.Add(new(prepared.InjectColorKey, resolvedColor));
                }
                if (!string.IsNullOrEmpty(output.Unit))
                    values.Add(new(prepared.InjectUnitKey, PluginProcessor.ResolveTemplate(output.Unit, inputs)));
                if (TryBuildPluginVisualState(output, inputs, value, resolvedColor, out var visualState))
                {
                    (visuals ??= new List<KeyValuePair<string, LiteMonitor.Core.PluginVisualState>>())
                        .Add(new KeyValuePair<string, LiteMonitor.Core.PluginVisualState>(prepared.InjectKey, visualState));
                    if (string.IsNullOrEmpty(resolvedColor) && visualState.ColorStateOverride.HasValue)
                    {
                        values.Add(new(prepared.InjectColorKey, visualState.ColorStateOverride.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    }
                }
                PrepareLabels(tmpl, output, inputs, item, values);
            }
            return () =>
            {
                if (newKeys != null)
                {
                    foreach (var key in newKeys) inst.KeyCache.TryAdd(key.Key, key.Value);
                }
                foreach (var value in values)
                    if (InfoService.Instance.GetValue(value.Key) != value.Value)
                        InfoService.Instance.InjectValue(value.Key, value.Value);
                if (visuals != null)
                {
                    foreach (var visual in visuals)
                    {
                        LiteMonitor.Plugins.PluginVisualStateStore.Instance.SetState(visual.Key, visual.Value);
                    }
                }
            };
        }

        private static bool TryBuildPluginVisualState(
            PluginOutput output,
            Dictionary<string, string> inputs,
            string resolvedFormattedValue,
            string? resolvedColor,
            out LiteMonitor.Core.PluginVisualState state)
        {
            bool hasVizMetadata =
                !string.IsNullOrWhiteSpace(output.Viz) ||
                !string.IsNullOrWhiteSpace(output.ValueTemplate) ||
                !string.IsNullOrWhiteSpace(output.RatioTemplate) ||
                output.Min.HasValue ||
                output.Max.HasValue ||
                output.Sparkline ||
                output.Thresholds is not null;
            if (!hasVizMetadata)
            {
                state = default;
                return false;
            }

            var style = LiteMonitor.Core.PluginVisualState.ParseStyle(output.Viz);
            double? numericValue = TryParseTemplateNumber(output.ValueTemplate, inputs)
                ?? TryParseLeadingNumber(resolvedFormattedValue);
            double? rawRatio = TryParseTemplateNumber(output.RatioTemplate, inputs);
            double? normalizedRatio = null;
            if (rawRatio.HasValue && double.IsFinite(rawRatio.Value))
            {
                normalizedRatio = rawRatio.Value > 1.0 && rawRatio.Value <= 100.0
                    ? Math.Clamp(rawRatio.Value / 100.0, 0.0, 1.0)
                    : Math.Clamp(rawRatio.Value, 0.0, 1.0);
            }
            else if (numericValue.HasValue &&
                     output.Min.HasValue && output.Max.HasValue &&
                     double.IsFinite(output.Min.Value) && double.IsFinite(output.Max.Value) &&
                     output.Max.Value > output.Min.Value)
            {
                normalizedRatio = Math.Clamp((numericValue.Value - output.Min.Value) / (output.Max.Value - output.Min.Value), 0.0, 1.0);
            }
            else if (numericValue.HasValue &&
                     style is LiteMonitor.Core.MetricVisualStyle.Bar or LiteMonitor.Core.MetricVisualStyle.Ring &&
                     numericValue.Value is >= 0.0 and <= 100.0)
            {
                normalizedRatio = Math.Clamp(numericValue.Value / 100.0, 0.0, 1.0);
            }

            int? colorOverride = null;
            if (!string.IsNullOrWhiteSpace(resolvedColor) && int.TryParse(resolvedColor, out int explicitColor))
            {
                colorOverride = explicitColor;
            }
            else if (output.Thresholds is { } th && numericValue.HasValue)
            {
                double v = numericValue.Value;
                if (th.Invert)
                {
                    if (th.Crit.HasValue && v <= th.Crit.Value) colorOverride = 2;
                    else if (th.Warn.HasValue && v <= th.Warn.Value) colorOverride = 1;
                    else colorOverride = 0;
                }
                else
                {
                    if (th.Crit.HasValue && v >= th.Crit.Value) colorOverride = 2;
                    else if (th.Warn.HasValue && v >= th.Warn.Value) colorOverride = 1;
                    else colorOverride = 0;
                }
            }

            state = new LiteMonitor.Core.PluginVisualState(
                style,
                numericValue,
                normalizedRatio,
                output.Min,
                output.Max,
                output.Sparkline,
                colorOverride);
            return true;
        }

        private static double? TryParseTemplateNumber(string? template, Dictionary<string, string> inputs)
        {
            if (string.IsNullOrWhiteSpace(template)) return null;
            string resolved = PluginProcessor.ResolveTemplate(template, inputs);
            return TryParseLeadingNumber(resolved);
        }

        private static double? TryParseLeadingNumber(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            string trimmed = text.Trim();
            if (double.TryParse(trimmed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double direct) &&
                double.IsFinite(direct))
            {
                return direct;
            }

            int start = -1;
            int end = -1;
            bool seenDot = false;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (start < 0)
                {
                    if (char.IsDigit(c) || c == '-' || c == '+')
                    {
                        start = i;
                        end = i + 1;
                    }
                }
                else
                {
                    if (char.IsDigit(c))
                    {
                        end = i + 1;
                    }
                    else if (c == '.' && !seenDot)
                    {
                        seenDot = true;
                        end = i + 1;
                    }
                    else
                    {
                        break;
                    }
                }
            }

            if (start >= 0 && end > start &&
                double.TryParse(trimmed.AsSpan(start, end - start), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double extracted) &&
                double.IsFinite(extracted))
            {
                return extracted;
            }

            return null;
        }

        private static void PrepareLabels(PluginTemplate tmpl, PluginOutput output,
            Dictionary<string, string> inputs, string itemKey, List<KeyValuePair<string, string>> values)
        {
            string pattern = !string.IsNullOrEmpty(output.Label) ? PluginI18n.Pick(output.Label, output.LabelEn)
                : PluginI18n.Pick(tmpl.Meta.Name, tmpl.Meta.NameEn) + " " + output.Key;
            string name = PluginProcessor.ResolveTemplate(pattern, inputs);
            string shortName = PluginProcessor.ResolveTemplate(PluginI18n.Pick(output.ShortLabel ?? "", output.ShortLabelEn ?? ""), inputs);
            foreach (var input in tmpl.Inputs ?? new List<PluginInput>())
            {
                if (inputs.ContainsKey(input.Key)) continue;
                name = name.Replace("{{" + input.Key + "}}", input.DefaultValue);
                shortName = shortName.Replace("{{" + input.Key + "}}", input.DefaultValue);
            }
            values.Add(new("PROP.Label." + itemKey, name));
            values.Add(new("PROP.ShortLabel." + itemKey, shortName));
        }

        private async Task PublishExecutionErrorAsync(PluginInstanceConfig inst, PluginTemplate tmpl,
            Dictionary<string, string> inputs, string keySuffix, Exception error)
        {
            var values = new List<KeyValuePair<string, string>>();
            foreach (var output in tmpl.Outputs ?? new List<PluginOutput>())
            {
                string raw = inst.Id + keySuffix + "." + output.Key;
                values.Add(new(raw, PluginConstants.STATUS_ERROR));
                try { PrepareLabels(tmpl, output, inputs, PluginConstants.DASH_PREFIX + raw, values); }
                catch
                {
                    string label = !string.IsNullOrEmpty(output.Label)
                        ? PluginI18n.Pick(output.Label, output.LabelEn)
                        : PluginI18n.Pick(tmpl.Meta.Name, tmpl.Meta.NameEn) + " " + output.Key;
                    values.Add(new("PROP.Label." + PluginConstants.DASH_PREFIX + raw, label));
                }
            }
            await PreparePublicationAsync(inst.Id, "error").ConfigureAwait(false);
            CommitPublication(() =>
            {
                foreach (var value in values) InfoService.Instance.InjectValue(value.Key, value.Value);
            });
            System.Diagnostics.Debug.WriteLine($"Plugin exec error ({inst.Id}): {error.Message}");
        }

        // ★ headers 可空（步骤级请求头本身可空）；**返回非 null**：
        //   没有请求头时返回空集合而不是 null —— 下游对"null 头"与"空头"的处理逐字相同
        //   （HasCredentialHeader / EnsureCredentialTargetAllowed / EnsureNativeTargetAllowed /
        //   FetchRawAsync 的逐跳复核 / SortHeaders 的摘要输入：null 与空集合都表示"没有请求头"），
        //   归一化成空集合后，下游那些声明为非空的形参不必再加判空，行为与摘要都不变。
        private Dictionary<string, string> ResolveHeaders(Dictionary<string, string>? headers, Dictionary<string, string> context)
        {
            if (headers == null || headers.Count == 0) return new Dictionary<string, string>();
            var resolved = new Dictionary<string, string>();
            foreach (var kv in headers)
            {
                resolved[kv.Key] = PluginProcessor.ResolveTemplate(kv.Value, context);
            }
            return resolved;
        }

        // =====================================================================
        // [C1] 请求身份
        // =====================================================================

        /// <summary>
        /// 请求身份（C1）。
        /// <para>维度分两类：</para>
        /// <list type="bullet">
        /// <item><b>路由维度</b>：实例ID / 目标索引 / 步骤ID —— 沿用现行键里已有的三个维度，
        /// **不**参与摘要计算（否则会与缓存键里的实例前缀重复编码）。</item>
        /// <item><b>响应维度</b>：方法 / 规范化URL / 请求体 / 全部步骤级Header / 代理 / 响应编码 ——
        /// 这些决定服务端返回什么，全部进入摘要。</item>
        /// </list>
        /// <para>摘要（<see cref="Digest"/>）是**纯函数**：同一组输入在任何进程、任何次运行
        /// 都得到同一个值（不依赖 <c>GetHashCode()</c> 的进程内加盐）。</para>
        /// </summary>
        private sealed class RequestIdentity
        {
            public string InstanceId { get; }
            public string TargetIndex { get; }
            public string StepId { get; }
            public string Method { get; }
            public string CanonicalUrl { get; }
            public string Body { get; }
            public string Proxy { get; }
            public string ResponseEncoding { get; }
            public string Digest { get; }

            // ★ headers 可空："没有请求头"在摘要口径上就是空集合（SortHeaders 对 null 与空集合
            //   产出同样的空列表）⇒ 摘要不变。调用方本来就可能传 null（无请求头的步骤）。
            public RequestIdentity(string instanceId, string targetIndex, string stepId, string method,
                                   string url, string body, Dictionary<string, string>? headers,
                                   string proxy, string responseEncoding)
            {
                InstanceId = instanceId ?? "";
                TargetIndex = targetIndex ?? "";
                StepId = stepId ?? "";
                Method = NormalizeMethod(method);
                CanonicalUrl = CanonicalizeUrl(url);
                Body = body ?? "";
                Proxy = proxy ?? "";
                ResponseEncoding = responseEncoding ?? "";
                Digest = ComputeRequestDigest(Method, CanonicalUrl, Body, headers, Proxy, ResponseEncoding);
            }
        }

        /// <summary>HTTP 方法大写规范化；未指定按 GET。</summary>
        private static string NormalizeMethod(string method)
        {
            if (string.IsNullOrWhiteSpace(method)) return "GET";
            return method.Trim().ToUpperInvariant();
        }

        /// <summary>
        /// URL 规范化：scheme / host 转小写；去掉 fragment；path 与 query 原样保留
        /// （不重排 query —— 顺序可能影响语义）；非默认端口保留；
        /// userinfo（可能携带 Basic 凭据）保留，不能丢。
        /// </summary>
        private static string CanonicalizeUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return "";
            PluginHostPolicy.ValidateRequestUrl(url);
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;

            var sb = new StringBuilder(url.Length + 8);
            sb.Append(uri.Scheme.ToLowerInvariant()).Append("://");
            if (!string.IsNullOrEmpty(uri.UserInfo)) sb.Append(uri.UserInfo).Append('@');
            sb.Append(uri.Host.ToLowerInvariant());
            if (!uri.IsDefaultPort) sb.Append(':').Append(uri.Port);
            sb.Append(uri.AbsolutePath);
            sb.Append(uri.Query);
            return sb.ToString();
        }

        /// <summary>
        /// Header 全部参与身份（**不做白名单**：漏掉一个携带凭据的 header 造成的串用，
        /// 比合并机会减少严重得多）。名统一小写（HTTP 头名大小写无关），
        /// 按 (名, 值) 排序，保证拼接顺序确定。
        /// </summary>
        // ★ headers 可空：函数体首行 `if (headers == null) return list;` 就是"没有请求头"的处理
        //   （与空集合产出同样的空列表 ⇒ 摘要不变）。
        private static List<KeyValuePair<string, string>> SortHeaders(Dictionary<string, string>? headers)
        {
            var list = new List<KeyValuePair<string, string>>();
            if (headers == null) return list;
            foreach (var kv in headers)
            {
                list.Add(new KeyValuePair<string, string>(kv.Key?.ToLowerInvariant() ?? "", kv.Value ?? ""));
            }
            list.Sort((a, b) =>
            {
                int c = string.CompareOrdinal(a.Key, b.Key);
                return c != 0 ? c : string.CompareOrdinal(a.Value, b.Value);
            });
            return list;
        }

        /// <summary>
        /// [C2] 请求身份摘要：SHA-256，输出十六进制后取**前 32 个字符**（128 位）。
        /// <para>拼接采用"长度前缀 + 冒号"的无歧义编码，字段顺序固定：</para>
        /// <code>版本 | 方法 | 规范化URL | 请求体 | 响应编码 | 代理 | Header数量 | (Header名, Header值)*</code>
        /// <para>**禁止**使用 <c>GetHashCode()</c>：它是进程内加盐的 32 位弱摘要，
        /// 不同进程/不同次运行结果不同，且碰撞概率不可忽略。</para>
        /// </summary>
        // ★ headers 可空：与 SortHeaders 的口径一致（null 与空集合 ⇒ 同样的摘要）。
        private static string ComputeRequestDigest(string method, string canonicalUrl, string body,
            Dictionary<string, string>? headers, string proxy, string responseEncoding)
        {
            var sorted = SortHeaders(headers);
            var sb = new StringBuilder(256);
            sb.Append("lm-plugin-req-v1");
            AppendDigestField(sb, method);
            AppendDigestField(sb, canonicalUrl);
            AppendDigestField(sb, body);
            AppendDigestField(sb, responseEncoding);
            AppendDigestField(sb, proxy);
            AppendDigestField(sb, sorted.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var h in sorted)
            {
                AppendDigestField(sb, h.Key);
                AppendDigestField(sb, h.Value);
            }

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(hash).Substring(0, 32);
        }

        private static void AppendDigestField(StringBuilder sb, string value)
        {
            string v = value ?? "";
            sb.Append(v.Length).Append(':').Append(v);
        }

        // =====================================================================
        // [C3] 在途租约模型
        // =====================================================================

        /// <summary>
        /// [C3] 获取（必要时启动）在途请求。
        /// <para><b>原子获取</b>：<c>GetOrAdd</c> 的 valueFactory 只负责**创建**一个未求值的
        /// <see cref="Lazy{T}"/>，**不**启动 HTTP 请求；<c>Lazy</c> 使用
        /// <see cref="LazyThreadSafetyMode.ExecutionAndPublication"/>，保证同一把 Lazy 只被求值一次。
        /// <c>GetOrAdd</c> 返回的是字典里"实际存着的"那把 —— 落败的 factory 产物永不被求值，
        /// 因此同一身份下不会发出第二条 HTTP 请求。</para>
        /// <para><b>移除时机</b>：条目只在共享任务**终结**时由任务延续驱动移除一次。</para>
        /// </summary>
        private Task<string> GetOrStartInflight(string key, Func<Task<string>> factory)
        {
            // ★ mine 先置 null 再赋值：工厂委托里要引用**它自己**（把同一把 Lazy 交给
            //   ReleaseInflight 做"比较后原子移除"），C# 不允许在初始化器里自引用 ⇒ 必须两段式。
            //   类型标成可空：此刻 mine 确实还没有值。
            Lazy<Task<string>>? mine = null;
            mine = new Lazy<Task<string>>(() =>
            {
                Task<string> task;
                try { task = factory(); }
                catch (Exception ex) { task = Task.FromException<string>(ex); }

                // [C3 #3] 共享任务终结时移除条目（只此一次），由任务自身的延续驱动。
                // 同时观察异常：即使所有等待者都取消了，失败也不会变成"未观察异常"。
                _ = task.ContinueWith(t =>
                {
                    _ = t.Exception;
                    ReleaseInflight(key, mine);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return task;
            }, LazyThreadSafetyMode.ExecutionAndPublication);

            var winner = _inflightRequests.GetOrAdd(key, _ => mine);
            return winner.Value;
        }

        /// <summary>
        /// [C3 #2] **比较后**原子移除：只有字典中该键当前映射的值**仍是本条目**时才删除。
        /// 这样旧任务的收尾不会误删同键的新条目。禁止无条件 <c>TryRemove(key, out _)</c>。
        /// </summary>
        // ★ entry 可空：函数体首行 `if (entry == null) return;` 就是"没有条目就不移除"的处理
        //   （工厂委托里自引用的 mine 在被调用时已确定非空，但形参本身必须接受 null）。
        private void ReleaseInflight(string key, Lazy<Task<string>>? entry)
        {
            if (entry == null) return;
            _inflightRequests.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(key, entry));
        }
    }

    /// <summary>
    /// [LM-003a] 插件响应体超过字节上限时抛出：**明确失败**，不截断、不静默丢数据。
    /// 抛出时响应仍会被释放，连接随之归还。
    /// <para>[LM-009] 它继承自 <see cref="PluginSandboxException"/>：响应体超限的两条路径
    /// （实例级上限 / 沙箱硬天花板）由此**统一**到同一个异常族，
    /// <c>catch (PluginSandboxException)</c> 能一并兜住；原因码统一为
    /// <see cref="PluginSandboxReasons.ResponseTooLarge"/>。</para>
    /// </summary>
    public sealed class PluginResponseTooLargeException : PluginSandboxException
    {
        /// <summary>服务端声明的响应体长度（字节）；未知时为 null。</summary>
        public long? DeclaredLength { get; }
        /// <summary>本次生效的上限（字节）。</summary>
        public int Limit { get; }

        // ★ url 可空：url 只出现在诊断文本里（"url={url}"）；而 url 来自
        //   `response.RequestMessage?.RequestUri?.ToString()` —— RequestMessage / RequestUri 都可空
        //   ⇒ 拿不到时就是 null。如实标成可空，诊断文本在 null 时照旧输出 "url=" （行为不变）。
        public PluginResponseTooLargeException(string? url, long? declaredLength, int limit)
            : base(PluginSandboxReasons.ResponseTooLarge,
                   $"Plugin response exceeded the {limit} byte limit (declared={declaredLength?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}, url={url})")
        {
            DeclaredLength = declaredLength;
            Limit = limit;
        }
    }

    /// <summary>
    /// [F13] 步骤的**字段提取失败**：关键变量取到 ❓ / ❌（无有效数据）。
    /// <para>它属于**业务可恢复失败**：<c>continue_on_error</c> 的步骤可以吞掉它并进入备用步骤；
    /// 但它**绝不会被当成正常值发布** —— 未开启兜底时它照旧中断整条链并发布错误状态。</para>
    /// </summary>
    public sealed class PluginStepDataException : Exception
    {
        /// <summary>失败步骤的 id。</summary>
        public string StepId { get; }
        /// <summary>取到无效值的变量名。</summary>
        public string Variable { get; }
        /// <summary>取到的无效值（❓ / ❌）。</summary>
        public string Value { get; }

        public PluginStepDataException(string stepId, string variable, string value)
            : base($"Step {stepId} failed: Extracted invalid value for '{variable}'. Value: '{value}'")
        {
            StepId = stepId;
            Variable = variable;
            Value = value;
        }
    }

    /// <summary>
    /// [C5 #3] 客户端被替换/释放导致在途请求中止时的**可诊断**异常。
    /// 它走**普通异常路径**返回给等待者：不会触发递归重置，也不会放大成重置风暴。
    /// </summary>
    public sealed class PluginClientDisposedException : Exception
    {
        public PluginClientDisposedException(string url, Exception inner)
            : base($"Network client was replaced while the request was in flight (url={url}): {inner?.Message}", inner)
        {
        }
    }
}
