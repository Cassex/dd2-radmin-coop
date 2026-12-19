using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Assets.Code.Events;
using Assets.Code.Game;
using Assets.Code.Game.Physics;
using Assets.Code.Game.StageCoach;
using Assets.Code.Map.Events;
using Assets.Code.Map.Generation.Row;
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

        private static readonly AccessTools.FieldRef<StageCoachVehicleControlBhv, Rigidbody> MainBodyRef =
            AccessTools.FieldRefAccess<StageCoachVehicleControlBhv, Rigidbody>("m_body");

        private static readonly AccessTools.FieldRef<StageCoachVehicleControlBhv, StageCoachInternalState> StateRef =
            AccessTools.FieldRefAccess<StageCoachVehicleControlBhv, StageCoachInternalState>("m_state");

        private static readonly AccessTools.FieldRef<StageCoachInternalState, DrivingMode> DrivingModeRef =
            AccessTools.FieldRefAccess<StageCoachInternalState, DrivingMode>("m_drivingMode");

        private static readonly AccessTools.FieldRef<StageCoachInternalState, bool> InNarrationPanelRef =
            AccessTools.FieldRefAccess<StageCoachInternalState, bool>("m_inNarrationPanel");

        private static readonly AccessTools.FieldRef<StageCoachInternalState, bool> FastTravelBoostRef =
            AccessTools.FieldRefAccess<StageCoachInternalState, bool>("m_fastTravelBoost");

        private static readonly AccessTools.FieldRef<StageCoachVehicleControlBhv, List<HorseBhv>> HorseBhvsRef =
            AccessTools.FieldRefAccess<StageCoachVehicleControlBhv, List<HorseBhv>>("m_HorseBhvs");

        private static readonly AccessTools.FieldRef<StageCoachVehicleControlBhv, bool> CameraTargetsUpdatedRef =
            AccessTools.FieldRefAccess<StageCoachVehicleControlBhv, bool>("m_cameraTargetsUpdatedLastFrame");

        private readonly CoopNetworkTransport _net;
        private readonly FirstWinsArbiter _arbiter;
        private readonly SoftJsonResyncService _softResync;
        private readonly Func<SessionRules> _getRules;
        private readonly Action _broadcastRules;
        private readonly Action<string> _pushToast;
        private readonly ManualLogSource _log;

        private const string IntersectionSyntheticId = "__INTERSECTION__";

        private static readonly AccessTools.FieldRef<TriggerIntersectionBhv, IntersectionState> IntersectionCurrentStateRef =
            AccessTools.FieldRefAccess<TriggerIntersectionBhv, IntersectionState>("m_CurrentState");

        private static readonly AccessTools.FieldRef<TriggerIntersectionBhv, List<RoadIndicatorUIBhv>> IntersectionPreviewIconsRef =
            AccessTools.FieldRefAccess<TriggerIntersectionBhv, List<RoadIndicatorUIBhv>>("m_PreviewIcons");

        private static readonly MethodInfo RoadIndicatorOnClickMethod =
            AccessTools.Method(typeof(RoadIndicatorUIBhv), "OnClick");

        private static readonly MethodInfo RunInteractionSequenceMethod =
            AccessTools.Method(typeof(RoadEventBhv), "RunInteractionSequence");

        private uint _coachSeq;
        private float _nextCoachSendTime;
        private CoachTransformPacket? _targetCoachState;
        private uint _lastAppliedCoachSeq;
        private bool _wasDriverLastTick = true;

        private DrivingSimulationBhv _cachedDrivingSim;
        private float _nextDrivingSimScanTime;
        private StageCoachVehicleControlBhv _cachedVehicle;
        private float _nextVehicleScanTime;

        private readonly HashSet<int> _intersectionEventIds = new HashSet<int>();
        private readonly HashSet<int> _nonIntersectionEventIds = new HashSet<int>();
        private int? _pendingForkOptionIndex;
        private float _pendingForkOptionQueuedAt;

        private bool _applyingForkDecision;
        private bool _applyingPartyOrder;
        private bool _forcingRoadEvent;
        private int _reachedNodeCounter;
        private bool _forceHardSnapNextCoachUpdate;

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
            PatchIfFound(harmony, typeof(StageCoachVehicleControlBhv), "FixedUpdate",
                prefix: nameof(VehicleFixedUpdatePrefix), postfix: nameof(VehicleFixedUpdatePostfix));
            PatchIfFound(harmony, typeof(StageCoachVehicleControlBhv), "get_IsPlayerInputEnabled",
                postfix: nameof(IsPlayerInputEnabledPostfix));
            PatchIfFound(harmony, typeof(RoadIndicatorUIBhv), "OnClick", prefix: nameof(RoadIndicatorClickPrefix));
            PatchIfFound(harmony, typeof(DrivingSimulationBhv), "OnReachedNode", postfix: nameof(OnReachedNodePostfix));
            PatchIfFound(harmony, typeof(RoadEventBhv), "OnTriggerEnter", prefix: nameof(RoadEventTriggerEnterPrefix));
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
            _lastAppliedCoachSeq = 0;
            if (amDriver)
            {
                _targetCoachState = null;
            }
            var vehicle = UnityEngine.Object.FindObjectOfType<StageCoachVehicleControlBhv>();
            if (vehicle != null && !amDriver)
            {
                StopPassengerInternalMotion(vehicle);
            }
            _log.LogInfo($"[RoadSync] Статус водителя обновлён: IsLocalPlayerDriver={amDriver}");
        }

        private static void StopPassengerInternalMotion(StageCoachVehicleControlBhv vehicle)
        {
            if (vehicle == null) return;
            try
            {
                var state = StateRef(vehicle);
                if (state != null)
                {
                    // Force NO_INPUT even if vanilla had GO_TO_TARGET, narration auto-drive, or fast-travel boost active,
                    // so Passenger can NEVER ghost-drive forward into nodes/Inn on its own!
                    DrivingModeRef(state) = DrivingMode.NO_INPUT;
                    InNarrationPanelRef(state) = false;
                    FastTravelBoostRef(state) = false;
                    state.SetInputAlwaysMoveForward(false);
                    state.SetSpeed(0f);
                    state.SetTurnSpeed(0f);
                }
            }
            catch
            {
            }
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

        public void ForceCoachSyncAndSnap()
        {
            if (!_net.IsPartnerConnected) return;

            var vehicle = _cachedVehicle != null ? _cachedVehicle : UnityEngine.Object.FindObjectOfType<StageCoachVehicleControlBhv>();
            if (vehicle == null) return;
            _cachedVehicle = vehicle;

            if (IsLocalPlayerDriver)
            {
                _nextCoachSendTime = 0f;
                SendCoachTransformNow(vehicle);
            }
            else
            {
                StopPassengerInternalMotion(vehicle);
                _forceHardSnapNextCoachUpdate = true;
            }
        }

        public void BroadcastCurrentPartyOrder()
        {
            if (!_net.IsHost || !_net.IsPartnerConnected) return;

            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (mode == GameModeType.COMBAT || mode == GameModeType.MAIN_MENU || mode == GameModeType.HERO_SELECT) return;

            var ordered = SoftJsonResyncService.GetPartyActors()
                .OrderBy(a => a.GetFrontRank())
                .ThenBy(a => a.TeamPosition)
                .Select(a => a.ActorGuid)
                .ToArray();

            if (ordered.Length == 0) return;

            _net.SendReliable(PacketType.PartyOrderSync, new PartyOrderPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                IsRequestToHost = false,
                OrderedActorGuids = ordered
            }.Write);
        }

        public void ResetPendingRoadState()
        {
            _pendingForkOptionIndex = null;
            _forceHardSnapNextCoachUpdate = false;
            _targetCoachState = null;
            _lastAppliedCoachSeq = 0;
        }

        private bool IsIntersectionRoadEvent(RoadEventBhv ev)
        {
            if (ev == null) return false;
            int id = ev.GetInstanceID();
            if (_intersectionEventIds.Contains(id)) return true;
            if (_nonIntersectionEventIds.Contains(id)) return false;

            bool isIntersection = ev.GetComponentInChildren<TriggerIntersectionBhv>(true) != null;
            if (isIntersection) _intersectionEventIds.Add(id);
            else _nonIntersectionEventIds.Add(id);
            return isIntersection;
        }

        public void BroadcastActiveIntersectionIfAny()
        {
            if (!_net.IsHost || !_net.IsPartnerConnected) return;

            try
            {
                foreach (var trig in UnityEngine.Object.FindObjectsOfType<TriggerIntersectionBhv>())
                {
                    if (trig == null) continue;
                    IntersectionState state = IntersectionCurrentStateRef(trig);
                    bool stateActive = state == IntersectionState.ENTER
                        || state == IntersectionState.SLOW_DOWN
                        || state == IntersectionState.CHOICE_SELECTED;

                    bool anyIconActive = false;
                    var icons = IntersectionPreviewIconsRef(trig);
                    if (icons != null)
                    {
                        for (int i = 0; i < icons.Count; i++)
                        {
                            if (icons[i] != null && icons[i].gameObject.activeInHierarchy)
                            {
                                anyIconActive = true;
                                break;
                            }
                        }
                    }

                    if (!stateActive && !anyIconActive) continue;

                    var parentEv = trig.GetComponentInParent<RoadEventBhv>();
                    Vector3 pos = parentEv != null ? parentEv.transform.position : trig.transform.position;
                    _net.SendReliable(PacketType.RoadEventTriggered, w =>
                    {
                        w.Put(IntersectionSyntheticId);
                        w.Put(pos.x);
                        w.Put(pos.z);
                    });
                    _log.LogInfo($"[RoadSync] Отправлена синхронизация активной развилки Гостю (state={state}, pos={pos.x:F1},{pos.z:F1}).");
                    return;
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[RoadSync] Ошибка BroadcastActiveIntersectionIfAny: {ex.Message}");
            }
        }

        public void OnRoadEventPacketReceived(string roadEventId, float posX, float posZ)
        {
            if (string.IsNullOrEmpty(roadEventId)) return;
            bool isIntersection = string.Equals(roadEventId, IntersectionSyntheticId, StringComparison.Ordinal);
            if (!isIntersection && IsLocalPlayerDriver) return;

            try
            {
                Vector3 refPos = new Vector3(posX, 0f, posZ);
                RoadEventBhv best = null;
                float bestDist = float.MaxValue;

                foreach (var ev in UnityEngine.Object.FindObjectsOfType<RoadEventBhv>())
                {
                    if (ev == null) continue;
                    if (isIntersection)
                    {
                        if (!IsIntersectionRoadEvent(ev)) continue;
                    }
                    else
                    {
                        if (ev.GetTriggerState() != TriggerState.None) continue;
                        if (!string.Equals(ev.RoadEventId, roadEventId, StringComparison.Ordinal)) continue;
                    }

                    float d = Vector2.Distance(new Vector2(ev.transform.position.x, ev.transform.position.z), new Vector2(refPos.x, refPos.z));
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = ev;
                    }
                }

                if (best == null || bestDist > 30f) return;

                if (best.GetTriggerState() == TriggerState.None && RunInteractionSequenceMethod != null)
                {
                    _forcingRoadEvent = true;
                    try
                    {
                        Collider col = FirstColliderRef(best);
                        if (col == null && _cachedVehicle != null)
                        {
                            col = _cachedVehicle.GetComponentInChildren<Collider>();
                        }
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
                else if (isIntersection)
                {
                    // Fallback for checkpoint load: if RoadEventBhv state isn't None but preview icons never showed, trigger Execute() directly
                    var trig = best.GetComponentInChildren<TriggerIntersectionBhv>(true);
                    if (trig != null)
                    {
                        var icons = IntersectionPreviewIconsRef(trig);
                        bool anyIconActive = false;
                        if (icons != null)
                        {
                            for (int i = 0; i < icons.Count; i++)
                            {
                                if (icons[i] != null && icons[i].gameObject.activeInHierarchy)
                                {
                                    anyIconActive = true;
                                    break;
                                }
                            }
                        }

                        IntersectionState st = IntersectionCurrentStateRef(trig);
                        if (!anyIconActive && st != IntersectionState.EXIT && st != IntersectionState.CHOICE_RESULT)
                        {
                            trig.Execute();
                        }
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
                _lastAppliedCoachSeq = 0;
                _cachedVehicle = null;
                _cachedDrivingSim = null;
                _intersectionEventIds.Clear();
                _nonIntersectionEventIds.Clear();
                _pendingForkOptionIndex = null;
                return;
            }

            if (!_net.IsPartnerConnected)
            {
                RestoreLocalDrivingIfBlocked();
                _pendingForkOptionIndex = null;
                return;
            }

            float now = Time.unscaledTime;

            if (_pendingForkOptionIndex.HasValue)
            {
                if (now - _pendingForkOptionQueuedAt > 3.5f)
                {
                    _pendingForkOptionIndex = null;
                }
                else if (TryApplyForkSelectionNow(_pendingForkOptionIndex.Value))
                {
                    _pendingForkOptionIndex = null;
                }
            }

            // Disable autonomous banter/stress drift timer on Guest; Host is authoritative
            if (_net.IsGuest)
            {
                if (_cachedDrivingSim == null && now >= _nextDrivingSimScanTime)
                {
                    _nextDrivingSimScanTime = now + 0.5f;
                    _cachedDrivingSim = UnityEngine.Object.FindObjectOfType<DrivingSimulationBhv>();
                }
                if (_cachedDrivingSim != null)
                {
                    UpdateBanterRef(_cachedDrivingSim) = false;
                }
            }

            if (_cachedVehicle == null && now >= _nextVehicleScanTime)
            {
                _nextVehicleScanTime = now + 0.5f;
                _cachedVehicle = UnityEngine.Object.FindObjectOfType<StageCoachVehicleControlBhv>();
            }
            var vehicle = _cachedVehicle;
            if (vehicle == null) return;

            bool amDriver = IsLocalPlayerDriver;
            if (amDriver != _wasDriverLastTick)
            {
                OnDriverChangedLocally();
            }

            if (amDriver && now >= _nextCoachSendTime)
            {
                _nextCoachSendTime = now + 0.05f; // 20 Hz telemetry
                SendCoachTransformNow(vehicle);
            }
        }

        private void SendCoachTransformNow(StageCoachVehicleControlBhv vehicle)
        {
            if (vehicle == null) return;
            Rigidbody mainBody = MainBodyRef(vehicle);
            Transform rootTr = mainBody != null ? mainBody.transform : vehicle.transform;
            Vector3 p = rootTr.position;
            Quaternion r = rootTr.rotation;

            // m_body is kinematic (velocity is always 0), so pack horse/motion telemetry into VelX/Y/Z
            float speedRatio = vehicle.GetSpeedRatio();
            float turnRatio = vehicle.GetTurnSpeedRatio();
            float scalarSpeed = vehicle.GetSpeed();

            Rigidbody coachBody = vehicle.VehicleRigidbody;
            GameObject wagonObj = vehicle.GetCoachGObj();
            Transform wagonTr = coachBody != null ? coachBody.transform : (wagonObj != null ? wagonObj.transform : null);
            bool hasWagon = wagonTr != null && wagonTr != rootTr;
            Vector3 wp = hasWagon ? wagonTr.position : Vector3.zero;
            Quaternion wr = hasWagon ? wagonTr.rotation : Quaternion.identity;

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
                VelX = speedRatio,
                VelY = turnRatio,
                VelZ = scalarSpeed,
                HasWagon = hasWagon,
                IsMovingForward = vehicle.GetAlwaysMoveForward()
            });
        }

        private void ApplyPassengerCoachInFixedUpdate(StageCoachVehicleControlBhv vehicle)
        {
            if (vehicle == null || !_targetCoachState.HasValue) return;
            var t = _targetCoachState.Value;

            Vector3 targetPos = new Vector3(t.PosX, t.PosY, t.PosZ);
            Quaternion targetRot = new Quaternion(t.RotX, t.RotY, t.RotZ, t.RotW);

            Rigidbody mainBody = MainBodyRef(vehicle);
            Transform rootTr = mainBody != null ? mainBody.transform : vehicle.transform;
            float dist = Vector3.Distance(rootTr.position, targetPos);
            float rotDiff = Quaternion.Angle(rootTr.rotation, targetRot);
            float alpha = Mathf.Clamp01(Time.fixedDeltaTime * 18f);
            bool forceSnap = _forceHardSnapNextCoachUpdate;
            if (forceSnap) _forceHardSnapNextCoachUpdate = false;
            bool teleported = forceSnap || dist > 6f;

            // 1) Move ONLY the kinematic root body (m_body: horses + camera anchor + road spline progress).
            // CRITICAL: NEVER call MovePosition/position on m_coachRigidbody during normal driving!
            // m_coachRigidbody is a dynamic Rigidbody tethered to m_body via a Physics Joint — vanilla DD2 lets
            // the joint pull the wagon naturally behind m_body; manually moving m_coachRigidbody explodes the joint!
            if (mainBody != null)
            {
                if (teleported)
                {
                    mainBody.position = targetPos;
                    mainBody.rotation = targetRot;
                    rootTr.SetPositionAndRotation(targetPos, targetRot);
                    CameraTargetsUpdatedRef(vehicle) = false;
                }
                else if (dist > 0.002f || rotDiff > 0.05f)
                {
                    Vector3 nextPos = Vector3.Lerp(mainBody.position, targetPos, alpha);
                    Quaternion nextRot = Quaternion.Slerp(mainBody.rotation, targetRot, alpha);
                    mainBody.MovePosition(nextPos);
                    mainBody.MoveRotation(nextRot);
                }
            }
            else
            {
                if (teleported)
                {
                    rootTr.SetPositionAndRotation(targetPos, targetRot);
                    CameraTargetsUpdatedRef(vehicle) = false;
                }
                else if (dist > 0.002f || rotDiff > 0.05f)
                {
                    rootTr.position = Vector3.Lerp(rootTr.position, targetPos, alpha);
                    rootTr.rotation = Quaternion.Slerp(rootTr.rotation, targetRot, alpha);
                }
            }

            // 2) Only reset the tethered wagon cleanly via vanilla ResetWagon() on a true teleport or if the wagon detached (>4.5m).
            Rigidbody coachBody = vehicle.VehicleRigidbody;
            bool wagonDetached = coachBody != null
                && coachBody != mainBody
                && Vector3.Distance(rootTr.position, coachBody.transform.position) > 4.5f;

            if (teleported || wagonDetached)
            {
                Physics.SyncTransforms();
                if (coachBody != null && !coachBody.isKinematic)
                {
                    coachBody.velocity = Vector3.zero;
                    coachBody.angularVelocity = Vector3.zero;
                }
                vehicle.ResetWagon();
                if (coachBody != null && !coachBody.isKinematic)
                {
                    coachBody.velocity = Vector3.zero;
                    coachBody.angularVelocity = Vector3.zero;
                }
                Physics.SyncTransforms();
            }

            // 3) Sync horse gallop & steering animations from Driver's speedRatio/turnRatio
            var horses = HorseBhvsRef(vehicle);
            if (horses != null)
            {
                for (int i = 0; i < horses.Count; i++)
                {
                    var horse = horses[i];
                    if (horse == null) continue;
                    horse.SetSpeedRatio(t.VelX);
                    horse.SetTurnSpdRatio(t.VelY);
                }
            }
        }

        private void RestoreLocalDrivingIfBlocked()
        {
            if (!_wasDriverLastTick)
            {
                _wasDriverLastTick = true;
                _targetCoachState = null;
            }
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
            if (!TryApplyForkSelectionNow(winningOptionIndex))
            {
                _pendingForkOptionIndex = winningOptionIndex;
                _pendingForkOptionQueuedAt = Time.unscaledTime;
                _log.LogInfo($"[RoadSync] Выбор развилки #{winningOptionIndex} поставлен в очередь до появления иконок развилки.");
            }
        }

        private bool TryApplyForkSelectionNow(int winningOptionIndex)
        {
            _applyingForkDecision = true;
            try
            {
                foreach (var indicator in UnityEngine.Object.FindObjectsOfType<RoadIndicatorUIBhv>())
                {
                    if (indicator == null || !indicator.isActiveAndEnabled) continue;
                    if (OptionIndexRef(indicator) == winningOptionIndex)
                    {
                        RoadIndicatorOnClickMethod?.Invoke(indicator, null);
                        return true;
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[RoadSync] Не удалось применить выбор развилки #{winningOptionIndex}: {ex.Message}");
                return false;
            }
            finally
            {
                _applyingForkDecision = false;
            }
        }

        private static void IsPlayerInputEnabledPostfix(ref bool __result)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected) return;
            if (!inst.IsLocalPlayerDriver)
            {
                __result = false;
            }
        }

        private static bool VehicleFixedUpdatePrefix(StageCoachVehicleControlBhv __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected || __instance == null) return true;

            if (inst.IsLocalPlayerDriver)
            {
                return true;
            }

            // Keep FixedUpdate running for Passenger so camera targets, horse ground tilt,
            // and road triggers continue updating smoothly — while blocking local motion!
            StopPassengerInternalMotion(__instance);
            return true;
        }

        private static void VehicleFixedUpdatePostfix(StageCoachVehicleControlBhv __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected || __instance == null) return;
            if (inst.IsLocalPlayerDriver) return;

            inst.ApplyPassengerCoachInFixedUpdate(__instance);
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

        private static void OnReachedNodePostfix()
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected) return;

            int idx = ++inst._reachedNodeCounter;
            inst._softResync.ReportAndVerifyState($"road-node-{idx}");
        }

        private static bool RoadEventTriggerEnterPrefix(RoadEventBhv __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected) return true;
            // Prevent Passenger's physics wagon from independently triggering road obstacles/potholes
            // or incrementing m_collisionCount while Driver steers around them.
            return inst.IsLocalPlayerDriver || inst._forcingRoadEvent || inst.IsIntersectionRoadEvent(__instance);
        }

        private static bool RoadEventUpdatePrefix(RoadEventBhv __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected) return true;
            // Always allow intersection RoadEventBhv (contains TriggerIntersectionBhv) to run on Passenger
            // so road fork choices (RoadIndicatorUIBhv) always appear for both players!
            return inst.IsLocalPlayerDriver || inst._forcingRoadEvent || inst.IsIntersectionRoadEvent(__instance);
        }

        private static void RoadEventSequencePrefix(RoadEventBhv __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected || inst._forcingRoadEvent) return;
            if (inst.IsLocalPlayerDriver && __instance != null)
            {
                string eventKey = !string.IsNullOrEmpty(__instance.RoadEventId)
                    ? __instance.RoadEventId
                    : (inst.IsIntersectionRoadEvent(__instance) ? IntersectionSyntheticId : string.Empty);

                if (string.IsNullOrEmpty(eventKey)) return;

                Vector3 pos = __instance.transform.position;
                inst._net.SendReliable(PacketType.RoadEventTriggered, w =>
                {
                    w.Put(eventKey);
                    w.Put(pos.x);
                    w.Put(pos.z);
                });
            }
        }
    }
}
