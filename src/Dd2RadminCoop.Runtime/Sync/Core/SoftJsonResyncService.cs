using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Assets.Code.Actor;
using Assets.Code.Actor.Events;
using Assets.Code.Affinity;
using Assets.Code.Combat;
using Assets.Code.Data;
using Assets.Code.Game;
using Assets.Code.Game.Events;
using Assets.Code.Game.StageCoach;
using Assets.Code.Inn;
using Assets.Code.Item;
using Assets.Code.Item.Events;
using Assets.Code.Library;
using Assets.Code.Map;
using Assets.Code.Map.Minimap;
using Assets.Code.Math;
using Assets.Code.Memory;
using Assets.Code.Profile;
using Assets.Code.Roster;
using Assets.Code.Run;
using Assets.Code.Trinket;
using Assets.Code.UI;
using Assets.Code.UI.Items;
using Assets.Code.UI.Managers;
using Assets.Code.UI.Screens;
using Assets.Code.UI.Widgets;
using Dd2RadminCoop.Core.Localization;
using Assets.Code.Utils;
using Assets.Code.Utils.Serialization;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Core.Serialization;

namespace Dd2RadminCoop.Plugin.Sync.Core
{
    public sealed class SoftJsonResyncService
    {
        private static readonly AccessTools.FieldRef<GameTypeMgr, RosterManager> RosterMgrRef =
            AccessTools.FieldRefAccess<GameTypeMgr, RosterManager>("m_RosterManager");

        private static readonly AccessTools.FieldRef<GameTypeMgr, ItemInventory> PlayerInvRef =
            AccessTools.FieldRefAccess<GameTypeMgr, ItemInventory>("m_PlayerInventory");

        private static readonly AccessTools.FieldRef<GameTypeMgr, Assets.Code.Game.StageCoach.StageCoach> StageCoachRef =
            AccessTools.FieldRefAccess<GameTypeMgr, Assets.Code.Game.StageCoach.StageCoach>("m_StageCoach");

        private static readonly AccessTools.FieldRef<GameTypeMgr, RunValues> RunValuesRef =
            AccessTools.FieldRefAccess<GameTypeMgr, RunValues>("m_RunValues");

        private static readonly AccessTools.FieldRef<MapMgrBhv, MinimapMgrBhv> MapMinimapMgrRef =
            AccessTools.FieldRefAccess<MapMgrBhv, MinimapMgrBhv>("m_minimapMgr");

        private static readonly AccessTools.FieldRef<MinimapMgrBhv, Assets.Code.Map.Map> MinimapMapRef =
            AccessTools.FieldRefAccess<MinimapMgrBhv, Assets.Code.Map.Map>("m_mapRef");

        private static readonly AccessTools.FieldRef<MinimapMgrBhv, List<List<MinimapRow>>> MinimapIconRowsRef =
            AccessTools.FieldRefAccess<MinimapMgrBhv, List<List<MinimapRow>>>("m_iconRows");

        private static readonly AccessTools.FieldRef<MinimapMgrBhv, bool> MinimapShowingRef =
            AccessTools.FieldRefAccess<MinimapMgrBhv, bool>("m_showing");

        private static readonly AccessTools.FieldRef<GameTypeMgr, AffinityManager> AffinityMgrRef =
            AccessTools.FieldRefAccess<GameTypeMgr, AffinityManager>("m_AffinityManager");

        private static readonly AccessTools.FieldRef<CombatBhv, Battle> CombatBattleRef =
            AccessTools.FieldRefAccess<CombatBhv, Battle>("m_Battle");

        private static readonly AccessTools.FieldRef<Battle, BattleTeams> BattleTeamsRef =
            AccessTools.FieldRefAccess<Battle, BattleTeams>("m_BattleTeams");

        private static readonly AccessTools.FieldRef<Assets.Code.Game.StageCoach.StageCoach, DataItemInventory> CoachGeneralSlotsRef =
            AccessTools.FieldRefAccess<Assets.Code.Game.StageCoach.StageCoach, DataItemInventory>("m_generalSlots");

        private static readonly AccessTools.FieldRef<Assets.Code.Game.StageCoach.StageCoach, DataItemInventory> CoachTrophySlotsRef =
            AccessTools.FieldRefAccess<Assets.Code.Game.StageCoach.StageCoach, DataItemInventory>("m_trophySlots");

        private static readonly AccessTools.FieldRef<Assets.Code.Game.StageCoach.StageCoach, DataItemInventory> CoachPetSlotsRef =
            AccessTools.FieldRefAccess<Assets.Code.Game.StageCoach.StageCoach, DataItemInventory>("m_petSlots");

        private static readonly AccessTools.FieldRef<Assets.Code.Game.StageCoach.StageCoach, DataItemInventory> CoachFlameSlotsRef =
            AccessTools.FieldRefAccess<Assets.Code.Game.StageCoach.StageCoach, DataItemInventory>("m_flameSlots");

        private static readonly AccessTools.FieldRef<Assets.Code.Game.StageCoach.StageCoach, StageCoachSkinDefinition> CoachSkinRef =
            AccessTools.FieldRefAccess<Assets.Code.Game.StageCoach.StageCoach, StageCoachSkinDefinition>("m_stageCoachSkin");

        private static readonly AccessTools.FieldRef<ProfileInstance, string> ProfileLastCoachSkinRef =
            AccessTools.FieldRefAccess<ProfileInstance, string>("m_LastStageCoachSkin");

        private static readonly AccessTools.FieldRef<ActorInstance, TrinketItemInventory> ActorTrinketInvRef =
            AccessTools.FieldRefAccess<ActorInstance, TrinketItemInventory>("m_TrinketInventory");

        private static readonly AccessTools.FieldRef<ActorInstance, MemoryItemInventory> ActorMemoryInvRef =
            AccessTools.FieldRefAccess<ActorInstance, MemoryItemInventory>("m_MemoryInventory");

        private static readonly AccessTools.FieldRef<TrinketItemInventory, DataContainer> TrinketSetDataContainerRef =
            AccessTools.FieldRefAccess<TrinketItemInventory, DataContainer>("m_TrinketSetDataContainer");

        private static readonly AccessTools.FieldRef<ActorInstance, float> ActorHpFieldRef =
            AccessTools.FieldRefAccess<ActorInstance, float>("m_Hp");

        private static readonly AccessTools.FieldRef<ActorInstance, float> ActorPrevHpMaxFieldRef =
            AccessTools.FieldRefAccess<ActorInstance, float>("m_PreviousHpMax");

        private static readonly PropertyInfo SavedRcProp = AccessTools.Property(typeof(RandomContainer), "s_Saved");
        private static readonly FieldInfo SavedRcField = AccessTools.Field(typeof(RandomContainer), "s_SavedInstance");
        private static readonly PropertyInfo UnsavedRcProp = AccessTools.Property(typeof(RandomContainer), "s_Unsaved");
        private static readonly FieldInfo UnsavedRcField = AccessTools.Field(typeof(RandomContainer), "s_UnsavedInstance");
        private static readonly MethodInfo SaveCurrentStateMethod = AccessTools.Method(typeof(RandomContainer), "SaveCurrentState");
        private static readonly FieldInfo CurrentStateContainerField = AccessTools.Field(typeof(RandomContainer), "m_currentStateIdentifierContainer");

