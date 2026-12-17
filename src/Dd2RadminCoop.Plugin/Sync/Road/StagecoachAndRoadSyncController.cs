using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Assets.Code.Events;
using Assets.Code.Game;
using Assets.Code.Game.Physics;
using Assets.Code.Game.StageCoach;
using Assets.Code.Map.Events;
using Assets.Code.Map.RoadEvents;
using Assets.Code.UI;
using Assets.Code.UI.Banter;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Core.Voting;
using Dd2RadminCoop.Plugin.Sync.Core;
using Dd2RadminCoop.Plugin.UI;

namespace Dd2RadminCoop.Plugin.Sync.Road
{
    public sealed class StagecoachAndRoadSyncController
    {
        public static StagecoachAndRoadSyncController Instance { get; private set; }

        private static readonly AccessTools.FieldRef<DrivingSimulationBhv, bool> UpdateBanterRef =
            AccessTools.FieldRefAccess<DrivingSimulationBhv, bool>("m_updateBanter");

        private static readonly AccessTools.FieldRef<RoadIndicatorUIBhv, int> OptionIndexRef =
            AccessTools.FieldRefAccess<RoadIndicatorUIBhv, int>("m_intersectionOptionIndex");

        private static readonly AccessTools.FieldRef<RoadEventBhv, Collider> FirstColliderRef =
            AccessTools.FieldRefAccess<RoadEventBhv, Collider>("m_firstCollider");

        private readonly CoopNetworkTransport _net;
        private readonly FirstWinsArbiter _arbiter;
        private readonly SoftJsonResyncService _softResync;
        private readonly Func<SessionRules> _getRules;
        private readonly Action _broadcastRules;
        private readonly Action<string> _pushToast;
        private readonly ManualLogSource _log;

        private static readonly MethodInfo RunInteractionSequenceMethod =
            AccessTools.Method(typeof(RoadEventBhv), "RunInteractionSequence");

        private uint _coachSeq;
        private float _nextCoachSendTime;
        private CoachTransformPacket? _targetCoachState;
        private uint _lastAppliedCoachSeq;
        private bool _wasDriverLastTick = true;

        private bool _applyingForkDecision;
        private bool _applyingPartyOrder;
        private bool _forcingRoadEvent;
        private int _reachedNodeCounter;

        public bool IsLocalPlayerDriver
        {
            get
            {
                if (!_net.IsPartnerConnected) return true;
                var rules = _getRules();
                return rules == null || rules.DriverPeerId == _net.LocalPeerId;
            }
        }

        public StagecoachAndRoadSyncController(
            Harmony harmony,
            CoopNetworkTransport net,
            FirstWinsArbiter arbiter,
            SoftJsonResyncService softResync,
            Func<SessionRules> getRules,
            Action broadcastRules,
            Action<string> pushToast,
            ManualLogSource log)
        {
            Instance = this;
            _net = net;
            _arbiter = arbiter;
            _softResync = softResync;
            _getRules = getRules;
            _broadcastRules = broadcastRules;
            _pushToast = pushToast;
            _log = log;

            InstallPatches(harmony);
        }

        private void InstallPatches(Harmony harmony)
        {
            try
            {
                EventManager.AddListener<EventIntersectionCalculatedChoices>(OnIntersectionChoicesCalculated, false, 0);
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[RoadSync] Не удалось подписаться на EventIntersectionCalculatedChoices: {ex.Message}");
            }

            PatchIfFound(harmony, typeof(StageCoachVehicleControlBhv), "FixedUpdate", prefix: nameof(VehicleFixedUpdatePrefix));
            PatchIfFound(harmony, typeof(RoadIndicatorUIBhv), "OnClick", prefix: nameof(RoadIndicatorClickPrefix));
            PatchIfFound(harmony, typeof(RoadIndicatorUIBhv), "HandleInputSelection", prefix: nameof(RoadIndicatorInputPrefix));
            PatchIfFound(harmony, typeof(DrivingSimulationBhv), "OnReachedNode", postfix: nameof(OnReachedNodePostfix));
            PatchIfFound(harmony, typeof(RoadEventBhv), "Update", prefix: nameof(RoadEventUpdatePrefix));
            PatchIfFound(harmony, typeof(RoadEventBhv), "RunInteractionSequence", prefix: nameof(RoadEventSequencePrefix));
            PatchIfFound(harmony, typeof(HeroRibbonContainerBhv), "OnHeroRibbonRelease", postfix: nameof(OnHeroRibbonReleasePostfix));
        }

