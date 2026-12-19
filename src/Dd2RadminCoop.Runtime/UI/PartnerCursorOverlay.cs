using System;
using Assets.Code.Campaign;
using Assets.Code.Game;
using Assets.Code.Map.Minimap;
using Assets.Code.UI;
using Assets.Code.UI.Canvases;
using Assets.Code.UI.Controllers;
using Assets.Code.UI.Managers;
using Assets.Code.UI.Screens;
using Assets.Code.UI.Widgets;
using Assets.Code.Utils;
using HarmonyLib;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Plugin.Sync.Core;

namespace Dd2RadminCoop.Plugin.UI
{
    /// <summary>
    /// Streams local mouse pointer position, active open tab icon, and window focus state at ~18 Hz (Sequenced)
    /// and renders the partner's DD2-styled gothic pointer with an attached nameplate/status badge.
    /// </summary>
    public sealed class PartnerCursorOverlay
    {
        private const float SendIntervalSeconds = 0.055f;
        private const float ContextScanIntervalSeconds = 0.22f;
        private const float MissingComponentRescanCooldown = 1.25f;
        private const float MovementDeadzone = 0.002f;
        private const float IdleFadeStartSeconds = 4.0f;

        private static readonly AccessTools.FieldRef<HeroSelectBhv, bool> HeroSelectPathPanelOpenRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, bool>("m_pathPanelOpen");

        private static readonly AccessTools.FieldRef<HeroSelectBhv, bool> HeroSelectLoadoutPanelOpenRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, bool>("m_partyLoadoutOpen");

        private struct CachedBhv<T> where T : MonoBehaviour
        {
            private T _instance;
            private float _nextFindAllowedAt;

            public T Get(float now)
            {
                if (_instance != null) return _instance;
                if (now < _nextFindAllowedAt) return null;
                _nextFindAllowedAt = now + MissingComponentRescanCooldown;
                try
                {
                    _instance = UnityEngine.Object.FindObjectOfType<T>();
                }
                catch
                {
                    _instance = null;
                }
                return _instance;
            }

            public bool IsActive(float now)
            {
                T inst = Get(now);
                return inst != null && inst.isActiveAndEnabled && inst.gameObject.activeInHierarchy;
            }

            public void Clear()
            {
                _instance = null;
                _nextFindAllowedAt = 0f;
            }
        }

        private readonly CoopNetworkTransport _net;
        private readonly Func<bool> _isEnabledLocally;
        private readonly Func<bool> _isCoopMenuOpen;

        private uint _sendSeq;
        private float _nextSendTime;
        private float _nextContextScanTime;
        private float _lastSentX = -1f;
        private float _lastSentY = -1f;
        private UiContextIcon _cachedLocalContext = UiContextIcon.None;
        private bool _cachedLocalOverlayOpen;
        private UiContextIcon _lastSentContext = UiContextIcon.None;
        private bool _lastSentOverlayOpen;
        private bool _lastSentWindowFocused = true;
        private float _lastForceHeartbeatTime;

        private bool _hasRemote;
        private uint _lastRecvSeq;
        private byte _remotePeerId;
        private Vector2 _remoteTargetNorm = new Vector2(0.5f, 0.5f);
        private Vector2 _remoteCurrentNorm = new Vector2(0.5f, 0.5f);
        private UiContextIcon _remoteContext = UiContextIcon.None;
        private bool _remoteLocalOverlayOpen;
        private bool _remoteWindowFocused = true;
        private float _remoteLastMovedAt;
        private float _remoteLastPacketAt;

        // Cached display string so DrawOnGui() allocates 0 strings per frame
        private string _cachedBadgePartnerName;
        private UiContextIcon _cachedBadgeContext = (UiContextIcon)255;
        private bool _cachedBadgeFocused = true;
        private string _cachedDisplayText = string.Empty;
        private GUIContent _cachedDisplayContent;
        private float _cachedDisplayWidth = 88f;

