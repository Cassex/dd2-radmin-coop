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
        private string _lastVerifiedTurnKey = string.Empty;
        private float _lastBlockedToastAt;

        // Host-authoritative CombatScenario & BattleTurnOrder state for Guest
        private JObject _pendingHostScenarioBundle;
        private GameTypeMgr _deferredScenarioMgr;
        private CombatScenarioData _deferredScenarioFallback;
        private bool _deferredScenarioIsLoad;
        private float _deferredScenarioSince;
        private bool _bypassScenarioPrefix;

        private int _pendingTurnOrderRound = -1;
        private JObject _pendingTurnOrderJson;
        private JObject _pendingTurnOrderRngJson;
        private int _lastAppliedTurnOrderRound = -1;
        private float _guestWaitingTurnOrderSince = -1f;

        private readonly Dictionary<string, JObject> _pendingTurnRngByKey = new Dictionary<string, JObject>();
        private string _lastAppliedTurnRngKey = string.Empty;
        private float _guestWaitingEnemyRngSince = -1f;
        private string _guestWaitingEnemyRngKey = string.Empty;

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
            _pendingTurnOrderJson = null;
            _pendingTurnOrderRngJson = null;
            _pendingTurnOrderRound = -1;
            _lastAppliedTurnOrderRound = -1;
            _guestWaitingTurnOrderSince = -1f;
            _pendingTurnRngByKey.Clear();
            _lastAppliedTurnRngKey = string.Empty;
            _guestWaitingEnemyRngSince = -1f;
            _guestWaitingEnemyRngKey = string.Empty;
            _lastVerifiedTurnKey = string.Empty;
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
                _pendingTurnOrderRound = round;
                if (parsed["turnOrder"] is JObject toObj)
                {
                    _pendingTurnOrderJson = toObj;
                    _pendingTurnOrderRngJson = parsed["rngBundle"] as JObject;
                }
                else
                {
                    _pendingTurnOrderJson = parsed;
                    _pendingTurnOrderRngJson = null;
                }
                _log.LogInfo($"[CombatSync] Получена очерёдность ходов Хоста (раунд {round}).");
                TryApplyPendingTurnOrder();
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
                    SendHostTurnOrderBundle(bto);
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
                _incomingQueue.Clear();
                _lastVerifiedTurnKey = string.Empty;
                _lastAppliedTurnOrderRound = -1;
                if (mode == GameModeType.DRIVING || mode == GameModeType.INN || mode == GameModeType.MAIN_MENU)
                {
                    ClearHeroShrineContext();
                }
                return;
            }

            if (!CombatBhv.HasInstance(false) || CombatBhv.Instance == null) return;

            TryApplyPendingTurnOrder();

            var combat = CombatBhv.Instance;
            int round = combat.CurrentRound;
            int turn = combat.CurrentTurn;
            string turnKey = $"{round}:{turn}";

            if (combat.CurrentBattleState == BattleState.IN_TURN_SELECT && turnKey != _lastVerifiedTurnKey)
            {
                _lastVerifiedTurnKey = turnKey;
                EnsurePartyOwnershipRegistered(combat);
                _softResync.ReportAndVerifyState($"combat-r{round}-t{turn}");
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

        private void TryApplyPendingTurnOrder()
        {
            if (!_net.IsGuest || _pendingTurnOrderJson == null) return;
            if (!CombatBhv.HasInstance(false) || CombatBhv.Instance == null) return;

            try
            {
                Battle battle = BattleFieldRef(CombatBhv.Instance);
                if (battle == null) return;

                BattleTurnOrder bto = BattleTurnOrderFieldRef(battle);
                if (bto == null) return;

                if (_pendingTurnOrderRound == _lastAppliedTurnOrderRound) return;

                bto.LoadFromJson(_pendingTurnOrderJson);
                if (_pendingTurnOrderRngJson != null)
                {
                    SoftJsonResyncService.ApplyRandomContainersJson(_pendingTurnOrderRngJson);
                }
                _lastAppliedTurnOrderRound = _pendingTurnOrderRound;
                _pendingTurnOrderJson = null;
                _pendingTurnOrderRngJson = null;
                _guestWaitingTurnOrderSince = -1f;

                // Refresh UI turn-order display if present
                foreach (var ui in UnityEngine.Object.FindObjectsOfType<BattleInfoUiBhv>())
                {
                    Traverse.Create(ui).Method("RefreshTurnOrder").GetValue();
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
                _ownership.AssignFromPartyOrder(guids, _getRules());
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
                    EventSkillSelectionChanged.Trigger(true, pkt.PerformerGuid, pkt.SkillId, false, false);
                    EventSelectActor.Trigger(pkt.TargetGuid, false);
                }
                else if (pkt.ActionType == CombatActionType.PassTurn)
                {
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

        private void SendHostTurnOrderBundle(BattleTurnOrder bto)
        {
            JToken json = bto.SaveToJson();
            if (json == null) return;

            int round = bto.GetRound();
            var bundle = new JObject
            {
                ["turnOrder"] = json,
                ["rngBundle"] = SoftJsonResyncService.CaptureRandomContainersJson()
            };
            byte[] compressed = SaveArchiveBundler.CompressUtf8(bundle.ToString(Newtonsoft.Json.Formatting.None));
            _net.SendReliable(PacketType.CombatTurnOrderSync, w =>
            {
                w.Put(round);
                w.PutBytesWithLength(compressed);
            });
            _log.LogInfo($"[CombatSync] Отправлена очерёдность ходов и RNG Хоста (раунд {round}, {compressed.Length} байт).");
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
            else if (inst._pendingTurnOrderJson != null)
            {
                inst.TryApplyPendingTurnOrder();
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
                    inst._net.SendReliable(PacketType.CombatTurnRngSync, w =>
                    {
                        w.Put(round);
                        w.Put(turn);
                        w.Put(actorGuid);
                        w.PutBytesWithLength(compressed);
                    });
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

                // 1) Before starting ANY new round on Guest (both BEFORE_TURN and START_TURN), wait up to 1.5s for Host's authoritative BattleTurnOrder!
                if ((cur == BattleState.BEFORE_TURN || cur == BattleState.START_TURN) && round > 0 && inst._lastAppliedTurnOrderRound < round)
                {
                    inst.TryApplyPendingTurnOrder();
                    if (inst._lastAppliedTurnOrderRound < round)
                    {
                        if (inst._guestWaitingTurnOrderSince < 0f) inst._guestWaitingTurnOrderSince = Time.unscaledTime;
                        if (Time.unscaledTime - inst._guestWaitingTurnOrderSince < 1.5f)
                        {
                            return false; // Pause state machine cleanly until Host's BattleTurnOrder arrives
                        }
                        inst._lastAppliedTurnOrderRound = round;
                        inst._guestWaitingTurnOrderSince = -1f;
                    }
                }

                // 2) Before an enemy turn calculates AI / damage / debuffs, wait up to 1.5s for Host's exact pre-turn RNG!
                if (cur == BattleState.START_TURN && CombatBhv.HasInstance(false) && CombatBhv.Instance != null)
                {
                    uint actorGuid = bto.GetCurrentActorActorGuid();
                    if (actorGuid != 0 && !IsHeroTeamActor(CombatBhv.Instance, actorGuid))
                    {
                        string key = $"{round}:{bto.GetTurn()}:{actorGuid}";
                        if (inst._lastAppliedTurnRngKey != key)
                        {
                            if (inst._pendingTurnRngByKey.TryGetValue(key, out JObject rngObj))
                            {
                                inst._pendingTurnRngByKey.Remove(key);
                                SoftJsonResyncService.ApplyRandomContainersJson(rngObj);
                                inst._lastAppliedTurnRngKey = key;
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
                                if (Time.unscaledTime - inst._guestWaitingEnemyRngSince < 1.5f)
                                {
                                    return false; // Wait briefly for Host's pre-enemy-turn RNG snapshot
                                }
                                inst._lastAppliedTurnRngKey = key;
                                inst._guestWaitingEnemyRngSince = -1f;
                            }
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
