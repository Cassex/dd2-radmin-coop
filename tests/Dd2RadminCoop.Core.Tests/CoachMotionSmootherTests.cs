using System;
using System.Collections.Generic;
using System.Threading;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Network;
using Dd2RadminCoop.Core.Protocol;
using Xunit;

namespace Dd2RadminCoop.Core.Tests
{
    public sealed class CoachMotionSmootherTests
    {
        private static CoachTransformPacket MakePacket(
            uint seq,
            double senderTime,
            CoachVec3 pos,
            CoachVec3 vel,
            CoachQuat rot,
            float speedRatio = 1f,
            float turnRatio = 0f,
            bool movingForward = true)
        {
            return new CoachTransformPacket
            {
                Sequence = seq,
                SenderTime = senderTime,
                PosX = pos.X,
                PosY = pos.Y,
                PosZ = pos.Z,
                RotX = rot.X,
                RotY = rot.Y,
                RotZ = rot.Z,
                RotW = rot.W,
                VelX = vel.X,
                VelY = vel.Y,
                VelZ = vel.Z,
                SpeedRatio = speedRatio,
                TurnRatio = turnRatio,
                IsMovingForward = movingForward
            };
        }

        private static CoachQuat YawQuat(float degrees)
        {
            double rad = degrees * (Math.PI / 180.0) * 0.5;
            return new CoachQuat(0f, (float)Math.Sin(rad), 0f, (float)Math.Cos(rad));
        }

        [Fact]
        public void SteadyDriving_25HzTo50Hz_ProducesSmoothConstantVelocityWithoutSawtoothSpikes()
        {
            var smoother = new CoachMotionSmoother();
            const float speed = 12f; // m/s along +Z
            const float fixedDt = 0.02f;
            const double latency = 0.04;

            var pos = CoachVec3.Zero;
            var rot = CoachQuat.Identity;
            uint seq = 0;

            var measuredSpeeds = new List<float>();
            var measuredAccels = new List<float>();
            float prevSpeed = speed;
            int teleportCount = 0;

            for (int tick = 0; tick < 150; tick++) // 3.0 seconds at 50 Hz
            {
                double simTime = tick * fixedDt;

                // Driver sends every 2 ticks (25 Hz)
                if (tick % 2 == 0)
                {
                    var driverPos = new CoachVec3(0f, 0f, (float)(simTime * speed));
                    var pkt = MakePacket(++seq, simTime, driverPos, new CoachVec3(0f, 0f, speed), CoachQuat.Identity);
                    Assert.True(smoother.PushSnapshot(pkt, simTime + latency));
                }

                double passengerNow = simTime + latency;
                var sample = smoother.Sample(passengerNow, fixedDt, pos, rot);
                if (!sample.HasValidPose) continue;

                if (sample.HardTeleport)
                {
                    teleportCount++;
                    pos = sample.Position;
                    rot = sample.Rotation;
                    continue;
                }

                float stepSpeed = CoachVec3.Distance(pos, sample.Position) / fixedDt;
                if (tick >= 25) // after initial settle
                {
                    measuredSpeeds.Add(stepSpeed);
                    measuredAccels.Add(Math.Abs(stepSpeed - prevSpeed) / fixedDt);
                }
                prevSpeed = stepSpeed;
                pos = sample.Position;
                rot = sample.Rotation;
            }

            Assert.True(teleportCount <= 1);
            Assert.NotEmpty(measuredSpeeds);

            float minSpd = float.MaxValue;
            float maxSpd = float.MinValue;
            float maxAccel = 0f;
            foreach (float s in measuredSpeeds)
            {
                if (s < minSpd) minSpd = s;
                if (s > maxSpd) maxSpd = s;
            }
            foreach (float a in measuredAccels)
            {
                if (a > maxAccel) maxAccel = a;
            }

            // Old Lerp(0.36) had massive speed oscillation (6..18 m/s) and >150 m/s^2 jerks!
            Assert.InRange(minSpd, 10.5f, 13.5f);
            Assert.InRange(maxSpd, 10.5f, 13.5f);
            Assert.True(maxAccel < 15f, $"Expected smooth acceleration < 15 m/s^2, got {maxAccel:F2}");
        }

