using System;
using LiteNetLib.Utils;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Serialization;
using Dd2RadminCoop.Core.Voting;

namespace Dd2RadminCoop.Core.Protocol
{
    public static class ProtocolConstants
    {
        public const string ConnectionKey = "DD2_RADMIN_COOP_V1";
        public const int ProtocolVersion = 2;
        public const int DefaultGamePort = 26952;
        public const int DefaultDiscoveryPort = 26953;

        public const byte ChannelReliableOrdered = 0;
        public const byte ChannelCoachSequenced = 1;
        public const byte ChannelBulkAndPings = 2;
        public const byte TotalChannels = 3;
    }

    public enum PacketType : byte
    {
        HelloHandshake = 1,
        SessionRulesSync = 2,
        HeroOwnershipSync = 3,
        ModeAndSceneStatus = 4,
        ReadyBarrierUpdate = 5,
        ToastNotice = 6,
        GracefulLeave = 7,

        SaveTransferBegin = 10,
        SaveTransferChunk = 11,
        SaveTransferLoadedAck = 12,
        SaveTransferRequest = 13,

        StateDigestReport = 20,
        SoftJsonStatePatch = 21,

        PingMarker = 30,
        VoteOpened = 31,
        VoteClickSubmitted = 32,
        VoteStateUpdated = 33,
        VoteResolved = 34,

        CoachTransformStream = 40,
        RoadEventTriggered = 41,
        RoadNodeReached = 42,
        DriverTransferRequest = 43,

        AltarAndCrossroadsCommand = 50,
        CombatCommand = 60,
        CombatScenarioSync = 61,
        CombatTurnOrderSync = 62,
        InnAndEconomyCommand = 70,
        SpendApprovalRequested = 71,
        SpendApprovalResolved = 72
    }

    public enum PingTargetKind : byte
    {
        RoadForkOption = 1,
        MapNode = 2,
        StoryChoice = 3,
        ShopItem = 4,
        SkillUpgrade = 5,
        CombatActor = 6,
        CombatSkill = 7,
        BiomeChoice = 8,
        LairDialog = 9,
        AltarTrackOrBoss = 10
    }

    public sealed class PingMarkerPacket
    {
        public byte SenderPeerId { get; set; }
        public string SenderName { get; set; }
        public PingTargetKind TargetKind { get; set; }
        public string TargetKey { get; set; }
        public int TargetIndex { get; set; }
        public uint TargetActorGuid { get; set; }
        public bool Clear { get; set; }

        public void Write(NetDataWriter w)
        {
            w.Put(SenderPeerId);
            w.Put(SenderName ?? string.Empty);
            w.Put((byte)TargetKind);
            w.Put(TargetKey ?? string.Empty);
            w.Put(TargetIndex);
            w.Put(TargetActorGuid);
            w.Put(Clear);
        }

        public static PingMarkerPacket Read(NetDataReader r)
        {
            return new PingMarkerPacket
            {
                SenderPeerId = r.GetByte(),
                SenderName = r.GetString(),
                TargetKind = (PingTargetKind)r.GetByte(),
                TargetKey = r.GetString(),
                TargetIndex = r.GetInt(),
                TargetActorGuid = r.GetUInt(),
                Clear = r.GetBool()
            };
        }
    }

    public struct CoachTransformPacket
    {
        public uint Sequence;
        public float PosX;
        public float PosY;
        public float PosZ;
        public float RotX;
        public float RotY;
        public float RotZ;
        public float RotW;
        public float WagonPosX;
        public float WagonPosY;
        public float WagonPosZ;
        public float WagonRotX;
        public float WagonRotY;
        public float WagonRotZ;
        public float WagonRotW;
        public float VelX;
        public float VelY;
        public float VelZ;
        public bool HasWagon;
        public bool IsMovingForward;

        public void Write(NetDataWriter w)
        {
            w.Put(Sequence);
            w.Put(PosX);
            w.Put(PosY);
            w.Put(PosZ);
            w.Put(RotX);
            w.Put(RotY);
            w.Put(RotZ);
            w.Put(RotW);
            w.Put(WagonPosX);
            w.Put(WagonPosY);
            w.Put(WagonPosZ);
            w.Put(WagonRotX);
            w.Put(WagonRotY);
            w.Put(WagonRotZ);
            w.Put(WagonRotW);
            w.Put(VelX);
            w.Put(VelY);
            w.Put(VelZ);
            w.Put(HasWagon);
            w.Put(IsMovingForward);
        }

        public static CoachTransformPacket Read(NetDataReader r)
        {
            return new CoachTransformPacket
            {
                Sequence = r.GetUInt(),
                PosX = r.GetFloat(),
                PosY = r.GetFloat(),
                PosZ = r.GetFloat(),
                RotX = r.GetFloat(),
                RotY = r.GetFloat(),
                RotZ = r.GetFloat(),
                RotW = r.GetFloat(),
                WagonPosX = r.GetFloat(),
                WagonPosY = r.GetFloat(),
                WagonPosZ = r.GetFloat(),
                WagonRotX = r.GetFloat(),
                WagonRotY = r.GetFloat(),
                WagonRotZ = r.GetFloat(),
                WagonRotW = r.GetFloat(),
                VelX = r.GetFloat(),
                VelY = r.GetFloat(),
                VelZ = r.GetFloat(),
                HasWagon = r.GetBool(),
                IsMovingForward = r.GetBool()
            };
        }
    }

    public enum CombatActionType : byte
    {
        UseSkillOrItem = 1,
        PassTurn = 2,
        AttemptRetreat = 3
    }