        // Cached scene UI component references
        private CachedBhv<PauseMenuUiControllerBhv> _pauseMenu;
        private CachedBhv<AcademicViewUiBhv> _academicView;
        private CachedBhv<MinimapMgrBhv> _minimap;
        private CachedBhv<AltarClassSubScreenBhv> _altarClass;
        private CachedBhv<AltarItemSubScreenBhv> _altarItems;
        private CachedBhv<AltarGeneralSubScreenBhv> _altarGeneral;
        private CachedBhv<AltarCosmeticSubScreenBhv> _altarCosmetic;
        private CachedBhv<AltarMemorySubScreenBhv> _altarMemory;
        private CachedBhv<AltarOptionsSubscreenBhv> _altarOptions;
        private CachedBhv<HeroSelectBhv> _heroSelect;
        private CachedBhv<InnUpgradeSkillsBhv> _innTrainer;
        private CachedBhv<HospitalScreenBhv> _hospital;
        private CachedBhv<InnStoreUiBhv> _innStore;
        private CachedBhv<StoreUiBhv> _store;
        private CachedBhv<SubScreenBiomeChoiceBhv> _biomeChoice;

        private Texture2D _hostArrowTex;
        private Texture2D _guestArrowTex;
        private Texture2D _hostPlateTex;
        private Texture2D _guestPlateTex;
        private Texture2D _unfocusedPlateTex;
        private GUIStyle _hostBadgeStyle;
        private GUIStyle _guestBadgeStyle;
        private GUIStyle _unfocusedBadgeStyle;

        public PartnerCursorOverlay(
            CoopNetworkTransport net,
            Func<bool> isEnabledLocally,
            Func<bool> isCoopMenuOpen)
        {
            _net = net;
            _isEnabledLocally = isEnabledLocally;
            _isCoopMenuOpen = isCoopMenuOpen;
        }

        public void OnModeChanged()
        {
            ClearSceneCaches();
            _nextContextScanTime = 0f;
        }

        public void Reset()
        {
            _hasRemote = false;
            _lastRecvSeq = 0;
            _remoteContext = UiContextIcon.None;
            _remoteLocalOverlayOpen = false;
            _remoteWindowFocused = true;
            ClearSceneCaches();
        }

        public void DisposeResources()
        {
            DestroyTex(ref _hostArrowTex);
            DestroyTex(ref _guestArrowTex);
            DestroyTex(ref _hostPlateTex);
            DestroyTex(ref _guestPlateTex);
            DestroyTex(ref _unfocusedPlateTex);
        }

        private static void DestroyTex(ref Texture2D tex)
        {
            if (tex != null)
            {
                UnityEngine.Object.Destroy(tex);
                tex = null;
            }
        }

        private void ClearSceneCaches()
        {
            _pauseMenu.Clear();
            _academicView.Clear();
            _minimap.Clear();
            _altarClass.Clear();
            _altarItems.Clear();
            _altarGeneral.Clear();
            _altarCosmetic.Clear();
            _altarMemory.Clear();
            _altarOptions.Clear();
            _heroSelect.Clear();
            _innTrainer.Clear();
            _hospital.Clear();
            _innStore.Clear();
            _store.Clear();
            _biomeChoice.Clear();
        }

