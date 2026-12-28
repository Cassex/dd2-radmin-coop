using System;
using System.Collections.Generic;
using System.Linq;
using Assets.Code.Game;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Localization;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Core.Voting;
using Dd2RadminCoop.Plugin.Config;
using Dd2RadminCoop.Plugin.Sync.Core;

namespace Dd2RadminCoop.Plugin.UI
{
    public sealed class CoopUiController
    {
        private struct ToastItem
        {
            public string Text;
            public float ExpiresAt;
        }

        public Dd2RadminCoopRuntime CorePlugin { get; }
        public bool IsMenuOpen => _menuOpen;
        public int SelectedTab => _selectedTab;
        private bool CanAccessDeveloperMenu => CorePlugin != null;

        private bool _menuOpen;
        private int _selectedTab;
        private Rect _windowRect = new Rect(40f, 40f, 600f, 560f);
        private bool _hudCollapsed;
        private Vector2 _hudPos = new Vector2(-1f, 12f);
        private bool _hudDragging;
        private Vector2 _hudDragOffset;
        private string _ipInput = "26.0.0.1";
        private string _portInput = "26952";
        private string _nameInput = "Player";
        private string _detectedRadminIp = "not detected";
        private float _nextIpRefresh;
        private Vector2 _connTabScroll;
        private Vector2 _rulesTabScroll;
        private Vector2 _devTabScroll;
        private string _devSaveNameInput = string.Empty;
        private List<DevSaveSnapshotInfo> _cachedDevSnapshots = new List<DevSaveSnapshotInfo>();
        private IReadOnlyList<DiscoveredLanRoom> _cachedDiscoveredRooms = Array.Empty<DiscoveredLanRoom>();
        private string _pendingDeleteSnapshotPath;
        private uint _pendingToggleDraftHeroGuid;
        private float _nextDevSnapshotsRefresh;
        private readonly List<ToastItem> _toasts = new List<ToastItem>();

        private GUIStyle _hudBoxStyle;
        private GUIStyle _hudLabelStyle;
        private GUIStyle _hudSmallLabelStyle;
        private GUIStyle _windowStyle;
        private GUIStyle _toastStyle;
        private GUIStyle _headerStyle;
        private GUIStyle _heroRowHostStyle;
        private GUIStyle _heroRowGuestStyle;
        private GUIStyle _heroNameStyle;
        private GUIStyle _heroSubStyle;
        private GUIStyle _heroMonogramStyle;
        private GUIStyle _syncLockTitleStyle;
        private Texture2D _darkBgTex;
        private Texture2D _hostRowTex;
        private Texture2D _guestRowTex;
        private Texture2D _hostBorderTex;
        private Texture2D _guestBorderTex;
        private Texture2D _avatarBgTex;
        private Texture2D _spinnerTex;
        private bool _loggedUpdate;
        private bool _loggedGui;

        // Hero assignment panel cache & draft selection (rebuilt in TickUi at <= 2 Hz so IMGUI Layout/Repaint always match)
        private List<PartyHeroInfo> _cachedPartyHeroes = new List<PartyHeroInfo>();
        private float _nextHeroListRefreshAt;
        private readonly HashSet<uint> _draftGuestGuids = new HashSet<uint>();
        private int _draftSyncedOwnershipRevision = -1;
        private string _draftPartySignature = string.Empty;

        // Cached HUD lines rebuilt at <= 4 Hz so DrawHudCorner() uses zero GUILayout & zero per-frame allocations
        private float _nextHudRefreshAt;
        private TransportRole _hudCachedRole = (TransportRole)255;
        private bool _hudCachedConnected;
        private GameModeType _hudCachedMode;
        private string _hudLineTitle = string.Empty;
        private string _hudLineStatus = string.Empty;
        private string _hudLineMode = string.Empty;
        private string _hudLineContext = string.Empty;
        private string _hudLinePartnerReady = string.Empty;
        private string _hudGuestReadyBtnLabel = string.Empty;
        private bool _hudShowAfkLine;
        private bool _hudShowQuickControls;
        private bool _hudCachedMyAfk;
        private bool _hudCachedIsDriver;
        private ModLanguage _hudCachedLang = (ModLanguage)255;
        private string _hudAfkBtnLabel = string.Empty;

        public CoopUiController(Dd2RadminCoopRuntime runtime)
        {
            CorePlugin = runtime;
        }

        public void RestoreMenuState(bool isOpen, int selectedTab)
        {
            _menuOpen = isOpen;
            bool devEnabled = CanAccessDeveloperMenu && (CorePlugin?.Settings?.DeveloperMode?.Value ?? false);
            _selectedTab = (selectedTab == 2 && !devEnabled) ? 1 : Mathf.Clamp(selectedTab, 0, devEnabled ? 2 : 1);
        }

        public void DisposeResources()
        {
            DestroyTex(ref _darkBgTex);
            DestroyTex(ref _hostRowTex);
            DestroyTex(ref _guestRowTex);
            DestroyTex(ref _hostBorderTex);
            DestroyTex(ref _guestBorderTex);
            DestroyTex(ref _avatarBgTex);
            DestroyTex(ref _spinnerTex);
        }

        private static void DestroyTex(ref Texture2D tex)
        {
            if (tex != null)
            {
                UnityEngine.Object.Destroy(tex);
                tex = null;
            }
        }