        private static readonly string[] UnityStateFieldNames = { "s0", "s1", "s2", "s3" };
        private static readonly FieldInfo[] UnityStateFields =
        {
            AccessTools.Field(typeof(UnityEngine.Random.State), "s0"),
            AccessTools.Field(typeof(UnityEngine.Random.State), "s1"),
            AccessTools.Field(typeof(UnityEngine.Random.State), "s2"),
            AccessTools.Field(typeof(UnityEngine.Random.State), "s3")
        };

        private static readonly string[] TrackedRunValueKeys =
        {
            "torch",
            "hero_upgrade_points",
            "stage_coach_wheels",
            "stage_coach_armor",
            "doom",
            "escalation"
        };

        private static readonly FieldInfo RunValuesMapField =
            AccessTools.Field(typeof(RunValues), "m_Values");

        private static readonly MethodInfo RunValuesUpdateCachedMinMaxMethod =
            AccessTools.Method(typeof(RunValues), "UpdateCachedRunStatMinMaxValues");

        private static readonly MethodInfo InvUiPopulateSlotsMethod = AccessTools.Method(typeof(InventoryUiBhv), "PopulateSlots");
        private static readonly MethodInfo InvUiCheckOverfillMethod = AccessTools.Method(typeof(InventoryUiBhv), "CheckOverfill");
        private static readonly MethodInfo InvSlotCountUpdateMethod = AccessTools.Method(typeof(InventorySlotCountBhv), "UpdateSlotCount");
        private static readonly MethodInfo CharSheetPopulateMethod = AccessTools.Method(typeof(CharacterSheetUiBhv), "PopulateSheet");
        private static readonly MethodInfo StageCoachRefreshMethod = AccessTools.Method(typeof(StageCoachConfigUiBhv), "Refresh");
        private static readonly MethodInfo StageCoachRefreshStatsMethod = AccessTools.Method(typeof(StageCoachConfigUiBhv), "RefreshStats");
        private static readonly MethodInfo StageCoachUiStatsUpdateMethod = AccessTools.Method(typeof(StageCoachUiStatsBhv), "UpdateStats", new[] { typeof(bool) });
        private static readonly MethodInfo TrainerUpdatePointsMethod = AccessTools.Method(typeof(InnUpgradeSkillsBhv), "UpdateSkillPointLabel");
        private static readonly MethodInfo CurrencyRefreshMethod = AccessTools.Method(typeof(CurrencyContainerBhv), "Refresh");
        private static readonly MethodInfo HospitalUpdateValuesMethod = AccessTools.Method(typeof(HospitalScreenBhv), "UpdateValues");
        private static readonly MethodInfo HospitalUpdateQuirksMethod = AccessTools.Method(typeof(HospitalScreenBhv), "UpdateQuirks");
        private static readonly MethodInfo HospitalUpdateDiseasesMethod = AccessTools.Method(typeof(HospitalScreenBhv), "UpdateDiseases");
        private static readonly MethodInfo HospitalUpdateTreatBtnsMethod = AccessTools.Method(typeof(HospitalScreenBhv), "UpdateTreatQuirksButtons");
        private static readonly MethodInfo HospitalUpdateHealCostMethod = AccessTools.Method(typeof(HospitalScreenBhv), "UpdateHealCost");
        private static readonly MethodInfo StoreRefreshSlotsMethod = AccessTools.Method(typeof(StoreUiBhv), "RefreshSlots");
        private static readonly MethodInfo StoreRefreshLabelsMethod = AccessTools.Method(typeof(StoreUiBhv), "RefreshLabels");
        private static readonly MethodInfo BattleInfoRefreshActorsMethod = AccessTools.Method(typeof(BattleInfoUiBhv), "RefreshActorInfos", new[] { typeof(bool), typeof(bool) });
        private static readonly MethodInfo BattleInfoQueryTurnOrderMethod = AccessTools.Method(typeof(BattleInfoUiBhv), "QueryTurnOrder", new[] { typeof(bool) });
        private static readonly MethodInfo BattleInfoRefreshPortraitsMethod = AccessTools.Method(typeof(BattleInfoUiBhv), "RefreshTurnOrderPortraits");

        private readonly CoopNetworkTransport _net;
        private readonly ManualLogSource _log;
        private const int MaxCachedDigests = 32;
        private readonly Dictionary<string, string> _localDigests = new Dictionary<string, string>();
        private readonly Dictionary<string, string> _remoteDigests = new Dictionary<string, string>();
        private readonly Queue<string> _localDigestOrder = new Queue<string>();
        private readonly Queue<string> _remoteDigestOrder = new Queue<string>();
        private SoftJsonStatePatchPacket _deferredCombatPatch;
        private float _lastSoftPatchTime;

        private static void PutBoundedDigest(Dictionary<string, string> map, Queue<string> order, string key, string value)
        {
            if (!map.ContainsKey(key))
            {
                order.Enqueue(key);
                while (order.Count > MaxCachedDigests)
                {
                    string oldest = order.Dequeue();
                    map.Remove(oldest);
                }
            }
            map[key] = value;
        }

        public void FlushDeferredCombatPatchIfSafe()
        {
            if (_deferredCombatPatch == null) return;
            if (!CombatBhv.HasInstance(false)
                || CombatBhv.Instance == null
                || CombatBhv.Instance.CurrentBattleState == BattleState.IN_TURN_SELECT)
            {
                var pkt = _deferredCombatPatch;
                _deferredCombatPatch = null;
                ApplyIncomingSoftPatch(pkt);
            }
        }

        public static bool IsApplyingPatch { get; private set; }
        public int SoftResyncsApplied { get; private set; }

        public SoftJsonResyncService(CoopNetworkTransport net, ManualLogSource log)
        {
            _net = net;
            _log = log;
        }

        public void Reset()
        {
            _localDigests.Clear();
            _remoteDigests.Clear();
            _localDigestOrder.Clear();
            _remoteDigestOrder.Clear();
            _deferredCombatPatch = null;
        }

        public static IReadOnlyList<ActorInstance> GetPartyActors()
        {
            try
            {
                var gt = Singleton<GameTypeMgr>.Instance;
                var roster = gt != null ? RosterMgrRef(gt) : null;
                if (roster != null)
                {
                    return roster.GetPartyActors() ?? Array.Empty<ActorInstance>();
                }
            }
            catch
            {
            }
            return Array.Empty<ActorInstance>();
        }

