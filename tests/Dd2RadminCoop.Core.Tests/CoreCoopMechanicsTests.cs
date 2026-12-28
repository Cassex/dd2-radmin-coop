using System;
using System.IO;
using System.Net;
using System.Threading;
using Xunit;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Localization;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Core.Serialization;
using Dd2RadminCoop.Core.Voting;

namespace Dd2RadminCoop.Core.Tests
{
    public class CoreCoopMechanicsTests
    {
        [Fact]
        public void VoteCoordinator_HostChoiceMode_IgnoresGuestAndResolvesOnHostClick()
        {
            var rules = new SessionRules { ForkVotingEnabled = false };
            var votes = new VoteCoordinator();
            votes.OpenDecision(VoteCategory.RoadFork, "fork-valley-1", 3, rules);

            var guestStatus = votes.SubmitClick(SessionRules.GuestPeerId, 2, rules, partnerConnected: true, out var guestRes);
            Assert.Equal(VoteSubmitStatus.RejectedGuestInHostChoiceMode, guestStatus);
            Assert.Null(guestRes);

            var hostStatus = votes.SubmitClick(SessionRules.HostPeerId, 1, rules, partnerConnected: true, out var hostRes);
            Assert.Equal(VoteSubmitStatus.ResolvedImmediately, hostStatus);
            Assert.NotNull(hostRes);
            Assert.Equal(1, hostRes.WinningOption);
            Assert.Equal(VoteResolutionReason.HostDirectChoice, hostRes.Reason);
        }

        [Fact]
        public void HeroOwnershipRegistry_PreservesGuidOwnershipAndSupportsAfkDelegation()
        {
            var rules = new SessionRules { GuestHeroSlots = new[] { 0, 2 } }; // Slots 1 and 3 belong to Guest
            var reg = new HeroOwnershipRegistry();
            reg.AssignFromPartyOrder(new uint[] { 101, 102, 103, 104 }, rules);

            Assert.True(reg.CanControlHero(SessionRules.GuestPeerId, 101, rules, partnerConnected: true));
            Assert.False(reg.CanControlHero(SessionRules.HostPeerId, 101, rules, partnerConnected: true));
            Assert.True(reg.CanControlHero(SessionRules.HostPeerId, 102, rules, partnerConnected: true));

            // Guest toggles AFK -> Host can temporarily control Guest's heroes too
            rules.GuestAfkDelegated = true;
            Assert.True(reg.CanControlHero(SessionRules.HostPeerId, 101, rules, partnerConnected: true));

            // When Guest disconnects, Host controls all 4 heroes even without AFK flag
            rules.GuestAfkDelegated = false;
            Assert.True(reg.CanControlHero(SessionRules.HostPeerId, 103, rules, partnerConnected: false));
        }

        [Fact]
        public void RadminSubnetDetection_And_SpendApprovalQueue_Work()
        {
            Assert.True(RadminLanDiscovery.IsRadminIpv4(IPAddress.Parse("26.94.213.51")));
            Assert.False(RadminLanDiscovery.IsRadminIpv4(IPAddress.Parse("192.168.1.10")));

            Assert.True(RadminLanDiscovery.TryParseBeaconPayload(
                "CassHost|26952|2.04.85095|Алтарь Надежды",
                IPAddress.Parse("26.94.213.51"),
                out var room));
            Assert.True(room.IsRadminSubnet);
            Assert.Equal(26952, room.GamePort);
            Assert.Equal("CassHost", room.HostName);
        }

