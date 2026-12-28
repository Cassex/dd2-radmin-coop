using System;
using System.Diagnostics;
using Dd2RadminCoop.Core.Protocol;

namespace Dd2RadminCoop.Core.Domain
{
    public readonly struct CoachVec3
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Z;

        public CoachVec3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public static CoachVec3 Zero => new CoachVec3(0f, 0f, 0f);

        public float SqrMagnitude => X * X + Y * Y + Z * Z;
        public float Magnitude => (float)Math.Sqrt(SqrMagnitude);

        public static CoachVec3 operator +(CoachVec3 a, CoachVec3 b) => new CoachVec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static CoachVec3 operator -(CoachVec3 a, CoachVec3 b) => new CoachVec3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static CoachVec3 operator *(CoachVec3 a, float s) => new CoachVec3(a.X * s, a.Y * s, a.Z * s);
        public static CoachVec3 operator *(float s, CoachVec3 a) => new CoachVec3(a.X * s, a.Y * s, a.Z * s);

        public static float Distance(CoachVec3 a, CoachVec3 b) => (a - b).Magnitude;

        public static CoachVec3 Lerp(CoachVec3 a, CoachVec3 b, float t)
        {
            if (t <= 0f) return a;
            if (t >= 1f) return b;
            return new CoachVec3(
                a.X + (b.X - a.X) * t,
                a.Y + (b.Y - a.Y) * t,
                a.Z + (b.Z - a.Z) * t);
        }

