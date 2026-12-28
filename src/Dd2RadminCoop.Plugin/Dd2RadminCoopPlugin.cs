using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Dd2RadminCoop.Plugin
{
    /// <summary>
    /// Thin static BepInEx 5 bootstrapper for DD2 Radmin Co-op.
    /// Owns the persistent driver GameObject (surviving BepInEx_Manager destruction) and loads/reloads
    /// Dd2RadminCoop.Core.dll + Dd2RadminCoop.Runtime.dll from memory via Mono.Cecil without restarting DD2.
    /// </summary>
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class Dd2RadminCoopPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.dd2radmincoop.mod";
        public const string PluginName = "DD2 Radmin Co-op";
        public const string PluginVersion = "1.3.1";

        private const string RuntimeEntryTypeName = "Dd2RadminCoop.Plugin.RuntimeEntryPoint";
        private const string RuntimeEntryMethodName = "Create";

        private HotReloadLoader _loader;
        private BootstrapperDriver _driver;
        private ConfigEntry<bool> _devModeConfig;
        private ConfigEntry<bool> _autoReloadConfig;
        private ConfigEntry<string> _languageConfig;

        private Action _runtimeTickFrame;
        private Action _runtimeOnGui;
        private Action<string> _runtimeOnApplicationQuit;
        private Func<Dictionary<string, object>> _runtimeShutdownForHotReload;

        private int _generation;
        private int _loadAttemptCounter;
        private string _lastLoadedStamp = string.Empty;
        private string _loadedAtText = string.Empty;
        private string _lastReloadError = string.Empty;
        private string _reloadStatus = "Initializing...";
        private string _pendingReloadReason;
        private float _nextStampPollTime;
        private float _pendingAutoReloadAt = -1f;
        private string _pendingAutoStamp = string.Empty;
        private Dictionary<string, object> _lastCarryover;

        private bool IsRussian =>
            _languageConfig != null
            && string.Equals((_languageConfig.Value ?? string.Empty).Trim(), "RU", StringComparison.OrdinalIgnoreCase);

        private string T(string en, string ru) => IsRussian ? ru : en;

        private void Awake()
        {
            Application.runInBackground = true;

            _languageConfig = Config.Bind("Interface", "Language", "EN",
                "Mod UI language: EN (English, default) or RU (Russian). Can also be switched in-game in the F8 menu.");
            _devModeConfig = Config.Bind("Разработчик", "РежимРазработчика", false,
                "Enables the '3. Developer' tab in the F8 window (code hot-reload and clean save reload for Host).");
            _autoReloadConfig = Config.Bind("Разработчик", "АвтоHotReloadПриСборке", true,
                "When Developer Mode is enabled, automatically reloads code after running deploy.ps1 -HotReload.");

            _reloadStatus = T("Initializing...", "Инициализация...");

            string pluginDir = Path.GetDirectoryName(Info.Location);
            if (string.IsNullOrEmpty(pluginDir))
            {
                pluginDir = Paths.PluginPath;
            }

            _loader = new HotReloadLoader(pluginDir, Logger, () => IsRussian);

            EnsureDriver();
            SceneManager.sceneLoaded += OnSceneLoaded;

            LoadRuntimeGeneration("startup", isHotReload: false);
        }

        private void OnSceneLoaded(Scene _, LoadSceneMode __)
        {
            EnsureDriver();
        }

        private void EnsureDriver()
        {
            if (_driver != null) return;
            var go = new GameObject("Dd2RadminCoop_Driver");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            _driver = go.AddComponent<BootstrapperDriver>();
            _driver.Owner = this;
        }

        internal void QueueHotReload(string reason)
        {
            if (string.IsNullOrEmpty(_pendingReloadReason))
            {
                _pendingReloadReason = string.IsNullOrWhiteSpace(reason) ? "manual" : reason;
                _reloadStatus = T(
                    $"Scheduled hot-reload ({_pendingReloadReason})...",
                    $"Запланирован hot-reload ({_pendingReloadReason})...");
            }
        }

        internal void DriverUpdate()
        {
            try
            {
                if (!string.IsNullOrEmpty(_pendingReloadReason))
                {
                    string reason = _pendingReloadReason;
                    _pendingReloadReason = null;
                    _pendingAutoReloadAt = -1f;
                    PerformHotReload(reason);
                }

                PollAutoReloadStamp();
                _runtimeTickFrame?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.LogError(T(
                    $"[Bootstrap] Error in DriverUpdate: {ex}",
                    $"[Bootstrap] Ошибка в DriverUpdate: {ex}"));
            }
        }

        internal void DriverOnGui()
        {
            try
            {
                if (_runtimeOnGui != null)
                {
                    _runtimeOnGui.Invoke();
                }
                else
                {
                    DrawFallbackRecoveryOverlay();
                }
            }
            catch (Exception ex)
            {
                Logger.LogError(T(
                    $"[Bootstrap] Error in DriverOnGui: {ex}",
                    $"[Bootstrap] Ошибка в DriverOnGui: {ex}"));
            }
        }

        internal void DriverOnApplicationQuit()
        {
            try
            {
                _runtimeOnApplicationQuit?.Invoke(T("Game closing", "Закрытие игры"));
            }
            catch (Exception ex)
            {
                Logger.LogWarning(T(
                    $"[Bootstrap] Warning on quit: {ex.Message}",
                    $"[Bootstrap] Предупреждение при завершении: {ex.Message}"));
            }
        }

        private void PollAutoReloadStamp()
        {
            if (_devModeConfig == null || !_devModeConfig.Value) return;
            if (_autoReloadConfig == null || !_autoReloadConfig.Value) return;

            float now = Time.unscaledTime;
            if (_pendingAutoReloadAt > 0f && now >= _pendingAutoReloadAt)
            {
                _pendingAutoReloadAt = -1f;
                string current = _loader.ReadCurrentStampSignature();
                if (!string.IsNullOrEmpty(current) && current != _lastLoadedStamp)
                {
                    QueueHotReload("auto-deploy-stamp");
                }
                return;
            }

            if (now < _nextStampPollTime) return;
            _nextStampPollTime = now + 0.5f;

            string stamp = _loader.ReadCurrentStampSignature();
            if (!string.IsNullOrEmpty(stamp) && !string.IsNullOrEmpty(_lastLoadedStamp) && stamp != _lastLoadedStamp)
            {
                if (stamp != _pendingAutoStamp)
                {
                    _pendingAutoStamp = stamp;
                    _pendingAutoReloadAt = now + 0.18f;
                    Logger.LogInfo(T(
                        "[HotReload] Detected DLL update (deploy.ps1 -HotReload) -> triggering reload...",
                        "[HotReload] Обнаружено обновление DLL (deploy.ps1 -HotReload) -> запуск перезагрузки..."));
                }
            }
        }

        private void PerformHotReload(string reason)
        {
            Logger.LogInfo(T(
                $"[HotReload] ===== Starting hot-reload ({reason}) =====",
                $"[HotReload] ===== Начинаю hot-reload ({reason}) ====="));

            if (_runtimeShutdownForHotReload != null)
            {
                try
                {
                    _lastCarryover = _runtimeShutdownForHotReload.Invoke();
                }
                catch (Exception ex)
                {
                    Logger.LogError(T(
                        $"[HotReload] Error unloading previous generation #{_generation}: {ex}",
                        $"[HotReload] Ошибка при выгрузке предыдущего поколения #{_generation}: {ex}"));
                }
            }

            _runtimeTickFrame = null;
            _runtimeOnGui = null;
            _runtimeOnApplicationQuit = null;
            _runtimeShutdownForHotReload = null;

            try
            {
                Config.Reload();
            }
            catch (Exception ex)
            {
                Logger.LogWarning(T(
                    $"[HotReload] Failed to reload .cfg: {ex.Message}",
                    $"[HotReload] Не удалось перечитать .cfg: {ex.Message}"));
            }

            LoadRuntimeGeneration(reason, isHotReload: true);
        }

        private void LoadRuntimeGeneration(string reason, bool isHotReload)
        {
            int nextGen = _generation + 1;
            int asmSuffixId = ++_loadAttemptCounter;
            try
            {
                LoadedRuntimeBundle bundle = _loader.LoadGeneration(asmSuffixId);

                Type entryType = bundle.RuntimeAssembly.GetType(RuntimeEntryTypeName, throwOnError: true);
                MethodInfo createMethod = entryType.GetMethod(RuntimeEntryMethodName, BindingFlags.Public | BindingFlags.Static);
                if (createMethod == null)
                {
                    throw new MissingMethodException(RuntimeEntryTypeName, RuntimeEntryMethodName);
                }

                _generation = nextGen;
                _lastLoadedStamp = bundle.StampSignature;
                _pendingAutoStamp = bundle.StampSignature;
                _loadedAtText = bundle.LoadedAtLocal.ToString("HH:mm:ss");
                _lastReloadError = string.Empty;
                _reloadStatus = isHotReload
                    ? T($"Generation #{_generation} loaded at {_loadedAtText} ({reason})",
                        $"Поколение #{_generation} загружено в {_loadedAtText} ({reason})")
                    : T($"Generation #{_generation} started at {_loadedAtText}",
                        $"Поколение #{_generation} запущено в {_loadedAtText}");

                var hostServices = BuildHostServices();
                var carryoverToPass = _lastCarryover;

                object resultObj = createMethod.Invoke(null, new object[] { Logger, Config, hostServices, carryoverToPass });
                var hooks = resultObj as Dictionary<string, object>;
                if (hooks == null)
                {
                    throw new InvalidOperationException(T(
                        "RuntimeEntryPoint.Create did not return a delegate dictionary.",
                        "RuntimeEntryPoint.Create не вернул словарь делегатов."));
                }

                _runtimeTickFrame = hooks.TryGetValue("TickFrame", out object tickObj) ? tickObj as Action : null;
                _runtimeOnGui = hooks.TryGetValue("OnGui", out object guiObj) ? guiObj as Action : null;
                _runtimeOnApplicationQuit = hooks.TryGetValue("OnApplicationQuit", out object quitObj) ? quitObj as Action<string> : null;
                _runtimeShutdownForHotReload = hooks.TryGetValue("ShutdownForHotReload", out object shutObj)
                    ? shutObj as Func<Dictionary<string, object>>
                    : null;

                _lastCarryover = null;
                Logger.LogInfo(T(
                    $"[HotReload] Generation #{_generation} activated successfully.",
                    $"[HotReload] Поколение #{_generation} успешно активировано."));
            }
            catch (Exception ex)
            {
                Exception root = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                _lastReloadError = $"{root.GetType().Name}: {root.Message}";
                _reloadStatus = T(
                    $"Failed to load generation #{nextGen}",
                    $"Ошибка загрузки поколения #{nextGen}");
                bool isTransientFileError = root is IOException || root is BadImageFormatException;
                if (!isTransientFileError)
                {
                    _lastLoadedStamp = _loader.ReadCurrentStampSignature();
                    _pendingAutoStamp = _lastLoadedStamp;
                }
                Logger.LogError(T(
                    $"[HotReload] Failed to load generation #{nextGen} (transient={isTransientFileError}): {root}",
                    $"[HotReload] Сбой загрузки поколения #{nextGen} (transient={isTransientFileError}): {root}"));
            }
        }

        private Dictionary<string, object> BuildHostServices()
        {
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["Generation"] = _generation,
                ["LoadedAtText"] = _loadedAtText,
                ["RuntimeDirectory"] = _loader.ResolveRuntimeDirectory(),
                ["LastReloadError"] = _lastReloadError,
                ["RequestHotReload"] = new Action<string>(QueueHotReload),
                ["GetReloadStatus"] = new Func<string>(() => _reloadStatus),
                ["GetLastReloadError"] = new Func<string>(() => _lastReloadError),
                ["GetStampSignature"] = new Func<string>(() => _lastLoadedStamp)
            };
        }

        private void DrawFallbackRecoveryOverlay()
        {
            float w = 420f;
            float x = Screen.width - w - 14f;
            float y = 14f;
            GUILayout.BeginArea(new Rect(x, y, w, 170f), GUI.skin.box);
            GUILayout.Label(T(
                $"<b>DD2 Radmin Co-op Bootstrapper — load failed #{_generation + 1}</b>",
                $"<b>DD2 Radmin Co-op Bootstrapper — сбой загрузки #{_generation + 1}</b>"));
            GUILayout.Label(T($"Error: {_lastReloadError}", $"Ошибка: {_lastReloadError}"));
            GUILayout.Label(T($"Folder: {_loader.ResolveRuntimeDirectory()}", $"Папка: {_loader.ResolveRuntimeDirectory()}"));
            GUILayout.Label(T(
                "Fix the code and run deploy.ps1 -HotReload or click the button below:",
                "Исправьте код и запустите deploy.ps1 -HotReload или нажмите кнопку ниже:"));
            if (GUILayout.Button(T("Retry Hot Reload", "Повторить Hot Reload")))
            {
                QueueHotReload("fallback-retry");
            }
            GUILayout.EndArea();
        }
    }

    internal sealed class BootstrapperDriver : MonoBehaviour
    {
        public Dd2RadminCoopPlugin Owner { get; set; }

        private void Update()
        {
            if (ReferenceEquals(Owner, null)) return;
            Owner.DriverUpdate();
        }

        private void OnGUI()
        {
            if (ReferenceEquals(Owner, null)) return;
            Owner.DriverOnGui();
        }

        private void OnApplicationQuit()
        {
            if (ReferenceEquals(Owner, null)) return;
            Owner.DriverOnApplicationQuit();
        }
    }
}