        public string ComputeCanonicalDigest(bool includeInventoryAndValues = true)
        {
            var sb = new StringBuilder(512);
            sb.Append("seed=").Append(DeterministicRngPatch.ReadCurrentRunSeed());

            foreach (var actor in GetPartyActors().OrderBy(a => a.ActorGuid))
            {
                sb.Append('|').Append(actor.ActorGuid)
                  .Append(':').Append(actor.ActorDataId)
                  .Append(":hp=").Append(Math.Round(actor.HpRounded, 1))
                  .Append(":st=").Append(Math.Round(actor.Stress, 1))
                  .Append(":pos=").Append(actor.TeamPosition);

                if (includeInventoryAndValues)
                {
                    try
                    {
                        if (actor.SaveToJson() is JObject aj)
                        {
                            if (aj["TokenContainer"] != null)
                            {
                                sb.Append(":tok=").Append(StateHasher.ComputeHex(aj["TokenContainer"].ToString(Newtonsoft.Json.Formatting.None)));
                            }
                            if (aj["DotContainer"] != null)
                            {
                                sb.Append(":dot=").Append(StateHasher.ComputeHex(aj["DotContainer"].ToString(Newtonsoft.Json.Formatting.None)));
                            }
                            if (aj["BuffContainer"] != null)
                            {
                                sb.Append(":buf=").Append(StateHasher.ComputeHex(aj["BuffContainer"].ToString(Newtonsoft.Json.Formatting.None)));
                            }
                        }
                    }
                    catch
                    {
                    }
                    AppendInventorySummary(sb, actor.GetTrinketInventory());
                    AppendInventorySummary(sb, actor.GetCombatSkillInventory());
                }
            }

            if (includeInventoryAndValues)
            {
                try
                {
                    var gt = Singleton<GameTypeMgr>.Instance;
                    var inv = gt != null ? PlayerInvRef(gt) : null;
                    if (inv != null)
                    {
                        sb.Append("|bag=");
                        AppendInventorySummary(sb, inv);
                    }

                    var rv = gt != null ? RunValuesRef(gt) : null;
                    if (rv != null)
                    {
                        if (rv.GetIsValueTypeActive(RunValueType.STAGE_COACH_WHEELS))
                            sb.Append("|wh=").Append(Math.Round(rv.GetValue(RunValueType.STAGE_COACH_WHEELS), 1));
                        if (rv.GetIsValueTypeActive(RunValueType.STAGE_COACH_ARMOR))
                            sb.Append("|ar=").Append(Math.Round(rv.GetValue(RunValueType.STAGE_COACH_ARMOR), 1));
                        if (rv.GetIsValueTypeActive(RunValueType.HERO_UPGRADE_POINTS))
                            sb.Append("|mp=").Append(Math.Round(rv.GetValue(RunValueType.HERO_UPGRADE_POINTS), 1));
                    }
                }
                catch
                {
                }
            }

            return StateHasher.ComputeHex(sb.ToString());
        }

        public void ReportAndVerifyState(string contextTag)
        {
            if (!_net.IsPartnerConnected || string.IsNullOrEmpty(contextTag)) return;

            string myHash = ComputeCanonicalDigest(includeInventoryAndValues: true);
            PutBoundedDigest(_localDigests, _localDigestOrder, contextTag, myHash);

            _net.SendReliable(PacketType.StateDigestReport, w =>
            {
                w.Put(contextTag);
                w.Put(myHash);
            });

            if (CoopDiagLog.IsEnabled)
            {
                CoopDiagLog.Write("DIGEST_OUT", $"ctx={contextTag} hash={myHash} {CoopDiagLog.BuildRngSummary()} party={CoopDiagLog.BuildActorsSummary(GetPartyActors())}");
            }
            EvaluateContext(contextTag);
        }

        public void OnDigestReceived(string contextTag, string partnerHash)
        {
            if (string.IsNullOrEmpty(contextTag)) return;
            PutBoundedDigest(_remoteDigests, _remoteDigestOrder, contextTag, partnerHash ?? string.Empty);
            CoopDiagLog.Write("DIGEST_IN", $"ctx={contextTag} partnerHash={partnerHash}");
            EvaluateContext(contextTag);
        }

        public void BroadcastPeerGearPatch(string reasonTag)
        {
            if (!_net.IsPartnerConnected) return;
            BroadcastSoftPatchInternal(reasonTag ?? "peer-gear", includeRngAndRunValues: _net.IsHost);
        }

        public void BroadcastAuthoritativeSoftPatch(string reasonTag)
        {
            if (!_net.IsHost || !_net.IsPartnerConnected) return;
            BroadcastSoftPatchInternal(reasonTag ?? "manual", includeRngAndRunValues: true);
        }

        private void BroadcastSoftPatchInternal(string reasonTag, bool includeRngAndRunValues)
        {
            try
            {
                var root = new JObject
                {
                    ["reason"] = reasonTag ?? "manual",
                    ["isPeerGear"] = !includeRngAndRunValues
                };

                if (includeRngAndRunValues)
                {
                    root["nextActorGuid"] = DeterministicRngPatch.GetNextActorGuid();
                    root["seed"] = DeterministicRngPatch.ReadCurrentRunSeed();
                }

                var actorsArr = new JArray();
                var seenGuids = new HashSet<uint>();
                foreach (var actor in GetAllSyncableActors())
                {
                    if (actor == null || !seenGuids.Add(actor.ActorGuid)) continue;
                    JToken actorJson = actor.SaveToJson();
                    if (actorJson != null)
                    {
                        actorsArr.Add(new JObject
                        {
                            ["guid"] = actor.ActorGuid,
                            ["data"] = actorJson
                        });
                    }
                }
                root["actors"] = actorsArr;

                var gt = Singleton<GameTypeMgr>.Instance;
                if (gt != null)
                {
                    var inv = PlayerInvRef(gt);
                    if (inv != null)
                    {
                        JToken invJson = inv.SaveToJson();
                        if (invJson != null) root["playerInventory"] = invJson;
                    }

                    var coach = StageCoachRef(gt);
                    if (coach != null)
                    {
                        JToken coachJson = coach.SaveToJson();
                        if (coachJson != null) root["stageCoach"] = coachJson;
                        string skinId = coach.GetStageCoachSkinId();
                        if (!string.IsNullOrEmpty(skinId)) root["stageCoachSkinId"] = skinId;
                    }

                    if (includeRngAndRunValues)
                    {
                        var runValues = RunValuesRef(gt);
                        if (runValues != null)
                        {
                            var valuesObj = new JObject();
                            var addedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                            // Collect ALL active RunValues dynamically from m_Values first
                            try
                            {
                                if (RunValuesMapField?.GetValue(runValues) is System.Collections.IDictionary rvDict)
                                {
                                    foreach (object keyObj in rvDict.Keys)
                                    {
                                        if (keyObj is RunValueType rvt && runValues.GetIsValueTypeActive(rvt))
                                        {
                                            string k = rvt.GetName();
                                            if (!string.IsNullOrEmpty(k) && addedKeys.Add(k))
                                            {
                                                valuesObj[k] = runValues.GetValue(rvt);
                                            }
                                        }
                                    }
                                }
                            }
                            catch
                            {
                            }

                            // Fallback to tracked keys in case m_Values reflection changes
                            foreach (string key in TrackedRunValueKeys)
                            {
                                if (addedKeys.Contains(key)) continue;
                                try
                                {
                                    RunValueType rvt = RunValueType.Parse(key);
                                    if (rvt != null && runValues.GetIsValueTypeActive(rvt))
                                    {
                                        valuesObj[key] = runValues.GetValue(rvt);
                                    }
                                }
                                catch
                                {
                                }
                            }
                            root["runValues"] = valuesObj;
                        }

                        var affinityMgr = AffinityMgrRef(gt);
                        if (affinityMgr != null)
                        {
                            JToken affJson = affinityMgr.SaveToJson();
                            if (affJson != null) root["affinityManager"] = affJson;
                        }

                        if (ProfileCheckpointCoordinator.GetCurrentGameMode() == GameModeType.INN)
                        {
                            try
                            {
                                var storeInv = Singleton<InnBhv>.Instance?.GetInnInstance()?.StoreInventory;
                                JToken storeJson = storeInv?.SaveToJson();
                                if (storeJson != null) root["innStoreInventory"] = storeJson;
                            }
                            catch
                            {
                            }
                        }
                    }
                }

                if (includeRngAndRunValues)
                {
                    JObject rngBundle = CaptureRandomContainersJson();
                    if (rngBundle != null)
                    {
                        root["rngBundle"] = rngBundle;
                    }

                    JToken minimapJson = CaptureMinimapJson();
                    if (minimapJson != null)
                    {
                        root["minimap"] = minimapJson;
                    }
                }

                byte[] compressed = SaveArchiveBundler.CompressUtf8(root.ToString(Newtonsoft.Json.Formatting.None));
                string postHash = ComputeCanonicalDigest(true);

                var pkt = new SoftJsonStatePatchPacket
                {
                    ContextTag = reasonTag,
                    StateHashHex = postHash,
                    CompressedJsonPayload = compressed
                };

                _net.SendReliable(PacketType.SoftJsonStatePatch, pkt.Write);
                _lastSoftPatchTime = UnityEngine.Time.unscaledTime;
                _log.LogInfo(ModLoc.T(
                    $"[SoftResync] Sent soft JSON state patch '{reasonTag}' ({compressed.Length} bytes, in-place).",
                    $"[SoftResync] Отправлен мягкий JSON-патч состояния '{reasonTag}' ({compressed.Length} байт, без выхода в меню)."));
                if (CoopDiagLog.IsEnabled)
                {
                    CoopDiagLog.Write("PATCH_OUT", $"ctx={reasonTag} bytes={compressed.Length} postHash={postHash} isPeerGear={!includeRngAndRunValues} {CoopDiagLog.BuildRngSummary()}");
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[SoftResync] Error building JSON patch: {ex}",
                    $"[SoftResync] Ошибка формирования JSON-патча: {ex}"));
            }
        }