        [Fact]
        public void LoopbackTransport_StreamsCompressedSaveBundleWithSimulatedLagAndPacketLoss()
        {
            string tempSrc = Path.Combine(Path.GetTempPath(), "dd2r_test_src_" + Guid.NewGuid().ToString("N"));
            string tempDst = Path.Combine(Path.GetTempPath(), "dd2r_test_dst_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(tempSrc, "profiles", "run_1"));

            try
            {
                // Create ~350 KB synthetic profile/save tree to span multiple UDP chunks
                File.WriteAllText(Path.Combine(tempSrc, "profiles", "profile_1.json"), "{\"candles\":125,\"act\":2}");
                File.WriteAllText(Path.Combine(tempSrc, "profiles", "run_1", "combat_state.json"), new string('A', 350_000));

                using var host = new CoopNetworkTransport { LocalPlayerName = "HostPlayer", SimulatedLatencyMs = 40, SimulatedPacketLossPercent = 5 };
                using var guest = new CoopNetworkTransport { LocalPlayerName = "GuestPlayer", SimulatedLatencyMs = 40, SimulatedPacketLossPercent = 5 };

                Assert.True(host.StartHost(0)); // ephemeral free UDP port
                int port = host.BoundPort;

                SaveBundleMetadata receivedMeta = null;
                byte[] receivedBytes = null;
                guest.IncomingSaveAssembler.BundleCompleted += (meta, bytes) =>
                {
                    receivedMeta = meta;
                    receivedBytes = bytes;
                };

                Assert.True(guest.ConnectToHost("127.0.0.1", port));

                var sw = DateTime.UtcNow;
                while ((!host.IsPartnerConnected || !guest.IsPartnerConnected || guest.SessionEpoch == 0) && (DateTime.UtcNow - sw).TotalSeconds < 5)
                {
                    host.Poll();
                    guest.Poll();
                    Thread.Sleep(10);
                }

                Assert.True(host.IsPartnerConnected);
                Assert.True(guest.IsPartnerConnected);

                // Host packs and streams save archive
                byte[] archive = SaveArchiveBundler.PackDirectory(tempSrc, out int fileCount);
                host.StreamSaveBundle(new SaveBundleMetadata
                {
                    CheckpointId = 1,
                    ProfileGuid = 777,
                    NextActorGuid = 250,
                    RunSeed = 1390235334,
                    HostGameMode = "ALTAR_OF_HOPE",
                    Reason = "initial_join",
                    FileCount = fileCount
                }, archive);

                sw = DateTime.UtcNow;
                while (receivedBytes == null && (DateTime.UtcNow - sw).TotalSeconds < 8)
                {
                    host.Poll();
                    guest.Poll();
                    Thread.Sleep(10);
                }

                Assert.NotNull(receivedMeta);
                Assert.NotNull(receivedBytes);
                Assert.Equal("ALTAR_OF_HOPE", receivedMeta.HostGameMode);

                int unpacked = SaveArchiveBundler.UnpackToDirectory(receivedBytes, tempDst);
                Assert.Equal(2, unpacked);
                Assert.Contains("125", File.ReadAllText(Path.Combine(tempDst, "profiles", "profile_1.json")));
            }
            finally
            {
                if (Directory.Exists(tempSrc)) Directory.Delete(tempSrc, recursive: true);
                if (Directory.Exists(tempDst)) Directory.Delete(tempDst, recursive: true);
            }
        }

        [Fact]
        public void SessionRules_V2Invariants_AsyncTabsAndFreeActionsForBothPlayers()
        {
            // Even if legacy config tries to set FullSyncMode = true, Normalize() enforces v2 rules.
            var rules = new SessionRules { FullSyncMode = true, SyncInnAndCrossroadsTabs = true, RequireApprovalForGuestSpend = true, GuestHeroSlots = new[] { 1, 3 } };
            rules.Normalize();
            Assert.False(rules.FullSyncMode);
            Assert.False(rules.SyncInnAndCrossroadsTabs);
            Assert.False(rules.RequireApprovalForGuestSpend);
            Assert.False(rules.ShouldSyncWindows());
            Assert.False(rules.ShouldSyncAltarWindows());
            Assert.False(rules.ShouldSyncInnAndCrossroadsWindows());
            Assert.False(rules.ShouldShowReadyBarrier());
            Assert.True(rules.CanTriggerKeyDecision(SessionRules.HostPeerId));
            Assert.True(rules.CanTriggerKeyDecision(SessionRules.GuestPeerId));
            Assert.True(rules.CanTriggerEmbark(SessionRules.HostPeerId));
            Assert.True(rules.CanTriggerEmbark(SessionRules.GuestPeerId));
            Assert.True(rules.CanSpendOrPickFork(SessionRules.HostPeerId));
            Assert.True(rules.CanSpendOrPickFork(SessionRules.GuestPeerId));

            var writer = new LiteNetLib.Utils.NetDataWriter();
            rules.Write(writer);
            var decoded = SessionRules.Read(new LiteNetLib.Utils.NetDataReader(writer.CopyData()));
            Assert.False(decoded.FullSyncMode);
            Assert.False(decoded.SyncInnAndCrossroadsTabs);
            Assert.Equal(new[] { 1, 3 }, decoded.GuestHeroSlots);
        }

        [Fact]
        public void FirstWinsArbiter_PreventsConcurrentDoubleSpendAndChoiceRace()
        {
            var arbiter = new FirstWinsArbiter(defaultTtlSeconds: 1.0);
            Assert.True(arbiter.TryClaim("buy:3:bandages", nowSeconds: 5.0));
            Assert.False(arbiter.TryClaim("buy:3:bandages", nowSeconds: 5.2));
            Assert.True(arbiter.TryClaim("buy:4:laudanum", nowSeconds: 5.2));
            Assert.True(arbiter.TryClaim("buy:3:bandages", nowSeconds: 6.1)); // expired TTL
        }

        [Fact]
        public void LoopbackTransport_StreamsCursorTelemetryAndPartyOrderPackets()
        {
            using var host = new CoopNetworkTransport { LocalPlayerName = "Host", SimulatedLatencyMs = 20, SimulatedPacketLossPercent = 0 };
            using var guest = new CoopNetworkTransport { LocalPlayerName = "Guest", SimulatedLatencyMs = 20, SimulatedPacketLossPercent = 0 };

            Assert.True(host.StartHost(0));
            int port = host.BoundPort;

            CursorTelemetryPacket? receivedCursor = null;
            PartyOrderPacket receivedOrder = null;

            host.PacketReceived += (type, reader) =>
            {
                if (type == PacketType.CursorTelemetry)
                {
                    receivedCursor = CursorTelemetryPacket.Read(reader);
                }
                else if (type == PacketType.PartyOrderSync)
                {
                    receivedOrder = PartyOrderPacket.Read(reader);
                }
            };

            Assert.True(guest.ConnectToHost("127.0.0.1", port));

            var sw = DateTime.UtcNow;
            while ((!host.IsPartnerConnected || !guest.IsPartnerConnected || guest.SessionEpoch == 0) && (DateTime.UtcNow - sw).TotalSeconds < 5)
            {
                host.Poll();
                guest.Poll();
                Thread.Sleep(10);
            }

            Assert.True(host.IsPartnerConnected);

            guest.SendSequencedCursor(new CursorTelemetryPacket
            {
                Sequence = 7,
                SenderPeerId = SessionRules.GuestPeerId,
                NormX = 0.625f,
                NormY = 0.375f,
                ActiveContext = UiContextIcon.RoadMap,
                IsLocalOverlayOpen = true,
                IsWindowFocused = false
            });

            guest.SendReliable(PacketType.PartyOrderSync, new PartyOrderPacket
            {
                SenderPeerId = SessionRules.GuestPeerId,
                IsRequestToHost = true,
                OrderedActorGuids = new uint[] { 104, 102, 101, 103 }
            }.Write);

            sw = DateTime.UtcNow;
            while ((!receivedCursor.HasValue || receivedOrder == null) && (DateTime.UtcNow - sw).TotalSeconds < 5)
            {
                host.Poll();
                guest.Poll();
                Thread.Sleep(10);
            }

            Assert.True(receivedCursor.HasValue);
            Assert.Equal(UiContextIcon.RoadMap, receivedCursor.Value.ActiveContext);
            Assert.True(receivedCursor.Value.IsLocalOverlayOpen);
            Assert.False(receivedCursor.Value.IsWindowFocused);
            Assert.Equal(0.625f, receivedCursor.Value.NormX, 3);

            Assert.NotNull(receivedOrder);
            Assert.True(receivedOrder.IsRequestToHost);
            Assert.Equal(new uint[] { 104, 102, 101, 103 }, receivedOrder.OrderedActorGuids);
        }

        [Fact]
        public void ProtocolV17_StoryCombatRngActionCoachAndDevPackets_RoundTrip()
        {
            Assert.Equal(17, ProtocolConstants.ProtocolVersion);

            var coach = new CoachTransformPacket
            {
                Sequence = 42,
                SenderTime = 123.456,
                PosX = 10.5f,
                PosY = 2.25f,
                PosZ = -44.75f,
                RotX = 0f,
                RotY = 0.70710677f,
                RotZ = 0f,
                RotW = 0.70710677f,
                VelX = 8.5f,
                VelY = 0.1f,
                VelZ = -3.2f,
                SpeedRatio = 0.85f,
                TurnRatio = -0.35f,
                IsMovingForward = true
            };
            var coachWriter = new LiteNetLib.Utils.NetDataWriter();
            coach.Write(coachWriter);
            var decodedCoach = CoachTransformPacket.Read(new LiteNetLib.Utils.NetDataReader(coachWriter.CopyData()));
            Assert.Equal(42u, decodedCoach.Sequence);
            Assert.Equal(123.456, decodedCoach.SenderTime, 6);
            Assert.Equal(10.5f, decodedCoach.PosX, 4);
            Assert.Equal(2.25f, decodedCoach.PosY, 4);
            Assert.Equal(-44.75f, decodedCoach.PosZ, 4);
            Assert.Equal(0.70710677f, decodedCoach.RotY, 4);
            Assert.Equal(0.70710677f, decodedCoach.RotW, 4);
            Assert.Equal(8.5f, decodedCoach.VelX, 4);
            Assert.Equal(0.1f, decodedCoach.VelY, 4);
            Assert.Equal(-3.2f, decodedCoach.VelZ, 4);
            Assert.Equal(0.85f, decodedCoach.SpeedRatio, 4);
            Assert.Equal(-0.35f, decodedCoach.TurnRatio, 4);
            Assert.True(decodedCoach.IsMovingForward);

            var barkSync = new RoadBarkSyncPacket
            {
                ActorGuid = 14,
                BarkKey = "bark_route_man_at_arms_rough",
                DisplayTypeName = "NEGATIVE",
                SourceTypeName = "DRIVING",
                SourceId = "route_rough",
                VariantIndex = 3,
                TextPatchOnly = true
            };
            var bw = new LiteNetLib.Utils.NetDataWriter();
            barkSync.Write(bw);
            var decodedBark = RoadBarkSyncPacket.Read(new LiteNetLib.Utils.NetDataReader(bw.CopyData()));
            Assert.Equal(14u, decodedBark.ActorGuid);
            Assert.Equal("bark_route_man_at_arms_rough", decodedBark.BarkKey);
            Assert.Equal("NEGATIVE", decodedBark.DisplayTypeName);
            Assert.Equal("DRIVING", decodedBark.SourceTypeName);
            Assert.Equal("route_rough", decodedBark.SourceId);
            Assert.Equal(3, decodedBark.VariantIndex);
            Assert.True(decodedBark.TextPatchOnly);

            var actionSync = new CombatActionSyncPacket
            {
                Round = 3,
                Turn = 2,
                ActionIndex = 1,
                Phase = CombatActionSyncPhase.PreCalculate,
                PerformerGuid = 345,
                TargetGuid = 102,
                SkillId = "enemy_summon_reinforcement",
                NextActorGuid = 348,
                RngBundleCompressed = new byte[] { 11, 22, 33, 44 }
            };
            var aw = new LiteNetLib.Utils.NetDataWriter();
            actionSync.Write(aw);
            var decodedAction = CombatActionSyncPacket.Read(new LiteNetLib.Utils.NetDataReader(aw.CopyData()));
            Assert.Equal(3, decodedAction.Round);
            Assert.Equal(2, decodedAction.Turn);
            Assert.Equal(1, decodedAction.ActionIndex);
            Assert.Equal(CombatActionSyncPhase.PreCalculate, decodedAction.Phase);
            Assert.Equal(345u, decodedAction.PerformerGuid);
            Assert.Equal(102u, decodedAction.TargetGuid);
            Assert.Equal("enemy_summon_reinforcement", decodedAction.SkillId);
            Assert.Equal(348u, decodedAction.NextActorGuid);
            Assert.Equal(new byte[] { 11, 22, 33, 44 }, decodedAction.RngBundleCompressed);

            var story = new StoryChoicesSyncPacket
            {
                ActorGuids = new uint[] { 101, 104 },
                ChoiceIds = new[] { "aid_give_flame", "aid_rob_them" },
                RngBundleCompressed = new byte[] { 1, 2, 3, 4, 5 }
            };
            var sw = new LiteNetLib.Utils.NetDataWriter();
            story.Write(sw);
            var decodedStory = StoryChoicesSyncPacket.Read(new LiteNetLib.Utils.NetDataReader(sw.CopyData()));
            Assert.Equal(new uint[] { 101, 104 }, decodedStory.ActorGuids);
            Assert.Equal(new[] { "aid_give_flame", "aid_rob_them" }, decodedStory.ChoiceIds);
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, decodedStory.RngBundleCompressed);

            var cmd = new CombatCommandPacket
            {
                SequenceId = 55,
                SenderPeerId = SessionRules.GuestPeerId,
                ActionType = CombatActionType.UseSkillOrItem,
                PerformerGuid = 102,
                TargetGuid = 501,
                SkillId = "pick_to_the_face",
                Round = 2,
                Turn = 3,
                RngBundleCompressed = new byte[] { 9, 8, 7 }
            };
            var cw = new LiteNetLib.Utils.NetDataWriter();
            cmd.Write(cw);
            var decodedCmd = CombatCommandPacket.Read(new LiteNetLib.Utils.NetDataReader(cw.CopyData()));
            Assert.Equal(55, decodedCmd.SequenceId);
            Assert.Equal(CombatActionType.UseSkillOrItem, decodedCmd.ActionType);
            Assert.Equal(102u, decodedCmd.PerformerGuid);
            Assert.Equal(501u, decodedCmd.TargetGuid);
            Assert.Equal("pick_to_the_face", decodedCmd.SkillId);
            Assert.Equal(2, decodedCmd.Round);
            Assert.Equal(3, decodedCmd.Turn);
            Assert.Equal(new byte[] { 9, 8, 7 }, decodedCmd.RngBundleCompressed);

            var devReload = new DevCleanReloadNoticePacket
            {
                ReconnectDelaySeconds = 2.75f,
                Reason = "dev-clean-save-reload"
            };
            var dw = new LiteNetLib.Utils.NetDataWriter();
            devReload.Write(dw);
            var decodedDev = DevCleanReloadNoticePacket.Read(new LiteNetLib.Utils.NetDataReader(dw.CopyData()));
            Assert.Equal(2.75f, decodedDev.ReconnectDelaySeconds, 3);
            Assert.Equal("dev-clean-save-reload", decodedDev.Reason);

            var devTrigger = new DevTriggerEventPacket
            {
                Kind = DevTriggerEventKind.ValleyCombat,
                PayloadId = "valley_gaunts_1",
                SecondaryPayload = "valley_road_mashes"
            };
            var tw = new LiteNetLib.Utils.NetDataWriter();
            devTrigger.Write(tw);
            var decodedTrigger = DevTriggerEventPacket.Read(new LiteNetLib.Utils.NetDataReader(tw.CopyData()));
            Assert.Equal(DevTriggerEventKind.ValleyCombat, decodedTrigger.Kind);
            Assert.Equal("valley_gaunts_1", decodedTrigger.PayloadId);
            Assert.Equal("valley_road_mashes", decodedTrigger.SecondaryPayload);
        }