        public void Tick(GameModeType mode)
        {
            if (!_net.IsPartnerConnected)
            {
                _hasRemote = false;
                return;
            }

            float now = Time.unscaledTime;

            if (_hasRemote)
            {
                float lerpAlpha = Mathf.Clamp01(Time.unscaledDeltaTime * 22f);
                _remoteCurrentNorm = Vector2.Lerp(_remoteCurrentNorm, _remoteTargetNorm, lerpAlpha);
            }

            if (now >= _nextContextScanTime)
            {
                _nextContextScanTime = now + ContextScanIntervalSeconds;
                DetectLocalUiContext(mode, out _cachedLocalContext, out _cachedLocalOverlayOpen);
            }

            if (now < _nextSendTime) return;
            _nextSendTime = now + SendIntervalSeconds;

            bool localFocused = Application.isFocused;
            Vector2 mouse = CoopInput.GetMousePosition();
            float normX = Mathf.Clamp01(mouse.x / Mathf.Max(1f, Screen.width));
            float normY = Mathf.Clamp01(1f - (mouse.y / Mathf.Max(1f, Screen.height)));

            bool moved = Mathf.Abs(normX - _lastSentX) >= MovementDeadzone || Mathf.Abs(normY - _lastSentY) >= MovementDeadzone;
            bool contextChanged = _cachedLocalContext != _lastSentContext
                || _cachedLocalOverlayOpen != _lastSentOverlayOpen
                || localFocused != _lastSentWindowFocused;
            bool heartbeatDue = now - _lastForceHeartbeatTime >= 0.75f;

            if (!moved && !contextChanged && !heartbeatDue) return;

            _lastSentX = normX;
            _lastSentY = normY;
            _lastSentContext = _cachedLocalContext;
            _lastSentOverlayOpen = _cachedLocalOverlayOpen;
            _lastSentWindowFocused = localFocused;
            _lastForceHeartbeatTime = now;

            _net.SendSequencedCursor(new CursorTelemetryPacket
            {
                Sequence = ++_sendSeq,
                SenderPeerId = _net.LocalPeerId,
                NormX = normX,
                NormY = normY,
                ActiveContext = _cachedLocalContext,
                IsLocalOverlayOpen = _cachedLocalOverlayOpen,
                IsWindowFocused = localFocused
            });
        }

        public void OnTelemetryReceived(CursorTelemetryPacket pkt)
        {
            if (pkt.Sequence <= _lastRecvSeq && _lastRecvSeq - pkt.Sequence < 100000)
            {
                return;
            }

            _lastRecvSeq = pkt.Sequence;
            _remotePeerId = pkt.SenderPeerId;

            Vector2 incoming = new Vector2(Mathf.Clamp01(pkt.NormX), Mathf.Clamp01(pkt.NormY));
            if (!_hasRemote)
            {
                _remoteCurrentNorm = incoming;
                _hasRemote = true;
            }

            if (Vector2.Distance(incoming, _remoteTargetNorm) >= MovementDeadzone
                || pkt.ActiveContext != _remoteContext
                || pkt.IsWindowFocused != _remoteWindowFocused)
            {
                _remoteLastMovedAt = Time.unscaledTime;
            }

            _remoteTargetNorm = incoming;
            _remoteContext = pkt.ActiveContext;
            _remoteLocalOverlayOpen = pkt.IsLocalOverlayOpen;
            _remoteWindowFocused = pkt.IsWindowFocused;
            _remoteLastPacketAt = Time.unscaledTime;
        }

