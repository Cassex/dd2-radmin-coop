using System;
using LiteNetLib.Utils;
using Dd2RadminCoop.Core.Domain;

namespace Dd2RadminCoop.Core.Voting
{
    public enum VoteSubmitStatus : byte
    {
        IgnoredNoActiveVote = 0,
        IgnoredInvalidOption = 1,
        RejectedGuestInHostChoiceMode = 2,
        RecordedWaitingPartner = 3,
        ResolvedImmediately = 4
    }

    public enum VoteResolutionReason : byte
    {
        HostDirectChoice = 1,
        UnanimousVote = 2,
        SingleVoterHost = 3,
        SingleVoterGuest = 4,
        CoinFlip5050 = 5,
        TimeoutFallback = 6
    }

    public sealed class VoteStateSnapshot
    {
        public int VoteId { get; set; }
        public VoteCategory Category { get; set; }
        public string ContextKey { get; set; }
        public int OptionCount { get; set; }
        public bool IsVotingMode { get; set; }
        public int? HostChoice { get; set; }
        public int? GuestChoice { get; set; }
        public float RemainingSeconds { get; set; }

        public void Write(NetDataWriter writer)
        {
            writer.Put(VoteId);
            writer.Put((byte)Category);
            writer.Put(ContextKey ?? string.Empty);
            writer.Put(OptionCount);
            writer.Put(IsVotingMode);
            writer.Put(HostChoice ?? -1);
            writer.Put(GuestChoice ?? -1);
            writer.Put(RemainingSeconds);
        }

        public static VoteStateSnapshot Read(NetDataReader reader)
        {
            int voteId = reader.GetInt();
            var cat = (VoteCategory)reader.GetByte();
            string ctx = reader.GetString();
            int optionCount = reader.GetInt();
            bool isVoting = reader.GetBool();
            int hostRaw = reader.GetInt();
            int guestRaw = reader.GetInt();
            float rem = reader.GetFloat();
            return new VoteStateSnapshot
            {
                VoteId = voteId,
                Category = cat,
                ContextKey = ctx,
                OptionCount = optionCount,
                IsVotingMode = isVoting,
                HostChoice = hostRaw >= 0 ? (int?)hostRaw : null,
                GuestChoice = guestRaw >= 0 ? (int?)guestRaw : null,
                RemainingSeconds = rem
            };
        }
    }

    public sealed class VoteResolution
    {
        public int VoteId { get; set; }
        public VoteCategory Category { get; set; }
        public string ContextKey { get; set; }
        public int WinningOption { get; set; }
        public VoteResolutionReason Reason { get; set; }
        public int? HostVote { get; set; }
        public int? GuestVote { get; set; }

        public bool WasCoinFlip => Reason == VoteResolutionReason.CoinFlip5050;

        public void Write(NetDataWriter writer)
        {
            writer.Put(VoteId);
            writer.Put((byte)Category);
            writer.Put(ContextKey ?? string.Empty);
            writer.Put(WinningOption);
            writer.Put((byte)Reason);
            writer.Put(HostVote ?? -1);
            writer.Put(GuestVote ?? -1);
        }

        public static VoteResolution Read(NetDataReader reader)
        {
            int voteId = reader.GetInt();
            var cat = (VoteCategory)reader.GetByte();
            string ctx = reader.GetString();
            int win = reader.GetInt();
            var reason = (VoteResolutionReason)reader.GetByte();
            int h = reader.GetInt();
            int g = reader.GetInt();
            return new VoteResolution
            {
                VoteId = voteId,
                Category = cat,
                ContextKey = ctx,
                WinningOption = win,
                Reason = reason,
                HostVote = h >= 0 ? (int?)h : null,
                GuestVote = g >= 0 ? (int?)g : null
            };
        }
    }

    public sealed class VoteCoordinator
    {
        private int _nextVoteId = 1;
        private VoteStateSnapshot _active;
        private readonly Random _defaultRng = new Random();

        public VoteStateSnapshot ActiveVote => _active;

        public event Action<VoteStateSnapshot> VoteChanged;
        public event Action<VoteResolution> VoteResolved;

        public VoteStateSnapshot OpenDecision(VoteCategory category, string contextKey, int optionCount, SessionRules rules)
        {
            if (optionCount <= 0) optionCount = 1;
            if (rules == null) throw new ArgumentNullException(nameof(rules));

            rules.Normalize();
            bool voting = rules.IsVotingEnabledFor(category);
            _active = new VoteStateSnapshot
            {
                VoteId = _nextVoteId++,
                Category = category,
                ContextKey = contextKey ?? string.Empty,
                OptionCount = optionCount,
                IsVotingMode = voting,
                HostChoice = null,
                GuestChoice = null,
                RemainingSeconds = voting ? rules.VoteTimeoutSeconds : 0f
            };
            VoteChanged?.Invoke(_active);
            return _active;
        }

