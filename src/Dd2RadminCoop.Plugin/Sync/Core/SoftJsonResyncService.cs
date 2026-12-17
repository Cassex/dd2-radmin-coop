using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Assets.Code.Actor;
using Assets.Code.Combat;
using Assets.Code.Game;
using Assets.Code.Item;
using Assets.Code.Math;
using Assets.Code.Run;
using Assets.Code.Utils;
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
        private readonly CoopNetworkTransport _net;
        private readonly ManualLogSource _log;
        private readonly Dictionary<string, string> _localDigests = new Dictionary<string, string>();
        private readonly Dictionary<string, string> _remoteDigests = new Dictionary<string, string>();
        private float _lastSoftPatchTime;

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
                var roster = gt != null ? Traverse.Create(gt).Field("m_RosterManager").GetValue<Assets.Code.Roster.RosterManager>() : null;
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
                    AppendInventorySummary(sb, actor.GetTrinketInventory());
                    AppendInventorySummary(sb, actor.GetCombatSkillInventory());
                }
            }

            if (includeInventoryAndValues)
            {
                try
                {
                    var gt = Singleton<GameTypeMgr>.Instance;
                    var inv = gt != null ? Traverse.Create(gt).Field("m_PlayerInventory").GetValue<ItemInventory>() : null;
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

            EvaluateContext(contextTag);
        }

        public void OnDigestReceived(string contextTag, string partnerHash)
        {
            if (string.IsNullOrEmpty(contextTag)) return;
            _remoteDigests[contextTag] = partnerHash ?? string.Empty;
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
                foreach (var actor in GetPartyActors())
                {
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
                    var inv = Traverse.Create(gt).Field("m_PlayerInventory").GetValue<ItemInventory>();
                    if (inv != null)
                    {
                        JToken invJson = inv.SaveToJson();
                        if (invJson != null) root["playerInventory"] = invJson;
                    }

                    var coach = Traverse.Create(gt).Field("m_StageCoach").GetValue<Assets.Code.Game.StageCoach.StageCoach>();
                    if (coach != null)
                    {
                        JToken coachJson = coach.SaveToJson();
                        if (coachJson != null) root["stageCoach"] = coachJson;
                    }

                    if (includeRngAndRunValues)
                    {
                        var runValues = Traverse.Create(gt).Field("m_RunValues").GetValue<RunValues>();
                        if (runValues != null)
                        {
                            var valuesObj = new JObject();
                            foreach (string key in new[] { "gold", "relics", "baubles", "mastery", "torch" })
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
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[SoftResync] Ошибка формирования JSON-патча: {ex}");
            }
        }

        public void ApplyIncomingSoftPatch(SoftJsonStatePatchPacket packet)
        {
            if (packet?.CompressedJsonPayload == null) return;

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

                var partyByGuid = GetPartyActors().ToDictionary(a => a.ActorGuid, a => a);
                if (root["actors"] is JArray actorsArr)
                {
                    foreach (JToken entry in actorsArr)
                    {
                        uint guid = entry.Value<uint>("guid");
                        if (partyByGuid.TryGetValue(guid, out var actor) && entry["data"] is JObject actorData)
                        {
                            actor.LoadFromJson(actorData);
                        }
                    }
                }

                var gt = Singleton<GameTypeMgr>.Instance;
                if (gt != null)
                {
                    if (root["playerInventory"] is JObject invObj)
                    {
                        var inv = Traverse.Create(gt).Field("m_PlayerInventory").GetValue<ItemInventory>();
                        inv?.LoadFromJson(invObj);
                    }

                    if (root["stageCoach"] is JObject coachObj)
                    {
                        var coach = Traverse.Create(gt).Field("m_StageCoach").GetValue<Assets.Code.Game.StageCoach.StageCoach>();
                        coach?.LoadFromJson(coachObj);
                    }

                    if (!isPeerGearPatch && root["runValues"] is JObject rvObj)
                    {
                        var runValues = Traverse.Create(gt).Field("m_RunValues").GetValue<RunValues>();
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

                SoftResyncsApplied++;
                _log.LogInfo($"[SoftResync] Применён мягкий патч '{packet.ContextTag}' на лету (всего коррекций: {SoftResyncsApplied}).");
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[SoftResync] Не удалось применить мягкий патч: {ex}");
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
                if (_net.IsHost && UnityEngine.Time.unscaledTime - _lastSoftPatchTime > 1.0f)
                {
                    BroadcastAuthoritativeSoftPatch(contextTag);
                }
            }
        }

        public static JObject CaptureRandomContainersJson()
        {
            var result = new JObject();
            try
            {
                var saveMethod = AccessTools.Method(typeof(RandomContainer), "SaveToJson");
                if (saveMethod == null) return result;

                object savedInst = Traverse.Create(typeof(RandomContainer)).Field("s_SavedInstance").GetValue()
                                   ?? Traverse.Create(typeof(RandomContainer)).Property("s_Saved").GetValue();
                if (savedInst != null)
                {
                    JToken savedToken = saveMethod.Invoke(savedInst, null) as JToken;
                    if (savedToken != null) result["saved"] = savedToken;
                }

                object unsavedInst = Traverse.Create(typeof(RandomContainer)).Field("s_UnsavedInstance").GetValue()
                                     ?? Traverse.Create(typeof(RandomContainer)).Property("s_Unsaved").GetValue();
                if (unsavedInst != null)
                {
                    JToken unsavedToken = saveMethod.Invoke(unsavedInst, null) as JToken;
                    if (unsavedToken != null) result["unsaved"] = unsavedToken;
                }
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
                var loadMethod = AccessTools.Method(typeof(RandomContainer), "LoadFromJson");
                if (loadMethod == null) return;

                if (rngBundle["saved"] is JObject savedObj)
                {
                    object savedInst = Traverse.Create(typeof(RandomContainer)).Field("s_SavedInstance").GetValue()
                                       ?? Traverse.Create(typeof(RandomContainer)).Property("s_Saved").GetValue();
                    if (savedInst != null)
                    {
                        var pars = loadMethod.GetParameters();
                        object[] args = pars.Length == 2 ? new object[] { savedObj, true } : new object[] { savedObj };
                        loadMethod.Invoke(savedInst, args);
                    }
                }

                if (rngBundle["unsaved"] is JObject unsavedObj)
                {
                    object unsavedInst = Traverse.Create(typeof(RandomContainer)).Field("s_UnsavedInstance").GetValue()
                                         ?? Traverse.Create(typeof(RandomContainer)).Property("s_Unsaved").GetValue();
                    if (unsavedInst != null)
                    {
                        var pars = loadMethod.GetParameters();
                        object[] args = pars.Length == 2 ? new object[] { unsavedObj, true } : new object[] { unsavedObj };
                        loadMethod.Invoke(unsavedInst, args);
                    }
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
                string id = Traverse.Create(item).Property("ItemId").GetValue<string>()
                            ?? Traverse.Create(item).Field("m_ItemId").GetValue<string>()
                            ?? item.ToString();
                int qty = Traverse.Create(item).Property("Quantity").GetValue<int>();
                sb.Append(';').Append(id).Append('x').Append(qty);
            }
        }
    }
}
