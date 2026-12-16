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

                PingMarkerPacket receivedPing = null;
                host.PacketReceived += (type, reader) =>
                {
                    if (type == PacketType.PingMarker)
                    {
                        receivedPing = PingMarkerPacket.Read(reader);
                    }
                };

                Assert.True(guest.ConnectToHost("127.0.0.1", port));

                var sw = DateTime.UtcNow;
                while ((!host.IsPartnerConnected || !guest.IsPartnerConnected) && (DateTime.UtcNow - sw).TotalSeconds < 5)
                {
                    host.Poll();
                    guest.Poll();
                    Thread.Sleep(10);
                }

                Assert.True(host.IsPartnerConnected);
                Assert.True(guest.IsPartnerConnected);

                // Guest sends an RMB ping
                guest.SendBulkOrPing(PacketType.PingMarker, new PingMarkerPacket
                {
                    SenderPeerId = SessionRules.GuestPeerId,
                    SenderName = "Cass",
                    TargetKind = PingTargetKind.RoadForkOption,
                    TargetIndex = 2,
                    TargetKey = "fork_right"
                }.Write);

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
                while ((receivedBytes == null || receivedPing == null) && (DateTime.UtcNow - sw).TotalSeconds < 8)
                {
                    host.Poll();
                    guest.Poll();
                    Thread.Sleep(10);
                }

                Assert.NotNull(receivedPing);
                Assert.Equal(2, receivedPing.TargetIndex);
                Assert.Equal("Cass", receivedPing.SenderName);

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
    }
}