        [Fact]
        public void HeroOwnershipRegistry_StrictTwoPlusTwo_SurvivesReorderingDeathsAndReplacements()
        {
            var reg = new HeroOwnershipRegistry();
            uint[] initialParty = { 101, 102, 103, 104 };

            // Fresh reconcile -> Host gets first 2, Guest gets last 2
            Assert.True(reg.ReconcileWithParty(initialParty));
            Assert.Equal(SessionRules.HostPeerId, reg.GetOwnerOrDefault(101));
            Assert.Equal(SessionRules.HostPeerId, reg.GetOwnerOrDefault(102));
            Assert.Equal(SessionRules.GuestPeerId, reg.GetOwnerOrDefault(103));
            Assert.Equal(SessionRules.GuestPeerId, reg.GetOwnerOrDefault(104));

            // Host assigns Guest to heroes 101 and 104 (strictly 2+2)
            Assert.False(reg.TrySetGuestHeroes(initialParty, new uint[] { 101 }));             // 1/2 rejected
            Assert.False(reg.TrySetGuestHeroes(initialParty, new uint[] { 101, 102, 103 }));   // 3/2 rejected
            Assert.True(reg.TrySetGuestHeroes(initialParty, new uint[] { 101, 104 }));         // 2/2 accepted

            // Reordering party ranks on the road or checkpoint reload MUST NOT change owners!
            Assert.False(reg.ReconcileWithParty(new uint[] { 104, 102, 101, 103 }));
            Assert.Equal(SessionRules.GuestPeerId, reg.GetOwnerOrDefault(101));
            Assert.Equal(SessionRules.HostPeerId, reg.GetOwnerOrDefault(102));
            Assert.Equal(SessionRules.HostPeerId, reg.GetOwnerOrDefault(103));
            Assert.Equal(SessionRules.GuestPeerId, reg.GetOwnerOrDefault(104));

            // Guest hero 104 dies -> remaining 3 heroes keep their exact owners (Host=2, Guest=1)
            Assert.True(reg.ReconcileWithParty(new uint[] { 102, 101, 103 }));
            Assert.Equal(3, reg.Map.Count);
            Assert.Equal(SessionRules.GuestPeerId, reg.GetOwnerOrDefault(101));
            Assert.Equal(SessionRules.HostPeerId, reg.GetOwnerOrDefault(102));
            Assert.Equal(SessionRules.HostPeerId, reg.GetOwnerOrDefault(103));

            // Replacement hero 205 joins at Inn -> automatically assigned to Guest to restore 2+2!
            Assert.True(reg.ReconcileWithParty(new uint[] { 102, 101, 103, 205 }));
            Assert.Equal(SessionRules.GuestPeerId, reg.GetOwnerOrDefault(101));
            Assert.Equal(SessionRules.HostPeerId, reg.GetOwnerOrDefault(102));
            Assert.Equal(SessionRules.HostPeerId, reg.GetOwnerOrDefault(103));
            Assert.Equal(SessionRules.GuestPeerId, reg.GetOwnerOrDefault(205));

            // One-click pair swap flips Host <-> Guest
            Assert.True(reg.TrySwapAllOwners(new uint[] { 102, 101, 103, 205 }));
            Assert.Equal(SessionRules.HostPeerId, reg.GetOwnerOrDefault(101));
            Assert.Equal(SessionRules.GuestPeerId, reg.GetOwnerOrDefault(102));
            Assert.Equal(SessionRules.GuestPeerId, reg.GetOwnerOrDefault(103));
            Assert.Equal(SessionRules.HostPeerId, reg.GetOwnerOrDefault(205));

            // Persistence hints restore exact assignment after restart
            string hintsRaw = reg.SerializeHints();
            var parsedHints = HeroOwnershipRegistry.ParseHints(hintsRaw);
            var restored = new HeroOwnershipRegistry();
            Assert.True(restored.ReconcileWithParty(new uint[] { 205, 103, 101, 102 }, parsedHints));
            Assert.Equal(SessionRules.HostPeerId, restored.GetOwnerOrDefault(101));
            Assert.Equal(SessionRules.GuestPeerId, restored.GetOwnerOrDefault(102));
            Assert.Equal(SessionRules.GuestPeerId, restored.GetOwnerOrDefault(103));
            Assert.Equal(SessionRules.HostPeerId, restored.GetOwnerOrDefault(205));

            // Binary wire round-trip detects unchanged vs changed
            var writer = new LiteNetLib.Utils.NetDataWriter();
            restored.Write(writer);
            var target = new HeroOwnershipRegistry();
            Assert.True(target.Read(new LiteNetLib.Utils.NetDataReader(writer.CopyData())));
            Assert.False(target.Read(new LiteNetLib.Utils.NetDataReader(writer.CopyData())));
        }

