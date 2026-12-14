using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LiteMonitor.src.Core;
using LiteMonitor.src.WebServer;

namespace LiteMonitor.WebServer
{
    /// <summary>
    /// 网页端可选远程控制宿主接口（默认关闭；由主窗体在 UI 线程安全执行白名单切换）。
    /// </summary>
    public interface IWebRemoteControlHost
    {
        string GetCurrentTheme();
        IReadOnlyList<string> GetAvailableThemes();
        IReadOnlyList<(string Id, string Name)> GetAvailableScenarios();
        bool TrySwitchTheme(string themeName, out string? error);
        bool TrySwitchScenario(string scenarioId, out string? error);
    }

    /// <summary>
    /// Web HTTP API 路由器（/api/auth/*、/api/snapshot 与可选受保护的 /api/control/*）。
    /// </summary>
    internal sealed class WebApiRouter
    {
        private readonly WebAuthSessionStore _authStore;
        private readonly WebRequestAuthorityResolver _authorityResolver;
        private readonly WebStaticAssetHandler _staticAssets;
        private readonly SemaphoreSlim _authVerifyLimiter = new(4, 4);

        public WebApiRouter(
            WebAuthSessionStore authStore,
            WebRequestAuthorityResolver authorityResolver,
            WebStaticAssetHandler staticAssets)
        {
            _authStore = authStore;
            _authorityResolver = authorityResolver;
            _staticAssets = staticAssets;
        }

        internal async Task RouteHttpRequestAsync(
            NetworkStream stream,
            HttpRequestInfo info,
            byte[] leftoverBody,
            int connectionGeneration,
            System.Net.IPAddress? peerAddress,
            int? listenPort,
            TimeSpan headerReadTimeout,
            Func<string, WebSessionRecord> createSession,
            Func<string, string, (bool Valid, WebSessionRecord? Session)> tryGetSession,
            Action<string> revokeSession,
            Func<int, CancellationToken, Task<byte[]>> produceSnapshotJsonAsync,
            IWebRemoteControlHost? remoteControlHost,
            Func<bool>? remoteControlEnabledOverride,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(info.Method)) return;

            WebAccessPolicy policy = _authorityResolver.BuildAccessPolicy(listenPort);

            if (WebHttpCodec.HasLegacyPasswordQuery(info))
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 401, "查询串口令（?pwd=）已移除，请改用主会话登录。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            WebAuthorityOutcome outcome = _authorityResolver.ResolveEffectiveAuthority(info, policy, peerAddress, listenPort);
            if (!outcome.IsAllowed)
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, outcome.ErrorCode, outcome.ErrorMessage, info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!WebRequestAuthorityResolver.IsOriginAllowed(info, policy, outcome.Authority, listenPort))
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 403, "Host / Origin 校验未通过。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (outcome.Authority.IsExternal && !policy.PasswordRequired)
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 403,
                    "外部访问未开放：尚未配置访问口令（通过反向代理访问必须配置访问口令）。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (string.Equals(info.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                await WebHttpCodec.SendPreflightResponseAsync(stream, info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            switch (info.Path)
            {
                case "/api/auth/login":
                    await HandleLoginAsync(stream, info, policy, outcome.Authority, leftoverBody, headerReadTimeout, createSession, cancellationToken).ConfigureAwait(false);
                    return;

                case "/api/auth/ticket":
                    await HandleTicketAsync(stream, info, policy, tryGetSession, cancellationToken).ConfigureAwait(false);
                    return;

                case "/api/auth/logout":
                    await HandleLogoutAsync(stream, info, policy, outcome.Authority, tryGetSession, revokeSession, cancellationToken).ConfigureAwait(false);
                    return;

                case "/api/control/capabilities":
                    await HandleControlCapabilitiesAsync(stream, info, policy, tryGetSession, remoteControlHost, remoteControlEnabledOverride, cancellationToken).ConfigureAwait(false);
                    return;

                case "/api/control/theme":
                    await HandleControlSwitchAsync(stream, info, policy, leftoverBody, headerReadTimeout, tryGetSession, remoteControlHost, remoteControlEnabledOverride, isTheme: true, cancellationToken).ConfigureAwait(false);
                    return;

                case "/api/control/scenario":
                    await HandleControlSwitchAsync(stream, info, policy, leftoverBody, headerReadTimeout, tryGetSession, remoteControlHost, remoteControlEnabledOverride, isTheme: false, cancellationToken).ConfigureAwait(false);
                    return;
            }