        [Fact]
        public void HighJitterAndPacketLoss_AdaptsBufferAndPreventsTeleportsOrJointSpikes()
        {
            var smoother = new CoachMotionSmoother();
            const float speed = 14f;
            const float fixedDt = 0.02f;
            var rng = new Random(1337);

            // Schedule driver packets with heavy jitter (40..210 ms) and ~18% packet loss
            var scheduled = new List<(double arrivalTime, CoachTransformPacket pkt)>();
            uint seq = 0;
            for (int i = 0; i < 120; i++) // 4.8 seconds at 25 Hz
            {
                double senderTime = i * 0.04;
                seq++;
                if (i > 2 && rng.NextDouble() < 0.18) continue; // packet loss

                double jitter = 0.04 + rng.NextDouble() * 0.17;
                var driverPos = new CoachVec3(0f, 0f, (float)(senderTime * speed));
                var pkt = MakePacket(seq, senderTime, driverPos, new CoachVec3(0f, 0f, speed), CoachQuat.Identity);
                scheduled.Add((senderTime + jitter, pkt));
            }
            scheduled.Sort((a, b) => a.arrivalTime.CompareTo(b.arrivalTime));

            var pos = CoachVec3.Zero;
            var rot = CoachQuat.Identity;
            int nextPktIdx = 0;
            int teleportsAfterStart = 0;
            float maxAccel = 0f;
            float prevStepSpeed = 0f;
            bool hasPrev = false;

            for (int tick = 0; tick < 240; tick++)
            {
                double now = tick * fixedDt;
                while (nextPktIdx < scheduled.Count && scheduled[nextPktIdx].arrivalTime <= now)
                {
                    smoother.PushSnapshot(scheduled[nextPktIdx].pkt, scheduled[nextPktIdx].arrivalTime);
                    nextPktIdx++;
                }

                var sample = smoother.Sample(now, fixedDt, pos, rot);
                if (!sample.HasValidPose) continue;

                if (sample.HardTeleport)
                {
                    if (tick > 20) teleportsAfterStart++;
                    pos = sample.Position;
                    rot = sample.Rotation;
                    hasPrev = false;
                    continue;
                }

                float stepSpeed = CoachVec3.Distance(pos, sample.Position) / fixedDt;
                if (hasPrev)
                {
                    float accel = Math.Abs(stepSpeed - prevStepSpeed) / fixedDt;
                    if (accel > maxAccel) maxAccel = accel;
                }
                prevStepSpeed = stepSpeed;
                hasPrev = true;
                pos = sample.Position;
                rot = sample.Rotation;
            }

            // Buffer must have expanded above minimum delay due to jitter
            Assert.True(smoother.CurrentDelaySec > CoachMotionSmoother.MinBufferDelaySec + 0.02,
                $"Expected adaptive buffer expansion, delay={smoother.CurrentDelaySec:F3}s");
            // No mid-drive hard teleports under jitter/loss
            Assert.Equal(0, teleportsAfterStart);
            // Acceleration must stay bounded by joint protection limit (small tolerance for numeric rounding)
            Assert.True(maxAccel <= CoachMotionSmoother.MaxAccelerationMps2 + 1.5f,
                $"Expected bounded accel <= {CoachMotionSmoother.MaxAccelerationMps2 + 1.5f}, got {maxAccel:F2}");
            // Must actually track near the driver's travelled distance (~4.5s * 14 m/s = ~63 m)
            Assert.True(pos.Z > 50f, $"Stagecoach fell too far behind: Z={pos.Z:F1}");
        }

