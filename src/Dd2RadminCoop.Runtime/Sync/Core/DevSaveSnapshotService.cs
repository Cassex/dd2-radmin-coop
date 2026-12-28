using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using Assets.Code.Game;
using Assets.Code.Profile;
using Assets.Code.Utils.Serialization;
using BepInEx.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Dd2RadminCoop.Core.Localization;

namespace Dd2RadminCoop.Plugin.Sync.Core
{
    public sealed class DevSaveSnapshotInfo
    {
        public string Name { get; set; }
        public string FilePath { get; set; }
        public DateTime LastWriteTime { get; set; }
        public long SizeBytes { get; set; }
    }

    /// <summary>
    /// Manages protected developer save snapshots outside DD2's SaveFiles directory:
    /// - Embedded read-only Valley start template (valley_start_template.zip, captured from Darkest).
    /// - User-created custom snapshots in Application.persistentDataPath/Dd2RadminCoop/dev_saves/.
    /// - Automatic rolling backups (last 5) in Application.persistentDataPath/Dd2RadminCoop/dev_backups/
    ///   before overwriting the active profile.
    /// </summary>
    public static class DevSaveSnapshotService
    {
        private const int MaxBackupsToKeep = 5;
        private const string EmbeddedValleyResourceSuffix = "valley_start_template.zip";

