using System;
using Assets.Code.Game;
using Assets.Code.Map.Minimap;
using Assets.Code.UI;
using Assets.Code.UI.Canvases;
using Assets.Code.UI.Controllers;
using Assets.Code.UI.Managers;
using Assets.Code.UI.Screens;
using Assets.Code.UI.Widgets;
using Assets.Code.Utils;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Plugin.Sync.Core;

namespace Dd2RadminCoop.Plugin.UI
{
    /// <summary>
    /// Streams local mouse pointer position + active open tab icon at ~18 Hz (Sequenced)
    /// and renders the partner's pointer arrow with an attached tab badge.
    /// Pointer-only tracking (no click ripple spam).
    /// </summary>
    public sealed class PartnerCursorOverlay
    {
        private const float SendIntervalSeconds = 0.055f;
        private const float ContextScanIntervalSeconds = 0.22f;
        private const float MissingComponentRescanCooldown = 1.25f;
        private const float MovementDeadzone = 0.002f;
        private const float IdleFadeStartSeconds = 4.0f;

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
        private float _lastForceHeartbeatTime;

        private bool _hasRemote;
        private uint _lastRecvSeq;
        private byte _remotePeerId;
        private Vector2 _remoteTargetNorm = new Vector2(0.5f, 0.5f);
        private Vector2 _remoteCurrentNorm = new Vector2(0.5f, 0.5f);
        private UiContextIcon _remoteContext = UiContextIcon.None;
        private bool _remoteLocalOverlayOpen;
        private float _remoteLastMovedAt;
        private float _remoteLastPacketAt;

        // Cached display string so DrawOnGui() allocates 0 strings per frame
        private string _cachedBadgePartnerName;
        private UiContextIcon _cachedBadgeContext = (UiContextIcon)255;
        private string _cachedDisplayText = string.Empty;
        private float _cachedDisplayWidth = 82f;

        // Cached scene UI component references (avoids 10+ FindObjectOfType calls every 160ms!)
        private CachedBhv<PauseMenuUiControllerBhv> _pauseMenu;
        private CachedBhv<AcademicViewUiBhv> _academicView;
        private CachedBhv<MinimapMgrBhv> _minimap;
        private CachedBhv<AltarClassSubScreenBhv> _altarClass;
        private CachedBhv<AltarItemSubScreenBhv> _altarItems;
        private CachedBhv<AltarGeneralSubScreenBhv> _altarGeneral;
        private CachedBhv<AltarCosmeticSubScreenBhv> _altarCosmetic;
        private CachedBhv<AltarMemorySubScreenBhv> _altarMemory;
        private CachedBhv<InnUpgradeSkillsBhv> _innTrainer;
        private CachedBhv<HospitalScreenBhv> _hospital;
        private CachedBhv<InnStoreUiBhv> _innStore;
        private CachedBhv<StoreUiBhv> _store;
        private CachedBhv<SubScreenBiomeChoiceBhv> _biomeChoice;

        private Texture2D _hostArrowTex;
        private Texture2D _guestArrowTex;
        private Texture2D _badgeBgTex;
        private GUIStyle _nameStyle;
        private GUIStyle _tabBadgeStyle;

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
            ClearSceneCaches();
        }