        public void DrawOnGui()
        {
            if (!_net.IsPartnerConnected || !_hasRemote) return;
            if (_isEnabledLocally != null && !_isEnabledLocally()) return;
            if (Time.unscaledTime - _remoteLastPacketAt > 12f) return;

            if (Event.current != null && Event.current.type != EventType.Repaint) return;

            EnsureAssets();

            float idleSeconds = Time.unscaledTime - _remoteLastMovedAt;
            float baseAlpha = !_remoteWindowFocused
                ? 0.78f
                : (_remoteLocalOverlayOpen ? 0.56f : 0.96f);

            if (idleSeconds > IdleFadeStartSeconds)
            {
                float fadeT = Mathf.Clamp01((idleSeconds - IdleFadeStartSeconds) / 1.8f);
                float minAlpha = !_remoteWindowFocused ? 0.58f : 0.28f;
                baseAlpha = Mathf.Lerp(baseAlpha, minAlpha, fadeT);
            }

            float px = _remoteCurrentNorm.x * Screen.width;
            float py = _remoteCurrentNorm.y * Screen.height;

            Color prevColor = GUI.color;
            GUI.color = new Color(1f, 1f, 1f, baseAlpha);

            Texture2D arrowTex = _remotePeerId == SessionRules.HostPeerId ? _hostArrowTex : _guestArrowTex;
            // Offset by -2px so the sharp gothic tip aligns precisely with the true pointer hotspot
            GUI.DrawTexture(new Rect(px - 2f, py - 2f, 28f, 28f), arrowTex);

            GUIStyle activeStyle = !_remoteWindowFocused
                ? _unfocusedBadgeStyle
                : (_remotePeerId == SessionRules.HostPeerId ? _hostBadgeStyle : _guestBadgeStyle);

            string partnerName = string.IsNullOrWhiteSpace(_net.PartnerName) ? "Напарник" : _net.PartnerName;
            if (!string.Equals(_cachedBadgePartnerName, partnerName, StringComparison.Ordinal)
                || _cachedBadgeContext != _remoteContext
                || _cachedBadgeFocused != _remoteWindowFocused
                || _cachedDisplayContent == null)
            {
                _cachedBadgePartnerName = partnerName;
                _cachedBadgeContext = _remoteContext;
                _cachedBadgeFocused = _remoteWindowFocused;

                string tabLabel = FormatContextBadge(_remoteContext);
                string nameCol = _remotePeerId == SessionRules.HostPeerId ? "#f2d694" : "#9adcf7";

                if (!_remoteWindowFocused)
                {
                    _cachedDisplayText = string.IsNullOrEmpty(tabLabel)
                        ? $"<color={nameCol}>{partnerName}</color>  <color=#e09168>[не в окне]</color>"
                        : $"<color={nameCol}>{partnerName}</color>  <color=#e09168>[не в окне · {tabLabel}]</color>";
                }
                else
                {
                    _cachedDisplayText = string.IsNullOrEmpty(tabLabel)
                        ? $"<color={nameCol}>{partnerName}</color>"
                        : $"<color={nameCol}>{partnerName}</color>  <color=#c7bca8>[{tabLabel}]</color>";
                }

                _cachedDisplayContent = new GUIContent(_cachedDisplayText);
                Vector2 measured = activeStyle.CalcSize(_cachedDisplayContent);
                _cachedDisplayWidth = Mathf.Clamp(measured.x + 10f, 76f, 340f);
            }

            float tagX = Mathf.Clamp(px + 22f, 6f, Mathf.Max(6f, Screen.width - _cachedDisplayWidth - 8f));
            float tagY = Mathf.Clamp(py + 18f, 6f, Mathf.Max(6f, Screen.height - 30f));

            GUI.Box(new Rect(tagX, tagY, _cachedDisplayWidth, 24f), _cachedDisplayContent, activeStyle);

            GUI.color = prevColor;
        }

