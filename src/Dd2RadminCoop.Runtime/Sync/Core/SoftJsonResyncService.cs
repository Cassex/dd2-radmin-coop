using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Assets.Code.Actor;
using Assets.Code.Combat;
using Assets.Code.Game;
using Assets.Code.Item;
using Assets.Code.Math;
using Assets.Code.Roster;
using Assets.Code.Run;
using Assets.Code.UI;
using Assets.Code.UI.Items;
using Assets.Code.UI.Managers;
using Assets.Code.UI.Screens;
using Assets.Code.UI.Widgets;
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

        private static readonly AccessTools.FieldRef<CombatBhv, Battle> CombatBattleRef =
            AccessTools.FieldRefAccess<CombatBhv, Battle>("m_Battle");

        private static readonly AccessTools.FieldRef<Battle, BattleTeams> BattleTeamsRef =
            AccessTools.FieldRefAccess<Battle, BattleTeams>("m_BattleTeams");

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

        private static readonly string[] TrackedRunValueKeys = { "gold", "relics", "baubles", "mastery", "torch" };
        private static readonly PropertyInfo ItemIdProp = AccessTools.Property(typeof(ItemInstance), "ItemId");
        private static readonly FieldInfo ItemIdField = AccessTools.Field(typeof(ItemInstance), "m_ItemId");
        private static readonly PropertyInfo ItemQtyProp = AccessTools.Property(typeof(ItemInstance), "Quantity");

        private static readonly MethodInfo InvUiPopulateSlotsMethod = AccessTools.Method(typeof(InventoryUiBhv), "PopulateSlots");
        private static readonly MethodInfo CharSheetPopulateMethod = AccessTools.Method(typeof(CharacterSheetUiBhv), "PopulateSheet");
        private static readonly MethodInfo StageCoachRefreshMethod = AccessTools.Method(typeof(StageCoachConfigUiBhv), "Refresh");
        private static readonly MethodInfo CurrencyRefreshMethod = AccessTools.Method(typeof(CurrencyContainerBhv), "Refresh");

        private readonly CoopNetworkTransport _net;
        private readonly ManualLogSource _log;
        private readonly Dictionary<string, string> _localDigests = new Dictionary<string, string>();
        private readonly Dictionary<string, string> _remoteDigests = new Dictionary<string, string>();
        private float _lastSoftPatchTime;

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
            _localDigests[contextTag] = myHash;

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
            _remoteDigests[contextTag] = partnerHash ?? string.Empty;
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
                    }

                    if (includeRngAndRunValues)
                    {
                        var runValues = RunValuesRef(gt);
                        if (runValues != null)
                        {
                            var valuesObj = new JObject();
                            foreach (string key in TrackedRunValueKeys)
                            {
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
                    }
                }

                if (includeRngAndRunValues)
                {
                    JObject rngBundle = CaptureRandomContainersJson();
                    if (rngBundle != null)
                    {
                        root["rngBundle"] = rngBundle;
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
                _log.LogInfo($"[SoftResync] Отправлен мягкий JSON-патч состояния '{reasonTag}' ({compressed.Length} байт, без выхода в меню).");
                if (CoopDiagLog.IsEnabled)
                {
                    CoopDiagLog.Write("PATCH_OUT", $"ctx={reasonTag} bytes={compressed.Length} postHash={postHash} isPeerGear={!includeRngAndRunValues} {CoopDiagLog.BuildRngSummary()}");
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[SoftResync] Ошибка формирования JSON-патча: {ex}");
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

                if (!isPeerGearPatch)
                {
                    uint nextGuid = root.Value<uint?>("nextActorGuid") ?? 0u;
                    DeterministicRngPatch.SyncNextActorGuid(nextGuid, _log);

                    int seed = root.Value<int?>("seed") ?? 0;
                    if (seed != 0) DeterministicRngPatch.ActiveRunSeed = seed;
                }

                var updatedActors = new List<ActorInstance>();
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

                if (root["actors"] is JArray actorsArr)
                {
                    foreach (JToken entry in actorsArr)
                    {
                        uint guid = entry.Value<uint>("guid");
                        if (actorsByGuid.TryGetValue(guid, out var actor) && entry["data"] is JObject actorData)
                        {
                            actor.LoadFromJson(actorData);
                            updatedActors.Add(actor);
                        }
                    }
                }

                ItemInventory updatedInv = null;
                var gt = Singleton<GameTypeMgr>.Instance;
                if (gt != null)
                {
                    if (root["playerInventory"] is JObject invObj)
                    {
                        var inv = PlayerInvRef(gt);
                        if (inv != null)
                        {
                            inv.LoadFromJson(invObj);
                            updatedInv = inv;
                        }
                    }

                    if (root["stageCoach"] is JObject coachObj)
                    {
                        var coach = StageCoachRef(gt);
                        coach?.LoadFromJson(coachObj);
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
                }

                if (!isPeerGearPatch && root["rngBundle"] is JObject rngBundleObj)
                {
                    ApplyRandomContainersJson(rngBundleObj);
                }

                RefreshAllOpenInventoryAndHeroUis(updatedActors, updatedInv);

                SoftResyncsApplied++;
                _log.LogInfo($"[SoftResync] Применён мягкий патч '{packet.ContextTag}' на лету (всего коррекций: {SoftResyncsApplied}).");
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[SoftResync] Не удалось применить мягкий патч: {ex}");
            }
            finally
            {
                IsApplyingPatch = false;
            }
        }

        private static void RefreshAllOpenInventoryAndHeroUis(List<ActorInstance> updatedActors, ItemInventory updatedInv)
        {
            try
            {
                if (updatedActors != null)
                {
                    for (int i = 0; i < updatedActors.Count; i++)
                    {
                        try
                        {
                            updatedActors[i]?.RefreshStats();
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

                if (InvUiPopulateSlotsMethod != null)
                {
                    foreach (var invUi in UnityEngine.Object.FindObjectsOfType<InventoryUiBhv>())
                    {
                        if (invUi == null || !invUi.isActiveAndEnabled) continue;
                        try { InvUiPopulateSlotsMethod.Invoke(invUi, null); } catch { }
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

                if (StageCoachRefreshMethod != null)
                {
                    foreach (var scUi in UnityEngine.Object.FindObjectsOfType<StageCoachConfigUiBhv>())
                    {
                        if (scUi == null || !scUi.isActiveAndEnabled) continue;
                        try { StageCoachRefreshMethod.Invoke(scUi, null); } catch { }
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
                _log.LogWarning($"[SoftResync] Обнаружено расхождение в '{contextTag}' (мой={mine}, напарник={theirs}).");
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
                string id = (ItemIdProp?.GetValue(item) as string)
                            ?? (ItemIdField?.GetValue(item) as string)
                            ?? item.ToString();
                int qty = ItemQtyProp != null ? (int)ItemQtyProp.GetValue(item) : 0;
                sb.Append(';').Append(id).Append('x').Append(qty);
            }
        }
    }
}
