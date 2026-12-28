using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using BepInEx.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Localization;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;

namespace Dd2RadminCoop.Plugin.Sync.Core
{
    public sealed class SceneTransitionController
    {
        private readonly CoopNetworkTransport _net;
        private readonly TransitionCoordinator _coordinator;
        private readonly SoftJsonResyncService _softResync;
        private readonly ManualLogSource _logger;
        private readonly Dictionary<SceneTransitionKind, Action<SceneTransitionPacket>> _handlers
            = new Dictionary<SceneTransitionKind, Action<SceneTransitionPacket>>();

        public TransitionCoordinator Coordinator => _coordinator;

        public SceneTransitionController(
            CoopNetworkTransport net,
            TransitionCoordinator coordinator,
            SoftJsonResyncService softResync,
            ManualLogSource logger)
        {
            _net = net;
            _coordinator = coordinator;
            _softResync = softResync;
            _logger = logger;
        }

        public void RegisterHandler(SceneTransitionKind kind, Action<SceneTransitionPacket> handler)
        {
            if (kind == SceneTransitionKind.None) return;
            if (handler == null) _handlers.Remove(kind);
            else _handlers[kind] = handler;
        }

        public void ResetForNewSession()
        {
            _coordinator.ResetForNewSession();
        }

        public void OnLocalModeChanged(string newMode)
        {
            _coordinator.OnLocalModeChanged(newMode);
        }

        public bool RequestOrCommitLocalTransition(SceneTransitionKind kind, string targetMode, string contextKey = "")
        {
            if (kind == SceneTransitionKind.None) return false;

            if (!_net.IsPartnerConnected)
            {
                return true;
            }

            var packet = new SceneTransitionPacket
            {
                TransitionId = 0,
                SenderPeerId = _net.LocalPeerId,
                Kind = kind,
                TargetMode = targetMode ?? string.Empty,
                ContextKey = contextKey ?? string.Empty
            };

            if (_net.IsHost)
            {
                return TryCommitOnHostAndBroadcast(packet);
            }

            CoopDiagLog.Write("TRANSITION_INTENT_OUT", $"kind={kind} target={targetMode} ctx={contextKey}");
            _net.SendReliable(PacketType.SceneTransitionIntent, packet.Write);
            return false;
        }

        public void OnTransitionIntentReceived(SceneTransitionPacket intent)
        {
            if (!_net.IsHost || intent == null) return;
            TryCommitOnHostAndBroadcast(intent);
        }

        public void OnTransitionCommitReceived(SceneTransitionPacket commit)
        {
            if (_net.IsHost || commit == null) return;

            if (!_coordinator.TryAcceptCommitOnGuest(commit, Time.unscaledTime))
            {
                CoopDiagLog.Write("TRANSITION_COMMIT_DROP", $"id={commit.TransitionId} kind={commit.Kind} last={_coordinator.LastCommittedTransitionId}");
                return;
            }

            CoopDiagLog.Write("TRANSITION_COMMIT_IN", $"id={commit.TransitionId} kind={commit.Kind} target={commit.TargetMode} ctx={commit.ContextKey}");
            _logger.LogInfo(ModLoc.T(
                $"[Transition] Accepted transition #{commit.TransitionId}: {commit.Kind} -> {commit.TargetMode}",
                $"[Transition] Принят переход #{commit.TransitionId}: {commit.Kind} -> {commit.TargetMode}"));

            if (commit.RngBundleCompressed != null && commit.RngBundleCompressed.Length > 0)
            {
                TryApplyCompressedRngBundle(commit.RngBundleCompressed);
            }

            if (_handlers.TryGetValue(commit.Kind, out var handler))
            {
                handler?.Invoke(commit);
            }
        }

        private bool TryCommitOnHostAndBroadcast(SceneTransitionPacket intent)
        {
            double now = Time.unscaledTime;
            if (!_coordinator.TryAcceptIntentOnHost(intent, now, out var commit))
            {
                CoopDiagLog.Write("TRANSITION_DENIED", $"kind={intent.Kind} from={intent.SenderPeerId} ctx={intent.ContextKey}");
                return false;
            }

            commit.RngBundleCompressed = TryCaptureCompressedRngBundle() ?? Array.Empty<byte>();
            CoopDiagLog.Write("TRANSITION_COMMIT_OUT", $"id={commit.TransitionId} kind={commit.Kind} from={commit.SenderPeerId} target={commit.TargetMode} ctx={commit.ContextKey} rngBytes={commit.RngBundleCompressed.Length}");
            _logger.LogInfo(ModLoc.T(
                $"[Transition] Host committed transition #{commit.TransitionId}: {commit.Kind} -> {commit.TargetMode} (from peer {commit.SenderPeerId})",
                $"[Transition] Хост подтвердил переход #{commit.TransitionId}: {commit.Kind} -> {commit.TargetMode} (от peer {commit.SenderPeerId})"));

            _net.SendReliable(PacketType.SceneTransitionCommit, commit.Write);
            return true;
        }

        private byte[] TryCaptureCompressedRngBundle()
        {
            try
            {
                JObject rng = SoftJsonResyncService.CaptureRandomContainersJson();
                if (rng == null) return Array.Empty<byte>();
                byte[] raw = Encoding.UTF8.GetBytes(rng.ToString(Formatting.None));
                using (var ms = new MemoryStream())
                {
                    using (var gz = new GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                    {
                        gz.Write(raw, 0, raw.Length);
                    }
                    return ms.ToArray();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ModLoc.T(
                    $"[Transition] Failed to pack transition RNG snapshot: {ex.Message}",
                    $"[Transition] Не удалось упаковать RNG-снимок перехода: {ex.Message}"));
                return Array.Empty<byte>();
            }
        }

        private void TryApplyCompressedRngBundle(byte[] compressed)
        {
            try
            {
                using (var input = new MemoryStream(compressed))
                using (var gz = new GZipStream(input, CompressionMode.Decompress))
                using (var output = new MemoryStream())
                {
                    gz.CopyTo(output);
                    string json = Encoding.UTF8.GetString(output.ToArray());
                    JObject rng = JObject.Parse(json);
                    SoftJsonResyncService.ApplyRandomContainersJson(rng);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ModLoc.T(
                    $"[Transition] Failed to apply transition RNG snapshot: {ex.Message}",
                    $"[Transition] Не удалось применить RNG-снимок перехода: {ex.Message}"));
            }
        }
    }
}
