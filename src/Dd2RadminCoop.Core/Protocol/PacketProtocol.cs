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
        public const int ProtocolVersion = 16;
        public const int DefaultGamePort = 26952;
        public const int DefaultDiscoveryPort = 26953;

        public const byte ChannelReliableOrdered = 0;
        public const byte ChannelCoachSequenced = 1;
        public const byte ChannelBulkAndPings = 2;
        public const byte ChannelCursorSequenced = 3;
        public const byte TotalChannels = 4;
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
        ForceSyncRequest = 22,
        SyncDelayLockState = 23,
        DomainDigestReport = 24,
        DomainResyncRequest = 25,

        VoteClickSubmitted = 32,
        VoteResolved = 34,
        CursorTelemetry = 35,

        CoachTransformStream = 40,
        RoadEventTriggered = 41,
        RoadNodeReached = 42,
        DriverTransferRequest = 43,
        PartyOrderSync = 44,
        RoadBarkSync = 45,

        AltarAndCrossroadsCommand = 50,
        CombatCommand = 60,
        CombatScenarioSync = 61,
        CombatTurnOrderSync = 62,
        CombatTurnRngSync = 63,
        CombatActionSync = 64,
        CombatSkillPreview = 65,
        InnAndEconomyCommand = 70,
        HospitalServiceCommand = 73,
        StoryChoicesSync = 74,

        SceneTransitionIntent = 85,
        SceneTransitionCommit = 86,

        DevCleanReloadNotice = 90,
        DevTriggerEvent = 91
    }

    public enum UiContextIcon : byte
    {
        None = 0,
        CoopMenu = 1,
        PauseMenu = 2,
        RoadMap = 3,
        CharacterSheet = 4,
        Inventory = 5,
        Stagecoach = 6,
        AltarClass = 7,
        AltarItems = 8,
        AltarGeneral = 9,
        AltarCosmetic = 10,
        AltarMemory = 11,
        InnStore = 12,
        InnTrainer = 13,
        InnHospital = 14,
        InnBiomeMap = 15,
        AcademicView = 16,
        AltarOptions = 17,
        CrossroadsPath = 18,
        CrossroadsLoadout = 19
    }

    public struct CursorTelemetryPacket
    {
        public uint Sequence;
        public byte SenderPeerId;
        public float NormX;
        public float NormY;
        public UiContextIcon ActiveContext;
        public bool IsLocalOverlayOpen;
        public bool IsWindowFocused;

        public void Write(NetDataWriter w)
        {
            w.Put(Sequence);
            w.Put(SenderPeerId);
            w.Put(NormX);
            w.Put(NormY);
            w.Put((byte)ActiveContext);
            w.Put(IsLocalOverlayOpen);
            w.Put(IsWindowFocused);
        }

        public static CursorTelemetryPacket Read(NetDataReader r)
        {
            return new CursorTelemetryPacket
            {
                Sequence = r.GetUInt(),
                SenderPeerId = r.GetByte(),
                NormX = r.GetFloat(),
                NormY = r.GetFloat(),
                ActiveContext = (UiContextIcon)r.GetByte(),
                IsLocalOverlayOpen = r.GetBool(),
                IsWindowFocused = r.GetBool()
            };
        }
    }

    public sealed class PartyOrderPacket
    {
        public byte SenderPeerId { get; set; }
        public bool IsRequestToHost { get; set; }
        public uint[] OrderedActorGuids { get; set; } = Array.Empty<uint>();

        public void Write(NetDataWriter w)
        {
            w.Put(SenderPeerId);
            w.Put(IsRequestToHost);
            uint[] arr = OrderedActorGuids ?? Array.Empty<uint>();
            w.Put((byte)Math.Min(8, arr.Length));
            for (int i = 0; i < Math.Min(8, arr.Length); i++)
            {
                w.Put(arr[i]);
            }
        }

        public static PartyOrderPacket Read(NetDataReader r)
        {
            byte sender = r.GetByte();
            bool isReq = r.GetBool();
            byte len = r.GetByte();
            int safeLen = Math.Min((int)len, 8);
            var arr = new uint[safeLen];
            for (int i = 0; i < len; i++)
            {
                uint g = r.GetUInt();
                if (i < safeLen) arr[i] = g;
            }
            return new PartyOrderPacket
            {
                SenderPeerId = sender,
                IsRequestToHost = isReq,
                OrderedActorGuids = arr
            };
        }
    }

    public enum HospitalServiceKind : byte
    {
        MinorHeal = 1,
        FullHeal = 2,
        CureDisease = 3,
        LockQuirk = 4,
        RemoveQuirk = 5
    }

    public sealed class HospitalServicePacket
    {
        public byte SenderPeerId { get; set; }
        public bool IsRequestToHost { get; set; }
        public HospitalServiceKind Kind { get; set; }
        public uint ActorGuid { get; set; }
        public string QuirkId { get; set; }

        public void Write(NetDataWriter w)
        {
            w.Put(SenderPeerId);
            w.Put(IsRequestToHost);
            w.Put((byte)Kind);
            w.Put(ActorGuid);
            w.Put(QuirkId ?? string.Empty);
        }

        public static HospitalServicePacket Read(NetDataReader r)
        {
            return new HospitalServicePacket
            {
                SenderPeerId = r.GetByte(),
                IsRequestToHost = r.GetBool(),
                Kind = (HospitalServiceKind)r.GetByte(),
                ActorGuid = r.GetUInt(),
                QuirkId = r.GetString()
            };
        }
    }

    public sealed class StoryChoicesSyncPacket
    {
        public uint[] ActorGuids { get; set; } = Array.Empty<uint>();
        public string[] ChoiceIds { get; set; } = Array.Empty<string>();
        public byte[] RngBundleCompressed { get; set; } = Array.Empty<byte>();

        public void Write(NetDataWriter w)
        {
            int len = Math.Min(ActorGuids?.Length ?? 0, ChoiceIds?.Length ?? 0);
            w.Put((byte)Math.Min(16, len));
            for (int i = 0; i < Math.Min(16, len); i++)
            {
                w.Put(ActorGuids[i]);
                w.Put(ChoiceIds[i] ?? string.Empty);
            }
            w.PutBytesWithLength(RngBundleCompressed ?? Array.Empty<byte>());
        }

        public static StoryChoicesSyncPacket Read(NetDataReader r)
        {
            byte len = r.GetByte();
            int safeLen = Math.Min((int)len, 16);
            var guids = new uint[safeLen];
            var ids = new string[safeLen];
            for (int i = 0; i < len; i++)
            {
                uint g = r.GetUInt();
                string id = r.GetString();
                if (i < safeLen)
                {
                    guids[i] = g;
                    ids[i] = id;
                }
            }
            return new StoryChoicesSyncPacket
            {
                ActorGuids = guids,
                ChoiceIds = ids,
                RngBundleCompressed = r.GetBytesWithLength()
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
        public byte[] RngBundleCompressed { get; set; }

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
            w.PutBytesWithLength(RngBundleCompressed ?? Array.Empty<byte>());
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
                Turn = r.GetInt(),
                RngBundleCompressed = r.GetBytesWithLength()
            };
        }
    }

    public enum CombatActionSyncPhase : byte
    {
        PreCalculate = 0,
        PrePerform = 1
    }

    public sealed class CombatActionSyncPacket
    {
        public int Round { get; set; }
        public int Turn { get; set; }
        public int ActionIndex { get; set; }
        public CombatActionSyncPhase Phase { get; set; }
        public uint PerformerGuid { get; set; }
        public uint TargetGuid { get; set; }
        public string SkillId { get; set; }
        public uint NextActorGuid { get; set; }
        public byte[] RngBundleCompressed { get; set; }

        public void Write(NetDataWriter w)
        {
            w.Put(Round);
            w.Put(Turn);
            w.Put(ActionIndex);
            w.Put((byte)Phase);
            w.Put(PerformerGuid);
            w.Put(TargetGuid);
            w.Put(SkillId ?? string.Empty);
            w.Put(NextActorGuid);
            w.PutBytesWithLength(RngBundleCompressed ?? Array.Empty<byte>());
        }

        public static CombatActionSyncPacket Read(NetDataReader r)
        {
            return new CombatActionSyncPacket
            {
                Round = r.GetInt(),
                Turn = r.GetInt(),
                ActionIndex = r.GetInt(),
                Phase = (CombatActionSyncPhase)r.GetByte(),
                PerformerGuid = r.GetUInt(),
                TargetGuid = r.GetUInt(),
                SkillId = r.GetString(),
                NextActorGuid = r.GetUInt(),
                RngBundleCompressed = r.GetBytesWithLength()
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
        AltarConfirmEmbark = 8,
        CrossroadsFullRosterSync = 9,
        AltarToggleOption = 10,
        AltarSyncAllOptions = 11,
        CrossroadsResetHero = 12,
        CrossroadsSyncHeroState = 13,
        BossConfessionSign = 14,
        BossConfessionCommit = 15,
        CrossroadsSelectPreviewHero = 16,
        SyncLoadoutsSnapshot = 17,
        LoadoutMutationRequest = 18
    }

    public sealed class CampaignCommandPacket
    {
        public byte SenderPeerId { get; set; }
        public bool IsRequestToHost { get; set; }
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
            w.Put(IsRequestToHost);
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
                IsRequestToHost = r.GetBool(),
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
        public bool IsRequestToHost { get; set; }
        public InnEconomyActionType ActionType { get; set; }
        public uint ActorGuid { get; set; }
        public uint TargetActorGuid { get; set; }
        public int SlotIndex { get; set; }
        public string ItemOrSkillId { get; set; }
        public bool BoolArg { get; set; }

        public void Write(NetDataWriter w)
        {
            w.Put(SenderPeerId);
            w.Put(IsRequestToHost);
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
                IsRequestToHost = r.GetBool(),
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
        public const int MaxCompressedPayloadBytes = 4 * 1024 * 1024;
        public string ContextTag { get; set; }
        public string StateHashHex { get; set; }
        public byte[] CompressedJsonPayload { get; set; }

        public void Write(NetDataWriter w)
        {
            w.Put(ContextTag ?? string.Empty);
            w.Put(StateHashHex ?? string.Empty);
            byte[] data = CompressedJsonPayload ?? Array.Empty<byte>();
            w.Put(data.Length);
            if (data.Length > 0)
            {
                w.Put(data);
            }
        }

        public static SoftJsonStatePatchPacket Read(NetDataReader r)
        {
            string ctx = r.GetString();
            string hash = r.GetString();
            int len = r.GetInt();
            byte[] data = Array.Empty<byte>();
            if (len > 0 && len <= MaxCompressedPayloadBytes && r.AvailableBytes >= len)
            {
                data = new byte[len];
                r.GetBytes(data, len);
            }
            return new SoftJsonStatePatchPacket
            {
                ContextTag = ctx,
                StateHashHex = hash,
                CompressedJsonPayload = data
            };
        }
    }

    public sealed class DevCleanReloadNoticePacket
    {
        public float ReconnectDelaySeconds { get; set; } = 2.5f;
        public string Reason { get; set; }

        public void Write(NetDataWriter w)
        {
            w.Put(ReconnectDelaySeconds);
            w.Put(Reason ?? string.Empty);
        }

        public static DevCleanReloadNoticePacket Read(NetDataReader r)
        {
            return new DevCleanReloadNoticePacket
            {
                ReconnectDelaySeconds = r.GetFloat(),
                Reason = r.GetString()
            };
        }
    }

    public enum DevTriggerEventKind : byte
    {
        ValleyCombat = 1,
        AssistanceStory = 2
    }

    public sealed class DevTriggerEventPacket
    {
        public DevTriggerEventKind Kind { get; set; }
        public string PayloadId { get; set; }
        public string SecondaryPayload { get; set; }

        public void Write(NetDataWriter w)
        {
            w.Put((byte)Kind);
            w.Put(PayloadId ?? string.Empty);
            w.Put(SecondaryPayload ?? string.Empty);
        }

        public static DevTriggerEventPacket Read(NetDataReader r)
        {
            return new DevTriggerEventPacket
            {
                Kind = (DevTriggerEventKind)r.GetByte(),
                PayloadId = r.GetString(),
                SecondaryPayload = r.GetString()
            };
        }
    }

    public sealed class RoadBarkSyncPacket
    {
        public uint ActorGuid { get; set; }
        public string BarkKey { get; set; }
        public string DisplayTypeName { get; set; }
        public string SourceTypeName { get; set; }
        public string SourceId { get; set; }
        public int VariantIndex { get; set; } = -1;
        public bool TextPatchOnly { get; set; }

        public void Write(NetDataWriter w)
        {
            w.Put(ActorGuid);
            w.Put(BarkKey ?? string.Empty);
            w.Put(DisplayTypeName ?? string.Empty);
            w.Put(SourceTypeName ?? string.Empty);
            w.Put(SourceId ?? string.Empty);
            w.Put(VariantIndex);
            w.Put(TextPatchOnly);
        }

        public static RoadBarkSyncPacket Read(NetDataReader r)
        {
            return new RoadBarkSyncPacket
            {
                ActorGuid = r.GetUInt(),
                BarkKey = r.GetString(),
                DisplayTypeName = r.GetString(),
                SourceTypeName = r.GetString(),
                SourceId = r.GetString(),
                VariantIndex = r.GetInt(),
                TextPatchOnly = r.GetBool()
            };
        }
    }

    public sealed class SyncDelayLockPacket
    {
        public bool IsLocked { get; set; }
        public bool CancelledByPeer { get; set; }
        public string Reason { get; set; } = string.Empty;

        public void Write(NetDataWriter w)
        {
            w.Put(IsLocked);
            w.Put(CancelledByPeer);
            w.Put(Reason ?? string.Empty);
        }

        public static SyncDelayLockPacket Read(NetDataReader r)
        {
            return new SyncDelayLockPacket
            {
                IsLocked = r.GetBool(),
                CancelledByPeer = r.GetBool(),
                Reason = r.GetString()
            };
        }
    }

    public enum SceneTransitionKind : byte
    {
        None = 0,
        AltarContinue = 1,
        CrossroadsEmbark = 2,
        BossSelectConfirm = 3,
        InnEmbark = 4,
        RoadNodeEnter = 5,
        RoadNodeExit = 6,
        GenericScene = 7
    }

    public sealed class SceneTransitionPacket
    {
        public uint TransitionId { get; set; }
        public byte SenderPeerId { get; set; }
        public SceneTransitionKind Kind { get; set; }
        public string TargetMode { get; set; } = string.Empty;
        public string ContextKey { get; set; } = string.Empty;
        public byte[] RngBundleCompressed { get; set; } = Array.Empty<byte>();

        public void Write(NetDataWriter w)
        {
            w.Put(TransitionId);
            w.Put(SenderPeerId);
            w.Put((byte)Kind);
            w.Put(TargetMode ?? string.Empty);
            w.Put(ContextKey ?? string.Empty);
            w.PutBytesWithLength(RngBundleCompressed ?? Array.Empty<byte>());
        }

        public static SceneTransitionPacket Read(NetDataReader r)
        {
            return new SceneTransitionPacket
            {
                TransitionId = r.GetUInt(),
                SenderPeerId = r.GetByte(),
                Kind = (SceneTransitionKind)r.GetByte(),
                TargetMode = r.GetString(),
                ContextKey = r.GetString(),
                RngBundleCompressed = r.GetBytesWithLength()
            };
        }
    }

    public sealed class CombatSkillPreviewPacket
    {
        public uint ActorGuid { get; set; }
        public string SkillId { get; set; } = string.Empty;

        public void Write(NetDataWriter w)
        {
            w.Put(ActorGuid);
            w.Put(SkillId ?? string.Empty);
        }

        public static CombatSkillPreviewPacket Read(NetDataReader r)
        {
            return new CombatSkillPreviewPacket
            {
                ActorGuid = r.GetUInt(),
                SkillId = r.GetString()
            };
        }
    }
}
