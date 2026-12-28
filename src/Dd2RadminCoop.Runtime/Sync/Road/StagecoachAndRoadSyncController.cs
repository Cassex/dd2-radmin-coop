using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Assets.Code.Bark;
using Assets.Code.Events;
using Assets.Code.Game;
using Assets.Code.Game.Physics;
using Assets.Code.Game.StageCoach;
using Assets.Code.Locale;
using Assets.Code.Map.Events;
using Assets.Code.Map.Generation.Row;
using Assets.Code.Map.Minimap;
using Assets.Code.Map.RoadEvents;
using Assets.Code.Source;
using Assets.Code.UI;
using Assets.Code.UI.Banter;
using Assets.Code.Utils;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Localization;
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
        private const string NarrationPanelSyntheticId = "__NARRATION_PANEL__";
        private const string EmptyIdRoadEventPrefix = "__ROAD_OBJ__|";

        private static readonly AccessTools.FieldRef<TriggerNarrationPanelBhv, NarrationPanelInfo> SelectedNarrationPanelInfoRef =
            AccessTools.FieldRefAccess<TriggerNarrationPanelBhv, NarrationPanelInfo>("m_selectedPanelInfo");

        private static readonly AccessTools.FieldRef<TriggerNarrationPanelBhv, NarrationPanelType> NarrationPanelTypeRef =
            AccessTools.FieldRefAccess<TriggerNarrationPanelBhv, NarrationPanelType>("m_narrationPanelType");

        private static readonly AccessTools.FieldRef<TriggerIntersectionBhv, IntersectionState> IntersectionCurrentStateRef =
            AccessTools.FieldRefAccess<TriggerIntersectionBhv, IntersectionState>("m_CurrentState");

        private static readonly AccessTools.FieldRef<TriggerIntersectionBhv, List<RoadIndicatorUIBhv>> IntersectionPreviewIconsRef =
            AccessTools.FieldRefAccess<TriggerIntersectionBhv, List<RoadIndicatorUIBhv>>("m_PreviewIcons");

        private static readonly MethodInfo RoadIndicatorOnClickMethod =
            AccessTools.Method(typeof(RoadIndicatorUIBhv), "OnClick");

        private static readonly MethodInfo RunInteractionSequenceMethod =
            AccessTools.Method(typeof(RoadEventBhv), "RunInteractionSequence");

        private static readonly MethodInfo SpawnActorBarkMethod = FindSpawnActorBarkMethod();
        private static readonly object DefaultEventReferenceBoxed = CreateDefaultEventReferenceBoxed();

        private struct PendingBanterVariant
        {
            public uint ActorGuid;
            public string BarkKey;
            public int VariantIndex;
            public float ReceivedAt;
        }

        private struct RecentGameplayBark
        {
            public BarkInstanceBhv Instance;
            public uint ActorGuid;
            public string BarkKey;
            public float SpawnedAt;
        }

        private bool _capturingBarkRandomIndex;
        private int _capturedBarkRandomIndex = -1;
        private int _forcedBarkRandomIndex = -1;
        private bool _applyingRemoteBark;
        private int _inGameplayBanterDepth;
        private readonly List<PendingBanterVariant> _pendingBanterVariants = new List<PendingBanterVariant>();
        private readonly List<RecentGameplayBark> _recentGameplayBarks = new List<RecentGameplayBark>();

        private readonly CoachMotionSmoother _smoother = new CoachMotionSmoother();
        private uint _coachSeq;
        private double _driverSimTime;
        private double _driverSimEpochOffset;
        private bool _hasDriverSimEpoch;
        private float _driverSendAccum;
        private bool _hasLastSentCoach;
        private Vector3 _lastSentCoachPos;
        private double _lastSentCoachTime;
        private float _lastSentTurnRatio;
        private bool _wasDriverLastTick = true;
        private float _lastWagonResetAt = -10f;
        private bool _hasPendingFixedSample;
        private bool _pendingSampleWasTeleport;
        private CoachMotionSample _pendingFixedSample;
        private Action<CoachTransformPacket, double> _drainCoachCallback;

        private DrivingSimulationBhv _cachedDrivingSim;
        private float _nextDrivingSimScanTime;
        private StageCoachVehicleControlBhv _cachedVehicle;
        private float _nextVehicleScanTime;

        private readonly HashSet<int> _intersectionEventIds = new HashSet<int>();
        private readonly HashSet<int> _nonIntersectionEventIds = new HashSet<int>();
        private readonly HashSet<int> _narrationPanelEventIds = new HashSet<int>();
        private readonly HashSet<int> _nonNarrationPanelEventIds = new HashSet<int>();
        private readonly HashSet<int> _forcedRoadEventIds = new HashSet<int>();
        private int? _pendingForkOptionIndex;
        private float _pendingForkOptionQueuedAt;

        private int _applyingForkDecisionDepth;
        private int _applyingPartyOrderDepth;
        private int _forcingRoadEventDepth;
        private bool IsApplyingForkDecision => _applyingForkDecisionDepth > 0;
        private bool IsApplyingPartyOrder => _applyingPartyOrderDepth > 0;
        private bool IsForcingRoadEvent => _forcingRoadEventDepth > 0;
        private int _reachedNodeCounter;
        private bool _forceHardSnapNextCoachUpdate;
        private float _pendingMinimapScoutSyncAt = -1f;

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
            _drainCoachCallback = OnCoachTransformReceivedAt;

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
            PatchIfFound(harmony, typeof(MinimapMgrBhv), "OnPulsesUpdateComplete", postfix: nameof(MinimapPulsesCompletePostfix));
            PatchIfFound(harmony, typeof(RoadEventBhv), "OnTriggerEnter", prefix: nameof(RoadEventTriggerEnterPrefix));
            PatchIfFound(harmony, typeof(RoadEventBhv), "Update", prefix: nameof(RoadEventUpdatePrefix));
            PatchIfFound(harmony, typeof(RoadEventBhv), "RunInteractionSequence", prefix: nameof(RoadEventSequencePrefix));
            PatchIfFound(harmony, typeof(TriggerNarrationPanelBhv), "Execute", postfix: nameof(TriggerNarrationPanelExecutePostfix));
            PatchIfFound(harmony, typeof(HeroRibbonContainerBhv), "OnHeroRibbonRelease", postfix: nameof(OnHeroRibbonReleasePostfix));

            if (SpawnActorBarkMethod != null)
            {
                harmony.Patch(
                    SpawnActorBarkMethod,
                    prefix: new HarmonyMethod(typeof(StagecoachAndRoadSyncController), nameof(SpawnActorBarkPrefix)),
                    postfix: new HarmonyMethod(typeof(StagecoachAndRoadSyncController), nameof(SpawnActorBarkPostfix)),
                    finalizer: new HarmonyMethod(typeof(StagecoachAndRoadSyncController), nameof(SpawnActorBarkFinalizer)));
            }
            PatchIfFound(harmony, typeof(Localization), "NextRandomStringsIndex",
                prefix: nameof(NextRandomStringsIndexPrefix), postfix: nameof(NextRandomStringsIndexPostfix));
            PatchIfFound(harmony, typeof(BarkManager), "HandleEventExecuteRoadEventStarted",
                prefix: nameof(GuestSuppressRoadBarkPrefix));
            PatchIfFound(harmony, typeof(BarkManager), "AttemptProcessTrigger",
                prefix: nameof(GuestSuppressBarkManagerProcessPrefix));
            PatchIfFound(harmony, typeof(NodeBarkBhv), "ExecuteBark",
                prefix: nameof(GuestSuppressRoadBarkPrefix));
            PatchWithFinalizer(harmony, typeof(HeroRibbonBhv), "ApplyTickTrigger",
                nameof(GameplayBanterEnterPrefix), nameof(GameplayBanterExitFinalizer));
            PatchWithFinalizer(harmony, typeof(HeroRibbonBhv), "ApplyActOut",
                nameof(GameplayBanterEnterPrefix), nameof(GameplayBanterExitFinalizer));
        }

        private static MethodInfo FindSpawnActorBarkMethod()
        {
            try
            {
                foreach (var m in typeof(BarkSpawnerSingleton).GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (m.Name != "SpawnBark") continue;
                    var ps = m.GetParameters();
                    if (ps.Length == 6 && ps[0].ParameterType == typeof(uint) && ps[1].ParameterType == typeof(string))
                    {
                        return m;
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private static object CreateDefaultEventReferenceBoxed()
        {
            try
            {
                var m = FindSpawnActorBarkMethod();
                if (m != null)
                {
                    var ps = m.GetParameters();
                    if (ps.Length == 6 && ps[5].ParameterType.IsValueType)
                    {
                        return Activator.CreateInstance(ps[5].ParameterType);
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private void PatchWithFinalizer(Harmony harmony, Type t, string method, string prefix, string finalizer)
        {
            MethodInfo mi = AccessTools.Method(t, method);
            if (mi == null) return;
            harmony.Patch(
                mi,
                prefix: prefix != null ? new HarmonyMethod(typeof(StagecoachAndRoadSyncController), prefix) : null,
                finalizer: finalizer != null ? new HarmonyMethod(typeof(StagecoachAndRoadSyncController), finalizer) : null);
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
            ResetCoachMotionTracking();
            var vehicle = UnityEngine.Object.FindObjectOfType<StageCoachVehicleControlBhv>();
            if (amDriver)
            {
                RestoreVehicleDrivingMode(vehicle);
                if (vehicle != null && _net.IsPartnerConnected)
                {
                    SendCoachTransformNow(vehicle, forceImmediate: true);
                }
            }
            else if (vehicle != null)
            {
                StopPassengerInternalMotion(vehicle);
            }
            _log.LogInfo(ModLoc.T(
                $"[RoadSync] Driver status updated: IsLocalPlayerDriver={amDriver}",
                $"[RoadSync] Статус водителя обновлён: IsLocalPlayerDriver={amDriver}"));
        }

        public void OnGameTimeResumed()
        {
            _smoother.NotifyTimeResumed();
            _hasDriverSimEpoch = false;
            _hasLastSentCoach = false;
        }

        private void ResetCoachMotionTracking()
        {
            _smoother.Reset();
            _net.DrainCoachPackets(null);
            _hasPendingFixedSample = false;
            _pendingSampleWasTeleport = false;
            _driverSendAccum = 0f;
            _hasDriverSimEpoch = false;
            _hasLastSentCoach = false;
        }

        private static void RestoreVehicleDrivingMode(StageCoachVehicleControlBhv vehicle)
        {
            if (vehicle == null) return;
            try
            {
                var state = StateRef(vehicle);
                if (state != null && DrivingModeRef(state) == DrivingMode.NO_INPUT)
                {
                    DrivingModeRef(state) = DrivingMode.PLAYER_INPUT;
                }
            }
            catch
            {
            }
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
                _log.LogInfo(ModLoc.T(
                    $"[RoadSync] Wheel passed -> {who} (DriverPeerId={rules.DriverPeerId})",
                    $"[RoadSync] Руль передан -> {who} (DriverPeerId={rules.DriverPeerId})"));
                _pushToast(ModLoc.T(
                    $"Now driving the stagecoach: {who}",
                    $"За рулём дилижанса теперь: {who}"));
            }
            else
            {
                _log.LogInfo(ModLoc.T(
                    "[RoadSync] Guest requested wheel transfer from Host.",
                    "[RoadSync] Гость запросил передачу/возврат руля у Хоста."));
                _net.SendReliable(PacketType.DriverTransferRequest);
            }
        }

        private float _lastGuestDriverTransferAt = -10f;

        public void OnDriverTransferRequestedByGuest()
        {
            if (!_net.IsHost) return;
            if (ProfileCheckpointCoordinator.GetCurrentGameMode() != GameModeType.DRIVING) return;
            if (Time.unscaledTime - _lastGuestDriverTransferAt < 1.0f) return;
            _lastGuestDriverTransferAt = Time.unscaledTime;
            RequestToggleDriver();
        }

        public void OnCoachTransformReceived(CoachTransformPacket pkt)
        {
            OnCoachTransformReceivedAt(pkt, CoachMotionSmoother.GetMonotonicSeconds());
        }

        private void OnCoachTransformReceivedAt(CoachTransformPacket pkt, double receiveTimeSec)
        {
            if (IsLocalPlayerDriver) return;
            _smoother.PushSnapshot(pkt, receiveTimeSec);
        }

        public void ForceCoachSyncAndSnap()
        {
            if (!_net.IsPartnerConnected) return;

            var vehicle = _cachedVehicle != null ? _cachedVehicle : UnityEngine.Object.FindObjectOfType<StageCoachVehicleControlBhv>();
            if (vehicle == null) return;
            _cachedVehicle = vehicle;

            if (IsLocalPlayerDriver)
            {
                _driverSendAccum = 0f;
                SendCoachTransformNow(vehicle, forceImmediate: true);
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
            _pendingMinimapScoutSyncAt = -1f;
            ResetCoachMotionTracking();
            _reachedNodeCounter = 0;
            _forcedRoadEventIds.Clear();
            _pendingBanterVariants.Clear();
            _recentGameplayBarks.Clear();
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

        private bool IsNarrationPanelRoadEvent(RoadEventBhv ev)
        {
            if (ev == null) return false;
            int id = ev.GetInstanceID();
            if (_narrationPanelEventIds.Contains(id)) return true;
            if (_nonNarrationPanelEventIds.Contains(id)) return false;

            bool isNarrationPanel = ev.GetComponentInChildren<TriggerNarrationPanelBhv>(true) != null;
            if (isNarrationPanel) _narrationPanelEventIds.Add(id);
            else _nonNarrationPanelEventIds.Add(id);
            return isNarrationPanel;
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
                    _log.LogInfo(ModLoc.T(
                        $"[RoadSync] Sent active intersection sync to Guest (state={state}, pos={pos.x:F1},{pos.z:F1}).",
                        $"[RoadSync] Отправлена синхронизация активной развилки Гостю (state={state}, pos={pos.x:F1},{pos.z:F1})."));
                    return;
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[RoadSync] Error in BroadcastActiveIntersectionIfAny: {ex.Message}",
                    $"[RoadSync] Ошибка BroadcastActiveIntersectionIfAny: {ex.Message}"));
            }
        }

        public void OnRoadEventPacketReceived(string roadEventId, float posX, float posZ)
        {
            if (string.IsNullOrEmpty(roadEventId)) return;
            bool isIntersection = string.Equals(roadEventId, IntersectionSyntheticId, StringComparison.Ordinal);
            bool isNarrationPanel = string.Equals(roadEventId, NarrationPanelSyntheticId, StringComparison.Ordinal);
            bool isEmptyIdNamed = roadEventId.StartsWith(EmptyIdRoadEventPrefix, StringComparison.Ordinal);
            string emptyIdTargetName = isEmptyIdNamed ? roadEventId.Substring(EmptyIdRoadEventPrefix.Length) : null;

            if (_net.IsHost && isIntersection) return;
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
                    else if (isNarrationPanel)
                    {
                        if (ev.GetTriggerState() != TriggerState.None) continue;
                        if (!IsNarrationPanelRoadEvent(ev)) continue;
                    }
                    else if (isEmptyIdNamed)
                    {
                        if (ev.GetTriggerState() != TriggerState.None) continue;
                        if (!string.IsNullOrEmpty(ev.RoadEventId)) continue;
                        if (ev.gameObject == null || !string.Equals(ev.gameObject.name, emptyIdTargetName, StringComparison.Ordinal)) continue;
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

                float maxDist = isNarrationPanel ? 60f : 30f;
                if (best == null || bestDist > maxDist)
                {
                    if (isNarrationPanel || isEmptyIdNamed)
                    {
                        CoopDiagLog.Write("ROAD_EVENT_MISS", $"key={roadEventId} best={(best != null ? best.gameObject.name : "null")} dist={bestDist:F1}");
                    }
                    return;
                }

                if (best.GetTriggerState() == TriggerState.None && RunInteractionSequenceMethod != null)
                {
                    if (isNarrationPanel || isEmptyIdNamed)
                    {
                        CoopDiagLog.Write("ROAD_EVENT_APPLY", $"key={roadEventId} obj={best.gameObject.name} dist={bestDist:F1}");
                    }

                    _forcedRoadEventIds.Add(best.GetInstanceID());
                    _forcingRoadEventDepth++;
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
                        _forcingRoadEventDepth--;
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
                _log.LogWarning(ModLoc.T(
                    $"[RoadSync] Error applying road event '{roadEventId}': {ex.Message}",
                    $"[RoadSync] Ошибка применения дорожного события '{roadEventId}': {ex.Message}"));
            }
        }

        public void Tick(GameModeType mode)
        {
            if (mode != GameModeType.DRIVING)
            {
                ResetCoachMotionTracking();
                _cachedVehicle = null;
                _cachedDrivingSim = null;
                _intersectionEventIds.Clear();
                _nonIntersectionEventIds.Clear();
                _narrationPanelEventIds.Clear();
                _nonNarrationPanelEventIds.Clear();
                _forcedRoadEventIds.Clear();
                _reachedNodeCounter = 0;
                _pendingMinimapScoutSyncAt = -1f;
                _pendingForkOptionIndex = null;
                _pendingBanterVariants.Clear();
                _recentGameplayBarks.Clear();
                return;
            }

            if (!_net.IsPartnerConnected)
            {
                RestoreLocalDrivingIfBlocked();
                _pendingForkOptionIndex = null;
                return;
            }

            float now = Time.unscaledTime;

            if (_net.IsHost && _pendingMinimapScoutSyncAt > 0f && now >= _pendingMinimapScoutSyncAt)
            {
                _pendingMinimapScoutSyncAt = -1f;
                _softResync.BroadcastAuthoritativeSoftPatch("minimap-scout");
            }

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
        }

        private void StepDriverTelemetryInFixedUpdate(StageCoachVehicleControlBhv vehicle)
        {
            if (vehicle == null || !_net.IsPartnerConnected) return;

            float dt = Time.fixedDeltaTime;
            if (dt <= 0f) return;

            double monoNow = CoachMotionSmoother.GetMonotonicSeconds();
            if (!_hasDriverSimEpoch)
            {
                _driverSimEpochOffset = monoNow;
                _driverSimTime = 0.0;
                _hasDriverSimEpoch = true;
            }
            else
            {
                _driverSimTime += dt;
                double realElapsed = monoNow - _driverSimEpochOffset;
                // Keep physics clock aligned with wall-clock after long stalls (maximumDeltaTime clamp)
                if (Math.Abs(realElapsed - _driverSimTime) > 0.08)
                {
                    _driverSimTime = realElapsed;
                }
            }

            _driverSendAccum += dt;

            Rigidbody mainBody = MainBodyRef(vehicle);
            Transform rootTr = mainBody != null ? mainBody.transform : vehicle.transform;
            Vector3 p = rootTr.position;
            float turnRatio = vehicle.GetTurnSpeedRatio();
            bool isMoving = !_hasLastSentCoach
                || vehicle.GetSpeed() > 0.05f
                || Mathf.Abs(turnRatio) > 0.02f
                || (p - _lastSentCoachPos).sqrMagnitude > 0.0004f
                || Mathf.Abs(turnRatio - _lastSentTurnRatio) > 0.02f;

            // 25 Hz (every 40ms) while moving; 5 Hz keep-alive while parked
            float interval = isMoving ? 0.04f : 0.20f;
            if (_driverSendAccum >= interval)
            {
                _driverSendAccum = 0f;
                SendCoachTransformNow(vehicle, forceImmediate: false);
            }
        }

        private void SendCoachTransformNow(StageCoachVehicleControlBhv vehicle, bool forceImmediate)
        {
            if (vehicle == null || !_net.IsPartnerConnected) return;

            Rigidbody mainBody = MainBodyRef(vehicle);
            Transform rootTr = mainBody != null ? mainBody.transform : vehicle.transform;
            Vector3 p = rootTr.position;
            Quaternion r = rootTr.rotation;

            double monoNow = CoachMotionSmoother.GetMonotonicSeconds();
            if (!_hasDriverSimEpoch)
            {
                _driverSimEpochOffset = monoNow;
                _driverSimTime = 0.0;
                _hasDriverSimEpoch = true;
            }
            else if (forceImmediate)
            {
                double realElapsed = monoNow - _driverSimEpochOffset;
                if (realElapsed > _driverSimTime) _driverSimTime = realElapsed;
            }

            bool syncLocked = Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsDelaySyncLockActive;
            float speedRatio = syncLocked ? 0f : vehicle.GetSpeedRatio();
            float turnRatio = syncLocked ? 0f : vehicle.GetTurnSpeedRatio();

            Vector3 velocity = Vector3.zero;
            if (!syncLocked && _hasLastSentCoach)
            {
                double dtSent = _driverSimTime - _lastSentCoachTime;
                if (dtSent > 0.005 && dtSent < 0.5)
                {
                    velocity = (p - _lastSentCoachPos) / (float)dtSent;
                    if (velocity.sqrMagnitude > 35f * 35f)
                    {
                        velocity = velocity.normalized * 35f;
                    }
                }
            }

            _hasLastSentCoach = true;
            _lastSentCoachPos = p;
            _lastSentCoachTime = _driverSimTime;
            _lastSentTurnRatio = turnRatio;

            _net.SendSequencedCoach(new CoachTransformPacket
            {
                Sequence = ++_coachSeq,
                SenderTime = _driverSimTime,
                PosX = p.x,
                PosY = p.y,
                PosZ = p.z,
                RotX = r.x,
                RotY = r.y,
                RotZ = r.z,
                RotW = r.w,
                VelX = velocity.x,
                VelY = velocity.y,
                VelZ = velocity.z,
                SpeedRatio = speedRatio,
                TurnRatio = turnRatio,
                IsMovingForward = vehicle.GetAlwaysMoveForward()
            });
        }

        private void PreparePassengerCoachInFixedUpdatePrefix(StageCoachVehicleControlBhv vehicle)
        {
            _hasPendingFixedSample = false;
            _pendingSampleWasTeleport = false;
            if (vehicle == null) return;

            // Drain incoming coach telemetry directly inside FixedUpdate so low render FPS never starves smoothing
            _net.DrainCoachPackets(_drainCoachCallback);

            if (!_smoother.HasSnapshots) return;

            Rigidbody mainBody = MainBodyRef(vehicle);
            Transform rootTr = mainBody != null ? mainBody.transform : vehicle.transform;
            Vector3 curPos = rootTr.position;
            Quaternion curRot = rootTr.rotation;

            bool forceSnap = _forceHardSnapNextCoachUpdate;
            if (forceSnap) _forceHardSnapNextCoachUpdate = false;

            var sample = _smoother.Sample(
                CoachMotionSmoother.GetMonotonicSeconds(),
                Time.fixedDeltaTime,
                new CoachVec3(curPos.x, curPos.y, curPos.z),
                new CoachQuat(curRot.x, curRot.y, curRot.z, curRot.w),
                forceHardSnap: forceSnap);

            if (!sample.HasValidPose) return;

            _pendingFixedSample = sample;
            _hasPendingFixedSample = true;

            // On a real teleport (>18m or explicit ForceSync), snap m_body + wagon BEFORE vanilla FixedUpdate
            // so horse ground raycasts and camera targets immediately update to the new position on this same tick!
            if (sample.HardTeleport)
            {
                _pendingSampleWasTeleport = true;
                Vector3 targetPos = new Vector3(sample.Position.X, sample.Position.Y, sample.Position.Z);
                Quaternion targetRot = new Quaternion(sample.Rotation.X, sample.Rotation.Y, sample.Rotation.Z, sample.Rotation.W);

                if (mainBody != null)
                {
                    mainBody.position = targetPos;
                    mainBody.rotation = targetRot;
                    rootTr.SetPositionAndRotation(targetPos, targetRot);
                }
                else
                {
                    rootTr.SetPositionAndRotation(targetPos, targetRot);
                }
                CameraTargetsUpdatedRef(vehicle) = false;
                TeleportWagonSafely(vehicle, mainBody, rootTr);
            }
        }

        private void ApplyPassengerCoachInFixedUpdatePostfix(StageCoachVehicleControlBhv vehicle)
        {
            if (vehicle == null || !_hasPendingFixedSample) return;
            var sample = _pendingFixedSample;
            bool wasTeleport = _pendingSampleWasTeleport;
            _hasPendingFixedSample = false;
            _pendingSampleWasTeleport = false;

            var horses = HorseBhvsRef(vehicle);

            if (!wasTeleport)
            {
                Rigidbody mainBody = MainBodyRef(vehicle);
                Transform rootTr = mainBody != null ? mainBody.transform : vehicle.transform;
                Vector3 nextPos = new Vector3(sample.Position.X, sample.Position.Y, sample.Position.Z);
                Quaternion nextRot = new Quaternion(sample.Rotation.X, sample.Rotation.Y, sample.Rotation.Z, sample.Rotation.W);

                // Match vanilla's terrain height blending (average Y of the two raycasted horses)
                // so m_body follows slopes cleanly instead of cutting chords across hills and jerking the wagon vertically.
                if (horses != null && horses.Count >= 2 && horses[0] != null && horses[1] != null)
                {
                    float horsesAvgY = (horses[0].transform.position.y + horses[1].transform.position.y) * 0.5f;
                    if (Mathf.Abs(horsesAvgY - nextPos.y) < 1.25f)
                    {
                        nextPos.y = Mathf.Lerp(nextPos.y, horsesAvgY, 0.55f);
                    }
                }

                // Move ONLY the kinematic root body (m_body). Let the ConfigurableJoint pull m_coachRigidbody smoothly!
                if (mainBody != null)
                {
                    mainBody.MovePosition(nextPos);
                    mainBody.MoveRotation(nextRot);
                }
                else
                {
                    rootTr.SetPositionAndRotation(nextPos, nextRot);
                }

                // Emergency detached-wagon recovery only at large separation (>7.5m) with cooldown, never cycling on bumps
                Rigidbody coachBody = vehicle.VehicleRigidbody;
                if (coachBody != null
                    && coachBody != mainBody
                    && Time.unscaledTime - _lastWagonResetAt >= 1.5f
                    && Vector3.Distance(rootTr.position, coachBody.transform.position) > 7.5f)
                {
                    _lastWagonResetAt = Time.unscaledTime;
                    TeleportWagonSafely(vehicle, mainBody, rootTr);
                }
            }

            // Apply smoothed horse gallop & steering animations (overriding the 0 values written by vanilla FixedUpdate)
            if (horses != null)
            {
                for (int i = 0; i < horses.Count; i++)
                {
                    var horse = horses[i];
                    if (horse == null) continue;
                    horse.SetSpeedRatio(sample.SpeedRatio);
                    horse.SetTurnSpdRatio(sample.TurnRatio);
                }
            }
        }

        private static void TeleportWagonSafely(StageCoachVehicleControlBhv vehicle, Rigidbody mainBody, Transform rootTr)
        {
            if (vehicle == null) return;
            try
            {
                Physics.SyncTransforms();
                Rigidbody coachBody = vehicle.VehicleRigidbody;
                if (coachBody != null && coachBody != mainBody)
                {
                    GameObject coachObj = vehicle.GetCoachGObj();
                    Transform targetTr = coachObj != null ? coachObj.transform : rootTr;
                    Vector3 targetPos = targetTr.position;
                    Quaternion targetRot = targetTr.rotation;

                    if (!coachBody.isKinematic)
                    {
                        coachBody.velocity = Vector3.zero;
                        coachBody.angularVelocity = Vector3.zero;
                    }
                    // Directly set position/rotation instead of vanilla ResetWagon()'s rb.MovePosition(),
                    // which otherwise applies a large deferred physics impulse on the next step!
                    coachBody.position = targetPos;
                    coachBody.rotation = targetRot;
                    coachBody.transform.SetPositionAndRotation(targetPos, targetRot);
                    coachBody.ResetInertiaTensor();
                    if (!coachBody.isKinematic)
                    {
                        coachBody.velocity = Vector3.zero;
                        coachBody.angularVelocity = Vector3.zero;
                    }
                }
                Physics.SyncTransforms();
            }
            catch
            {
            }
        }

        private void RestoreLocalDrivingIfBlocked()
        {
            if (!_wasDriverLastTick)
            {
                _wasDriverLastTick = true;
                ResetCoachMotionTracking();
                var vehicle = _cachedVehicle ?? UnityEngine.Object.FindObjectOfType<StageCoachVehicleControlBhv>();
                RestoreVehicleDrivingMode(vehicle);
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
            if (!_arbiter.TryClaim(key, Time.unscaledTime, 8.0))
            {
                if (initiatorPeerId == SessionRules.GuestPeerId)
                {
                    _net.SendReliable(PacketType.ToastNotice, w => w.Put(ModLoc.T(
                        "Road fork has already been chosen",
                        "Дорога на развилке уже выбрана")));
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

            if (_net.IsHost)
            {
                // Host strictly requires IsRequestToHost, non-combat mode, and an exact permutation of active party GUIDs!
                if (!pkt.IsRequestToHost) return;
                GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
                if (mode == GameModeType.COMBAT || mode == GameModeType.MAIN_MENU)
                {
                    BroadcastCurrentPartyOrder();
                    return;
                }
                if (!IsExactActivePartyPermutation(pkt.OrderedActorGuids))
                {
                    _log.LogWarning(ModLoc.T(
                        "[RoadSync] Rejected invalid hero order from Guest.",
                        "[RoadSync] Отклонён некорректный порядок героев от Гостя."));
                    BroadcastCurrentPartyOrder();
                    return;
                }
                if (!_arbiter.TryClaim("party-order", Time.unscaledTime, 0.35))
                {
                    BroadcastCurrentPartyOrder();
                    return;
                }

                ApplyPartyOrderLocally(pkt.OrderedActorGuids);
                _net.SendReliable(PacketType.PartyOrderSync, new PartyOrderPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    IsRequestToHost = false,
                    OrderedActorGuids = pkt.OrderedActorGuids
                }.Write);
                _softResync.BroadcastAuthoritativeSoftPatch("party-order-guest");
                _pushToast(ModLoc.T(
                    $"{_net.PartnerName} reordered the party",
                    $"{_net.PartnerName} изменил порядок героев в отряде"));
                return;
            }

            ApplyPartyOrderLocally(pkt.OrderedActorGuids);
            if (pkt.SenderPeerId != _net.LocalPeerId)
            {
                _pushToast(ModLoc.T(
                    $"{_net.PartnerName} reordered the party",
                    $"{_net.PartnerName} изменил порядок героев в отряде"));
            }
        }

        private static bool IsExactActivePartyPermutation(uint[] candidate)
        {
            var party = SoftJsonResyncService.GetPartyActors();
            if (party == null || candidate == null || party.Count == 0 || candidate.Length != party.Count)
            {
                return false;
            }
            var expected = new HashSet<uint>();
            for (int i = 0; i < party.Count; i++)
            {
                if (party[i] != null && party[i].ActorGuid != 0) expected.Add(party[i].ActorGuid);
            }
            if (expected.Count != candidate.Length) return false;
            var seen = new HashSet<uint>();
            for (int i = 0; i < candidate.Length; i++)
            {
                if (candidate[i] == 0 || !expected.Contains(candidate[i]) || !seen.Add(candidate[i]))
                {
                    return false;
                }
            }
            return seen.Count == expected.Count;
        }

        private void ApplyPartyOrderLocally(uint[] orderedGuids)
        {
            if (orderedGuids == null || orderedGuids.Length == 0) return;

            _applyingPartyOrderDepth++;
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
                _log.LogWarning(ModLoc.T(
                    $"[RoadSync] Error applying party order: {ex.Message}",
                    $"[RoadSync] Ошибка применения порядка отряда: {ex.Message}"));
            }
            finally
            {
                _applyingPartyOrderDepth--;
            }
        }

        private static void OnHeroRibbonReleasePostfix(HeroRibbonContainerBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst.IsApplyingPartyOrder || !inst._net.IsPartnerConnected) return;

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
                _log.LogInfo(ModLoc.T(
                    $"[RoadSync] Road fork choice #{winningOptionIndex} queued until fork icons appear.",
                    $"[RoadSync] Выбор развилки #{winningOptionIndex} поставлен в очередь до появления иконок развилки."));
            }
        }

        private bool TryApplyForkSelectionNow(int winningOptionIndex)
        {
            _applyingForkDecisionDepth++;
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
                _log.LogWarning(ModLoc.T(
                    $"[RoadSync] Failed to apply fork choice #{winningOptionIndex}: {ex.Message}",
                    $"[RoadSync] Не удалось применить выбор развилки #{winningOptionIndex}: {ex.Message}"));
                return false;
            }
            finally
            {
                _applyingForkDecisionDepth--;
            }
        }

        private static void IsPlayerInputEnabledPostfix(ref bool __result)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected) return;
            if (!inst.IsLocalPlayerDriver || (Dd2RadminCoopRuntime.Instance != null && Dd2RadminCoopRuntime.Instance.IsDelaySyncLockActive))
            {
                __result = false;
            }
        }

        private static bool VehicleFixedUpdatePrefix(StageCoachVehicleControlBhv __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected || __instance == null) return true;

            inst._cachedVehicle = __instance;
            if (inst.IsLocalPlayerDriver)
            {
                return true;
            }

            // Keep FixedUpdate running for Passenger so camera targets, horse ground tilt,
            // and road triggers continue updating smoothly — while blocking local motion!
            StopPassengerInternalMotion(__instance);
            if (ProfileCheckpointCoordinator.GetCurrentGameMode() == GameModeType.DRIVING)
            {
                inst.PreparePassengerCoachInFixedUpdatePrefix(__instance);
            }
            return true;
        }

        private static void VehicleFixedUpdatePostfix(StageCoachVehicleControlBhv __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected || __instance == null) return;
            if (ProfileCheckpointCoordinator.GetCurrentGameMode() != GameModeType.DRIVING) return;

            if (inst.IsLocalPlayerDriver)
            {
                inst.StepDriverTelemetryInFixedUpdate(__instance);
                return;
            }

            inst.ApplyPassengerCoachInFixedUpdatePostfix(__instance);
        }

        private static bool RoadIndicatorClickPrefix(RoadIndicatorUIBhv __instance)
        {
            var inst = Instance;
            if (inst == null || inst.IsApplyingForkDecision || !inst._net.IsPartnerConnected) return true;

            if (CoopInput.IsRightMouseHeld()) return false;

            int optionIdx = OptionIndexRef(__instance);
            inst.HandleLocalForkOptionClicked(optionIdx);
            return false;
        }

        private static void MinimapPulsesCompletePostfix()
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsHost || !inst._net.IsPartnerConnected) return;
            inst._pendingMinimapScoutSyncAt = Time.unscaledTime + 0.25f;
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
            return inst.IsLocalPlayerDriver || inst.IsForcingRoadEvent || inst.IsIntersectionRoadEvent(__instance);
        }

        private static bool RoadEventUpdatePrefix(RoadEventBhv __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected) return true;
            // Always allow intersection RoadEventBhv (contains TriggerIntersectionBhv) and forced partner events to run on Passenger
            // so road fork choices (RoadIndicatorUIBhv) and forced event coroutines always complete!
            bool isForced = __instance != null && inst._forcedRoadEventIds.Contains(__instance.GetInstanceID());
            return inst.IsLocalPlayerDriver || inst.IsForcingRoadEvent || isForced || inst.IsIntersectionRoadEvent(__instance);
        }

        private static void RoadEventSequencePrefix(RoadEventBhv __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected || inst.IsForcingRoadEvent) return;
            if (inst.IsLocalPlayerDriver && __instance != null)
            {
                string eventKey;
                bool isSpecial = false;
                if (!string.IsNullOrEmpty(__instance.RoadEventId))
                {
                    eventKey = __instance.RoadEventId;
                }
                else if (inst.IsIntersectionRoadEvent(__instance))
                {
                    eventKey = IntersectionSyntheticId;
                }
                else if (inst.IsNarrationPanelRoadEvent(__instance))
                {
                    eventKey = NarrationPanelSyntheticId;
                    isSpecial = true;
                }
                else
                {
                    string objName = __instance.gameObject != null ? __instance.gameObject.name : string.Empty;
                    eventKey = !string.IsNullOrEmpty(objName) ? (EmptyIdRoadEventPrefix + objName) : string.Empty;
                    isSpecial = !string.IsNullOrEmpty(eventKey);
                }

                if (string.IsNullOrEmpty(eventKey)) return;

                Vector3 pos = __instance.transform.position;
                if (isSpecial)
                {
                    CoopDiagLog.Write("ROAD_EVENT_OUT", $"key={eventKey} pos=({pos.x:F1},{pos.z:F1})");
                }

                inst._net.SendReliable(PacketType.RoadEventTriggered, w =>
                {
                    w.Put(eventKey);
                    w.Put(pos.x);
                    w.Put(pos.z);
                });
            }
        }

        private static void TriggerNarrationPanelExecutePostfix(TriggerNarrationPanelBhv __instance)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected || __instance == null) return;
            try
            {
                var panelType = NarrationPanelTypeRef(__instance);
                var info = SelectedNarrationPanelInfoRef(__instance);
                string evId = info != null ? info.m_eventId : "null";
                CoopDiagLog.Write("NARRATION_PANEL_EXEC", $"type={panelType} eventId={evId} obj={__instance.gameObject.name}");
            }
            catch
            {
            }
        }

        // =========================================================================
        // ROAD HERO BARKS & BANTER TEXT VARIANT SYNC (Host-Authoritative in DRIVING)
        // =========================================================================

        public void OnRoadBarkSyncReceived(RoadBarkSyncPacket pkt)
        {
            if (pkt == null || !_net.IsGuest || !_net.IsPartnerConnected) return;
            if (ProfileCheckpointCoordinator.GetCurrentGameMode() != GameModeType.DRIVING) return;
            if (pkt.ActorGuid == 0 || string.IsNullOrEmpty(pkt.BarkKey)) return;

            PruneStaleBarkTrackers();

            if (pkt.TextPatchOnly)
            {
                if (pkt.VariantIndex < 0) return;

                // 1) If Guest's local ApplyTickTrigger/ApplyActOut already spawned this bark, re-localize it to Host's exact variant
                for (int i = _recentGameplayBarks.Count - 1; i >= 0; i--)
                {
                    var rec = _recentGameplayBarks[i];
                    if (!ReferenceEquals(rec.Instance, null) && rec.Instance != null && rec.Instance.gameObject.activeInHierarchy
                        && rec.ActorGuid == pkt.ActorGuid
                        && string.Equals(rec.BarkKey, pkt.BarkKey, StringComparison.Ordinal))
                    {
                        _recentGameplayBarks.RemoveAt(i);
                        ApplyForcedVariantToBarkInstance(rec.Instance, pkt.BarkKey, pkt.VariantIndex);
                        CoopDiagLog.Write("ROAD_BARK_PATCH", $"actor={pkt.ActorGuid} key={pkt.BarkKey} var={pkt.VariantIndex}");
                        return;
                    }
                }

                // 2) Otherwise queue the variant index so Guest's imminent ApplyTickTrigger/ApplyActOut uses it directly
                _pendingBanterVariants.Add(new PendingBanterVariant
                {
                    ActorGuid = pkt.ActorGuid,
                    BarkKey = pkt.BarkKey,
                    VariantIndex = pkt.VariantIndex,
                    ReceivedAt = Time.unscaledTime
                });
                return;
            }

            if (SpawnActorBarkMethod == null || DefaultEventReferenceBoxed == null) return;
            if (!SingletonMonoBehaviour<BarkSpawnerSingleton>.HasInstance(false)) return;
            var spawner = SingletonMonoBehaviour<BarkSpawnerSingleton>.Instance;
            if (ReferenceEquals(spawner, null) || spawner == null) return;

            BarkDisplayType displayType = ResolveBarkDisplayType(pkt.DisplayTypeName);
            SourceType sourceType = ResolveSourceType(pkt.SourceTypeName);

            bool prevApplying = _applyingRemoteBark;
            int prevForced = _forcedBarkRandomIndex;
            _applyingRemoteBark = true;
            _forcedBarkRandomIndex = pkt.VariantIndex;
            try
            {
                SpawnActorBarkMethod.Invoke(spawner, new object[]
                {
                    pkt.ActorGuid,
                    pkt.BarkKey,
                    displayType,
                    sourceType,
                    pkt.SourceId ?? string.Empty,
                    DefaultEventReferenceBoxed
                });
                CoopDiagLog.Write("ROAD_BARK_APPLY", $"actor={pkt.ActorGuid} key={pkt.BarkKey} var={pkt.VariantIndex}");
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[RoadSync] Error playing hero bark ({pkt.BarkKey}): {ex.Message}",
                    $"[RoadSync] Ошибка воспроизведения реплики героя ({pkt.BarkKey}): {ex.Message}"));
            }
            finally
            {
                _applyingRemoteBark = prevApplying;
                _forcedBarkRandomIndex = prevForced;
            }
        }

        private void ApplyForcedVariantToBarkInstance(BarkInstanceBhv barkInstance, string barkKey, int variantIndex)
        {
            if (ReferenceEquals(barkInstance, null) || barkInstance == null || string.IsNullOrEmpty(barkKey) || variantIndex < 0) return;
            int prevForced = _forcedBarkRandomIndex;
            _forcedBarkRandomIndex = variantIndex;
            try
            {
                var ctx = barkInstance.DataContext;
                if (!ReferenceEquals(ctx, null) && ctx != null)
                {
                    ctx.SetStringValue("bark_text", barkKey);
                }
            }
            catch
            {
            }
            finally
            {
                _forcedBarkRandomIndex = prevForced;
            }
        }

        private void PruneStaleBarkTrackers()
        {
            float now = Time.unscaledTime;
            for (int i = _pendingBanterVariants.Count - 1; i >= 0; i--)
            {
                if (now - _pendingBanterVariants[i].ReceivedAt > 4.0f)
                {
                    _pendingBanterVariants.RemoveAt(i);
                }
            }
            for (int i = _recentGameplayBarks.Count - 1; i >= 0; i--)
            {
                var rec = _recentGameplayBarks[i];
                if (now - rec.SpawnedAt > 4.0f || ReferenceEquals(rec.Instance, null) || rec.Instance == null)
                {
                    _recentGameplayBarks.RemoveAt(i);
                }
            }
        }

        private int ConsumePendingBanterVariant(uint actorGuid, string barkKey)
        {
            PruneStaleBarkTrackers();
            for (int i = 0; i < _pendingBanterVariants.Count; i++)
            {
                var p = _pendingBanterVariants[i];
                if (p.ActorGuid == actorGuid && string.Equals(p.BarkKey, barkKey, StringComparison.Ordinal))
                {
                    _pendingBanterVariants.RemoveAt(i);
                    return p.VariantIndex;
                }
            }
            return -1;
        }

        private static BarkDisplayType ResolveBarkDisplayType(string name)
        {
            if (!string.IsNullOrEmpty(name))
            {
                try
                {
                    var resolved = CustomEnum<BarkDisplayType>.Cast(name);
                    if (resolved != null) return resolved;
                }
                catch
                {
                }
            }
            return BarkDisplayType.NEUTRAL;
        }

        private static SourceType ResolveSourceType(string name)
        {
            if (!string.IsNullOrEmpty(name))
            {
                try
                {
                    var resolved = CustomEnum<SourceType>.Cast(name);
                    if (resolved != null) return resolved;
                }
                catch
                {
                }
            }
            return SourceType.DRIVING;
        }

        private static bool GuestSuppressRoadBarkPrefix()
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected || !inst._net.IsGuest) return true;
            return ProfileCheckpointCoordinator.GetCurrentGameMode() != GameModeType.DRIVING;
        }

        private static bool GuestSuppressBarkManagerProcessPrefix(BarkManager __instance, ref bool __result)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected || !inst._net.IsGuest) return true;
            if (ProfileCheckpointCoordinator.GetCurrentGameMode() != GameModeType.DRIVING) return true;

            try { __instance?.ClearBarkTriggerQueue(); } catch { }
            __result = false;
            return false;
        }

        private static void GameplayBanterEnterPrefix()
        {
            var inst = Instance;
            if (inst != null) inst._inGameplayBanterDepth++;
        }

        private static void GameplayBanterExitFinalizer()
        {
            var inst = Instance;
            if (inst != null && inst._inGameplayBanterDepth > 0) inst._inGameplayBanterDepth--;
        }

        private static void SpawnActorBarkPrefix(uint actorGuid, string barkKey)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected) return;
            if (ProfileCheckpointCoordinator.GetCurrentGameMode() != GameModeType.DRIVING) return;

            if (inst._net.IsHost)
            {
                inst._capturingBarkRandomIndex = true;
                inst._capturedBarkRandomIndex = -1;
            }
            else if (inst._net.IsGuest && !inst._applyingRemoteBark && inst._inGameplayBanterDepth > 0)
            {
                int pendingVar = inst.ConsumePendingBanterVariant(actorGuid, barkKey);
                if (pendingVar >= 0)
                {
                    inst._forcedBarkRandomIndex = pendingVar;
                }
            }
        }

        private static void SpawnActorBarkPostfix(
            uint actorGuid,
            string barkKey,
            BarkDisplayType barkDisplayType,
            SourceType sourceType,
            string sourceId,
            BarkInstanceBhv __result)
        {
            var inst = Instance;
            if (inst == null || !inst._net.IsPartnerConnected) return;
            if (ProfileCheckpointCoordinator.GetCurrentGameMode() != GameModeType.DRIVING) return;

            if (inst._net.IsHost)
            {
                int capturedIdx = inst._capturedBarkRandomIndex;

                if (actorGuid == 0 || string.IsNullOrEmpty(barkKey)) return;

                bool isGameplayBanter = inst._inGameplayBanterDepth > 0;
                var pkt = new RoadBarkSyncPacket
                {
                    ActorGuid = actorGuid,
                    BarkKey = barkKey,
                    DisplayTypeName = barkDisplayType != null ? barkDisplayType.GetName() : string.Empty,
                    SourceTypeName = sourceType != null ? sourceType.GetName() : string.Empty,
                    SourceId = sourceId ?? string.Empty,
                    VariantIndex = capturedIdx,
                    TextPatchOnly = isGameplayBanter
                };
                inst._net.SendReliable(PacketType.RoadBarkSync, pkt.Write);
                CoopDiagLog.Write("ROAD_BARK_OUT", $"actor={actorGuid} key={barkKey} var={capturedIdx} patchOnly={isGameplayBanter}");
            }
            else if (inst._net.IsGuest && !inst._applyingRemoteBark)
            {
                if (inst._inGameplayBanterDepth > 0 && !ReferenceEquals(__result, null) && __result != null && !string.IsNullOrEmpty(barkKey))
                {
                    inst.PruneStaleBarkTrackers();
                    inst._recentGameplayBarks.Add(new RecentGameplayBark
                    {
                        Instance = __result,
                        ActorGuid = actorGuid,
                        BarkKey = barkKey,
                        SpawnedAt = Time.unscaledTime
                    });
                }
            }
        }

        private static Exception SpawnActorBarkFinalizer(Exception __exception)
        {
            var inst = Instance;
            if (inst != null)
            {
                inst._capturingBarkRandomIndex = false;
                inst._capturedBarkRandomIndex = -1;
                inst._forcedBarkRandomIndex = -1;
            }
            return __exception;
        }

        private static bool NextRandomStringsIndexPrefix(int stringCount, ref int __result)
        {
            var inst = Instance;
            if (inst == null || inst._forcedBarkRandomIndex < 0 || stringCount <= 0) return true;
            __result = Mathf.Clamp(inst._forcedBarkRandomIndex, 0, stringCount - 1);
            return false;
        }

        private static void NextRandomStringsIndexPostfix(int __result)
        {
            var inst = Instance;
            if (inst != null && inst._capturingBarkRandomIndex)
            {
                inst._capturedBarkRandomIndex = __result;
            }
        }
    }
}