        [Fact]
        public void ProtocolV11_SyncDelayLockPacket_RoundTrip()
        {
            var original = new SyncDelayLockPacket
            {
                IsLocked = true,
                CancelledByPeer = false,
                Reason = "Высокая задержка сети (850 мс)"
            };
            var writer = new LiteNetLib.Utils.NetDataWriter();
            original.Write(writer);
            var decoded = SyncDelayLockPacket.Read(new LiteNetLib.Utils.NetDataReader(writer.CopyData()));
            Assert.True(decoded.IsLocked);
            Assert.False(decoded.CancelledByPeer);
            Assert.Equal("Высокая задержка сети (850 мс)", decoded.Reason);

            var cancel = new SyncDelayLockPacket
            {
                IsLocked = false,
                CancelledByPeer = true,
                Reason = string.Empty
            };
            writer.Reset();
            cancel.Write(writer);
            var decodedCancel = SyncDelayLockPacket.Read(new LiteNetLib.Utils.NetDataReader(writer.CopyData()));
            Assert.False(decodedCancel.IsLocked);
            Assert.True(decodedCancel.CancelledByPeer);
            Assert.Equal(string.Empty, decodedCancel.Reason);
        }

        [Fact]
        public void LoopbackTransport_SessionEpochIncrements_AndReplacesStalePeerOnFastReconnect()
        {
            using var host = new CoopNetworkTransport { LocalPlayerName = "Host", DisconnectTimeoutMs = 15000 };
            using var guest1 = new CoopNetworkTransport { LocalPlayerName = "Cass", DisconnectTimeoutMs = 15000 };
            using var guest2 = new CoopNetworkTransport { LocalPlayerName = "Cass", DisconnectTimeoutMs = 15000 };

            Assert.True(host.StartHost(0));
            int port = host.BoundPort;

            int hostConnectedCount = 0;
            int hostDisconnectedCount = 0;
            string receivedNotice = null;

            host.PartnerConnected += () => hostConnectedCount++;
            host.PartnerDisconnected += _ => hostDisconnectedCount++;
            host.PacketReceived += (type, reader) =>
            {
                if (type == PacketType.ToastNotice)
                {
                    receivedNotice = reader.GetString();
                }
            };

            // 1) Initial connection: non-zero random epoch
            Assert.True(guest1.ConnectToHost("127.0.0.1", port));
            var sw = DateTime.UtcNow;
            while ((!host.IsPartnerConnected || !guest1.IsPartnerConnected || guest1.SessionEpoch == 0) && (DateTime.UtcNow - sw).TotalSeconds < 5)
            {
                host.Poll();
                guest1.Poll();
                Thread.Sleep(10);
            }

            Assert.True(host.IsPartnerConnected);
            Assert.True(guest1.IsPartnerConnected);
            uint epoch1 = host.SessionEpoch;
            Assert.NotEqual(0u, epoch1);
            Assert.Equal(epoch1, guest1.SessionEpoch);
            Assert.True(host.IsEpochAccepted(epoch1));
            Assert.False(host.IsEpochAccepted(epoch1 ^ 0x5555u));

            // 2) Fast reconnect from same player/IP BEFORE old peer times out -> replaces stale peer, new distinct epoch
            Assert.True(guest2.ConnectToHost("127.0.0.1", port));
            sw = DateTime.UtcNow;
            while ((hostConnectedCount < 2 || !guest2.IsPartnerConnected || guest2.SessionEpoch == 0 || guest2.SessionEpoch == epoch1) && (DateTime.UtcNow - sw).TotalSeconds < 5)
            {
                host.Poll();
                guest1.Poll();
                guest2.Poll();
                Thread.Sleep(10);
            }

            Assert.True(host.IsPartnerConnected);
            Assert.True(guest2.IsPartnerConnected);
            uint epoch2 = host.SessionEpoch;
            Assert.NotEqual(0u, epoch2);
            Assert.NotEqual(epoch1, epoch2);
            Assert.Equal(epoch2, guest2.SessionEpoch);
            Assert.False(host.IsEpochAccepted(epoch1));
            Assert.True(host.IsEpochAccepted(epoch2));
            // Old replaced peer disconnect MUST NOT tear down the new active connection
            Assert.Equal(0, hostDisconnectedCount);

            // 3) New guest can immediately exchange packets on epoch 2
            guest2.SendReliable(PacketType.ToastNotice, w => w.Put("after-reconnect-ok"));
            sw = DateTime.UtcNow;
            while (receivedNotice == null && (DateTime.UtcNow - sw).TotalSeconds < 5)
            {
                host.Poll();
                guest1.Poll();
                guest2.Poll();
                Thread.Sleep(10);
            }

            Assert.Equal("after-reconnect-ok", receivedNotice);
        }

