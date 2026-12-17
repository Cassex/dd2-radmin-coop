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
    public sealed class CoopUiController : MonoBehaviour
    {
        private struct ToastItem
        {
            public string Text;
            public float ExpiresAt;
        }

        public Dd2RadminCoopPlugin CorePlugin { get; set; }

        private bool _menuOpen;
        private int _selectedTab;
        private Rect _windowRect = new Rect(40f, 40f, 560f, 540f);
        private string _ipInput = "26.0.0.1";
        private string _portInput = "26952";
        private string _nameInput = "Игрок";
        private string _detectedRadminIp = "не обнаружен";
        private float _nextIpRefresh;
        private readonly List<ToastItem> _toasts = new List<ToastItem>();

        private GUIStyle _hudBoxStyle;
        private GUIStyle _hudLabelStyle;
        private GUIStyle _windowStyle;
        private GUIStyle _toastStyle;
        private GUIStyle _headerStyle;
        private Texture2D _darkBgTex;
        private bool _loggedUpdate;
        private bool _loggedGui;

        public void InitializeFromSettings(PluginSettings settings)
        {
            _nameInput = settings.PlayerName.Value;
            _ipInput = settings.LastHostAddress.Value;
            _portInput = settings.GamePort.Value.ToString();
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

        private void Start()
        {
            CorePlugin?.LogInfo("[UI] CoopUiController запущен.");
        }

        private void Update()
        {
            if (ReferenceEquals(CorePlugin, null)) return;

            try
            {
                if (!_loggedUpdate)
                {
                    _loggedUpdate = true;
                    CorePlugin.LogInfo("[UI] CoopUiController.Update() активен.");
                }

                CorePlugin.TickFrame();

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

                if (Time.unscaledTime >= _nextIpRefresh)
                {
                    _nextIpRefresh = Time.unscaledTime + 4f;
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
                CorePlugin.LogError($"[UI] Ошибка в Update: {ex}");
            }
        }

        private void OnApplicationQuit()
        {
            CorePlugin?.ShutdownGracefully("Закрытие игры");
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

        private void OnGUI()
        {
            if (ReferenceEquals(CorePlugin, null)) return;
            try
            {
                if (!_loggedGui)
                {
                    _loggedGui = true;
                    CorePlugin.LogInfo($"[UI] CoopUiController.OnGUI() активен (экран {Screen.width}x{Screen.height}).");
                }

                EnsureStyles();

                CorePlugin.Pings.DrawOnGui();

                if (CorePlugin.Settings.ShowHudOverlay.Value)
                {
                    DrawHudCorner();
                    DrawActiveVoteBanner();
                    DrawHostSpendApprovalBanner();
                    DrawToasts();
                }

                if (_menuOpen)
                {
                    _windowRect = GUILayout.Window(269520, _windowRect, DrawMainMenuWindow,
                        $"DD2 Radmin Co-op v{Dd2RadminCoopPlugin.PluginVersion}  [{CorePlugin.Settings.MenuHotkey.Value} — скрыть]", _windowStyle);
                }
            }
            catch (Exception ex)
            {
                CorePlugin.LogError($"[UI] Ошибка в OnGUI: {ex}");
            }
        }

        private void DrawHudCorner()
        {
            var net = CorePlugin.Net;
            var rules = CorePlugin.Rules;
            GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();

            float w = 310f;
            float x = Screen.width - w - 14f;
            float y = 12f;

            GUILayout.BeginArea(new Rect(x, y, w, 240f));
            GUILayout.BeginVertical(_hudBoxStyle);

            string roleText = net.Role switch
            {
                TransportRole.Hosting => net.IsPartnerConnected
                    ? $"<color=#6ef78d>ХОСТ</color> | с {net.PartnerName} ({net.PartnerPingMs} мс)"
                    : "<color=#ffd166>ХОСТ: ожидание друга в Radmin...</color>",
                TransportRole.Connecting => "<color=#ffd166>ГОСТЬ: подключение...</color>",
                TransportRole.ConnectedGuest => $"<color=#6ec6f7>ГОСТЬ</color> | у {net.PartnerName} ({net.PartnerPingMs} мс)",
                _ => $"<color=#bbbbbb>Оффлайн</color> ({CorePlugin.Settings.MenuHotkey.Value} — кооп-меню)"
            };
            GUILayout.Label($"<b>DD2 Radmin Co-op</b> — {roleText}", _hudLabelStyle);

            if (!string.IsNullOrEmpty(CorePlugin.Checkpoints.LastTransferStatus) && net.Role != TransportRole.Offline)
            {
                GUILayout.Label($"Статус: {CorePlugin.Checkpoints.LastTransferStatus}");
            }

            if (net.IsPartnerConnected)
            {
                if (mode == GameModeType.HERO_SELECT)
                {
                    string guestSlots = $"{rules.GuestHeroSlots[0] + 1} и {rules.GuestHeroSlots[1] + 1}";
                    GUILayout.Label($"Слоты Гостя на Перекрёстке: <b>#{guestSlots}</b> (ПКМ — пинг)");
                }
                else if (mode == GameModeType.DRIVING)
                {
                    string driverName = rules.DriverPeerId == net.LocalPeerId ? "Вы за рулём" : $"Рулит: {net.PartnerName}";
                    GUILayout.BeginHorizontal();
                    GUILayout.Label($"Дилижанс: <b>{driverName}</b>");
                    if (GUILayout.Button("Руль (F7)", GUILayout.Width(85f)))
                    {
                        CorePlugin.RoadSync.RequestToggleDriver();
                    }
                    GUILayout.EndHorizontal();
                }
                else if (mode == GameModeType.COMBAT || mode == GameModeType.HERO_STORY_INTRO)
                {
                    string turnOwner = CorePlugin.CombatSync.GetCurrentTurnOwnerLabel();
                    if (!string.IsNullOrEmpty(turnOwner))
                    {
                        GUILayout.Label($"Бой: <b>{turnOwner}</b>  (ПКМ — пинг)");
                    }
                }

                // Ready Barrier button on Altar, Crossroads, and Inn
                if (mode == GameModeType.ALTAR_OF_HOPE || mode == GameModeType.HERO_SELECT || mode == GameModeType.INN || mode == GameModeType.EMBARK)
                {
                    bool myReady = net.IsHost ? CorePlugin.Barrier.HostReady : CorePlugin.Barrier.GuestReady;
                    bool partnerReady = net.IsHost ? CorePlugin.Barrier.GuestReady : CorePlugin.Barrier.HostReady;
                    string pMark = partnerReady ? "<color=#6ef78d>ГОТОВ</color>" : "<color=#ff9f68>ждём...</color>";
                    GUILayout.Label($"Напарник: {pMark}");

                    if (net.IsGuest)
                    {
                        string btnTitle = myReady ? "✓ ВЫ ГОТОВЫ (нажмите для отмены)" : "► НАЖАТЬ «ГОТОВ К ВЫЕЗДУ»";
                        if (GUILayout.Button(btnTitle))
                        {
                            CorePlugin.SetLocalBarrierReady(!myReady);
                        }
                    }
                }

                bool myAfk = net.IsHost ? rules.HostAfkDelegated : rules.GuestAfkDelegated;
                if (myAfk)
                {
                    GUILayout.Label("<color=#ffd166>Режим AFK активен: напарник может ходить за вас</color>");
                }
            }

            GUILayout.EndVertical();
            GUILayout.EndArea();
        }

        private void DrawActiveVoteBanner()
        {
            var vote = CorePlugin.Votes.ActiveVote;
            if (vote == null || !vote.IsVotingMode || !CorePlugin.Net.IsPartnerConnected) return;

            float w = 440f;
            Rect area = new Rect((Screen.width - w) * 0.5f, 14f, w, 115f);
            GUILayout.BeginArea(area);
            GUILayout.BeginVertical(_hudBoxStyle);

            GUILayout.Label($"<b>ГОЛОСОВАНИЕ ({vote.Category})</b> — осталось <b>{Mathf.CeilToInt(vote.RemainingSeconds)} с</b> (при 1:1 — монетка 50/50)");
            string hVote = vote.HostChoice.HasValue ? $"#{vote.HostChoice.Value + 1}" : "…";
            string gVote = vote.GuestChoice.HasValue ? $"#{vote.GuestChoice.Value + 1}" : "…";
            GUILayout.Label($"Голос Хоста: <b>{hVote}</b>   |   Голос Гостя: <b>{gVote}</b>");

            GUILayout.BeginHorizontal();
            int maxBtns = Mathf.Min(vote.OptionCount, 4);
            for (int i = 0; i < maxBtns; i++)
            {
                int idx = i;
                if (GUILayout.Button($"Вариант #{idx + 1}"))
                {
                    CorePlugin.SubmitHudVoteClick(vote.Category, idx);
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
            GUILayout.EndArea();
        }

        private void DrawHostSpendApprovalBanner()
        {
            if (!CorePlugin.Net.IsHost || !CorePlugin.Net.IsPartnerConnected) return;
            var pending = CorePlugin.SpendQueue.PendingRequests.FirstOrDefault();
            if (pending == null) return;

            float w = 470f;
            Rect area = new Rect((Screen.width - w) * 0.5f, 136f, w, 90f);
            GUILayout.BeginArea(area);
            GUILayout.BeginVertical(_hudBoxStyle);

            GUILayout.Label($"<b>Запрос на трату от {CorePlugin.Net.PartnerName}:</b> {pending.DisplayText} ({pending.CostAmount} {pending.CurrencyLabel})");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("✓ Разрешить"))
            {
                CorePlugin.ResolveGuestSpendRequest(pending.RequestId, approved: true);
            }
            if (GUILayout.Button("✕ Отклонить"))
            {
                CorePlugin.ResolveGuestSpendRequest(pending.RequestId, approved: false);
            }
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
            GUILayout.EndArea();
        }

        private void DrawToasts()
        {
            if (_toasts.Count == 0) return;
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
            GUILayout.BeginHorizontal();
            if (GUILayout.Toggle(_selectedTab == 0, "1. Подключение (Radmin VPN)", "Button")) _selectedTab = 0;
            if (GUILayout.Toggle(_selectedTab == 1, "2. Правила, Руль и AFK", "Button")) _selectedTab = 1;
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);

            if (_selectedTab == 0)
            {
                DrawConnectionTab();
            }
            else
            {
                DrawRulesAndControlsTab();
            }

            GUI.DragWindow(new Rect(0f, 0f, 10000f, 26f));
        }

        private void DrawConnectionTab()
        {
            var net = CorePlugin.Net;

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

            GUILayout.Space(8f);
            GUILayout.Label("Подсказка: на любых выборах (развилки, события, товары, навыки, цели в бою) правая кнопка мыши (ПКМ) ставит пинг напарнику.");
        }

        private void DrawRulesAndControlsTab()
        {
            var net = CorePlugin.Net;
            var rules = CorePlugin.Rules;
            bool canEditRules = !net.IsGuest; // Offline or Host can configure rules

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

            if (net.IsHost && net.IsPartnerConnected)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Мягкий JSON-ресинк (без выхода в меню)"))
                {
                    CorePlugin.SoftResync.BroadcastAuthoritativeSoftPatch("manual-f8");
                    PushToast("Мягкий JSON-ресинк отправлен Гостю");
                }
                if (GUILayout.Button("Полная перезаливка сейва"))
                {
                    CorePlugin.Checkpoints.RequestHostCheckpointTransfer("manual-full-resync");
                }
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(10f);
            GUILayout.Label(canEditRules
                ? "Правила сессии (управляет Хост, синхронизируются мгновенно)"
                : "Текущие правила сессии (установлены Хостом)", _headerStyle);

            GUI.enabled = canEditRules;

            bool newForkVote = GUILayout.Toggle(rules.ForkVotingEnabled,
                " Голосование на развилках дорог (Выкл = решает Хост; Вкл = ЛКМ-голоса + монетка 50/50)");
            bool newEncVote = GUILayout.Toggle(rules.EncounterVotingEnabled,
                " Голосование в событиях в пути (страждущие, логова, выбор региона, отступление)");
            bool newApproval = GUILayout.Toggle(rules.RequireApprovalForGuestSpend,
                " Покупки в Лавке и трата очков Мастерства гостем — только с одобрения Хоста");

            GUILayout.BeginHorizontal();
            GUILayout.Label($"Таймер голосования до монетки 50/50: {rules.VoteTimeoutSeconds} сек", GUILayout.Width(310f));
            int newTimeout = rules.VoteTimeoutSeconds;
            if (GUILayout.Button("-5 с", GUILayout.Width(55f))) newTimeout = Mathf.Max(5, newTimeout - 5);
            if (GUILayout.Button("+5 с", GUILayout.Width(55f))) newTimeout = Mathf.Min(120, newTimeout + 5);
            GUILayout.EndHorizontal();

            GUILayout.Label($"Слоты героев Гостя на Перекрёстке: #{rules.GuestHeroSlots[0] + 1} и #{rules.GuestHeroSlots[1] + 1}");
            GUILayout.BeginHorizontal();
            int[] newSlots = rules.GuestHeroSlots;
            if (GUILayout.Button("Гостю: 3 и 4")) newSlots = new[] { 2, 3 };
            if (GUILayout.Button("Гостю: 1 и 2")) newSlots = new[] { 0, 1 };
            if (GUILayout.Button("Гостю: 1 и 3")) newSlots = new[] { 0, 2 };
            if (GUILayout.Button("Гостю: 2 и 4")) newSlots = new[] { 1, 3 };
            GUILayout.EndHorizontal();

            GUI.enabled = true;

            if (canEditRules && (newForkVote != rules.ForkVotingEnabled
                || newEncVote != rules.EncounterVotingEnabled
                || newApproval != rules.RequireApprovalForGuestSpend
                || newTimeout != rules.VoteTimeoutSeconds
                || newSlots[0] != rules.GuestHeroSlots[0]
                || newSlots[1] != rules.GuestHeroSlots[1]))
            {
                rules.ForkVotingEnabled = newForkVote;
                rules.EncounterVotingEnabled = newEncVote;
                rules.RequireApprovalForGuestSpend = newApproval;
                rules.VoteTimeoutSeconds = newTimeout;
                rules.GuestHeroSlots = newSlots;
                rules.Normalize();
                CorePlugin.Settings.SaveRulesToConfig(rules);
                CorePlugin.BroadcastSessionRules();
            }

            GUILayout.Space(8f);
            bool showHud = GUILayout.Toggle(CorePlugin.Settings.ShowHudOverlay.Value, " Показывать компактный HUD-оверлей в углу экрана");
            if (showHud != CorePlugin.Settings.ShowHudOverlay.Value)
            {
                CorePlugin.Settings.ShowHudOverlay.Value = showHud;
            }
        }
    }
}
