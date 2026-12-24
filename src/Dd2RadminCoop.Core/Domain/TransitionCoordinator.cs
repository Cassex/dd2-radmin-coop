using System;
using Dd2RadminCoop.Core.Protocol;

namespace Dd2RadminCoop.Core.Domain
{
    public sealed class TransitionCoordinator
    {
        private readonly FirstWinsArbiter _arbiter;
        private readonly double _transitionLockTtlSeconds;
        private uint _hostTransitionCounter;

        public uint LastCommittedTransitionId { get; private set; }
        public SceneTransitionKind LastCommittedKind { get; private set; }
        public string LastCommittedTargetMode { get; private set; } = string.Empty;
        public uint ActiveTransitionId { get; private set; }
        public string ActiveTargetMode { get; private set; } = string.Empty;
        public double ActiveStartedAt { get; private set; }

        public bool HasActiveTransition => ActiveTransitionId != 0 && !string.IsNullOrEmpty(ActiveTargetMode);

        public TransitionCoordinator(FirstWinsArbiter arbiter = null, double transitionLockTtlSeconds = 3.0)
        {
            _arbiter = arbiter ?? new FirstWinsArbiter(1.5);
            _transitionLockTtlSeconds = Math.Max(0.5, transitionLockTtlSeconds);
        }

        public void ResetForNewSession()
        {
            _arbiter.Reset();
            _hostTransitionCounter = 0;
            LastCommittedTransitionId = 0;
            LastCommittedKind = SceneTransitionKind.None;
            LastCommittedTargetMode = string.Empty;
            ActiveTransitionId = 0;
            ActiveTargetMode = string.Empty;
            ActiveStartedAt = 0;
        }

        public bool TryAcceptIntentOnHost(
            SceneTransitionPacket intent,
            double nowSeconds,
            out SceneTransitionPacket commitPacket)
        {
            commitPacket = null;
            if (intent == null || intent.Kind == SceneTransitionKind.None) return false;

            string claimKey = BuildClaimKey(intent.Kind, intent.ContextKey);
            // Check BOTH locks BEFORE claiming either so a rejected intent never poisons its own claimKey!
            if (_arbiter.IsClaimed(claimKey, nowSeconds) || _arbiter.IsClaimed("transition:global", nowSeconds))
            {
                return false;
            }
            if (!_arbiter.TryClaim(claimKey, nowSeconds, _transitionLockTtlSeconds))
            {
                return false;
            }
            if (!_arbiter.TryClaim("transition:global", nowSeconds, Math.Min(2.0, _transitionLockTtlSeconds)))
            {
                return false;
            }

            _hostTransitionCounter++;
            if (_hostTransitionCounter == 0) _hostTransitionCounter = 1;

            commitPacket = new SceneTransitionPacket
            {
                TransitionId = _hostTransitionCounter,
                SenderPeerId = intent.SenderPeerId,
                Kind = intent.Kind,
                TargetMode = intent.TargetMode ?? string.Empty,
                ContextKey = intent.ContextKey ?? string.Empty,
                RngBundleCompressed = intent.RngBundleCompressed ?? Array.Empty<byte>()
            };

            LastCommittedTransitionId = commitPacket.TransitionId;
            LastCommittedKind = commitPacket.Kind;
            LastCommittedTargetMode = commitPacket.TargetMode;
            ActiveTransitionId = commitPacket.TransitionId;
            ActiveTargetMode = commitPacket.TargetMode;
            ActiveStartedAt = nowSeconds;
            return true;
        }

        public bool TryAcceptCommitOnGuest(SceneTransitionPacket commit, double nowSeconds)
        {
            if (commit == null || commit.TransitionId == 0 || commit.Kind == SceneTransitionKind.None)
            {
                return false;
            }

            if (commit.TransitionId <= LastCommittedTransitionId)
            {
                return false;
            }

            LastCommittedTransitionId = commit.TransitionId;
            LastCommittedKind = commit.Kind;
            LastCommittedTargetMode = commit.TargetMode ?? string.Empty;
            ActiveTransitionId = commit.TransitionId;
            ActiveTargetMode = commit.TargetMode ?? string.Empty;
            ActiveStartedAt = nowSeconds;
            return true;
        }

        public void OnLocalModeChanged(string newMode)
        {
            if (!HasActiveTransition) return;
            if (!string.IsNullOrEmpty(newMode) && string.Equals(newMode, ActiveTargetMode, StringComparison.Ordinal))
            {
                ActiveTransitionId = 0;
                ActiveTargetMode = string.Empty;
                ActiveStartedAt = 0;
            }
        }

        public bool IsModeMismatchAfterTransition(string hostMode, string partnerMode, double nowSeconds, double graceSeconds = 5.0)
        {
            if (string.IsNullOrEmpty(hostMode) || string.IsNullOrEmpty(partnerMode)) return false;
            if (string.Equals(partnerMode, "LOADING", StringComparison.Ordinal)) return false;
            if (string.Equals(hostMode, partnerMode, StringComparison.Ordinal)) return false;
            if (HasActiveTransition && nowSeconds - ActiveStartedAt < graceSeconds) return false;
            return true;
        }

        private static string BuildClaimKey(SceneTransitionKind kind, string contextKey)
        {
            return string.IsNullOrWhiteSpace(contextKey)
                ? $"transition:{(byte)kind}"
                : $"transition:{(byte)kind}:{contextKey.Trim()}";
        }
    }
}