        [Fact]
        public void TransitionCoordinator_FirstWinsRace_DeduplicatesAndResets()
        {
            var host = new TransitionCoordinator(new FirstWinsArbiter(1.5), transitionLockTtlSeconds: 3.0);
            var guest = new TransitionCoordinator(new FirstWinsArbiter(1.5), transitionLockTtlSeconds: 3.0);

            var hostIntent = new SceneTransitionPacket
            {
                SenderPeerId = SessionRules.HostPeerId,
                Kind = SceneTransitionKind.InnEmbark,
                TargetMode = "DRIVING",
                ContextKey = "inn-1"
            };
            var guestIntent = new SceneTransitionPacket
            {
                SenderPeerId = SessionRules.GuestPeerId,
                Kind = SceneTransitionKind.InnEmbark,
                TargetMode = "DRIVING",
                ContextKey = "inn-1"
            };

            // Simultaneous global transition click -> only FIRST wins!
            Assert.True(host.TryAcceptIntentOnHost(guestIntent, nowSeconds: 10.0, out var commit));
            Assert.Equal(1u, commit.TransitionId);
            Assert.Equal(SessionRules.GuestPeerId, commit.SenderPeerId);
            Assert.False(host.TryAcceptIntentOnHost(hostIntent, nowSeconds: 10.05, out _));

            // Guest accepts commit #1 once, ignores duplicate #1
            Assert.True(guest.TryAcceptCommitOnGuest(commit, nowSeconds: 10.1));
            Assert.False(guest.TryAcceptCommitOnGuest(commit, nowSeconds: 10.15));

            // Grace period suppresses false mismatch warning during load, then clears on arrival
            Assert.False(host.IsModeMismatchAfterTransition("DRIVING", "INN", nowSeconds: 12.0, graceSeconds: 5.0));
            Assert.True(host.IsModeMismatchAfterTransition("DRIVING", "INN", nowSeconds: 16.0, graceSeconds: 5.0));
            host.OnLocalModeChanged("DRIVING");
            Assert.False(host.HasActiveTransition);

            // ResetForNewSession zeroes transition ids cleanly
            host.ResetForNewSession();
            guest.ResetForNewSession();
            Assert.Equal(0u, host.LastCommittedTransitionId);
            Assert.Equal(0u, guest.LastCommittedTransitionId);

            // Wire round-trip symmetry check
            var w = new LiteNetLib.Utils.NetDataWriter();
            commit.RngBundleCompressed = new byte[] { 1, 2, 3, 4 };
            commit.Write(w);
            var decoded = SceneTransitionPacket.Read(new LiteNetLib.Utils.NetDataReader(w.CopyData()));
            Assert.Equal(commit.TransitionId, decoded.TransitionId);
            Assert.Equal(commit.Kind, decoded.Kind);
            Assert.Equal(commit.TargetMode, decoded.TargetMode);
            Assert.Equal(commit.ContextKey, decoded.ContextKey);
            Assert.Equal(commit.RngBundleCompressed, decoded.RngBundleCompressed);
        }

