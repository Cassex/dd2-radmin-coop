using System;
using System.Collections.Generic;
using System.Reflection;
using Assets.Code.Actor;
using Assets.Code.Actor.Events;
using Assets.Code.Combat;
using Assets.Code.Combat.Events;
using Assets.Code.Game;
using Assets.Code.Library;
using Assets.Code.Skill;
using Assets.Code.Story;
using Assets.Code.UI;
using Assets.Code.Utils;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Localization;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Core.Serialization;
using Dd2RadminCoop.Core.Voting;
using Dd2RadminCoop.Plugin.Sync.Core;
using Dd2RadminCoop.Plugin.UI;

namespace Dd2RadminCoop.Plugin.Sync.Combat
{
    public sealed class CombatAndShrineSyncController
    {
        public static CombatAndShrineSyncController Instance { get; private set; }

        private static readonly AccessTools.FieldRef<CombatBhv, Battle> BattleFieldRef =
            AccessTools.FieldRefAccess<CombatBhv, Battle>("m_Battle");

        private static readonly AccessTools.FieldRef<Battle, BattleTeams> BattleTeamsFieldRef =
            AccessTools.FieldRefAccess<Battle, BattleTeams>("m_BattleTeams");

        private static readonly AccessTools.FieldRef<Battle, BattleTurnOrder> BattleTurnOrderFieldRef =
            AccessTools.FieldRefAccess<Battle, BattleTurnOrder>("m_BattleTurnOrder");

        private static readonly AccessTools.FieldRef<BattleStateMachine, BattleState> BsmCurrentStateRef =
            AccessTools.FieldRefAccess<BattleStateMachine, BattleState>("m_CurrentState");

        private static readonly AccessTools.FieldRef<BattleStateMachine, BattleTurnOrder> BsmTurnOrderRef =
            AccessTools.FieldRefAccess<BattleStateMachine, BattleTurnOrder>("m_BattleTurnOrder");

        private static readonly AccessTools.FieldRef<BattleStateMachine, Queue<BattleState>> BsmNextStateQueueRef =
            AccessTools.FieldRefAccess<BattleStateMachine, Queue<BattleState>>("m_NextStateQueue");

        private static readonly AccessTools.FieldRef<ActorInstance, string> ActorSelectedSkillIdRef =
            AccessTools.FieldRefAccess<ActorInstance, string>("m_SelectedSkillId");

        private static readonly MethodInfo QueryTurnOrderMethod =
            AccessTools.Method(typeof(BattleInfoUiBhv), "QueryTurnOrder", new[] { typeof(bool) });

        private static readonly MethodInfo RefreshTurnOrderPortraitsMethod =
            AccessTools.Method(typeof(BattleInfoUiBhv), "RefreshTurnOrderPortraits", Type.EmptyTypes);

        private readonly CoopNetworkTransport _net;
        private readonly HeroOwnershipRegistry _ownership;
        private readonly FirstWinsArbiter _arbiter;
        private readonly SoftJsonResyncService _softResync;
        private readonly Func<SessionRules> _getRules;
        private readonly Action<string> _pushToast;
        private readonly ManualLogSource _log;

        private readonly Queue<CombatCommandPacket> _incomingQueue = new Queue<CombatCommandPacket>();
        private int _applyingRemoteDepth;
        private bool IsApplyingRemote => _applyingRemoteDepth > 0;
        private float _lastBsmErrorLogAt = -999f;
        private string _lastSentSkillPreviewKey = string.Empty;
        private int _localSeq;
        private int _lastVerifiedRound = -1;
        private int _lastVerifiedTurn = -1;
        private readonly HashSet<uint> _lastEnemyGuids = new HashSet<uint>();
        private int _lastObservedRound = -1;
        private int _combatWaveIndex;
        private float _lastBlockedToastAt;

        // Host-authoritative CombatScenario & BattleTurnOrder state for Guest
        private JObject _pendingHostScenarioBundle;
        private GameTypeMgr _deferredScenarioMgr;
        private CombatScenarioData _deferredScenarioFallback;
        private bool _deferredScenarioIsLoad;
        private float _deferredScenarioSince;
        private bool _bypassScenarioPrefix;

        private readonly Dictionary<int, JObject> _pendingTurnOrderByRound = new Dictionary<int, JObject>();
        private readonly Dictionary<int, JObject> _pendingTurnOrderRngByRound = new Dictionary<int, JObject>();
        private int _lastAppliedTurnOrderRound = -1;
        private float _guestWaitingTurnOrderSince = -1f;
        private int _guestWaitingTurnOrderRound = -1;

        private readonly Dictionary<string, JObject> _pendingTurnRngByKey = new Dictionary<string, JObject>();
        private readonly Dictionary<string, float> _pendingTurnRngReceivedAt = new Dictionary<string, float>();
        private int _lastAppliedTurnRngRound = -1;
        private int _lastAppliedTurnRngTurn = -1;
        private uint _lastAppliedTurnRngActorGuid;
        private float _guestWaitingEnemyRngSince = -1f;
        private string _guestWaitingEnemyRngKey = string.Empty;

        // Authoritative Host pre-IN_TURN_CALCULATE & pre-IN_TURN_PERFORM sync (covers Enemy AI, Skills, Combat Items, Summons)
        private readonly Dictionary<string, CombatActionSyncPacket> _pendingActionSyncByKey = new Dictionary<string, CombatActionSyncPacket>();
        private readonly Dictionary<string, float> _pendingActionReceivedAt = new Dictionary<string, float>();
        private readonly Dictionary<string, int> _hostActionSeqByTurnKey = new Dictionary<string, int>();
        private readonly Dictionary<string, int> _guestActionSeqByTurnKey = new Dictionary<string, int>();
        private int _currentHostActionIndex = -1;
        private int _currentGuestActionIndex = -1;
        private string _lastAppliedPreCalcKey = string.Empty;
        private string _lastAppliedPrePerfKey = string.Empty;
        private float _guestWaitingActionSince = -1f;
        private string _guestWaitingActionKey = string.Empty;

        // Cached Host pre-START_TURN RNG so late-joining/checkpoint-loading Guests replay the EXACT same START_TURN roll
        private int _lastHostStartTurnRound = -1;
        private int _lastHostStartTurnTurn = -1;
        private uint _lastHostStartTurnActorGuid;
        private byte[] _lastHostStartTurnRngCompressed;
        private string _lastSentAutoSelfKey = string.Empty;

        public uint ActiveShrineHeroGuid { get; private set; }
        public byte? ActiveShrineOwnerPeerId { get; private set; }

        public void RestoreShrineContext(uint heroActorGuid, byte? ownerPeerId)
        {
            ActiveShrineHeroGuid = heroActorGuid;
            ActiveShrineOwnerPeerId = ownerPeerId;
        }

        public CombatAndShrineSyncController(
            Harmony harmony,
            CoopNetworkTransport net,
            HeroOwnershipRegistry ownership,
            FirstWinsArbiter arbiter,
            SoftJsonResyncService softResync,
            Func<SessionRules> getRules,
            Action<string> pushToast,
            ManualLogSource log)
        {
            Instance = this;
            _net = net;
            _ownership = ownership;
            _arbiter = arbiter;
            _softResync = softResync;
            _getRules = getRules;
            _pushToast = pushToast;
            _log = log;

            InstallPatches(harmony);
        }

        private void InstallPatches(Harmony harmony)
        {
            PatchIfFound(harmony, typeof(GameTypeMgr), "SetCombatScenario", prefix: nameof(SetCombatScenarioPrefix));
            PatchIfFound(harmony, typeof(BattleTurnOrder), "RollTurnOrder", postfix: nameof(RollTurnOrderPostfix));
            PatchIfFound(harmony, typeof(BattleStateMachine), "OnEnterState", prefix: nameof(BsmOnEnterStatePrefix));
            PatchIfFound(harmony, typeof(BattleStateMachine), "Update", prefix: nameof(BsmUpdatePrefix));
            PatchIfFound(harmony, typeof(BattleStateMachine), "HandleEventSelectActor", prefix: nameof(SelectActorPrefix));
            PatchIfFound(harmony, typeof(ActorInstance), "SetSelectedSkill", prefix: nameof(SetSelectedSkillPrefix), postfix: nameof(SetSelectedSkillPostfix));
            MethodInfo skillSelTrigger = AccessTools.Method(
                typeof(EventSkillSelectionChanged),
                "Trigger",
                new[] { typeof(bool), typeof(uint), typeof(string), typeof(bool), typeof(bool) });
            if (skillSelTrigger != null)
            {
                harmony.Patch(
                    skillSelTrigger,
                    prefix: new HarmonyMethod(typeof(CombatAndShrineSyncController), nameof(EventSkillSelectionChangedPrefix)));
            }
            else
            {
                _log.LogWarning(ModLoc.T(
                    "[CombatSync] Method EventSkillSelectionChanged.Trigger(bool, uint, string, bool, bool) not found.",
                    "[CombatSync] Метод EventSkillSelectionChanged.Trigger(bool, uint, string, bool, bool) не найден."));
            }
            PatchIfFound(harmony, typeof(EventSkillTargetSelected), "Trigger", prefix: nameof(SkillTargetSelectedPrefix));
            PatchIfFound(harmony, typeof(BattleStateMachine), "HandleEventBattlePass", prefix: nameof(BattlePassPrefix));
            PatchIfFound(harmony, typeof(BattleStateMachine), "HandleEventBattleRetreat", prefix: nameof(BattleRetreatPrefix));
            PatchIfFound(harmony, typeof(HeroStoryIntroPresentationBhv), "OnContinuePressed", prefix: nameof(HeroStoryContinuePrefix));
        }