        private static Texture2D CreateSpinnerTexture(int size, Color color)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };
            float half = (size - 1) * 0.5f;
            float outerR = size * 0.44f;
            float innerR = size * 0.28f;
            var pixels = new Color[size * size];

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = x - half;
                    float dy = y - half;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    if (dist >= innerR - 1f && dist <= outerR + 1f)
                    {
                        float angle = Mathf.Atan2(dy, dx);
                        float norm = (angle + Mathf.PI) / (2f * Mathf.PI);
                        float arcAlpha = norm > 0.25f ? Mathf.Clamp01((norm - 0.25f) / 0.75f) : 0f;
                        float edgeAlpha = Mathf.Clamp01(Mathf.Min(dist - (innerR - 1f), (outerR + 1f) - dist));
                        pixels[y * size + x] = new Color(color.r, color.g, color.b, color.a * arcAlpha * edgeAlpha);
                    }
                    else
                    {
                        pixels[y * size + x] = Color.clear;
                    }
                }
            }

            tex.SetPixels(pixels);
            tex.Apply();
            return tex;
        }

        private static Texture2D CreateSolidTexture(Color color)
        {
            var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            tex.SetPixel(0, 0, color);
            tex.Apply();
            tex.hideFlags = HideFlags.HideAndDontSave;
            return tex;
        }

        public void InitializeFromSettings(PluginSettings settings)
        {
            _nameInput = settings.PlayerName.Value;
            _ipInput = settings.LastHostAddress.Value;
            _portInput = settings.GamePort.Value.ToString();
            _hudCollapsed = settings.HudCollapsed.Value;
            _hudPos = new Vector2(settings.HudPosX.Value, settings.HudPosY.Value);
            RefreshDetectedRadminIp();
        }

        public void PushToast(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            bool showAllLogs = CorePlugin?.Settings?.ShowLogToasts?.Value ?? false;
            if (!showAllLogs && !ShouldAlwaysShowToast(message)) return;

            _toasts.Add(new ToastItem
            {
                Text = message,
                ExpiresAt = Time.unscaledTime + 5.5f
            });
            while (_toasts.Count > 6)
            {
                _toasts.RemoveAt(0);
            }
        }

        private static bool ShouldAlwaysShowToast(string message)
        {
            if (string.IsNullOrEmpty(message)) return false;
            string m = message.ToLowerInvariant();

            // Errors, failures, version mismatch, disconnect / connection loss (EN & RU)
            if (m.Contains("ошибк")
                || m.Contains("не удалось")
                || m.Contains("недоступен")
                || m.Contains("конфликт версий")
                || m.Contains("отключил")
                || m.Contains("связь с хостом потеряна")
                || m.Contains("вышел из сессии")
                || m.Contains("таймаут")
                || m.Contains("error")
                || m.Contains("failed")
                || m.Contains("unavailable")
                || m.Contains("version mismatch")
                || m.Contains("incompatible")
                || m.Contains("disconnect")
                || m.Contains("connection to host lost")
                || m.Contains("left the session")
                || m.Contains("timeout"))
            {
                return true;
            }

            // Key gameplay statuses: Confession boss signature, AFK, wheel transfer, hero request, end-run confirmation (EN & RU)
            if (m.Contains("подпис")
                || m.Contains("afk")
                || m.Contains("руль")
                || m.Contains("рулём")
                || m.Contains("водител")
                || m.Contains("запрос на героя")
                || m.Contains("хочет взять героя")
                || m.Contains("попросил героя")
                || m.Contains("просит передать героя")
                || m.Contains("забрать надежду")
                || m.Contains("завершить поход")
                || m.Contains("sign")
                || m.Contains("wheel")
                || m.Contains("driver")
                || m.Contains("driving")
                || m.Contains("hero request")
                || m.Contains("requesting hero")
                || m.Contains("collect hope")
                || m.Contains("end the expedition")
                || m.Contains("end run"))
            {
                return true;
            }

            return false;
        }

        private void SetLanguage(ModLanguage lang)
        {
            if (ModLoc.Current == lang) return;
            ModLoc.Current = lang;
            if (CorePlugin?.Settings?.Language != null)
            {
                CorePlugin.Settings.Language.Value = ModLoc.ToConfigCode(lang);
            }
            _nextHudRefreshAt = 0f;
            RefreshDetectedRadminIp();
        }

        public void TickUi()
        {
            if (ReferenceEquals(CorePlugin, null)) return;

            try
            {
                if (!_loggedUpdate)
                {
                    _loggedUpdate = true;
                    CorePlugin.LogInfo(ModLoc.T(
                        "[UI] CoopUiController.TickUi() active.",
                        "[UI] CoopUiController.TickUi() активен."));
                }

                if (CoopInput.WasKeyPressedThisFrame(CorePlugin.Settings.MenuHotkey.Value))
                {
                    _menuOpen = !_menuOpen;
                    if (_menuOpen)
                    {
                        RefreshDetectedRadminIp();
                        CorePlugin.Discovery.SendGuestProbe();
                    }
                }

                if (CoopInput.WasKeyPressedThisFrame(CorePlugin.Settings.PassWheelHotkey.Value) && CorePlugin.Net.IsPartnerConnected)
                {
                    CorePlugin.RoadSync.RequestToggleDriver();
                }

                if (_menuOpen && _selectedTab == 0)
                {
                    _cachedDiscoveredRooms = CorePlugin.Discovery.GetActiveRooms();
                    if (Time.unscaledTime >= _nextIpRefresh)
                    {
                        _nextIpRefresh = Time.unscaledTime + 5f;
                        RefreshDetectedRadminIp();
                    }
                }

                if (_pendingToggleDraftHeroGuid != 0)
                {
                    uint toggleGuid = _pendingToggleDraftHeroGuid;
                    _pendingToggleDraftHeroGuid = 0;
                    if (_draftGuestGuids.Contains(toggleGuid))
                    {
                        _draftGuestGuids.Remove(toggleGuid);
                    }
                    else
                    {
                        _draftGuestGuids.Add(toggleGuid);
                    }
                    int count = _cachedPartyHeroes.Count;
                    int minGuest = count >= 2 ? 1 : 0;
                    int maxGuest = count >= 2 ? count - 1 : count;
                    if (_draftGuestGuids.Count >= minGuest && _draftGuestGuids.Count <= maxGuest)
                    {
                        if (CorePlugin.ApplyHostHeroAssignment(_draftGuestGuids))
                        {
                            SyncDraftFromOwnershipIfNeeded(force: true);
                        }
                    }
                }

                if (_menuOpen && _selectedTab == 1 && Time.unscaledTime >= _nextHeroListRefreshAt)
                {
                    _nextHeroListRefreshAt = Time.unscaledTime + 0.4f;
                    RefreshPartyHeroesCache();
                }

                if (!string.IsNullOrEmpty(_pendingDeleteSnapshotPath))
                {
                    string delPath = _pendingDeleteSnapshotPath;
                    _pendingDeleteSnapshotPath = null;
                    DevSaveSnapshotService.DeleteSnapshot(delPath, CorePlugin.Logger);
                    _nextDevSnapshotsRefresh = 0f;
                    PushToast(ModLoc.T("Saved snapshot deleted.", "Сохранённый снимок удалён."));
                }

                if (_menuOpen && _selectedTab == 2 && Time.unscaledTime >= _nextDevSnapshotsRefresh)
                {
                    _cachedDevSnapshots = DevSaveSnapshotService.ListSnapshots();
                    _nextDevSnapshotsRefresh = Time.unscaledTime + 1.5f;
                }

                for (int i = _toasts.Count - 1; i >= 0; i--)
                {
                    if (Time.unscaledTime >= _toasts[i].ExpiresAt)
                    {
                        _toasts.RemoveAt(i);
                    }
                }
            }
            catch (Exception ex)
            {
                CorePlugin.LogError(ModLoc.T($"[UI] Error in TickUi: {ex}", $"[UI] Ошибка в TickUi: {ex}"));
            }
        }

        private void RefreshDetectedRadminIp()
        {
            RadminLanDiscovery.GetLocalLanAddresses(out string radminIp);
            _detectedRadminIp = !string.IsNullOrEmpty(radminIp)
                ? radminIp
                : ModLoc.T("not found (launch Radmin VPN)", "не найден (запустите Radmin VPN)");
        }

        private void EnsureStyles()
        {
            if (_darkBgTex == null) _darkBgTex = CreateSolidTexture(new Color(0.06f, 0.06f, 0.08f, 0.84f));
            if (_hostRowTex == null) _hostRowTex = CreateSolidTexture(new Color(0.14f, 0.13f, 0.09f, 0.88f));
            if (_guestRowTex == null) _guestRowTex = CreateSolidTexture(new Color(0.08f, 0.15f, 0.22f, 0.90f));
            if (_hostBorderTex == null) _hostBorderTex = CreateSolidTexture(new Color(0.86f, 0.72f, 0.35f, 0.95f));
            if (_guestBorderTex == null) _guestBorderTex = CreateSolidTexture(new Color(0.43f, 0.78f, 0.97f, 0.95f));
            if (_avatarBgTex == null) _avatarBgTex = CreateSolidTexture(new Color(0.04f, 0.04f, 0.06f, 0.95f));
            if (_spinnerTex == null) _spinnerTex = CreateSpinnerTexture(32, new Color(0.95f, 0.82f, 0.45f, 1f));

            if (_hudBoxStyle != null)
            {
                _hudBoxStyle.normal.background = _darkBgTex;
                if (_windowStyle != null)
                {
                    _windowStyle.normal.background = _darkBgTex;
                    _windowStyle.onNormal.background = _darkBgTex;
                }
                if (_toastStyle != null) _toastStyle.normal.background = _darkBgTex;
                if (_heroRowHostStyle != null) _heroRowHostStyle.normal.background = _hostRowTex;
                if (_heroRowGuestStyle != null) _heroRowGuestStyle.normal.background = _guestRowTex;
                return;
            }

            _hudBoxStyle = new GUIStyle(GUI.skin.box)
            {
                alignment = TextAnchor.UpperLeft,
                fontSize = 14,
                richText = true,
                padding = new RectOffset(10, 10, 8, 8)
            };
            _hudBoxStyle.normal.background = _darkBgTex;
            _hudBoxStyle.normal.textColor = Color.white;

            _hudLabelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14,
                richText = true,
                wordWrap = true
            };
            _hudLabelStyle.normal.textColor = Color.white;

            _hudSmallLabelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                richText = true,
                wordWrap = false,
                clipping = TextClipping.Clip
            };
            _hudSmallLabelStyle.normal.textColor = Color.white;

            _windowStyle = new GUIStyle(GUI.skin.window)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold,
                padding = new RectOffset(12, 12, 26, 12)
            };
            _windowStyle.normal.background = _darkBgTex;
            _windowStyle.onNormal.background = _darkBgTex;
            _windowStyle.normal.textColor = new Color(0.98f, 0.86f, 0.52f);
            _windowStyle.onNormal.textColor = new Color(0.98f, 0.86f, 0.52f);

            _toastStyle = new GUIStyle(GUI.skin.box)
            {
                alignment = TextAnchor.MiddleLeft,
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                padding = new RectOffset(10, 10, 6, 6)
            };
            _toastStyle.normal.background = _darkBgTex;
            _toastStyle.normal.textColor = new Color(1f, 0.95f, 0.8f);

            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold
            };
            _headerStyle.normal.textColor = new Color(0.95f, 0.82f, 0.45f);

            _heroRowHostStyle = new GUIStyle(GUI.skin.box)
            {
                padding = new RectOffset(6, 8, 5, 5),
                margin = new RectOffset(0, 0, 3, 3)
            };
            _heroRowHostStyle.normal.background = _hostRowTex;

            _heroRowGuestStyle = new GUIStyle(GUI.skin.box)
            {
                padding = new RectOffset(6, 8, 5, 5),
                margin = new RectOffset(0, 0, 3, 3)
            };
            _heroRowGuestStyle.normal.background = _guestRowTex;

            _heroNameStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold,
                richText = true,
                wordWrap = false,
                clipping = TextClipping.Clip
            };
            _heroNameStyle.normal.textColor = Color.white;

            _heroSubStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                richText = true,
                wordWrap = false,
                clipping = TextClipping.Clip
            };
            _heroSubStyle.normal.textColor = new Color(0.85f, 0.85f, 0.88f);

            _heroMonogramStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = 15,
                fontStyle = FontStyle.Bold
            };
            _heroMonogramStyle.normal.textColor = new Color(0.95f, 0.86f, 0.62f);

            _syncLockTitleStyle = new GUIStyle(_headerStyle)
            {
                alignment = TextAnchor.MiddleLeft,
                fontSize = 15
            };
        }

        public void DrawOnGui()
        {
            if (ReferenceEquals(CorePlugin, null)) return;
            try
            {
                if (!_loggedGui)
                {
                    _loggedGui = true;
                    CorePlugin.LogInfo(ModLoc.T(
                        $"[UI] CoopUiController.DrawOnGui() active (screen {Screen.width}x{Screen.height}).",
                        $"[UI] CoopUiController.DrawOnGui() активен (экран {Screen.width}x{Screen.height})."));
                }

                EnsureStyles();

                bool prevGuiEnabled = GUI.enabled;
                if (CorePlugin.IsDelaySyncLockActive)
                {
                    GUI.enabled = false;
                }

                if (CorePlugin.Settings.ShowHudOverlay.Value)
                {
                    DrawHudCorner();
                    DrawToasts();
                }

                CorePlugin.CampaignSync.DrawBossSignatureOverlayOnGui();
                CorePlugin.InnSync.DrawCollectHopeDialogOnGui();

                GUI.enabled = prevGuiEnabled;
                DrawDelaySyncLockOverlayOnGui();
                CorePlugin.CursorOverlay.DrawOnGui();

                if (_menuOpen)
                {
                    float maxW = Mathf.Max(480f, Screen.width - 24f);
                    float maxH = Mathf.Max(360f, Screen.height - 24f);
                    _windowRect.width = Mathf.Min(600f, maxW);
                    _windowRect.height = Mathf.Min(540f, maxH);
                    _windowRect.x = Mathf.Clamp(_windowRect.x, 8f, Mathf.Max(8f, Screen.width - _windowRect.width - 8f));
                    _windowRect.y = Mathf.Clamp(_windowRect.y, 8f, Mathf.Max(8f, Screen.height - _windowRect.height - 8f));

                    _windowRect = GUILayout.Window(269520, _windowRect, DrawMainMenuWindow,
                        ModLoc.T(
                            $"DD2 Radmin Co-op v{Dd2RadminCoopRuntime.PluginVersion}  [{CorePlugin.Settings.MenuHotkey.Value} — hide]",
                            $"DD2 Radmin Co-op v{Dd2RadminCoopRuntime.PluginVersion}  [{CorePlugin.Settings.MenuHotkey.Value} — скрыть]"), _windowStyle);
                }
            }
            catch (Exception ex)
            {
                CorePlugin.LogError(ModLoc.T($"[UI] Error in DrawOnGui: {ex}", $"[UI] Ошибка в DrawOnGui: {ex}"));
            }
        }

        private void RefreshHudCacheIfNeeded()
        {
            var net = CorePlugin.Net;
            var rules = CorePlugin.Rules;
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            float now = Time.unscaledTime;
            bool myAfk = net.IsHost || net.Role == TransportRole.Offline ? rules.HostAfkDelegated : rules.GuestAfkDelegated;
            bool isDriver = rules.DriverPeerId == net.LocalPeerId;
            ModLanguage curLang = ModLoc.Current;

            bool stateChanged = net.Role != _hudCachedRole
                || net.IsPartnerConnected != _hudCachedConnected
                || mode != _hudCachedMode
                || myAfk != _hudCachedMyAfk
                || isDriver != _hudCachedIsDriver
                || curLang != _hudCachedLang;

            if (!stateChanged && now < _nextHudRefreshAt) return;

            _nextHudRefreshAt = now + 0.25f;
            _hudCachedRole = net.Role;
            _hudCachedConnected = net.IsPartnerConnected;
            _hudCachedMode = mode;
            _hudCachedMyAfk = myAfk;
            _hudCachedIsDriver = isDriver;
            _hudCachedLang = curLang;

            string roleText = net.Role switch
            {
                TransportRole.Hosting => net.IsPartnerConnected
                    ? ModLoc.T(
                        $"<color=#6ef78d>HOST</color> | with {net.PartnerName} ({net.PartnerPingMs} ms)",
                        $"<color=#6ef78d>ХОСТ</color> | с {net.PartnerName} ({net.PartnerPingMs} мс)")
                    : ModLoc.T(
                        "<color=#ffd166>HOST: waiting for partner in Radmin...</color>",
                        "<color=#ffd166>ХОСТ: ожидание друга в Radmin...</color>"),
                TransportRole.Connecting => ModLoc.T(
                    "<color=#ffd166>GUEST: connecting...</color>",
                    "<color=#ffd166>ГОСТЬ: подключение...</color>"),
                TransportRole.ConnectedGuest => ModLoc.T(
                    $"<color=#6ec6f7>GUEST</color> | at {net.PartnerName} ({net.PartnerPingMs} ms)",
                    $"<color=#6ec6f7>ГОСТЬ</color> | у {net.PartnerName} ({net.PartnerPingMs} мс)"),
                _ => ModLoc.T(
                    $"<color=#bbbbbb>Offline</color> ({CorePlugin.Settings.MenuHotkey.Value} — co-op menu)",
                    $"<color=#bbbbbb>Оффлайн</color> ({CorePlugin.Settings.MenuHotkey.Value} — кооп-меню)")
            };
            _hudLineTitle = $"<color=#888888>⋮⋮</color> <b>DD2 Co-op</b> — {roleText}";

            string transferStatus = CorePlugin.Checkpoints.LastTransferStatus;
            _hudLineStatus = (!string.IsNullOrEmpty(transferStatus) && net.Role != TransportRole.Offline)
                ? ModLoc.T($"Status: {transferStatus}", $"Статус: {transferStatus}")
                : string.Empty;

            _hudLineMode = string.Empty;
            _hudLineContext = string.Empty;
            _hudLinePartnerReady = string.Empty;
            _hudGuestReadyBtnLabel = string.Empty;
            _hudShowAfkLine = false;
            _hudShowQuickControls = false;
            _hudAfkBtnLabel = string.Empty;

            if (!net.IsPartnerConnected) return;

            string modeBadge = "<color=#6ef78d>Co-op v2</color>";
            _hudLineMode = ModLoc.T(
                $"Mode: {modeBadge}  |  Esc pause: <color=#aaaaaa>off</color>",
                $"Режим: {modeBadge}  |  Пауза Esc: <color=#aaaaaa>выкл</color>");

            if (mode == GameModeType.HERO_SELECT)
            {
                _hudLineContext = ModLoc.T(
                    "Crossroads: 2+2 hero assignment (in F8 menu)",
                    "Перекрёсток: выбор героев 2+2 (в меню F8)");
            }
            else if (mode == GameModeType.DRIVING)
            {
                string driverName = isDriver
                    ? ModLoc.T("You are driving", "Вы за рулём")
                    : ModLoc.T($"Driver: {net.PartnerName}", $"Рулит: {net.PartnerName}");
                _hudLineContext = ModLoc.T($"Stagecoach: <b>{driverName}</b>", $"Дилижанс: <b>{driverName}</b>");
            }
            else if (mode == GameModeType.COMBAT || mode == GameModeType.HERO_STORY_INTRO)
            {
                string turnOwner = CorePlugin.CombatSync.GetCurrentTurnOwnerLabel();
                if (!string.IsNullOrEmpty(turnOwner))
                {
                    _hudLineContext = ModLoc.T($"Combat: <b>{turnOwner}</b>", $"Бой: <b>{turnOwner}</b>");
                }
            }

            _hudShowAfkLine = myAfk;
            _hudShowQuickControls = true;
            _hudAfkBtnLabel = myAfk
                ? ModLoc.T("✓ AFK: ON (reclaim)", "✓ AFK: ВКЛ (вернуть)")
                : ModLoc.T("AFK: pass turn", "AFK: отдать ход");
        }

        private void DrawHudCorner()
        {
            var ev = Event.current;
            bool isRepaint = ev == null || ev.type == EventType.Repaint;
            bool isMouse = ev != null && (ev.type == EventType.MouseDown || ev.type == EventType.MouseUp || ev.type == EventType.MouseDrag);

            // Fixed-Rect HUD: skip Layout/Key/Move passes completely when no mouse interaction or repaint!
            if (!isRepaint && !isMouse) return;

            RefreshHudCacheIfNeeded();

            const float w = 344f;
            const float padX = 10f;
            const float padY = 8f;
            const float rowH = 21f;
            const float btnH = 24f;
            const float gap = 3f;
            const float collapseBtnW = 22f;
            const float collapseBtnH = 20f;

            float contentW = w - padX * 2f;
            float totalH = padY * 2f + rowH; // Title row
            if (!_hudCollapsed)
            {
                if (!string.IsNullOrEmpty(_hudLineStatus)) totalH += rowH + gap;
                if (!string.IsNullOrEmpty(_hudLineMode)) totalH += rowH + gap;
                if (!string.IsNullOrEmpty(_hudLineContext)) totalH += rowH + gap;
                if (!string.IsNullOrEmpty(_hudLinePartnerReady)) totalH += rowH + gap;
                if (!string.IsNullOrEmpty(_hudGuestReadyBtnLabel)) totalH += btnH + gap;
                if (_hudShowAfkLine) totalH += rowH + gap;
                if (_hudShowQuickControls) totalH += btnH + gap;
            }

            if (_hudPos.x < 0f)
            {
                _hudPos.x = Screen.width - w - 14f;
                _hudPos.y = 12f;
            }

            _hudPos.x = Mathf.Clamp(_hudPos.x, 4f, Mathf.Max(4f, Screen.width - w - 4f));
            _hudPos.y = Mathf.Clamp(_hudPos.y, 4f, Mathf.Max(4f, Screen.height - totalH - 4f));

            float x = _hudPos.x;
            float y = _hudPos.y;
            float curX = x + padX;
            float curY = y + padY;

            Rect collapseRect = new Rect(x + w - padX - collapseBtnW, curY - 1f, collapseBtnW, collapseBtnH);
            Rect dragRect = new Rect(x, y, w - padX - collapseBtnW - 4f, padY * 2f + rowH);

            if (ev != null)
            {
                if (ev.type == EventType.MouseDown && ev.button == 0 && dragRect.Contains(ev.mousePosition))
                {
                    _hudDragging = true;
                    _hudDragOffset = ev.mousePosition - _hudPos;
                    ev.Use();
                }
                else if (ev.type == EventType.MouseDrag && _hudDragging)
                {
                    _hudPos = ev.mousePosition - _hudDragOffset;
                    _hudPos.x = Mathf.Clamp(_hudPos.x, 4f, Mathf.Max(4f, Screen.width - w - 4f));
                    _hudPos.y = Mathf.Clamp(_hudPos.y, 4f, Mathf.Max(4f, Screen.height - totalH - 4f));
                    x = _hudPos.x;
                    y = _hudPos.y;
                    curX = x + padX;
                    curY = y + padY;
                    collapseRect = new Rect(x + w - padX - collapseBtnW, curY - 1f, collapseBtnW, collapseBtnH);
                    ev.Use();
                }
                else if (ev.type == EventType.MouseUp && _hudDragging)
                {
                    _hudDragging = false;
                    CorePlugin.Settings.HudPosX.Value = _hudPos.x;
                    CorePlugin.Settings.HudPosY.Value = _hudPos.y;
                    ev.Use();
                }
            }

            if (isRepaint)
            {
                GUI.Box(new Rect(x, y, w, totalH), GUIContent.none, _hudBoxStyle);
            }

            if (isRepaint)
            {
                GUI.Label(new Rect(curX, curY, contentW - collapseBtnW - 4f, rowH), _hudLineTitle, _hudSmallLabelStyle);
            }

            if (GUI.Button(collapseRect, _hudCollapsed ? "+" : "−"))
            {
                _hudCollapsed = !_hudCollapsed;
                CorePlugin.Settings.HudCollapsed.Value = _hudCollapsed;
                return;
            }

            if (_hudCollapsed) return;

            curY += rowH + gap;

            if (!string.IsNullOrEmpty(_hudLineStatus))
            {
                if (isRepaint) GUI.Label(new Rect(curX, curY, contentW, rowH), _hudLineStatus, _hudSmallLabelStyle);
                curY += rowH + gap;
            }

            if (!string.IsNullOrEmpty(_hudLineMode))
            {
                if (isRepaint) GUI.Label(new Rect(curX, curY, contentW, rowH), _hudLineMode, _hudSmallLabelStyle);
                curY += rowH + gap;
            }

            if (!string.IsNullOrEmpty(_hudLineContext))
            {
                if (isRepaint) GUI.Label(new Rect(curX, curY, contentW, rowH), _hudLineContext, _hudSmallLabelStyle);
                curY += rowH + gap;
            }

            if (_hudShowAfkLine)
            {
                if (isRepaint)
                {
                    GUI.Label(new Rect(curX, curY, contentW, rowH), ModLoc.T(
                        "<color=#ffd166>AFK active: partner can play your heroes</color>",
                        "<color=#ffd166>Режим AFK активен: напарник может ходить за вас</color>"), _hudSmallLabelStyle);
                }
                curY += rowH + gap;
            }

            if (_hudShowQuickControls)
            {
                float halfW = (contentW - 6f) * 0.5f;
                if (GUI.Button(new Rect(curX, curY, halfW, btnH), ModLoc.T("⇄ Wheel (F7)", "⇄ Руль (F7)")))
                {
                    CorePlugin.RoadSync.RequestToggleDriver();
                    _nextHudRefreshAt = 0f;
                }

                Color prevBg = GUI.backgroundColor;
                if (_hudShowAfkLine)
                {
                    GUI.backgroundColor = new Color(1f, 0.82f, 0.35f, 1f);
                }
                if (GUI.Button(new Rect(curX + halfW + 6f, curY, halfW, btnH), _hudAfkBtnLabel))
                {
                    CorePlugin.ToggleLocalAfkDelegation();
                    _nextHudRefreshAt = 0f;
                }
                GUI.backgroundColor = prevBg;
            }
        }

        private void DrawDelaySyncLockOverlayOnGui()
        {
            if (!CorePlugin.IsDelaySyncLockActive
                || !CorePlugin.Net.IsPartnerConnected
                || !CorePlugin.Settings.LockInputOnDelayOrDesync.Value)
            {
                return;
            }

            const float padX = 14f;
            const float spinnerSize = 22f;
            const float gap = 10f;
            const float textW = 230f;
            const float btnW = 96f;
            const float btnH = 26f;
            const float h = 44f;
            float w = padX + spinnerSize + gap + textW + gap + btnW + padX;
            Rect box = new Rect((Screen.width - w) * 0.5f, Screen.height - h - 22f, w, h);
            GUI.Box(box, GUIContent.none, _hudBoxStyle);

            float spinX = box.x + padX;
            float spinY = box.y + (h - spinnerSize) * 0.5f;
            if (_spinnerTex != null)
            {
                Rect spinRect = new Rect(spinX, spinY, spinnerSize, spinnerSize);
                Matrix4x4 prevMatrix = GUI.matrix;
                float angle = (Time.unscaledTime * 300f) % 360f;
                GUIUtility.RotateAroundPivot(angle, spinRect.center);
                GUI.DrawTexture(spinRect, _spinnerTex);
                GUI.matrix = prevMatrix;
            }

            float textX = spinX + spinnerSize + gap;
            GUI.Label(new Rect(textX, box.y + (h - 24f) * 0.5f, textW, 24f),
                ModLoc.T("Syncing with partner", "Синхронизация с напарником"), _syncLockTitleStyle);

            float btnX = textX + textW + gap;
            Rect cancelBtn = new Rect(btnX, box.y + (h - btnH) * 0.5f, btnW, btnH);
            if (GUI.Button(cancelBtn, ModLoc.T("Cancel", "Отменить")))
            {
                CorePlugin.CancelDelaySyncLock();
                return;
            }

            // Swallow all game mouse/keyboard input while sync lock is active (F8 window is drawn afterwards)
            var ev = Event.current;
            if (ev != null)
            {
                bool isInput = ev.type == EventType.MouseDown
                    || ev.type == EventType.MouseUp
                    || ev.type == EventType.MouseDrag
                    || ev.type == EventType.ScrollWheel
                    || ev.type == EventType.KeyDown
                    || ev.type == EventType.KeyUp;

                bool isMenuOpenAndInside = _menuOpen && _windowRect.Contains(ev.mousePosition);
                if (isInput && !isMenuOpenAndInside)
                {
                    ev.Use();
                }
            }
        }

        private void DrawToasts()
        {
            if (_toasts.Count == 0) return;
            if (Event.current != null && Event.current.type != EventType.Repaint) return;
            float w = 390f;
            float x = Screen.width - w - 14f;
            float y = Screen.height - (_toasts.Count * 36f) - 18f;

            for (int i = 0; i < _toasts.Count; i++)
            {
                GUI.Box(new Rect(x, y + i * 34f, w, 30f), _toasts[i].Text, _toastStyle);
            }
        }

        private void DrawMainMenuWindow(int windowId)
        {
            bool devEnabled = CanAccessDeveloperMenu && CorePlugin.Settings.DeveloperMode.Value;
            if (!devEnabled && _selectedTab == 2)
            {
                _selectedTab = 1;
            }

            GUILayout.BeginHorizontal();
            if (GUILayout.Toggle(_selectedTab == 0, ModLoc.T("1. Connection (Radmin)", "1. Подключение (Radmin VPN)"), "Button")) _selectedTab = 0;
            if (GUILayout.Toggle(_selectedTab == 1, ModLoc.T("2. Heroes, Rules & Sync", "2. Герои, Правила и Синхр."), "Button"))
            {
                if (_selectedTab != 1)
                {
                    _selectedTab = 1;
                    _nextHeroListRefreshAt = 0f;
                }
            }
            if (devEnabled && GUILayout.Toggle(_selectedTab == 2, ModLoc.T("3. Developer", "3. Разработчик"), "Button")) _selectedTab = 2;

            GUILayout.Space(6f);
            bool isRu = ModLoc.IsRussian;
            if (GUILayout.Toggle(!isRu, "EN", "Button", GUILayout.Width(34f)) && isRu)
            {
                SetLanguage(ModLanguage.En);
            }
            if (GUILayout.Toggle(isRu, "RU", "Button", GUILayout.Width(34f)) && !isRu)
            {
                SetLanguage(ModLanguage.Ru);
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);

            if (_selectedTab == 0)
            {
                DrawConnectionTab();
            }
            else if (_selectedTab == 1)
            {
                DrawRulesAndControlsTab();
            }
            else if (devEnabled)
            {
                DrawDeveloperTab();
            }

            GUI.DragWindow(new Rect(0f, 0f, 10000f, 26f));
        }

        private void DrawConnectionTab()
        {
            var net = CorePlugin.Net;
            _connTabScroll = GUILayout.BeginScrollView(_connTabScroll);

            GUILayout.Label(ModLoc.T("Your profile & Radmin VPN address", "Ваш профиль и адрес в Radmin VPN"), _headerStyle);
            GUILayout.Label(ModLoc.T(
                $"Detected Radmin VPN IP (26.x.x.x): {_detectedRadminIp}",
                $"Обнаруженный IP Radmin VPN (26.x.x.x): {_detectedRadminIp}"));

            GUILayout.BeginHorizontal();
            GUILayout.Label(ModLoc.T("Your name:", "Ваше имя:"), GUILayout.Width(110f));
            string newName = GUILayout.TextField(_nameInput, 24);
            if (newName != _nameInput)
            {
                _nameInput = newName;
                CorePlugin.Settings.PlayerName.Value = _nameInput;
                net.LocalPlayerName = _nameInput;
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label(ModLoc.T("UDP port:", "UDP-порт:"), GUILayout.Width(110f));
            _portInput = GUILayout.TextField(_portInput, 6, GUILayout.Width(80f));
            int.TryParse(_portInput, out int parsedPort);
            if (parsedPort <= 0 || parsedPort > 65535) parsedPort = ProtocolConstants.DefaultGamePort;
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);

            if (net.Role == TransportRole.Offline)
            {
                if (GUILayout.Button(ModLoc.T("★ CREATE ROOM (HOST)", "★ СОЗДАТЬ КОМНАТУ (ХОСТ)"), GUILayout.Height(34f)))
                {
                    CorePlugin.StartHostingSession(parsedPort);
                }

                GUILayout.Space(10f);
                GUILayout.BeginHorizontal();
                GUILayout.Label(ModLoc.T("Discovered rooms in Radmin VPN:", "Найденные комнаты в сети Radmin VPN:"), _headerStyle);
                if (GUILayout.Button(ModLoc.T("Search", "Искать"), GUILayout.Width(80f)))
                {
                    CorePlugin.Discovery.SendGuestProbe();
                }
                GUILayout.EndHorizontal();

                var rooms = _cachedDiscoveredRooms;
                if (rooms == null || rooms.Count == 0)
                {
                    GUILayout.Label(ModLoc.T(
                        "No rooms found yet — make sure both players are in the same Radmin VPN network, or enter the Host IP below.",
                        "Пока комнат не видно — убедитесь, что оба в одной сети Radmin VPN, либо введите IP Хоста ниже."));
                }
                else
                {
                    foreach (var room in rooms)
                    {
                        GUILayout.BeginHorizontal("box");
                        string tag = room.IsRadminSubnet ? "[Radmin]" : "[LAN]";
                        GUILayout.Label($"{tag} {room.HostName} ({room.HostAddress}:{room.GamePort}) — {room.StageLabel}");
                        if (GUILayout.Button(ModLoc.T("Join", "Войти"), GUILayout.Width(75f)))
                        {
                            _ipInput = room.HostAddress;
                            CorePlugin.JoinHostSession(room.HostAddress, room.GamePort);
                        }
                        GUILayout.EndHorizontal();
                    }
                }

                GUILayout.Space(10f);
                GUILayout.Label(ModLoc.T("Manual connect via Radmin VPN Host IP:", "Ручное подключение по IP Хоста из Radmin VPN:"), _headerStyle);
                GUILayout.BeginHorizontal();
                _ipInput = GUILayout.TextField(_ipInput, 40);
                if (GUILayout.Button(ModLoc.T("Connect by IP", "Подключиться по IP"), GUILayout.Width(165f)))
                {
                    CorePlugin.JoinHostSession(_ipInput, parsedPort);
                }
                GUILayout.EndHorizontal();
            }
            else
            {
                GUILayout.BeginVertical("box");
                GUILayout.Label(ModLoc.T(
                    $"Current role: {(net.IsHost ? "HOST" : "GUEST")}",
                    $"Текущая роль: {(net.IsHost ? "ХОСТ" : "ГОСТЬ")}"));
                GUILayout.Label(net.IsPartnerConnected
                    ? ModLoc.T(
                        $"Partner connected: {net.PartnerName} (ping: {net.PartnerPingMs} ms, version: {net.PartnerGameVersion})",
                        $"Напарник подключён: {net.PartnerName} (пинг: {net.PartnerPingMs} мс, версия: {net.PartnerGameVersion})")
                    : ModLoc.T(
                        "Waiting for second player to connect...",
                        "Ожидание подключения второго игрока..."));

                if (SaveSandboxPatch.IsSandboxActive)
                {
                    GUILayout.Label(ModLoc.T(
                        "Guest save sandbox: ACTIVE (personal saves isolated)",
                        "Песочница сохранений Гостя: АКТИВНА (личные сейвы изолированы)"));
                }

                if (GUILayout.Button(ModLoc.T("Disconnect from session", "Отключиться от сессии"), GUILayout.Height(30f)))
                {
                    CorePlugin.LeaveSession();
                }
                GUILayout.EndVertical();
            }

            GUILayout.EndScrollView();
        }

        private void RefreshPartyHeroesCache()
        {
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            if (!CorePlugin.Net.IsGuest && ProfileCheckpointCoordinator.IsInPlayableCampaignMode(mode))
            {
                CorePlugin.ReconcileOwnershipWithActiveParty(forceBroadcast: false);
            }

            _cachedPartyHeroes = CorePlugin.PortraitCache.CollectCurrentPartyHeroes(mode);
            SyncDraftFromOwnershipIfNeeded();
        }

        private void SyncDraftFromOwnershipIfNeeded(bool force = false)
        {
            string sig = BuildPartySignature(_cachedPartyHeroes);
            int rev = CorePlugin.Ownership.Revision;
            if (!force && rev == _draftSyncedOwnershipRevision && sig == _draftPartySignature)
            {
                return;
            }

            _draftSyncedOwnershipRevision = rev;
            _draftPartySignature = sig;
            _draftGuestGuids.Clear();
            for (int i = 0; i < _cachedPartyHeroes.Count; i++)
            {
                uint guid = _cachedPartyHeroes[i].ActorGuid;
                if (CorePlugin.Ownership.GetOwnerOrDefault(guid, SessionRules.HostPeerId) == SessionRules.GuestPeerId)
                {
                    _draftGuestGuids.Add(guid);
                }
            }
        }

        private static string BuildPartySignature(List<PartyHeroInfo> heroes)
        {
            if (heroes == null || heroes.Count == 0) return string.Empty;
            var guids = new uint[heroes.Count];
            for (int i = 0; i < heroes.Count; i++) guids[i] = heroes[i].ActorGuid;
            Array.Sort(guids);
            return string.Join(",", guids);
        }

        private static string BuildHeroMonogram(PartyHeroInfo hero)
        {
            string src = !string.IsNullOrWhiteSpace(hero.ClassName) ? hero.ClassName : hero.HeroName;
            if (string.IsNullOrWhiteSpace(src)) return "?";
            string[] words = src.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length >= 2)
            {
                return (char.ToUpperInvariant(words[0][0]).ToString() + char.ToUpperInvariant(words[1][0]));
            }
            string w = words[0];
            return w.Length >= 2
                ? (char.ToUpperInvariant(w[0]).ToString() + char.ToUpperInvariant(w[1]))
                : char.ToUpperInvariant(w[0]).ToString();
        }

        private void DrawHeroAssignmentSection(bool canEditRules)
        {
            var net = CorePlugin.Net;
            int partyCount = _cachedPartyHeroes.Count;

            GUILayout.BeginHorizontal();
            GUILayout.Label(canEditRules
                ? ModLoc.T("Party heroes (select 2 heroes for Guest)", "Герои отряда (выберите 2 героев для Гостя)")
                : ModLoc.T("Party heroes (assigned by Host)", "Герои отряда (распределение задаёт Хост)"), _headerStyle);

            if (canEditRules && partyCount >= 2)
            {
                if (GUILayout.Button(ModLoc.T("⇄ Swap Pairs", "⇄ Поменять пары"), GUILayout.Width(135f), GUILayout.Height(22f)))
                {
                    CorePlugin.SwapHostAndGuestHeroes();
                    SyncDraftFromOwnershipIfNeeded(force: true);
                }
            }
            GUILayout.EndHorizontal();

            if (partyCount == 0)
            {
                GUILayout.BeginVertical("box");
                GUILayout.Label(ModLoc.T(
                    "No party formed yet. Assemble heroes at the Crossroads or load a run to see portraits and assign heroes here.",
                    "Отряд пока не сформирован. Соберите героев на Перекрёстке или загрузите поход — здесь появится список персонажей с портретами."));
                GUILayout.EndVertical();
                return;
            }

            HeroOwnershipRegistry.GetAllowedGuestCountRange(partyCount, out int minGuest, out int maxGuest);
            int draftGuestCount = _draftGuestGuids.Count;
            bool isDraftValid = draftGuestCount >= minGuest && draftGuestCount <= maxGuest;

            string guestLabel = net.IsHost && net.IsPartnerConnected
                ? ModLoc.T($"Guest ({net.PartnerName})", $"Гость ({net.PartnerName})")
                : (net.IsGuest ? ModLoc.T("You (Guest)", "Вы (Гость)") : ModLoc.T("Guest", "Гость"));
            string hostLabel = net.IsGuest && net.IsPartnerConnected
                ? ModLoc.T($"Host ({net.PartnerName})", $"Хост ({net.PartnerName})")
                : ModLoc.T("Host (You)", "Хост (Вы)");

            for (int i = 0; i < partyCount; i++)
            {
                PartyHeroInfo hero = _cachedPartyHeroes[i];
                bool activeIsGuest = CorePlugin.Ownership.GetOwnerOrDefault(hero.ActorGuid, SessionRules.HostPeerId) == SessionRules.GuestPeerId;
                bool shownAsGuest = canEditRules ? _draftGuestGuids.Contains(hero.ActorGuid) : activeIsGuest;

                GUILayout.BeginHorizontal(shownAsGuest ? _heroRowGuestStyle : _heroRowHostStyle, GUILayout.Height(52f));

                // Portrait box (44x44 with colored owner border)
                Rect avatarOuter = GUILayoutUtility.GetRect(44f, 44f, GUILayout.Width(44f), GUILayout.Height(44f));
                if (Event.current.type == EventType.Repaint)
                {
                    GUI.DrawTexture(avatarOuter, shownAsGuest ? _guestBorderTex : _hostBorderTex);
                    Rect avatarInner = new Rect(avatarOuter.x + 2f, avatarOuter.y + 2f, avatarOuter.width - 4f, avatarOuter.height - 4f);
                    GUI.DrawTexture(avatarInner, _avatarBgTex);

                    Sprite portrait = CorePlugin.PortraitCache.GetPortraitSprite(hero.ActorDataId, hero.ModeId);
                    if (!HeroPortraitCache.DrawSpriteInRect(avatarInner, portrait))
                    {
                        GUI.Label(avatarInner, BuildHeroMonogram(hero), _heroMonogramStyle);
                    }
                }

                GUILayout.Space(8f);

                // Name, class, rank and owner line
                GUILayout.BeginVertical(GUILayout.ExpandWidth(true));
                string title = hero.DisplayLabel;
                string rankTag = ModLoc.T($"<color=#999999>[Rank {hero.SlotIndex + 1}]</color>", $"<color=#999999>[Поз. {hero.SlotIndex + 1}]</color>");
                GUILayout.Label($"{rankTag} {title}", _heroNameStyle);

                string ownerLine = shownAsGuest
                    ? ModLoc.T($"<color=#6ec6f7>Controlled by: {guestLabel}</color>", $"<color=#6ec6f7>Управляет: {guestLabel}</color>")
                    : ModLoc.T($"<color=#e8c468>Controlled by: {hostLabel}</color>", $"<color=#e8c468>Управляет: {hostLabel}</color>");
                if (canEditRules && shownAsGuest != activeIsGuest)
                {
                    ownerLine += ModLoc.T("  <color=#ffd166>(draft)</color>", "  <color=#ffd166>(черновик)</color>");
                }
                GUILayout.Label(ownerLine, _heroSubStyle);
                GUILayout.EndVertical();

                // Right-side action button
                GUILayout.BeginVertical(GUILayout.Width(148f));
                GUILayout.FlexibleSpace();
                if (canEditRules)
                {
                    Color prevBg = GUI.backgroundColor;
                    GUI.backgroundColor = shownAsGuest
                        ? new Color(0.45f, 0.80f, 1.0f, 1f)
                        : new Color(0.95f, 0.82f, 0.48f, 1f);
                    string btnText = shownAsGuest
                        ? ModLoc.T("✓ Guest Hero", "✓ Играет Гость")
                        : ModLoc.T("Host Hero", "Играет Хост");
                    if (GUILayout.Button(btnText, GUILayout.Width(144f), GUILayout.Height(30f)))
                    {
                        _pendingToggleDraftHeroGuid = hero.ActorGuid;
                    }
                    GUI.backgroundColor = prevBg;
                }
                else if (!activeIsGuest && net.IsPartnerConnected)
                {
                    if (GUILayout.Button(ModLoc.T("Request Hero", "Попросить героя"), GUILayout.Width(144f), GUILayout.Height(28f)))
                    {
                        CorePlugin.RequestHeroFromHost(hero);
                    }
                }
                else
                {
                    GUILayout.Label(ModLoc.T("<color=#6ec6f7><b>★ Your Hero</b></color>", "<color=#6ec6f7><b>★ Ваш герой</b></color>"), _heroSubStyle, GUILayout.Width(144f));
                }
                GUILayout.FlexibleSpace();
                GUILayout.EndVertical();

                GUILayout.EndHorizontal();
            }

            // Status / strict 2+2 hint bar
            if (canEditRules)
            {
                GUILayout.BeginHorizontal();
                if (isDraftValid)
                {
                    string rangeHint = minGuest == maxGuest
                        ? ModLoc.T(
                            $"<color=#6ef78d>✓ Active: Host ({partyCount - draftGuestCount}) + Guest ({draftGuestCount}). Binding stays intact across rank swaps.</color>",
                            $"<color=#6ef78d>✓ Активно: Хост ({partyCount - draftGuestCount}) + Гость ({draftGuestCount}). Привязка сохраняется при перестановке в строю.</color>")
                        : ModLoc.T(
                            $"<color=#6ef78d>✓ Active: Host ({partyCount - draftGuestCount}) + Guest ({draftGuestCount}).</color>",
                            $"<color=#6ef78d>✓ Активно: Хост ({partyCount - draftGuestCount}) + Гость ({draftGuestCount}).</color>");
                    GUILayout.Label(rangeHint, _heroSubStyle);
                }
                else
                {
                    string warnText = draftGuestCount < minGuest
                        ? ModLoc.T(
                            $"<color=#ffd166>Select {minGuest - draftGuestCount} more hero for Guest (need {minGuest}, selected {draftGuestCount})</color>",
                            $"<color=#ffd166>Выберите ещё {minGuest - draftGuestCount} героя для Гостя (нужно ровно {minGuest}, выбрано {draftGuestCount})</color>")
                        : ModLoc.T(
                            $"<color=#ffd166>Deselect {draftGuestCount - maxGuest} hero (need {maxGuest}, selected {draftGuestCount})</color>",
                            $"<color=#ffd166>Снимите выбор с {draftGuestCount - maxGuest} героя (нужно ровно {maxGuest}, выбрано {draftGuestCount})</color>");
                    GUILayout.Label(warnText, _heroSubStyle);
                    if (GUILayout.Button(ModLoc.T("Cancel", "Отмена"), GUILayout.Width(74f), GUILayout.Height(20f)))
                    {
                        SyncDraftFromOwnershipIfNeeded(force: true);
                    }
                }
                GUILayout.EndHorizontal();
            }
        }

        private void DrawRulesAndControlsTab()
        {
            var net = CorePlugin.Net;
            var rules = CorePlugin.Rules;
            bool canEditRules = !net.IsGuest; // Offline or Host can configure rules
            _rulesTabScroll = GUILayout.BeginScrollView(_rulesTabScroll);

            GUILayout.Label(ModLoc.T("Sync & Reload", "Синхронизация и перезагрузка"), _headerStyle);
            GUILayout.BeginVertical("box");
            GUI.enabled = net.IsPartnerConnected;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(ModLoc.T("⟳ Sync", "⟳ Синхронизация"), GUILayout.Height(30f)))
            {
                CorePlugin.TriggerForceSync(fullCheckpoint: false);
                _nextHudRefreshAt = 0f;
            }
            if (GUILayout.Button(ModLoc.T("⟳ Reload", "⟳ Перезагрузка"), GUILayout.Height(30f)))
            {
                CorePlugin.TriggerForceSync(fullCheckpoint: true);
                _nextHudRefreshAt = 0f;
            }
            GUILayout.EndHorizontal();
            GUI.enabled = true;

            GUILayout.Label(ModLoc.T(
                "  • <b>Sync</b> — soft state reconciliation without reloading the scene: releases stuck combat barriers, aligns stagecoach, party order, gear, active screen, story, or loot. Use for minor desyncs or coach drift.",
                "  • <b>Синхронизация</b> — мягкая сверка без перезагрузки сцены: снимает зависшие барьеры вкладок и боя, подравнивает дилижанс, порядок отряда, снаряжение, открытый экран, событие или лут. Используйте при мелком рассинхроне, подвисании ожидания или расхождении позиции повозки."), _hudLabelStyle);
            GUILayout.Label(ModLoc.T(
                "  • <b>Reload</b> — sends a fresh Host save checkpoint to the Guest with a full scene reload and resets queues/barriers. Use if soft sync did not help, items/buttons are missing, or state diverged heavily.",
                "  • <b>Перезагрузка</b> — полная отправка свежего сохранения Хоста Гостю с перезагрузкой сцены и сбросом очередей/барьеров. Используйте, если мягкая синхронизация не помогла, пропали предметы/кнопки или состояние сильно разошлось."), _hudLabelStyle);
            bool lockOnDelay = GUILayout.Toggle(CorePlugin.Settings.LockInputOnDelayOrDesync.Value,
                ModLoc.T(
                    " Lock input on high latency or desync ('Syncing with partner')",
                    " Блокировать ввод при задержке или рассинхроне («Синхронизация с компаньоном»)"));
            if (lockOnDelay != CorePlugin.Settings.LockInputOnDelayOrDesync.Value)
            {
                CorePlugin.Settings.LockInputOnDelayOrDesync.Value = lockOnDelay;
                if (!lockOnDelay)
                {
                    CorePlugin.ClearDelaySyncLockLocalAndNotify();
                }
            }
            if (!net.IsPartnerConnected)
            {
                GUILayout.Label(ModLoc.T(
                    "<color=#aaaaaa>Buttons become available once your partner connects.</color>",
                    "<color=#aaaaaa>Кнопки станут доступны после подключения напарника.</color>"), _hudLabelStyle);
            }
            GUILayout.EndVertical();

            GUILayout.Space(10f);
            DrawHeroAssignmentSection(canEditRules);

            GUILayout.Space(10f);
            GUILayout.Label(ModLoc.T("Session Rules (v2 architecture — enforced)", "Правила сессии (архитектура v2 — закреплены)"), _headerStyle);
            GUILayout.Label(ModLoc.T(
                "  • Tabs and windows are always asynchronous (each player browses freely).",
                "  • Вкладки и окна всегда асинхронны (каждый смотрит своё)."));
            GUILayout.Label(ModLoc.T(
                "  • Currencies, mastery points, purchases, intersections, and global transitions are open to both ('first wins').",
                "  • Валюты, очки мастерства, покупки, развилки и глобальные переходы доступны обоим («первый успел»)."));
            GUILayout.Label(ModLoc.T(
                "  • Combat is strictly 2+2 (+AFK delegation), selected skill preview is visible to both. Shrines are played by the hero's owner.",
                "  • В бою строго 2+2 (+AFK-делегация), выбранный навык виден обоим. В Святилище играет владелец героя."));
            GUILayout.Label(ModLoc.T(
                "  • Hero gear can only be changed by its owner; party order and stagecoach are shared.",
                "  • Снаряжение персонажа меняет только его владелец; перестановка отряда и дилижанс — общие."));

            GUILayout.Space(8f);
            GUILayout.Label(ModLoc.T("Local UI Settings (your screen only)", "Локальные настройки интерфейса (только для вашего экрана)"), _headerStyle);

            GUILayout.BeginHorizontal();
            GUILayout.Label(ModLoc.T("Language / Язык:", "Язык / Language:"), GUILayout.Width(135f));
            bool langIsRu = ModLoc.IsRussian;
            if (GUILayout.Toggle(!langIsRu, "English", "Button", GUILayout.Width(90f)) && langIsRu)
            {
                SetLanguage(ModLanguage.En);
            }
            if (GUILayout.Toggle(langIsRu, "Русский", "Button", GUILayout.Width(90f)) && !langIsRu)
            {
                SetLanguage(ModLanguage.Ru);
            }
            GUILayout.EndHorizontal();

            bool showCursor = GUILayout.Toggle(CorePlugin.Settings.ShowPartnerCursor.Value,
                ModLoc.T(
                    " Show partner cursor and active tab badge",
                    " Показывать указатель напарника и иконку его открытой вкладки"));
            if (showCursor != CorePlugin.Settings.ShowPartnerCursor.Value)
            {
                CorePlugin.Settings.ShowPartnerCursor.Value = showCursor;
            }

            bool showHud = GUILayout.Toggle(CorePlugin.Settings.ShowHudOverlay.Value,
                ModLoc.T(
                    " Show compact HUD overlay (draggable by title bar and collapsible)",
                    " Показывать компактный HUD-оверлей (можно двигать за заголовок и сворачивать)"));
            if (showHud != CorePlugin.Settings.ShowHudOverlay.Value)
            {
                CorePlugin.Settings.ShowHudOverlay.Value = showHud;
            }

            bool showLogToasts = GUILayout.Toggle(CorePlugin.Settings.ShowLogToasts.Value,
                ModLoc.T(
                    " Show all log toasts (errors and key statuses are always visible)",
                    " Отображать логи (все всплывающие уведомления; ошибки и важные статусы видны всегда)"));
            if (showLogToasts != CorePlugin.Settings.ShowLogToasts.Value)
            {
                CorePlugin.Settings.ShowLogToasts.Value = showLogToasts;
                if (!showLogToasts)
                {
                    _toasts.RemoveAll(t => !ShouldAlwaysShowToast(t.Text));
                }
            }

            if (CanAccessDeveloperMenu)
            {
                bool devMode = GUILayout.Toggle(CorePlugin.Settings.DeveloperMode.Value,
                    ModLoc.T(
                        " Developer Mode (enables '3. Developer' tab in F8 and verbose diag log)",
                        " Режим разработчика (открывает вкладку «3. Разработчик» в F8 и подробный diag-лог)"));
                if (devMode != CorePlugin.Settings.DeveloperMode.Value)
                {
                    CorePlugin.Settings.DeveloperMode.Value = devMode;
                    CoopDiagLog.SetEnabled(devMode);
                    if (!devMode && _selectedTab == 2)
                    {
                        _selectedTab = 1;
                    }
                }
            }
            GUILayout.EndScrollView();
        }

        private void DrawDeveloperTab()
        {
            if (!CanAccessDeveloperMenu) return;
            var net = CorePlugin.Net;
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();

            _devTabScroll = GUILayout.BeginScrollView(_devTabScroll);

            GUILayout.Label(ModLoc.T("Code Hot Reload (Dd2RadminCoop.Core + Runtime)", "Hot Reload кода (Dd2RadminCoop.Core + Runtime)"), _headerStyle);
            GUILayout.BeginVertical("box");
            GUILayout.Label(ModLoc.T(
                $"Build generation: #{CorePlugin.HotReloadGeneration}  (loaded at {CorePlugin.HotReloadLoadedAtText})",
                $"Поколение сборки: #{CorePlugin.HotReloadGeneration}  (загружено в {CorePlugin.HotReloadLoadedAtText})"));

            string reloadStatus = CorePlugin.GetHotReloadStatus();
            if (!string.IsNullOrEmpty(reloadStatus))
            {
                GUILayout.Label(ModLoc.T($"Status: {reloadStatus}", $"Статус: {reloadStatus}"));
            }

            string lastError = CorePlugin.GetHotReloadLastError();
            if (!string.IsNullOrEmpty(lastError))
            {
                GUILayout.Label(ModLoc.T(
                    $"<color=#ff7070>Last error: {lastError}</color>",
                    $"<color=#ff7070>Последняя ошибка: {lastError}</color>"), _hudLabelStyle);
            }

            if (!string.IsNullOrEmpty(CorePlugin.HotReloadRuntimeDirectory))
            {
                GUILayout.Label(ModLoc.T(
                    $"Runtime folder: {CorePlugin.HotReloadRuntimeDirectory}",
                    $"Папка runtime: {CorePlugin.HotReloadRuntimeDirectory}"));
            }

            bool autoReload = GUILayout.Toggle(CorePlugin.Settings.AutoHotReloadOnBuild.Value,
                ModLoc.T(
                    " Auto-reload on build (watches deploy.ps1 -HotReload stamp)",
                    " Авто-reload при сборке (по маркеру deploy.ps1 -HotReload)"));
            if (autoReload != CorePlugin.Settings.AutoHotReloadOnBuild.Value)
            {
                CorePlugin.Settings.AutoHotReloadOnBuild.Value = autoReload;
            }

            GUILayout.Space(4f);
            if (GUILayout.Button(ModLoc.T("⟳ Reload code now (Hot Reload)", "⟳ Перезагрузить код сейчас (Hot Reload)"), GUILayout.Height(28f)))
            {
                CorePlugin.RequestHotReload("manual-dev-tab");
            }
            GUILayout.Label(ModLoc.T(
                "Active session reconnects automatically (Guest sandbox is preserved without re-uploading the save in the same scene).",
                "Активная сессия автоматически переподключится (песочница Гостя сохраняется, без перезаливки сейва в той же сцене)."));
            GUILayout.EndVertical();

            GUILayout.Space(8f);
            GUILayout.Label(ModLoc.T(
                "Clean Save Reload & Quick Scenarios (Host / Offline only)",
                "Аккуратная перезагрузка сейва и быстрый старт (только Хост / Оффлайн)"), _headerStyle);
            GUILayout.BeginVertical("box");
            GUILayout.Label(ModLoc.T(
                $"Current mode: {mode}  |  Guest sandbox: {(SaveSandboxPatch.IsSandboxActive ? "ACTIVE" : "off")}",
                $"Текущий режим: {mode}  |  Песочница Гостя: {(SaveSandboxPatch.IsSandboxActive ? "АКТИВНА" : "выкл")}"));

            if (!string.IsNullOrEmpty(CorePlugin.CleanReload.StatusText))
            {
                GUILayout.Label(ModLoc.T(
                    $"Save reload: {CorePlugin.CleanReload.StatusText}",
                    $"Перезагрузка сейва: {CorePlugin.CleanReload.StatusText}"));
            }
            if (!string.IsNullOrEmpty(CorePlugin.DevScenarios.StatusText))
            {
                GUILayout.Label(ModLoc.T(
                    $"Quick scenario: {CorePlugin.DevScenarios.StatusText}",
                    $"Быстрый сценарий: {CorePlugin.DevScenarios.StatusText}"));
            }

            if (net.IsGuest)
            {
                GUILayout.Label(ModLoc.T(
                    "<color=#cccccc>Save reload, new game start, and test events are available to Host (or Offline) only. When triggered on Host, the Guest syncs automatically.</color>",
                    "<color=#cccccc>Перезагрузка сейва, старт новой игры и запуск тестовых событий доступны только Хосту (или в оффлайне). При запуске у Хоста Гость синхронизируется автоматически.</color>"), _hudLabelStyle);
            }
            else
            {
                bool busy = CorePlugin.IsAnyDevTransitionActive;

                // All save-loading buttons are unlocked from ANY screen (Main Menu, Road, Inn, Combat, Altar, Crossroads)
                GUI.enabled = !busy;
                if (GUILayout.Button(ModLoc.T("⟳ Reload save from disk (without saving)", "⟳ Перезагрузить сейв с диска (без сохранения)"), GUILayout.Height(28f)))
                {
                    CorePlugin.TriggerDevCleanSaveReload();
                }

                GUILayout.Space(4f);
                if (GUILayout.Button(ModLoc.T("▶ New Game (right after intro cutscene)", "▶ Новая игра (с самого начала после катсцены)"), GUILayout.Height(28f)))
                {
                    CorePlugin.DevScenarios.StartNewGameAfterCutscene();
                }
                if (GUILayout.Button(ModLoc.T("▶ Start from Valley (embedded 'Darkest' template)", "▶ Начать с Долины (вшитый эталон «Darkest»)"), GUILayout.Height(28f)))
                {
                    CorePlugin.DevScenarios.StartNewGameFromValley();
                }
                GUI.enabled = true;

                if (net.IsHost && net.IsPartnerConnected)
                {
                    GUILayout.Label(ModLoc.T(
                        "Works from any screen. Active profile is auto-backed up (dev_backups) before overwrite; Guest reconnects automatically.",
                        "Работает с любого экрана. Перед перезаписью активного профиля делается автобэкап (dev_backups), Гость переподключается автоматически."));
                }
                else
                {
                    GUILayout.Label(ModLoc.T(
                        "Save-loading buttons work from any screen. Active profile is auto-backed up in dev_backups before overwrite.",
                        "Кнопки загрузки сейвов работают с любого экрана. Перед перезаписью активного профиля сохраняется автобэкап в dev_backups."));
                }

                GUILayout.Space(8f);
                GUILayout.Label(ModLoc.T(
                    "Protected Custom Snapshots (Inn, combat, test checkpoints)",
                    "Свои защищённые сейвы (Трактир, бои, точки теста)"), _headerStyle);

                GUI.enabled = !busy;
                GUILayout.BeginHorizontal();
                GUILayout.Label(ModLoc.T("Name:", "Название:"), GUILayout.Width(72f));
                _devSaveNameInput = GUILayout.TextField(_devSaveNameInput, 48);
                if (GUILayout.Button(ModLoc.T("Save Snapshot", "Сохранить сейв"), GUILayout.Width(125f), GUILayout.Height(24f)))
                {
                    if (DevSaveSnapshotService.TrySaveCurrentProfileAsSnapshot(_devSaveNameInput, CorePlugin.Logger, out string savedName, out string saveErr))
                    {
                        _devSaveNameInput = string.Empty;
                        _nextDevSnapshotsRefresh = 0f;
                        PushToast(ModLoc.T(
                            $"Snapshot '{savedName}' saved to dev_saves!",
                            $"Сейв «{savedName}» сохранён в dev_saves!"));
                    }
                    else
                    {
                        PushToast(ModLoc.T(
                            $"Save snapshot error: {saveErr}",
                            $"Ошибка сохранения сейва: {saveErr}"));
                    }
                }
                GUILayout.EndHorizontal();

                if (_cachedDevSnapshots.Count == 0)
                {
                    GUILayout.Label(ModLoc.T(
                        "<color=#aaaaaa>No saved snapshots yet. Enter a name and click 'Save Snapshot' in the Inn or anywhere during a run.</color>",
                        "<color=#aaaaaa>Пока нет сохранённых снимков. Введите название и нажмите «Сохранить сейв» в Трактире или в любом месте забега.</color>"), _hudLabelStyle);
                }
                else
                {
                    foreach (var snap in _cachedDevSnapshots)
                    {
                        GUILayout.BeginHorizontal("box");
                        long kb = Math.Max(1L, snap.SizeBytes / 1024L);
                        GUILayout.Label(ModLoc.T(
                            $"{snap.Name}  <color=#aaaaaa>({snap.LastWriteTime:dd.MM HH:mm}, {kb} KB)</color>",
                            $"{snap.Name}  <color=#aaaaaa>({snap.LastWriteTime:dd.MM HH:mm}, {kb} КБ)</color>"), _hudLabelStyle);
                        if (GUILayout.Button(ModLoc.T("Load", "Загрузить"), GUILayout.Width(86f)))
                        {
                            CorePlugin.CleanReload.StartHostOrOfflineLoadSnapshotFile(snap.FilePath, ModLoc.T(
                                $"Loading save '{snap.Name}'",
                                $"Загрузка сейва «{snap.Name}»"));
                        }
                        if (GUILayout.Button("✕", GUILayout.Width(28f)))
                        {
                            _pendingDeleteSnapshotPath = snap.FilePath;
                        }
                        GUILayout.EndHorizontal();
                    }
                }
                GUI.enabled = true;

                GUILayout.Space(6f);
                GUILayout.Label(ModLoc.T(
                    "Trigger Road Events (synchronized for Host & Guest)",
                    "Запуск событий в пути (синхронно Хосту и Гостю)"), _headerStyle);

                bool canTriggerRoad = CorePlugin.DevScenarios.CanTriggerRoadEventNow(out string roadBlockReason);
                GUI.enabled = canTriggerRoad;
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(ModLoc.T("⚔ Combat (1st Valley fight)", "⚔ Бой (1-й бой Долины)"), GUILayout.Height(28f)))
                {
                    CorePlugin.DevScenarios.TriggerValleyCombat();
                }
                if (GUILayout.Button(ModLoc.T("⚑ Assistance Encounter", "⚑ Посещение страждущих"), GUILayout.Height(28f)))
                {
                    CorePlugin.DevScenarios.TriggerAssistanceStory();
                }
                GUILayout.EndHorizontal();
                GUI.enabled = true;

                if (!canTriggerRoad && !string.IsNullOrEmpty(roadBlockReason))
                {
                    GUILayout.Label($"<color=#aaaaaa>{roadBlockReason}</color>", _hudLabelStyle);
                }
            }
            GUILayout.EndVertical();

            GUILayout.Space(8f);
            GUILayout.Label(ModLoc.T("Runtime Diagnostics", "Диагностика рантайма"), _headerStyle);
            GUILayout.BeginVertical("box");
            GUILayout.Label(ModLoc.T(
                $"Protocol: v{ProtocolConstants.ProtocolVersion}  |  Checkpoint: #{CorePlugin.Checkpoints.CurrentCheckpointId}  |  Soft resyncs: {CorePlugin.SoftResync.SoftResyncsApplied}",
                $"Протокол: v{ProtocolConstants.ProtocolVersion}  |  Чекпоинт: #{CorePlugin.Checkpoints.CurrentCheckpointId}  |  Мягких ресинков: {CorePlugin.SoftResync.SoftResyncsApplied}"));
            GUILayout.Label($"RunSeed: {DeterministicRngPatch.ReadCurrentRunSeed()}  |  NextActorGuid: {DeterministicRngPatch.GetNextActorGuid()}");
            GUILayout.EndVertical();

            GUILayout.EndScrollView();
        }
    }
}