        public void ApplyIncomingSoftPatch(SoftJsonStatePatchPacket packet)
        {
            if (packet?.CompressedJsonPayload == null) return;

            IsApplyingPatch = true;
            try
            {
                string jsonText = SaveArchiveBundler.DecompressUtf8(packet.CompressedJsonPayload);
                if (string.IsNullOrEmpty(jsonText)) return;

                JObject root = JObject.Parse(jsonText);
                bool isPeerGearPatch = root.Value<bool?>("isPeerGear") ?? false;

                // Host only accepts peer gear/inventory patches from Guest (never RNG/runValues)
                if (_net.IsHost && !isPeerGearPatch) return;

                if (!isPeerGearPatch
                    && !string.IsNullOrEmpty(packet.ContextTag)
                    && packet.ContextTag.StartsWith("combat-", StringComparison.Ordinal)
                    && CombatBhv.HasInstance(false)
                    && CombatBhv.Instance != null
                    && CombatBhv.Instance.CurrentBattleState != BattleState.IN_TURN_SELECT)
                {
                    _deferredCombatPatch = packet;
                    _log.LogInfo(ModLoc.T(
                        $"[SoftResync] Combat patch '{packet.ContextTag}' deferred until IN_TURN_SELECT (current state={CombatBhv.Instance.CurrentBattleState}).",
                        $"[SoftResync] Боевой патч '{packet.ContextTag}' отложен до IN_TURN_SELECT (текущее состояние={CombatBhv.Instance.CurrentBattleState})."));
                    return;
                }

                if (!isPeerGearPatch)
                {
                    uint nextGuid = root.Value<uint?>("nextActorGuid") ?? 0u;
                    DeterministicRngPatch.ForceSetNextActorGuid(nextGuid, _log);

                    int seed = root.Value<int?>("seed") ?? 0;
                    if (seed != 0) DeterministicRngPatch.ActiveRunSeed = seed;
                }

                var updatedActors = new List<ActorInstance>();
                var loadedHpByActor = new Dictionary<ActorInstance, float>();
                var actorsByGuid = new Dictionary<uint, ActorInstance>();
                foreach (var a in GetAllSyncableActors())
                {
                    if (a != null) actorsByGuid[a.ActorGuid] = a;
                }

                // Log field-by-field diff BEFORE mutating local actors/inventory/RNG (only when DeveloperMode diag is enabled!)
                if (CoopDiagLog.IsEnabled)
                {
                    try
                    {
                        var gtPre = Singleton<GameTypeMgr>.Instance;
                        var invPre = gtPre != null ? PlayerInvRef(gtPre) : null;
                        JObject localInvJson = invPre != null ? invPre.SaveToJson() as JObject : null;
                        JObject localRngJson = CaptureRandomContainersJson();
                        CoopDiagLog.LogIncomingPatchDiff(packet.ContextTag, root, actorsByGuid, localInvJson, localRngJson);
                    }
                    catch
                    {
                    }
                }

                bool skippedProtectedHostActor = false;
                if (root["actors"] is JArray actorsArr)
                {
                    var rt = Dd2RadminCoopRuntime.Instance;
                    foreach (JToken entry in actorsArr)
                    {
                        uint guid = entry.Value<uint>("guid");
                        if (isPeerGearPatch && _net.IsHost && rt != null)
                        {
                            // Never let a Guest peer-gear patch overwrite Host's own heroes (prevents parallel edit clobbering in Free Mode!)
                            if (!rt.Ownership.CanControlHero(Dd2RadminCoop.Core.Domain.SessionRules.GuestPeerId, guid, rt.Rules, partnerConnected: true))
                            {
                                skippedProtectedHostActor = true;
                                continue;
                            }
                        }
                        if (actorsByGuid.TryGetValue(guid, out var actor) && entry["data"] is JObject actorData)
                        {
                            actor.LoadFromJson(actorData);
                            RebuildActorItemDataContainers(actor);
                            loadedHpByActor[actor] = ActorHpFieldRef(actor);
                            updatedActors.Add(actor);
                        }
                    }
                }

                ItemInventory updatedInv = null;
                var gt = Singleton<GameTypeMgr>.Instance;
                if (gt != null)
                {
                    if ((!isPeerGearPatch || !_net.IsHost) && root["playerInventory"] is JObject invObj)
                    {
                        var inv = PlayerInvRef(gt);
                        if (inv != null)
                        {
                            inv.LoadFromJson(invObj);
                            updatedInv = inv;
                        }
                    }

                    if ((!isPeerGearPatch || !_net.IsHost) && root["stageCoach"] is JObject coachObj)
                    {
                        var coach = StageCoachRef(gt);
                        if (coach != null)
                        {
                            string prevSkinId = coach.GetStageCoachSkinId();

                            // CRITICAL: StageCoach.LoadFromJson calls DataItemInventory.PostLoadFromJson() on all 4 slot inventories,
                            // which blindly calls m_DataContainer.AddChild() WITHOUT clearing existing children first.
                            // Clearing them here prevents equipped Pets/Trophies/Flames/Stagecoach items from stacking Max HP & stats on every resync!
                            ClearStageCoachSlotDataContainers(coach);
                            coach.LoadFromJson(coachObj);

                            string targetSkinId = root.Value<string>("stageCoachSkinId");
                            if (!string.IsNullOrEmpty(targetSkinId) && !string.Equals(prevSkinId, targetSkinId, StringComparison.Ordinal))
                            {
                                ApplyStageCoachSkinById(coach, targetSkinId);
                            }

                            // Refresh cached RunValues min/max BEFORE SetValue so +1 max wheel/armor upgrades don't get clamped to stale max!
                            var rvForMinMax = RunValuesRef(gt);
                            if (rvForMinMax != null && RunValuesUpdateCachedMinMaxMethod != null)
                            {
                                try { RunValuesUpdateCachedMinMaxMethod.Invoke(rvForMinMax, null); } catch { }
                            }
                        }
                    }

                    if (!isPeerGearPatch && root["runValues"] is JObject rvObj)
                    {
                        var runValues = RunValuesRef(gt);
                        if (runValues != null)
                        {
                            foreach (var prop in rvObj.Properties())
                            {
                                try
                                {
                                    RunValueType rvt = RunValueType.Parse(prop.Name);
                                    if (rvt != null)
                                    {
                                        runValues.SetValue(rvt, prop.Value.Value<float>());
                                    }
                                }
                                catch
                                {
                                }
                            }
                        }
                    }

                    if (!isPeerGearPatch && root["affinityManager"] is JObject affObj)
                    {
                        var affinityMgr = AffinityMgrRef(gt);
                        if (affinityMgr != null)
                        {
                            try
                            {
                                affinityMgr.LoadFromJson(affObj);
                            }
                            catch (Exception ex)
                            {
                                _log.LogWarning(ModLoc.T(
                                    $"[SoftResync] Warning syncing relationships: {ex.Message}",
                                    $"[SoftResync] Предупреждение при синхронизации отношений: {ex.Message}"));
                            }
                        }
                    }

                    if (!isPeerGearPatch && root["innStoreInventory"] is JObject storeObj)
                    {
                        try
                        {
                            var storeInv = Singleton<InnBhv>.Instance?.GetInnInstance()?.StoreInventory;
                            if (storeInv != null)
                            {
                                storeInv.LoadFromJson(storeObj);
                                storeInv.PostLoadFromJson();
                            }
                        }
                        catch (Exception ex)
                        {
                            _log.LogWarning(ModLoc.T(
                                $"[SoftResync] Warning syncing Store: {ex.Message}",
                                $"[SoftResync] Предупреждение при синхронизации Лавки: {ex.Message}"));
                        }
                    }
                }

                if (!isPeerGearPatch && root["rngBundle"] is JObject rngBundleObj)
                {
                    bool isCombatDigestPatch = !string.IsNullOrEmpty(packet.ContextTag)
                        && packet.ContextTag.StartsWith("combat-", StringComparison.Ordinal);
                    bool unsafeMidTurnOverwrite = isCombatDigestPatch
                        && CombatBhv.HasInstance(false)
                        && CombatBhv.Instance != null
                        && CombatBhv.Instance.CurrentBattleState != BattleState.IN_TURN_SELECT;

                    if (!unsafeMidTurnOverwrite)
                    {
                        ApplyRandomContainersJson(rngBundleObj);
                    }
                }

                if (!isPeerGearPatch && root["minimap"] != null)
                {
                    ApplyMinimapJson(root["minimap"]);
                }

                RefreshAllOpenInventoryAndHeroUis(updatedActors, loadedHpByActor, updatedInv);

                SoftResyncsApplied++;
                _log.LogInfo(ModLoc.T(
                    $"[SoftResync] Applied soft patch '{packet.ContextTag}' in-place (total corrections: {SoftResyncsApplied}).",
                    $"[SoftResync] Применён мягкий патч '{packet.ContextTag}' на лету (всего коррекций: {SoftResyncsApplied})."));

                // If Host merged a Guest peer-gear patch while preserving Host's own heroes, broadcast merged authoritative state if hashes diverged
                if (isPeerGearPatch && _net.IsHost && skippedProtectedHostActor)
                {
                    string mergedHash = ComputeCanonicalDigest(includeInventoryAndValues: true);
                    if (!string.Equals(mergedHash, packet.StateHashHex, StringComparison.Ordinal))
                    {
                        IsApplyingPatch = false;
                        BroadcastAuthoritativeSoftPatch("peer-gear-merge");
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[SoftResync] Failed to apply soft patch: {ex}",
                    $"[SoftResync] Не удалось применить мягкий патч: {ex}"));
            }
            finally
            {
                IsApplyingPatch = false;
            }
        }