        private void PatchIfFound(Harmony harmony, Type t, string method, string prefix = null, string postfix = null)
        {
            MethodInfo mi = AccessTools.Method(t, method);
            if (mi == null)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CombatSync] Method {t.Name}.{method} not found.",
                    $"[CombatSync] Метод {t.Name}.{method} не найден."));
                return;
            }
            harmony.Patch(
                mi,
                prefix: prefix != null ? new HarmonyMethod(typeof(CombatAndShrineSyncController), prefix) : null,
                postfix: postfix != null ? new HarmonyMethod(typeof(CombatAndShrineSyncController), postfix) : null);
        }

        public void ResetCombatSyncState(bool preserveHostLiveTurnCache = false)
        {
            _incomingQueue.Clear();
            _pendingHostScenarioBundle = null;
            _deferredScenarioMgr = null;
            _deferredScenarioFallback = null;
            _pendingTurnOrderByRound.Clear();
            _pendingTurnOrderRngByRound.Clear();
            _lastAppliedTurnOrderRound = -1;
            _guestWaitingTurnOrderSince = -1f;
            _guestWaitingTurnOrderRound = -1;
            _pendingTurnRngByKey.Clear();
            _pendingTurnRngReceivedAt.Clear();
            _lastAppliedTurnRngRound = -1;
            _lastAppliedTurnRngTurn = -1;
            _lastAppliedTurnRngActorGuid = 0;
            _guestWaitingEnemyRngSince = -1f;
            _guestWaitingEnemyRngKey = string.Empty;
            _pendingActionSyncByKey.Clear();
            _pendingActionReceivedAt.Clear();
            if (!preserveHostLiveTurnCache)
            {
                _hostActionSeqByTurnKey.Clear();
                _currentHostActionIndex = -1;
                _lastHostStartTurnRound = -1;
                _lastHostStartTurnTurn = -1;
                _lastHostStartTurnActorGuid = 0;
                _lastHostStartTurnRngCompressed = null;
            }
            _guestActionSeqByTurnKey.Clear();
            _currentGuestActionIndex = -1;
            _lastAppliedPreCalcKey = string.Empty;
            _lastAppliedPrePerfKey = string.Empty;
            _guestWaitingActionSince = -1f;
            _guestWaitingActionKey = string.Empty;
            _lastVerifiedRound = -1;
            _lastVerifiedTurn = -1;
            _lastEnemyGuids.Clear();
            _lastObservedRound = -1;
            _combatWaveIndex = 0;
            _lastSentSkillPreviewKey = string.Empty;
            _lastSentAutoSelfKey = string.Empty;
            _softResync?.Reset();
        }

        private void ResetWaveSyncState(bool clearPendingIncoming = true)
        {
            if (clearPendingIncoming)
            {
                _incomingQueue.Clear();
                _pendingTurnOrderByRound.Clear();
                _pendingTurnOrderRngByRound.Clear();
                _pendingTurnRngByKey.Clear();
                _pendingTurnRngReceivedAt.Clear();
                _pendingActionSyncByKey.Clear();
                _pendingActionReceivedAt.Clear();
            }
            else
            {
                // Prune stale Wave-(N-1) entries older than 2.0s while keeping fresh Wave-N packets that just arrived
                float cutoff = Time.unscaledTime - 2.0f;
                var staleRngKeys = new List<string>();
                foreach (var kv in _pendingTurnRngReceivedAt)
                {
                    if (kv.Value < cutoff) staleRngKeys.Add(kv.Key);
                }
                for (int i = 0; i < staleRngKeys.Count; i++)
                {
                    _pendingTurnRngByKey.Remove(staleRngKeys[i]);
                    _pendingTurnRngReceivedAt.Remove(staleRngKeys[i]);
                }

                var staleActionKeys = new List<string>();
                foreach (var kv in _pendingActionReceivedAt)
                {
                    if (kv.Value < cutoff) staleActionKeys.Add(kv.Key);
                }
                for (int i = 0; i < staleActionKeys.Count; i++)
                {
                    _pendingActionSyncByKey.Remove(staleActionKeys[i]);
                    _pendingActionReceivedAt.Remove(staleActionKeys[i]);
                }
            }
            _lastAppliedTurnOrderRound = -1;
            _guestWaitingTurnOrderSince = -1f;
            _guestWaitingTurnOrderRound = -1;
            _lastAppliedTurnRngRound = -1;
            _lastAppliedTurnRngTurn = -1;
            _lastAppliedTurnRngActorGuid = 0;
            _guestWaitingEnemyRngSince = -1f;
            _guestWaitingEnemyRngKey = string.Empty;
            _hostActionSeqByTurnKey.Clear();
            _guestActionSeqByTurnKey.Clear();
            _currentHostActionIndex = -1;
            _currentGuestActionIndex = -1;
            _lastAppliedPreCalcKey = string.Empty;
            _lastAppliedPrePerfKey = string.Empty;
            _guestWaitingActionSince = -1f;
            _guestWaitingActionKey = string.Empty;
            _lastHostStartTurnRound = -1;
            _lastHostStartTurnTurn = -1;
            _lastHostStartTurnActorGuid = 0;
            _lastHostStartTurnRngCompressed = null;
            _lastVerifiedRound = -1;
            _lastVerifiedTurn = -1;
            _lastSentAutoSelfKey = string.Empty;
            _softResync?.Reset();
        }

        private static void CollectEnemyGuids(CombatBhv combat, HashSet<uint> target)
        {
            target.Clear();
            if (combat == null) return;
            try
            {
                Battle battle = BattleFieldRef(combat);
                BattleTeams teams = battle != null ? BattleTeamsFieldRef(battle) : null;
                Team enemyTeam = teams?.GetTeam(BattleTeams.ENEMY_TEAM_INDEX);
                if (enemyTeam?.Actors == null) return;
                foreach (var a in enemyTeam.Actors)
                {
                    if (a != null && a.ActorGuid != 0)
                    {
                        target.Add(a.ActorGuid);
                    }
                }
            }
            catch
            {
            }
        }

        private static string MakeTurnKey(int round, int turn, uint actorGuid)
        {
            return $"{round}:{turn}:{actorGuid}";
        }

        private static string MakeActionKey(int round, int turn, int actionIndex, CombatActionSyncPhase phase, uint actorGuid)
        {
            return $"{round}:{turn}:{actionIndex}:{(byte)phase}:{actorGuid}";
        }

        private static int PeekActionIndex(Dictionary<string, int> seqMap, int round, int turn, uint actorGuid)
        {
            string tk = MakeTurnKey(round, turn, actorGuid);
            return seqMap.TryGetValue(tk, out int next) ? next : 0;
        }

        private static int AllocateActionIndex(Dictionary<string, int> seqMap, int round, int turn, uint actorGuid)
        {
            string tk = MakeTurnKey(round, turn, actorGuid);
            int cur = seqMap.TryGetValue(tk, out int next) ? next : 0;
            seqMap[tk] = cur + 1;
            return cur;
        }

        private void ApplyAuthoritativeActorSelection(ActorInstance actor, string skillId, uint targetGuid)
        {
            if (actor == null || string.IsNullOrEmpty(skillId)) return;
            _applyingRemoteDepth++;
            try
            {
                actor.SetSelectedSkill(skillId);
                if (!string.Equals(actor.GetSelectedSkillId(), skillId, StringComparison.Ordinal))
                {
                    ActorSelectedSkillIdRef(actor) = skillId;
                    try
                    {
                        var skillLib = SingletonMonoBehaviour<Library<string, ActorDataSkill>>.Instance;
                        ActorDataSkill data = skillLib != null ? skillLib.GetLibraryElement(skillId) : null;
                        if (data != null)
                        {
                            actor.SetSelectedSkillActorData(data);
                        }
                    }
                    catch
                    {
                    }
                }

                if (targetGuid != 0)
                {
                    actor.SetSelectedTargetActorGuid(targetGuid);
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CombatSync] Error forcing skill selection '{skillId}' -> {targetGuid}: {ex.Message}",
                    $"[CombatSync] Ошибка принудительного выбора скилла '{skillId}' -> {targetGuid}: {ex.Message}"));
            }
            finally
            {
                _applyingRemoteDepth--;
            }
        }

        public void BeginHeroShrineForActor(uint heroActorGuid)
        {
            ActiveShrineHeroGuid = heroActorGuid;
            if (heroActorGuid != 0)
            {
                ActiveShrineOwnerPeerId = _ownership.GetOwnerOrDefault(heroActorGuid, SessionRules.HostPeerId);
                string who = ActiveShrineOwnerPeerId == _net.LocalPeerId
                    ? ModLoc.T("You are playing", "Вы проходите")
                    : ModLoc.T($"{_net.PartnerName} is playing", $"{_net.PartnerName} проходит");
                _pushToast(ModLoc.T(
                    $"Shrine of Reflection: {who} their hero's chapter!",
                    $"Святилище Размышлений: {who} главу своего героя!"));
            }
        }

        public void ClearHeroShrineContext()
        {
            ActiveShrineHeroGuid = 0;
            ActiveShrineOwnerPeerId = null;
        }

        public void EnqueueRemoteCommand(CombatCommandPacket pkt)
        {
            if (pkt == null) return;
            if (pkt.ActionType == CombatActionType.AttemptRetreat && _net.IsHost)
            {
                if (ProfileCheckpointCoordinator.GetCurrentGameMode() != GameModeType.COMBAT)
                {
                    return;
                }
                if (!_arbiter.TryClaim("combat-retreat", Time.unscaledTime, 2.0)) return;

                _net.SendReliable(PacketType.CombatCommand, new CombatCommandPacket
                {
                    SequenceId = ++_localSeq,
                    SenderPeerId = SessionRules.GuestPeerId,
                    ActionType = CombatActionType.AttemptRetreat
                }.Write);
                ExecuteLocalRetreat();
                return;
            }

            if (_net.IsHost)
            {
                // Host authority: Guest may only act for heroes owned by Guest (or delegated via Host AFK)
                if (!CombatBhv.HasInstance(false) || CombatBhv.Instance == null) return;
                if (pkt.PerformerGuid == 0 || !IsHeroTeamActor(CombatBhv.Instance, pkt.PerformerGuid)) return;
                if (!_ownership.CanControlHero(SessionRules.GuestPeerId, pkt.PerformerGuid, _getRules(), partnerConnected: true))
                {
                    _log.LogWarning(ModLoc.T(
                        $"[CombatSync] Rejected Guest command for non-owned hero {pkt.PerformerGuid} ({pkt.ActionType}).",
                        $"[CombatSync] Отклонена команда Гостя для чужого героя {pkt.PerformerGuid} ({pkt.ActionType})."));
                    return;
                }
                // Never trust RNG payload sent from Guest
                pkt.RngBundleCompressed = Array.Empty<byte>();
            }

            _incomingQueue.Enqueue(pkt);
        }

        public void OnCombatScenarioSyncReceived(byte[] compressedPayload)
        {
            if (!_net.IsGuest || compressedPayload == null || compressedPayload.Length == 0) return;

            try
            {
                string jsonText = SaveArchiveBundler.DecompressUtf8(compressedPayload);
                _pendingHostScenarioBundle = JObject.Parse(jsonText);
                _log.LogInfo(ModLoc.T(
                    $"[CombatSync] Received authoritative Host combat scenario ({compressedPayload.Length} bytes).",
                    $"[CombatSync] Получен авторитетный сценарий боя Хоста ({compressedPayload.Length} байт)."));
                CoopDiagLog.Write("SCENARIO_IN", $"bytes={compressedPayload.Length}");

                if (_deferredScenarioMgr != null)
                {
                    ExecuteDeferredGuestScenario(_pendingHostScenarioBundle);
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CombatSync] Error parsing CombatScenarioSync: {ex}",
                    $"[CombatSync] Ошибка разбора CombatScenarioSync: {ex}"));
            }
        }

        public void OnCombatTurnOrderSyncReceived(int round, byte[] compressedPayload)
        {
            if (!_net.IsGuest || compressedPayload == null || compressedPayload.Length == 0) return;

            try
            {
                string jsonText = SaveArchiveBundler.DecompressUtf8(compressedPayload);
                JObject parsed = JObject.Parse(jsonText);
                if (parsed["turnOrder"] is JObject toObj)
                {
                    _pendingTurnOrderByRound[round] = toObj;
                    _pendingTurnOrderRngByRound[round] = parsed["rngBundle"] as JObject;
                }
                else
                {
                    _pendingTurnOrderByRound[round] = parsed;
                    _pendingTurnOrderRngByRound[round] = null;
                }
                _log.LogInfo(ModLoc.T(
                    $"[CombatSync] Received Host turn order (round {round}).",
                    $"[CombatSync] Получена очерёдность ходов Хоста (раунд {round})."));
                CoopDiagLog.Write("TURN_ORDER_IN", $"round={round} bytes={compressedPayload.Length} hasRng={_pendingTurnOrderRngByRound[round] != null} (queued, will apply safely at BEFORE_TURN/START_TURN)");
                // CRITICAL: Do NOT apply immediately if Guest is still finishing the previous round's animation/END_TURN,
                // otherwise bto.LoadFromJson resets m_CurrentTurn=0 and END_TURN's IncrementTurn() skips t=0!
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CombatSync] Error parsing CombatTurnOrderSync: {ex}",
                    $"[CombatSync] Ошибка разбора CombatTurnOrderSync: {ex}"));
            }
        }

        public void OnCombatTurnRngSyncReceived(int round, int turn, uint actorGuid, byte[] compressedRng)
        {
            if (!_net.IsGuest || compressedRng == null || compressedRng.Length == 0) return;

            try
            {
                string jsonText = SaveArchiveBundler.DecompressUtf8(compressedRng);
                JObject rngObj = JObject.Parse(jsonText);
                string key = $"{round}:{turn}:{actorGuid}";
                _pendingTurnRngByKey[key] = rngObj;
                _pendingTurnRngReceivedAt[key] = Time.unscaledTime;
                CoopDiagLog.Write("TURN_RNG_IN", $"key={key} bytes={compressedRng.Length}");
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CombatSync] Error parsing CombatTurnRngSync: {ex.Message}",
                    $"[CombatSync] Ошибка разбора CombatTurnRngSync: {ex.Message}"));
            }
        }

        public void OnCombatActionSyncReceived(CombatActionSyncPacket pkt)
        {
            if (!_net.IsGuest || pkt == null) return;

            string key = MakeActionKey(pkt.Round, pkt.Turn, pkt.ActionIndex, pkt.Phase, pkt.PerformerGuid);
            _pendingActionSyncByKey[key] = pkt;
            _pendingActionReceivedAt[key] = Time.unscaledTime;
            CoopDiagLog.Write("ACTION_SYNC_IN", $"key={key} skill={pkt.SkillId} target={pkt.TargetGuid} nextGuid={pkt.NextActorGuid} rngBytes={(pkt.RngBundleCompressed != null ? pkt.RngBundleCompressed.Length : 0)}");
        }

        public void ClearStuckWaitBarriers()
        {
            _guestWaitingTurnOrderSince = -1f;
            _guestWaitingTurnOrderRound = -1;
            _guestWaitingEnemyRngSince = -1f;
            _guestWaitingEnemyRngKey = string.Empty;
            _guestWaitingActionSince = -1f;
            _guestWaitingActionKey = string.Empty;

            if (_deferredScenarioMgr != null)
            {
                ExecuteDeferredGuestScenario(_pendingHostScenarioBundle);
            }
        }

        public void BroadcastCurrentCombatSnapshot()
        {
            if (!_net.IsHost || !_net.IsPartnerConnected) return;
            if (!CombatBhv.HasInstance(false) || CombatBhv.Instance == null) return;

            try
            {
                Battle battle = BattleFieldRef(CombatBhv.Instance);
                BattleTurnOrder bto = battle != null ? BattleTurnOrderFieldRef(battle) : null;
                if (bto != null)
                {
                    SendHostTurnOrderBundle(bto, includeRngBundle: false);
                }

                // Re-send Host's EXACT pre-START_TURN RNG for the current turn (NOT post-START_TURN IN_TURN_SELECT RNG!)
                byte[] rngBytes = _lastHostStartTurnRngCompressed;
                int r = _lastHostStartTurnRound;
                int t = _lastHostStartTurnTurn;
                uint g = _lastHostStartTurnActorGuid;
                if ((rngBytes == null || rngBytes.Length == 0) && bto != null)
                {
                    r = bto.GetRound();
                    t = bto.GetTurn();
                    g = bto.GetCurrentActorActorGuid();
                    JObject fallbackRng = SoftJsonResyncService.CaptureRandomContainersJson();
                    if (fallbackRng != null)
                    {
                        rngBytes = SaveArchiveBundler.CompressUtf8(fallbackRng.ToString(Newtonsoft.Json.Formatting.None));
                    }
                }
                if (rngBytes != null && rngBytes.Length > 0 && g != 0)
                {
                    _net.SendReliable(PacketType.CombatTurnRngSync, w =>
                    {
                        w.Put(r);
                        w.Put(t);
                        w.Put(g);
                        w.PutBytesWithLength(rngBytes);
                    });
                    CoopDiagLog.Write("TURN_RNG_RESEND", $"key={r}:{t}:{g} bytes={rngBytes.Length} (pre-START_TURN snapshot for checkpoint load)");
                }

                if (ActiveShrineHeroGuid != 0)
                {
                    byte owner = ActiveShrineOwnerPeerId ?? SessionRules.HostPeerId;
                    _net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
                    {
                        SenderPeerId = SessionRules.HostPeerId,
                        IsRequestToHost = false,
                        ActionType = InnEconomyActionType.CloseSubScreen,
                        ActorGuid = ActiveShrineHeroGuid,
                        SlotIndex = owner,
                        ItemOrSkillId = "SyncShrineContext"
                    }.Write);
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CombatSync] Error force-broadcasting combat snapshot: {ex.Message}",
                    $"[CombatSync] Ошибка принудительной отправки снимка боя: {ex.Message}"));
            }
        }

        public void ApplyRemoteShrineContinue()
        {
            var story = UnityEngine.Object.FindObjectOfType<HeroStoryIntroPresentationBhv>();
            if (story == null) return;

            _applyingRemoteDepth++;
            try
            {
                story.OnContinuePressed();
            }
            finally
            {
                _applyingRemoteDepth--;
            }
        }

        public void Tick(GameModeType mode)
        {
            // Safety fallback if Guest deferred SetCombatScenario waiting for Host packet > 2.5s
            if (_deferredScenarioMgr != null && Time.unscaledTime - _deferredScenarioSince > 2.5f)
            {
                _log.LogWarning(ModLoc.T(
                    "[CombatSync] Timeout waiting for Host combat scenario — using local fallback.",
                    "[CombatSync] Таймаут ожидания сценария боя Хоста — запускаем локальный резерв."));
                ExecuteDeferredGuestScenario(_pendingHostScenarioBundle);
            }

            if (mode != GameModeType.COMBAT && mode != GameModeType.HERO_STORY_INTRO)
            {
                if (_lastVerifiedRound != -1 || _lastAppliedTurnOrderRound != -1 || _lastEnemyGuids.Count > 0 || _combatWaveIndex != 0)
                {
                    _lastEnemyGuids.Clear();
                    _lastObservedRound = -1;
                    _combatWaveIndex = 0;
                    ResetWaveSyncState(clearPendingIncoming: true);
                }
                else
                {
                    _incomingQueue.Clear();
                }
                if (mode == GameModeType.DRIVING || mode == GameModeType.INN || mode == GameModeType.MAIN_MENU)
                {
                    ClearHeroShrineContext();
                }
                return;
            }

            if (!CombatBhv.HasInstance(false) || CombatBhv.Instance == null) return;

            var combat = CombatBhv.Instance;
            int round = combat.CurrentRound;
            int turn = combat.CurrentTurn;
            var currentEnemies = new HashSet<uint>();
            CollectEnemyGuids(combat, currentEnemies);

            // Detect TRUE multi-wave transitions (e.g. Lair Wave 1 -> Wave 2 -> Wave 3) where mode stays COMBAT:
            // either round resets (e.g. 3 -> 1) OR the entire enemy team is replaced with zero GUID overlap.
            // Never trigger on single enemy/corpse death!
            bool roundDropped = round > 0 && _lastObservedRound > 0 && round < _lastObservedRound;
            bool enemiesCompletelyReplaced = currentEnemies.Count > 0 && _lastEnemyGuids.Count > 0 && !currentEnemies.Overlaps(_lastEnemyGuids);
            if (roundDropped || enemiesCompletelyReplaced)
            {
                _combatWaveIndex++;
                _log.LogInfo(ModLoc.T(
                    $"[CombatSync] Detected new combat wave (wave #{_combatWaveIndex}, round {_lastObservedRound} -> {round}) — resetting round buffers and digests.",
                    $"[CombatSync] Обнаружена новая волна боя (волна #{_combatWaveIndex}, раунд {_lastObservedRound} -> {round}) — полный сброс буферов раунда и дайджестов."));
                // CRITICAL: Reset _lastAppliedTurnOrderRound so Round 1 of the new wave applies Host's BattleTurnOrder!
                // Preserve already-arrived pending packets for the new wave on Guest.
                ResetWaveSyncState(clearPendingIncoming: _net.IsHost);
            }
            if (round > 0)
            {
                _lastObservedRound = round;
            }
            if (currentEnemies.Count > 0)
            {
                _lastEnemyGuids.Clear();
                foreach (uint eg in currentEnemies) _lastEnemyGuids.Add(eg);
            }

            if (combat.CurrentBattleState == BattleState.IN_TURN_SELECT && (round != _lastVerifiedRound || turn != _lastVerifiedTurn))
            {
                _lastVerifiedRound = round;
                _lastVerifiedTurn = turn;
                EnsurePartyOwnershipRegistered(combat);
                if (CoopDiagLog.IsEnabled)
                {
                    uint curActor = combat.GetCurrentActorGuid();
                    CoopDiagLog.Write("IN_TURN_SELECT", $"w={_combatWaveIndex} r={round} t={turn} actor={curActor} isHero={IsHeroTeamActor(combat, curActor)} {CoopDiagLog.BuildRngSummary()} all={CoopDiagLog.BuildActorsSummary(SoftJsonResyncService.GetAllSyncableActors())}");
                }
                // Use stable wave index so corpse despawn timing differences never split digest context tags!
                _softResync.ReportAndVerifyState($"combat-w{_combatWaveIndex}-r{round}-t{turn}");
            }

            // Safety anti-stall for Enemy AI on Guest: if Host already entered IN_TURN_CALCULATE for this enemy
            // and sent PreCalculate > 0.35s ago, but Guest's local AI hasn't completed selection, apply Host's selection directly.
            if (_net.IsGuest && combat.CurrentBattleState == BattleState.IN_TURN_SELECT)
            {
                try
                {
                    Battle battle = BattleFieldRef(combat);
                    BattleTurnOrder bto = battle != null ? BattleTurnOrderFieldRef(battle) : null;
                    ActorInstance curActor = bto?.GetCurrentActor();
                    if (curActor != null && !IsHeroTeamActor(combat, curActor.ActorGuid) && !curActor.GetIsSelectionComplete())
                    {
                        int nextActionIdx = PeekActionIndex(_guestActionSeqByTurnKey, round, turn, curActor.ActorGuid);
                        string preCalcKey = MakeActionKey(round, turn, nextActionIdx, CombatActionSyncPhase.PreCalculate, curActor.ActorGuid);
                        if (_pendingActionSyncByKey.TryGetValue(preCalcKey, out CombatActionSyncPacket hostPkt)
                            && _pendingActionReceivedAt.TryGetValue(preCalcKey, out float rxAt)
                            && Time.unscaledTime - rxAt > 0.35f
                            && !string.IsNullOrEmpty(hostPkt.SkillId))
                        {
                            _log.LogInfo(ModLoc.T(
                                $"[CombatSync] Forced Host AI selection for enemy {curActor.ActorGuid}: '{hostPkt.SkillId}' -> {hostPkt.TargetGuid}.",
                                $"[CombatSync] Принудительно применён выбор ИИ Хоста для врага {curActor.ActorGuid}: '{hostPkt.SkillId}' -> {hostPkt.TargetGuid}."));
                            ApplyAuthoritativeActorSelection(curActor, hostPkt.SkillId, hostPkt.TargetGuid);
                        }
                    }
                }
                catch
                {
                }
            }

            if (_incomingQueue.Count == 0) return;

            // Process AttemptRetreat out-of-band and drop invalid/stale commands so head-of-line can never deadlock!
            int scanned = _incomingQueue.Count;
            CombatCommandPacket readyCmd = null;
            uint currentActor = combat.GetCurrentActorGuid();
            for (int i = 0; i < scanned; i++)
            {
                var pkt = _incomingQueue.Dequeue();
                if (pkt == null) continue;
                if (pkt.ActionType == CombatActionType.AttemptRetreat)
                {
                    ExecuteLocalRetreat();
                    return;
                }

                if (pkt.PerformerGuid == 0 || !IsHeroTeamActor(combat, pkt.PerformerGuid))
                {
                    CoopDiagLog.Write("CMD_DROP", $"reason=invalid-performer r={pkt.Round} t={pkt.Turn} actor={pkt.PerformerGuid}");
                    continue;
                }

                if (pkt.Round > 0 && round > 0 && (pkt.Round < round || (pkt.Round == round && pkt.Turn < turn)))
                {
                    CoopDiagLog.Write("CMD_DROP", $"reason=stale-turn pkt=r{pkt.Round}t{pkt.Turn} cur=r{round}t{turn} actor={pkt.PerformerGuid}");
                    continue;
                }

                if (readyCmd == null
                    && combat.CurrentBattleState == BattleState.IN_TURN_SELECT
                    && currentActor != 0
                    && pkt.PerformerGuid == currentActor
                    && (pkt.Round == 0 || round == 0 || (pkt.Round == round && pkt.Turn == turn)))
                {
                    readyCmd = pkt;
                }
                else
                {
                    _incomingQueue.Enqueue(pkt);
                }
            }

            if (readyCmd != null)
            {
                ApplyRemoteCombatPacket(readyCmd);
            }
        }

        private void ExecuteDeferredGuestScenario(JObject hostBundle)
        {
            var mgr = _deferredScenarioMgr;
            var fallback = _deferredScenarioFallback;
            bool isLoad = _deferredScenarioIsLoad;

            _deferredScenarioMgr = null;
            _deferredScenarioFallback = null;

            if (mgr == null) return;

            CombatScenarioData scenarioToUse = fallback;
            if (hostBundle != null)
            {
                ApplyHostPreCombatState(hostBundle, ref scenarioToUse);
                _pendingHostScenarioBundle = null;
            }

            _bypassScenarioPrefix = true;
            try
            {
                mgr.SetCombatScenario(scenarioToUse, isLoad);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CombatSync] Error running deferred SetCombatScenario: {ex}",
                    $"[CombatSync] Ошибка отложенного запуска SetCombatScenario: {ex}"));
            }
            finally
            {
                _bypassScenarioPrefix = false;
            }
        }

        private void ApplyHostPreCombatState(JObject bundle, ref CombatScenarioData scenario)
        {
            try
            {
                uint hostNextGuid = bundle.Value<uint?>("nextActorGuid") ?? 0u;
                if (hostNextGuid != 0)
                {
                    DeterministicRngPatch.ForceSetNextActorGuid(hostNextGuid, _log);
                }

                int hostSeed = bundle.Value<int?>("seed") ?? 0;
                if (hostSeed != 0)
                {
                    DeterministicRngPatch.ActiveRunSeed = hostSeed;
                }

                if (bundle["rngBundle"] is JObject rngObj)
                {
                    SoftJsonResyncService.ApplyRandomContainersJson(rngObj);
                }

                if (bundle["scenario"] != null)
                {
                    CombatScenarioData parsed = CombatScenarioData.FromJson(bundle["scenario"]);
                    if (parsed != null)
                    {
                        scenario = parsed;
                        _log.LogInfo(ModLoc.T(
                            "[CombatSync] Applied exact Host enemy lineup and RNG before combat creation.",
                            "[CombatSync] Применён точный состав врагов и RNG Хоста перед созданием боя."));
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CombatSync] Error applying Host pre-combat state: {ex}",
                    $"[CombatSync] Ошибка применения предбоевого состояния Хоста: {ex}"));
            }
        }

        private void TryApplyPendingTurnOrder(int targetRound, bool allowAnyState = false)
        {
            if (!_net.IsGuest || _pendingTurnOrderByRound.Count == 0) return;
            if (!CombatBhv.HasInstance(false) || CombatBhv.Instance == null) return;

            try
            {
                Battle battle = BattleFieldRef(CombatBhv.Instance);
                if (battle == null) return;

                BattleTurnOrder bto = BattleTurnOrderFieldRef(battle);
                if (bto == null) return;

                if (targetRound <= 0) targetRound = bto.GetRound();
                if (targetRound == _lastAppliedTurnOrderRound) return;
                if (!_pendingTurnOrderByRound.TryGetValue(targetRound, out JObject toObj) || toObj == null) return;

                if (!allowAnyState)
                {
                    int localRound = bto.GetRound();
                    if (localRound > 0 && localRound != targetRound)
                    {
                        return;
                    }
                }

                bto.LoadFromJson(toObj);
                if (_pendingTurnOrderRngByRound.TryGetValue(targetRound, out JObject rngObj) && rngObj != null)
                {
                    SoftJsonResyncService.ApplyRandomContainersJson(rngObj);
                }
                _pendingTurnOrderByRound.Remove(targetRound);
                _pendingTurnOrderRngByRound.Remove(targetRound);
                _lastAppliedTurnOrderRound = targetRound;
                _guestWaitingTurnOrderSince = -1f;
                _guestWaitingTurnOrderRound = -1;

                // Refresh UI turn-order list and portrait bar if present
                foreach (var ui in UnityEngine.Object.FindObjectsOfType<BattleInfoUiBhv>())
                {
                    if (ui == null || !ui.isActiveAndEnabled) continue;
                    try
                    {
                        QueryTurnOrderMethod?.Invoke(ui, new object[] { true });
                        RefreshTurnOrderPortraitsMethod?.Invoke(ui, null);
                    }
                    catch { }
                }

                if (CoopDiagLog.IsEnabled)
                {
                    CoopDiagLog.Write("TURN_ORDER_APPLY", $"round={targetRound} turn={bto.GetTurn()} actor={bto.GetCurrentActorActorGuid()} {CoopDiagLog.BuildRngSummary()}");
                }
                _log.LogInfo(ModLoc.T(
                    $"[CombatSync] Turn order synchronized with Host (round {_lastAppliedTurnOrderRound}).",
                    $"[CombatSync] Очерёдность ходов синхронизирована с Хостом (раунд {_lastAppliedTurnOrderRound})."));
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CombatSync] Error applying BattleTurnOrder: {ex.Message}",
                    $"[CombatSync] Ошибка применения BattleTurnOrder: {ex.Message}"));
            }
        }

        public bool CanLocalPlayerActFor(uint performerGuid)
        {
            if (!_net.IsPartnerConnected) return true;

            var rules = _getRules();
            if (ActiveShrineOwnerPeerId.HasValue)
            {
                byte shrineOwner = ActiveShrineOwnerPeerId.Value;
                if (shrineOwner == _net.LocalPeerId) return true;
                if (shrineOwner == SessionRules.HostPeerId && rules.HostAfkDelegated) return true;
                if (shrineOwner == SessionRules.GuestPeerId && rules.GuestAfkDelegated) return true;
                return false;
            }

            return _ownership.CanControlHero(_net.LocalPeerId, performerGuid, rules, _net.IsPartnerConnected);
        }

        public string GetCurrentTurnOwnerLabel()
        {
            if (!CombatBhv.HasInstance(false) || CombatBhv.Instance == null) return string.Empty;
            uint current = CombatBhv.Instance.GetCurrentActorGuid();
            if (current == 0 || !IsHeroTeamActor(CombatBhv.Instance, current))
            {
                return ModLoc.T("Enemy turn", "Ход врага");
            }
            return CanLocalPlayerActFor(current)
                ? ModLoc.T("Your turn", "Ваш ход")
                : ModLoc.T($"Turn: {_net.PartnerName}", $"Ход: {_net.PartnerName}");
        }

        private void EnsurePartyOwnershipRegistered(CombatBhv combat)
        {
            if (_ownership.Map.Count > 0) return;
            var party = SoftJsonResyncService.GetPartyActors();
            if (party.Count > 0)
            {
                var guids = new List<uint>(party.Count);
                foreach (var a in party) guids.Add(a.ActorGuid);
                if (Dd2RadminCoopRuntime.Instance != null)
                {
                    Dd2RadminCoopRuntime.Instance.ReconcileOwnershipWithActiveParty(forceBroadcast: false, explicitGuids: guids);
                }
                else
                {
                    _ownership.ReconcileWithParty(guids);
                }
            }
        }

        private static bool IsHeroTeamActor(CombatBhv combat, uint actorGuid)
        {
            if (combat == null || actorGuid == 0) return false;
            try
            {
                Battle battle = BattleFieldRef(combat);
                if (battle == null) return false;
                BattleTeams teams = BattleTeamsFieldRef(battle);
                Team heroTeam = teams?.GetTeam(BattleTeams.HERO_TEAM_INDEX);
                if (heroTeam?.Actors == null) return false;
                foreach (var a in heroTeam.Actors)
                {
                    if (a != null && a.ActorGuid == actorGuid) return true;
                }
            }
            catch
            {
            }
            return false;
        }

        private void ApplyRemoteCombatPacket(CombatCommandPacket pkt)
        {
            _applyingRemoteDepth++;
            try
            {
                if (_net.IsGuest && pkt.RngBundleCompressed != null && pkt.RngBundleCompressed.Length > 0)
                {
                    try
                    {
                        string rngJson = SaveArchiveBundler.DecompressUtf8(pkt.RngBundleCompressed);
                        if (!string.IsNullOrEmpty(rngJson))
                        {
                            SoftJsonResyncService.ApplyRandomContainersJson(JObject.Parse(rngJson));
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning(ModLoc.T(
                            $"[CombatSync] Error applying pre-skill RNG: {ex.Message}",
                            $"[CombatSync] Ошибка применения pre-skill RNG: {ex.Message}"));
                    }
                }

                if (pkt.ActionType == CombatActionType.UseSkillOrItem)
                {
                    bool isAutoSelf = IsAutoSelectSelfTargetSkill(pkt.SkillId);
                    if (CoopDiagLog.IsEnabled)
                    {
                        CoopDiagLog.Write("SKILL_REMOTE", $"r={pkt.Round} t={pkt.Turn} actor={pkt.PerformerGuid} target={pkt.TargetGuid} skill={pkt.SkillId} autoSelf={isAutoSelf} rngBytes={(pkt.RngBundleCompressed != null ? pkt.RngBundleCompressed.Length : 0)} {CoopDiagLog.BuildRngSummary()}");
                    }
                    EventSkillSelectionChanged.Trigger(true, pkt.PerformerGuid, pkt.SkillId, false, false);
                    // CRITICAL: For m_IsAutoSelectSelfTarget skills (e.g. pass_heal), ActorInstance.SetSelectedSkill()
                    // ALREADY sets SelectedTargetActorGuid = m_ActorGuid and skips HandleEventSelectActor.
                    // Calling EventSelectActor.Trigger here would run extra QueueSkillActouts(SKILL_BLOCK) that the sender did not run!
                    if (!isAutoSelf)
                    {
                        EventSelectActor.Trigger(pkt.TargetGuid, false);
                    }
                }
                else if (pkt.ActionType == CombatActionType.PassTurn)
                {
                    CoopDiagLog.Write("PASS_REMOTE", $"r={pkt.Round} t={pkt.Turn} actor={pkt.PerformerGuid}");
                    EventBattlePass.Trigger(pkt.PerformerGuid);
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CombatSync] Error replaying combat turn {pkt.ActionType}: {ex}",
                    $"[CombatSync] Ошибка воспроизведения хода {pkt.ActionType}: {ex}"));
            }
            finally
            {
                _applyingRemoteDepth--;
            }
        }

        private void ExecuteLocalRetreat()
        {
            _applyingRemoteDepth++;
            try
            {
                EventBattleRetreat.Trigger(false);
            }
            finally
            {
                _applyingRemoteDepth--;
            }
        }

        private void NotifyTurnOwnedByPartner()
        {
            if (Time.unscaledTime - _lastBlockedToastAt < 2.0f) return;
            _lastBlockedToastAt = Time.unscaledTime;
            _pushToast(ModLoc.T(
                $"It is {_net.PartnerName}'s hero turn (inspecting stats is allowed)",
                $"Сейчас ход героя {_net.PartnerName} (осмотр статов открыт)"));
        }

        private static bool SetCombatScenarioPrefix(GameTypeMgr __instance, ref CombatScenarioData combatScenarioData, bool isLoad)
        {
            var inst = Instance;
            // CRITICAL: when loading a Combat checkpoint save (isLoad == true), the save ALREADY contains
            // Host's exact CombatScenarioData! Never defer during save load or GameTypeMgr throws NullReferenceException.
            if (isLoad || inst == null || inst._bypassScenarioPrefix || !inst._net.IsPartnerConnected || combatScenarioData == null)
            {
                return true;
            }

            // Fresh battle or new multi-wave Lair wave: reset round/turn/digest state (preserve any already-arrived Wave TurnOrder/TurnRng packets on Guest!)
            inst.ResetWaveSyncState(clearPendingIncoming: inst._net.IsHost);

            if (inst._net.IsHost)
            {
                try
                {
                    var bundle = new JObject
                    {
                        ["nextActorGuid"] = DeterministicRngPatch.GetNextActorGuid(),
                        ["seed"] = DeterministicRngPatch.ReadCurrentRunSeed(),
                        ["rngBundle"] = SoftJsonResyncService.CaptureRandomContainersJson(),
                        ["scenario"] = combatScenarioData.SaveToJson()
                    };
                    byte[] compressed = SaveArchiveBundler.CompressUtf8(bundle.ToString(Newtonsoft.Json.Formatting.None));
                    inst._net.SendReliable(PacketType.CombatScenarioSync, w => w.PutBytesWithLength(compressed));
                    inst._log.LogInfo(ModLoc.T(
                        $"[CombatSync] Sent Host combat scenario ({compressed.Length} bytes, NextActorGuid={bundle["nextActorGuid"]}).",
                        $"[CombatSync] Отправлен сценарий боя Хоста ({compressed.Length} байт, NextActorGuid={bundle["nextActorGuid"]})."));
                    if (CoopDiagLog.IsEnabled)
                    {
                        CoopDiagLog.Write("SCENARIO_OUT", $"bytes={compressed.Length} {CoopDiagLog.BuildRngSummary()}");
                    }
                }
                catch (Exception ex)
                {
                    inst._log.LogWarning(ModLoc.T(
                        $"[CombatSync] Error sending CombatScenarioSync: {ex}",
                        $"[CombatSync] Ошибка отправки CombatScenarioSync: {ex}"));
                }
                return true;
            }

            // Guest side: wait for Host's exact CombatScenarioData + RNG + NextActorGuid before spawning enemies!
            if (inst._pendingHostScenarioBundle != null)
            {
                inst.ApplyHostPreCombatState(inst._pendingHostScenarioBundle, ref combatScenarioData);
                inst._pendingHostScenarioBundle = null;
                return true;
            }

            inst._deferredScenarioMgr = __instance;
            inst._deferredScenarioFallback = combatScenarioData;
            inst._deferredScenarioIsLoad = isLoad;
            inst._deferredScenarioSince = Time.unscaledTime;
            inst._log.LogInfo(ModLoc.T(
                "[CombatSync] Guest waiting for exact enemy lineup from Host...",
                "[CombatSync] Гость ожидает точный состав врагов от Хоста..."));
            return false;
        }

        private void SendHostTurnOrderBundle(BattleTurnOrder bto, bool includeRngBundle = true)
        {
            JToken json = bto.SaveToJson();
            if (json == null) return;

            int round = bto.GetRound();
            var bundle = new JObject
            {
                ["turnOrder"] = json
            };
            if (includeRngBundle)
            {
                bundle["rngBundle"] = SoftJsonResyncService.CaptureRandomContainersJson();
            }
            byte[] compressed = SaveArchiveBundler.CompressUtf8(bundle.ToString(Newtonsoft.Json.Formatting.None));
            _net.SendReliable(PacketType.CombatTurnOrderSync, w =>
            {
                w.Put(round);
                w.PutBytesWithLength(compressed);
            });
            _log.LogInfo(ModLoc.T(
                $"[CombatSync] Sent Host turn order and RNG (round {round}, {compressed.Length} bytes).",
                $"[CombatSync] Отправлена очерёдность ходов и RNG Хоста (раунд {round}, {compressed.Length} байт)."));
            if (CoopDiagLog.IsEnabled)
            {
                CoopDiagLog.Write("TURN_ORDER_OUT", $"round={round} bytes={compressed.Length} hasRng={includeRngBundle} {CoopDiagLog.BuildRngSummary()}");
            }
        }

        private static void RollTurnOrderPostfix(BattleTurnOrder __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected || __instance == null) return;

            if (inst._net.IsHost)
            {
                try
                {
                    inst.SendHostTurnOrderBundle(__instance);
                }
                catch (Exception ex)
                {
                    inst._log.LogWarning(ModLoc.T(
                        $"[CombatSync] Error sending BattleTurnOrder: {ex.Message}",
                        $"[CombatSync] Ошибка отправки BattleTurnOrder: {ex.Message}"));
                }
            }
            else if (inst._pendingTurnOrderByRound.ContainsKey(__instance.GetRound()))
            {
                inst.TryApplyPendingTurnOrder(__instance.GetRound(), allowAnyState: true);
            }
        }

        private static void BsmOnEnterStatePrefix(BattleStateMachine __instance, BattleState enterState)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected || !inst._net.IsHost || __instance == null) return;

            try
            {
                BattleTurnOrder bto = BsmTurnOrderRef(__instance);
                if (bto == null) return;

                if (enterState == BattleState.START_TURN)
                {
                    int round = bto.GetRound();
                    int turn = bto.GetTurn();
                    uint actorGuid = bto.GetCurrentActorActorGuid();
                    inst._currentHostActionIndex = -1;

                    JObject rng = SoftJsonResyncService.CaptureRandomContainersJson();
                    byte[] compressed = SaveArchiveBundler.CompressUtf8(rng.ToString(Newtonsoft.Json.Formatting.None));
                    inst._lastHostStartTurnRound = round;
                    inst._lastHostStartTurnTurn = turn;
                    inst._lastHostStartTurnActorGuid = actorGuid;
                    inst._lastHostStartTurnRngCompressed = compressed;
                    inst._net.SendReliable(PacketType.CombatTurnRngSync, w =>
                    {
                        w.Put(round);
                        w.Put(turn);
                        w.Put(actorGuid);
                        w.PutBytesWithLength(compressed);
                    });
                    if (CoopDiagLog.IsEnabled)
                    {
                        CoopDiagLog.Write("TURN_RNG_OUT", $"key={round}:{turn}:{actorGuid} bytes={compressed.Length} {CoopDiagLog.BuildRngSummary()}");
                    }
                }
                else if (enterState == BattleState.IN_TURN_CALCULATE)
                {
                    ActorInstance actor = bto.GetCurrentActor();
                    if (actor == null) return;
                    int round = bto.GetRound();
                    int turn = bto.GetTurn();
                    uint actorGuid = actor.ActorGuid;
                    int actionIdx = AllocateActionIndex(inst._hostActionSeqByTurnKey, round, turn, actorGuid);
                    inst._currentHostActionIndex = actionIdx;

                    JObject rng = SoftJsonResyncService.CaptureRandomContainersJson();
                    byte[] compressed = SaveArchiveBundler.CompressUtf8(rng.ToString(Newtonsoft.Json.Formatting.None));

                    var pkt = new CombatActionSyncPacket
                    {
                        Round = round,
                        Turn = turn,
                        ActionIndex = actionIdx,
                        Phase = CombatActionSyncPhase.PreCalculate,
                        PerformerGuid = actorGuid,
                        TargetGuid = actor.GetSelectedTargetActorGuid(),
                        SkillId = actor.GetSelectedSkillId() ?? string.Empty,
                        NextActorGuid = DeterministicRngPatch.GetNextActorGuid(),
                        RngBundleCompressed = compressed
                    };
                    inst._net.SendReliable(PacketType.CombatActionSync, pkt.Write);
                    if (CoopDiagLog.IsEnabled)
                    {
                        CoopDiagLog.Write("ACTION_SYNC_OUT", $"phase=PreCalc r={round} t={turn} idx={actionIdx} actor={actorGuid} skill={pkt.SkillId} target={pkt.TargetGuid} nextGuid={pkt.NextActorGuid} bytes={compressed.Length}");
                    }
                }
                else if (enterState == BattleState.IN_TURN_PERFORM)
                {
                    ActorInstance actor = bto.GetCurrentActor();
                    if (actor == null) return;
                    int round = bto.GetRound();
                    int turn = bto.GetTurn();
                    uint actorGuid = actor.ActorGuid;
                    int actionIdx = inst._currentHostActionIndex >= 0 ? inst._currentHostActionIndex : 0;

                    JObject rng = SoftJsonResyncService.CaptureRandomContainersJson();
                    byte[] compressed = SaveArchiveBundler.CompressUtf8(rng.ToString(Newtonsoft.Json.Formatting.None));

                    var pkt = new CombatActionSyncPacket
                    {
                        Round = round,
                        Turn = turn,
                        ActionIndex = actionIdx,
                        Phase = CombatActionSyncPhase.PrePerform,
                        PerformerGuid = actorGuid,
                        TargetGuid = actor.GetSelectedTargetActorGuid(),
                        SkillId = actor.GetSelectedSkillId() ?? string.Empty,
                        NextActorGuid = DeterministicRngPatch.GetNextActorGuid(),
                        RngBundleCompressed = compressed
                    };
                    inst._net.SendReliable(PacketType.CombatActionSync, pkt.Write);
                    if (CoopDiagLog.IsEnabled)
                    {
                        CoopDiagLog.Write("ACTION_SYNC_OUT", $"phase=PrePerf r={round} t={turn} idx={actionIdx} actor={actorGuid} nextGuid={pkt.NextActorGuid} bytes={compressed.Length}");
                    }
                }
            }
            catch (Exception ex)
            {
                inst._log.LogWarning(ModLoc.T(
                    $"[CombatSync] Error sending combat data in {enterState}: {ex.Message}",
                    $"[CombatSync] Ошибка отправки боевых данных в {enterState}: {ex.Message}"));
            }
        }

        private static bool BsmUpdatePrefix(BattleStateMachine __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected || !inst._net.IsGuest || __instance == null) return true;

            try
            {
                BattleState cur = BsmCurrentStateRef(__instance);
                BattleTurnOrder bto = BsmTurnOrderRef(__instance);
                if (bto == null) return true;

                Queue<BattleState> queue = BsmNextStateQueueRef(__instance);
                BattleState nextQueued = (queue != null && queue.Count > 0) ? queue.Peek() : null;
                int round = bto.GetRound();

                // 1) BEFORE entering BEFORE_TURN at the start of a new round, wait up to 3.5s until Host's BattleTurnOrder
                //    for (round + 1) has arrived so RollTurnOrderPostfix applies Host's order + RNG BEFORE EventBattleStartRound!
                if (nextQueued == BattleState.BEFORE_TURN && bto.GetIsAtStartOfNewRound())
                {
                    int expectedRound = round + 1;
                    if (inst._lastAppliedTurnOrderRound < expectedRound && !inst._pendingTurnOrderByRound.ContainsKey(expectedRound))
                    {
                        if (inst._guestWaitingTurnOrderSince < 0f || inst._guestWaitingTurnOrderRound != expectedRound)
                        {
                            inst._guestWaitingTurnOrderSince = Time.unscaledTime;
                            inst._guestWaitingTurnOrderRound = expectedRound;
                        }
                        if (Time.unscaledTime - inst._guestWaitingTurnOrderSince < 3.5f)
                        {
                            return false;
                        }
                        string pendingKeys = string.Join(",", inst._pendingTurnOrderByRound.Keys);
                        CoopDiagLog.Write("WAIT_TIMEOUT", $"Pre-BEFORE_TURN TurnOrder r={expectedRound} timed out after 3500ms pending=[{pendingKeys}]");
                        inst._lastAppliedTurnOrderRound = expectedRound;
                        inst._guestWaitingTurnOrderSince = -1f;
                        inst._guestWaitingTurnOrderRound = -1;
                    }
                }

                // 2) BEFORE entering START_TURN (or fallback if already in BEFORE_TURN after checkpoint LOAD):
                //    ensure Host's BattleTurnOrder and pre-START_TURN RNG are applied BEFORE SetState(START_TURN) runs OnEnterState & EventBattleStateChanged!
                if (nextQueued == BattleState.START_TURN || cur == BattleState.BEFORE_TURN)
                {
                    if (round > 0 && inst._lastAppliedTurnOrderRound < round)
                    {
                        inst.TryApplyPendingTurnOrder(round, allowAnyState: false);
                        if (inst._lastAppliedTurnOrderRound < round)
                        {
                            if (inst._guestWaitingTurnOrderSince < 0f || inst._guestWaitingTurnOrderRound != round)
                            {
                                inst._guestWaitingTurnOrderSince = Time.unscaledTime;
                                inst._guestWaitingTurnOrderRound = round;
                            }
                            if (Time.unscaledTime - inst._guestWaitingTurnOrderSince < 3.5f)
                            {
                                return false;
                            }
                            string pendingKeys = string.Join(",", inst._pendingTurnOrderByRound.Keys);
                            CoopDiagLog.Write("WAIT_TIMEOUT", $"TurnOrder r={round} t={bto.GetTurn()} timed out after 3500ms at state={cur} next={nextQueued} pending=[{pendingKeys}]");
                            inst._lastAppliedTurnOrderRound = round;
                            inst._guestWaitingTurnOrderSince = -1f;
                            inst._guestWaitingTurnOrderRound = -1;
                        }
                    }
                }

                // 3) Gate BEFORE SetState(START_TURN) so DoTs, quirks, tokens, buffs, and AI init use Host's EXACT pre-START_TURN RNG!
                if (nextQueued == BattleState.START_TURN && CombatBhv.HasInstance(false) && CombatBhv.Instance != null)
                {
                    uint actorGuid = bto.GetCurrentActorActorGuid();
                    int turn = bto.GetTurn();
                    if (actorGuid != 0
                        && (inst._lastAppliedTurnRngRound != round
                            || inst._lastAppliedTurnRngTurn != turn
                            || inst._lastAppliedTurnRngActorGuid != actorGuid))
                    {
                        string key = $"{round}:{turn}:{actorGuid}";
                        if (inst._pendingTurnRngByKey.TryGetValue(key, out JObject rngObj))
                        {
                            inst._pendingTurnRngByKey.Remove(key);
                            SoftJsonResyncService.ApplyRandomContainersJson(rngObj);
                            if (CoopDiagLog.IsEnabled)
                            {
                                CoopDiagLog.Write("TURN_RNG_APPLY", $"key={key} isHero={IsHeroTeamActor(CombatBhv.Instance, actorGuid)} waitedMs={((inst._guestWaitingEnemyRngSince > 0f ? (Time.unscaledTime - inst._guestWaitingEnemyRngSince) : 0f) * 1000f):F0} {CoopDiagLog.BuildRngSummary()}");
                            }
                            inst._lastAppliedTurnRngRound = round;
                            inst._lastAppliedTurnRngTurn = turn;
                            inst._lastAppliedTurnRngActorGuid = actorGuid;
                            inst._currentGuestActionIndex = -1;
                            inst._guestWaitingEnemyRngSince = -1f;
                            inst._guestWaitingEnemyRngKey = string.Empty;
                        }
                        else
                        {
                            if (inst._guestWaitingEnemyRngKey != key)
                            {
                                inst._guestWaitingEnemyRngKey = key;
                                inst._guestWaitingEnemyRngSince = Time.unscaledTime;
                            }
                            if (Time.unscaledTime - inst._guestWaitingEnemyRngSince < 3.5f)
                            {
                                return false;
                            }
                            CoopDiagLog.Write("WAIT_TIMEOUT", $"TurnRng key={key} timed out after 3500ms");
                            inst._lastAppliedTurnRngRound = round;
                            inst._lastAppliedTurnRngTurn = turn;
                            inst._lastAppliedTurnRngActorGuid = actorGuid;
                            inst._currentGuestActionIndex = -1;
                            inst._guestWaitingEnemyRngSince = -1f;
                        }
                    }
                }

                // 4) Gate BEFORE SetState(IN_TURN_CALCULATE): enforce Host's exact SkillId, TargetGuid (prevents Enemy AI divergence!),
                //    NextActorGuid, and RNG right before SetFinalInput & QueueSkillActouts(SKILL_BEFORE).
                if (nextQueued == BattleState.IN_TURN_CALCULATE)
                {
                    ActorInstance actor = bto.GetCurrentActor();
                    if (actor != null)
                    {
                        int turn = bto.GetTurn();
                        uint actorGuid = actor.ActorGuid;
                        int actionIdx = PeekActionIndex(inst._guestActionSeqByTurnKey, round, turn, actorGuid);
                        string key = MakeActionKey(round, turn, actionIdx, CombatActionSyncPhase.PreCalculate, actorGuid);
                        if (inst._lastAppliedPreCalcKey != key)
                        {
                            if (inst._pendingActionSyncByKey.TryGetValue(key, out CombatActionSyncPacket pkt))
                            {
                                inst._pendingActionSyncByKey.Remove(key);
                                inst._pendingActionReceivedAt.Remove(key);
                                AllocateActionIndex(inst._guestActionSeqByTurnKey, round, turn, actorGuid);
                                inst._currentGuestActionIndex = actionIdx;
                                inst._lastAppliedPreCalcKey = key;
                                inst._guestWaitingActionSince = -1f;
                                inst._guestWaitingActionKey = string.Empty;

                                string localSkill = actor.GetSelectedSkillId() ?? string.Empty;
                                uint localTarget = actor.GetSelectedTargetActorGuid();
                                if (!string.IsNullOrEmpty(pkt.SkillId)
                                    && (!string.Equals(localSkill, pkt.SkillId, StringComparison.Ordinal) || localTarget != pkt.TargetGuid))
                                {
                                    inst._log.LogInfo(ModLoc.T(
                                        $"[CombatSync] Adjusted actor {actorGuid} selection (r={round}, t={turn}): local '{localSkill}'->{localTarget}, Host '{pkt.SkillId}'->{pkt.TargetGuid}.",
                                        $"[CombatSync] Скорректирован выбор актора {actorGuid} (r={round}, t={turn}): локально '{localSkill}'->{localTarget}, у Хоста '{pkt.SkillId}'->{pkt.TargetGuid}."));
                                    inst.ApplyAuthoritativeActorSelection(actor, pkt.SkillId, pkt.TargetGuid);
                                }

                                if (pkt.NextActorGuid != 0)
                                {
                                    DeterministicRngPatch.ForceSetNextActorGuid(pkt.NextActorGuid, inst._log);
                                }

                                if (pkt.RngBundleCompressed != null && pkt.RngBundleCompressed.Length > 0)
                                {
                                    string rngJson = SaveArchiveBundler.DecompressUtf8(pkt.RngBundleCompressed);
                                    if (!string.IsNullOrEmpty(rngJson))
                                    {
                                        SoftJsonResyncService.ApplyRandomContainersJson(JObject.Parse(rngJson));
                                    }
                                }

                                if (CoopDiagLog.IsEnabled)
                                {
                                    CoopDiagLog.Write("ACTION_SYNC_APPLY", $"phase=PreCalc key={key} skill={pkt.SkillId} target={pkt.TargetGuid} nextGuid={pkt.NextActorGuid}");
                                }
                            }
                            else
                            {
                                if (inst._guestWaitingActionKey != key)
                                {
                                    inst._guestWaitingActionKey = key;
                                    inst._guestWaitingActionSince = Time.unscaledTime;
                                }
                                if (Time.unscaledTime - inst._guestWaitingActionSince < 3.5f)
                                {
                                    return false;
                                }
                                CoopDiagLog.Write("WAIT_TIMEOUT", $"ActionSync PreCalc key={key} timed out after 3500ms");
                                AllocateActionIndex(inst._guestActionSeqByTurnKey, round, turn, actorGuid);
                                inst._currentGuestActionIndex = actionIdx;
                                inst._lastAppliedPreCalcKey = key;
                                inst._guestWaitingActionSince = -1f;
                                inst._guestWaitingActionKey = string.Empty;
                            }
                        }
                    }
                }

                // 5) Gate BEFORE SetState(IN_TURN_PERFORM): apply Host's exact pre-FinalizeResults RNG & NextActorGuid
                //    so damage, crits, dodges, resists, tokens, DoTs, deaths, and summons match Host 1:1!
                if (nextQueued == BattleState.IN_TURN_PERFORM)
                {
                    ActorInstance actor = bto.GetCurrentActor();
                    if (actor != null)
                    {
                        int turn = bto.GetTurn();
                        uint actorGuid = actor.ActorGuid;
                        int actionIdx = inst._currentGuestActionIndex >= 0 ? inst._currentGuestActionIndex : 0;
                        string key = MakeActionKey(round, turn, actionIdx, CombatActionSyncPhase.PrePerform, actorGuid);
                        if (inst._lastAppliedPrePerfKey != key)
                        {
                            if (inst._pendingActionSyncByKey.TryGetValue(key, out CombatActionSyncPacket pkt))
                            {
                                inst._pendingActionSyncByKey.Remove(key);
                                inst._pendingActionReceivedAt.Remove(key);
                                inst._lastAppliedPrePerfKey = key;
                                inst._guestWaitingActionSince = -1f;
                                inst._guestWaitingActionKey = string.Empty;

                                if (pkt.NextActorGuid != 0)
                                {
                                    DeterministicRngPatch.ForceSetNextActorGuid(pkt.NextActorGuid, inst._log);
                                }

                                if (pkt.RngBundleCompressed != null && pkt.RngBundleCompressed.Length > 0)
                                {
                                    string rngJson = SaveArchiveBundler.DecompressUtf8(pkt.RngBundleCompressed);
                                    if (!string.IsNullOrEmpty(rngJson))
                                    {
                                        SoftJsonResyncService.ApplyRandomContainersJson(JObject.Parse(rngJson));
                                    }
                                }

                                if (CoopDiagLog.IsEnabled)
                                {
                                    CoopDiagLog.Write("ACTION_SYNC_APPLY", $"phase=PrePerf key={key} nextGuid={pkt.NextActorGuid}");
                                }
                            }
                            else
                            {
                                if (inst._guestWaitingActionKey != key)
                                {
                                    inst._guestWaitingActionKey = key;
                                    inst._guestWaitingActionSince = Time.unscaledTime;
                                }
                                if (Time.unscaledTime - inst._guestWaitingActionSince < 3.5f)
                                {
                                    return false;
                                }
                                CoopDiagLog.Write("WAIT_TIMEOUT", $"ActionSync PrePerf key={key} timed out after 3500ms");
                                inst._lastAppliedPrePerfKey = key;
                                inst._guestWaitingActionSince = -1f;
                                inst._guestWaitingActionKey = string.Empty;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (Time.unscaledTime - inst._lastBsmErrorLogAt >= 5.0f)
                {
                    inst._lastBsmErrorLogAt = Time.unscaledTime;
                    inst._log.LogWarning(ModLoc.T(
                        $"[CombatSync] Error in BsmUpdatePrefix: {ex.Message}",
                        $"[CombatSync] Ошибка в BsmUpdatePrefix: {ex.Message}"));
                }
            }

            return true;
        }

        private static bool SelectActorPrefix(EventSelectActor selectActorEvent)
        {
            var inst = Instance;
            if (inst == null || inst.IsApplyingRemote || !inst._net.IsPartnerConnected || selectActorEvent == null)
            {
                return true;
            }

            if (!selectActorEvent.m_IsUserInput) return true;
            if (CoopInput.IsRightMouseHeld()) return false;

            if (!CombatBhv.HasInstance(false) || CombatBhv.Instance == null) return true;
            uint currentGuid = CombatBhv.Instance.GetCurrentActorGuid();
            if (currentGuid == 0 || !IsHeroTeamActor(CombatBhv.Instance, currentGuid)) return true;

            if (Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsDelaySyncLockActive)
            {
                return false;
            }

            if (!inst.CanLocalPlayerActFor(currentGuid))
            {
                inst.NotifyTurnOwnedByPartner();
                return false;
            }

            return true;
        }

        private static bool IsAutoSelectSelfTargetSkill(string skillId)
        {
            if (string.IsNullOrEmpty(skillId)) return false;
            try
            {
                if (!SingletonMonoBehaviour<Library<string, ActorDataSkill>>.HasInstance(false)) return false;
                var lib = SingletonMonoBehaviour<Library<string, ActorDataSkill>>.Instance;
                ActorDataSkill data = lib != null ? lib.GetLibraryElement(skillId) : null;
                return data != null && data.m_IsAutoSelectSelfTarget;
            }
            catch
            {
                return false;
            }
        }

        private static void SetSelectedSkillPostfix(ActorInstance __instance, string skillId)
        {
            var inst = Instance;
            if (inst == null || inst.IsApplyingRemote || !inst._net.IsPartnerConnected || __instance == null) return;
            if (IsAutoSelectSelfTargetSkill(skillId)) return;
            if (!CombatBhv.HasInstance(false) || CombatBhv.Instance == null) return;

            var combat = CombatBhv.Instance;
            if (combat.CurrentBattleState != BattleState.IN_TURN_SELECT) return;

            uint actorGuid = __instance.ActorGuid;
            if (actorGuid == 0 || !IsHeroTeamActor(combat, actorGuid)) return;
            if (combat.GetCurrentActorGuid() != actorGuid) return;
            if (!inst.CanLocalPlayerActFor(actorGuid)) return;

            string safeSkillId = skillId ?? string.Empty;
            string dedupeKey = $"{combat.CurrentRound}:{combat.CurrentTurn}:{actorGuid}:{safeSkillId}";
            if (string.Equals(inst._lastSentSkillPreviewKey, dedupeKey, StringComparison.Ordinal)) return;
            inst._lastSentSkillPreviewKey = dedupeKey;

            CoopDiagLog.Write("SKILL_PREVIEW_OUT", $"actor={actorGuid} skill={safeSkillId}");
            inst._net.SendReliable(PacketType.CombatSkillPreview, new CombatSkillPreviewPacket
            {
                ActorGuid = actorGuid,
                SkillId = safeSkillId
            }.Write);
        }

        public void OnCombatSkillPreviewReceived(CombatSkillPreviewPacket pkt)
        {
            if (pkt == null || pkt.ActorGuid == 0) return;
            if (IsAutoSelectSelfTargetSkill(pkt.SkillId)) return;
            if (!CombatBhv.HasInstance(false) || CombatBhv.Instance == null) return;

            var combat = CombatBhv.Instance;
            if (combat.CurrentBattleState != BattleState.IN_TURN_SELECT) return;
            if (combat.GetCurrentActorGuid() != pkt.ActorGuid) return;

            byte remotePeerId = _net.IsHost ? SessionRules.GuestPeerId : SessionRules.HostPeerId;
            if (!_ownership.CanControlHero(remotePeerId, pkt.ActorGuid, _getRules(), partnerConnected: true))
            {
                return;
            }

            ActorInstance actor = null;
            var party = SoftJsonResyncService.GetPartyActors();
            for (int i = 0; i < party.Count; i++)
            {
                if (party[i] != null && party[i].ActorGuid == pkt.ActorGuid)
                {
                    actor = party[i];
                    break;
                }
            }
            if (actor == null) return;

            _applyingRemoteDepth++;
            try
            {
                actor.SetSelectedSkill(pkt.SkillId ?? string.Empty);
                if (!string.Equals(actor.GetSelectedSkillId() ?? string.Empty, pkt.SkillId ?? string.Empty, StringComparison.Ordinal))
                {
                    ActorSelectedSkillIdRef(actor) = pkt.SkillId ?? string.Empty;
                }
                EventSkillSelectionChanged.Trigger(true, pkt.ActorGuid, pkt.SkillId ?? string.Empty, false, false);
                CoopDiagLog.Write("SKILL_PREVIEW_IN", $"actor={pkt.ActorGuid} skill={pkt.SkillId}");
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[CombatSync] Error displaying skill preview: {ex.Message}",
                    $"[CombatSync] Ошибка отображения превью навыка: {ex.Message}"));
            }
            finally
            {
                _applyingRemoteDepth--;
            }
        }

        private static bool EventSkillSelectionChangedPrefix(bool __0, uint __1, string __2, bool __3, bool __4)
        {
            var inst = Instance;
            if (inst == null || inst.IsApplyingRemote || !inst._net.IsPartnerConnected)
            {
                return true;
            }

            if (!CombatBhv.HasInstance(false) || CombatBhv.Instance == null) return true;
            var combat = CombatBhv.Instance;
            if (combat.CurrentBattleState != BattleState.IN_TURN_SELECT) return true;

            if (__1 == 0 || !IsHeroTeamActor(combat, __1)) return true;
            if (combat.GetCurrentActorGuid() != __1) return true;

            if (Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsDelaySyncLockActive)
            {
                return false;
            }

            if (!inst.CanLocalPlayerActFor(__1))
            {
                if (__0 && !string.IsNullOrEmpty(__2))
                {
                    inst.NotifyTurnOwnedByPartner();
                }
                return false;
            }

            return true;
        }

        private static bool SetSelectedSkillPrefix(ActorInstance __instance, string skillId)
        {
            var inst = Instance;
            if (inst == null || inst.IsApplyingRemote || !inst._net.IsPartnerConnected || __instance == null)
            {
                return true;
            }

            if (!CombatBhv.HasInstance(false) || CombatBhv.Instance == null) return true;
            var combat = CombatBhv.Instance;
            if (combat.CurrentBattleState != BattleState.IN_TURN_SELECT) return true;

            uint actorGuid = __instance.ActorGuid;
            if (actorGuid == 0 || !IsHeroTeamActor(combat, actorGuid)) return true;
            if (combat.GetCurrentActorGuid() != actorGuid) return true;

            if (Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsDelaySyncLockActive)
            {
                return false;
            }

            if (!inst.CanLocalPlayerActFor(actorGuid))
            {
                inst.NotifyTurnOwnedByPartner();
                return false;
            }

            if (!IsAutoSelectSelfTargetSkill(skillId)) return true;

            // Validate skill usability first (matches ActorInstance.SetSelectedSkill guard)
            if (__instance.Controller == null || !__instance.Controller.GetIsValidSkill(skillId)) return true;

            string autoSelfKey = $"{combat.CurrentRound}:{combat.CurrentTurn}:{actorGuid}:{skillId ?? string.Empty}";
            if (string.Equals(inst._lastSentAutoSelfKey, autoSelfKey, StringComparison.Ordinal))
            {
                return true;
            }
            inst._lastSentAutoSelfKey = autoSelfKey;

            // Auto-self-target skills (such as pass_heal / Recover) set SelectedTargetActorGuid directly
            // inside SetSelectedSkill and NEVER fire EventSkillTargetSelected.Trigger — broadcast here!
            byte[] rngCompressed = Array.Empty<byte>();
            try
            {
                JObject rngObj = SoftJsonResyncService.CaptureRandomContainersJson();
                rngCompressed = SaveArchiveBundler.CompressUtf8(rngObj.ToString(Newtonsoft.Json.Formatting.None));
            }
            catch
            {
            }

            if (CoopDiagLog.IsEnabled)
            {
                CoopDiagLog.Write("SKILL_AUTO_SELF_LOCAL", $"r={combat.CurrentRound} t={combat.CurrentTurn} actor={actorGuid} target={actorGuid} skill={skillId} rngBytes={rngCompressed.Length} {CoopDiagLog.BuildRngSummary()}");
            }

            inst._net.SendReliable(PacketType.CombatCommand, new CombatCommandPacket
            {
                SequenceId = ++inst._localSeq,
                SenderPeerId = inst._net.LocalPeerId,
                ActionType = CombatActionType.UseSkillOrItem,
                PerformerGuid = actorGuid,
                TargetGuid = actorGuid,
                SkillId = skillId ?? string.Empty,
                Round = combat.CurrentRound,
                Turn = combat.CurrentTurn,
                RngBundleCompressed = rngCompressed
            }.Write);

            return true;
        }

        private static bool SkillTargetSelectedPrefix(uint actorGuid, uint targetGuid, string skillId)
        {
            var inst = Instance;
            if (inst == null || inst.IsApplyingRemote || !inst._net.IsPartnerConnected) return true;

            if (!CombatBhv.HasInstance(false) || CombatBhv.Instance == null) return true;
            if (!IsHeroTeamActor(CombatBhv.Instance, actorGuid)) return true;

            if (Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsDelaySyncLockActive)
            {
                return false;
            }

            if (!inst.CanLocalPlayerActFor(actorGuid))
            {
                inst.NotifyTurnOwnedByPartner();
                return false;
            }

            byte[] rngCompressed = Array.Empty<byte>();
            try
            {
                JObject rngObj = SoftJsonResyncService.CaptureRandomContainersJson();
                rngCompressed = SaveArchiveBundler.CompressUtf8(rngObj.ToString(Newtonsoft.Json.Formatting.None));
            }
            catch
            {
            }

            var combat = CombatBhv.Instance;
            if (CoopDiagLog.IsEnabled)
            {
                CoopDiagLog.Write("SKILL_LOCAL", $"r={combat.CurrentRound} t={combat.CurrentTurn} actor={actorGuid} target={targetGuid} skill={skillId} rngBytes={rngCompressed.Length} {CoopDiagLog.BuildRngSummary()}");
            }
            inst._net.SendReliable(PacketType.CombatCommand, new CombatCommandPacket
            {
                SequenceId = ++inst._localSeq,
                SenderPeerId = inst._net.LocalPeerId,
                ActionType = CombatActionType.UseSkillOrItem,
                PerformerGuid = actorGuid,
                TargetGuid = targetGuid,
                SkillId = skillId ?? string.Empty,
                Round = combat.CurrentRound,
                Turn = combat.CurrentTurn,
                RngBundleCompressed = rngCompressed
            }.Write);
            return true;
        }

        private static bool BattlePassPrefix(EventBattlePass battlePassEvent)
        {
            var inst = Instance;
            if (inst == null || inst.IsApplyingRemote || !inst._net.IsPartnerConnected || battlePassEvent == null)
            {
                return true;
            }

            uint guid = battlePassEvent.m_ActorGuid;
            if (CombatBhv.HasInstance(false) && IsHeroTeamActor(CombatBhv.Instance, guid))
            {
                if (Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsDelaySyncLockActive)
                {
                    return false;
                }

                if (!inst.CanLocalPlayerActFor(guid))
                {
                    inst.NotifyTurnOwnedByPartner();
                    return false;
                }

                inst._net.SendReliable(PacketType.CombatCommand, new CombatCommandPacket
                {
                    SequenceId = ++inst._localSeq,
                    SenderPeerId = inst._net.LocalPeerId,
                    ActionType = CombatActionType.PassTurn,
                    PerformerGuid = guid,
                    Round = CombatBhv.Instance.CurrentRound,
                    Turn = CombatBhv.Instance.CurrentTurn
                }.Write);
            }

            return true;
        }

        private static bool BattleRetreatPrefix()
        {
            var inst = Instance;
            if (inst == null || inst.IsApplyingRemote || !inst._net.IsPartnerConnected) return true;

            if (Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsDelaySyncLockActive)
            {
                return false;
            }

            var rules = inst._getRules();
            if (inst._net.IsGuest)
            {
                if (!rules.CanTriggerKeyDecision(SessionRules.GuestPeerId))
                {
                    inst._pushToast(ModLoc.T(
                        "Only the Host can decide to retreat in this mode!",
                        "В этом режиме решение об отступлении принимает Хост!"));
                    return false;
                }

                inst._net.SendReliable(PacketType.CombatCommand, new CombatCommandPacket
                {
                    SequenceId = ++inst._localSeq,
                    SenderPeerId = SessionRules.GuestPeerId,
                    ActionType = CombatActionType.AttemptRetreat
                }.Write);
                return false;
            }

            if (!inst._arbiter.TryClaim("combat-retreat", Time.unscaledTime, 2.0))
            {
                return false;
            }

            inst._net.SendReliable(PacketType.CombatCommand, new CombatCommandPacket
            {
                SequenceId = ++inst._localSeq,
                SenderPeerId = SessionRules.HostPeerId,
                ActionType = CombatActionType.AttemptRetreat
            }.Write);
            return true;
        }

        private static bool HeroStoryContinuePrefix()
        {
            var inst = Instance;
            if (inst == null || inst.IsApplyingRemote || !inst._net.IsPartnerConnected) return true;

            if (inst.ActiveShrineOwnerPeerId.HasValue && !inst.CanLocalPlayerActFor(inst.ActiveShrineHeroGuid))
            {
                inst._pushToast(ModLoc.T(
                    $"{inst._net.PartnerName} is playing this Shrine chapter",
                    $"Главу Святилища ведёт {inst._net.PartnerName}"));
                return false;
            }

            inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                IsRequestToHost = inst._net.IsGuest,
                ActionType = InnEconomyActionType.CloseSubScreen,
                ItemOrSkillId = "HeroStoryContinue"
            }.Write);
            return true;
        }
    }
}
