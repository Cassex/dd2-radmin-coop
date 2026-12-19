using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Assets.Code.Actor;
using BepInEx;
using Dd2RadminCoop.Core.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Dd2RadminCoop.Plugin.Sync.Core
{
    public static class CoopDiagLog
    {
        private static readonly object SyncLock = new object();
        private static StreamWriter _writer;
        private static string _roleTag = "OFFLINE";
        private static string _logPath = string.Empty;
        private static int _pid;
        private static int _generation;
        private static volatile bool _enabled;

        public static bool IsEnabled => _enabled;
        public static string LogFilePath => _logPath;

        public static void Initialize(int generation, string roleTag, bool enabled)
        {
            lock (SyncLock)
            {
                _generation = generation;
                _pid = Process.GetCurrentProcess().Id;
                _roleTag = string.IsNullOrWhiteSpace(roleTag) ? "OFFLINE" : roleTag;
                _enabled = enabled;

                if (_enabled)
                {
                    EnsureWriterLocked();
                    WriteLocked("BOOT", $"=== GEN #{_generation} pid={_pid} role={_roleTag} runInBg={Application.runInBackground} timeScale={Time.timeScale:F2} screen={Screen.width}x{Screen.height} ===");
                }
            }
        }

        public static void SetEnabled(bool enabled)
        {
            if (_enabled == enabled) return;
            lock (SyncLock)
            {
                _enabled = enabled;
                if (_enabled)
                {
                    EnsureWriterLocked();
                    WriteLocked("BOOT", $"=== Diag log enabled (GEN #{_generation} pid={_pid} role={_roleTag}) ===");
                }
                else if (_writer != null)
                {
                    try
                    {
                        WriteLocked("BOOT", "=== Diag log disabled ===");
                        _writer.Flush();
                        _writer.Dispose();
                    }
                    catch
                    {
                    }
                    finally
                    {
                        _writer = null;
                    }
                }
            }
        }

        private static void EnsureWriterLocked()
        {
            if (_writer != null) return;
            try
            {
                string dir = Path.Combine(Paths.BepInExRootPath, "coop_logs");
                Directory.CreateDirectory(dir);
                _logPath = Path.Combine(dir, $"coop_pid{_pid}.log");

                var fs = new FileStream(_logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                _writer = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
            }
            catch
            {
            }
        }

        public static void SetRole(string roleTag)
        {
            string next = string.IsNullOrWhiteSpace(roleTag) ? "OFFLINE" : roleTag;
            lock (SyncLock)
            {
                if (!string.Equals(_roleTag, next, StringComparison.Ordinal))
                {
                    _roleTag = next;
                    if (_enabled)
                    {
                        WriteLocked("ROLE", $"Role changed -> {_roleTag}");
                    }
                }
            }
        }

        public static void Write(string tag, string message)
        {
            if (!_enabled) return;
            lock (SyncLock)
            {
                if (!_enabled) return;
                WriteLocked(tag, message);
            }
        }

        public static void CloseForReload()
        {
            lock (SyncLock)
            {
                try
                {
                    WriteLocked("RELOAD", "Closing diag log writer for hot-reload...");
                    _writer?.Flush();
                    _writer?.Dispose();
                }
                catch
                {
                }
                finally
                {
                    _writer = null;
                }
            }
        }

        public static string BuildRngSummary()
        {
            if (!_enabled) return string.Empty;
            try
            {
                JObject rng = SoftJsonResyncService.CaptureRandomContainersJson();
                string savedHash = rng?["saved"] != null
                    ? ShortHash(rng["saved"].ToString(Formatting.None))
                    : "none";
                string unsavedHash = rng?["unsaved"] != null
                    ? ShortHash(rng["unsaved"].ToString(Formatting.None))
                    : "none";
                string unityHash = rng?["unityState"] != null
                    ? ShortHash(rng["unityState"].ToString(Formatting.None))
                    : "none";
                return $"seed={DeterministicRngPatch.ReadCurrentRunSeed()} nextGuid={DeterministicRngPatch.GetNextActorGuid()} rng(saved={savedHash},unsaved={unsavedHash},unity={unityHash})";
            }
            catch (Exception ex)
            {
                return $"rng_err={ex.Message}";
            }
        }

        public static string BuildActorsSummary(IReadOnlyList<ActorInstance> actors)
        {
            if (!_enabled) return string.Empty;
            if (actors == null || actors.Count == 0) return "[]";
            var sb = new StringBuilder(256);
            sb.Append('[');
            bool first = true;
            foreach (var a in actors.OrderBy(x => x != null ? x.ActorGuid : 0u))
            {
                if (a == null) continue;
                if (!first) sb.Append("; ");
                first = false;
                sb.Append(a.ActorGuid)
                  .Append(':').Append(a.ActorDataId)
                  .Append(" hp=").Append(Math.Round(a.HpRounded, 1))
                  .Append(" st=").Append(Math.Round(a.Stress, 1))
                  .Append(" pos=").Append(a.TeamPosition);
            }
            sb.Append(']');
            return sb.ToString();
        }

        public static void LogIncomingPatchDiff(string contextTag, JObject hostRoot, Dictionary<uint, ActorInstance> localActorsByGuid, JObject localInvJson, JObject localRngJson)
        {
            if (!_enabled) return;
            try
            {
                var diffs = new List<string>();

                int localSeed = DeterministicRngPatch.ReadCurrentRunSeed();
                int hostSeed = hostRoot.Value<int?>("seed") ?? 0;
                if (hostSeed != 0 && hostSeed != localSeed)
                {
                    diffs.Add($"seed local={localSeed} host={hostSeed}");
                }

                uint localNextGuid = DeterministicRngPatch.GetNextActorGuid();
                uint hostNextGuid = hostRoot.Value<uint?>("nextActorGuid") ?? 0u;
                if (hostNextGuid != 0 && hostNextGuid != localNextGuid)
                {
                    diffs.Add($"nextGuid local={localNextGuid} host={hostNextGuid}");
                }

                if (hostRoot["actors"] is JArray actorsArr)
                {
                    foreach (JToken entry in actorsArr)
                    {
                        uint guid = entry.Value<uint>("guid");
                        if (!(entry["data"] is JObject hostData)) continue;

                        if (!localActorsByGuid.TryGetValue(guid, out ActorInstance localActor) || localActor == null)
                        {
                            diffs.Add($"actor {guid}: MISSING locally (present on host)");
                            continue;
                        }

                        JObject localData = localActor.SaveToJson() as JObject;
                        if (localData == null) continue;

                        string aDiff = DiffActorFields(guid, localActor.ActorDataId, localData, hostData);
                        if (!string.IsNullOrEmpty(aDiff))
                        {
                            diffs.Add(aDiff);
                        }
                    }
                }

                if (hostRoot["playerInventory"] is JObject hostInv && localInvJson != null)
                {
                    string hInv = ShortHash(hostInv.ToString(Formatting.None));
                    string lInv = ShortHash(localInvJson.ToString(Formatting.None));
                    if (!string.Equals(hInv, lInv, StringComparison.Ordinal))
                    {
                        diffs.Add($"playerInventory hash local={lInv} host={hInv}");
                    }
                }

                if (hostRoot["rngBundle"] is JObject hostRng && localRngJson != null)
                {
                    foreach (string k in new[] { "saved", "unsaved", "unityState" })
                    {
                        string hH = hostRng[k] != null ? ShortHash(hostRng[k].ToString(Formatting.None)) : "none";
                        string lH = localRngJson[k] != null ? ShortHash(localRngJson[k].ToString(Formatting.None)) : "none";
                        if (!string.Equals(hH, lH, StringComparison.Ordinal))
                        {
                            diffs.Add($"rng.{k} local={lH} host={hH}");
                        }
                    }
                }

                if (diffs.Count == 0)
                {
                    Write("DIFF", $"context={contextTag} -> no JSON diffs found (model already matched host)");
                }
                else
                {
                    Write("DIFF", $"context={contextTag} -> {diffs.Count} difference(s):");
                    for (int i = 0; i < diffs.Count; i++)
                    {
                        Write("DIFF", $"  [{i + 1}] {diffs[i]}");
                    }
                }
            }
            catch (Exception ex)
            {
                Write("DIFF", $"context={contextTag} diff_err={ex.Message}");
            }
        }

        private static string DiffActorFields(uint guid, string dataId, JObject localData, JObject hostData)
        {
            var parts = new List<string>();
            var allKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in localData.Properties()) allKeys.Add(p.Name);
            foreach (var p in hostData.Properties()) allKeys.Add(p.Name);

            foreach (string key in allKeys.OrderBy(k => k))
            {
                string lVal = localData[key]?.ToString(Formatting.None) ?? "<null>";
                string hVal = hostData[key]?.ToString(Formatting.None) ?? "<null>";
                if (!string.Equals(lVal, hVal, StringComparison.Ordinal))
                {
                    if (lVal.Length > 100 || hVal.Length > 100)
                    {
                        parts.Add($"{key}:hash({ShortHash(lVal)}!={ShortHash(hVal)})");
                    }
                    else
                    {
                        parts.Add($"{key}({lVal}!={hVal})");
                    }
                }
            }

            if (parts.Count == 0) return string.Empty;
            return $"actor {guid}({dataId}): " + string.Join(", ", parts);
        }

        private static string ShortHash(string s)
        {
            string hex = StateHasher.ComputeHex(s ?? string.Empty);
            return hex.Length > 8 ? hex.Substring(0, 8) : hex;
        }

        private static void WriteLocked(string tag, string message)
        {
            if (_writer == null) return;
            try
            {
                string ts = DateTime.Now.ToString("HH:mm:ss.fff");
                _writer.WriteLine($"[{ts}] [{_roleTag}] [{tag}] {message}");
            }
            catch
            {
            }
        }
    }
}