        public static JToken CaptureMinimapJson()
        {
            try
            {
                if (!MapMgrBhv.HasInstance(false) || MapMgrBhv.Instance == null) return null;
                MinimapMgrBhv minimap = MapMinimapMgrRef(MapMgrBhv.Instance);
                if (minimap == null) return null;
                return minimap.SaveToJson();
            }
            catch
            {
                return null;
            }
        }

        private void ApplyMinimapJson(JToken hostMinimapToken)
        {
            if (hostMinimapToken == null || hostMinimapToken.Type != JTokenType.Array) return;

            try
            {
                if (!MapMgrBhv.HasInstance(false) || MapMgrBhv.Instance == null) return;
                MinimapMgrBhv minimap = MapMinimapMgrRef(MapMgrBhv.Instance);
                if (minimap == null) return;

                JToken localToken = minimap.SaveToJson();
                string hostSerialized = hostMinimapToken.ToString(Newtonsoft.Json.Formatting.None);
                string localSerialized = localToken != null ? localToken.ToString(Newtonsoft.Json.Formatting.None) : string.Empty;
                if (string.Equals(hostSerialized, localSerialized, StringComparison.Ordinal))
                {
                    return;
                }

                bool hasFalsePositiveReveal = HasGuestFalsePositiveMinimapReveal(localToken as JArray, hostMinimapToken as JArray);
                if (hasFalsePositiveReveal)
                {
                    Assets.Code.Map.Map mapRef = MinimapMapRef(minimap);
                    if (mapRef != null)
                    {
                        bool wasShowing = MinimapShowingRef(minimap);
                        minimap.ReloadFromJson(mapRef, hostMinimapToken);
                        if (wasShowing)
                        {
                            minimap.ShowMinimap();
                        }
                        _log.LogInfo(ModLoc.T(
                            "[SoftResync] Minimap fully resynced with Host (removed extra revealed nodes/paths).",
                            "[SoftResync] Миникарта полностью пересинхронизирована с Хостом (убраны лишние открытые точки/пути)."));
                        CoopDiagLog.Write("MINIMAP_SYNC", "mode=full-reload (false-positive-reveal)");
                        return;
                    }
                }

                List<List<MinimapRow>> iconRows = MinimapIconRowsRef(minimap);
                var hostBiomes = (JArray)hostMinimapToken;
                if (iconRows == null) return;

                if (hostBiomes.Count > iconRows.Count)
                {
                    Assets.Code.Map.Map mapRef = MinimapMapRef(minimap);
                    if (mapRef != null)
                    {
                        bool wasShowing = MinimapShowingRef(minimap);
                        minimap.ReloadFromJson(mapRef, hostMinimapToken);
                        if (wasShowing)
                        {
                            minimap.ShowMinimap();
                        }
                        _log.LogInfo(ModLoc.T(
                            "[SoftResync] Minimap rebuilt from Host (new regions).",
                            "[SoftResync] Миникарта пересобрана с Хостом (новые регионы)."));
                        CoopDiagLog.Write("MINIMAP_SYNC", "mode=full-reload (host-more-biomes)");
                        return;
                    }
                }

                int biomeCount = Math.Min(iconRows.Count, hostBiomes.Count);
                for (int b = 0; b < biomeCount; b++)
                {
                    var localBiomeRows = iconRows[b];
                    var hostBiomeRows = hostBiomes[b] as JArray;
                    if (localBiomeRows == null || hostBiomeRows == null) continue;

                    int rowCount = Math.Min(localBiomeRows.Count, hostBiomeRows.Count);
                    for (int r = 0; r < rowCount; r++)
                    {
                        if (localBiomeRows[r] != null && hostBiomeRows[r] != null)
                        {
                            localBiomeRows[r].ReloadFromJson(hostBiomeRows[r]);
                        }
                    }
                }

                _log.LogInfo(ModLoc.T(
                    "[SoftResync] Minimap scouted/unscouted nodes and paths synced with Host.",
                    "[SoftResync] Известные/неизвестные точки и пути на миникарте синхронизированы с Хостом."));
                CoopDiagLog.Write("MINIMAP_SYNC", "mode=in-place");
            }
            catch (Exception ex)
            {
                _log.LogWarning(ModLoc.T(
                    $"[SoftResync] Warning syncing minimap: {ex.Message}",
                    $"[SoftResync] Предупреждение при синхронизации миникарты: {ex.Message}"));
            }
        }