        private void DetectLocalUiContext(GameModeType mode, out UiContextIcon icon, out bool isLocalOverlay)
        {
            icon = UiContextIcon.None;
            isLocalOverlay = false;

            if (_isCoopMenuOpen != null && _isCoopMenuOpen())
            {
                icon = UiContextIcon.CoopMenu;
                isLocalOverlay = true;
                return;
            }

            float now = Time.unscaledTime;

            if (_pauseMenu.IsActive(now))
            {
                icon = UiContextIcon.PauseMenu;
                isLocalOverlay = true;
                return;
            }

            try
            {
                var academic = _academicView.Get(now);
                if (academic != null && academic.IsActive)
                {
                    icon = UiContextIcon.AcademicView;
                    isLocalOverlay = true;
                    return;
                }
            }
            catch
            {
            }

            bool isDriving = mode == GameModeType.DRIVING;

            if (SingletonMonoBehaviour<CommonUiBhv>.HasInstance(false))
            {
                var cui = SingletonMonoBehaviour<CommonUiBhv>.Instance;
                if (cui != null)
                {
                    if (cui.IsCharacterSheetOpen)
                    {
                        icon = UiContextIcon.CharacterSheet;
                        isLocalOverlay = isDriving;
                        return;
                    }
                    if (cui.IsInventoryActive)
                    {
                        icon = UiContextIcon.Inventory;
                        isLocalOverlay = isDriving;
                        return;
                    }
                    if (cui.IsStageCoachSheetActive)
                    {
                        icon = UiContextIcon.Stagecoach;
                        isLocalOverlay = isDriving;
                        return;
                    }
                }
            }

            if (isDriving)
            {
                try
                {
                    var minimap = _minimap.Get(now);
                    if (minimap != null && minimap.IsShowing)
                    {
                        icon = UiContextIcon.RoadMap;
                        isLocalOverlay = true;
                        return;
                    }
                }
                catch
                {
                }
            }

            if (mode == GameModeType.ALTAR_OF_HOPE)
            {
                if (_altarOptions.IsActive(now)) { icon = UiContextIcon.AltarOptions; return; }
                if (_altarClass.IsActive(now)) { icon = UiContextIcon.AltarClass; return; }
                if (_altarItems.IsActive(now)) { icon = UiContextIcon.AltarItems; return; }
                if (_altarGeneral.IsActive(now)) { icon = UiContextIcon.AltarGeneral; return; }
                if (_altarCosmetic.IsActive(now)) { icon = UiContextIcon.AltarCosmetic; return; }
                if (_altarMemory.IsActive(now)) { icon = UiContextIcon.AltarMemory; return; }
            }
            else if (mode == GameModeType.HERO_SELECT)
            {
                try
                {
                    var hs = _heroSelect.Get(now);
                    if (hs != null && hs.isActiveAndEnabled)
                    {
                        if (HeroSelectPathPanelOpenRef(hs)) { icon = UiContextIcon.CrossroadsPath; return; }
                        if (HeroSelectLoadoutPanelOpenRef(hs)) { icon = UiContextIcon.CrossroadsLoadout; return; }
                    }
                }
                catch
                {
                }
            }
            else if (mode == GameModeType.INN || mode == GameModeType.EMBARK)
            {
                if (_innTrainer.IsActive(now)) { icon = UiContextIcon.InnTrainer; return; }
                if (_hospital.IsActive(now)) { icon = UiContextIcon.InnHospital; return; }
                if (_innStore.IsActive(now) || _store.IsActive(now)) { icon = UiContextIcon.InnStore; return; }
                if (_biomeChoice.IsActive(now)) { icon = UiContextIcon.InnBiomeMap; return; }
            }
            else if (isDriving)
            {
                if (_hospital.IsActive(now)) { icon = UiContextIcon.InnHospital; return; }
                if (_store.IsActive(now)) { icon = UiContextIcon.InnStore; return; }
            }
        }

        private static string FormatContextBadge(UiContextIcon icon)
        {
            return icon switch
            {
                UiContextIcon.CoopMenu => "F8",
                UiContextIcon.PauseMenu => "Esc",
                UiContextIcon.RoadMap => "Карта",
                UiContextIcon.CharacterSheet => "Герой",
                UiContextIcon.Inventory => "Инв.",
                UiContextIcon.Stagecoach => "Дилижанс",
                UiContextIcon.AltarClass => "Герои",
                UiContextIcon.AltarItems => "Предметы",
                UiContextIcon.AltarGeneral => "Алтарь",
                UiContextIcon.AltarCosmetic => "Облик",
                UiContextIcon.AltarMemory => "Память",
                UiContextIcon.AltarOptions => "Подпруда",
                UiContextIcon.CrossroadsPath => "Путь",
                UiContextIcon.CrossroadsLoadout => "Отряды",
                UiContextIcon.InnStore => "Лавка",
                UiContextIcon.InnTrainer => "Тренер",
                UiContextIcon.InnHospital => "Госпиталь",
                UiContextIcon.InnBiomeMap => "Регион",
                UiContextIcon.AcademicView => "Осмотр",
                _ => string.Empty
            };
        }

