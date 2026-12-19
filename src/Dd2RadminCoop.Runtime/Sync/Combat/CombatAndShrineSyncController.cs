using System;
using System.Collections.Generic;
using System.Reflection;
using Assets.Code.Actor;
using Assets.Code.Actor.Events;
using Assets.Code.Combat;
using Assets.Code.Combat.Events;
using Assets.Code.Game;
using Assets.Code.Story;
using Assets.Code.UI;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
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
        private bool _applyingRemote;
        private int _localSeq;
        private int _lastVerifiedRound = -1;
        private int _lastVerifiedTurn = -1;
        private uint _lastCombatEnemySig;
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
        private int _lastAppliedTurnRngRound = -1;
        private int _lastAppliedTurnRngTurn = -1;
        private uint _lastAppliedTurnRngActorGuid;
        private float _guestWaitingEnemyRngSince = -1f;
        private string _guestWaitingEnemyRngKey = string.Empty;

        // Cached Host pre-START_TURN RNG so late-joining/checkpoint-loading Guests replay the EXACT same START_TURN roll
        private int _lastHostStartTurnRound = -1;
        private int _lastHostStartTurnTurn = -1;
        private uint _lastHostStartTurnActorGuid;
        private byte[] _lastHostStartTurnRngCompressed;

        public uint ActiveShrineHeroGuid { get; private set; }
        public byte? ActiveShrineOwnerPeerId { get; private set; }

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
                _log.LogWarning($"[CombatSync] Метод {t.Name}.{method} не найден.");
                return;
            }
            harmony.Patch(
                mi,
                prefix: prefix != null ? new HarmonyMethod(typeof(CombatAndShrineSyncController), prefix) : null,
                postfix: postfix != null ? new HarmonyMethod(typeof(CombatAndShrineSyncController), postfix) : null);
        }

        public void ResetCombatSyncState()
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
            _lastAppliedTurnRngRound = -1;
            _lastAppliedTurnRngTurn = -1;
            _lastAppliedTurnRngActorGuid = 0;
            _guestWaitingEnemyRngSince = -1f;
            _guestWaitingEnemyRngKey = string.Empty;
            _lastHostStartTurnRound = -1;
            _lastHostStartTurnTurn = -1;
            _lastHostStartTurnActorGuid = 0;
            _lastHostStartTurnRngCompressed = null;
            _lastVerifiedRound = -1;
            _lastVerifiedTurn = -1;
            _lastCombatEnemySig = 0;
            _softResync?.Reset();
        }

        private void ResetWaveSyncState(bool clearPendingIncoming = true)
        {
            _incomingQueue.Clear();
            if (clearPendingIncoming)
            {
                _pendingTurnOrderByRound.Clear();
                _pendingTurnOrderRngByRound.Clear();
                _pendingTurnRngByKey.Clear();
            }
            _lastAppliedTurnOrderRound = -1;
            _guestWaitingTurnOrderSince = -1f;
            _guestWaitingTurnOrderRound = -1;
            _lastAppliedTurnRngRound = -1;
            _lastAppliedTurnRngTurn = -1;
            _lastAppliedTurnRngActorGuid = 0;
            _guestWaitingEnemyRngSince = -1f;
            _guestWaitingEnemyRngKey = string.Empty;
            _lastHostStartTurnRound = -1;
            _lastHostStartTurnTurn = -1;
            _lastHostStartTurnActorGuid = 0;
            _lastHostStartTurnRngCompressed = null;
            _lastVerifiedRound = -1;
            _lastVerifiedTurn = -1;
            _lastCombatEnemySig = 0;
            _softResync?.Reset();
        }

        private static uint GetCombatEnemySignature(CombatBhv combat)
        {
            if (combat == null) return 0u;
            try
            {
                Battle battle = BattleFieldRef(combat);
                BattleTeams teams = battle != null ? BattleTeamsFieldRef(battle) : null;
                Team enemyTeam = teams?.GetTeam(BattleTeams.ENEMY_TEAM_INDEX);
                if (enemyTeam?.Actors == null) return 0u;
                uint minGuid = uint.MaxValue;
                foreach (var a in enemyTeam.Actors)
                {
                    if (a != null && a.ActorGuid != 0 && a.ActorGuid < minGuid)
                    {
                        minGuid = a.ActorGuid;
                    }
                }
                return minGuid == uint.MaxValue ? 0u : minGuid;
            }
            catch
            {
                return 0u;
            }
        }

        public void BeginHeroShrineForActor(uint heroActorGuid)
        {
            ActiveShrineHeroGuid = heroActorGuid;
            if (heroActorGuid != 0)
            {
                ActiveShrineOwnerPeerId = _ownership.GetOwnerOrDefault(heroActorGuid, SessionRules.HostPeerId);
                string who = ActiveShrineOwnerPeerId == _net.LocalPeerId ? "Вы проходите" : $"{_net.PartnerName} проходит";
                _pushToast($"Святилище Размышлений: {who} главу своего героя!");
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
                var rules = _getRules();
                if (!rules.CanTriggerKeyDecision(SessionRules.GuestPeerId))
                {
                    _net.SendReliable(PacketType.ToastNotice, w => w.Put("В этом режиме отступление запускает Хост"));
                    return;
                }
                if (!_arbiter.TryClaim("combat-retreat", Time.unscaledTime, 2.0)) return;

                _net.SendReliable(PacketType.CombatCommand, new CombatCommandPacket
                {
                    SequenceId = ++_localSeq,
                    SenderPeerId = pkt.SenderPeerId,
                    ActionType = CombatActionType.AttemptRetreat
                }.Write);
                ExecuteLocalRetreat();
                return;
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
                _log.LogInfo($"[CombatSync] Получен авторитетный сценарий боя Хоста ({compressedPayload.Length} байт).");
                CoopDiagLog.Write("SCENARIO_IN", $"bytes={compressedPayload.Length}");

                if (_deferredScenarioMgr != null)
                {
                    ExecuteDeferredGuestScenario(_pendingHostScenarioBundle);
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[CombatSync] Ошибка разбора CombatScenarioSync: {ex}");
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
                _log.LogInfo($"[CombatSync] Получена очерёдность ходов Хоста (раунд {round}).");
                CoopDiagLog.Write("TURN_ORDER_IN", $"round={round} bytes={compressedPayload.Length} hasRng={_pendingTurnOrderRngByRound[round] != null} (queued, will apply safely at BEFORE_TURN/START_TURN)");
                // CRITICAL: Do NOT apply immediately if Guest is still finishing the previous round's animation/END_TURN,
                // otherwise bto.LoadFromJson resets m_CurrentTurn=0 and END_TURN's IncrementTurn() skips t=0!
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[CombatSync] Ошибка разбора CombatTurnOrderSync: {ex}");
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
                CoopDiagLog.Write("TURN_RNG_IN", $"key={key} bytes={compressedRng.Length}");
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[CombatSync] Ошибка разбора CombatTurnRngSync: {ex.Message}");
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
                if (_lastHostStartTurnRngCompressed != null && _lastHostStartTurnRngCompressed.Length > 0)
                {
                    int r = _lastHostStartTurnRound;
                    int t = _lastHostStartTurnTurn;
                    uint g = _lastHostStartTurnActorGuid;
                    byte[] rngBytes = _lastHostStartTurnRngCompressed;
                    _net.SendReliable(PacketType.CombatTurnRngSync, w =>
                    {
                        w.Put(r);
                        w.Put(t);
                        w.Put(g);
                        w.PutBytesWithLength(rngBytes);
                    });
                    CoopDiagLog.Write("TURN_RNG_RESEND", $"key={r}:{t}:{g} bytes={rngBytes.Length} (pre-START_TURN snapshot for checkpoint load)");
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[CombatSync] Ошибка принудительной отправки снимка боя: {ex.Message}");
            }
        }

        public void ApplyRemoteShrineContinue()
        {
            var story = UnityEngine.Object.FindObjectOfType<HeroStoryIntroPresentationBhv>();
            if (story == null) return;

            _applyingRemote = true;
            try
            {
                story.OnContinuePressed();
            }
            finally
            {
                _applyingRemote = false;
            }
        }

        public void Tick(GameModeType mode)
        {
            // Safety fallback if Guest deferred SetCombatScenario waiting for Host packet > 2.5s
            if (_deferredScenarioMgr != null && Time.unscaledTime - _deferredScenarioSince > 2.5f)
            {
                _log.LogWarning("[CombatSync] Таймаут ожидания сценария боя Хоста — запускаем локальный резерв.");
                ExecuteDeferredGuestScenario(_pendingHostScenarioBundle);
            }

            if (mode != GameModeType.COMBAT && mode != GameModeType.HERO_STORY_INTRO)
            {
                if (_lastVerifiedRound != -1 || _lastAppliedTurnOrderRound != -1 || _lastCombatEnemySig != 0)
                {
                    ResetWaveSyncState();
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
            uint enemySig = GetCombatEnemySignature(combat);

            // Detect multi-wave transitions (e.g. Lair Wave 1 -> Wave 2 -> Wave 3) where mode stays COMBAT
            if (enemySig != 0 && _lastCombatEnemySig != 0 && enemySig != _lastCombatEnemySig)
            {
                _log.LogInfo($"[CombatSync] Обнаружена новая волна боя (enemySig {_lastCombatEnemySig} -> {enemySig}) — сброс буферов раунда и дайджестов.");
                _lastVerifiedRound = -1;
                _lastVerifiedTurn = -1;
                _softResync.Reset();
            }
            if (enemySig != 0)
            {
                _lastCombatEnemySig = enemySig;
            }

            if (combat.CurrentBattleState == BattleState.IN_TURN_SELECT && (round != _lastVerifiedRound || turn != _lastVerifiedTurn))
            {
                _lastVerifiedRound = round;
                _lastVerifiedTurn = turn;
                EnsurePartyOwnershipRegistered(combat);
                if (CoopDiagLog.IsEnabled)
                {
                    uint curActor = combat.GetCurrentActorGuid();
                    CoopDiagLog.Write("IN_TURN_SELECT", $"e={enemySig} r={round} t={turn} actor={curActor} isHero={IsHeroTeamActor(combat, curActor)} {CoopDiagLog.BuildRngSummary()} all={CoopDiagLog.BuildActorsSummary(SoftJsonResyncService.GetAllSyncableActors())}");
                }
                // Include enemySig so digests from a previous battle or Lair wave can NEVER collide with a new battle!
                _softResync.ReportAndVerifyState($"combat-e{enemySig}-r{round}-t{turn}");
            }

            if (_incomingQueue.Count == 0) return;

            var next = _incomingQueue.Peek();
            if (next.ActionType == CombatActionType.AttemptRetreat)
            {
                _incomingQueue.Dequeue();
                ExecuteLocalRetreat();
                return;
            }

            if (combat.CurrentBattleState != BattleState.IN_TURN_SELECT) return;

            uint currentActor = combat.GetCurrentActorGuid();
            if (next.PerformerGuid != 0 && currentActor != 0 && currentActor != next.PerformerGuid)
            {
                return;
            }

            _incomingQueue.Dequeue();
            ApplyRemoteCombatPacket(next);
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
                _log.LogWarning($"[CombatSync] Ошибка отложенного запуска SetCombatScenario: {ex}");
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
                        _log.LogInfo("[CombatSync] Применён точный состав врагов и RNG Хоста перед созданием боя.");
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[CombatSync] Ошибка применения предбоевого состояния Хоста: {ex}");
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
                _log.LogInfo($"[CombatSync] Очерёдность ходов синхронизирована с Хостом (раунд {_lastAppliedTurnOrderRound}).");
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[CombatSync] Ошибка применения BattleTurnOrder: {ex.Message}");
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
                return "Ход врага";
            }
            return CanLocalPlayerActFor(current) ? "Ваш ход" : $"Ход: {_net.PartnerName}";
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
            _applyingRemote = true;
            try
            {
                if (pkt.RngBundleCompressed != null && pkt.RngBundleCompressed.Length > 0)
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
                        _log.LogWarning($"[CombatSync] Ошибка применения pre-skill RNG: {ex.Message}");
                    }
                }

                if (pkt.ActionType == CombatActionType.UseSkillOrItem)
                {
                    if (CoopDiagLog.IsEnabled)
                    {
                        CoopDiagLog.Write("SKILL_REMOTE", $"r={pkt.Round} t={pkt.Turn} actor={pkt.PerformerGuid} target={pkt.TargetGuid} skill={pkt.SkillId} rngBytes={(pkt.RngBundleCompressed != null ? pkt.RngBundleCompressed.Length : 0)} {CoopDiagLog.BuildRngSummary()}");
                    }
                    EventSkillSelectionChanged.Trigger(true, pkt.PerformerGuid, pkt.SkillId, false, false);
                    EventSelectActor.Trigger(pkt.TargetGuid, false);
                }
                else if (pkt.ActionType == CombatActionType.PassTurn)
                {
                    CoopDiagLog.Write("PASS_REMOTE", $"r={pkt.Round} t={pkt.Turn} actor={pkt.PerformerGuid}");
                    EventBattlePass.Trigger(pkt.PerformerGuid);
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[CombatSync] Ошибка воспроизведения хода {pkt.ActionType}: {ex}");
            }
            finally
            {
                _applyingRemote = false;
            }
        }

        private void ExecuteLocalRetreat()
        {
            _applyingRemote = true;
            try
            {
                EventBattleRetreat.Trigger(false);
            }
            finally
            {
                _applyingRemote = false;
            }
        }

        private void OnRetreatVoteResolved(VoteResolution res)
        {
            if (res == null || res.Category != VoteCategory.Retreat) return;
            if (res.WinningOption == 0)
            {
                _pushToast(res.WasCoinFlip ? "Монетка 50/50 решила: Отступаем из боя!" : "Принято решение отступить из боя!");
                ExecuteLocalRetreat();
            }
            else
            {
                _pushToast(res.WasCoinFlip ? "Монетка 50/50 решила: Остаёмся в бою!" : "Отступление отменено — продолжаем бой!");
            }
        }

        private void NotifyTurnOwnedByPartner()
        {
            if (Time.unscaledTime - _lastBlockedToastAt < 2.0f) return;
            _lastBlockedToastAt = Time.unscaledTime;
            _pushToast($"Сейчас ход героя {_net.PartnerName} (ПКМ — тактический пинг, осмотр статов открыт)");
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
                    inst._log.LogInfo($"[CombatSync] Отправлен сценарий боя Хоста ({compressed.Length} байт, NextActorGuid={bundle["nextActorGuid"]}).");
                    if (CoopDiagLog.IsEnabled)
                    {
                        CoopDiagLog.Write("SCENARIO_OUT", $"bytes={compressed.Length} {CoopDiagLog.BuildRngSummary()}");
                    }
                }
                catch (Exception ex)
                {
                    inst._log.LogWarning($"[CombatSync] Ошибка отправки CombatScenarioSync: {ex}");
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
            inst._log.LogInfo("[CombatSync] Гость ожидает точный состав врагов от Хоста...");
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
            _log.LogInfo($"[CombatSync] Отправлена очерёдность ходов и RNG Хоста (раунд {round}, {compressed.Length} байт).");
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
                    inst._log.LogWarning($"[CombatSync] Ошибка отправки BattleTurnOrder: {ex.Message}");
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
            if (inst == null || !inst._net.IsPartnerConnected || __instance == null) return;

            if (inst._net.IsHost && enterState == BattleState.START_TURN)
            {
                try
                {
                    BattleTurnOrder bto = BsmTurnOrderRef(__instance);
                    if (bto == null) return;
                    int round = bto.GetRound();
                    int turn = bto.GetTurn();
                    uint actorGuid = bto.GetCurrentActorActorGuid();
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
                catch (Exception ex)
                {
                    inst._log.LogWarning($"[CombatSync] Ошибка отправки CombatTurnRngSync: {ex.Message}");
                }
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

                int round = bto.GetRound();

                // 1) Before starting ANY new round on Guest (both BEFORE_TURN and START_TURN), wait up to 3.5s for Host's authoritative BattleTurnOrder!
                if ((cur == BattleState.BEFORE_TURN || cur == BattleState.START_TURN) && round > 0 && inst._lastAppliedTurnOrderRound < round)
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
                            return false; // Pause state machine cleanly until Host's BattleTurnOrder arrives
                        }
                        string pendingKeys = string.Join(",", inst._pendingTurnOrderByRound.Keys);
                        CoopDiagLog.Write("WAIT_TIMEOUT", $"TurnOrder r={round} t={bto.GetTurn()} timed out after 3500ms at state={cur} pending=[{pendingKeys}]");
                        inst._lastAppliedTurnOrderRound = round;
                        inst._guestWaitingTurnOrderSince = -1f;
                        inst._guestWaitingTurnOrderRound = -1;
                    }
                }

                // 2) Before ANY turn (both hero AND enemy) runs START_TURN effects (quirks, light/darkness, blind, AI),
                //    wait up to 3.5s for Host's exact pre-START_TURN RNG snapshot!
                if (cur == BattleState.START_TURN && CombatBhv.HasInstance(false) && CombatBhv.Instance != null)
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
                                return false; // Wait briefly for Host's pre-START_TURN RNG snapshot
                            }
                            CoopDiagLog.Write("WAIT_TIMEOUT", $"TurnRng key={key} timed out after 3500ms");
                            inst._lastAppliedTurnRngRound = round;
                            inst._lastAppliedTurnRngTurn = turn;
                            inst._lastAppliedTurnRngActorGuid = actorGuid;
                            inst._guestWaitingEnemyRngSince = -1f;
                        }
                    }
                }
            }
            catch
            {
            }

            return true;
        }

        private static bool SelectActorPrefix(EventSelectActor selectActorEvent)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || selectActorEvent == null)
            {
                return true;
            }

            if (!selectActorEvent.m_IsUserInput) return true;
            if (CoopInput.IsRightMouseHeld()) return false;

            if (!CombatBhv.HasInstance(false) || CombatBhv.Instance == null) return true;
            uint currentGuid = CombatBhv.Instance.GetCurrentActorGuid();
            if (currentGuid == 0 || !IsHeroTeamActor(CombatBhv.Instance, currentGuid)) return true;

            if (!inst.CanLocalPlayerActFor(currentGuid))
            {
                inst.NotifyTurnOwnedByPartner();
                return false;
            }

            return true;
        }

        private static void SkillTargetSelectedPrefix(uint actorGuid, uint targetGuid, string skillId)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return;
            if (!CombatBhv.HasInstance(false) || CombatBhv.Instance == null) return;
            if (!IsHeroTeamActor(CombatBhv.Instance, actorGuid)) return;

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
        }

        private static bool BattlePassPrefix(EventBattlePass battlePassEvent)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || battlePassEvent == null)
            {
                return true;
            }

            uint guid = battlePassEvent.m_ActorGuid;
            if (CombatBhv.HasInstance(false) && IsHeroTeamActor(CombatBhv.Instance, guid))
            {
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
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            var rules = inst._getRules();
            if (inst._net.IsGuest)
            {
                if (!rules.CanTriggerKeyDecision(SessionRules.GuestPeerId))
                {
                    inst._pushToast("В этом режиме решение об отступлении принимает Хост!");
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
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return true;

            if (inst.ActiveShrineOwnerPeerId.HasValue && !inst.CanLocalPlayerActFor(inst.ActiveShrineHeroGuid))
            {
                inst._pushToast($"Главу Святилища ведёт {inst._net.PartnerName}");
                return false;
            }

            inst._net.SendReliable(PacketType.InnAndEconomyCommand, new InnEconomyCommandPacket
            {
                SenderPeerId = inst._net.LocalPeerId,
                ActionType = InnEconomyActionType.CloseSubScreen,
                ItemOrSkillId = "HeroStoryContinue"
            }.Write);
            return true;
        }
    }
}
