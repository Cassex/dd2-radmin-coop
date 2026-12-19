using System;
using System.Linq;
using LiteNetLib.Utils;

namespace Dd2RadminCoop.Core.Domain
{
    public enum VoteCategory : byte
    {
        RoadFork = 1,
        EncounterChoice = 2,
        Retreat = 3,
        RegionSelect = 4,
        LootAction = 5,
        StagecoachUpgrade = 6,
        ShrineHeroSelect = 7,
        AltarConfession = 8
    }

    public sealed class SessionRules
    {
        public const byte HostPeerId = 0;
        public const byte GuestPeerId = 1;

        public bool FullSyncMode { get; set; } = true;
        public bool SyncInnAndCrossroadsTabs { get; set; } = true;
        public bool ForkVotingEnabled { get; set; } = false;
        public bool EncounterVotingEnabled { get; set; } = false;
        public bool RequireApprovalForGuestSpend { get; set; } = false;
        public int VoteTimeoutSeconds { get; set; } = 20;
        public byte DriverPeerId { get; set; } = HostPeerId;
        public bool HostAfkDelegated { get; set; } = false;
        public bool GuestAfkDelegated { get; set; } = false;
        public int[] GuestHeroSlots { get; set; } = new[] { 2, 3 };

        public bool CanTriggerKeyDecision(byte peerId)
        {
            return FullSyncMode || peerId == HostPeerId;
        }

        public bool CanTriggerEmbark(byte peerId)
        {
            return FullSyncMode || peerId == HostPeerId;
        }

        public bool CanSpendOrPickFork(byte peerId)
        {
            return true;
        }

        public bool ShouldSyncWindows()
        {
            return FullSyncMode;
        }

        public bool ShouldSyncAltarWindows()
        {
            return FullSyncMode;
        }

        public bool ShouldSyncInnAndCrossroadsWindows()
        {
            return FullSyncMode && SyncInnAndCrossroadsTabs;
        }

        public bool ShouldShowReadyBarrier()
        {
            return !FullSyncMode;
        }

        public bool IsVotingEnabledFor(VoteCategory category)
        {
            if (category == VoteCategory.RoadFork)
            {
                return ForkVotingEnabled;
            }
            return EncounterVotingEnabled;
        }

        public void Normalize()
        {
            if (VoteTimeoutSeconds < 5) VoteTimeoutSeconds = 5;
            if (VoteTimeoutSeconds > 120) VoteTimeoutSeconds = 120;
            if (DriverPeerId > GuestPeerId) DriverPeerId = HostPeerId;

            if (GuestHeroSlots == null || GuestHeroSlots.Length != 2)
            {
                GuestHeroSlots = new[] { 2, 3 };
                return;
            }

            var distinct = GuestHeroSlots
                .Select(s => Math.Max(0, Math.Min(3, s)))
                .Distinct()
                .OrderBy(s => s)
                .ToArray();

            GuestHeroSlots = distinct.Length == 2 ? distinct : new[] { 2, 3 };
        }

        public bool IsGuestSlot(int zeroBasedSlot)
        {
            Normalize();
            return GuestHeroSlots[0] == zeroBasedSlot || GuestHeroSlots[1] == zeroBasedSlot;
        }

        public byte GetSlotOwner(int zeroBasedSlot)
        {
            return IsGuestSlot(zeroBasedSlot) ? GuestPeerId : HostPeerId;
        }

        public SessionRules Clone()
        {
            Normalize();
            return new SessionRules
            {
                FullSyncMode = FullSyncMode,
                SyncInnAndCrossroadsTabs = SyncInnAndCrossroadsTabs,
                ForkVotingEnabled = ForkVotingEnabled,
                EncounterVotingEnabled = EncounterVotingEnabled,
                RequireApprovalForGuestSpend = RequireApprovalForGuestSpend,
                VoteTimeoutSeconds = VoteTimeoutSeconds,
                DriverPeerId = DriverPeerId,
                HostAfkDelegated = HostAfkDelegated,
                GuestAfkDelegated = GuestAfkDelegated,
                GuestHeroSlots = new[] { GuestHeroSlots[0], GuestHeroSlots[1] }
            };
        }

        public void Write(NetDataWriter writer)
        {
            Normalize();
            writer.Put(FullSyncMode);
            writer.Put(SyncInnAndCrossroadsTabs);
            writer.Put(ForkVotingEnabled);
            writer.Put(EncounterVotingEnabled);
            writer.Put(RequireApprovalForGuestSpend);
            writer.Put(VoteTimeoutSeconds);
            writer.Put(DriverPeerId);
            writer.Put(HostAfkDelegated);
            writer.Put(GuestAfkDelegated);
            writer.Put((byte)GuestHeroSlots[0]);
            writer.Put((byte)GuestHeroSlots[1]);
        }

        public static SessionRules Read(NetDataReader reader)
        {
            var rules = new SessionRules
            {
                FullSyncMode = reader.GetBool(),
                SyncInnAndCrossroadsTabs = reader.GetBool(),
                ForkVotingEnabled = reader.GetBool(),
                EncounterVotingEnabled = reader.GetBool(),
                RequireApprovalForGuestSpend = reader.GetBool(),
                VoteTimeoutSeconds = reader.GetInt(),
                DriverPeerId = reader.GetByte(),
                HostAfkDelegated = reader.GetBool(),
                GuestAfkDelegated = reader.GetBool(),
                GuestHeroSlots = new int[] { reader.GetByte(), reader.GetByte() }
            };
            rules.Normalize();
            return rules;
        }
    }
}
