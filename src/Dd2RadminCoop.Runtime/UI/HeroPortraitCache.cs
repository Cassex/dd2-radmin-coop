using System;
using System.Collections.Generic;
using Assets.Code.Actor;
using Assets.Code.Campaign;
using Assets.Code.Game;
using Assets.Code.Library;
using Assets.Code.Locale;
using Assets.Code.Utils;
using HarmonyLib;
using UnityEngine;
using Dd2RadminCoop.Core.Localization;
using Dd2RadminCoop.Plugin.Sync.Core;

namespace Dd2RadminCoop.Plugin.UI
{
    public sealed class PartyHeroInfo
    {
        public uint ActorGuid;
        public int SlotIndex;
        public string ActorDataId;
        public string HeroName;
        public string ClassName;
        public string ModeId;
        public bool IsLiving;

        public string DisplayLabel
        {
            get
            {
                bool hasClass = !string.IsNullOrWhiteSpace(ClassName);
                bool hasName = !string.IsNullOrWhiteSpace(HeroName);
                if (hasClass && hasName && !string.Equals(ClassName, HeroName, StringComparison.OrdinalIgnoreCase))
                {
                    return $"{ClassName} ({HeroName})";
                }
                if (hasClass) return ClassName;
                if (hasName) return HeroName;
                return !string.IsNullOrEmpty(ActorDataId) ? ActorDataId : ModLoc.T($"Hero #{ActorGuid}", $"Герой #{ActorGuid}");
            }
        }
    }

    public sealed class HeroPortraitCache
    {
        private static readonly AccessTools.FieldRef<HeroSelectBhv, List<uint>> CrossroadsSelectedGuidsRef =
            AccessTools.FieldRefAccess<HeroSelectBhv, List<uint>>("m_SelectedActorGuids");

        private readonly Dictionary<string, Sprite> _portraitSprites = new Dictionary<string, Sprite>(StringComparer.Ordinal);
        private readonly Dictionary<string, float> _retryAfterByKey = new Dictionary<string, float>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _classNameCache = new Dictionary<string, string>(StringComparer.Ordinal);

        public void Clear()
        {
            _portraitSprites.Clear();
            _retryAfterByKey.Clear();
            _classNameCache.Clear();
        }

        public List<PartyHeroInfo> CollectCurrentPartyHeroes(GameModeType mode)
        {
            var result = new List<PartyHeroInfo>(4);
            try
            {
                if (mode == GameModeType.HERO_SELECT)
                {
                    var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
                    if (hs != null)
                    {
                        List<uint> selected = CrossroadsSelectedGuidsRef(hs);
                        if (selected != null)
                        {
                            for (int i = 0; i < selected.Count; i++)
                            {
                                uint guid = selected[i];
                                if (guid == 0) continue;
                                ActorInstance actor = TryFindActorByGuid(guid);
                                result.Add(BuildHeroInfo(guid, i, actor));
                            }
                        }
                    }
                    return result;
                }

                var partyActors = SoftJsonResyncService.GetPartyActors();
                if (partyActors != null && partyActors.Count > 0)
                {
                    for (int i = 0; i < partyActors.Count; i++)
                    {
                        ActorInstance actor = partyActors[i];
                        if (actor == null || actor.ActorGuid == 0) continue;
                        int pos = actor.TeamPosition >= 0 ? actor.TeamPosition : i;
                        result.Add(BuildHeroInfo(actor.ActorGuid, pos, actor));
                    }
                }
            }
            catch
            {
            }

            return result;
        }

        public static List<uint> CollectCurrentPartyGuids(GameModeType mode)
        {
            var guids = new List<uint>(4);
            try
            {
                if (mode == GameModeType.HERO_SELECT)
                {
                    var hs = UnityEngine.Object.FindObjectOfType<HeroSelectBhv>();
                    if (hs != null)
                    {
                        List<uint> selected = CrossroadsSelectedGuidsRef(hs);
                        if (selected != null)
                        {
                            for (int i = 0; i < selected.Count; i++)
                            {
                                if (selected[i] != 0)
                                {
                                    guids.Add(selected[i]);
                                }
                            }
                        }
                    }
                    return guids;
                }

                var partyActors = SoftJsonResyncService.GetPartyActors();
                if (partyActors != null)
                {
                    for (int i = 0; i < partyActors.Count; i++)
                    {
                        ActorInstance actor = partyActors[i];
                        if (actor != null && actor.ActorGuid != 0)
                        {
                            guids.Add(actor.ActorGuid);
                        }
                    }
                }
            }
            catch
            {
            }

            return guids;
        }

        public Sprite GetPortraitSprite(string actorDataId, string modeId)
        {
            if (string.IsNullOrEmpty(actorDataId)) return null;

            string key = string.IsNullOrEmpty(modeId) ? actorDataId : (actorDataId + "|" + modeId);
            if (_portraitSprites.TryGetValue(key, out Sprite cached))
            {
                if (cached != null && cached.texture != null)
                {
                    return cached;
                }
                _portraitSprites.Remove(key);
            }

            float now = Time.unscaledTime;
            if (_retryAfterByKey.TryGetValue(key, out float retryAfter) && now < retryAfter)
            {
                return null;
            }

            Sprite loaded = TryLoadPortraitSprite(actorDataId, modeId);
            if (loaded != null && loaded.texture != null)
            {
                _portraitSprites[key] = loaded;
                _retryAfterByKey.Remove(key);
                return loaded;
            }

            _retryAfterByKey[key] = now + 1.5f;
            return null;
        }

