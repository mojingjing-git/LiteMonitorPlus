using System;
using System.Collections.Generic;
using System.Net;
using LiteMonitor.src.Core;
using LiteMonitor.src.WebServer;

namespace LiteMonitor.WebServer
{
    internal sealed class WebAccessPolicy
    {
        public bool PasswordRequired;
        public string PasswordFingerprint = "";
        public readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> AllowedOrigins = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<WebAuthorityEntry> ExternalAuthorities = new();
        public readonly HashSet<string> TrustedProxies = new(StringComparer.OrdinalIgnoreCase);
        public bool TrustProxyHeaders;
        public int Generation;
    }

    internal readonly struct WebAuthorityOutcome
    {
        public bool IsAllowed { get; }
        public int ErrorCode { get; }
        public string ErrorMessage { get; }
        public WebEffectiveAuthority Authority { get; }

        private WebAuthorityOutcome(bool isAllowed, int errorCode, string errorMessage, WebEffectiveAuthority authority)
        {
            IsAllowed = isAllowed;
            ErrorCode = errorCode;
            ErrorMessage = errorMessage;
            Authority = authority;
        }

        public static WebAuthorityOutcome Ok(WebEffectiveAuthority authority)
            => new(true, 0, "", authority);

        public static WebAuthorityOutcome Fail(int code, string message)
            => new(false, code, message, default);
    }

    /// <summary>
    /// Host / Origin / 反向代理权威地址（authority）与策略代次缓存解析器。
    /// </summary>
    internal sealed class WebRequestAuthorityResolver
    {
        private readonly object _gate = new();
        private string _policyFingerprint = "";
        private int _policyGeneration;

        private sealed record AccessPolicyCacheEntry(
            int? ListenPort,
            WebServerBindMode BindMode,
            string LanAddresses,
            string AllowedHosts,
            string TrustedProxies,
            bool TrustProxyHeaders,
            string AllowedOrigins,
            string PasswordHash,
            string PasswordSalt,
            string PasswordPlain,
            WebAccessPolicy Policy);

        private AccessPolicyCacheEntry? _cache;

        internal int CurrentPolicyGeneration
        {
            get { lock (_gate) return _policyGeneration; }
        }

        internal WebAccessPolicy BuildAccessPolicy(int? listenPort)
        {
            Settings cfg = Settings.Load();
            WebServerBindMode bindMode = cfg.WebServerBindMode;
            string lanAddresses = cfg.WebServerLanAddresses ?? "";
            string allowedHosts = cfg.WebServerAllowedHosts ?? "";
            string trustedProxies = cfg.WebServerTrustedProxies ?? "";
            bool trustProxyHeaders = cfg.WebServerTrustProxyHeaders;
            string allowedOrigins = cfg.WebServerAllowedOrigins ?? "";
            string pwdHash = cfg.WebServerPasswordHash ?? "";
            string pwdSalt = cfg.WebServerPasswordSalt ?? "";
            string pwdPlain = cfg.WebServerPassword ?? "";

            lock (_gate)
            {
                AccessPolicyCacheEntry? cached = _cache;
                if (cached != null
                    && cached.ListenPort == listenPort
                    && cached.BindMode == bindMode
                    && string.Equals(cached.LanAddresses, lanAddresses, StringComparison.Ordinal)
                    && string.Equals(cached.AllowedHosts, allowedHosts, StringComparison.Ordinal)
                    && string.Equals(cached.TrustedProxies, trustedProxies, StringComparison.Ordinal)
                    && cached.TrustProxyHeaders == trustProxyHeaders
                    && string.Equals(cached.AllowedOrigins, allowedOrigins, StringComparison.Ordinal)
                    && string.Equals(cached.PasswordHash, pwdHash, StringComparison.Ordinal)
                    && string.Equals(cached.PasswordSalt, pwdSalt, StringComparison.Ordinal)
                    && string.Equals(cached.PasswordPlain, pwdPlain, StringComparison.Ordinal))
                {
                    return cached.Policy;
                }
            }

            WebAccessBoundary boundary = WebServerAccessPolicy.BuildBoundary(cfg, listenPort);

            var policy = new WebAccessPolicy
            {
                PasswordRequired = cfg.HasWebPasswordConfigured(),
                PasswordFingerprint = cfg.GetWebPasswordFingerprint(),
                TrustProxyHeaders = boundary.TrustProxyHeaders,
                Generation = EnsurePolicyGeneration(boundary.Fingerprint)
            };

            foreach (string host in boundary.AllowedHosts) policy.AllowedHosts.Add(host);
            foreach (string origin in boundary.AllowedOrigins) policy.AllowedOrigins.Add(origin);
            foreach (WebAuthorityEntry entry in boundary.ExternalAuthorities) policy.ExternalAuthorities.Add(entry);
            foreach (string proxy in boundary.TrustedProxies) policy.TrustedProxies.Add(proxy);

            lock (_gate)
            {
                _cache = new AccessPolicyCacheEntry(
                    listenPort,
                    bindMode,
                    lanAddresses,
                    allowedHosts,
                    trustedProxies,
                    trustProxyHeaders,
                    allowedOrigins,
                    pwdHash,
                    pwdSalt,
                    pwdPlain,
                    policy);
            }

            return policy;
        }