            if (info.Path.StartsWith("/api/snapshot", StringComparison.Ordinal))
            {
                await HandleSnapshotAsync(stream, info, policy, connectionGeneration, tryGetSession, produceSnapshotJsonAsync, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (_staticAssets.TryHandleAssetRequest(stream, info, policy, cancellationToken, out Task assetTask))
            {
                await assetTask.ConfigureAwait(false);
                return;
            }

            await _staticAssets.SendIndexHtmlAsync(stream, info, policy, cancellationToken).ConfigureAwait(false);
        }

        private async Task HandleLoginAsync(
            NetworkStream stream,
            HttpRequestInfo info,
            WebAccessPolicy policy,
            WebEffectiveAuthority authority,
            byte[] leftoverBody,
            TimeSpan headerReadTimeout,
            Func<string, WebSessionRecord> createSession,
            CancellationToken cancellationToken)
        {
            if (!string.Equals(info.Method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 405, "只接受 POST。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            var cfg = Settings.Load();

            if (!cfg.HasWebPasswordConfigured())
            {
                WebSessionRecord l0Session = createSession(cfg.GetWebPasswordFingerprint());
                await SendLoginSuccessAsync(stream, l0Session, info, policy, authority, cancellationToken).ConfigureAwait(false);
                return;
            }

            byte[]? body = await WebHttpCodec.ReadJsonBodyAsync(stream, info, leftoverBody, policy, headerReadTimeout, cancellationToken).ConfigureAwait(false);
            if (body == null) return;

            if (!WebHttpCodec.TryParseStrictStringFieldBody(body, "password", out string password))
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 400, "请求体不合法（必须是 {\"password\":\"…\"}）。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!string.IsNullOrEmpty(cfg.WebServerPassword) && !cfg.EnsureWebPasswordMigrated())
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 500, "口令迁移失败（无法写入新配置），请检查配置目录权限。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!await _authVerifyLimiter.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false))
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 503, "登录校验繁忙，请稍后重试。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            bool verified;
            try
            {
                verified = cfg.VerifyWebPassword(password);
            }
            finally
            {
                _authVerifyLimiter.Release();
            }

            if (!verified)
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 401, "口令错误。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            WebSessionRecord session = createSession(cfg.GetWebPasswordFingerprint());
            await SendLoginSuccessAsync(stream, session, info, policy, authority, cancellationToken).ConfigureAwait(false);
        }

        private static Task SendLoginSuccessAsync(
            NetworkStream stream,
            WebSessionRecord session,
            HttpRequestInfo info,
            WebAccessPolicy policy,
            WebEffectiveAuthority authority,
            CancellationToken cancellationToken)
        {
            string csrf = WebAuthSessionStore.ComputeCsrfToken(session.Id);
            string cookie = $"{WebHttpCodec.SessionCookieName}={session.Id}; HttpOnly; SameSite=Strict; Path=/; Max-Age={WebSessionManager.SessionAbsoluteTtl.TotalSeconds:0}";
            if (authority.IsExternal && string.Equals(authority.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                cookie += "; Secure";
            }
            byte[] payload = Encoding.UTF8.GetBytes("{\"csrf\":\"" + csrf + "\"}");
            return WebHttpCodec.SendHttpResponseAsync(stream, 200, "application/json; charset=utf-8", payload, payload.Length, info, policy,
                new List<string> { "Set-Cookie: " + cookie }, cancellationToken);
        }

        private Task HandleTicketAsync(
            NetworkStream stream,
            HttpRequestInfo info,
            WebAccessPolicy policy,
            Func<string, string, (bool Valid, WebSessionRecord? Session)> tryGetSession,
            CancellationToken cancellationToken)
        {
            if (!string.Equals(info.Method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                return WebHttpCodec.SendErrorResponseAsync(stream, 405, "只接受 POST。", info, policy, cancellationToken);
            }

            string? sessionId = WebHttpCodec.GetSessionCookie(info);
            if (sessionId == null)
            {
                return WebHttpCodec.SendErrorResponseAsync(stream, 401, "需要有效的主会话。", info, policy, cancellationToken);
            }

            var (valid, session) = tryGetSession(sessionId, policy.PasswordFingerprint);
            if (!valid || session == null)
            {
                return WebHttpCodec.SendErrorResponseAsync(stream, 401, "主会话无效或已过期。", info, policy, cancellationToken);
            }

            if (!WebAuthSessionStore.CheckCsrfHeader(info, session.Id))
            {
                return WebHttpCodec.SendErrorResponseAsync(stream, 403, "CSRF 校验失败。", info, policy, cancellationToken);
            }

            string ticket = _authStore.CreateTicket(session.Id, policy.PasswordFingerprint, _authorityResolver.CurrentPolicyGeneration);
            byte[] payload = Encoding.UTF8.GetBytes("{\"ticket\":\"" + ticket + "\"}");
            return WebHttpCodec.SendHttpResponseAsync(stream, 200, "application/json; charset=utf-8", payload, payload.Length, info, policy, cancellationToken: cancellationToken);
        }

        private static Task HandleLogoutAsync(
            NetworkStream stream,
            HttpRequestInfo info,
            WebAccessPolicy policy,
            WebEffectiveAuthority authority,
            Func<string, string, (bool Valid, WebSessionRecord? Session)> tryGetSession,
            Action<string> revokeSession,
            CancellationToken cancellationToken)
        {
            if (!string.Equals(info.Method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                return WebHttpCodec.SendErrorResponseAsync(stream, 405, "只接受 POST。", info, policy, cancellationToken);
            }

            string? sessionId = WebHttpCodec.GetSessionCookie(info);
            if (sessionId == null)
            {
                return WebHttpCodec.SendErrorResponseAsync(stream, 401, "需要有效的主会话。", info, policy, cancellationToken);
            }

            var (valid, session) = tryGetSession(sessionId, policy.PasswordFingerprint);
            if (!valid || session == null)
            {
                return WebHttpCodec.SendErrorResponseAsync(stream, 401, "主会话无效或已过期。", info, policy, cancellationToken);
            }

            if (!WebAuthSessionStore.CheckCsrfHeader(info, session.Id))
            {
                return WebHttpCodec.SendErrorResponseAsync(stream, 403, "CSRF 校验失败。", info, policy, cancellationToken);
            }

            revokeSession(session.Id);

            string clear = $"{WebHttpCodec.SessionCookieName}=; Path=/; Max-Age=0; HttpOnly; SameSite=Strict";
            if (authority.IsExternal && string.Equals(authority.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                clear += "; Secure";
            }
            return WebHttpCodec.SendHttpResponseAsync(stream, 204, "application/json; charset=utf-8", Array.Empty<byte>(), 0, info, policy,
                new List<string> { "Set-Cookie: " + clear }, cancellationToken);
        }

        private static async Task HandleSnapshotAsync(
            NetworkStream stream,
            HttpRequestInfo info,
            WebAccessPolicy policy,
            int connectionGeneration,
            Func<string, string, (bool Valid, WebSessionRecord? Session)> tryGetSession,
            Func<int, CancellationToken, Task<byte[]>> produceSnapshotJsonAsync,
            CancellationToken cancellationToken)
        {
            if (!string.Equals(info.Method, "GET", StringComparison.OrdinalIgnoreCase))
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 405, "只接受 GET。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            string? sessionId = WebHttpCodec.GetSessionCookie(info);
            if (sessionId == null)
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 401, "需要有效的主会话。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }
            var (valid, _) = tryGetSession(sessionId, policy.PasswordFingerprint);
            if (!valid)
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 401, "主会话无效或已过期。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            byte[] payload = await produceSnapshotJsonAsync(connectionGeneration, cancellationToken).ConfigureAwait(false);
            await WebHttpCodec.SendHttpResponseAsync(stream, 200, "application/json", payload, payload.Length, info, policy, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        private static Task HandleControlCapabilitiesAsync(
            NetworkStream stream,
            HttpRequestInfo info,
            WebAccessPolicy policy,
            Func<string, string, (bool Valid, WebSessionRecord? Session)> tryGetSession,
            IWebRemoteControlHost? host,
            Func<bool>? remoteControlEnabledOverride,
            CancellationToken cancellationToken)
        {
            if (!string.Equals(info.Method, "GET", StringComparison.OrdinalIgnoreCase))
            {
                return WebHttpCodec.SendErrorResponseAsync(stream, 405, "只接受 GET。", info, policy, cancellationToken);
            }

            string? sessionId = WebHttpCodec.GetSessionCookie(info);
            if (sessionId == null || !tryGetSession(sessionId, policy.PasswordFingerprint).Valid)
            {
                return WebHttpCodec.SendErrorResponseAsync(stream, 401, "需要有效的主会话。", info, policy, cancellationToken);
            }

            bool settingEnabled = remoteControlEnabledOverride != null
                ? remoteControlEnabledOverride()
                : Settings.Load().WebServerRemoteControlEnabled;
            bool enabled = settingEnabled && host != null;
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                writer.WriteBoolean("enabled", enabled);
                if (enabled && host != null)
                {
                    writer.WriteString("currentTheme", host.GetCurrentTheme() ?? "");
                    writer.WriteStartArray("themes");
                    foreach (string t in host.GetAvailableThemes()) writer.WriteStringValue(t);
                    writer.WriteEndArray();
                    writer.WriteStartArray("scenarios");
                    foreach (var (id, name) in host.GetAvailableScenarios())
                    {
                        writer.WriteStartObject();
                        writer.WriteString("id", id);
                        writer.WriteString("name", name);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }

            byte[] bytes = ms.ToArray();
            return WebHttpCodec.SendHttpResponseAsync(stream, 200, "application/json; charset=utf-8", bytes, bytes.Length, info, policy, cancellationToken: cancellationToken);
        }

        private static async Task HandleControlSwitchAsync(
            NetworkStream stream,
            HttpRequestInfo info,
            WebAccessPolicy policy,
            byte[] leftoverBody,
            TimeSpan headerReadTimeout,
            Func<string, string, (bool Valid, WebSessionRecord? Session)> tryGetSession,
            IWebRemoteControlHost? host,
            Func<bool>? remoteControlEnabledOverride,
            bool isTheme,
            CancellationToken cancellationToken)
        {
            if (!string.Equals(info.Method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 405, "只接受 POST。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            bool settingEnabled = remoteControlEnabledOverride != null
                ? remoteControlEnabledOverride()
                : Settings.Load().WebServerRemoteControlEnabled;
            if (!settingEnabled || host == null)
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 403, "网页远程控制未启用。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            string? sessionId = WebHttpCodec.GetSessionCookie(info);
            if (sessionId == null)
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 401, "需要有效的主会话。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            var (valid, session) = tryGetSession(sessionId, policy.PasswordFingerprint);
            if (!valid || session == null)
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 401, "主会话无效或已过期。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!WebAuthSessionStore.CheckCsrfHeader(info, session.Id))
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 403, "CSRF 校验失败。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            byte[]? body = await WebHttpCodec.ReadJsonBodyAsync(stream, info, leftoverBody, policy, headerReadTimeout, cancellationToken).ConfigureAwait(false);
            if (body == null) return;

            string fieldName = isTheme ? "theme" : "scenarioId";
            if (!WebHttpCodec.TryParseStrictStringFieldBody(body, fieldName, out string target) || string.IsNullOrWhiteSpace(target))
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 400, $"请求体缺少有效的 {fieldName} 字段。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            bool ok = isTheme
                ? host.TrySwitchTheme(target.Trim(), out string? error)
                : host.TrySwitchScenario(target.Trim(), out error);

            if (!ok)
            {
                await WebHttpCodec.SendErrorResponseAsync(stream, 400, error ?? "目标不在允许列表内。", info, policy, cancellationToken).ConfigureAwait(false);
                return;
            }

            byte[] resp = Encoding.UTF8.GetBytes("{\"ok\":true}");
            await WebHttpCodec.SendHttpResponseAsync(stream, 200, "application/json; charset=utf-8", resp, resp.Length, info, policy, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }
}
