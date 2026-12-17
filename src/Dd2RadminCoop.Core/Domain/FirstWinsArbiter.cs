using System;
using System.Collections.Generic;

namespace Dd2RadminCoop.Core.Domain
{
    public sealed class FirstWinsArbiter
    {
        private readonly Dictionary<string, double> _claimedUntil = new Dictionary<string, double>(StringComparer.Ordinal);
        private readonly double _defaultTtlSeconds;

        public FirstWinsArbiter(double defaultTtlSeconds = 1.5)
        {
            _defaultTtlSeconds = Math.Max(0.25, defaultTtlSeconds);
        }

        public void Reset()
        {
            _claimedUntil.Clear();
        }

        public bool TryClaim(string contextKey, double nowSeconds, double? customTtlSeconds = null)
        {
            if (string.IsNullOrWhiteSpace(contextKey)) return true;

            CleanupExpired(nowSeconds);
            if (_claimedUntil.TryGetValue(contextKey, out double expiresAt) && nowSeconds < expiresAt)
            {
                return false;
            }

            double ttl = customTtlSeconds.HasValue ? Math.Max(0.1, customTtlSeconds.Value) : _defaultTtlSeconds;
            _claimedUntil[contextKey] = nowSeconds + ttl;
            return true;
        }

        public bool IsClaimed(string contextKey, double nowSeconds)
        {
            if (string.IsNullOrWhiteSpace(contextKey)) return false;
            return _claimedUntil.TryGetValue(contextKey, out double expiresAt) && nowSeconds < expiresAt;
        }

        private void CleanupExpired(double nowSeconds)
        {
            if (_claimedUntil.Count == 0) return;

            List<string> expired = null;
            foreach (var kv in _claimedUntil)
            {
                if (nowSeconds >= kv.Value)
                {
                    if (expired == null) expired = new List<string>();
                    expired.Add(kv.Key);
                }
            }

            if (expired != null)
            {
                for (int i = 0; i < expired.Count; i++)
                {
                    _claimedUntil.Remove(expired[i]);
                }
            }
        }
    }
}