        private void EnsureAssets()
        {
            if (_hostArrowTex == null)
            {
                // DD2 Tarnished Torch-Gold & Forged Brass gothic pointer
                _hostArrowTex = BuildGothicCursorTexture(
                    ink: new Color(0.05f, 0.04f, 0.03f, 1f),
                    lightFacet: new Color(0.92f, 0.74f, 0.36f, 1f),
                    darkFacet: new Color(0.56f, 0.39f, 0.14f, 1f),
                    specularRidge: new Color(1.00f, 0.94f, 0.74f, 1f),
                    guardMetal: new Color(0.28f, 0.22f, 0.16f, 1f),
                    gemCore: new Color(1.00f, 0.62f, 0.16f, 1f));
            }
            if (_guestArrowTex == null)
            {
                // DD2 Spectral Steel & Arcane Ice gothic pointer
                _guestArrowTex = BuildGothicCursorTexture(
                    ink: new Color(0.03f, 0.05f, 0.07f, 1f),
                    lightFacet: new Color(0.54f, 0.84f, 0.96f, 1f),
                    darkFacet: new Color(0.22f, 0.46f, 0.62f, 1f),
                    specularRidge: new Color(0.86f, 0.97f, 1.00f, 1f),
                    guardMetal: new Color(0.16f, 0.23f, 0.28f, 1f),
                    gemCore: new Color(0.32f, 0.88f, 1.00f, 1f));
            }

            if (_hostPlateTex == null)
            {
                _hostPlateTex = BuildGothicPlateTexture(
                    borderTrim: new Color(0.76f, 0.58f, 0.26f, 0.95f),
                    cornerRivet: new Color(0.98f, 0.84f, 0.50f, 1f));
            }
            if (_guestPlateTex == null)
            {
                _guestPlateTex = BuildGothicPlateTexture(
                    borderTrim: new Color(0.34f, 0.68f, 0.86f, 0.95f),
                    cornerRivet: new Color(0.72f, 0.92f, 1.00f, 1f));
            }
            if (_unfocusedPlateTex == null)
            {
                _unfocusedPlateTex = BuildGothicPlateTexture(
                    borderTrim: new Color(0.68f, 0.38f, 0.26f, 0.92f),
                    cornerRivet: new Color(0.90f, 0.56f, 0.38f, 1f));
            }

            if (_hostBadgeStyle == null) _hostBadgeStyle = CreateBadgeStyle(_hostPlateTex);
            if (_guestBadgeStyle == null) _guestBadgeStyle = CreateBadgeStyle(_guestPlateTex);
            if (_unfocusedBadgeStyle == null) _unfocusedBadgeStyle = CreateBadgeStyle(_unfocusedPlateTex);
        }

        private static GUIStyle CreateBadgeStyle(Texture2D plateTex)
        {
            var style = new GUIStyle(GUI.skin.box)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                richText = true,
                border = new RectOffset(5, 5, 5, 5),
                padding = new RectOffset(8, 8, 2, 2),
                wordWrap = false
            };
            style.normal.background = plateTex;
            style.normal.textColor = new Color(0.94f, 0.89f, 0.78f, 1f);
            return style;
        }