        public static CoachVec3 ClampMagnitude(CoachVec3 v, float maxLen)
        {
            if (maxLen <= 0f) return Zero;
            float sq = v.SqrMagnitude;
            if (sq <= maxLen * maxLen) return v;
            float scale = maxLen / (float)Math.Sqrt(sq);
            return new CoachVec3(v.X * scale, v.Y * scale, v.Z * scale);
        }
    }

    public readonly struct CoachQuat
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Z;
        public readonly float W;

        public CoachQuat(float x, float y, float z, float w)
        {
            X = x;
            Y = y;
            Z = z;
            W = w;
        }

        public static CoachQuat Identity => new CoachQuat(0f, 0f, 0f, 1f);

        public static bool TryNormalize(float x, float y, float z, float w, out CoachQuat q)
        {
            float magSq = x * x + y * y + z * z + w * w;
            if (magSq < 1e-6f || float.IsNaN(magSq) || float.IsInfinity(magSq))
            {
                q = Identity;
                return false;
            }
            float inv = 1f / (float)Math.Sqrt(magSq);
            q = new CoachQuat(x * inv, y * inv, z * inv, w * inv);
            return true;
        }

        public static float Dot(CoachQuat a, CoachQuat b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;

        public static float AngleDegrees(CoachQuat a, CoachQuat b)
        {
            float dot = Math.Abs(Dot(a, b));
            if (dot >= 1f) return 0f;
            return (float)(Math.Acos(dot) * 2.0 * (180.0 / Math.PI));
        }

        public static CoachQuat SlerpShortest(CoachQuat a, CoachQuat b, float t)
        {
            if (t <= 0f) return a;
            if (t >= 1f) return b;

            float dot = Dot(a, b);
            float bx = b.X, by = b.Y, bz = b.Z, bw = b.W;
            if (dot < 0f)
            {
                dot = -dot;
                bx = -bx;
                by = -by;
                bz = -bz;
                bw = -bw;
            }

            if (dot > 0.9995f)
            {
                float rx = a.X + (bx - a.X) * t;
                float ry = a.Y + (by - a.Y) * t;
                float rz = a.Z + (bz - a.Z) * t;
                float rw = a.W + (bw - a.W) * t;
                return TryNormalize(rx, ry, rz, rw, out var nq) ? nq : a;
            }

            double theta0 = Math.Acos(Math.Min(1.0, Math.Max(-1.0, dot)));
            double sinTheta0 = Math.Sin(theta0);
            if (sinTheta0 < 1e-6)
            {
                return a;
            }

            double theta = theta0 * t;
            double s0 = Math.Sin(theta0 - theta) / sinTheta0;
            double s1 = Math.Sin(theta) / sinTheta0;

            return new CoachQuat(
                (float)(a.X * s0 + bx * s1),
                (float)(a.Y * s0 + by * s1),
                (float)(a.Z * s0 + bz * s1),
                (float)(a.W * s0 + bw * s1));
        }
    }

    public struct CoachMotionSample
    {
        public bool HasValidPose;
        public bool HardTeleport;
        public CoachVec3 Position;
        public CoachQuat Rotation;
        public CoachVec3 Velocity;
        public float SpeedRatio;
        public float TurnRatio;
        public bool IsMovingForward;
    }

    /// <summary>
    /// Pure-C# adaptive snapshot interpolation, jitter buffer, bounded dead-reckoning, and
    /// acceleration-limited motion follower for the passenger stagecoach.
    /// Prevents sawtooth MovePosition velocity spikes that destabilize the dynamic wagon's ConfigurableJoint.
    /// </summary>
    public sealed class CoachMotionSmoother
    {
        private struct Snapshot
        {
            public uint Sequence;
            public double SenderTime;
            public double LocalReceiveTime;
            public CoachVec3 Position;
            public CoachQuat Rotation;
            public CoachVec3 Velocity;
            public float SpeedRatio;
            public float TurnRatio;
            public bool IsMovingForward;
        }

        public const int MaxBufferCapacity = 32;
        public const double MinBufferDelaySec = 0.080;
        public const double BaseBufferDelaySec = 0.075;
        public const double MaxBufferDelaySec = 0.280;
        public const double MaxExtrapolationSec = 0.300;
        public const float HardTeleportDistance = 18.0f;
        public const float InitialAttachTeleportDistance = 4.0f;
        public const float MaxAccelerationMps2 = 30.0f;
        public const float MaxBrakingDecelMps2 = 45.0f;
        public const float PosCorrectionGain = 7.5f;
        public const float MaxCatchupSpeedMps = 28.0f;
        public const float MaxTurnRateDegPerSec = 240.0f;

        private readonly Snapshot[] _buffer = new Snapshot[MaxBufferCapacity];
        private int _count;
        private uint _lastSequence;
        private bool _hasSequence;

        private bool _hasClockSync;
        private double _senderTimeOffset;
        private double _jitterSec = 0.015;
        private double _currentDelaySec = MinBufferDelaySec;
        private double _targetDelaySec = MinBufferDelaySec;
        private double _playbackSenderTime;
        private bool _needsClockResync;

        private bool _hasAppliedOutput;
        private CoachVec3 _appliedVel;
        private CoachVec3 _prevIdealPos;
        private bool _hasPrevIdealPos;
        private float _smoothedSpeedRatio;
        private float _smoothedTurnRatio;

        public int BufferedCount => _count;
        public double CurrentDelaySec => _currentDelaySec;
        public double EstimatedJitterSec => _jitterSec;
        public bool HasSnapshots => _count > 0;

        public static double GetMonotonicSeconds()
        {
            return Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        }

        public void Reset()
        {
            _count = 0;
            _lastSequence = 0;
            _hasSequence = false;
            _hasClockSync = false;
            _senderTimeOffset = 0.0;
            _jitterSec = 0.015;
            _currentDelaySec = MinBufferDelaySec;
            _targetDelaySec = MinBufferDelaySec;
            _playbackSenderTime = 0.0;
            _needsClockResync = false;
            _hasAppliedOutput = false;
            _appliedVel = CoachVec3.Zero;
            _prevIdealPos = CoachVec3.Zero;
            _hasPrevIdealPos = false;
            _smoothedSpeedRatio = 0f;
            _smoothedTurnRatio = 0f;
        }

        /// <summary>
        /// Call when game time resumes after a freeze (e.g., DelaySyncLock or long frame stall)
        /// so clock offset realigns cleanly without inflating jitter or forcing a wagon reset.
        /// </summary>
        public void NotifyTimeResumed()
        {
            _needsClockResync = true;
            _hasPrevIdealPos = false;
        }

        public bool PushSnapshot(CoachTransformPacket pkt, double localReceiveTimeSec)
        {
            if (!IsFinite(pkt.PosX) || !IsFinite(pkt.PosY) || !IsFinite(pkt.PosZ)
                || !IsFinite(pkt.RotX) || !IsFinite(pkt.RotY) || !IsFinite(pkt.RotZ) || !IsFinite(pkt.RotW)
                || !IsFinite(pkt.VelX) || !IsFinite(pkt.VelY) || !IsFinite(pkt.VelZ)
                || !IsFinite(pkt.SpeedRatio) || !IsFinite(pkt.TurnRatio)
                || double.IsNaN(pkt.SenderTime) || double.IsInfinity(pkt.SenderTime)
                || double.IsNaN(localReceiveTimeSec) || double.IsInfinity(localReceiveTimeSec))
            {
                return false;
            }

            if (!CoachQuat.TryNormalize(pkt.RotX, pkt.RotY, pkt.RotZ, pkt.RotW, out var normRot))
            {
                return false;
            }

            if (_hasSequence)
            {
                if (pkt.Sequence <= _lastSequence && (_lastSequence - pkt.Sequence) < 100000u)
                {
                    return false;
                }
            }

            // Clamp velocity to a sane physical upper bound to protect Hermite tangents from spikes
            var vel = CoachVec3.ClampMagnitude(new CoachVec3(pkt.VelX, pkt.VelY, pkt.VelZ), 35f);
            float speedRatio = Clamp(pkt.SpeedRatio, -1f, 2f);
            float turnRatio = Clamp(pkt.TurnRatio, -1f, 1f);

            var snap = new Snapshot
            {
                Sequence = pkt.Sequence,
                SenderTime = pkt.SenderTime,
                LocalReceiveTime = localReceiveTimeSec,
                Position = new CoachVec3(pkt.PosX, pkt.PosY, pkt.PosZ),
                Rotation = normRot,
                Velocity = vel,
                SpeedRatio = speedRatio,
                TurnRatio = turnRatio,
                IsMovingForward = pkt.IsMovingForward
            };

            // If sender timeline jumped backwards or position jumped across a discontinuity (true teleport),
            // discard pre-jump history so we never interpolate across a teleport gap!
            if (_count > 0)
            {
                Snapshot prev = _buffer[_count - 1];
                bool timeJumpedBack = snap.SenderTime < prev.SenderTime - 0.5;
                bool posTeleported = CoachVec3.Distance(prev.Position, snap.Position) > HardTeleportDistance;
                if (timeJumpedBack || posTeleported)
                {
                    _count = 0;
                    _hasClockSync = false;
                    _hasPrevIdealPos = false;
                }
            }

            _hasSequence = true;
            _lastSequence = pkt.Sequence;

            UpdateClockAndJitter(in snap);
            InsertSnapshot(in snap);
            return true;
        }

        private void UpdateClockAndJitter(in Snapshot snap)
        {
            double instantOffset = snap.SenderTime - snap.LocalReceiveTime;

            if (!_hasClockSync || _needsClockResync || _count == 0)
            {
                _senderTimeOffset = instantOffset;
                _hasClockSync = true;
                _needsClockResync = false;
                _targetDelaySec = ClampDouble(BaseBufferDelaySec + 2.2 * _jitterSec, MinBufferDelaySec, MaxBufferDelaySec);
                _currentDelaySec = ClampDouble(_currentDelaySec, MinBufferDelaySec, MaxBufferDelaySec);
                _playbackSenderTime = snap.SenderTime - _currentDelaySec;
                return;
            }

            Snapshot prev = _buffer[_count - 1];
            double senderDt = snap.SenderTime - prev.SenderTime;
            double recvDt = snap.LocalReceiveTime - prev.LocalReceiveTime;

            if (senderDt > 0.001 && senderDt < 2.0 && recvDt >= 0.0 && recvDt < 2.0)
            {
                double arrivalError = Math.Abs(recvDt - senderDt);
                // React quickly to jitter spikes so the buffer expands immediately; decay slowly for smoothness
                double alpha = arrivalError > _jitterSec ? 0.25 : 0.03;
                _jitterSec += (arrivalError - _jitterSec) * alpha;
                _jitterSec = ClampDouble(_jitterSec, 0.005, 0.120);

                // Also account for packet loss gaps (large senderDt while moving)
                double gapFactor = senderDt > 0.09 && snap.Velocity.SqrMagnitude > 0.25f
                    ? Math.Min(0.12, (senderDt - 0.04) * 0.5)
                    : 0.0;
                _targetDelaySec = ClampDouble(BaseBufferDelaySec + 2.2 * _jitterSec + gapFactor, MinBufferDelaySec, MaxBufferDelaySec);
            }

            double offsetDiff = instantOffset - _senderTimeOffset;
            if (Math.Abs(offsetDiff) > 1.0)
            {
                // Large clock jump (e.g., OS sleep or freeze) — snap clock offset cleanly
                _senderTimeOffset = instantOffset;
                _playbackSenderTime = snap.SenderTime - _currentDelaySec;
            }
            else
            {
                // Faster-arriving packets reflect the lower-latency clock boundary more accurately
                double offsetAlpha = offsetDiff > 0.0 ? 0.22 : 0.025;
                _senderTimeOffset += offsetDiff * offsetAlpha;
            }
        }

        private void InsertSnapshot(in Snapshot snap)
        {
            // Ignore non-advancing duplicate timestamp by replacing the newest entry
            if (_count > 0 && snap.SenderTime <= _buffer[_count - 1].SenderTime + 1e-5)
            {
                _buffer[_count - 1] = snap;
                return;
            }

            if (_count == MaxBufferCapacity)
            {
                Array.Copy(_buffer, 1, _buffer, 0, MaxBufferCapacity - 1);
                _count = MaxBufferCapacity - 1;
            }

            _buffer[_count++] = snap;
        }

        public CoachMotionSample Sample(
            double nowMonotonicSec,
            float fixedDt,
            CoachVec3 currentPos,
            CoachQuat currentRot,
            bool forceHardSnap = false)
        {
            if (_count == 0 || fixedDt <= 1e-5f)
            {
                return new CoachMotionSample { HasValidPose = false };
            }

            float dt = Clamp(fixedDt, 0.001f, 0.1f);
            Snapshot oldest = _buffer[0];
            Snapshot newest = _buffer[_count - 1];

            // 1) Smoothly adapt buffer delay (expand quickly on jitter, shrink slowly on calm network)
            double delayDiff = _targetDelaySec - _currentDelaySec;
            double maxDelayStep = (delayDiff > 0.0 ? 0.35 : 0.08) * dt;
            if (Math.Abs(delayDiff) <= maxDelayStep)
            {
                _currentDelaySec = _targetDelaySec;
            }
            else
            {
                _currentDelaySec += Math.Sign(delayDiff) * maxDelayStep;
            }

            // 2) Advance playback timeline smoothly by fixedDt with tiny rate nudge toward desired buffer point.
            // Advancing by fixedDt keeps motion silky-smooth even during multi-FixedUpdate catch-up bursts at low FPS.
            double estimatedSenderNow = _hasClockSync ? (nowMonotonicSec + _senderTimeOffset) : newest.SenderTime;
            double desiredPlaybackTime = estimatedSenderNow - _currentDelaySec;

            if (!_hasAppliedOutput || _needsClockResync || forceHardSnap)
            {
                _playbackSenderTime = ClampDouble(desiredPlaybackTime, oldest.SenderTime, newest.SenderTime);
                _needsClockResync = false;
            }
            else
            {
                double clockError = desiredPlaybackTime - _playbackSenderTime;
                if (Math.Abs(clockError) > 0.75)
                {
                    _playbackSenderTime = ClampDouble(desiredPlaybackTime, oldest.SenderTime, newest.SenderTime + MaxExtrapolationSec);
                }
                else
                {
                    double rateAdjust = ClampDouble(clockError * 0.85, -0.10, 0.12);
                    _playbackSenderTime += dt * (1.0 + rateAdjust);
                }
            }

            double maxAllowedPlayback = newest.SenderTime + MaxExtrapolationSec;
            if (_playbackSenderTime > maxAllowedPlayback)
            {
                _playbackSenderTime = maxAllowedPlayback;
            }

            // 3) Evaluate ideal pose along the buffered spline (Hermite interpolation or damped extrapolation)
            EvaluateTimeline(_playbackSenderTime, out CoachVec3 idealPos, out CoachQuat idealRot, out CoachVec3 idealVelHint, out float idealSpeedRatio, out float idealTurnRatio, out bool movingForward);

            // Prune consumed snapshots older than playback time while keeping at least 2 for bracket continuity
            PruneOldSnapshots(_playbackSenderTime);

            float distToIdeal = CoachVec3.Distance(currentPos, idealPos);
            bool isFirstOutput = !_hasAppliedOutput;
            bool hardTeleport = forceHardSnap
                || distToIdeal > HardTeleportDistance
                || (isFirstOutput && distToIdeal > InitialAttachTeleportDistance);

            if (hardTeleport)
            {
                _hasAppliedOutput = true;
                _appliedVel = forceHardSnap ? CoachVec3.Zero : idealVelHint;
                _prevIdealPos = idealPos;
                _hasPrevIdealPos = true;
                _smoothedSpeedRatio = idealSpeedRatio;
                _smoothedTurnRatio = idealTurnRatio;

                return new CoachMotionSample
                {
                    HasValidPose = true,
                    HardTeleport = true,
                    Position = idealPos,
                    Rotation = idealRot,
                    Velocity = _appliedVel,
                    SpeedRatio = _smoothedSpeedRatio,
                    TurnRatio = _smoothedTurnRatio,
                    IsMovingForward = movingForward
                };
            }

            if (isFirstOutput)
            {
                _hasAppliedOutput = true;
                _appliedVel = idealVelHint;
                _prevIdealPos = idealPos;
                _hasPrevIdealPos = true;
                _smoothedSpeedRatio = idealSpeedRatio;
                _smoothedTurnRatio = idealTurnRatio;
            }

            // 4) Acceleration-limited trajectory follower to protect the wagon's ConfigurableJoint
            CoachVec3 splineVel = (!isFirstOutput && _hasPrevIdealPos)
                ? CoachVec3.ClampMagnitude((idealPos - _prevIdealPos) * (1f / dt), MaxCatchupSpeedMps)
                : idealVelHint;
            _prevIdealPos = idealPos;
            _hasPrevIdealPos = true;

            CoachVec3 posError = idealPos - currentPos;
            float errDist = posError.Magnitude;
            float splineSpeed = splineVel.Magnitude;

            CoachVec3 nextPos;
            if (errDist < 0.008f && splineSpeed < 0.04f && _appliedVel.Magnitude < 0.08f)
            {
                // Deadzone settle at rest to avoid micro-jitter when parked
                _appliedVel = CoachVec3.Zero;
                nextPos = idealPos;
            }
            else
            {
                CoachVec3 desiredVel = splineVel + posError * PosCorrectionGain;
                float maxAllowedSpeed = Math.Min(MaxCatchupSpeedMps, Math.Max(splineSpeed * 1.45f + 4.0f, 12.0f));
                desiredVel = CoachVec3.ClampMagnitude(desiredVel, maxAllowedSpeed);

                CoachVec3 deltaVel = desiredVel - _appliedVel;
                // Only use firmer braking when the driver's own reported velocity is actually slowing down
                // (not when extrapolating/coasting through a network packet-loss gap while still cruising!).
                bool driverActuallySlowing = newest.Velocity.SqrMagnitude + 0.5f < _appliedVel.SqrMagnitude
                    && desiredVel.SqrMagnitude < _appliedVel.SqrMagnitude;
                float accelLimit = driverActuallySlowing ? MaxBrakingDecelMps2 : MaxAccelerationMps2;
                float maxDeltaVel = accelLimit * dt;
                _appliedVel = _appliedVel + CoachVec3.ClampMagnitude(deltaVel, maxDeltaVel);

                nextPos = currentPos + _appliedVel * dt;
            }

            // 5) Exponentially frame-rate-independent rotation smoothing with turn-rate cap
            float rotAlpha = 1f - (float)Math.Exp(-12.0 * dt);
            float angleDiff = CoachQuat.AngleDegrees(currentRot, idealRot);
            float maxAngleStep = MaxTurnRateDegPerSec * dt;
            if (angleDiff > 0.01f)
            {
                float maxFrac = maxAngleStep / angleDiff;
                if (rotAlpha > maxFrac) rotAlpha = maxFrac;
            }
            CoachQuat nextRot = CoachQuat.SlerpShortest(currentRot, idealRot, rotAlpha);

            // 6) Smooth horse animation parameters so leg stride & lean never snap abruptly
            float animAlpha = 1f - (float)Math.Exp(-10.0 * dt);
            _smoothedSpeedRatio += (idealSpeedRatio - _smoothedSpeedRatio) * animAlpha;
            _smoothedTurnRatio += (idealTurnRatio - _smoothedTurnRatio) * animAlpha;

            return new CoachMotionSample
            {
                HasValidPose = true,
                HardTeleport = false,
                Position = nextPos,
                Rotation = nextRot,
                Velocity = _appliedVel,
                SpeedRatio = _smoothedSpeedRatio,
                TurnRatio = _smoothedTurnRatio,
                IsMovingForward = movingForward
            };
        }

        private void EvaluateTimeline(
            double playbackTime,
            out CoachVec3 pos,
            out CoachQuat rot,
            out CoachVec3 velHint,
            out float speedRatio,
            out float turnRatio,
            out bool movingForward)
        {
            Snapshot oldest = _buffer[0];
            Snapshot newest = _buffer[_count - 1];

            if (_count == 1 || playbackTime <= oldest.SenderTime)
            {
                pos = oldest.Position;
                rot = oldest.Rotation;
                velHint = oldest.Velocity;
                speedRatio = oldest.SpeedRatio;
                turnRatio = oldest.TurnRatio;
                movingForward = oldest.IsMovingForward;
                return;
            }

            if (playbackTime >= newest.SenderTime)
            {
                double extra = playbackTime - newest.SenderTime;
                if (extra <= 1e-5)
                {
                    pos = newest.Position;
                    rot = newest.Rotation;
                    velHint = newest.Velocity;
                    speedRatio = newest.SpeedRatio;
                    turnRatio = newest.TurnRatio;
                    movingForward = newest.IsMovingForward;
                    return;
                }

                // Damped extrapolation: integral of v0 * exp(-k * s) from 0 to extra
                const double decayK = 4.0;
                double expDecay = Math.Exp(-decayK * extra);
                float dispFactor = (float)((1.0 - expDecay) / decayK);
                pos = newest.Position + newest.Velocity * dispFactor;
                rot = newest.Rotation;
                velHint = newest.Velocity * (float)expDecay;
                speedRatio = newest.SpeedRatio * (float)Math.Exp(-3.0 * extra);
                turnRatio = newest.TurnRatio * (float)Math.Exp(-4.0 * extra);
                movingForward = newest.IsMovingForward;
                return;
            }

            // Locate bracketing pair [i, i + 1]
            int idx = _count - 2;
            for (int i = 0; i < _count - 1; i++)
            {
                if (_buffer[i + 1].SenderTime >= playbackTime)
                {
                    idx = i;
                    break;
                }
            }

            Snapshot a = _buffer[idx];
            Snapshot b = _buffer[idx + 1];
            double spanD = b.SenderTime - a.SenderTime;
            float span = (float)spanD;
            float u = spanD > 1e-5 ? Clamp((float)((playbackTime - a.SenderTime) / spanD), 0f, 1f) : 1f;

            if (span > 1e-4f && span <= 0.45f)
            {
                // Cubic Hermite interpolation with tangent clamp to prevent loops/overshoots on sudden stops
                float chordLen = CoachVec3.Distance(a.Position, b.Position);
                float maxTangentLen = chordLen * 2.5f + 0.05f;
                CoachVec3 m0 = CoachVec3.ClampMagnitude(a.Velocity * span, maxTangentLen);
                CoachVec3 m1 = CoachVec3.ClampMagnitude(b.Velocity * span, maxTangentLen);

                float u2 = u * u;
                float u3 = u2 * u;
                float h00 = 2f * u3 - 3f * u2 + 1f;
                float h10 = u3 - 2f * u2 + u;
                float h01 = -2f * u3 + 3f * u2;
                float h11 = u3 - u2;

                pos = a.Position * h00 + m0 * h10 + b.Position * h01 + m1 * h11;

                // Derivative of Hermite curve / span = instantaneous spline velocity
                float dh00 = 6f * u2 - 6f * u;
                float dh10 = 3f * u2 - 4f * u + 1f;
                float dh01 = -6f * u2 + 6f * u;
                float dh11 = 3f * u2 - 2f * u;
                velHint = (a.Position * dh00 + m0 * dh10 + b.Position * dh01 + m1 * dh11) * (1f / span);
            }
            else
            {
                pos = CoachVec3.Lerp(a.Position, b.Position, u);
                velHint = span > 1e-4f ? (b.Position - a.Position) * (1f / span) : b.Velocity;
            }

            rot = CoachQuat.SlerpShortest(a.Rotation, b.Rotation, u);
            speedRatio = a.SpeedRatio + (b.SpeedRatio - a.SpeedRatio) * u;
            turnRatio = a.TurnRatio + (b.TurnRatio - a.TurnRatio) * u;
            movingForward = u < 0.5f ? a.IsMovingForward : b.IsMovingForward;
        }

        private void PruneOldSnapshots(double playbackTime)
        {
            // Keep at least one snapshot at or before playbackTime for bracket continuity
            int dropCount = 0;
            while (_count - dropCount > 2 && _buffer[dropCount + 1].SenderTime < playbackTime - 0.15)
            {
                dropCount++;
            }

            if (dropCount > 0)
            {
                int remaining = _count - dropCount;
                Array.Copy(_buffer, dropCount, _buffer, 0, remaining);
                _count = remaining;
            }
        }

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        private static float Clamp(float v, float min, float max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        private static double ClampDouble(double v, double min, double max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }
    }
}