        public void DisposeResources()
        {
            if (_hostArrowTex != null) { UnityEngine.Object.Destroy(_hostArrowTex); _hostArrowTex = null; }
            if (_guestArrowTex != null) { UnityEngine.Object.Destroy(_guestArrowTex); _guestArrowTex = null; }
            if (_badgeBgTex != null) { UnityEngine.Object.Destroy(_badgeBgTex); _badgeBgTex = null; }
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

            Vector2 mouse = CoopInput.GetMousePosition();
            float normX = Mathf.Clamp01(mouse.x / Mathf.Max(1f, Screen.width));
            float normY = Mathf.Clamp01(1f - (mouse.y / Mathf.Max(1f, Screen.height)));

            bool moved = Mathf.Abs(normX - _lastSentX) >= MovementDeadzone || Mathf.Abs(normY - _lastSentY) >= MovementDeadzone;
            bool contextChanged = _cachedLocalContext != _lastSentContext || _cachedLocalOverlayOpen != _lastSentOverlayOpen;
            bool heartbeatDue = now - _lastForceHeartbeatTime >= 0.75f;

            if (!moved && !contextChanged && !heartbeatDue) return;

            _lastSentX = normX;
            _lastSentY = normY;
            _lastSentContext = _cachedLocalContext;
            _lastSentOverlayOpen = _cachedLocalOverlayOpen;
            _lastForceHeartbeatTime = now;

            _net.SendSequencedCursor(new CursorTelemetryPacket
            {
                Sequence = ++_sendSeq,
                SenderPeerId = _net.LocalPeerId,
                NormX = normX,
                NormY = normY,
                ActiveContext = _cachedLocalContext,
                IsLocalOverlayOpen = _cachedLocalOverlayOpen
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

            if (Vector2.Distance(incoming, _remoteTargetNorm) >= MovementDeadzone || pkt.ActiveContext != _remoteContext)
            {
                _remoteLastMovedAt = Time.unscaledTime;
            }

            _remoteTargetNorm = incoming;
            _remoteContext = pkt.ActiveContext;
            _remoteLocalOverlayOpen = pkt.IsLocalOverlayOpen;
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
            float baseAlpha = _remoteLocalOverlayOpen ? 0.48f : 0.94f;
            if (idleSeconds > IdleFadeStartSeconds)
            {
                float fadeT = Mathf.Clamp01((idleSeconds - IdleFadeStartSeconds) / 1.5f);
                baseAlpha = Mathf.Lerp(baseAlpha, 0.25f, fadeT);
            }

            float px = _remoteCurrentNorm.x * Screen.width;
            float py = _remoteCurrentNorm.y * Screen.height;

            Color prevColor = GUI.color;
            GUI.color = new Color(1f, 1f, 1f, baseAlpha);

            Texture2D arrowTex = _remotePeerId == SessionRules.HostPeerId ? _hostArrowTex : _guestArrowTex;
            GUI.DrawTexture(new Rect(px, py, 24f, 24f), arrowTex);

            string partnerName = string.IsNullOrWhiteSpace(_net.PartnerName) ? "Напарник" : _net.PartnerName;
            if (!string.Equals(_cachedBadgePartnerName, partnerName, StringComparison.Ordinal) || _cachedBadgeContext != _remoteContext)
            {
                _cachedBadgePartnerName = partnerName;
                _cachedBadgeContext = _remoteContext;
                string tabLabel = FormatContextBadge(_remoteContext);
                _cachedDisplayText = string.IsNullOrEmpty(tabLabel)
                    ? partnerName
                    : $"{partnerName}  [{tabLabel}]";
                _cachedDisplayWidth = Mathf.Max(82f, _cachedDisplayText.Length * 7.2f + 16f);
            }

            float tagX = Mathf.Min(px + 20f, Screen.width - 170f);
            float tagY = Mathf.Min(py + 16f, Screen.height - 44f);

            Color prevBg = GUI.backgroundColor;
            GUI.backgroundColor = _remotePeerId == SessionRules.HostPeerId
                ? new Color(0.92f, 0.58f, 0.14f, baseAlpha)
                : new Color(0.20f, 0.72f, 0.96f, baseAlpha);

            GUI.Box(new Rect(tagX, tagY, _cachedDisplayWidth, 22f), _cachedDisplayText, _tabBadgeStyle);

            GUI.backgroundColor = prevBg;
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

            // O(1) singleton check for CharacterSheet / Inventory / Stagecoach (zero scene scans!)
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
                if (_altarClass.IsActive(now)) { icon = UiContextIcon.AltarClass; return; }
                if (_altarItems.IsActive(now)) { icon = UiContextIcon.AltarItems; return; }
                if (_altarGeneral.IsActive(now)) { icon = UiContextIcon.AltarGeneral; return; }
                if (_altarCosmetic.IsActive(now)) { icon = UiContextIcon.AltarCosmetic; return; }
                if (_altarMemory.IsActive(now)) { icon = UiContextIcon.AltarMemory; return; }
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
                _hostArrowTex = BuildArrowTexture(new Color(0.96f, 0.68f, 0.18f, 1f), new Color(0.08f, 0.06f, 0.04f, 1f));
            }
            if (_guestArrowTex == null)
            {
                _guestArrowTex = BuildArrowTexture(new Color(0.24f, 0.78f, 0.98f, 1f), new Color(0.04f, 0.08f, 0.12f, 1f));
            }
            if (_badgeBgTex == null)
            {
                _badgeBgTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                _badgeBgTex.SetPixel(0, 0, new Color(0.08f, 0.08f, 0.11f, 0.88f));
                _badgeBgTex.Apply();
                _badgeBgTex.hideFlags = HideFlags.HideAndDontSave;
            }
            if (_tabBadgeStyle == null)
            {
                _tabBadgeStyle = new GUIStyle(GUI.skin.box)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontSize = 12,
                    fontStyle = FontStyle.Bold,
                    padding = new RectOffset(6, 6, 2, 2),
                    wordWrap = false
                };
                _tabBadgeStyle.normal.background = _badgeBgTex;
                _tabBadgeStyle.normal.textColor = Color.white;
            }
            if (_nameStyle == null)
            {
                _nameStyle = new GUIStyle(GUI.skin.label)
                {
                    fontSize = 12,
                    fontStyle = FontStyle.Bold
                };
                _nameStyle.normal.textColor = Color.white;
            }
        }

        private static Texture2D BuildArrowTexture(Color fill, Color border)
        {
            // 16x16 crisp pointer cursor (Unity Texture2D row 0 is bottom, so flip Y when writing)
            string[] mask =
            {
                "B...............",
                "BB..............",
                "BFB.............",
                "BFFB............",
                "BFFFB...........",
                "BFFFFB..........",
                "BFFFFFB.........",
                "BFFFFFFB........",
                "BFFFFFFFB.......",
                "BFFFFFFFFB......",
                "BFFFFFBBBBB.....",
                "BFFBFFB.........",
                "BFBBFFB.........",
                "BB..BFFB........",
                "....BFFB........",
                ".....BB........."
            };

            const int size = 16;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };

            Color clear = new Color(0f, 0f, 0f, 0f);
            for (int y = 0; y < size; y++)
            {
                string row = mask[y];
                int texY = size - 1 - y;
                for (int x = 0; x < size; x++)
                {
                    char c = row[x];
                    tex.SetPixel(x, texY, c == 'F' ? fill : (c == 'B' ? border : clear));
                }
            }

            tex.Apply();
            return tex;
        }
    }
}