        /// <summary>
        /// Draws a 32x32 hand-inked gothic spearhead/gauntlet cursor inspired by Darkest Dungeon II's Iron Crown UI:
        /// sharp top-left tip, heavy ink contour, soft drop shadow, split light/dark metallic bevel facets,
        /// flared wrought-iron crossguard, and glowing pommel gem.
        /// </summary>
        private static Texture2D BuildGothicCursorTexture(
            Color ink,
            Color lightFacet,
            Color darkFacet,
            Color specularRidge,
            Color guardMetal,
            Color gemCore)
        {
            // Legend:
            // '.' = transparent, 'S' = soft ink shadow, 'K' = heavy black ink outline
            // 'H' = specular ridge, 'L' = sunlit upper-left facet, 'D' = shaded lower-right facet
            // 'G' = wrought-iron gothic crossguard/hilt, 'J' = glowing pommel jewel
            string[] art =
            {
                "................................",
                ".KK.............................",
                ".KHK............................",
                ".KHLK...........................",
                ".KLLHK..........................",
                ".KLLLHK.........................",
                ".KLLLLHK........................",
                ".KLLLLLHK.......................",
                ".KLLLLLDHK......................",
                ".KLLLLLDDHK.....................",
                ".KLLLLLLDDHK....................",
                ".KLLLLLLDDDHK...................",
                ".KLLLLLLLDDDHK..................",
                ".KLLLLLLLLDDDHK.................",
                ".KLLLLLLLLDDDDHK................",
                ".KLLLLLLLLDDDDDHK...............",
                ".KLLLLLKKKDDDDDDHK..............",
                ".KLLLLK..KDDDDDDDHK.............",
                ".KLLLK...KGGDDDDDDKK............",
                ".KLLK.....KGGKKDDDDK............",
                ".KLK......KGJGK.KKKK............",
                ".KK.......KGGGK.................",
                "..........KGGK..................",
                "..........KGK...................",
                "...........KK...................",
                "................................",
                "................................",
                "................................",
                "................................",
                "................................",
                "................................",
                "................................"
            };

            const int size = 32;
            var pixels = new Color[size * size];
            Color clear = new Color(0f, 0f, 0f, 0f);
            Color shadow = new Color(0f, 0f, 0f, 0.42f);

            // Pass 1: subtle 2px offset ink drop shadow for crisp visibility over light or dark scenes
            for (int y = 0; y < size; y++)
            {
                string row = art[y];
                for (int x = 0; x < size; x++)
                {
                    if (row[x] == '.') continue;
                    int sx = x + 2;
                    int sy = y + 2;
                    if (sx < size && sy < size)
                    {
                        int texY = size - 1 - sy;
                        pixels[texY * size + sx] = shadow;
                    }
                }
            }

            // Pass 2: main gothic inked cursor body
            for (int y = 0; y < size; y++)
            {
                string row = art[y];
                int texY = size - 1 - y;
                for (int x = 0; x < size; x++)
                {
                    char c = row[x];
                    if (c == '.') continue;

                    Color col = c switch
                    {
                        'K' => ink,
                        'H' => specularRidge,
                        'L' => lightFacet,
                        'D' => darkFacet,
                        'G' => guardMetal,
                        'J' => gemCore,
                        _ => clear
                    };
                    pixels[texY * size + x] = col;
                }
            }

            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            tex.SetPixels(pixels);
            tex.Apply();
            return tex;
        }

        /// <summary>
        /// Builds a 9-sliced dark obsidian-parchment gothic plate texture with double ink/metallic borders and corner rivets.
        /// </summary>
        private static Texture2D BuildGothicPlateTexture(Color borderTrim, Color cornerRivet)
        {
            const int size = 24;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };

            Color outerInk = new Color(0.03f, 0.02f, 0.02f, 0.96f);
            Color innerInk = new Color(0.06f, 0.05f, 0.04f, 0.95f);

            for (int y = 0; y < size; y++)
            {
                float t = (float)y / (size - 1);
                // Unity texture y=0 is bottom -> darker at bottom, slightly warmer charcoal near top
                Color bgGrad = Color.Lerp(
                    new Color(0.05f, 0.04f, 0.04f, 0.92f),
                    new Color(0.12f, 0.10f, 0.09f, 0.92f),
                    t);

                for (int x = 0; x < size; x++)
                {
                    bool isCorner = (x == 0 || x == size - 1) && (y == 0 || y == size - 1);
                    if (isCorner)
                    {
                        tex.SetPixel(x, y, new Color(0f, 0f, 0f, 0f)); // chamfered gothic corners
                        continue;
                    }

                    bool isOuter = x == 0 || x == size - 1 || y == 0 || y == size - 1;
                    bool isTrim = x == 1 || x == size - 2 || y == 1 || y == size - 2;
                    bool isInnerInk = x == 2 || x == size - 3 || y == 2 || y == size - 3;
                    bool isRivet = (x == 2 || x == size - 3) && (y == 2 || y == size - 3);

                    if (isOuter) tex.SetPixel(x, y, outerInk);
                    else if (isRivet) tex.SetPixel(x, y, cornerRivet);
                    else if (isTrim) tex.SetPixel(x, y, borderTrim);
                    else if (isInnerInk) tex.SetPixel(x, y, innerInk);
                    else tex.SetPixel(x, y, bgGrad);
                }
            }

            tex.Apply();
            return tex;
        }
    }
}
