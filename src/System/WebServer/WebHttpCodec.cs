using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LiteMonitor.WebServer
{
    internal sealed class HttpRequestInfo
    {
        public string Method = "";
        public string Target = "";
        public string Path = "";
        public string Query = "";
        public string Version = "";
        public bool RequestLineValid;
        public bool HeaderBlockComplete;
        public string HeaderProblem = "";
        public readonly Dictionary<string, List<string>> Headers = new(StringComparer.OrdinalIgnoreCase);

        public string? GetSingleHeader(string name)
        {
            if (!Headers.TryGetValue(name, out var list) || list.Count != 1) return null;
            return list[0];
        }

        public bool HasHeader(string name) => Headers.ContainsKey(name);

        public IReadOnlyList<string> GetHeaderValues(string name)
        {
            if (Headers.TryGetValue(name, out var list)) return list;
            return Array.Empty<string>();
        }
    }

    internal enum UpgradeDecision
    {
        NotUpgrade,
        Handshake,
        Reject,
    }

    /// <summary>
    /// RFC 7230 严格 HTTP 请求解析、JSON 请求体校验与响应写出编解码器。
    /// </summary>
    internal static class WebHttpCodec
    {
        internal const string SessionCookieName = "lmsid";
        internal const int MaxRequestBodyBytes = 4096;
        internal const int StreamWriteTimeoutMs = 5000;

        internal static async Task<(int BytesRead, int HeaderEnd)> ReadHeaderAsync(
            NetworkStream stream, byte[] buffer, CancellationToken cancellationToken)
        {
            int totalBytes = 0;
            int headerEnd = -1;
            while (totalBytes < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer, totalBytes, buffer.Length - totalBytes, cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0) break;

                totalBytes += read;
                int found = FindHeaderEnd(buffer, totalBytes);
                if (found >= 0)
                {
                    headerEnd = found;
                    return (totalBytes, headerEnd);
                }
            }
            return (totalBytes, headerEnd);
        }

        internal static byte[] SliceOf(byte[] source, int offset, int count)
        {
            var result = new byte[count];
            Buffer.BlockCopy(source, offset, result, 0, count);
            return result;
        }

        private static int FindHeaderEnd(byte[] buffer, int length)
        {
            for (int i = 0; i < length - 3; i++)
            {
                if (buffer[i] == 13 && buffer[i + 1] == 10 && buffer[i + 2] == 13 && buffer[i + 3] == 10)
                    return i + 4;
            }
            return -1;
        }

        internal static HttpRequestInfo ParseRequest(string raw)
        {
            var info = new HttpRequestInfo();
            string[] lines = raw.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);

            string first = lines.Length > 0 ? lines[0].TrimEnd('\r') : "";
            if (first.Length == 0) return info;

            string[] parts = first.Split(' ');
            if (parts.Length >= 2)
            {
                info.Method = parts[0];
                info.Target = parts[1];
            }
            if (parts.Length >= 3) info.Version = parts[2];

            info.RequestLineValid = parts.Length == 3
                && parts[0].Length > 0 && parts[1].Length > 0 && parts[2].Length > 0;

            int q = info.Target.IndexOf('?');
            if (q >= 0)
            {
                info.Path = info.Target.Substring(0, q);
                info.Query = info.Target.Substring(q + 1);
            }
            else
            {
                info.Path = info.Target;
            }

            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd('\r');
                if (line.Length == 0)
                {
                    info.HeaderBlockComplete = true;
                    break;
                }

                if (line[0] == ' ' || line[0] == '\t')
                {
                    if (info.HeaderProblem.Length == 0) info.HeaderProblem = "头字段折行（obs-fold）不被接受。";
                    continue;
                }

                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    if (info.HeaderProblem.Length == 0) info.HeaderProblem = "头字段行缺少冒号。";
                    continue;
                }

                string rawName = line.Substring(0, colon);
                if (!IsValidFieldName(rawName))
                {
                    if (info.HeaderProblem.Length == 0) info.HeaderProblem = "头字段名非法（不允许空白或分隔符）。";
                    continue;
                }

                string name = rawName.ToLowerInvariant();
                string value = TrimOws(line.Substring(colon + 1));

                if (!info.Headers.TryGetValue(name, out var list))
                {
                    list = new List<string>();
                    info.Headers[name] = list;
                }
                list.Add(value);
            }

            return info;
        }

        internal static bool IsValidFieldName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (char c in name)
            {
                if (c >= 'a' && c <= 'z') continue;
                if (c >= 'A' && c <= 'Z') continue;
                if (c >= '0' && c <= '9') continue;
                switch (c)
                {
                    case '!': case '#': case '$': case '%': case '&': case '\'':
                    case '*': case '+': case '-': case '.': case '^': case '_':
                    case '`': case '|': case '~':
                        continue;
                    default:
                        return false;
                }
            }
            return true;
        }

        internal static string TrimOws(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            int start = 0;
            int end = value.Length;
            while (start < end && (value[start] == ' ' || value[start] == '\t')) start++;
            while (end > start && (value[end - 1] == ' ' || value[end - 1] == '\t')) end--;
            return value.Substring(start, end - start);
        }

        internal static bool HeaderHasToken(HttpRequestInfo info, string headerName, string token)
        {
            foreach (string value in info.GetHeaderValues(headerName))
            {
                foreach (string part in value.Split(','))
                {
                    if (string.Equals(TrimOws(part), token, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return false;
        }

        internal static bool HasLegacyPasswordQuery(HttpRequestInfo info)
        {
            foreach (var pair in ParseQueryPairs(info.Query))
            {
                if (string.Equals(pair.Key, "pwd", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        internal static List<KeyValuePair<string, string>> ParseQueryPairs(string query)
        {
            var result = new List<KeyValuePair<string, string>>();
            if (string.IsNullOrEmpty(query)) return result;

            foreach (string part in query.Split('&'))
            {
                if (part.Length == 0) continue;
                int eq = part.IndexOf('=');
                string rawName = eq >= 0 ? part.Substring(0, eq) : part;
                string rawValue = eq >= 0 ? part.Substring(eq + 1) : "";
                result.Add(new KeyValuePair<string, string>(UrlDecode(rawName), UrlDecode(rawValue)));
            }
            return result;
        }

        internal static string UrlDecode(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            try { return Uri.UnescapeDataString(value); }
            catch (ArgumentException) { return ""; }
            catch (UriFormatException) { return ""; }
        }

        internal static string? GetSingleQueryValue(HttpRequestInfo info, string name)
        {
            string? found = null;
            foreach (var pair in ParseQueryPairs(info.Query))
            {
                if (!string.Equals(pair.Key, name, StringComparison.Ordinal)) continue;
                if (found != null) return null;
                found = pair.Value;
            }
            return found;
        }

        internal static string? GetSessionCookie(HttpRequestInfo info)
        {
            string? cookieHeader = info.GetSingleHeader("cookie");
            if (string.IsNullOrEmpty(cookieHeader)) return null;

            string? found = null;
            foreach (string part in cookieHeader.Split(';'))
            {
                string item = part.Trim();
                if (item.Length == 0) continue;
                int eq = item.IndexOf('=');
                string name = eq >= 0 ? item.Substring(0, eq).Trim() : item;
                if (!string.Equals(name, SessionCookieName, StringComparison.Ordinal)) continue;

                if (found != null) return null;
                found = eq >= 0 ? item.Substring(eq + 1).Trim() : "";
            }
            return found;
        }

        internal static async Task<byte[]?> ReadJsonBodyAsync(
            NetworkStream stream,
            HttpRequestInfo info,
            byte[] leftoverBody,
            WebAccessPolicy policy,
            TimeSpan readTimeout,
            CancellationToken cancellationToken)
        {
            if (info.HasHeader("transfer-encoding"))
            {
                await SendErrorResponseAsync(stream, 400, "不支持分块传输（必须有 Content-Length）。", info, policy, cancellationToken).ConfigureAwait(false);
                return null;
            }

            string? contentLengthRaw = info.GetSingleHeader("content-length");
            if (contentLengthRaw == null)
            {
                await SendErrorResponseAsync(stream, 400, "缺少 Content-Length。", info, policy, cancellationToken).ConfigureAwait(false);
                return null;
            }
            if (!int.TryParse(contentLengthRaw, out int contentLength) || contentLength < 0)
            {
                await SendErrorResponseAsync(stream, 400, "Content-Length 非法。", info, policy, cancellationToken).ConfigureAwait(false);
                return null;
            }

            if (contentLength > MaxRequestBodyBytes)
            {
                await SendErrorResponseAsync(stream, 400, $"请求体超过上限（{MaxRequestBodyBytes} 字节）。", info, policy, cancellationToken).ConfigureAwait(false);
                return null;
            }

            string? contentType = info.GetSingleHeader("content-type");
            if (!IsJsonContentType(contentType))
            {
                await SendErrorResponseAsync(stream, 400, "Content-Type 必须是 application/json（charset=utf-8）。", info, policy, cancellationToken).ConfigureAwait(false);
                return null;
            }

            if (contentLength == 0)
            {
                await SendErrorResponseAsync(stream, 400, "请求体为空。", info, policy, cancellationToken).ConfigureAwait(false);
                return null;
            }

            byte[] buffer = new byte[contentLength];
            int total = 0;
            if (leftoverBody != null && leftoverBody.Length > 0)
            {
                int take = Math.Min(leftoverBody.Length, contentLength);
                Buffer.BlockCopy(leftoverBody, 0, buffer, 0, take);
                total = take;
            }

            using (var readCts = new CancellationTokenSource(readTimeout))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(readCts.Token, cancellationToken))
            {
                try
                {
                    while (total < contentLength)
                    {
                        int read = await stream.ReadAsync(buffer, total, contentLength - total, linked.Token).ConfigureAwait(false);
                        if (read == 0) break;
                        total += read;
                    }
                }
                catch (OperationCanceledException)
                {
                    await SendErrorResponseAsync(stream, 408, "读取请求体超时。", info, policy, cancellationToken).ConfigureAwait(false);
                    return null;
                }
                catch (IOException)
                {
                    return null;
                }
            }

            if (total != contentLength)
            {
                await SendErrorResponseAsync(stream, 400, "请求体长度与 Content-Length 不一致。", info, policy, cancellationToken).ConfigureAwait(false);
                return null;
            }

            return buffer;
        }

        internal static bool IsJsonContentType(string? contentType)
        {
            if (string.IsNullOrEmpty(contentType)) return false;
            string[] parts = contentType.Split(';');
            string media = parts[0].Trim().ToLowerInvariant();
            if (media != "application/json") return false;

            for (int i = 1; i < parts.Length; i++)
            {
                string param = parts[i].Trim();
                int eq = param.IndexOf('=');
                if (eq <= 0) continue;
                string name = param.Substring(0, eq).Trim().ToLowerInvariant();
                string value = param.Substring(eq + 1).Trim().Trim('"').ToLowerInvariant();
                if (name == "charset" && value != "utf-8" && value != "utf8") return false;
            }
            return true;
        }

        internal static bool TryParseStrictStringFieldBody(byte[] body, string expectedFieldName, out string value)
        {
            value = "";
            try
            {
                var reader = new Utf8JsonReader(body);
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;

                bool seen = false;
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndObject) return seen;
                    if (reader.TokenType != JsonTokenType.PropertyName) return false;
                    string name = reader.GetString() ?? "";
                    if (!reader.Read()) return false;

                    if (string.Equals(name, expectedFieldName, StringComparison.Ordinal))
                    {
                        if (seen) return false;
                        if (reader.TokenType != JsonTokenType.String) return false;
                        value = reader.GetString() ?? "";
                        seen = true;
                    }
                    else
                    {
                        if (reader.TokenType == JsonTokenType.StartObject || reader.TokenType == JsonTokenType.StartArray)
                        {
                            reader.Skip();
                        }
                    }
                }
                return false;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        internal static async Task SendHttpResponseAsync(
            NetworkStream stream,
            int code,
            string type,
            byte[] body,
            int len,
            HttpRequestInfo? request = null,
            WebAccessPolicy? policy = null,
            List<string>? extraHeaders = null,
            CancellationToken cancellationToken = default)
        {
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(code).Append(' ').Append(GetReasonPhrase(code)).Append("\r\n");
            sb.Append("Content-Type: ").Append(type).Append("\r\n");
            sb.Append("Content-Length: ").Append(len).Append("\r\n");
            if (extraHeaders != null)
            {
                foreach (string h in extraHeaders) sb.Append(h).Append("\r\n");
            }
            AppendCorsHeaders(sb, request, policy);
            sb.Append("Connection: close\r\n\r\n");

            byte[] hBytes = Encoding.UTF8.GetBytes(sb.ToString());
            using var writeCts = new CancellationTokenSource(StreamWriteTimeoutMs);
            await stream.WriteAsync(hBytes, writeCts.Token).ConfigureAwait(false);
            if (len > 0) await stream.WriteAsync(body.AsMemory(0, len), writeCts.Token).ConfigureAwait(false);
        }

        internal static Task SendErrorResponseAsync(
            NetworkStream stream,
            int code,
            string message,
            HttpRequestInfo? request = null,
            WebAccessPolicy? policy = null,
            CancellationToken cancellationToken = default)
        {
            byte[] data = Encoding.UTF8.GetBytes(message ?? "");
            return SendHttpResponseAsync(stream, code, "text/plain; charset=utf-8", data, data.Length, request, policy, cancellationToken: cancellationToken);
        }

        internal static Task SendPreflightResponseAsync(
            NetworkStream stream,
            HttpRequestInfo request,
            WebAccessPolicy policy,
            CancellationToken cancellationToken = default)
        {
            var extra = new List<string>
            {
                "Access-Control-Allow-Methods: GET, POST, OPTIONS",
                "Access-Control-Allow-Headers: Content-Type, X-LiteMonitor-CSRF"
            };
            return SendHttpResponseAsync(stream, 204, "text/plain; charset=utf-8", Array.Empty<byte>(), 0, request, policy, extra, cancellationToken);
        }

        internal static void AppendCorsHeaders(StringBuilder sb, HttpRequestInfo? request, WebAccessPolicy? policy)
        {
            if (request == null || policy == null) return;
            string? origin = request.GetSingleHeader("origin");
            if (string.IsNullOrEmpty(origin)) return;
            if (policy.AllowedOrigins.Count == 0) return;

            string normalized = origin.Trim().TrimEnd('/');
            if (!policy.AllowedOrigins.Contains(normalized)) return;

            sb.Append("Access-Control-Allow-Origin: ").Append(normalized).Append("\r\n");
            sb.Append("Access-Control-Allow-Credentials: true\r\n");
            sb.Append("Vary: Origin\r\n");
        }

        internal static string GetReasonPhrase(int code) => code switch
        {
            200 => "OK",
            204 => "No Content",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            408 => "Request Timeout",
            429 => "Too Many Requests",
            431 => "Request Header Fields Too Large",
            500 => "Internal Server Error",
            503 => "Service Unavailable",
            _ => "OK",
        };
    }
}