        private void PatchIfFound(Harmony harmony, Type t, string method, string prefix = null, string postfix = null)
        {
            MethodInfo mi = AccessTools.Method(t, method);
            if (mi == null) return;
            harmony.Patch(
                mi,
                prefix: prefix != null ? new HarmonyMethod(typeof(StagecoachAndRoadSyncController), prefix) : null,
                postfix: postfix != null ? new HarmonyMethod(typeof(StagecoachAndRoadSyncController), postfix) : null);
        }

        public void OnDriverChangedLocally()
        {
            bool amDriver = IsLocalPlayerDriver;
            _wasDriverLastTick = amDriver;
            if (amDriver)
            {
                _targetCoachState = null;
            }
            var vehicle = UnityEngine.Object.FindObjectOfType<StageCoachVehicleControlBhv>();
            if (vehicle != null)
            {
                vehicle.SetInputBlockingControlReason(amDriver ? null : "COOP_PASSENGER");
                if (vehicle.VehicleRigidbody != null)
                {
                    vehicle.VehicleRigidbody.isKinematic = !amDriver && _net.IsPartnerConnected;
                }
            }
            _log.LogInfo($"[RoadSync] Статус водителя обновлён: IsLocalPlayerDriver={amDriver}");
        }

        public void RequestToggleDriver()
        {
            if (!_net.IsPartnerConnected) return;

            if (_net.IsHost)
            {
                var rules = _getRules();
                rules.DriverPeerId = rules.DriverPeerId == SessionRules.HostPeerId
                    ? SessionRules.GuestPeerId
                    : SessionRules.HostPeerId;
                OnDriverChangedLocally();
                _broadcastRules?.Invoke();
                string who = rules.DriverPeerId == SessionRules.HostPeerId ? _net.LocalPlayerName : _net.PartnerName;
                _log.LogInfo($"[RoadSync] Руль передан -> {who} (DriverPeerId={rules.DriverPeerId})");
                _pushToast($"За рулём дилижанса теперь: {who}");
            }
            else
            {
                _log.LogInfo("[RoadSync] Гость запросил передачу/возврат руля у Хоста.");
                _net.SendReliable(PacketType.DriverTransferRequest);
            }
        }

        public void OnDriverTransferRequestedByGuest()
        {
            if (!_net.IsHost) return;
            RequestToggleDriver();
        }

        public void OnCoachTransformReceived(CoachTransformPacket pkt)
        {
            if (IsLocalPlayerDriver) return;
            if (pkt.Sequence <= _lastAppliedCoachSeq && _lastAppliedCoachSeq - pkt.Sequence < 100000) return;
            _lastAppliedCoachSeq = pkt.Sequence;
            _targetCoachState = pkt;
        }