        [Fact]
        public void LowPassengerFps_MultiFixedUpdateBurst_KeepsMovingSmoothlyWithoutFreezing()
        {
            var smoother = new CoachMotionSmoother();
            const float speed = 10f;
            const float fixedDt = 0.02f;

            // Pre-seed 1.0s of packets
            uint seq = 0;
            for (int i = 0; i <= 25; i++)
            {
                double t = i * 0.04;
                smoother.PushSnapshot(
                    MakePacket(++seq, t, new CoachVec3(0f, 0f, (float)(t * speed)), new CoachVec3(0f, 0f, speed), CoachQuat.Identity),
                    t + 0.03);
            }

            var pos = new CoachVec3(0f, 0f, 5f);
            var rot = CoachQuat.Identity;

            // Warm up at t = 0.60
            double renderFrameTime = 0.60;
            var initSample = smoother.Sample(renderFrameTime, fixedDt, pos, rot);
            pos = initSample.Position;

            // Simulate a 10 FPS stall: 5 FixedUpdate calls in a single render frame (identical wall-clock time!)
            float minBurstStep = float.MaxValue;
            float maxBurstStep = 0f;
            for (int burst = 0; burst < 5; burst++)
            {
                var sample = smoother.Sample(renderFrameTime, fixedDt, pos, rot);
                Assert.True(sample.HasValidPose);
                Assert.False(sample.HardTeleport);

                float stepDist = sample.Position.Z - pos.Z;
                if (stepDist < minBurstStep) minBurstStep = stepDist;
                if (stepDist > maxBurstStep) maxBurstStep = stepDist;
                pos = sample.Position;
            }

            // Expected ~0.20 m per 20ms FixedUpdate tick at 10 m/s
            Assert.InRange(minBurstStep, 0.14f, 0.26f);
            Assert.InRange(maxBurstStep, 0.14f, 0.26f);
        }

        [Fact]
        public void SuddenStop_SettlesSmoothlyWithoutOvershootingOrBouncingBack()
        {
            var smoother = new CoachMotionSmoother();
            const float cruiseSpeed = 10f;
            const float fixedDt = 0.02f;

            var pos = CoachVec3.Zero;
            var rot = CoachQuat.Identity;
            uint seq = 0;

            // Simulate cruise at 10 m/s for 1.0s, then hard braking to 0 over 0.25s (-40 m/s^2)
            float driverZ = 0f;
            float driverV = cruiseSpeed;
            float stopZ = 0f;
            float maxZ = 0f;

            for (int tick = 0; tick < 130; tick++)
            {
                double t = tick * fixedDt;
                if (t >= 1.0)
                {
                    driverV = Math.Max(0f, driverV - 40f * fixedDt);
                }
                driverZ += driverV * fixedDt;
                if (driverV == 0f && stopZ == 0f) stopZ = driverZ;

                if (tick % 2 == 0)
                {
                    smoother.PushSnapshot(
                        MakePacket(++seq, t, new CoachVec3(0f, 0f, driverZ), new CoachVec3(0f, 0f, driverV), CoachQuat.Identity, driverV / cruiseSpeed),
                        t + 0.03);
                }

                var sample = smoother.Sample(t + 0.03, fixedDt, pos, rot);
                if (!sample.HasValidPose) continue;
                pos = sample.Position;
                rot = sample.Rotation;
                if (pos.Z > maxZ) maxZ = pos.Z;
            }

            Assert.True(stopZ > 10f);
            // Must settle tightly at stopZ without wild overshoot or rollback
            Assert.InRange(pos.Z, stopZ - 0.15f, stopZ + 0.15f);
            Assert.True(maxZ < stopZ + 0.35f, $"Excessive overshoot on stop: maxZ={maxZ:F2}, stopZ={stopZ:F2}");
        }

        [Fact]
        public void RotationSlerp_HandlesAntipodalQuaternionSignFlipViaShortestArc()
        {
            var smoother = new CoachMotionSmoother();
            var q0 = YawQuat(0f);
            var q1Pos = YawQuat(30f);
            // Negate q1 (represents identical 3D orientation, opposite hemisphere)
            var q1Neg = new CoachQuat(-q1Pos.X, -q1Pos.Y, -q1Pos.Z, -q1Pos.W);

            smoother.PushSnapshot(MakePacket(1, 0.0, CoachVec3.Zero, CoachVec3.Zero, q0), 0.02);
            smoother.PushSnapshot(MakePacket(2, 0.2, CoachVec3.Zero, CoachVec3.Zero, q1Neg), 0.22);

            var rot = q0;
            var pos = CoachVec3.Zero;
            for (int tick = 0; tick < 30; tick++)
            {
                var s = smoother.Sample(0.05 + tick * 0.02, 0.02f, pos, rot);
                if (!s.HasValidPose) continue;
                // Angle from q0 should never exceed ~31 degrees (would go via 330 deg if shortest-arc failed)
                float angleFromStart = CoachQuat.AngleDegrees(q0, s.Rotation);
                Assert.True(angleFromStart <= 31.5f, $"Quaternion took long way around: angle={angleFromStart:F1} deg");
                rot = s.Rotation;
                pos = s.Position;
            }

            Assert.True(CoachQuat.AngleDegrees(q1Pos, rot) < 3.0f);
        }

