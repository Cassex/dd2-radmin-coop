using System;
using System.Collections.Generic;
using System.Linq;
using Assets.Code.Game;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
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
        private bool CanAccessDeveloperMenu => CorePlugin != null && !CorePlugin.Net.IsGuest;

        private bool _menuOpen;
        private int _selectedTab;
        private Rect _windowRect = new Rect(40f, 40f, 600f, 560f);
        private bool _hudCollapsed;
        private Vector2 _hudPos = new Vector2(-1f, 12f);
        private bool _hudDragging;
        private Vector2 _hudDragOffset;
        private string _ipInput = "26.0.0.1";
        private string _portInput = "26952";
        private string _nameInput = "Игрок";
        private string _detectedRadminIp = "не обнаружен";
        private float _nextIpRefresh;
        private Vector2 _connTabScroll;
        private Vector2 _rulesTabScroll;
        private Vector2 _devTabScroll;
        private string _devSaveNameInput = string.Empty;
        private List<DevSaveSnapshotInfo> _cachedDevSnapshots = new List<DevSaveSnapshotInfo>();
        private float _nextDevSnapshotsRefresh;
        private readonly List<ToastItem> _toasts = new List<ToastItem>();

        private GUIStyle _hudBoxStyle;
        private GUIStyle _hudLabelStyle;
        private GUIStyle _hudSmallLabelStyle;
        private GUIStyle _windowStyle;
        private GUIStyle _toastStyle;
        private GUIStyle _headerStyle;
        private Texture2D _darkBgTex;
        private bool _loggedUpdate;
        private bool _loggedGui;

        // Cached HUD lines rebuilt at <= 4 Hz so DrawHudCorner() uses zero GUILayout & zero per-frame allocations
        private float _nextHudRefreshAt;
        private TransportRole _hudCachedRole = (TransportRole)255;
        private bool _hudCachedConnected;
        private GameModeType _hudCachedMode;
        private string _hudLineTitle = string.Empty;
        private string _hudLineStatus = string.Empty;
        private string _hudLineMode = string.Empty;
        private string _hudLineContext = string.Empty;
        private bool _hudShowDriverBtn;
        private string _hudLinePartnerReady = string.Empty;
        private string _hudGuestReadyBtnLabel = string.Empty;
        private bool _hudShowAfkLine;
        private bool _hudShowSyncButtons;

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
            if (_darkBgTex != null)
            {
                UnityEngine.Object.Destroy(_darkBgTex);
                _darkBgTex = null;
            }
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

        public void TickUi()
        {
            if (ReferenceEquals(CorePlugin, null)) return;

            try
            {
                if (!_loggedUpdate)
                {
                    _loggedUpdate = true;
                    CorePlugin.LogInfo("[UI] CoopUiController.TickUi() активен.");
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

                if (_menuOpen && _selectedTab == 0 && Time.unscaledTime >= _nextIpRefresh)
                {
                    _nextIpRefresh = Time.unscaledTime + 5f;
                    RefreshDetectedRadminIp();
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
                CorePlugin.LogError($"[UI] Ошибка в TickUi: {ex}");
            }
        }

        private void RefreshDetectedRadminIp()
        {
            RadminLanDiscovery.GetLocalLanAddresses(out string radminIp);
            _detectedRadminIp = !string.IsNullOrEmpty(radminIp) ? radminIp : "не найден (запустите Radmin VPN)";
        }

        private void EnsureStyles()
        {
            if (_darkBgTex == null)
            {
                _darkBgTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                _darkBgTex.SetPixel(0, 0, new Color(0.06f, 0.06f, 0.08f, 0.84f));
                _darkBgTex.Apply();
                _darkBgTex.hideFlags = HideFlags.HideAndDontSave;
            }

            if (_hudBoxStyle != null) return;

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
        }

        public void DrawOnGui()
        {
            if (ReferenceEquals(CorePlugin, null)) return;
            try
            {
                if (!_loggedGui)
                {
                    _loggedGui = true;
                    CorePlugin.LogInfo($"[UI] CoopUiController.DrawOnGui() активен (экран {Screen.width}x{Screen.height}).");
                }

                EnsureStyles();

                if (CorePlugin.Settings.ShowHudOverlay.Value)
                {
                    DrawHudCorner();
                    DrawToasts();
                }

                CorePlugin.TabSync.DrawBarrierOverlayOnGui();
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
                        $"DD2 Radmin Co-op v{Dd2RadminCoopRuntime.PluginVersion}  [{CorePlugin.Settings.MenuHotkey.Value} — скрыть]", _windowStyle);
                }
            }
            catch (Exception ex)
            {
                CorePlugin.LogError($"[UI] Ошибка в DrawOnGui: {ex}");
            }
        }

        private void RefreshHudCacheIfNeeded()
        {
            var net = CorePlugin.Net;
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
            float now = Time.unscaledTime;

            bool stateChanged = net.Role != _hudCachedRole
                || net.IsPartnerConnected != _hudCachedConnected
                || mode != _hudCachedMode;

            if (!stateChanged && now < _nextHudRefreshAt) return;

            _nextHudRefreshAt = now + 0.25f;
            _hudCachedRole = net.Role;
            _hudCachedConnected = net.IsPartnerConnected;
            _hudCachedMode = mode;

            var rules = CorePlugin.Rules;

            string roleText = net.Role switch
            {
                TransportRole.Hosting => net.IsPartnerConnected
                    ? $"<color=#6ef78d>ХОСТ</color> | с {net.PartnerName} ({net.PartnerPingMs} мс)"
                    : "<color=#ffd166>ХОСТ: ожидание друга в Radmin...</color>",
                TransportRole.Connecting => "<color=#ffd166>ГОСТЬ: подключение...</color>",
                TransportRole.ConnectedGuest => $"<color=#6ec6f7>ГОСТЬ</color> | у {net.PartnerName} ({net.PartnerPingMs} мс)",
                _ => $"<color=#bbbbbb>Оффлайн</color> ({CorePlugin.Settings.MenuHotkey.Value} — кооп-меню)"
            };
            _hudLineTitle = $"<color=#888888>⋮⋮</color> <b>DD2 Co-op</b> — {roleText}";

            string transferStatus = CorePlugin.Checkpoints.LastTransferStatus;
            _hudLineStatus = (!string.IsNullOrEmpty(transferStatus) && net.Role != TransportRole.Offline)
                ? $"Статус: {transferStatus}"
                : string.Empty;

            _hudLineMode = string.Empty;
            _hudLineContext = string.Empty;
            _hudShowDriverBtn = false;
            _hudLinePartnerReady = string.Empty;
            _hudGuestReadyBtnLabel = string.Empty;
            _hudShowAfkLine = false;
            _hudShowSyncButtons = false;

            if (!net.IsPartnerConnected) return;

            string modeBadge = rules.FullSyncMode
                ? "<color=#6ef78d>Полная синхр.</color>"
                : "<color=#ffd166>Режим Хоста</color>";
            _hudLineMode = $"Режим: {modeBadge}  |  Пауза Esc: <color=#aaaaaa>выкл</color>";

            if (mode == GameModeType.HERO_SELECT)
            {
                _hudLineContext = $"Слоты Гостя на Перекрёстке: <b>#{rules.GuestHeroSlots[0] + 1} и {rules.GuestHeroSlots[1] + 1}</b>";
            }
            else if (mode == GameModeType.DRIVING)
            {
                string driverName = rules.DriverPeerId == net.LocalPeerId ? "Вы за рулём" : $"Рулит: {net.PartnerName}";
                _hudLineContext = $"Дилижанс: <b>{driverName}</b>";
                _hudShowDriverBtn = true;
            }
            else if (mode == GameModeType.COMBAT || mode == GameModeType.HERO_STORY_INTRO)
            {
                string turnOwner = CorePlugin.CombatSync.GetCurrentTurnOwnerLabel();
                if (!string.IsNullOrEmpty(turnOwner))
                {
                    _hudLineContext = $"Бой: <b>{turnOwner}</b>";
                }
            }

            if (rules.ShouldShowReadyBarrier()
                && (mode == GameModeType.ALTAR_OF_HOPE || mode == GameModeType.HERO_SELECT || mode == GameModeType.INN || mode == GameModeType.EMBARK))
            {
                bool myReady = net.IsHost ? CorePlugin.Barrier.HostReady : CorePlugin.Barrier.GuestReady;
                bool partnerReady = net.IsHost ? CorePlugin.Barrier.GuestReady : CorePlugin.Barrier.HostReady;
                string pMark = partnerReady ? "<color=#6ef78d>ГОТОВ</color>" : "<color=#ff9f68>готовится...</color>";
                _hudLinePartnerReady = $"Напарник: {pMark}";

                if (net.IsGuest)
                {
                    _hudGuestReadyBtnLabel = myReady ? "✓ ГОТОВ (нажмите для отмены)" : "► ПОДСКАЗАТЬ ХОСТУ «Я ГОТОВ»";
                }
            }

            _hudShowAfkLine = net.IsHost ? rules.HostAfkDelegated : rules.GuestAfkDelegated;
            _hudShowSyncButtons = true;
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
                if (!string.IsNullOrEmpty(_hudLineContext)) totalH += (_hudShowDriverBtn ? btnH : rowH) + gap;
                if (!string.IsNullOrEmpty(_hudLinePartnerReady)) totalH += rowH + gap;
                if (!string.IsNullOrEmpty(_hudGuestReadyBtnLabel)) totalH += btnH + gap;
                if (_hudShowAfkLine) totalH += rowH + gap;
                if (_hudShowSyncButtons) totalH += btnH + gap;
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
                if (_hudShowDriverBtn)
                {
                    const float driverBtnW = 86f;
                    if (isRepaint) GUI.Label(new Rect(curX, curY + 1f, contentW - driverBtnW - 6f, rowH), _hudLineContext, _hudSmallLabelStyle);
                    if (GUI.Button(new Rect(curX + contentW - driverBtnW, curY, driverBtnW, btnH), "Руль (F7)"))
                    {
                        CorePlugin.RoadSync.RequestToggleDriver();
                        _nextHudRefreshAt = 0f;
                    }
                    curY += btnH + gap;
                }
                else
                {
                    if (isRepaint) GUI.Label(new Rect(curX, curY, contentW, rowH), _hudLineContext, _hudSmallLabelStyle);
                    curY += rowH + gap;
                }
            }

            if (!string.IsNullOrEmpty(_hudLinePartnerReady))
            {
                if (isRepaint) GUI.Label(new Rect(curX, curY, contentW, rowH), _hudLinePartnerReady, _hudSmallLabelStyle);
                curY += rowH + gap;
            }

            if (!string.IsNullOrEmpty(_hudGuestReadyBtnLabel))
            {
                if (GUI.Button(new Rect(curX, curY, contentW, btnH), _hudGuestReadyBtnLabel))
                {
                    bool myReady = CorePlugin.Net.IsHost ? CorePlugin.Barrier.HostReady : CorePlugin.Barrier.GuestReady;
                    CorePlugin.SetLocalBarrierReady(!myReady);
                    _nextHudRefreshAt = 0f;
                }
                curY += btnH + gap;
            }

            if (_hudShowAfkLine)
            {
                if (isRepaint) GUI.Label(new Rect(curX, curY, contentW, rowH), "<color=#ffd166>Режим AFK активен: напарник может ходить за вас</color>", _hudSmallLabelStyle);
                curY += rowH + gap;
            }

            if (_hudShowSyncButtons)
            {
                float halfW = (contentW - 6f) * 0.5f;
                if (GUI.Button(new Rect(curX, curY, halfW, btnH), "⟳ Синхронизация"))
                {
                    CorePlugin.TriggerForceSync(fullCheckpoint: false);
                    _nextHudRefreshAt = 0f;
                }
                if (GUI.Button(new Rect(curX + halfW + 6f, curY, halfW, btnH), "⟳ Перезагрузка"))
                {
                    CorePlugin.TriggerForceSync(fullCheckpoint: true);
                    _nextHudRefreshAt = 0f;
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
            if (GUILayout.Toggle(_selectedTab == 0, "1. Подключение (Radmin VPN)", "Button")) _selectedTab = 0;
            if (GUILayout.Toggle(_selectedTab == 1, "2. Правила, Руль и AFK", "Button")) _selectedTab = 1;
            if (devEnabled && GUILayout.Toggle(_selectedTab == 2, "3. Разработчик", "Button")) _selectedTab = 2;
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

            GUILayout.Label("Ваш профиль и адрес в Radmin VPN", _headerStyle);
            GUILayout.Label($"Обнаруженный IP Radmin VPN (26.x.x.x): { _detectedRadminIp }");

            GUILayout.BeginHorizontal();
            GUILayout.Label("Ваше имя:", GUILayout.Width(110f));
            string newName = GUILayout.TextField(_nameInput, 24);
            if (newName != _nameInput)
            {
                _nameInput = newName;
                CorePlugin.Settings.PlayerName.Value = _nameInput;
                net.LocalPlayerName = _nameInput;
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("UDP-порт:", GUILayout.Width(110f));
            _portInput = GUILayout.TextField(_portInput, 6, GUILayout.Width(80f));
            int.TryParse(_portInput, out int parsedPort);
            if (parsedPort <= 0 || parsedPort > 65535) parsedPort = ProtocolConstants.DefaultGamePort;
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);

            if (net.Role == TransportRole.Offline)
            {
                if (GUILayout.Button("★ СОЗДАТЬ КОМНАТУ (ХОСТ)", GUILayout.Height(34f)))
                {
                    CorePlugin.StartHostingSession(parsedPort);
                }

                GUILayout.Space(10f);
                GUILayout.BeginHorizontal();
                GUILayout.Label("Найденные комнаты в сети Radmin VPN:", _headerStyle);
                if (GUILayout.Button("Искать", GUILayout.Width(80f)))
                {
                    CorePlugin.Discovery.SendGuestProbe();
                }
                GUILayout.EndHorizontal();

                var rooms = CorePlugin.Discovery.GetActiveRooms();
                if (rooms.Count == 0)
                {
                    GUILayout.Label("Пока комнат не видно — убедитесь, что оба в одной сети Radmin VPN, либо введите IP Хоста ниже.");
                }
                else
                {
                    foreach (var room in rooms)
                    {
                        GUILayout.BeginHorizontal("box");
                        string tag = room.IsRadminSubnet ? "[Radmin]" : "[LAN]";
                        GUILayout.Label($"{tag} {room.HostName} ({room.HostAddress}:{room.GamePort}) — {room.StageLabel}");
                        if (GUILayout.Button("Войти", GUILayout.Width(75f)))
                        {
                            _ipInput = room.HostAddress;
                            CorePlugin.JoinHostSession(room.HostAddress, room.GamePort);
                        }
                        GUILayout.EndHorizontal();
                    }
                }

                GUILayout.Space(10f);
                GUILayout.Label("Ручное подключение по IP Хоста из Radmin VPN:", _headerStyle);
                GUILayout.BeginHorizontal();
                _ipInput = GUILayout.TextField(_ipInput, 40);
                if (GUILayout.Button("Подключиться по IP", GUILayout.Width(165f)))
                {
                    CorePlugin.JoinHostSession(_ipInput, parsedPort);
                }
                GUILayout.EndHorizontal();
            }
            else
            {
                GUILayout.BeginVertical("box");
                GUILayout.Label($"Текущая роль: {(net.IsHost ? "ХОСТ" : "ГОСТЬ")}");
                GUILayout.Label(net.IsPartnerConnected
                    ? $"Напарник подключён: {net.PartnerName} (пинг: {net.PartnerPingMs} мс, версия: {net.PartnerGameVersion})"
                    : "Ожидание подключения второго игрока...");

                if (SaveSandboxPatch.IsSandboxActive)
                {
                    GUILayout.Label("Песочница сохранений Гостя: АКТИВНА (личные сейвы изолированы)");
                }

                if (GUILayout.Button("Отключиться от сессии", GUILayout.Height(30f)))
                {
                    CorePlugin.LeaveSession();
                }
                GUILayout.EndVertical();
            }

            GUILayout.EndScrollView();
        }

        private void DrawRulesAndControlsTab()
        {
            var net = CorePlugin.Net;
            var rules = CorePlugin.Rules;
            bool canEditRules = !net.IsGuest; // Offline or Host can configure rules
            _rulesTabScroll = GUILayout.BeginScrollView(_rulesTabScroll);

            GUILayout.Label("Оперативное управление в игре", _headerStyle);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Передать / Вернуть руль (F7)", GUILayout.Height(30f)))
            {
                CorePlugin.RoadSync.RequestToggleDriver();
            }

            bool myAfk = net.IsHost || net.Role == TransportRole.Offline ? rules.HostAfkDelegated : rules.GuestAfkDelegated;
            string afkLabel = myAfk ? "AFK ВКЛ (вернуть контроль себе)" : "AFK: доверить моих героев напарнику";
            if (GUILayout.Button(afkLabel, GUILayout.Height(30f)))
            {
                CorePlugin.ToggleLocalAfkDelegation();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(10f);
            GUILayout.Label(canEditRules
                ? "Правила сессии (управляет Хост, синхронизируются мгновенно)"
                : "Текущие правила сессии (установлены Хостом)", _headerStyle);

            GUI.enabled = canEditRules;

            bool newFullSync = GUILayout.Toggle(rules.FullSyncMode,
                " Режим полной синхронизации (FullSyncMode) — основной режим");
            GUILayout.Label(rules.FullSyncMode
                ? "  • Вкл: оба переключают вкладки Алтаря/Трактира (барьер синхр.), оба покупают, выбирают и отправляются в путь. Без кнопки «Готов»."
                : "  • Выкл: вкладки независимы; выезд (Embark) и выборы событий принимает Хост; оба покупают и выбирают развилки (first wins).");
            GUILayout.Label("  • Всегда: бой строго 2+2, мини-игра Святилища у владельца героя, в пути вкладки локальны, пауза по Esc отключена.");

            GUILayout.Space(6f);
            GUILayout.Label($"Слоты героев Гостя на Перекрёстке: #{rules.GuestHeroSlots[0] + 1} и #{rules.GuestHeroSlots[1] + 1}");
            GUILayout.BeginHorizontal();
            int[] newSlots = rules.GuestHeroSlots;
            if (GUILayout.Button("Гостю: 3 и 4")) newSlots = new[] { 2, 3 };
            if (GUILayout.Button("Гостю: 1 и 2")) newSlots = new[] { 0, 1 };
            if (GUILayout.Button("Гостю: 1 и 3")) newSlots = new[] { 0, 2 };
            if (GUILayout.Button("Гостю: 2 и 4")) newSlots = new[] { 1, 3 };
            GUILayout.EndHorizontal();

            GUI.enabled = true;

            if (canEditRules && (newFullSync != rules.FullSyncMode
                || newSlots[0] != rules.GuestHeroSlots[0]
                || newSlots[1] != rules.GuestHeroSlots[1]))
            {
                bool fullSyncChanged = newFullSync != rules.FullSyncMode;
                rules.FullSyncMode = newFullSync;
                rules.GuestHeroSlots = newSlots;
                rules.Normalize();
                if (fullSyncChanged)
                {
                    CorePlugin.TabSync.Reset();
                }
                CorePlugin.Settings.SaveRulesToConfig(rules);
                CorePlugin.BroadcastSessionRules();
            }

            GUILayout.Space(8f);
            GUILayout.Label("Локальные настройки интерфейса (только для вашего экрана)", _headerStyle);

            bool showCursor = GUILayout.Toggle(CorePlugin.Settings.ShowPartnerCursor.Value,
                " Показывать указатель напарника и иконку его открытой вкладки");
            if (showCursor != CorePlugin.Settings.ShowPartnerCursor.Value)
            {
                CorePlugin.Settings.ShowPartnerCursor.Value = showCursor;
            }

            bool showHud = GUILayout.Toggle(CorePlugin.Settings.ShowHudOverlay.Value,
                " Показывать компактный HUD-оверлей (можно двигать за заголовок и сворачивать)");
            if (showHud != CorePlugin.Settings.ShowHudOverlay.Value)
            {
                CorePlugin.Settings.ShowHudOverlay.Value = showHud;
            }

            if (CanAccessDeveloperMenu)
            {
                bool devMode = GUILayout.Toggle(CorePlugin.Settings.DeveloperMode.Value,
                    " Режим разработчика (открывает вкладку «3. Разработчик» в F8 и подробный diag-лог)");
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

            GUILayout.Label("Hot Reload кода (Dd2RadminCoop.Core + Runtime)", _headerStyle);
            GUILayout.BeginVertical("box");
            GUILayout.Label($"Поколение сборки: #{CorePlugin.HotReloadGeneration}  (загружено в {CorePlugin.HotReloadLoadedAtText})");

            string reloadStatus = CorePlugin.GetHotReloadStatus();
            if (!string.IsNullOrEmpty(reloadStatus))
            {
                GUILayout.Label($"Статус: {reloadStatus}");
            }

            string lastError = CorePlugin.GetHotReloadLastError();
            if (!string.IsNullOrEmpty(lastError))
            {
                GUILayout.Label($"<color=#ff7070>Последняя ошибка: {lastError}</color>", _hudLabelStyle);
            }

            if (!string.IsNullOrEmpty(CorePlugin.HotReloadRuntimeDirectory))
            {
                GUILayout.Label($"Папка runtime: {CorePlugin.HotReloadRuntimeDirectory}");
            }

            bool autoReload = GUILayout.Toggle(CorePlugin.Settings.AutoHotReloadOnBuild.Value,
                " Авто-reload при сборке (по маркеру deploy.ps1 -HotReload)");
            if (autoReload != CorePlugin.Settings.AutoHotReloadOnBuild.Value)
            {
                CorePlugin.Settings.AutoHotReloadOnBuild.Value = autoReload;
            }

            GUILayout.Space(4f);
            if (GUILayout.Button("⟳ Перезагрузить код сейчас (Hot Reload)", GUILayout.Height(28f)))
            {
                CorePlugin.RequestHotReload("manual-dev-tab");
            }
            GUILayout.Label("Активная сессия автоматически переподключится (песочница Гостя сохраняется, без перезаливки сейва в той же сцене).");
            GUILayout.EndVertical();

            GUILayout.Space(8f);
            GUILayout.Label("Аккуратная перезагрузка сейва и быстрый старт (только Хост / Оффлайн)", _headerStyle);
            GUILayout.BeginVertical("box");
            GUILayout.Label($"Текущий режим: {mode}  |  Песочница Гостя: {(SaveSandboxPatch.IsSandboxActive ? "АКТИВНА" : "выкл")}");

            if (!string.IsNullOrEmpty(CorePlugin.CleanReload.StatusText))
            {
                GUILayout.Label($"Перезагрузка сейва: {CorePlugin.CleanReload.StatusText}");
            }
            if (!string.IsNullOrEmpty(CorePlugin.DevScenarios.StatusText))
            {
                GUILayout.Label($"Быстрый сценарий: {CorePlugin.DevScenarios.StatusText}");
            }

            if (net.IsGuest)
            {
                GUILayout.Label("<color=#cccccc>Перезагрузка сейва, старт новой игры и запуск тестовых событий доступны только Хосту (или в оффлайне). При запуске у Хоста Гость синхронизируется автоматически.</color>", _hudLabelStyle);
            }
            else
            {
                bool busy = CorePlugin.IsAnyDevTransitionActive;

                // All save-loading buttons are unlocked from ANY screen (Main Menu, Road, Inn, Combat, Altar, Crossroads)
                GUI.enabled = !busy;
                if (GUILayout.Button("⟳ Перезагрузить сейв с диска (без сохранения)", GUILayout.Height(28f)))
                {
                    CorePlugin.TriggerDevCleanSaveReload();
                }

                GUILayout.Space(4f);
                if (GUILayout.Button("▶ Новая игра (с самого начала после катсцены)", GUILayout.Height(28f)))
                {
                    CorePlugin.DevScenarios.StartNewGameAfterCutscene();
                }
                if (GUILayout.Button("▶ Начать с Долины (вшитый эталон «Darkest»)", GUILayout.Height(28f)))
                {
                    CorePlugin.DevScenarios.StartNewGameFromValley();
                }
                GUI.enabled = true;

                if (net.IsHost && net.IsPartnerConnected)
                {
                    GUILayout.Label("Работает с любого экрана. Перед перезаписью активного профиля делается автобэкап (dev_backups), Гость переподключается автоматически.");
                }
                else
                {
                    GUILayout.Label("Кнопки загрузки сейвов работают с любого экрана. Перед перезаписью активного профиля сохраняется автобэкап в dev_backups.");
                }

                GUILayout.Space(8f);
                GUILayout.Label("Свои защищённые сейвы (Трактир, бои, точки теста)", _headerStyle);

                GUI.enabled = !busy;
                GUILayout.BeginHorizontal();
                GUILayout.Label("Название:", GUILayout.Width(72f));
                _devSaveNameInput = GUILayout.TextField(_devSaveNameInput, 48);
                if (GUILayout.Button("Сохранить сейв", GUILayout.Width(125f), GUILayout.Height(24f)))
                {
                    if (DevSaveSnapshotService.TrySaveCurrentProfileAsSnapshot(_devSaveNameInput, CorePlugin.Logger, out string savedName, out string saveErr))
                    {
                        _devSaveNameInput = string.Empty;
                        _nextDevSnapshotsRefresh = 0f;
                        PushToast($"Сейв «{savedName}» сохранён в dev_saves!");
                    }
                    else
                    {
                        PushToast($"Ошибка сохранения сейва: {saveErr}");
                    }
                }
                GUILayout.EndHorizontal();

                if (Time.unscaledTime >= _nextDevSnapshotsRefresh)
                {
                    _cachedDevSnapshots = DevSaveSnapshotService.ListSnapshots();
                    _nextDevSnapshotsRefresh = Time.unscaledTime + 1.5f;
                }

                if (_cachedDevSnapshots.Count == 0)
                {
                    GUILayout.Label("<color=#aaaaaa>Пока нет сохранённых снимков. Введите название и нажмите «Сохранить сейв» в Трактире или в любом месте забега.</color>", _hudLabelStyle);
                }
                else
                {
                    string deletePath = null;
                    foreach (var snap in _cachedDevSnapshots)
                    {
                        GUILayout.BeginHorizontal("box");
                        long kb = Math.Max(1L, snap.SizeBytes / 1024L);
                        GUILayout.Label($"{snap.Name}  <color=#aaaaaa>({snap.LastWriteTime:dd.MM HH:mm}, {kb} КБ)</color>", _hudLabelStyle);
                        if (GUILayout.Button("Загрузить", GUILayout.Width(86f)))
                        {
                            CorePlugin.CleanReload.StartHostOrOfflineLoadSnapshotFile(snap.FilePath, $"Загрузка сейва «{snap.Name}»");
                        }
                        if (GUILayout.Button("✕", GUILayout.Width(28f)))
                        {
                            deletePath = snap.FilePath;
                        }
                        GUILayout.EndHorizontal();
                    }
                    if (!string.IsNullOrEmpty(deletePath))
                    {
                        DevSaveSnapshotService.DeleteSnapshot(deletePath, CorePlugin.Logger);
                        _nextDevSnapshotsRefresh = 0f;
                        PushToast("Сохранённый снимок удалён.");
                    }
                }
                GUI.enabled = true;

                GUILayout.Space(6f);
                GUILayout.Label("Запуск событий в пути (синхронно Хосту и Гостю)", _headerStyle);

                bool canTriggerRoad = CorePlugin.DevScenarios.CanTriggerRoadEventNow(out string roadBlockReason);
                GUI.enabled = canTriggerRoad;
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("⚔ Бой (1-й бой Долины)", GUILayout.Height(28f)))
                {
                    CorePlugin.DevScenarios.TriggerValleyCombat();
                }
                if (GUILayout.Button("⚑ Посещение страждущих", GUILayout.Height(28f)))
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
            GUILayout.Label("Диагностика рантайма", _headerStyle);
            GUILayout.BeginVertical("box");
            GUILayout.Label($"Протокол: v{ProtocolConstants.ProtocolVersion}  |  Чекпоинт: #{CorePlugin.Checkpoints.CurrentCheckpointId}  |  Мягких ресинков: {CorePlugin.SoftResync.SoftResyncsApplied}");
            GUILayout.Label($"RunSeed: {DeterministicRngPatch.ReadCurrentRunSeed()}  |  NextActorGuid: {DeterministicRngPatch.GetNextActorGuid()}");
            GUILayout.EndVertical();

            GUILayout.EndScrollView();
        }
    }
}
