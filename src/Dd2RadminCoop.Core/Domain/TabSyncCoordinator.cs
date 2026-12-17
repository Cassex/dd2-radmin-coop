using System;
using Dd2RadminCoop.Core.Protocol;

namespace Dd2RadminCoop.Core.Domain
{
    public enum TabBarrierState : byte
    {
        Idle = 0,
        WaitingHostCommit = 1,
        WaitingPartnerAck = 2,
        WaitingBarrierRelease = 3
    }

    public sealed class TabSyncCoordinator
    {
        public const double DefaultTimeoutSeconds = 3.0;

        public double TimeoutSeconds { get; set; } = DefaultTimeoutSeconds;
        public TabBarrierState State { get; private set; } = TabBarrierState.Idle;
        public uint LastCommittedSeq { get; private set; }
        public uint ActiveSeq { get; private set; }
        public TabSwitchPacket ActivePacket { get; private set; }
        public TabSwitchPacket LastCommittedPacket { get; private set; }
        public double BarrierStartedAt { get; private set; }
        public string StatusText { get; private set; } = string.Empty;

        public bool IsBarrierActive => State != TabBarrierState.Idle;

        public void Reset()
        {
            State = TabBarrierState.Idle;
            ActiveSeq = 0;
            ActivePacket = null;
            BarrierStartedAt = 0;
            StatusText = string.Empty;
        }

        public void ResetForNewScene()
        {
            Reset();
            LastCommittedPacket = null;
        }

        public TabSwitchPacket BeginHostLocalSwitch(
            TabSwitchScope scope,
            TabSwitchAction action,
            string targetKey,
            int subIndex,
            uint actorGuid,
            double nowSeconds)
        {
            uint nextSeq = LastCommittedSeq + 1;
            var commit = new TabSwitchPacket
            {
                TabSeq = nextSeq,
                ClientSeenSeq = LastCommittedSeq,
                InitiatorPeerId = SessionRules.HostPeerId,
                Scope = scope,
                Action = action,
                TargetKey = targetKey ?? string.Empty,
                SubIndex = subIndex,
                ActorGuid = actorGuid
            };

            LastCommittedSeq = nextSeq;
            ActiveSeq = nextSeq;
            ActivePacket = commit;
            LastCommittedPacket = commit;
            State = TabBarrierState.WaitingPartnerAck;
            BarrierStartedAt = nowSeconds;
            StatusText = "Синхронизация вкладки с напарником...";
            return commit;
        }

        public TabSwitchPacket BeginGuestLocalRequest(
            TabSwitchScope scope,
            TabSwitchAction action,
            string targetKey,
            int subIndex,
            uint actorGuid,
            double nowSeconds)
        {
            var req = new TabSwitchPacket
            {
                TabSeq = 0,
                ClientSeenSeq = LastCommittedSeq,
                InitiatorPeerId = SessionRules.GuestPeerId,
                Scope = scope,
                Action = action,
                TargetKey = targetKey ?? string.Empty,
                SubIndex = subIndex,
                ActorGuid = actorGuid
            };

            ActiveSeq = 0;
            ActivePacket = req;
            State = TabBarrierState.WaitingHostCommit;
            BarrierStartedAt = nowSeconds;
            StatusText = "Синхронизация вкладки с Хостом...";
            return req;
        }

        /// <summary>
        /// Host arbitrates incoming Guest tab-switch request.
        /// If Host already has an active barrier or a newer committed sequence, Host wins the race
        /// and returns false (caller may re-send LastCommittedPacket if needed).
        /// </summary>
        public bool TryAcceptGuestRequestOnHost(
            TabSwitchPacket request,
            double nowSeconds,
            out TabSwitchPacket commitPacket)
        {
            commitPacket = null;
            if (request == null) return false;

            // Race condition: Host already initiated a barrier or committed a newer tabSeq -> Host wins!
            if (State == TabBarrierState.WaitingPartnerAck || request.ClientSeenSeq < LastCommittedSeq)
            {
                return false;
            }

            uint nextSeq = LastCommittedSeq + 1;
            commitPacket = new TabSwitchPacket
            {
                TabSeq = nextSeq,
                ClientSeenSeq = request.ClientSeenSeq,
                InitiatorPeerId = SessionRules.GuestPeerId,
                Scope = request.Scope,
                Action = request.Action,
                TargetKey = request.TargetKey ?? string.Empty,
                SubIndex = request.SubIndex,
                ActorGuid = request.ActorGuid
            };

            LastCommittedSeq = nextSeq;
            ActiveSeq = nextSeq;
            ActivePacket = commitPacket;
            LastCommittedPacket = commitPacket;
            State = TabBarrierState.WaitingPartnerAck;
            BarrierStartedAt = nowSeconds;
            StatusText = "Синхронизация вкладки с напарником...";
            return true;
        }

        public bool ApplyCommitOnGuest(TabSwitchPacket commit, double nowSeconds)
        {
            if (commit == null || commit.TabSeq <= LastCommittedSeq)
            {
                return false;
            }

            LastCommittedSeq = commit.TabSeq;
            ActiveSeq = commit.TabSeq;
            ActivePacket = commit;
            LastCommittedPacket = commit;
            State = TabBarrierState.WaitingBarrierRelease;
            BarrierStartedAt = nowSeconds;
            StatusText = "Переключение вкладки...";
            return true;
        }

        public bool HandlePartnerAckOnHost(uint ackSeq)
        {
            if (State != TabBarrierState.WaitingPartnerAck) return false;
            if (ackSeq != ActiveSeq) return false;

            State = TabBarrierState.Idle;
            ActiveSeq = 0;
            ActivePacket = null;
            StatusText = string.Empty;
            return true;
        }

        public bool ApplyReleaseOnGuest(uint releaseSeq)
        {
            if (State == TabBarrierState.Idle) return false;
            if (releaseSeq < ActiveSeq) return false;

            State = TabBarrierState.Idle;
            ActiveSeq = 0;
            ActivePacket = null;
            StatusText = string.Empty;
            return true;
        }

        public bool TickTimeout(double nowSeconds, out uint timedOutSeq)
        {
            timedOutSeq = 0;
            if (State == TabBarrierState.Idle) return false;
            if (nowSeconds - BarrierStartedAt < TimeoutSeconds) return false;

            timedOutSeq = ActiveSeq;
            State = TabBarrierState.Idle;
            ActiveSeq = 0;
            ActivePacket = null;
            StatusText = string.Empty;
            return true;
        }
    }
}
