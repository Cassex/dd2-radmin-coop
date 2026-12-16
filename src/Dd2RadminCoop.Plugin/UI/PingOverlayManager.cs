using System;
using System.Collections.Generic;
using System.Linq;
using Assets.Code.UI;
using Assets.Code.UI.Items;
using Assets.Code.UI.Story;
using Assets.Code.UI.Widgets;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;

namespace Dd2RadminCoop.Plugin.UI
{
    public sealed class ActiveVisualPing
    {
        public byte SenderPeerId;
        public string SenderName;
        public PingTargetKind Kind;
        public string Label;
        public int TargetIndex;
        public uint TargetActorGuid;
        public float NormScreenX;
        public float NormScreenY;
        public float ExpiresAt;
    }

    public sealed class PingOverlayManager
    {
        private const float PingLifetimeSeconds = 10f;

        private readonly CoopNetworkTransport _net;
        private readonly Action<string> _pushToast;
        private readonly Dictionary<byte, ActiveVisualPing> _pingsByPeer = new Dictionary<byte, ActiveVisualPing>();
        private GUIStyle _badgeStyle;

        public PingOverlayManager(CoopNetworkTransport net, Action<string> pushToast)
        {
            _net = net;
            _pushToast = pushToast;
        }

        public void ClearAll()
        {
            _pingsByPeer.Clear();
        }

        public void TickInput()
        {
            // Expire old pings
            foreach (byte key in _pingsByPeer.Keys.ToArray())
            {
                if (Time.unscaledTime >= _pingsByPeer[key].ExpiresAt)
                {
                    _pingsByPeer.Remove(key);
                }
            }

            if (!_net.IsPartnerConnected) return;
            if (!CoopInput.WasRightMousePressedThisFrame()) return; // Right Mouse Button (ПКМ)

            Vector2 mousePos2 = CoopInput.GetMousePosition();
            Vector3 mousePos = new Vector3(mousePos2.x, mousePos2.y, 0f);
            float normX = Mathf.Clamp01(mousePos.x / Mathf.Max(1f, Screen.width));
            float normY = Mathf.Clamp01(1f - (mousePos.y / Mathf.Max(1f, Screen.height)));

            if (TryDetectPingTarget(mousePos, out PingTargetKind kind, out string label, out int index, out uint actorGuid))
            {
                // Toggle off if right-clicking the exact same target within active window
                if (_pingsByPeer.TryGetValue(_net.LocalPeerId, out var prev)
                    && prev.Kind == kind && prev.TargetIndex == index && prev.TargetActorGuid == actorGuid
                    && Vector2.Distance(new Vector2(prev.NormScreenX, prev.NormScreenY), new Vector2(normX, normY)) < 0.06f)
                {
                    _pingsByPeer.Remove(_net.LocalPeerId);
                    _net.SendBulkOrPing(PacketType.PingMarker, new PingMarkerPacket
                    {
                        SenderPeerId = _net.LocalPeerId,
                        SenderName = _net.LocalPlayerName,
                        Clear = true
                    }.Write);
                    return;
                }

                string encodedKey = $"{normX:F4};{normY:F4};{label}";
                var localPing = new ActiveVisualPing
                {
                    SenderPeerId = _net.LocalPeerId,
                    SenderName = _net.LocalPlayerName,
                    Kind = kind,
                    Label = label,
                    TargetIndex = index,
                    TargetActorGuid = actorGuid,
                    NormScreenX = normX,
                    NormScreenY = normY,
                    ExpiresAt = Time.unscaledTime + PingLifetimeSeconds
                };
                _pingsByPeer[_net.LocalPeerId] = localPing;

                _net.SendBulkOrPing(PacketType.PingMarker, new PingMarkerPacket
                {
                    SenderPeerId = _net.LocalPeerId,
                    SenderName = _net.LocalPlayerName,
                    TargetKind = kind,
                    TargetKey = encodedKey,
                    TargetIndex = index,
                    TargetActorGuid = actorGuid,
                    Clear = false
                }.Write);
            }
        }

        public void OnRemotePingReceived(PingMarkerPacket pkt)
        {
            if (pkt == null) return;
            if (pkt.Clear)
            {
                _pingsByPeer.Remove(pkt.SenderPeerId);
                return;
            }

            float normX = 0.5f;
            float normY = 0.5f;
            string label = pkt.TargetKey ?? "Выбор";

            string[] parts = (pkt.TargetKey ?? string.Empty).Split(new[] { ';' }, 3);
            if (parts.Length == 3)
            {
                float.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out normX);
                float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out normY);
                label = parts[2];
            }

            // Try snapping coordinates to matching live UI element on local screen if present
            if (TryResolveLiveAnchorPosition(pkt.TargetKind, pkt.TargetIndex, pkt.TargetActorGuid, out Vector2 resolvedNorm))
            {
                normX = resolvedNorm.x;
                normY = resolvedNorm.y;
            }