        public void OnRoadEventPacketReceived(string roadEventId, float posX, float posZ)
        {
            if (IsLocalPlayerDriver || string.IsNullOrEmpty(roadEventId)) return;

            try
            {
                Vector3 refPos = new Vector3(posX, 0f, posZ);
                RoadEventBhv best = null;
                float bestDist = float.MaxValue;

                foreach (var ev in UnityEngine.Object.FindObjectsOfType<RoadEventBhv>())
                {
                    if (ev == null || !string.Equals(ev.RoadEventId, roadEventId, StringComparison.Ordinal)) continue;
                    float d = Vector2.Distance(new Vector2(ev.transform.position.x, ev.transform.position.z), new Vector2(refPos.x, refPos.z));
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = ev;
                    }
                }

                if (best != null && RunInteractionSequenceMethod != null)
                {
                    _forcingRoadEvent = true;
                    try
                    {
                        Collider col = FirstColliderRef(best);
                        var routine = RunInteractionSequenceMethod.Invoke(best, new object[] { col }) as System.Collections.IEnumerator;
                        if (routine != null)
                        {
                            best.StartCoroutine(routine);
                        }
                    }
                    finally
                    {
                        _forcingRoadEvent = false;
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[RoadSync] Ошибка применения дорожного события '{roadEventId}': {ex.Message}");
            }
        }

        public void Tick(GameModeType mode)
        {
            if (mode != GameModeType.DRIVING)
            {
                _targetCoachState = null;
                return;
            }

            if (!_net.IsPartnerConnected)
            {
                RestoreLocalDrivingIfBlocked();
                return;
            }

            // Disable autonomous banter/stress drift timer on Guest; Host is authoritative
            var sim = UnityEngine.Object.FindObjectOfType<DrivingSimulationBhv>();
            if (sim != null && _net.IsGuest)
            {
                UpdateBanterRef(sim) = false;
            }

            var vehicle = UnityEngine.Object.FindObjectOfType<StageCoachVehicleControlBhv>();
            if (vehicle == null) return;

            bool amDriver = IsLocalPlayerDriver;
            if (amDriver != _wasDriverLastTick)
            {
                OnDriverChangedLocally();
            }

            if (amDriver && Time.unscaledTime >= _nextCoachSendTime)
            {
                _nextCoachSendTime = Time.unscaledTime + 0.05f; // 20 Hz telemetry
                Transform rootTr = vehicle.VehicleRigidbody != null ? vehicle.VehicleRigidbody.transform : vehicle.transform;
                Vector3 p = rootTr.position;
                Quaternion r = rootTr.rotation;
                Vector3 v = vehicle.VehicleRigidbody != null ? vehicle.VehicleRigidbody.velocity : Vector3.zero;

                GameObject wagonObj = vehicle.GetCoachGObj();
                bool hasWagon = wagonObj != null && wagonObj.transform != rootTr;
                Vector3 wp = hasWagon ? wagonObj.transform.position : Vector3.zero;
                Quaternion wr = hasWagon ? wagonObj.transform.rotation : Quaternion.identity;

                _net.SendSequencedCoach(new CoachTransformPacket
                {
                    Sequence = ++_coachSeq,
                    PosX = p.x,
                    PosY = p.y,
                    PosZ = p.z,
                    RotX = r.x,
                    RotY = r.y,
                    RotZ = r.z,
                    RotW = r.w,
                    WagonPosX = wp.x,
                    WagonPosY = wp.y,
                    WagonPosZ = wp.z,
                    WagonRotX = wr.x,
                    WagonRotY = wr.y,
                    WagonRotZ = wr.z,
                    WagonRotW = wr.w,
                    VelX = v.x,
                    VelY = v.y,
                    VelZ = v.z,
                    HasWagon = hasWagon,
                    IsMovingForward = vehicle.GetAlwaysMoveForward()
                });
            }
        }

        private void ApplyPassengerCoachInFixedUpdate(StageCoachVehicleControlBhv vehicle)
        {
            if (vehicle == null) return;
            vehicle.SetInputBlockingControlReason("COOP_PASSENGER");

            if (!_targetCoachState.HasValue) return;
            var t = _targetCoachState.Value;

            Vector3 targetPos = new Vector3(t.PosX, t.PosY, t.PosZ);
            Quaternion targetRot = new Quaternion(t.RotX, t.RotY, t.RotZ, t.RotW);
            Vector3 targetVel = new Vector3(t.VelX, t.VelY, t.VelZ);

            Rigidbody rb = vehicle.VehicleRigidbody;
            Transform rootTr = rb != null ? rb.transform : vehicle.transform;
            float dist = Vector3.Distance(rootTr.position, targetPos);
            float alpha = Mathf.Clamp01(Time.fixedDeltaTime * 16f);

            if (rb != null)
            {
                rb.isKinematic = true;
                if (dist > 6f)
                {
                    rb.position = targetPos;
                    rb.rotation = targetRot;
                    rootTr.SetPositionAndRotation(targetPos, targetRot);
                }
                else
                {
                    rb.MovePosition(Vector3.Lerp(rb.position, targetPos, alpha));
                    rb.MoveRotation(Quaternion.Slerp(rb.rotation, targetRot, alpha));
                }
            }
            else
            {
                if (dist > 6f)
                {
                    rootTr.SetPositionAndRotation(targetPos, targetRot);
                }
                else
                {
                    rootTr.position = Vector3.Lerp(rootTr.position, targetPos, alpha);
                    rootTr.rotation = Quaternion.Slerp(rootTr.rotation, targetRot, alpha);
                }
            }

            if (t.HasWagon)
            {
                GameObject wagonObj = vehicle.GetCoachGObj();
                if (wagonObj != null && wagonObj.transform != rootTr)
                {
                    Vector3 wPos = new Vector3(t.WagonPosX, t.WagonPosY, t.WagonPosZ);
                    Quaternion wRot = new Quaternion(t.WagonRotX, t.WagonRotY, t.WagonRotZ, t.WagonRotW);
                    if (Vector3.Distance(wagonObj.transform.position, wPos) > 6f)
                    {
                        wagonObj.transform.SetPositionAndRotation(wPos, wRot);
                    }
                    else
                    {
                        wagonObj.transform.position = Vector3.Lerp(wagonObj.transform.position, wPos, alpha);
                        wagonObj.transform.rotation = Quaternion.Slerp(wagonObj.transform.rotation, wRot, alpha);
                    }
                }
            }
        }

        private void RestoreLocalDrivingIfBlocked()
        {
            if (!_wasDriverLastTick)
            {
                _wasDriverLastTick = true;
                var vehicle = UnityEngine.Object.FindObjectOfType<StageCoachVehicleControlBhv>();
                if (vehicle != null)
                {
                    vehicle.SetInputBlockingControlReason(null);
                    if (vehicle.VehicleRigidbody != null)
                    {
                        vehicle.VehicleRigidbody.isKinematic = false;
                    }
                }
            }
        }

        private void OnIntersectionChoicesCalculated(EventIntersectionCalculatedChoices evt)
        {
            // No voting popup in v1.2.0: both players can select road forks via background first-wins
        }

        public void HandleLocalForkOptionClicked(int optionIndex)
        {
            if (!_net.IsPartnerConnected) return;

            if (_net.IsHost)
            {
                ResolveForkFirstWinsOnHost(optionIndex, SessionRules.HostPeerId);
            }
            else
            {
                _net.SendReliable(PacketType.VoteClickSubmitted, w =>
                {
                    w.Put((byte)VoteCategory.RoadFork);
                    w.Put(optionIndex);
                });
            }
        }

        public void OnGuestForkRequestReceived(int optionIndex)
        {
            if (!_net.IsHost || !_net.IsPartnerConnected) return;
            ResolveForkFirstWinsOnHost(optionIndex, SessionRules.GuestPeerId);
        }

        public void OnForkDecisionCommitted(int winningOptionIndex)
        {
            ApplyForkSelectionInGame(winningOptionIndex);
        }

        private void ResolveForkFirstWinsOnHost(int optionIndex, byte initiatorPeerId)
        {
            string key = $"fork-{_reachedNodeCounter}";
            if (!_arbiter.TryClaim(key, Time.unscaledTime, 1.5))
            {
                if (initiatorPeerId == SessionRules.GuestPeerId)
                {
                    _net.SendReliable(PacketType.ToastNotice, w => w.Put("Дорога на развилке уже выбрана"));
                }
                return;
            }

            var res = new VoteResolution
            {
                Category = VoteCategory.RoadFork,
                ContextKey = key,
                WinningOption = optionIndex,
                Reason = VoteResolutionReason.HostDirectChoice
            };

            _net.SendReliable(PacketType.VoteResolved, res.Write);
            ApplyForkSelectionInGame(optionIndex);
        }

        public void OnPartyOrderPacketReceived(PartyOrderPacket pkt)
        {
            if (pkt == null || pkt.OrderedActorGuids == null || pkt.OrderedActorGuids.Length == 0) return;

            if (_net.IsHost && pkt.IsRequestToHost)
            {
                if (!_arbiter.TryClaim("party-order", Time.unscaledTime, 0.35))
                {
                    return;
                }

                ApplyPartyOrderLocally(pkt.OrderedActorGuids);
                _net.SendReliable(PacketType.PartyOrderSync, new PartyOrderPacket
                {
                    SenderPeerId = pkt.SenderPeerId,
                    IsRequestToHost = false,
                    OrderedActorGuids = pkt.OrderedActorGuids
                }.Write);
                _softResync.BroadcastAuthoritativeSoftPatch("party-order-guest");
                _pushToast($"{_net.PartnerName} изменил порядок героев в отряде");
                return;
            }

            ApplyPartyOrderLocally(pkt.OrderedActorGuids);
            if (pkt.SenderPeerId != _net.LocalPeerId)
            {
                _pushToast($"{_net.PartnerName} изменил порядок героев в отряде");
            }
        }

        private void ApplyPartyOrderLocally(uint[] orderedGuids)
        {
            if (orderedGuids == null || orderedGuids.Length == 0) return;

            _applyingPartyOrder = true;
            try
            {
                var actorsByGuid = SoftJsonResyncService.GetPartyActors().ToDictionary(a => a.ActorGuid, a => a);
                var container = UnityEngine.Object.FindObjectOfType<HeroRibbonContainerBhv>();
                var ribbonsByGuid = new Dictionary<uint, HeroRibbonBhv>();

                foreach (var rb in UnityEngine.Object.FindObjectsOfType<HeroRibbonBhv>())
                {
                    if (rb == null) continue;
                    uint g = rb.GetActorGuid();
                    if (g != 0) ribbonsByGuid[g] = rb;
                }

                for (int slot = 0; slot < orderedGuids.Length; slot++)
                {
                    uint guid = orderedGuids[slot];
                    if (ribbonsByGuid.TryGetValue(guid, out var ribbon))
                    {
                        ribbon.SetSlot(slot);
                    }
                    else if (actorsByGuid.TryGetValue(guid, out var actor))
                    {
                        actor.SetTeamPosition(slot, true, false);
                        actor.SetFrontRank(slot);
                        actor.RefreshStats();
                    }
                }

                if (container != null)
                {
                    AccessTools.Method(typeof(HeroRibbonContainerBhv), "UpdateRosterCache")?.Invoke(container, null);
                    container.ResetRibbonPositions();
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[RoadSync] Ошибка применения порядка отряда: {ex.Message}");
            }
            finally
            {
                _applyingPartyOrder = false;
            }
        }

        private static void OnHeroRibbonReleasePostfix(HeroRibbonContainerBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingPartyOrder || !inst._net.IsPartnerConnected) return;

            // Anyone can reorder heroes freely during DRIVING or INN!
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode == GameModeType.COMBAT) return;

            var ordered = SoftJsonResyncService.GetPartyActors()
                .OrderBy(a => a.GetFrontRank())
                .ThenBy(a => a.TeamPosition)
                .Select(a => a.ActorGuid)
                .ToArray();

            if (ordered.Length == 0) return;

            if (inst._net.IsHost)
            {
                inst._arbiter.TryClaim("party-order", Time.unscaledTime, 0.35);
                inst._net.SendReliable(PacketType.PartyOrderSync, new PartyOrderPacket
                {
                    SenderPeerId = SessionRules.HostPeerId,
                    IsRequestToHost = false,
                    OrderedActorGuids = ordered
                }.Write);
                inst._softResync.BroadcastAuthoritativeSoftPatch("party-order-host");
            }
            else
            {
                inst._net.SendReliable(PacketType.PartyOrderSync, new PartyOrderPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = true,
                    OrderedActorGuids = ordered
                }.Write);
            }
        }

