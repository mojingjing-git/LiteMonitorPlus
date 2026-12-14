using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LiteMonitor.src.Core;
using LiteMonitor.src.WebServer;

namespace LiteMonitor.WebServer
{
    /// <summary>
    /// Web 静态资产处理器（首页 HTML、内嵌 CSS/JS 与实时主题 CSS 变量）：
    /// 全路径零硬件采样需求，严格无 'unsafe-inline' 的 CSP 响应头。
    /// </summary>
    internal sealed class WebStaticAssetHandler
    {
        internal const string StrictContentSecurityPolicy =
            "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self' ws: wss:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

        private static readonly byte[] AppCssBytes = Encoding.UTF8.GetBytes(WebPageContent.AppCss);
        private static readonly byte[] AppJsBytes = Encoding.UTF8.GetBytes(WebPageContent.AppJs);

        private sealed record IndexHtmlCacheEntry(
            bool AuthRequired,
            string ThemeSkin,
            bool RemoteControlEnabled,
            string IconBase64,
            byte[] Utf8Bytes);

        private volatile IndexHtmlCacheEntry? _indexCache;

        private static WebThemeColorSnapshot ReadThemeSnapshot() => WebThemeColorPublisher.Current ?? WebThemeColorSnapshot.Default;

        internal bool TryHandleAssetRequest(
            NetworkStream stream,
            HttpRequestInfo info,
            WebAccessPolicy policy,
            CancellationToken cancellationToken,
            out Task responseTask)
        {
            switch (info.Path)
            {
                case "/assets/app.css":
                    responseTask = SendAssetAsync(stream, "text/css; charset=utf-8", AppCssBytes, info, policy, cacheControl: "public, max-age=300", cancellationToken);
                    return true;

                case "/assets/app.js":
                    responseTask = SendAssetAsync(stream, "application/javascript; charset=utf-8", AppJsBytes, info, policy, cacheControl: "public, max-age=300", cancellationToken);
                    return true;

                case "/assets/theme.css":
                    byte[] themeCssBytes = Encoding.UTF8.GetBytes(WebThemeCss.BuildCssVariables(ReadThemeSnapshot()));
                    responseTask = SendAssetAsync(stream, "text/css; charset=utf-8", themeCssBytes, info, policy, cacheControl: "no-store", cancellationToken);
                    return true;

                case "/favicon.ico":
                    responseTask = WebHttpCodec.SendHttpResponseAsync(
                        stream, 404, "text/html", Array.Empty<byte>(), 0, info, policy, cancellationToken: cancellationToken);
                    return true;

                default:
                    responseTask = Task.CompletedTask;
                    return false;
            }
        }

        internal Task SendIndexHtmlAsync(
            NetworkStream stream,
            HttpRequestInfo info,
            WebAccessPolicy policy,
            CancellationToken cancellationToken)
        {
            string iconBase64 = WebPageContent.GetAppIconBase64();
            Settings cfg = Settings.Load();
            bool authRequired = cfg.HasWebPasswordConfigured();
            bool remoteControlEnabled = cfg.WebServerRemoteControlEnabled;
            string themeSkin = WebThemeColorSnapshot.NormalizeShaderFamilyToken(ReadThemeSnapshot().ShaderFamilyToken);

            IndexHtmlCacheEntry? cached = _indexCache;
            byte[] data;
            if (cached != null
                && cached.AuthRequired == authRequired
                && cached.RemoteControlEnabled == remoteControlEnabled
                && string.Equals(cached.ThemeSkin, themeSkin, StringComparison.Ordinal)
                && string.Equals(cached.IconBase64, iconBase64, StringComparison.Ordinal))
            {
                data = cached.Utf8Bytes;
            }
            else
            {
                string html = WebPageContent.IndexHtml
                    .Replace("{{FAVICON}}", !string.IsNullOrEmpty(iconBase64) ? $"<link rel='icon' type='image/png' href='data:image/png;base64,{iconBase64}'>" : "")
                    .Replace("{{AUTH_REQUIRED}}", authRequired ? "true" : "false")
                    .Replace("{{THEME_SKIN}}", themeSkin)
                    .Replace("{{REMOTE_CONTROL}}", remoteControlEnabled ? "true" : "false");

                data = Encoding.UTF8.GetBytes(html);
                _indexCache = new IndexHtmlCacheEntry(authRequired, themeSkin, remoteControlEnabled, iconBase64, data);
            }

            var headers = new List<string>
            {
                "Content-Security-Policy: " + StrictContentSecurityPolicy,
                "X-Content-Type-Options: nosniff",
                "Cache-Control: no-store"
            };
            return WebHttpCodec.SendHttpResponseAsync(
                stream, 200, "text/html; charset=utf-8", data, data.Length, info, policy, headers, cancellationToken);
        }

        private static Task SendAssetAsync(
            NetworkStream stream,
            string contentType,
            byte[] payload,
            HttpRequestInfo info,
            WebAccessPolicy policy,
            string cacheControl,
            CancellationToken cancellationToken)
        {
            var headers = new List<string>
            {
                "X-Content-Type-Options: nosniff",
                "Cache-Control: " + cacheControl
            };
            return WebHttpCodec.SendHttpResponseAsync(
                stream, 200, contentType, payload, payload.Length, info, policy, headers, cancellationToken);
        }
    }
}