            _pingsByPeer[pkt.SenderPeerId] = new ActiveVisualPing
            {
                SenderPeerId = pkt.SenderPeerId,
                SenderName = string.IsNullOrWhiteSpace(pkt.SenderName) ? "Напарник" : pkt.SenderName,
                Kind = pkt.TargetKind,
                Label = label,
                TargetIndex = pkt.TargetIndex,
                TargetActorGuid = pkt.TargetActorGuid,
                NormScreenX = normX,
                NormScreenY = normY,
                ExpiresAt = Time.unscaledTime + PingLifetimeSeconds
            };

            _pushToast($"[ПИНГ] {pkt.SenderName}: {label}");
        }

        public void DrawOnGui()
        {
            if (_pingsByPeer.Count == 0) return;

            if (_badgeStyle == null)
            {
                _badgeStyle = new GUIStyle(GUI.skin.box)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontSize = 14,
                    fontStyle = FontStyle.Bold,
                    wordWrap = false
                };
                _badgeStyle.normal.textColor = Color.white;
            }

            float pulse = 1.0f + 0.06f * Mathf.Sin(Time.unscaledTime * 7f);
            foreach (var kv in _pingsByPeer)
            {
                var p = kv.Value;
                float cx = p.NormScreenX * Screen.width;
                float cy = p.NormScreenY * Screen.height;
                string text = $"★ {p.SenderName}: {p.Label}";

                float width = Mathf.Max(150f, text.Length * 8.5f + 26f) * pulse;
                float height = 30f * pulse;
                Rect rect = new Rect(cx - width * 0.5f, Mathf.Max(8f, cy - height - 10f), width, height);

                Color prevBg = GUI.backgroundColor;
                GUI.backgroundColor = p.SenderPeerId == 0
                    ? new Color(0.92f, 0.55f, 0.12f, 0.94f)  // Host gold-amber badge
                    : new Color(0.18f, 0.72f, 0.95f, 0.94f); // Guest cyan-blue badge

                GUI.Box(rect, text, _badgeStyle);
                GUI.backgroundColor = prevBg;
            }
        }

        private static bool TryDetectPingTarget(Vector3 mousePos, out PingTargetKind kind, out string label, out int index, out uint actorGuid)
        {
            kind = PingTargetKind.MapNode;
            label = string.Empty;
            index = 0;
            actorGuid = 0;

            // 1) Raycast Unity UI hierarchy under cursor
            if (EventSystem.current != null)
            {
                var pointer = new PointerEventData(EventSystem.current) { position = mousePos };
                var hits = new List<RaycastResult>();
                EventSystem.current.RaycastAll(pointer, hits);

                foreach (var hit in hits)
                {
                    GameObject go = hit.gameObject;
                    if (go == null) continue;

                    var roadInd = go.GetComponentInParent<RoadIndicatorUIBhv>();
                    if (roadInd != null)
                    {
                        kind = PingTargetKind.RoadForkOption;
                        index = Traverse.Create(roadInd).Field("m_intersectionOptionIndex").GetValue<int>();
                        label = $"Развилка — путь #{index + 1}";
                        return true;
                    }

                    var storyBtn = go.GetComponentInParent<StoryChoiceButtonBhv>();
                    if (storyBtn != null)
                    {
                        var all = UnityEngine.Object.FindObjectsOfType<StoryChoiceButtonBhv>()
                            .OrderBy(b => b.transform.GetSiblingIndex()).ToArray();
                        kind = PingTargetKind.StoryChoice;
                        index = Math.Max(0, Array.IndexOf(all, storyBtn));
                        actorGuid = Traverse.Create(storyBtn).Field("m_ActorGuid").GetValue<uint>();
                        label = $"Выбор события #{index + 1}";
                        return true;
                    }

                    var shopItem = go.GetComponentInParent<StoreInventoryItemBhv>();
                    if (shopItem != null)
                    {
                        kind = PingTargetKind.ShopItem;
                        index = shopItem.ItemIndex;
                        label = $"Товар лавки #{index + 1}";
                        return true;
                    }

                    var upgSkill = go.GetComponentInParent<UpgradeSkillButton>();
                    if (upgSkill != null)
                    {
                        kind = PingTargetKind.SkillUpgrade;
                        label = ExtractReadableText(upgSkill.gameObject, "Прокачка навыка");
                        return true;
                    }

                    var combatSkill = go.GetComponentInParent<SkillButtonBhv>();
                    if (combatSkill != null)
                    {
                        kind = PingTargetKind.CombatSkill;
                        label = ExtractReadableText(combatSkill.gameObject, "Навык в бою");
                        return true;
                    }

                    var combatItem = go.GetComponentInParent<CombatInventoryItemBhv>();
                    if (combatItem != null)
                    {
                        kind = PingTargetKind.CombatSkill;
                        index = combatItem.ItemIndex;
                        label = $"Боевой предмет #{index + 1}";
                        return true;
                    }

                    var lair = go.GetComponentInParent<DungeonConfirmationDialogBhv>();
                    if (lair != null)
                    {
                        kind = PingTargetKind.LairDialog;
                        label = "Решение в Логове";
                        return true;
                    }

                    var biome = go.GetComponentInParent<SubScreenBiomeChoiceBhv>();
                    if (biome != null)
                    {
                        kind = PingTargetKind.BiomeChoice;
                        label = ExtractReadableText(go, "Следующий регион");
                        return true;
                    }

                    var altar = go.GetComponentInParent<AltarProgressTrackBaseBhv>();
                    if (altar != null)
                    {
                        kind = PingTargetKind.AltarTrackOrBoss;
                        label = ExtractReadableText(altar.gameObject, "Ветка Алтаря");
                        return true;
                    }

                    var selectable = go.GetComponentInParent<UnityEngine.UI.Selectable>();
                    if (selectable != null)
                    {
                        kind = PingTargetKind.MapNode;
                        label = ExtractReadableText(selectable.gameObject, "Отметка");
                        return true;
                    }
                }
            }

            // 2) Raycast 3D Combat Actor Hitboxes / World road indicators
            Camera cam = Camera.main;
            if (cam != null)
            {
                Ray ray = cam.ScreenPointToRay(mousePos);
                if (Physics.Raycast(ray, out RaycastHit hit3d, 200f))
                {
                    var hitbox = hit3d.collider.GetComponentInParent<CombatActorHitboxBhv>();
                    if (hitbox != null)
                    {
                        kind = PingTargetKind.CombatActor;
                        actorGuid = Traverse.Create(hitbox).Field("m_actorGuid").GetValue<uint>();
                        label = "Цель в бою";
                        return true;
                    }
                }
            }

            // 3) Fallback: allow free tactical screen/map ping anywhere on RMB when in active session
            kind = PingTargetKind.MapNode;
            label = "Сюда!";
            return true;
        }

        private static bool TryResolveLiveAnchorPosition(PingTargetKind kind, int targetIndex, uint actorGuid, out Vector2 normScreen)
        {
            normScreen = Vector2.zero;
            Camera cam = Camera.main;

            try
            {
                if (kind == PingTargetKind.RoadForkOption)
                {
                    foreach (var ind in UnityEngine.Object.FindObjectsOfType<RoadIndicatorUIBhv>())
                    {
                        if (Traverse.Create(ind).Field("m_intersectionOptionIndex").GetValue<int>() == targetIndex)
                        {
                            return TryProjectTransform(ind.transform, cam, out normScreen);
                        }
                    }
                }
                else if (kind == PingTargetKind.StoryChoice)
                {
                    var all = UnityEngine.Object.FindObjectsOfType<StoryChoiceButtonBhv>()
                        .OrderBy(b => b.transform.GetSiblingIndex()).ToArray();
                    if (targetIndex >= 0 && targetIndex < all.Length)
                    {
                        return TryProjectTransform(all[targetIndex].transform, cam, out normScreen);
                    }
                }
                else if (kind == PingTargetKind.ShopItem)
                {
                    var item = UnityEngine.Object.FindObjectsOfType<StoreInventoryItemBhv>()
                        .FirstOrDefault(i => i.ItemIndex == targetIndex);
                    if (item != null)
                    {
                        return TryProjectTransform(item.transform, cam, out normScreen);
                    }
                }
                else if (kind == PingTargetKind.CombatActor && actorGuid != 0)
                {
                    foreach (var hb in UnityEngine.Object.FindObjectsOfType<CombatActorHitboxBhv>())
                    {
                        if (Traverse.Create(hb).Field("m_actorGuid").GetValue<uint>() == actorGuid)
                        {
                            return TryProjectTransform(hb.transform, cam, out normScreen);
                        }
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool TryProjectTransform(Transform tr, Camera cam, out Vector2 normScreen)
        {
            normScreen = Vector2.zero;
            if (tr == null) return false;

            Vector3 screenPos;
            var canvas = tr.GetComponentInParent<Canvas>();
            if (canvas != null && canvas.renderMode == RenderMode.ScreenSpaceOverlay)
            {
                screenPos = tr.position;
            }
            else if (cam != null)
            {
                screenPos = cam.WorldToScreenPoint(tr.position);
                if (screenPos.z < 0f) return false;
            }
            else
            {
                return false;
            }

            normScreen = new Vector2(
                Mathf.Clamp01(screenPos.x / Mathf.Max(1f, Screen.width)),
                Mathf.Clamp01(1f - (screenPos.y / Mathf.Max(1f, Screen.height))));
            return true;
        }

        private static string ExtractReadableText(GameObject go, string fallback)
        {
            if (go == null) return fallback;
            var tmp = go.GetComponentInChildren<TMP_Text>();
            if (tmp != null && !string.IsNullOrWhiteSpace(tmp.text))
            {
                string clean = tmp.text.Trim().Replace("\n", " ").Replace(";", ",");
                return clean.Length > 28 ? clean.Substring(0, 28) + "…" : clean;
            }
            return fallback;
        }
    }
}