        private void ApplyForkSelectionInGame(int winningOptionIndex)
        {
            _applyingForkDecision = true;
            try
            {
                foreach (var indicator in UnityEngine.Object.FindObjectsOfType<RoadIndicatorUIBhv>())
                {
                    if (indicator != null && OptionIndexRef(indicator) == winningOptionIndex)
                    {
                        MethodInfo click = AccessTools.Method(typeof(RoadIndicatorUIBhv), "OnClick")
                                           ?? AccessTools.Method(typeof(RoadIndicatorUIBhv), "InputSelectionHeld");
                        click?.Invoke(indicator, null);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[RoadSync] Не удалось применить выбор развилки #{winningOptionIndex}: {ex.Message}");
            }
            finally
            {
                _applyingForkDecision = false;
            }
        }

        private static bool VehicleFixedUpdatePrefix(StageCoachVehicleControlBhv __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected || __instance == null) return true;

            if (inst.IsLocalPlayerDriver)
            {
                __instance.SetInputBlockingControlReason(null);
                if (__instance.VehicleRigidbody != null && __instance.VehicleRigidbody.isKinematic)
                {
                    __instance.VehicleRigidbody.isKinematic = false;
                }
                return true;
            }

            // Passenger skips local driving physics and follows Driver's streamed transform smoothly
            inst.ApplyPassengerCoachInFixedUpdate(__instance);
            return false;
        }

        private static bool RoadIndicatorClickPrefix(RoadIndicatorUIBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst._applyingForkDecision || !inst._net.IsPartnerConnected) return true;

            if (CoopInput.IsRightMouseHeld()) return false;

            int optionIdx = OptionIndexRef(__instance);
            inst.HandleLocalForkOptionClicked(optionIdx);
            return false;
        }

        private static bool RoadIndicatorInputPrefix(RoadIndicatorUIBhv __instance)
        {
            return RoadIndicatorClickPrefix(__instance);
        }

        private static void OnReachedNodePostfix()
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected) return;

            int idx = ++inst._reachedNodeCounter;
            inst._softResync.ReportAndVerifyState($"road-node-{idx}");
        }

        private static bool RoadEventUpdatePrefix(RoadEventBhv __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected) return true;
            return inst.IsLocalPlayerDriver || inst._forcingRoadEvent;
        }

        private static void RoadEventSequencePrefix(RoadEventBhv __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected || inst._forcingRoadEvent) return;
            if (inst.IsLocalPlayerDriver && __instance != null)
            {
                Vector3 pos = __instance.transform.position;
                inst._net.SendReliable(PacketType.RoadEventTriggered, w =>
                {
                    w.Put(__instance.RoadEventId ?? string.Empty);
                    w.Put(pos.x);
                    w.Put(pos.z);
                });
            }
        }
    }
}
