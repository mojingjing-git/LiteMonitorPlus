using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LiteMonitor.WebServer
{
    /// <summary>
    /// RFC 6455 WebSocket 升级判定、握手验证与帧头编码传输层。
    /// </summary>
    internal static class WebSocketTransport
    {
        internal static UpgradeDecision ClassifyUpgrade(HttpRequestInfo info, out int status, out string reason)
        {
            status = 400;
            reason = "";

            bool hasUpgradeHeader = info.HasHeader("upgrade");
            bool connectionWantsUpgrade = WebHttpCodec.HeaderHasToken(info, "connection", "upgrade");
            if (!hasUpgradeHeader && !connectionWantsUpgrade) return UpgradeDecision.NotUpgrade;

            if (!info.HeaderBlockComplete)
            {
                status = 431;
                reason = "请求头块过大或不完整。";
                return UpgradeDecision.Reject;
            }

            if (info.HeaderProblem.Length > 0)
            {
                status = 400;
                reason = info.HeaderProblem;
                return UpgradeDecision.Reject;
            }

            if (!info.RequestLineValid)
            {
                status = 400;
                reason = "请求行不合法（必须是「方法 目标 HTTP/1.1」三段）。";
                return UpgradeDecision.Reject;
            }
            if (!string.Equals(info.Method, "GET", StringComparison.Ordinal))
            {
                status = 405;
                reason = "WebSocket 升级只接受 GET 方法。";
                return UpgradeDecision.Reject;
            }
            if (!info.Target.StartsWith("/", StringComparison.Ordinal))
            {
                status = 400;
                reason = "请求目标必须是绝对路径。";
                return UpgradeDecision.Reject;
            }
            if (!string.Equals(info.Version, "HTTP/1.1", StringComparison.Ordinal))
            {
                status = 400;
                reason = "WebSocket 升级要求 HTTP/1.1。";
                return UpgradeDecision.Reject;
            }

            if (!hasUpgradeHeader)
            {
                status = 400;
                reason = "缺少 Upgrade 头。";
                return UpgradeDecision.Reject;
            }
            if (!connectionWantsUpgrade)
            {
                status = 400;
                reason = "Connection 头必须包含 upgrade 令牌。";
                return UpgradeDecision.Reject;
            }
            if (!WebHttpCodec.HeaderHasToken(info, "upgrade", "websocket"))
            {
                status = 400;
                reason = "Upgrade 头必须精确包含 websocket 协议令牌。";
                return UpgradeDecision.Reject;
            }

            if (info.HasHeader("transfer-encoding"))
            {
                status = 400;
                reason = "WebSocket 升级请求不接受 Transfer-Encoding。";
                return UpgradeDecision.Reject;
            }
            if (info.GetHeaderValues("content-length").Count > 1)
            {
                status = 400;
                reason = "Content-Length 重复（解析歧义）。";
                return UpgradeDecision.Reject;
            }

            return UpgradeDecision.Handshake;
        }

        internal static async Task<(bool Ok, string SessionId)> HandshakeAsync(
            NetworkStream stream,
            HttpRequestInfo info,
            IPAddress? peerAddress,
            WebRequestAuthorityResolver authorityResolver,
            WebAuthSessionStore authStore,
            int? listenPort,
            CancellationToken cancellationToken)
        {
            string sessionId = "";
            try
            {
                WebAccessPolicy policy = authorityResolver.BuildAccessPolicy(listenPort);

                WebAuthorityOutcome outcome = authorityResolver.ResolveEffectiveAuthority(info, policy, peerAddress, listenPort);
                if (!outcome.IsAllowed)
                {
                    await WebHttpCodec.SendErrorResponseAsync(stream, outcome.ErrorCode, outcome.ErrorMessage, info, policy, cancellationToken).ConfigureAwait(false);
                    return (false, "");
                }

                if (!WebRequestAuthorityResolver.IsOriginAllowed(info, policy, outcome.Authority, listenPort))
                {
                    await WebHttpCodec.SendErrorResponseAsync(stream, 403, "Host / Origin 校验未通过。", info, policy, cancellationToken).ConfigureAwait(false);
                    return (false, "");
                }

                if (outcome.Authority.IsExternal && !policy.PasswordRequired)
                {
                    await WebHttpCodec.SendErrorResponseAsync(stream, 403,
                        "外部访问未开放：尚未配置访问口令（通过反向代理访问必须配置访问口令）。", info, policy, cancellationToken).ConfigureAwait(false);
                    return (false, "");
                }

                if (WebHttpCodec.HasLegacyPasswordQuery(info))
                {
                    await WebHttpCodec.SendErrorResponseAsync(stream, 401, "查询串口令（?pwd=）已移除，请先登录换取一次性票据。", info, policy, cancellationToken).ConfigureAwait(false);
                    return (false, "");
                }

                string? ticket = WebHttpCodec.GetSingleQueryValue(info, "ticket");
                if (ticket == null || !authStore.TryConsumeTicket(ticket, policy.PasswordFingerprint, authorityResolver.CurrentPolicyGeneration, out sessionId))
                {
                    await WebHttpCodec.SendErrorResponseAsync(stream, 401, "票据无效、已过期或已被使用。", info, policy, cancellationToken).ConfigureAwait(false);
                    return (false, "");
                }

                if (!TryGetWebSocketKey(info, out string key))
                {
                    await WebHttpCodec.SendErrorResponseAsync(stream, 400, "Sec-WebSocket-Key 缺失 / 重复 / 形态非法。", info, policy, cancellationToken).ConfigureAwait(false);
                    return (false, "");
                }

                if (!IsWebSocketVersionAcceptable(info, out string versionError))
                {
                    await WebHttpCodec.SendErrorResponseAsync(stream, 400, versionError, info, policy, cancellationToken).ConfigureAwait(false);
                    return (false, "");
                }

                string magic = key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
                byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(magic));
                string acceptKey = Convert.ToBase64String(hash);

                var response = new StringBuilder();
                response.Append("HTTP/1.1 101 Switching Protocols\r\n");
                response.Append("Connection: Upgrade\r\n");
                response.Append("Upgrade: websocket\r\n");
                response.Append($"Sec-WebSocket-Accept: {acceptKey}\r\n");
                response.Append("\r\n");

                byte[] respBytes = Encoding.UTF8.GetBytes(response.ToString());
                using var writeCts = new CancellationTokenSource(WebHttpCodec.StreamWriteTimeoutMs);
                await stream.WriteAsync(respBytes, writeCts.Token).ConfigureAwait(false);
                return (true, sessionId);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("WebSocket 握手异常: " + ex.Message);
                return (false, "");
            }
        }

        internal static int EncodeFrameHeader(int payloadLen, byte[] buffer)
        {
            int offset = 0;
            buffer[offset++] = 0x81;

            if (payloadLen < 126)
            {
                buffer[offset++] = (byte)payloadLen;
            }
            else if (payloadLen <= 65535)
            {
                buffer[offset++] = 126;
                buffer[offset++] = (byte)((payloadLen >> 8) & 0xFF);
                buffer[offset++] = (byte)(payloadLen & 0xFF);
            }
            else
            {
                buffer[offset++] = 127;
                buffer[offset++] = 0; buffer[offset++] = 0; buffer[offset++] = 0; buffer[offset++] = 0;
                buffer[offset++] = (byte)((payloadLen >> 24) & 0xFF);
                buffer[offset++] = (byte)((payloadLen >> 16) & 0xFF);
                buffer[offset++] = (byte)((payloadLen >> 8) & 0xFF);
                buffer[offset++] = (byte)(payloadLen & 0xFF);
            }
            return offset;
        }

        private static bool TryGetWebSocketKey(HttpRequestInfo info, out string key)
        {
            key = "";
            if (!info.Headers.TryGetValue("sec-websocket-key", out var list)) return false;
            if (list.Count != 1) return false;

            string value = list[0];
            if (!IsWebSocketKeyShapeValid(value)) return false;

            key = value;
            return true;
        }

        private static bool IsWebSocketVersionAcceptable(HttpRequestInfo info, out string error)
        {
            error = "";
            if (!info.Headers.TryGetValue("sec-websocket-version", out var list)) return true;
            if (list.Count != 1)
            {
                error = "Sec-WebSocket-Version 重复（解析歧义）。";
                return false;
            }
            if (!string.Equals(list[0].Trim(), "13", StringComparison.Ordinal))
            {
                error = "不支持的 Sec-WebSocket-Version（只支持 13）。";
                return false;
            }
            return true;
        }

        private static bool IsWebSocketKeyShapeValid(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            Span<byte> decoded = stackalloc byte[32];
            return Convert.TryFromBase64String(value, decoded, out int written) && written == 16;
        }
    }
}