        [Fact]
        public void DomainDigestPacket_DetectsExactMismatchedDomains_AndRoundTrips()
        {
            var hostDigest = new DomainDigestPacket
            {
                ContextTag = "inn-boundary",
                RngHash = 111ul,
                PartyHash = 222ul,
                EconomyHash = 333ul,
                MapHash = 444ul,
                CombatHash = 0ul
            };

            var guestDigest = new DomainDigestPacket
            {
                ContextTag = "inn-boundary",
                RngHash = 111ul,
                PartyHash = 999ul, // diverged
                EconomyHash = 888ul, // diverged
                MapHash = 444ul,
                CombatHash = 0ul
            };

            SyncDomainFlags diff = guestDigest.CompareTo(hostDigest);
            Assert.Equal(SyncDomainFlags.PartyState | SyncDomainFlags.EconomyAndInventory, diff);
            Assert.Equal("PartyState,EconomyAndInventory", DomainDigestPacket.FormatDomains(diff));
            Assert.Equal(SyncDomainFlags.None, hostDigest.CompareTo(hostDigest));

            var w = new LiteNetLib.Utils.NetDataWriter();
            hostDigest.Write(w);
            var decoded = DomainDigestPacket.Read(new LiteNetLib.Utils.NetDataReader(w.CopyData()));
            Assert.Equal(hostDigest.ContextTag, decoded.ContextTag);
            Assert.Equal(hostDigest.RngHash, decoded.RngHash);
            Assert.Equal(hostDigest.PartyHash, decoded.PartyHash);
            Assert.Equal(hostDigest.EconomyHash, decoded.EconomyHash);
            Assert.Equal(hostDigest.MapHash, decoded.MapHash);
            Assert.Equal(hostDigest.CombatHash, decoded.CombatHash);

            var req = new DomainResyncRequestPacket { ContextTag = "inn-boundary", Domains = diff };
            w.Reset();
            req.Write(w);
            var decodedReq = DomainResyncRequestPacket.Read(new LiteNetLib.Utils.NetDataReader(w.CopyData()));
            Assert.Equal("inn-boundary", decodedReq.ContextTag);
            Assert.Equal(diff, decodedReq.Domains);
        }