        public static string SnapshotsDirectory
        {
            get
            {
                string dir = Path.Combine(Application.persistentDataPath, "Dd2RadminCoop", "dev_saves");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static string BackupsDirectory
        {
            get
            {
                string dir = Path.Combine(Application.persistentDataPath, "Dd2RadminCoop", "dev_backups");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static List<DevSaveSnapshotInfo> ListSnapshots()
        {
            var result = new List<DevSaveSnapshotInfo>();
            try
            {
                string dir = SnapshotsDirectory;
                if (!Directory.Exists(dir)) return result;

                foreach (string path in Directory.GetFiles(dir, "*.zip", SearchOption.TopDirectoryOnly))
                {
                    var fi = new FileInfo(path);
                    result.Add(new DevSaveSnapshotInfo
                    {
                        Name = Path.GetFileNameWithoutExtension(path),
                        FilePath = path,
                        LastWriteTime = fi.LastWriteTime,
                        SizeBytes = fi.Length
                    });
                }

                result.Sort((a, b) => b.LastWriteTime.CompareTo(a.LastWriteTime));
            }
            catch
            {
            }
            return result;
        }

        public static bool TryReadEmbeddedValleyTemplate(out byte[] zipBytes, out string error)
        {
            zipBytes = null;
            error = string.Empty;
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                string resName = asm.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith(EmbeddedValleyResourceSuffix, StringComparison.OrdinalIgnoreCase));

                if (string.IsNullOrEmpty(resName))
                {
                    error = ModLoc.T(
                        "Embedded Valley template (valley_start_template.zip) not found in assembly.",
                        "Вшитый эталон Долины (valley_start_template.zip) не найден в сборке.");
                    return false;
                }

                using (Stream s = asm.GetManifestResourceStream(resName))
                {
                    if (s == null)
                    {
                        error = ModLoc.T(
                            "Failed to open embedded Valley template stream.",
                            "Не удалось открыть поток вшитого эталона Долины.");
                        return false;
                    }
                    using (var ms = new MemoryStream())
                    {
                        s.CopyTo(ms);
                        zipBytes = ms.ToArray();
                        return zipBytes.Length > 0;
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static bool TrySaveCurrentProfileAsSnapshot(string rawName, ManualLogSource log, out string savedName, out string error)
        {
            savedName = string.Empty;
            error = string.Empty;

            if (SaveSandboxPatch.IsSandboxActive)
            {
                error = ModLoc.T(
                    "Creating snapshots is unavailable while Guest save sandbox is active.",
                    "Создание снимков недоступно в песочнице Гостя.");
                return false;
            }

            try
            {
                if (!ProfileBhv.HasInstance(false) || ProfileBhv.Instance == null)
                {
                    error = ModLoc.T(
                        "Game profile is not initialized yet.",
                        "Профиль игры ещё не инициализирован.");
                    return false;
                }

                ProfileInstance activeProfile = ProfileBhv.Instance.GetCurrentProfile();
                if (activeProfile == null || activeProfile.ProfileGuid == 0)
                {
                    error = ModLoc.T(
                        "No active profile to save.",
                        "Нет активного профиля для сохранения.");
                    return false;
                }

                uint guid = activeProfile.ProfileGuid;

                // Flush live state to disk if currently inside a playable campaign mode
                GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
                if (ProfileCheckpointCoordinator.IsInPlayableCampaignMode(mode) && !CleanSaveReloadController.SuppressDiskSaves)
                {
                    try
                    {
                        SaveUtils.SaveCurrentGameMode("dev_snapshot", false);
                        SaveUtils.SaveCurrentProfile();
                    }
                    catch (Exception flushEx)
                    {
                        log?.LogWarning(ModLoc.T(
                            $"[DevSaves] Warning flushing current state to disk: {flushEx.Message}",
                            $"[DevSaves] Предупреждение при сбросе текущего состояния на диск: {flushEx.Message}"));
                    }
                }

                string profilesRoot = SaveUtils.PROFILES_SAVE_ROOT_PATH;
                if (string.IsNullOrEmpty(profilesRoot) || !Directory.Exists(profilesRoot))
                {
                    error = ModLoc.T(
                        "DD2 profiles folder not found.",
                        "Папка профилей DD2 не найдена.");
                    return false;
                }

                string profileFile = Path.Combine(profilesRoot, $"profile_{guid}.json");
                if (!File.Exists(profileFile))
                {
                    error = ModLoc.T(
                        $"Active profile file profile_{guid}.json not found on disk.",
                        $"Файл активного профиля profile_{guid}.json не найден на диске.");
                    return false;
                }

                savedName = SanitizeSnapshotName(rawName);
                string dstZip = Path.Combine(SnapshotsDirectory, savedName + ".zip");
                string tempZip = dstZip + ".tmp";

                PackProfileToCanonicalZip(profilesRoot, guid, tempZip);
                if (File.Exists(dstZip)) File.Delete(dstZip);
                File.Move(tempZip, dstZip);

                long sizeKb = new FileInfo(dstZip).Length / 1024;
                log?.LogInfo(ModLoc.T(
                    $"[DevSaves] Saved snapshot '{savedName}' from profile GUID={guid} ({mode}, {sizeKb} KB): {dstZip}",
                    $"[DevSaves] Сохранён снимок '{savedName}' из профиля GUID={guid} ({mode}, {sizeKb} КБ): {dstZip}"));
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                log?.LogError(ModLoc.T(
                    $"[DevSaves] Error saving snapshot: {ex}",
                    $"[DevSaves] Ошибка сохранения снимка: {ex}"));
                return false;
            }
        }

        public static bool DeleteSnapshot(string filePath, ManualLogSource log)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
                string fullSnapDir = Path.GetFullPath(SnapshotsDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string fullTarget = Path.GetFullPath(filePath);
                if (!fullTarget.StartsWith(fullSnapDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;

                File.Delete(fullTarget);
                log?.LogInfo(ModLoc.T(
                    $"[DevSaves] Deleted snapshot: {Path.GetFileName(fullTarget)}",
                    $"[DevSaves] Удалён снимок: {Path.GetFileName(fullTarget)}"));
                return true;
            }
            catch (Exception ex)
            {
                log?.LogWarning(ModLoc.T(
                    $"[DevSaves] Failed to delete snapshot: {ex.Message}",
                    $"[DevSaves] Не удалось удалить снимок: {ex.Message}"));
                return false;
            }
        }

        public static bool TryApplySnapshotToActiveProfile(
            byte[] zipBytes,
            uint targetProfileGuid,
            string preserveProfileName,
            ManualLogSource log,
            out string backupPath,
            out string error)
        {
            backupPath = string.Empty;
            error = string.Empty;

            if (SaveSandboxPatch.IsSandboxActive)
            {
                error = ModLoc.T(
                    "Overwriting profile is blocked while Guest save sandbox is active.",
                    "Запрещено перезаписывать профиль при активной песочнице Гостя.");
                return false;
            }

            if (zipBytes == null || zipBytes.Length == 0)
            {
                error = ModLoc.T("Save archive is empty.", "Архив сейва пуст.");
                return false;
            }

            try
            {
                string profilesRoot = SaveUtils.PROFILES_SAVE_ROOT_PATH;
                if (string.IsNullOrEmpty(profilesRoot))
                {
                    error = ModLoc.T(
                        "Could not resolve DD2 profiles folder path.",
                        "Не удалось определить путь к папке профилей DD2.");
                    return false;
                }
                Directory.CreateDirectory(profilesRoot);

                uint guid = targetProfileGuid;
                if (guid == 0 && ProfileBhv.HasInstance(false) && ProfileBhv.Instance != null)
                {
                    guid = ProfileBhv.Instance.GetCurrentProfileGuid();
                }
                if (guid == 0) guid = 1u;

                string targetProfileJsonPath = Path.Combine(profilesRoot, $"profile_{guid}.json");
                string effectiveName = preserveProfileName;
                if (string.IsNullOrWhiteSpace(effectiveName) && File.Exists(targetProfileJsonPath))
                {
                    try
                    {
                        var existingObj = JObject.Parse(File.ReadAllText(targetProfileJsonPath, Encoding.UTF8));
                        effectiveName = existingObj.Value<string>("m_Name");
                    }
                    catch
                    {
                    }
                }
                if (string.IsNullOrWhiteSpace(effectiveName))
                {
                    effectiveName = "Darkest";
                }

                // 0) Validate archive contains profile.json and safe paths BEFORE touching existing profile/runs
                bool hasProfileJson = false;
                using (var valMs = new MemoryStream(zipBytes))
                using (var valArchive = new ZipArchive(valMs, ZipArchiveMode.Read))
                {
                    foreach (ZipArchiveEntry entry in valArchive.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name)) continue;
                        string norm = entry.FullName.Replace('\\', '/').TrimStart('/');
                        if (string.Equals(norm, "profile.json", StringComparison.OrdinalIgnoreCase))
                        {
                            using (var sr = new StreamReader(entry.Open(), Encoding.UTF8))
                            {
                                JObject.Parse(sr.ReadToEnd());
                            }
                            hasProfileJson = true;
                        }
                    }
                }
                if (!hasProfileJson)
                {
                    error = ModLoc.T(
                        "Save archive is missing a valid profile.json.",
                        "В архиве сейва отсутствует корректный profile.json.");
                    return false;
                }

                // 1) Automatic safety backup of the active profile before overwriting
                if (File.Exists(targetProfileJsonPath))
                {
                    string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                    string bkZip = Path.Combine(BackupsDirectory, $"profile_{guid}_{stamp}.zip");
                    PackProfileToCanonicalZip(profilesRoot, guid, bkZip);
                    backupPath = bkZip;
                    PruneOldBackups(MaxBackupsToKeep);
                    log?.LogInfo(ModLoc.T(
                        $"[DevSaves] Created auto-backup of active profile GUID={guid}: {bkZip}",
                        $"[DevSaves] Создан автобэкап активного профиля GUID={guid}: {bkZip}"));
                }

                // 2) Clean previous runs directory and companion files for targetProfileGuid
                string runsDir = Path.Combine(profilesRoot, $"profile_{guid}_runs");
                if (Directory.Exists(runsDir))
                {
                    Directory.Delete(runsDir, recursive: true);
                }
                Directory.CreateDirectory(runsDir);

                string fullRunsDir = Path.GetFullPath(runsDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                bool wroteProfileJson = false;

                using (var ms = new MemoryStream(zipBytes))
                using (var archive = new ZipArchive(ms, ZipArchiveMode.Read))
                {
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry
                        string norm = entry.FullName.Replace('\\', '/').TrimStart('/');

                        if (string.Equals(norm, "profile.json", StringComparison.OrdinalIgnoreCase))
                        {
                            string rawJson;
                            using (var sr = new StreamReader(entry.Open(), Encoding.UTF8))
                            {
                                rawJson = sr.ReadToEnd();
                            }

                            JObject obj = JObject.Parse(rawJson);
                            obj["m_ProfileGuid"] = guid;
                            obj["m_Name"] = effectiveName;
                            obj["is_current"] = true;

                            string patchedJson = obj.ToString(Formatting.Indented);
                            File.WriteAllText(targetProfileJsonPath, patchedJson, new UTF8Encoding(false));
                            File.WriteAllText(Path.Combine(profilesRoot, $"profile_{guid}.backup"), patchedJson, new UTF8Encoding(false));
                            wroteProfileJson = true;
                        }
                        else if (string.Equals(norm, "collection.json", StringComparison.OrdinalIgnoreCase))
                        {
                            ExtractEntryToFile(entry, Path.Combine(profilesRoot, $"collection_{guid}.json"));
                        }
                        else if (string.Equals(norm, "narration.json", StringComparison.OrdinalIgnoreCase))
                        {
                            ExtractEntryToFile(entry, Path.Combine(profilesRoot, $"narration_{guid}.json"));
                        }
                        else if (string.Equals(norm, "tutorial.json", StringComparison.OrdinalIgnoreCase))
                        {
                            ExtractEntryToFile(entry, Path.Combine(profilesRoot, $"tutorial_{guid}.json"));
                        }
                        else if (norm.StartsWith("runs/", StringComparison.OrdinalIgnoreCase))
                        {
                            string relRunPath = norm.Substring("runs/".Length);
                            if (string.IsNullOrWhiteSpace(relRunPath)) continue;

                            string dstPath = Path.GetFullPath(Path.Combine(runsDir, relRunPath.Replace('/', Path.DirectorySeparatorChar)));
                            if (!dstPath.StartsWith(fullRunsDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;

                            string parent = Path.GetDirectoryName(dstPath);
                            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                            ExtractEntryToFile(entry, dstPath);
                        }
                    }
                }

                if (!wroteProfileJson)
                {
                    error = ModLoc.T(
                        "Save archive is missing profile.json.",
                        "В архиве сейва отсутствует profile.json.");
                    return false;
                }

                log?.LogInfo(ModLoc.T(
                    $"[DevSaves] Snapshot successfully applied to active profile GUID={guid} ('{effectiveName}').",
                    $"[DevSaves] Снимок успешно развёрнут в активный профиль GUID={guid} ('{effectiveName}')."));
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                log?.LogError(ModLoc.T(
                    $"[DevSaves] Error applying snapshot: {ex}",
                    $"[DevSaves] Ошибка развёртывания снимка: {ex}"));
                return false;
            }
        }

        private static void PackProfileToCanonicalZip(string profilesRoot, uint guid, string outputZipPath)
        {
            if (File.Exists(outputZipPath)) File.Delete(outputZipPath);

            using (var fs = File.Create(outputZipPath))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                AddFileIfExists(archive, Path.Combine(profilesRoot, $"profile_{guid}.json"), "profile.json");
                AddFileIfExists(archive, Path.Combine(profilesRoot, $"collection_{guid}.json"), "collection.json");
                AddFileIfExists(archive, Path.Combine(profilesRoot, $"narration_{guid}.json"), "narration.json");
                AddFileIfExists(archive, Path.Combine(profilesRoot, $"tutorial_{guid}.json"), "tutorial.json");

                string runsDir = Path.Combine(profilesRoot, $"profile_{guid}_runs");
                if (Directory.Exists(runsDir))
                {
                    foreach (string file in Directory.GetFiles(runsDir, "*", SearchOption.AllDirectories))
                    {
                        string rel = file.Substring(runsDir.Length).TrimStart('\\', '/').Replace('\\', '/');
                        if (string.IsNullOrEmpty(rel)) continue;
                        AddFileIfExists(archive, file, "runs/" + rel);
                    }
                }
            }
        }

        private static void AddFileIfExists(ZipArchive archive, string filePath, string entryName)
        {
            if (!File.Exists(filePath)) return;
            var entry = archive.CreateEntry(entryName, System.IO.Compression.CompressionLevel.Optimal);
            using (var dst = entry.Open())
            using (var src = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                src.CopyTo(dst);
            }
        }

        private static void ExtractEntryToFile(ZipArchiveEntry entry, string dstPath)
        {
            using (var src = entry.Open())
            using (var dst = File.Create(dstPath))
            {
                src.CopyTo(dst);
            }
        }

        private static void PruneOldBackups(int keepCount)
        {
            try
            {
                var files = Directory.GetFiles(BackupsDirectory, "*.zip", SearchOption.TopDirectoryOnly)
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .ToList();

                for (int i = keepCount; i < files.Count; i++)
                {
                    try { files[i].Delete(); } catch { }
                }
            }
            catch
            {
            }
        }

        public static string SanitizeSnapshotName(string rawName)
        {
            string trimmed = (rawName ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                return $"save_{DateTime.Now:yyyyMMdd_HHmmss}";
            }

            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(trimmed.Length);
            foreach (char c in trimmed)
            {
                if (c == '.' && sb.Length == 0) continue;
                sb.Append(invalid.Contains(c) ? '_' : c);
            }

            string clean = sb.ToString().Trim().TrimEnd('.');
            if (clean.Length > 48) clean = clean.Substring(0, 48).Trim();
            return string.IsNullOrEmpty(clean) ? $"save_{DateTime.Now:yyyyMMdd_HHmmss}" : clean;
        }
    }
}