        public static bool DrawSpriteInRect(Rect targetRect, Sprite sprite)
        {
            if (sprite == null || sprite.texture == null) return false;
            Texture2D tex = sprite.texture;
            if (tex.width <= 0 || tex.height <= 0) return false;

            Rect tr;
            try
            {
                tr = sprite.textureRect;
            }
            catch
            {
                tr = sprite.rect;
            }

            if (tr.width <= 0f || tr.height <= 0f)
            {
                tr = sprite.rect;
            }
            if (tr.width <= 0f || tr.height <= 0f) return false;

            Rect uv = new Rect(
                tr.x / tex.width,
                tr.y / tex.height,
                tr.width / tex.width,
                tr.height / tex.height);

            // Preserve portrait aspect ratio centered inside targetRect
            float spriteAspect = tr.width / tr.height;
            float rectAspect = targetRect.width / targetRect.height;
            Rect drawRect = targetRect;
            if (spriteAspect > rectAspect)
            {
                float h = targetRect.width / spriteAspect;
                drawRect = new Rect(targetRect.x, targetRect.y + (targetRect.height - h) * 0.5f, targetRect.width, h);
            }
            else if (spriteAspect < rectAspect)
            {
                float w = targetRect.height * spriteAspect;
                drawRect = new Rect(targetRect.x + (targetRect.width - w) * 0.5f, targetRect.y, w, targetRect.height);
            }

            GUI.DrawTextureWithTexCoords(drawRect, tex, uv, true);
            return true;
        }

        private PartyHeroInfo BuildHeroInfo(uint guid, int slotIndex, ActorInstance actor)
        {
            string dataId = actor?.ActorDataId ?? string.Empty;
            string heroName = actor?.ActorName ?? string.Empty;
            string modeId = null;
            try
            {
                modeId = actor?.ActorDataMode?.Id;
            }
            catch
            {
            }

            return new PartyHeroInfo
            {
                ActorGuid = guid,
                SlotIndex = slotIndex,
                ActorDataId = dataId,
                HeroName = heroName,
                ClassName = GetLocalizedClassName(dataId),
                ModeId = modeId,
                IsLiving = actor == null || actor.IsLiving
            };
        }

        private string GetLocalizedClassName(string actorDataId)
        {
            if (string.IsNullOrEmpty(actorDataId)) return string.Empty;
            if (_classNameCache.TryGetValue(actorDataId, out string cached))
            {
                return cached;
            }

            string localized = string.Empty;
            try
            {
                var loc = Singleton<Localization>.Instance;
                if (loc != null)
                {
                    localized = loc.TryGetString("hero_select_" + actorDataId, false);
                    if (string.IsNullOrWhiteSpace(localized))
                    {
                        localized = loc.TryGetString("actor_name_" + actorDataId, false);
                    }
                }
            }
            catch
            {
            }

            if (string.IsNullOrWhiteSpace(localized))
            {
                localized = FormatFallbackClassId(actorDataId);
            }
            else
            {
                _classNameCache[actorDataId] = localized;
            }

            return localized;
        }

        private static string FormatFallbackClassId(string actorDataId)
        {
            if (string.IsNullOrEmpty(actorDataId)) return string.Empty;
            string[] parts = actorDataId.Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length > 0)
                {
                    parts[i] = char.ToUpperInvariant(parts[i][0]) + parts[i].Substring(1);
                }
            }
            return string.Join(" ", parts);
        }

        private static ActorInstance TryFindActorByGuid(uint actorGuid)
        {
            if (actorGuid == 0) return null;
            try
            {
                if (SingletonMonoBehaviour<Library<uint, ActorInstance>>.HasInstance(false)
                    && SingletonMonoBehaviour<Library<uint, ActorInstance>>.Instance != null
                    && SingletonMonoBehaviour<Library<uint, ActorInstance>>.Instance.TryGetLibraryElement(actorGuid, out ActorInstance found)
                    && found != null)
                {
                    return found;
                }
            }
            catch
            {
            }

            var party = SoftJsonResyncService.GetPartyActors();
            for (int i = 0; i < party.Count; i++)
            {
                if (party[i] != null && party[i].ActorGuid == actorGuid)
                {
                    return party[i];
                }
            }
            return null;
        }

        private static Sprite TryLoadPortraitSprite(string actorDataId, string modeId)
        {
            try
            {
                var db = Singleton<ResourceDatabaseActors>.Instance;
                if (db == null) return null;

                ResourceActor res = db.GetResource(actorDataId, false, null);
                if (res == null) return null;

                Sprite sprite = res.GetPortraitIconByType(ResourceActor.PortraitIconType.Color, modeId);
                if (sprite == null)
                {
                    sprite = res.GetPortraitIconByType(ResourceActor.PortraitIconType.CombatBar, modeId);
                }
                if (sprite == null)
                {
                    sprite = res.GetPortraitIconByType(ResourceActor.PortraitIconType.TurnOrder, modeId);
                }
                return sprite;
            }
            catch
            {
                return null;
            }
        }
    }
}