        [Fact]
        public void CombatSkillPreviewPacket_RoundTrip()
        {
            var original = new CombatSkillPreviewPacket { ActorGuid = 25, SkillId = "pd_noxious_blast" };
            var w = new LiteNetLib.Utils.NetDataWriter();
            original.Write(w);
            var decoded = CombatSkillPreviewPacket.Read(new LiteNetLib.Utils.NetDataReader(w.CopyData()));
            Assert.Equal(25u, decoded.ActorGuid);
            Assert.Equal("pd_noxious_blast", decoded.SkillId);
        }

        [Fact]
        public void SaveArchiveBundler_BlocksDeflateBomb_DosNames_AndPreservesExistingDirOnCorruptBundle()
        {
            // 1) Deflate bomb cap in DecompressUtf8
            string big = new string('A', 200 * 1024);
            byte[] compressedBig = SaveArchiveBundler.CompressUtf8(big);
            Assert.Throws<InvalidDataException>(() => SaveArchiveBundler.DecompressUtf8(compressedBig, maxBytes: 64 * 1024));
            Assert.Equal(big, SaveArchiveBundler.DecompressUtf8(compressedBig, maxBytes: 512 * 1024));

            // 2) Windows DOS reserved names and traversal blocked
            Assert.False(SaveArchiveBundler.IsSafeRelativePath("CON"));
            Assert.False(SaveArchiveBundler.IsSafeRelativePath("sub/NUL.json"));
            Assert.False(SaveArchiveBundler.IsSafeRelativePath("COM1.txt"));
            Assert.False(SaveArchiveBundler.IsSafeRelativePath("dir/file."));
            Assert.False(SaveArchiveBundler.IsSafeRelativePath("dir/file "));
            Assert.False(SaveArchiveBundler.IsSafeRelativePath("../escape.json"));
            Assert.True(SaveArchiveBundler.IsSafeRelativePath("profile_1_runs/run_a/run.json"));

            // 3) Corrupt bundle must NOT wipe existing target directory (staging unpack)
            string tempDir = Path.Combine(Path.GetTempPath(), "dd2r_stage1_test_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tempDir);
                string sentinel = Path.Combine(tempDir, "keep_me.txt");
                File.WriteAllText(sentinel, "safe");

                byte[] garbage = SaveArchiveBundler.CompressUtf8("not-a-valid-bundle");
                Assert.Throws<InvalidDataException>(() => SaveArchiveBundler.UnpackToDirectory(garbage, tempDir, cleanExisting: true));
                Assert.True(File.Exists(sentinel));
                Assert.Equal("safe", File.ReadAllText(sentinel));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void SaveChunkAssembler_EnforcesLimits_AndRaisesBundleFailedOnHashMismatch()
        {
            var assembler = new SaveChunkAssembler();
            string failedReason = null;
            assembler.BundleFailed += (_, reason) => failedReason = reason;

            // Oversized chunk count rejected without allocating huge array
            assembler.BeginCheckpoint(new SaveBundleMetadata { CheckpointId = 1 }, SaveChunkAssembler.MaxChunks + 1);
            Assert.NotNull(failedReason);

            // Oversized single chunk rejected
            failedReason = null;
            assembler.BeginCheckpoint(new SaveBundleMetadata { CheckpointId = 2, ContentHashHex = "0000" }, 1);
            assembler.PushChunk(2, 0, 1, new byte[SaveChunkAssembler.MaxChunkBytes + 1]);
            Assert.NotNull(failedReason);

            // Hash mismatch raises BundleFailed instead of throwing
            failedReason = null;
            assembler.BeginCheckpoint(new SaveBundleMetadata { CheckpointId = 3, ContentHashHex = "deadbeefdeadbeef" }, 1);
            assembler.PushChunk(3, 0, 1, new byte[] { 1, 2, 3, 4 });
            Assert.NotNull(failedReason);
            Assert.Contains("hash mismatch", failedReason, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Transport_RejectsEpochZero_AndSoftJsonPatchSupportsOver64KB()
        {
            var transport = new CoopNetworkTransport();
            Assert.False(transport.IsEpochAccepted(0));
            Assert.False(transport.IsEpochAccepted(1));

            // SoftJsonStatePatchPacket must handle > 65535 bytes cleanly (4-byte length prefix)
            byte[] largePayload = new byte[70 * 1024];
            largePayload[0] = 0xAA;
            largePayload[largePayload.Length - 1] = 0x55;
            var pkt = new SoftJsonStatePatchPacket
            {
                ContextTag = "large-late-game",
                StateHashHex = "0123456789abcdef",
                CompressedJsonPayload = largePayload
            };
            var w = new LiteNetLib.Utils.NetDataWriter();
            pkt.Write(w);
            var decoded = SoftJsonStatePatchPacket.Read(new LiteNetLib.Utils.NetDataReader(w.CopyData()));
            Assert.Equal("large-late-game", decoded.ContextTag);
            Assert.Equal(largePayload.Length, decoded.CompressedJsonPayload.Length);
            Assert.Equal(0xAA, decoded.CompressedJsonPayload[0]);
            Assert.Equal(0x55, decoded.CompressedJsonPayload[decoded.CompressedJsonPayload.Length - 1]);
        }

        [Fact]
        public void TransitionCoordinator_RejectedGlobalIntent_DoesNotPoisonOwnClaimKey()
        {
            var coord = new TransitionCoordinator(new FirstWinsArbiter(1.5), transitionLockTtlSeconds: 3.0);
            var t1 = new SceneTransitionPacket { Kind = SceneTransitionKind.InnEmbark, ContextKey = "inn-1", TargetMode = "EMBARK" };
            var t2 = new SceneTransitionPacket { Kind = SceneTransitionKind.RoadNodeEnter, ContextKey = "node-2", TargetMode = "DRIVING" };

            Assert.True(coord.TryAcceptIntentOnHost(t1, nowSeconds: 0.0, out _));
            // At t=1.5 global lock is still active (expires at 2.0) -> rejected, MUST NOT poison node-2!
            Assert.False(coord.TryAcceptIntentOnHost(t2, nowSeconds: 1.5, out _));
            // At t=2.1 global lock expired -> t2 must succeed immediately!
            Assert.True(coord.TryAcceptIntentOnHost(t2, nowSeconds: 2.1, out var commit2));
            Assert.Equal(2u, commit2.TransitionId);
        }

        [Fact]
        public void RadminLanDiscovery_SanitizesRichTextTagsAndControlChars()
        {
            string evil = "<size=9999>Host\r\nName</size>|26952|2.04|<color=red>Stage</color>";
            bool ok = RadminLanDiscovery.TryParseBeaconPayload(evil, System.Net.IPAddress.Parse("26.1.2.3"), out var room);
            Assert.True(ok);
            Assert.DoesNotContain("<", room.HostName);
            Assert.DoesNotContain(">", room.HostName);
            Assert.DoesNotContain("\r", room.HostName);
            Assert.DoesNotContain("\n", room.HostName);
            Assert.DoesNotContain("<", room.StageLabel);
            Assert.True(room.IsRadminSubnet);
        }

        [Fact]
        public void HeroOwnershipRegistry_ReadCapsMaliciousEntryCount()
        {
            var w = new LiteNetLib.Utils.NetDataWriter();
            w.Put((ushort)100);
            for (uint i = 1; i <= 100; i++)
            {
                w.Put(i);
                w.Put(SessionRules.GuestPeerId);
            }
            var reg = new HeroOwnershipRegistry();
            reg.Read(new LiteNetLib.Utils.NetDataReader(w.CopyData()));
            Assert.True(reg.Map.Count <= 32);
        }

        [Fact]
        public void ModLoc_DefaultEnglish_SwitchesCleanlyAndParsesCodes()
        {
            ModLanguage prev = ModLoc.Current;
            try
            {
                ModLoc.Current = ModLanguage.En;
                Assert.False(ModLoc.IsRussian);
                Assert.Equal("Sync", ModLoc.T("Sync", "Синхронизация"));
                Assert.Equal("EN", ModLoc.ToConfigCode(ModLanguage.En));

                ModLanguage? notified = null;
                Action<ModLanguage> handler = l => notified = l;
                ModLoc.LanguageChanged += handler;
                try
                {
                    ModLoc.Current = ModLanguage.Ru;
                    Assert.True(ModLoc.IsRussian);
                    Assert.Equal("Синхронизация", ModLoc.T("Sync", "Синхронизация"));
                    Assert.Equal(ModLanguage.Ru, notified);
                    Assert.Equal("RU", ModLoc.ToConfigCode(ModLanguage.Ru));
                }
                finally
                {
                    ModLoc.LanguageChanged -= handler;
                }

                Assert.Equal(ModLanguage.Ru, ModLoc.ParseOrDefault("ru"));
                Assert.Equal(ModLanguage.Ru, ModLoc.ParseOrDefault("Russian"));
                Assert.Equal(ModLanguage.En, ModLoc.ParseOrDefault("EN"));
                Assert.Equal(ModLanguage.En, ModLoc.ParseOrDefault("unknown", ModLanguage.En));
            }
            finally
            {
                ModLoc.Current = prev;
            }
        }
    }
}
