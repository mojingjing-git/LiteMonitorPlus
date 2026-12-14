using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace LiteMonitor.WebServer
{
    internal sealed class WebSessionRecord
    {
        public string Id = "";
        public long CreatedTicks;
        public long LastUsedTicks;
        public string PasswordFingerprint = "";
        public int PolicyGeneration;
        public bool Revoked;
    }

    internal sealed class WsClientBinding
    {
        public int Generation;
        public string SessionId = "";
        public int PolicyGeneration;
    }

    internal sealed class WebTicketRecord
    {
        public string Id = "";
        public long ExpiryTicks;
        public bool Used;
        public string SessionId = "";
        public string PasswordFingerprint = "";
        public int PolicyGeneration;
    }

    /// <summary>
    /// 进程内主会话、一次性 WebSocket 票据与 HMAC-SHA256 CSRF 校验存储。
    /// </summary>
    internal sealed class WebAuthSessionStore
    {
        internal const string CsrfHeaderName = "X-LiteMonitor-CSRF";
        internal const string CsrfMessage = "liteMonitor-csrf-v1";

        private readonly object _gate = new();
        private readonly Dictionary<string, WebSessionRecord> _sessions = new();
        private readonly Dictionary<string, WebTicketRecord> _tickets = new();
        private readonly TimeProvider _time;
        private readonly long _sessionAbsoluteTtlTicks;
        private readonly long _sessionIdleTtlTicks;
        private readonly long _ticketTtlTicks;

        public WebAuthSessionStore(
            TimeProvider time,
            TimeSpan sessionAbsoluteTtl,
            TimeSpan sessionIdleTtl,
            TimeSpan ticketTtl)
        {
            _time = time;
            _sessionAbsoluteTtlTicks = ToTicks(time, sessionAbsoluteTtl);
            _sessionIdleTtlTicks = ToTicks(time, sessionIdleTtl);
            _ticketTtlTicks = ToTicks(time, ticketTtl);
        }

        private static long ToTicks(TimeProvider time, TimeSpan span)
        {
            if (span <= TimeSpan.Zero) return 0;
            double ticks = time.TimestampFrequency * span.TotalSeconds;
            if (ticks <= 0) return 0;
            if (ticks >= long.MaxValue) return long.MaxValue;
            return (long)ticks;
        }

        internal static string GenerateSecureToken() =>
            Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

        private static string Base64UrlEncode(byte[] data) =>
            Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        internal static string ComputeCsrfToken(string sessionId)
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(sessionId ?? ""));
            return Base64UrlEncode(hmac.ComputeHash(Encoding.UTF8.GetBytes(CsrfMessage)));
        }

        internal static bool CheckCsrfHeader(HttpRequestInfo request, string sessionId)
        {
            string? supplied = request.GetSingleHeader(CsrfHeaderName);
            if (string.IsNullOrEmpty(supplied)) return false;
            string expected = ComputeCsrfToken(sessionId);
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(supplied),
                Encoding.UTF8.GetBytes(expected));
        }

        internal WebSessionRecord CreateSession(
            string passwordFingerprint,
            int currentPolicyGeneration,
            out List<string> prunedSessionIds)
        {
            long now = _time.GetTimestamp();
            var record = new WebSessionRecord
            {
                Id = GenerateSecureToken(),
                CreatedTicks = now,
                LastUsedTicks = now,
                PasswordFingerprint = passwordFingerprint ?? "",
                PolicyGeneration = currentPolicyGeneration
            };

            lock (_gate)
            {
                _sessions[record.Id] = record;
                prunedSessionIds = PruneSessionsLocked(now);
            }

            return record;
        }

        internal bool TryGetSession(
            string sessionId,
            string passwordFingerprint,
            int currentPolicyGeneration,
            out WebSessionRecord record,
            out bool passwordChangedRevokeAll,
            out bool sessionExpiredOrRevoked)
        {
            record = null!;
            passwordChangedRevokeAll = false;
            sessionExpiredOrRevoked = false;
            if (string.IsNullOrEmpty(sessionId)) return false;

            lock (_gate)
            {
                if (!_sessions.TryGetValue(sessionId, out var s)) return false;

                if (s.Revoked)
                {
                    _sessions.Remove(sessionId);
                    sessionExpiredOrRevoked = true;
                }
                else if (!string.Equals(s.PasswordFingerprint, passwordFingerprint ?? "", StringComparison.Ordinal))
                {
                    passwordChangedRevokeAll = true;
                }
                else if (s.PolicyGeneration != currentPolicyGeneration)
                {
                    _sessions.Remove(sessionId);
                    sessionExpiredOrRevoked = true;
                }
                else
                {
                    long now = _time.GetTimestamp();
                    if (_sessionAbsoluteTtlTicks > 0 && now - s.CreatedTicks >= _sessionAbsoluteTtlTicks)
                    {
                        _sessions.Remove(sessionId);
                        sessionExpiredOrRevoked = true;
                    }
                    else if (_sessionIdleTtlTicks > 0 && now - s.LastUsedTicks >= _sessionIdleTtlTicks)
                    {
                        _sessions.Remove(sessionId);
                        sessionExpiredOrRevoked = true;
                    }
                    else
                    {
                        s.LastUsedTicks = now;
                        record = s;
                    }
                }
            }

            return record != null;
        }

        internal void RevokeSession(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return;
            lock (_gate)
            {
                if (_sessions.TryGetValue(sessionId, out var s))
                {
                    s.Revoked = true;
                    _sessions.Remove(sessionId);
                }
            }
        }

        internal void ClearAll()
        {
            lock (_gate)
            {
                _sessions.Clear();
                _tickets.Clear();
            }
        }

        internal bool TryTouchSessionForWebSocket(string sessionId, int currentPolicyGeneration)
        {
            if (string.IsNullOrEmpty(sessionId)) return true;

            lock (_gate)
            {
                if (!_sessions.TryGetValue(sessionId, out var s)) return false;
                if (s.Revoked) return false;
                if (s.PolicyGeneration != currentPolicyGeneration) return false;

                long now = _time.GetTimestamp();
                if (_sessionAbsoluteTtlTicks > 0 && now - s.CreatedTicks >= _sessionAbsoluteTtlTicks) return false;
                if (_sessionIdleTtlTicks > 0 && now - s.LastUsedTicks >= _sessionIdleTtlTicks) return false;

                s.LastUsedTicks = now;
                return true;
            }
        }

        internal string CreateTicket(string sessionId, string passwordFingerprint, int currentPolicyGeneration)
        {
            long now = _time.GetTimestamp();
            var ticket = new WebTicketRecord
            {
                Id = GenerateSecureToken(),
                ExpiryTicks = now + _ticketTtlTicks,
                SessionId = sessionId ?? "",
                PasswordFingerprint = passwordFingerprint ?? "",
                PolicyGeneration = currentPolicyGeneration
            };

            lock (_gate)
            {
                _tickets[ticket.Id] = ticket;
                var expired = new List<string>();
                foreach (var kv in _tickets)
                {
                    if (now >= kv.Value.ExpiryTicks) expired.Add(kv.Key);
                }
                foreach (string id in expired) _tickets.Remove(id);
            }
            return ticket.Id;
        }

        internal bool TryConsumeTicket(
            string ticketId,
            string passwordFingerprint,
            int currentPolicyGeneration,
            out string sessionId)
        {
            sessionId = "";
            if (string.IsNullOrEmpty(ticketId)) return false;

            lock (_gate)
            {
                if (!_tickets.TryGetValue(ticketId, out var t)) return false;
                _tickets.Remove(ticketId);

                if (t.Used) return false;
                if (_time.GetTimestamp() >= t.ExpiryTicks) return false;
                if (!string.Equals(t.PasswordFingerprint, passwordFingerprint ?? "", StringComparison.Ordinal)) return false;
                if (t.PolicyGeneration != currentPolicyGeneration) return false;

                if (!string.IsNullOrEmpty(t.SessionId) && !SessionStillValidLocked(t.SessionId, passwordFingerprint, currentPolicyGeneration))
                {
                    return false;
                }

                sessionId = t.SessionId ?? "";
                return true;
            }
        }

        private bool SessionStillValidLocked(string sessionId, string? passwordFingerprint, int currentPolicyGeneration)
        {
            if (!_sessions.TryGetValue(sessionId, out var s)) return false;
            if (s.Revoked) return false;
            if (!string.Equals(s.PasswordFingerprint, passwordFingerprint ?? "", StringComparison.Ordinal)) return false;
            if (s.PolicyGeneration != currentPolicyGeneration) return false;
            long now = _time.GetTimestamp();
            if (_sessionAbsoluteTtlTicks > 0 && now - s.CreatedTicks >= _sessionAbsoluteTtlTicks) return false;
            if (_sessionIdleTtlTicks > 0 && now - s.LastUsedTicks >= _sessionIdleTtlTicks) return false;
            return true;
        }

        private List<string> PruneSessionsLocked(long now)
        {
            var expired = new List<string>();
            foreach (var kv in _sessions)
            {
                if (kv.Value.Revoked) { expired.Add(kv.Key); continue; }
                if (_sessionAbsoluteTtlTicks > 0 && now - kv.Value.CreatedTicks >= _sessionAbsoluteTtlTicks) { expired.Add(kv.Key); continue; }
                if (_sessionIdleTtlTicks > 0 && now - kv.Value.LastUsedTicks >= _sessionIdleTtlTicks) { expired.Add(kv.Key); }
            }
            foreach (string id in expired) _sessions.Remove(id);
            return expired;
        }
    }
}
