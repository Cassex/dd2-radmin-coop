using System;
using System.Collections.Generic;
using System.Text;
using Assets.Code.Actor;
using Assets.Code.Game;
using BepInEx.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Localization;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Core.Serialization;

namespace Dd2RadminCoop.Plugin.Sync.Core
{
    public sealed class DomainSyncService
    {
        private readonly CoopNetworkTransport _net;
        private readonly SoftJsonResyncService _softResync;
        private readonly ManualLogSource _logger;
        private float _lastAutoResyncRequestAt = -999f;

        public DomainDigestPacket LastLocalDigest { get; private set; }
        public DomainDigestPacket LastRemoteDigest { get; private set; }
        public SyncDomainFlags LastMismatchFlags { get; private set; }

        public DomainSyncService(CoopNetworkTransport net, SoftJsonResyncService softResync, ManualLogSource logger)
        {
            _net = net;
            _softResync = softResync;
            _logger = logger;
        }

        public void Reset()
        {
            LastLocalDigest = null;
            LastRemoteDigest = null;
            LastMismatchFlags = SyncDomainFlags.None;
            _lastAutoResyncRequestAt = -999f;
        }

        public DomainDigestPacket CaptureLocalDigest(string contextTag)
        {
            var pkt = new DomainDigestPacket
            {
                ContextTag = contextTag ?? string.Empty,
                RngHash = ComputeRngHash(),
                PartyHash = ComputePartyHash(),
                EconomyHash = ComputeEconomyHash(),
                MapHash = ComputeMapHash(),
                CombatHash = ComputeCombatHash()
            };
            LastLocalDigest = pkt;
            return pkt;
        }

        public void BroadcastDomainDigest(string contextTag)
        {
            if (!_net.IsPartnerConnected) return;
            var digest = CaptureLocalDigest(contextTag);
            CoopDiagLog.Write("DOMAIN_DIGEST_OUT", $"ctx={digest.ContextTag} {digest.FormatCompact()}");
            _net.SendReliable(PacketType.DomainDigestReport, digest.Write);
        }

        public void OnDomainDigestReceived(DomainDigestPacket remote)
        {
            if (remote == null) return;
            LastRemoteDigest = remote;

            var local = CaptureLocalDigest(remote.ContextTag);
            SyncDomainFlags diff = local.CompareTo(remote);
            LastMismatchFlags = diff;

            if (diff == SyncDomainFlags.None)
            {
                CoopDiagLog.Write("DOMAIN_MATCH", $"ctx={remote.ContextTag} {local.FormatCompact()}");
                return;
            }

            string diffNames = DomainDigestPacket.FormatDomains(diff);
            CoopDiagLog.Write("DOMAIN_MISMATCH", $"ctx={remote.ContextTag} domains=[{diffNames}] local=[{local.FormatCompact()}] remote=[{remote.FormatCompact()}]");
            _logger.LogWarning(ModLoc.T(
                $"[DomainSync] Domain mismatch in '{remote.ContextTag}': [{diffNames}]",
                $"[DomainSync] Расхождение доменов '{remote.ContextTag}': [{diffNames}]"));

            if (!_net.IsHost)
            {
                if (Time.unscaledTime - _lastAutoResyncRequestAt >= 2.0f)
                {
                    _lastAutoResyncRequestAt = Time.unscaledTime;
                    var req = new DomainResyncRequestPacket
                    {
                        ContextTag = remote.ContextTag ?? string.Empty,
                        Domains = diff
                    };
                    CoopDiagLog.Write("DOMAIN_RESYNC_REQ", $"ctx={req.ContextTag} domains=[{diffNames}]");
                    _net.SendReliable(PacketType.DomainResyncRequest, req.Write);
                }
            }
        }

        public void OnDomainResyncRequestReceived(DomainResyncRequestPacket req)
        {
            if (!_net.IsHost || req == null) return;
            string diffNames = DomainDigestPacket.FormatDomains(req.Domains);
            CoopDiagLog.Write("DOMAIN_RESYNC_OUT", $"ctx={req.ContextTag} domains=[{diffNames}]");
            _logger.LogInfo(ModLoc.T(
                $"[DomainSync] Auto-catching up domains [{diffNames}] for Guest (ctx='{req.ContextTag}').",
                $"[DomainSync] Авто-догон доменов [{diffNames}] для Гостя (ctx='{req.ContextTag}')."));
            _softResync.BroadcastAuthoritativeSoftPatch($"domain-{req.ContextTag}");
        }

        private ulong ComputeRngHash()
        {
            try
            {
                JObject rng = SoftJsonResyncService.CaptureRandomContainersJson();
                if (rng == null) return 0;
                // Exclude volatile UnityEngine.Random state (mutated by VFX/UI/audio particles)
                rng.Remove("unityState");
                return StateHasher.ComputeFnv1a(rng.ToString(Formatting.None));
            }
            catch
            {
                return 0;
            }
        }

        private ulong ComputePartyHash()
        {
            try
            {
                IReadOnlyList<ActorInstance> actors = SoftJsonResyncService.GetPartyActors();
                if (actors == null || actors.Count == 0) return 0;

                var sorted = new List<ActorInstance>(actors.Count);
                for (int i = 0; i < actors.Count; i++)
                {
                    if (actors[i] != null) sorted.Add(actors[i]);
                }
                sorted.Sort((x, y) => x.ActorGuid.CompareTo(y.ActorGuid));

                var sb = new StringBuilder(256);
                for (int i = 0; i < sorted.Count; i++)
                {
                    var a = sorted[i];
                    sb.Append(a.ActorGuid).Append(':')
                      .Append(a.ActorDataId ?? string.Empty).Append(':')
                      .Append(Math.Round(a.HpRounded, 1)).Append(':')
                      .Append(Math.Round(a.Stress, 1)).Append(':')
                      .Append(a.TeamPosition).Append(';');
                }
                return StateHasher.ComputeFnv1a(sb.ToString());
            }
            catch
            {
                return 0;
            }
        }

        private ulong ComputeEconomyHash()
        {
            try
            {
                string digest = _softResync.ComputeCanonicalDigest(includeInventoryAndValues: true);
                if (string.IsNullOrEmpty(digest)) return 0;
                return StateHasher.ComputeFnv1a(digest);
            }
            catch
            {
                return 0;
            }
        }

        private ulong ComputeMapHash()
        {
            try
            {
                GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
                JToken minimap = SoftJsonResyncService.CaptureMinimapJson();
                string minimapPart = minimap != null ? minimap.ToString(Formatting.None) : string.Empty;
                string payload = $"{mode}:{DeterministicRngPatch.ReadCurrentRunSeed()}:{minimapPart}";
                return StateHasher.ComputeFnv1a(payload);
            }
            catch
            {
                return 0;
            }
        }

        private ulong ComputeCombatHash()
        {
            try
            {
                GameModeType mode = ProfileCheckpointCoordinator.GetCurrentGameMode();
                if (mode != GameModeType.COMBAT) return 0;
                return ComputePartyHash() ^ ComputeRngHash();
            }
            catch
            {
                return 0;
            }
        }
    }
}
