using System;
using System.IO;
using System.Net;
using System.Threading;
using Xunit;
using Dd2RadminCoop.Core.Domain;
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
        public void VoteCoordinator_VotingMode_UnanimousAndCoinFlip5050Work()
        {
            var rules = new SessionRules { ForkVotingEnabled = true, VoteTimeoutSeconds = 15 };
            var votes = new VoteCoordinator();

            // 1) Unanimous agreement after revoting
            votes.OpenDecision(VoteCategory.RoadFork, "fork-1", 3, rules);
            Assert.Equal(VoteSubmitStatus.RecordedWaitingPartner, votes.SubmitClick(SessionRules.HostPeerId, 0, rules, true, out _));
            Assert.Equal(VoteSubmitStatus.RecordedWaitingPartner, votes.SubmitClick(SessionRules.GuestPeerId, 2, rules, true, out _));
            // Host changes vote to match Guest
            var revoteStatus = votes.SubmitClick(SessionRules.HostPeerId, 2, rules, true, out var unanimous);
            Assert.Equal(VoteSubmitStatus.ResolvedImmediately, revoteStatus);
            Assert.Equal(2, unanimous.WinningOption);
            Assert.Equal(VoteResolutionReason.UnanimousVote, unanimous.Reason);

            // 2) Tie 1 vs 1 resolved by 50/50 coinflip at timeout
            votes.OpenDecision(VoteCategory.RoadFork, "fork-2", 3, rules);
            votes.SubmitClick(SessionRules.HostPeerId, 0, rules, true, out _);
            votes.SubmitClick(SessionRules.GuestPeerId, 2, rules, true, out _);

            Assert.Null(votes.TickHostTimeout(10f));
            var tieRes = votes.TickHostTimeout(6f, _ => 1); // coin=1 -> Guest choice wins
            Assert.NotNull(tieRes);
            Assert.True(tieRes.WasCoinFlip);
            Assert.Equal(2, tieRes.WinningOption);

            // 3) Single voter wins if partner stayed silent
            votes.OpenDecision(VoteCategory.RoadFork, "fork-3", 3, rules);
            votes.SubmitClick(SessionRules.GuestPeerId, 1, rules, true, out _);
            var singleRes = votes.TickHostTimeout(20f);
            Assert.Equal(1, singleRes.WinningOption);
            Assert.Equal(VoteResolutionReason.SingleVoterGuest, singleRes.Reason);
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

            var queue = new SpendApprovalQueue();
            var req = queue.Enqueue(SpendKind.SkillUpgrade, 230, 0, "plg_noxious_blast", "Чумной Доктор: Ядовитый взрыв", 1, "Мастерство");
            Assert.Single(queue.PendingRequests);
            Assert.True(queue.TryResolve(req.RequestId, approved: true, reason: "Одобрено Хостом", out var decision));
            Assert.True(decision.Approved);
            Assert.Empty(queue.PendingRequests);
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
        public void SessionRules_FullSyncMode_RoundTripAndPermissions()
        {
            var fullSync = new SessionRules { FullSyncMode = true, GuestHeroSlots = new[] { 1, 3 } };
            Assert.True(fullSync.ShouldSyncWindows());
            Assert.True(fullSync.ShouldSyncAltarWindows());
            Assert.True(fullSync.ShouldSyncInnAndCrossroadsWindows());
            Assert.False(fullSync.ShouldShowReadyBarrier());
            Assert.True(fullSync.CanTriggerKeyDecision(SessionRules.GuestPeerId));
            Assert.True(fullSync.CanTriggerEmbark(SessionRules.GuestPeerId));
            Assert.True(fullSync.CanSpendOrPickFork(SessionRules.GuestPeerId));

            var freeMode = new SessionRules { FullSyncMode = false };
            Assert.False(freeMode.ShouldSyncWindows());
            Assert.False(freeMode.ShouldSyncAltarWindows());
            Assert.False(freeMode.ShouldSyncInnAndCrossroadsWindows());
            Assert.False(freeMode.ShouldShowReadyBarrier());
            Assert.True(freeMode.CanTriggerKeyDecision(SessionRules.HostPeerId));
            Assert.True(freeMode.CanTriggerKeyDecision(SessionRules.GuestPeerId));
            Assert.True(freeMode.CanTriggerEmbark(SessionRules.GuestPeerId));
            Assert.True(freeMode.CanSpendOrPickFork(SessionRules.GuestPeerId));

            var writer = new LiteNetLib.Utils.NetDataWriter();
            freeMode.Write(writer);
            var reader = new LiteNetLib.Utils.NetDataReader(writer.CopyData());
            var decoded = SessionRules.Read(reader);
            Assert.False(decoded.FullSyncMode);
            Assert.False(decoded.SyncInnAndCrossroadsTabs);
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
        public void ProtocolV10_HostScreenStateStoryCombatRngActionAndDevPackets_RoundTrip()
        {
            Assert.Equal(15, ProtocolConstants.ProtocolVersion);

            var screenState = new HostScreenStatePacket
            {
                GameModeName = "DRIVING",
                ActiveSubScreenKey = "InnUpgradeSkills",
                ActiveSubScreenIndex = 2,
                RoadNodeScreen = HostRoadNodeScreenKind.Hospital,
                HospitalTabIndex = 1,
                HospitalOrTrainerActorGuid = 12,
                TrainerPathPanelOpen = true,
                CommonCharacterSheetOpen = true,
                CharacterSheetActorGuid = 14,
                CharacterSheetTab = 3,
                SkillLoadoutOpen = true,
                CommonInventoryOpen = true,
                CommonStagecoachOpen = false,
                CrossroadsPreviewActorGuid = 15,
                CrossroadsPathPanelOpen = true,
                CrossroadsLoadoutPanelOpen = false,
                SelectedBossId = "act_02"
            };
            var hsw = new LiteNetLib.Utils.NetDataWriter();
            screenState.Write(hsw);
            var decodedScreen = HostScreenStatePacket.Read(new LiteNetLib.Utils.NetDataReader(hsw.CopyData()));
            Assert.Equal("DRIVING", decodedScreen.GameModeName);
            Assert.Equal("InnUpgradeSkills", decodedScreen.ActiveSubScreenKey);
            Assert.Equal(2, decodedScreen.ActiveSubScreenIndex);
            Assert.Equal(HostRoadNodeScreenKind.Hospital, decodedScreen.RoadNodeScreen);
            Assert.Equal(1, decodedScreen.HospitalTabIndex);
            Assert.Equal(12u, decodedScreen.HospitalOrTrainerActorGuid);
            Assert.True(decodedScreen.TrainerPathPanelOpen);
            Assert.True(decodedScreen.CommonCharacterSheetOpen);
            Assert.Equal(14u, decodedScreen.CharacterSheetActorGuid);
            Assert.Equal(3, decodedScreen.CharacterSheetTab);
            Assert.True(decodedScreen.SkillLoadoutOpen);
            Assert.True(decodedScreen.CommonInventoryOpen);
            Assert.False(decodedScreen.CommonStagecoachOpen);
            Assert.Equal(15u, decodedScreen.CrossroadsPreviewActorGuid);
            Assert.True(decodedScreen.CrossroadsPathPanelOpen);
            Assert.False(decodedScreen.CrossroadsLoadoutPanelOpen);
            Assert.Equal("act_02", decodedScreen.SelectedBossId);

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

            // 1) Initial connection: epoch = 1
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
            Assert.Equal(1u, host.SessionEpoch);
            Assert.Equal(1u, guest1.SessionEpoch);
            Assert.True(host.IsEpochAccepted(1u));
            Assert.False(host.IsEpochAccepted(99u));

            // 2) Fast reconnect from same player/IP BEFORE old peer times out -> replaces stale peer, epoch = 2
            Assert.True(guest2.ConnectToHost("127.0.0.1", port));
            sw = DateTime.UtcNow;
            while ((hostConnectedCount < 2 || !guest2.IsPartnerConnected || guest2.SessionEpoch != 2u) && (DateTime.UtcNow - sw).TotalSeconds < 5)
            {
                host.Poll();
                guest1.Poll();
                guest2.Poll();
                Thread.Sleep(10);
            }

            Assert.True(host.IsPartnerConnected);
            Assert.True(guest2.IsPartnerConnected);
            Assert.Equal(2u, host.SessionEpoch);
            Assert.Equal(2u, guest2.SessionEpoch);
            Assert.False(host.IsEpochAccepted(1u));
            Assert.True(host.IsEpochAccepted(2u));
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
    }
}
