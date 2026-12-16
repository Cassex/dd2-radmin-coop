using System;
using System.Collections.Generic;
using System.Reflection;
using Assets.Code.Actor;
using Assets.Code.Actor.Events;
using Assets.Code.Combat;
using Assets.Code.Combat.Events;
using Assets.Code.Game;
using Assets.Code.Story;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Core.Voting;
using Dd2RadminCoop.Plugin.Sync.Core;

namespace Dd2RadminCoop.Plugin.Sync.Combat
{
    public sealed class CombatAndShrineSyncController
    {
        public static CombatAndShrineSyncController Instance { get; private set; }

        private static readonly AccessTools.FieldRef<CombatBhv, Battle> BattleFieldRef =
            AccessTools.FieldRefAccess<CombatBhv, Battle>("m_Battle");

        private static readonly AccessTools.FieldRef<Battle, BattleTeams> BattleTeamsFieldRef =
            AccessTools.FieldRefAccess<Battle, BattleTeams>("m_BattleTeams");

        private readonly CoopNetworkTransport _net;
        private readonly HeroOwnershipRegistry _ownership;
        private readonly VoteCoordinator _votes;
        private readonly SoftJsonResyncService _softResync;
        private readonly Func<SessionRules> _getRules;
        private readonly Action<string> _pushToast;
        private readonly ManualLogSource _log;

        private readonly Queue<CombatCommandPacket> _incomingQueue = new Queue<CombatCommandPacket>();
        private bool _applyingRemote;
        private int _localSeq;
        private string _lastVerifiedTurnKey = string.Empty;
        private float _lastBlockedToastAt;

        public uint ActiveShrineHeroGuid { get; private set; }
        public byte? ActiveShrineOwnerPeerId { get; private set; }

        public CombatAndShrineSyncController(
            Harmony harmony,
            CoopNetworkTransport net,
            HeroOwnershipRegistry ownership,
            VoteCoordinator votes,
            SoftJsonResyncService softResync,
            Func<SessionRules> getRules,
            Action<string> pushToast,
            ManualLogSource log)
        {
            Instance = this;
            _net = net;
            _ownership = ownership;
            _votes = votes;
            _softResync = softResync;
            _getRules = getRules;
            _pushToast = pushToast;
            _log = log;

            _votes.VoteResolved += OnRetreatVoteResolved;
            InstallPatches(harmony);
        }

        private void InstallPatches(Harmony harmony)
        {
            PatchIfFound(harmony, typeof(BattleStateMachine), "HandleEventSelectActor", prefix: nameof(SelectActorPrefix));
            PatchIfFound(harmony, typeof(EventSkillTargetSelected), "Trigger", postfix: nameof(SkillTargetSelectedPostfix));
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
            _incomingQueue.Enqueue(pkt);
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
            if (mode != GameModeType.COMBAT && mode != GameModeType.HERO_STORY_INTRO)
            {
                _incomingQueue.Clear();
                _lastVerifiedTurnKey = string.Empty;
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

        private static bool SelectActorPrefix(EventSelectActor selectActorEvent)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected || selectActorEvent == null)
            {
                return true;
            }

            if (!selectActorEvent.m_IsUserInput) return true;
            if (Dd2RadminCoop.Plugin.UI.CoopInput.IsRightMouseHeld()) return false; // Right-click is tactical ping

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

        private static void SkillTargetSelectedPostfix(uint actorGuid, uint targetGuid, string skillId)
        {
            var inst = Instance;
            if (inst == null || inst._applyingRemote || !inst._net.IsPartnerConnected) return;
            if (!CombatBhv.HasInstance(false) || CombatBhv.Instance == null) return;
            if (!IsHeroTeamActor(CombatBhv.Instance, actorGuid)) return;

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
                Turn = combat.CurrentTurn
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
            if (!rules.EncounterVotingEnabled)
            {
                if (inst._net.IsGuest)
                {
                    inst._pushToast("Решение об отступлении принимает Хост!");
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

            if (inst._net.IsHost)
            {
                var snap = inst._votes.OpenDecision(VoteCategory.Retreat, "combat-retreat", 2, rules);
                inst._net.SendReliable(PacketType.VoteOpened, snap.Write);
                var status = inst._votes.SubmitClick(SessionRules.HostPeerId, 0, rules, true, out var res);
                if (status == VoteSubmitStatus.RecordedWaitingPartner)
                {
                    inst._net.SendReliable(PacketType.VoteStateUpdated, inst._votes.ActiveVote.Write);
                    inst._pushToast("Открыто голосование: Отступить из боя? (ЛКМ в HUD)");
                }
                else if (res != null)
                {
                    inst._net.SendReliable(PacketType.VoteResolved, res.Write);
                }
            }
            else
            {
                inst._net.SendReliable(PacketType.VoteClickSubmitted, w =>
                {
                    w.Put((byte)VoteCategory.Retreat);
                    w.Put(0);
                });
                inst._pushToast("Запрос на голосование об отступлении отправлен Хосту");
            }

            return false;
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