        public void ApplyRemoteSnapshot(VoteStateSnapshot snapshot)
        {
            _active = snapshot;
            if (snapshot != null && snapshot.VoteId >= _nextVoteId)
            {
                _nextVoteId = snapshot.VoteId + 1;
            }
            VoteChanged?.Invoke(_active);
        }

        public void Cancel()
        {
            if (_active == null) return;
            _active = null;
            VoteChanged?.Invoke(null);
        }

        public VoteSubmitStatus SubmitClick(byte peerId, int optionIndex, SessionRules rules, bool partnerConnected, out VoteResolution resolution)
        {
            resolution = null;
            if (_active == null)
            {
                return VoteSubmitStatus.IgnoredNoActiveVote;
            }

            if (optionIndex < 0 || optionIndex >= _active.OptionCount)
            {
                return VoteSubmitStatus.IgnoredInvalidOption;
            }

            bool votingMode = rules != null ? rules.IsVotingEnabledFor(_active.Category) : _active.IsVotingMode;
            _active.IsVotingMode = votingMode;

            if (!votingMode || !partnerConnected)
            {
                if (peerId != SessionRules.HostPeerId)
                {
                    return VoteSubmitStatus.RejectedGuestInHostChoiceMode;
                }

                _active.HostChoice = optionIndex;
                resolution = Complete(optionIndex, VoteResolutionReason.HostDirectChoice);
                return VoteSubmitStatus.ResolvedImmediately;
            }

            if (peerId == SessionRules.HostPeerId)
            {
                _active.HostChoice = optionIndex;
            }
            else
            {
                _active.GuestChoice = optionIndex;
            }

            if (_active.HostChoice.HasValue && _active.GuestChoice.HasValue &&
                _active.HostChoice.Value == _active.GuestChoice.Value)
            {
                resolution = Complete(_active.HostChoice.Value, VoteResolutionReason.UnanimousVote);
                return VoteSubmitStatus.ResolvedImmediately;
            }

            VoteChanged?.Invoke(_active);
            return VoteSubmitStatus.RecordedWaitingPartner;
        }

        public VoteResolution TickHostTimeout(float deltaSeconds, Func<int, int> randomIntMaxExclusive = null)
        {
            if (_active == null || !_active.IsVotingMode)
            {
                return null;
            }

            _active.RemainingSeconds -= deltaSeconds;
            if (_active.RemainingSeconds > 0f)
            {
                return null;
            }

            _active.RemainingSeconds = 0f;
            var rng = randomIntMaxExclusive ?? (max => _defaultRng.Next(max));

            if (_active.HostChoice.HasValue && !_active.GuestChoice.HasValue)
            {
                return Complete(_active.HostChoice.Value, VoteResolutionReason.SingleVoterHost);
            }

            if (!_active.HostChoice.HasValue && _active.GuestChoice.HasValue)
            {
                return Complete(_active.GuestChoice.Value, VoteResolutionReason.SingleVoterGuest);
            }

            if (_active.HostChoice.HasValue && _active.GuestChoice.HasValue)
            {
                if (_active.HostChoice.Value == _active.GuestChoice.Value)
                {
                    return Complete(_active.HostChoice.Value, VoteResolutionReason.UnanimousVote);
                }

                int coin = rng(2);
                int winner = coin == 0 ? _active.HostChoice.Value : _active.GuestChoice.Value;
                return Complete(winner, VoteResolutionReason.CoinFlip5050);
            }

            return Complete(0, VoteResolutionReason.TimeoutFallback);
        }

        public void ApplyRemoteResolution(VoteResolution resolution)
        {
            _active = null;
            VoteChanged?.Invoke(null);
            if (resolution != null)
            {
                VoteResolved?.Invoke(resolution);
            }
        }

        private VoteResolution Complete(int winningOption, VoteResolutionReason reason)
        {
            var res = new VoteResolution
            {
                VoteId = _active.VoteId,
                Category = _active.Category,
                ContextKey = _active.ContextKey,
                WinningOption = winningOption,
                Reason = reason,
                HostVote = _active.HostChoice,
                GuestVote = _active.GuestChoice
            };
            _active = null;
            VoteChanged?.Invoke(null);
            VoteResolved?.Invoke(res);
            return res;
        }
    }
}
