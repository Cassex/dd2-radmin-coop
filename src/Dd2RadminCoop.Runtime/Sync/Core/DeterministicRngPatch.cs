using System;
using System.Collections.Generic;
using System.Reflection;
using Assets.Code.Actor;
using Assets.Code.Map;
using Assets.Code.Math;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Dd2RadminCoop.Core.Localization;
using Dd2RadminCoop.Core.Serialization;

namespace Dd2RadminCoop.Plugin.Sync.Core
{
    public static class DeterministicRngPatch
    {
        private static readonly AccessTools.FieldRef<LibraryActors, uint> NextActorGuidRef =
            AccessTools.FieldRefAccess<LibraryActors, uint>("m_NextActorGuid");

        private static readonly AccessTools.FieldRef<MapMgrBhv, int> MapSeedRef =
            AccessTools.FieldRefAccess<MapMgrBhv, int>("m_seed");

        private static readonly AccessTools.FieldRef<RandomContainer, Dictionary<string, UnityEngine.Random.State>> RandomMapRef =
            AccessTools.FieldRefAccess<RandomContainer, Dictionary<string, UnityEngine.Random.State>>("m_randomMap");

        private static readonly MethodInfo SetSeedInternalMethod =
            AccessTools.Method(typeof(RandomContainer), "SetSeedInternal");

        public static bool IsCoopDeterministicActive { get; set; }
        public static int ActiveRunSeed { get; set; }

        public static void Install(Harmony harmony, ManualLogSource log)
        {
            MethodInfo loadState = AccessTools.Method(typeof(RandomContainer), "LoadStateForIdentifier");
            if (loadState != null)
            {
                harmony.Patch(loadState, prefix: new HarmonyMethod(typeof(DeterministicRngPatch), nameof(LoadStatePrefix)));
                log?.LogInfo(ModLoc.T(
                    "[RNG] Installed deterministic RandomContainer stream synchronizer.",
                    "[RNG] Установлен детерминированный синхронизатор потоков RandomContainer."));
            }
        }

        public static uint GetNextActorGuid()
        {
            var lib = LibraryActors.LibraryActorsInstance;
            return lib != null ? NextActorGuidRef(lib) : 1u;
        }

        public static void SyncNextActorGuid(uint hostNextGuid, ManualLogSource log)
        {
            var lib = LibraryActors.LibraryActorsInstance;
            if (lib == null || hostNextGuid == 0) return;

            ref uint current = ref NextActorGuidRef(lib);
            if (hostNextGuid > current)
            {
                uint prev = current;
                current = hostNextGuid;
                log?.LogInfo(ModLoc.T(
                    $"[RNG] Synchronized ActorGuid counter: {prev} -> {current}",
                    $"[RNG] Счётчик ActorGuid синхронизирован: {prev} -> {current}"));
            }
        }

        public static void ForceSetNextActorGuid(uint exactGuid, ManualLogSource log)
        {
            var lib = LibraryActors.LibraryActorsInstance;
            if (lib == null || exactGuid == 0) return;

            ref uint current = ref NextActorGuidRef(lib);
            if (current != exactGuid)
            {
                uint prev = current;
                current = exactGuid;
                log?.LogInfo(ModLoc.T(
                    $"[RNG] Forced Host ActorGuid before combat: {prev} -> {current}",
                    $"[RNG] Принудительно выставлен ActorGuid Хоста перед боем: {prev} -> {current}"));
            }
        }

        public static int ReadCurrentRunSeed()
        {
            try
            {
                if (MapMgrBhv.HasInstance(false) && MapMgrBhv.Instance != null)
                {
                    int s = MapSeedRef(MapMgrBhv.Instance);
                    if (s != 0) return s;
                }
            }
            catch
            {
            }
            return ActiveRunSeed;
        }

        private static void LoadStatePrefix(RandomContainer __instance, IRandomIdentifierContainer identifierContainer)
        {
            if (!IsCoopDeterministicActive || __instance == null || identifierContainer == null) return;

            try
            {
                string id = identifierContainer.GetIdentifier();
                if (string.IsNullOrEmpty(id)) return;

                var map = RandomMapRef(__instance);
                if (map != null && !map.ContainsKey(id))
                {
                    int baseSeed = ReadCurrentRunSeed();
                    if (baseSeed == 0) baseSeed = 133742;
                    int streamSeed = (int)(StateHasher.ComputeFnv1a($"{baseSeed}:{id}") & 0x7FFFFFFFUL);
                    if (streamSeed == 0) streamSeed = 1;
                    SetSeedInternalMethod?.Invoke(__instance, new object[] { identifierContainer, streamSeed });
                }
            }
            catch
            {
            }
        }
    }
}