        [Fact]
        public void LargeJumpAndForceSnap_TriggerHardTeleport()
        {
            var smoother = new CoachMotionSmoother();
            smoother.PushSnapshot(MakePacket(1, 0.0, new CoachVec3(0f, 0f, 0f), CoachVec3.Zero, CoachQuat.Identity), 0.01);
            var first = smoother.Sample(0.02, 0.02f, CoachVec3.Zero, CoachQuat.Identity);
            Assert.True(first.HasValidPose);
            Assert.False(first.HardTeleport); // close to initial pos (< 4m)

            // Huge 35m teleport
            smoother.PushSnapshot(MakePacket(2, 0.04, new CoachVec3(0f, 0f, 35f), CoachVec3.Zero, CoachQuat.Identity), 0.05);
            var tele = smoother.Sample(0.20, 0.02f, first.Position, first.Rotation);
            Assert.True(tele.HasValidPose);
            Assert.True(tele.HardTeleport);
            Assert.Equal(35f, tele.Position.Z, 2);

            // Explicit ForceSnap even when distance is small
            smoother.PushSnapshot(MakePacket(3, 0.08, new CoachVec3(0f, 0f, 35.5f), CoachVec3.Zero, CoachQuat.Identity), 0.09);
            var forced = smoother.Sample(0.24, 0.02f, tele.Position, tele.Rotation, forceHardSnap: true);
            Assert.True(forced.HardTeleport);
        }

        [Fact]
        public void DedicatedCoachQueue_DeliversSequencedPacketsOverLoopback()
        {
            using var host = new CoopNetworkTransport();
            using var guest = new CoopNetworkTransport();

            bool hostConnected = false;
            bool guestConnected = false;
            host.PartnerConnected += () => hostConnected = true;
            guest.PartnerConnected += () => guestConnected = true;

            Assert.True(host.StartHost(0));
            Assert.True(guest.ConnectToHost("127.0.0.1", host.BoundPort));

            var sw = DateTime.UtcNow;
            while ((!hostConnected || !guestConnected) && (DateTime.UtcNow - sw).TotalSeconds < 5)
            {
                host.Poll();
                guest.Poll();
                Thread.Sleep(5);
            }
            Assert.True(hostConnected && guestConnected);

            host.SendSequencedCoach(MakePacket(
                7,
                4.25,
                new CoachVec3(1f, 2f, 3f),
                new CoachVec3(0f, 0f, 11f),
                CoachQuat.Identity,
                0.9f,
                -0.25f));

            var received = new List<(CoachTransformPacket pkt, double recvAt)>();
            sw = DateTime.UtcNow;
            while (received.Count == 0 && (DateTime.UtcNow - sw).TotalSeconds < 3)
            {
                host.Poll();
                guest.DrainCoachPackets((p, t) => received.Add((p, t)));
                Thread.Sleep(5);
            }

            Assert.Single(received);
            Assert.Equal(7u, received[0].pkt.Sequence);
            Assert.Equal(4.25, received[0].pkt.SenderTime, 5);
            Assert.Equal(11f, received[0].pkt.VelZ, 3);
            Assert.Equal(0.9f, received[0].pkt.SpeedRatio, 3);
            Assert.Equal(-0.25f, received[0].pkt.TurnRatio, 3);
            Assert.True(received[0].recvAt > 0.0);
        }
    }
}