    public sealed class CombatCommandPacket
    {
        public int SequenceId { get; set; }
        public byte SenderPeerId { get; set; }
        public CombatActionType ActionType { get; set; }
        public uint PerformerGuid { get; set; }
        public uint TargetGuid { get; set; }
        public string SkillId { get; set; }
        public int Round { get; set; }
        public int Turn { get; set; }

        public void Write(NetDataWriter w)
        {
            w.Put(SequenceId);
            w.Put(SenderPeerId);
            w.Put((byte)ActionType);
            w.Put(PerformerGuid);
            w.Put(TargetGuid);
            w.Put(SkillId ?? string.Empty);
            w.Put(Round);
            w.Put(Turn);
        }

        public static CombatCommandPacket Read(NetDataReader r)
        {
            return new CombatCommandPacket
            {
                SequenceId = r.GetInt(),
                SenderPeerId = r.GetByte(),
                ActionType = (CombatActionType)r.GetByte(),
                PerformerGuid = r.GetUInt(),
                TargetGuid = r.GetUInt(),
                SkillId = r.GetString(),
                Round = r.GetInt(),
                Turn = r.GetInt()
            };
        }
    }

    public enum CampaignActionType : byte
    {
        AltarSpendCandle = 1,
        AltarSelectBossConfession = 2,
        CrossroadsAssignHeroSlot = 3,
        CrossroadsSelectPath = 4,
        CrossroadsToggleSkillEquipped = 5,
        CrossroadsRenameHero = 6,
        CrossroadsConfirmEmbark = 7,
        AltarConfirmEmbark = 8
    }

    public sealed class CampaignCommandPacket
    {
        public byte SenderPeerId { get; set; }
        public CampaignActionType ActionType { get; set; }
        public int SlotIndex { get; set; }
        public uint ActorGuid { get; set; }
        public string StringArg1 { get; set; }
        public string StringArg2 { get; set; }
        public bool BoolArg { get; set; }
        public int IntArg { get; set; }

        public void Write(NetDataWriter w)
        {
            w.Put(SenderPeerId);
            w.Put((byte)ActionType);
            w.Put(SlotIndex);
            w.Put(ActorGuid);
            w.Put(StringArg1 ?? string.Empty);
            w.Put(StringArg2 ?? string.Empty);
            w.Put(BoolArg);
            w.Put(IntArg);
        }

        public static CampaignCommandPacket Read(NetDataReader r)
        {
            return new CampaignCommandPacket
            {
                SenderPeerId = r.GetByte(),
                ActionType = (CampaignActionType)r.GetByte(),
                SlotIndex = r.GetInt(),
                ActorGuid = r.GetUInt(),
                StringArg1 = r.GetString(),
                StringArg2 = r.GetString(),
                BoolArg = r.GetBool(),
                IntArg = r.GetInt()
            };
        }
    }

    public enum InnEconomyActionType : byte
    {
        BuyStoreItem = 1,
        UseInnItem = 2,
        AutoEquipFromBag = 3,
        AutoUnequipTrinketOrItem = 4,
        UpgradeHeroSkill = 5,
        UnlockHeroSkill = 6,
        ToggleEquippedCombatSkill = 7,
        SelectNextBiome = 8,
        BiomeResultsContinue = 9,
        ApplyRelationships = 10,
        TriggerEmbark = 11,
        LootTakeSingle = 12,
        LootTakeAll = 13,
        LootClose = 14,
        StoryChoiceSelect = 15,
        LairDecision = 16,
        CloseSubScreen = 17
    }

    public sealed class InnEconomyCommandPacket
    {
        public byte SenderPeerId { get; set; }
        public InnEconomyActionType ActionType { get; set; }
        public uint ActorGuid { get; set; }
        public uint TargetActorGuid { get; set; }
        public int SlotIndex { get; set; }
        public string ItemOrSkillId { get; set; }
        public bool BoolArg { get; set; }

        public void Write(NetDataWriter w)
        {
            w.Put(SenderPeerId);
            w.Put((byte)ActionType);
            w.Put(ActorGuid);
            w.Put(TargetActorGuid);
            w.Put(SlotIndex);
            w.Put(ItemOrSkillId ?? string.Empty);
            w.Put(BoolArg);
        }

        public static InnEconomyCommandPacket Read(NetDataReader r)
        {
            return new InnEconomyCommandPacket
            {
                SenderPeerId = r.GetByte(),
                ActionType = (InnEconomyActionType)r.GetByte(),
                ActorGuid = r.GetUInt(),
                TargetActorGuid = r.GetUInt(),
                SlotIndex = r.GetInt(),
                ItemOrSkillId = r.GetString(),
                BoolArg = r.GetBool()
            };
        }
    }

    public sealed class SoftJsonStatePatchPacket
    {
        public string ContextTag { get; set; }
        public string StateHashHex { get; set; }
        public byte[] CompressedJsonPayload { get; set; }

        public void Write(NetDataWriter w)
        {
            w.Put(ContextTag ?? string.Empty);
            w.Put(StateHashHex ?? string.Empty);
            byte[] data = CompressedJsonPayload ?? Array.Empty<byte>();
            w.PutBytesWithLength(data);
        }

        public static SoftJsonStatePatchPacket Read(NetDataReader r)
        {
            return new SoftJsonStatePatchPacket
            {
                ContextTag = r.GetString(),
                StateHashHex = r.GetString(),
                CompressedJsonPayload = r.GetBytesWithLength()
            };
        }
    }
}