        private int EnsurePolicyGeneration(string fingerprint)
        {
            lock (_gate)
            {
                if (!string.Equals(_policyFingerprint, fingerprint, StringComparison.Ordinal))
                {
                    _policyFingerprint = fingerprint;
                    _policyGeneration++;
                }
                return _policyGeneration;
            }
        }

        internal WebAuthorityOutcome ResolveEffectiveAuthority(
            HttpRequestInfo info, WebAccessPolicy policy, IPAddress? peerAddress, int? listenPort)
        {
            bool peerTrusted = policy.TrustProxyHeaders
                && WebServerAccessPolicy.IsTrustedProxyAddress(policy.TrustedProxies, peerAddress);

            string scheme = "http";
            string authorityText = "";
            bool authorityFromForwarded = false;

            if (peerTrusted)
            {
                IReadOnlyList<string> protoValues = info.GetHeaderValues("x-forwarded-proto");
                if (protoValues.Count > 1)
                {
                    return WebAuthorityOutcome.Fail(400, "X-Forwarded-Proto 重复：转发头必须唯一。");
                }
                if (protoValues.Count == 1)
                {
                    string proto = protoValues[0].Trim();
                    if (proto.IndexOf(',') >= 0)
                    {
                        return WebAuthorityOutcome.Fail(400, "X-Forwarded-Proto 含多个值：转发头必须唯一。");
                    }
                    proto = proto.ToLowerInvariant();
                    if (proto != "http" && proto != "https")
                    {
                        return WebAuthorityOutcome.Fail(400, "X-Forwarded-Proto 非法（只接受 http / https）。");
                    }
                    scheme = proto;
                }

                IReadOnlyList<string> forwardedHosts = info.GetHeaderValues("x-forwarded-host");
                if (forwardedHosts.Count > 1)
                {
                    return WebAuthorityOutcome.Fail(400, "X-Forwarded-Host 重复：转发头必须唯一。");
                }
                if (forwardedHosts.Count == 1)
                {
                    authorityText = forwardedHosts[0].Trim();
                    if (authorityText.IndexOf(',') >= 0)
                    {
                        return WebAuthorityOutcome.Fail(400, "X-Forwarded-Host 含多个值：转发头必须唯一。");
                    }
                    authorityFromForwarded = true;
                }
            }

            if (!authorityFromForwarded)
            {
                string? hostHeader = info.GetSingleHeader("host");
                if (string.IsNullOrEmpty(hostHeader))
                {
                    bool duplicated = info.HasHeader("host");
                    return WebAuthorityOutcome.Fail(403,
                        duplicated ? "Host 头重复：必须唯一。" : "缺少 Host 头。");
                }
                authorityText = hostHeader.Trim();
            }

            if (!WebServerAccessPolicy.TryParseAuthority(authorityText, out string rawHost, out int? explicitPort))
            {
                return authorityFromForwarded
                    ? WebAuthorityOutcome.Fail(400, "X-Forwarded-Host 非法（主机名 / 端口格式错误）。")
                    : WebAuthorityOutcome.Fail(403, "Host 头非法（主机名 / 端口格式错误）。");
            }

            string host = WebServerAccessPolicy.NormalizeHost(rawHost);
            if (host.Length == 0)
            {
                return WebAuthorityOutcome.Fail(403, "Host 头非法（主机名为空）。");
            }

            if (policy.AllowedHosts.Contains(host))
            {
                if (explicitPort.HasValue && listenPort.HasValue && explicitPort.Value != listenPort.Value)
                {
                    return WebAuthorityOutcome.Fail(403, "Host 端口与实际监听端口不一致。");
                }

                int localPort = explicitPort ?? WebServerAccessPolicy.DefaultPortOf(scheme);
                return WebAuthorityOutcome.Ok(new WebEffectiveAuthority(scheme, host, localPort, false));
            }

            if (!WebServerAccessPolicy.MatchExternalAuthority(
                    policy.ExternalAuthorities, scheme, host, explicitPort, out WebEffectiveAuthority external))
            {
                return WebAuthorityOutcome.Fail(403,
                    "Host 不在允许的外部地址白名单内（请在【设置 → 网页服务】里配置「允许的外部地址」）。");
            }

            return WebAuthorityOutcome.Ok(external);
        }

        internal static bool IsOriginAllowed(
            HttpRequestInfo info, WebAccessPolicy policy, WebEffectiveAuthority authority, int? listenPort)
        {
            string? origin = info.GetSingleHeader("origin");
            if (string.IsNullOrEmpty(origin)) return true;
            if (string.Equals(origin, "null", StringComparison.OrdinalIgnoreCase)) return false;

            if (policy.AllowedOrigins.Contains(origin.Trim().TrimEnd('/'))) return true;

            if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri)) return false;
            string scheme = uri.Scheme.ToLowerInvariant();
            if (scheme != "http" && scheme != "https") return false;

            string host = WebServerAccessPolicy.NormalizeHost(uri.Host);
            if (host.Length == 0) return false;

            if (string.Equals(scheme, authority.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(host, authority.Host, StringComparison.OrdinalIgnoreCase)
                && uri.Port == authority.Port)
            {
                return true;
            }

            if (!authority.IsExternal
                && policy.AllowedHosts.Contains(host)
                && (!listenPort.HasValue || uri.Port == listenPort.Value))
            {
                return true;
            }

            return false;
        }
    }
}