        private static bool HasGuestFalsePositiveMinimapReveal(JArray localBiomes, JArray hostBiomes)
        {
            if (localBiomes == null || hostBiomes == null) return false;
            int biomeCount = Math.Min(localBiomes.Count, hostBiomes.Count);
            for (int b = 0; b < biomeCount; b++)
            {
                var lRows = localBiomes[b] as JArray;
                var hRows = hostBiomes[b] as JArray;
                if (lRows == null || hRows == null) continue;

                int rowCount = Math.Min(lRows.Count, hRows.Count);
                for (int r = 0; r < rowCount; r++)
                {
                    var lRow = lRows[r] as JObject;
                    var hRow = hRows[r] as JObject;
                    if (lRow == null || hRow == null) continue;

                    if (HasBoolTrueWhereHostFalse(lRow["m_iconRevealedStatus"] as JArray, hRow["m_iconRevealedStatus"] as JArray)
                        || HasBoolTrueWhereHostFalse(lRow["m_linkRevealedStatus"] as JArray, hRow["m_linkRevealedStatus"] as JArray))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool HasBoolTrueWhereHostFalse(JArray localArr, JArray hostArr)
        {
            if (localArr == null || hostArr == null) return false;
            int count = Math.Min(localArr.Count, hostArr.Count);
            for (int i = 0; i < count; i++)
            {
                bool localVal = localArr[i] != null && localArr[i].Type == JTokenType.Boolean && localArr[i].Value<bool>();
                bool hostVal = hostArr[i] != null && hostArr[i].Type == JTokenType.Boolean && hostArr[i].Value<bool>();
                if (localVal && !hostVal) return true;
            }
            return false;
        }

        private static void ClearStageCoachSlotDataContainers(Assets.Code.Game.StageCoach.StageCoach coach)
        {
            try
            {
                CoachGeneralSlotsRef(coach)?.GetDataContainerRef()?.Clear();
                CoachTrophySlotsRef(coach)?.GetDataContainerRef()?.Clear();
                CoachPetSlotsRef(coach)?.GetDataContainerRef()?.Clear();
                CoachFlameSlotsRef(coach)?.GetDataContainerRef()?.Clear();
            }
            catch
            {
            }
        }

        private static void ApplyStageCoachSkinById(Assets.Code.Game.StageCoach.StageCoach coach, string skinId)
        {
            if (coach == null || string.IsNullOrEmpty(skinId)) return;
            try
            {
                if (!SingletonMonoBehaviour<Library<string, StageCoachSkinDefinition>>.HasInstance(false)) return;
                var lib = SingletonMonoBehaviour<Library<string, StageCoachSkinDefinition>>.Instance;
                StageCoachSkinDefinition def = lib != null ? lib.GetLibraryElement(skinId) : null;
                if (def == null) return;

                CoachSkinRef(coach) = def;

                if (SingletonMonoBehaviour<ProfileBhv>.HasInstance(false))
                {
                    var profile = SingletonMonoBehaviour<ProfileBhv>.Instance?.GetCurrentProfile();
                    if (profile != null)
                    {
                        ProfileLastCoachSkinRef(profile) = skinId;
                    }
                }

                EventStageCoachSkinChanged.Trigger(skinId);
                CoopDiagLog.Write("COACH_SKIN_APPLY", $"skinId={skinId}");
            }
            catch
            {
            }
        }

        private static void RebuildActorItemDataContainers(ActorInstance actor)
        {
            if (actor == null) return;
            try
            {
                var trinketInv = ActorTrinketInvRef(actor);
                if (trinketInv != null)
                {
                    DataContainer dc = trinketInv.GetDataContainerRef();
                    DataContainer setDc = TrinketSetDataContainerRef(trinketInv);
                    if (dc != null)
                    {
                        dc.Clear();
                        if (setDc != null)
                        {
                            setDc.Clear();
                            dc.AddChild(setDc);
                        }
                    }
                    trinketInv.PostLoadFromJson();
                }

                var memoryInv = ActorMemoryInvRef(actor);
                if (memoryInv != null)
                {
                    memoryInv.GetDataContainerRef()?.Clear();
                    memoryInv.PostLoadFromJson();
                }
            }
            catch
            {
            }
        }

        private static void RefreshAllOpenInventoryAndHeroUis(
            List<ActorInstance> updatedActors,
            Dictionary<ActorInstance, float> loadedHpByActor,
            ItemInventory updatedInv)
        {
            try
            {
                if (updatedActors != null)
                {
                    for (int i = 0; i < updatedActors.Count; i++)
                    {
                        var actor = updatedActors[i];
                        if (actor == null) continue;
                        try
                        {
                            actor.RefreshStats();
                            // Preserve exact HP loaded from JSON: m_PreviousHpMax is [DontSerializeToJsonAttribute],
                            // so RefreshStats() could otherwise scale m_Hp when food/trinket/coach Max HP changed.
                            if (loadedHpByActor != null && loadedHpByActor.TryGetValue(actor, out float loadedHp))
                            {
                                float maxHp = actor.CurrentHpMax;
                                float targetHp = UnityEngine.Mathf.Clamp(loadedHp, 0f, maxHp);
                                bool hpChanged = UnityEngine.Mathf.Abs(ActorHpFieldRef(actor) - targetHp) > 0.01f;
                                ActorHpFieldRef(actor) = targetHp;
                                ActorPrevHpMaxFieldRef(actor) = maxHp;
                                if (hpChanged)
                                {
                                    EventActorStatsRefreshed.Trigger(actor.ActorGuid);
                                }
                            }
                        }
                        catch
                        {
                        }
                    }
                }

                if (updatedInv != null)
                {
                    try
                    {
                        updatedInv.PostLoadFromJson();
                    }
                    catch
                    {
                    }
                }

                if (SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false) && SingletonMonoBehaviour<CommonUiBhv>.Instance != null)
                {
                    var cui = SingletonMonoBehaviour<CommonUiBhv>.Instance;
                    try { cui.TryRefreshPlayerInventory(); } catch { }
                    try { cui.RefreshStageCoachSheet(); } catch { }
                }

                int invContainers = 0;
                int invErrors = 0;
                string firstErr = string.Empty;
                foreach (var container in UnityEngine.Object.FindObjectsOfType<InventoryItemContainerBhv>())
                {
                    if (container == null || !container.isActiveAndEnabled) continue;
                    invContainers++;

                    // CRITICAL: InventoryItemContainerStageCoachUpgradeBhv & CombatInventoryItemContainerBhv
                    // override Populate() (including locked slots) but do NOT override Repopulate()!
                    // Calling MarkForRepopulate()/Repopulate() on them destroys locked Stagecoach slots on LateUpdate().
                    // They are refreshed cleanly by StageCoachConfigUiBhv.Refresh() and CharacterSheetUiBhv.PopulateSheet() below.
                    if (container is InventoryItemContainerStageCoachUpgradeBhv || container is CombatInventoryItemContainerBhv)
                    {
                        try { container.SetAllItemsDirty(); } catch (Exception ex) { invErrors++; if (string.IsNullOrEmpty(firstErr)) firstErr = ex.Message; }
                        continue;
                    }

                    try { container.SetAllItemsDirty(); } catch (Exception ex) { invErrors++; if (string.IsNullOrEmpty(firstErr)) firstErr = ex.Message; }
                    try { container.MarkForRepopulate(); } catch (Exception ex) { invErrors++; if (string.IsNullOrEmpty(firstErr)) firstErr = ex.Message; }
                    try
                    {
                        var repop = AccessTools.Method(container.GetType(), "Repopulate");
                        repop?.Invoke(container, null);
                    }
                    catch (Exception ex)
                    {
                        invErrors++;
                        if (string.IsNullOrEmpty(firstErr)) firstErr = ex.InnerException != null ? ex.InnerException.Message : ex.Message;
                    }
                }

                if (updatedInv != null && CoopDiagLog.IsEnabled)
                {
                    var slots = new List<string>();
                    if (updatedInv.SaveToJson() is JObject ij && ij["m_items"] is JArray arr)
                    {
                        int total = Math.Min(8, arr.Count);
                        for (int i = 0; i < total; i++)
                        {
                            var it = arr[i] as JObject;
                            string id = it?.Value<string>("m_itemDataId") ?? it?.Value<string>("m_Id") ?? "";
                            int qty = it?.Value<int?>("m_quantity") ?? 0;
                            slots.Add(!string.IsNullOrEmpty(id) ? $"{i}:{id}x{qty}" : $"{i}:_");
                        }
                    }
                    CoopDiagLog.Write("INV_REFRESH", $"containers={invContainers} errs={invErrors} firstErr='{firstErr}' slots=[{string.Join(", ", slots)}]");
                }

                if (InvUiPopulateSlotsMethod != null || InvUiCheckOverfillMethod != null)
                {
                    foreach (var invUi in UnityEngine.Object.FindObjectsOfType<InventoryUiBhv>())
                    {
                        if (invUi == null || !invUi.isActiveAndEnabled) continue;
                        try { InvUiPopulateSlotsMethod?.Invoke(invUi, null); } catch { }
                        try { InvUiCheckOverfillMethod?.Invoke(invUi, null); } catch { }
                    }
                }

                if (InvSlotCountUpdateMethod != null)
                {
                    foreach (var slotCount in UnityEngine.Object.FindObjectsOfType<InventorySlotCountBhv>())
                    {
                        if (slotCount == null || !slotCount.isActiveAndEnabled) continue;
                        try { InvSlotCountUpdateMethod.Invoke(slotCount, null); } catch { }
                    }
                }

                if (CharSheetPopulateMethod != null)
                {
                    foreach (var sheet in UnityEngine.Object.FindObjectsOfType<CharacterSheetUiBhv>())
                    {
                        if (sheet == null || !sheet.isActiveAndEnabled) continue;
                        try { CharSheetPopulateMethod.Invoke(sheet, null); } catch { }
                    }
                }

                if (StageCoachRefreshMethod != null || StageCoachRefreshStatsMethod != null)
                {
                    foreach (var scUi in UnityEngine.Object.FindObjectsOfType<StageCoachConfigUiBhv>())
                    {
                        if (scUi == null || !scUi.isActiveAndEnabled) continue;
                        try { StageCoachRefreshMethod?.Invoke(scUi, null); } catch { }
                        try { StageCoachRefreshStatsMethod?.Invoke(scUi, null); } catch { }
                    }
                }

                if (StageCoachUiStatsUpdateMethod != null)
                {
                    foreach (var statsUi in UnityEngine.Object.FindObjectsOfType<StageCoachUiStatsBhv>())
                    {
                        if (statsUi == null || !statsUi.isActiveAndEnabled) continue;
                        try { StageCoachUiStatsUpdateMethod.Invoke(statsUi, new object[] { false }); } catch { }
                    }
                }

                if (TrainerUpdatePointsMethod != null)
                {
                    foreach (var trainer in UnityEngine.Object.FindObjectsOfType<InnUpgradeSkillsBhv>())
                    {
                        if (trainer == null || !trainer.isActiveAndEnabled) continue;
                        try { TrainerUpdatePointsMethod.Invoke(trainer, null); } catch { }
                    }
                }

                if (CurrencyRefreshMethod != null)
                {
                    foreach (var cur in UnityEngine.Object.FindObjectsOfType<CurrencyContainerBhv>())
                    {
                        if (cur == null || !cur.isActiveAndEnabled) continue;
                        try { CurrencyRefreshMethod.Invoke(cur, null); } catch { }
                    }
                }

                foreach (var hosp in UnityEngine.Object.FindObjectsOfType<HospitalScreenBhv>())
                {
                    if (hosp == null || !hosp.isActiveAndEnabled) continue;
                    try { HospitalUpdateValuesMethod?.Invoke(hosp, null); } catch { }
                    try { HospitalUpdateQuirksMethod?.Invoke(hosp, null); } catch { }
                    try { HospitalUpdateDiseasesMethod?.Invoke(hosp, null); } catch { }
                    try { HospitalUpdateTreatBtnsMethod?.Invoke(hosp, null); } catch { }
                    try { HospitalUpdateHealCostMethod?.Invoke(hosp, null); } catch { }
                }

                foreach (var store in UnityEngine.Object.FindObjectsOfType<StoreUiBhv>())
                {
                    if (store == null || !store.isActiveAndEnabled) continue;
                    try { StoreRefreshSlotsMethod?.Invoke(store, null); } catch { }
                    try { StoreRefreshLabelsMethod?.Invoke(store, null); } catch { }
                }

                if (CombatBhv.HasInstance(false) && CombatBhv.Instance != null)
                {
                    foreach (var battleUi in UnityEngine.Object.FindObjectsOfType<BattleInfoUiBhv>())
                    {
                        if (battleUi == null || !battleUi.isActiveAndEnabled) continue;
                        try { BattleInfoRefreshActorsMethod?.Invoke(battleUi, new object[] { true, true }); } catch { }
                        try { BattleInfoQueryTurnOrderMethod?.Invoke(battleUi, new object[] { false }); } catch { }
                        try { BattleInfoRefreshPortraitsMethod?.Invoke(battleUi, null); } catch { }
                    }
                }

                try { EventUpdatePlayerCurrency.Trigger(); } catch { }
            }
            catch
            {
            }
        }

        private void EvaluateContext(string contextTag)
        {
            if (!_localDigests.TryGetValue(contextTag, out string mine)) return;
            if (!_remoteDigests.TryGetValue(contextTag, out string theirs)) return;

            _localDigests.Remove(contextTag);
            _remoteDigests.Remove(contextTag);

            if (!string.Equals(mine, theirs, StringComparison.OrdinalIgnoreCase))
            {
                _log.LogWarning(ModLoc.T(
                    $"[SoftResync] State mismatch in '{contextTag}' (mine={mine}, partner={theirs}).",
                    $"[SoftResync] Обнаружено расхождение в '{contextTag}' (мой={mine}, напарник={theirs})."));
                CoopDiagLog.Write("MISMATCH", $"ctx={contextTag} mine={mine} partner={theirs}");
                if (_net.IsHost && UnityEngine.Time.unscaledTime - _lastSoftPatchTime > 1.0f)
                {
                    BroadcastAuthoritativeSoftPatch(contextTag);
                }
            }
            else
            {
                CoopDiagLog.Write("MATCH", $"ctx={contextTag} hash={mine}");
            }
        }

        public static List<ActorInstance> GetAllSyncableActors()
        {
            var result = new List<ActorInstance>();
            var seen = new HashSet<uint>();

            foreach (var a in GetPartyActors())
            {
                if (a != null && seen.Add(a.ActorGuid)) result.Add(a);
            }

            try
            {
                if (CombatBhv.HasInstance(false) && CombatBhv.Instance != null)
                {
                    var battle = CombatBattleRef(CombatBhv.Instance);
                    var teams = battle != null ? BattleTeamsRef(battle) : null;
                    if (teams != null)
                    {
                        for (int ti = 0; ti < 2; ti++)
                        {
                            Team team = teams.GetTeam(ti);
                            if (team?.Actors == null) continue;
                            foreach (var a in team.Actors)
                            {
                                if (a != null && seen.Add(a.ActorGuid)) result.Add(a);
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            return result;
        }

        private static RandomContainer GetSavedRandomContainer()
        {
            if (SavedRcProp != null) return SavedRcProp.GetValue(null) as RandomContainer;
            if (SavedRcField != null) return SavedRcField.GetValue(null) as RandomContainer;
            return null;
        }

        private static RandomContainer GetUnsavedRandomContainer()
        {
            if (UnsavedRcProp != null) return UnsavedRcProp.GetValue(null) as RandomContainer;
            if (UnsavedRcField != null) return UnsavedRcField.GetValue(null) as RandomContainer;
            return null;
        }

        public static JObject CaptureRandomContainersJson()
        {
            var result = new JObject();
            try
            {
                RandomContainer savedInst = GetSavedRandomContainer();
                if (savedInst != null)
                {
                    SaveCurrentStateMethod?.Invoke(savedInst, null);
                    JToken savedToken = JsonSerializationUtils.PerFieldToJson(savedInst);
                    if (savedToken != null) result["saved"] = savedToken;
                }

                RandomContainer unsavedInst = GetUnsavedRandomContainer();
                if (unsavedInst != null)
                {
                    SaveCurrentStateMethod?.Invoke(unsavedInst, null);
                    JToken unsavedToken = JsonSerializationUtils.PerFieldToJson(unsavedInst);
                    if (unsavedToken != null) result["unsaved"] = unsavedToken;
                }

                // Serialize raw UnityEngine.Random.State (s0..s3) bit-exactly without needing JSONSerializeModule
                object boxedState = UnityEngine.Random.state;
                var stateObj = new JObject();
                for (int i = 0; i < UnityStateFields.Length; i++)
                {
                    var fi = UnityStateFields[i];
                    if (fi != null) stateObj[UnityStateFieldNames[i]] = (int)fi.GetValue(boxedState);
                }
                if (stateObj.Count == 4) result["unityState"] = stateObj;
            }
            catch
            {
            }
            return result;
        }

        public static void ApplyRandomContainersJson(JObject rngBundle)
        {
            if (rngBundle == null) return;
            try
            {
                RandomContainer savedInst = GetSavedRandomContainer();
                if (rngBundle["saved"] is JObject savedObj && savedInst != null)
                {
                    JsonSerializationUtils.PerFieldApplyTo(savedInst, savedObj);
                    CurrentStateContainerField?.SetValue(savedInst, null);
                }

                RandomContainer unsavedInst = GetUnsavedRandomContainer();
                if (rngBundle["unsaved"] is JObject unsavedObj && unsavedInst != null)
                {
                    JsonSerializationUtils.PerFieldApplyTo(unsavedInst, unsavedObj);
                    CurrentStateContainerField?.SetValue(unsavedInst, null);
                }

                if (rngBundle["unityState"] is JObject stateObj && stateObj.Count == 4)
                {
                    object boxedState = UnityEngine.Random.state;
                    for (int i = 0; i < UnityStateFields.Length; i++)
                    {
                        var fi = UnityStateFields[i];
                        string fn = UnityStateFieldNames[i];
                        if (fi != null && stateObj[fn] != null)
                        {
                            fi.SetValue(boxedState, stateObj.Value<int>(fn));
                        }
                    }
                    UnityEngine.Random.state = (UnityEngine.Random.State)boxedState;
                }
            }
            catch
            {
            }
        }

        private static void AppendInventorySummary(StringBuilder sb, ItemInventory inv)
        {
            if (inv == null) return;
            foreach (var item in inv.GetItems())
            {
                if (item == null) continue;
                int qty = item.GetQty();
                if (qty <= 0) continue;
                string id = item.GetItemDefinition()?.m_id ?? item.ToString();
                sb.Append(';').Append(id).Append('x').Append(qty);
            }
        }
    }
}
