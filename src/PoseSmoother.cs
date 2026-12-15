using System;
using System.Numerics;

namespace CenterCapture
{
    /// <summary>
    /// Adaptive low-pass ("One Euro" style) filter on the HMD pose.
    /// Slow/steady head -> heavy smoothing (kills jitter). Fast head motion -> cutoff rises, so lag stays small.
    /// Filter the viewing direction and roll separately so head tilt can't change the
    /// response or lag of the direction filter. Leveling never feeds back into the filters.
    /// </summary>
    public class PoseSmoother
    {
        bool _init;
        Pose _filt, _prevRaw;
        double _lastT;
        float _rotSpeedF, _rollSpeedF, _posSpeedF;
        Vector3 _levelRight;
        bool _nearPole, _recoverRoll;
        float _lastRoll, _lastPartial;
        const float Rad = MathF.PI / 180f;

        /// <summary>Filter lag in degrees, excluding intentional leveling and mounting trim.</summary>
        public float DeviationDeg { get; private set; }

        public void Reset() { _init = false; }

        public static float MeasureRollDeg(Quaternion raw) => Pose.YawPitchRollDeg(raw).Z;

        static float Alpha(float cutoffHz, float dt)
        {
            float tau = 1f / (2f * MathF.PI * MathF.Max(cutoffHz, 1e-3f));
            return 1f / (1f + tau / dt);
        }

        // slider 0..100 -> cutoff Hz, exponential: 0 -> hi (nearly raw), 100 -> lo (very heavy)
        static float SliderToCutoff(int s, float hi, float lo)
            => hi * MathF.Pow(lo / hi, Math.Clamp(s, 0, 100) / 100f);

        // The shortest turn from one forward vector to the other (world space), then the
        // remaining rotation around the camera's local Z axis. Atan2 resolves small rotations.
        static void RotationDelta(Quaternion from, Quaternion to, out Vector3 axis, out float turn, out float roll)
        {
            var f0 = Vector3.Transform(-Vector3.UnitZ, from);
            var f1 = Vector3.Transform(-Vector3.UnitZ, to);
            var cross = Vector3.Cross(f0, f1);
            float len = cross.Length();
            axis = len > 1e-7f ? cross / len
                : Vector3.Normalize(Vector3.Cross(f0, MathF.Abs(f0.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
            turn = MathF.Atan2(len, Vector3.Dot(f0, f1));
            var aligned = Quaternion.CreateFromAxisAngle(axis, turn) * from;
            roll = LocalRoll(aligned, to);
        }

        static float LocalRoll(Quaternion from, Quaternion to)
        {
            var twist = Quaternion.Conjugate(from) * to;
            return 2f * (twist.W < 0 ? MathF.Atan2(-twist.Z, -twist.W) : MathF.Atan2(twist.Z, twist.W));
        }

        public Pose Process(Pose raw, double nowSeconds, Settings s)
        {
            float dt = (float)(nowSeconds - _lastT);
            _lastT = nowSeconds;
            bool restart = !_init || dt > 0.5f || dt < 0f;
            if (restart || !s.SmoothingEnabled)
            {
                _init = true;
                _filt = raw;
                _rotSpeedF = _rollSpeedF = _posSpeedF = 0;
            }
            else if (dt > 0f) Filter(raw, Math.Clamp(dt, 0.0005f, 0.1f), s);
            _prevRaw = raw;
            DeviationDeg = Pose.AngleBetween(_filt.Q, raw.Q) / Rad;

            // Always apply trim and horizon lock, even on reset, reconnect or a paused frame.
            var outPose = _filt;
            if (s.LevelTrimDeg != 0)
                outPose.Q = Quaternion.Normalize(outPose.Q * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -s.LevelTrimDeg * Rad));
            if (restart || s.HorizonLock <= 0)
            {
                _levelRight = default;
                _nearPole = false;
            }
            if (restart || s.HorizonLock <= 0 || s.HorizonLock >= 100)
            {
                _lastRoll = _lastPartial = 0;
                _recoverRoll = false;
            }
            if (s.HorizonLock > 0)
            {
                dt = Math.Clamp(dt, 0f, 0.1f);
                var level = LevelRoll(_filt.Q, dt);
                outPose.Q = s.HorizonLock >= 100 ? level
                    : PartialLock(level, outPose.Q, 1f - s.HorizonLock / 100f, dt);
            }
            return outPose;
        }

        Quaternion PartialLock(Quaternion level, Quaternion tilted, float remaining, float dt)
        {
            // A shortest-path slerp changes direction at ±180°, causing a visible jump at
            // partial lock. Keep the same branch near inversion, then rate-limit the switch.
            float roll = LocalRoll(level, tilted);
            if (MathF.Abs(roll) > 150f * Rad && MathF.Abs(roll - _lastRoll) > MathF.PI)
                roll += MathF.CopySign(MathF.Tau, _lastRoll);
            float partial = roll * remaining;
            if (_recoverRoll || MathF.Abs(roll - _lastRoll) > MathF.PI)
            {
                float change = MathF.IEEERemainder(partial - _lastPartial, MathF.Tau);
                float limit = 240f * Rad * dt;
                _recoverRoll = MathF.Abs(change) > limit;
                if (_recoverRoll) partial = _lastPartial + MathF.CopySign(limit, change);
            }
            _lastRoll = roll;
            _lastPartial = partial;
            return Quaternion.Normalize(level * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, partial));
        }

        void Filter(Pose raw, float dt, Settings s)
        {
            float beta = s.Responsiveness / 100f * 4f;
            float a = Alpha(1f, dt);
            RotationDelta(_prevRaw.Q, raw.Q, out _, out float turn, out float roll);
            _rotSpeedF += a * (turn / dt - _rotSpeedF);
            _rollSpeedF += a * (MathF.Abs(roll) / dt - _rollSpeedF);
            float fc = SliderToCutoff(s.RotationSmoothing, 30f, 0.1f);
            RotationDelta(_filt.Q, raw.Q, out var axis, out turn, out roll);
            // Limit direction first. Roll may use the remaining lag budget, never the reverse.
            float max = MathF.Max(0f, s.MaxDeviationDeg * Rad);
            float lag = MathF.Min(max, turn * (1f - Alpha(fc + beta * _rotSpeedF, dt)));
            float room = MathF.Sqrt(MathF.Max(0f, max * max - lag * lag));
            float rollLag = Math.Clamp(roll * (1f - Alpha(fc + beta * _rollSpeedF, dt)), -room, room);
            _filt.Q = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(axis, -lag)
                * raw.Q * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -rollLag));

            float speed = Vector3.Distance(_prevRaw.P, raw.P) / dt;
            _posSpeedF += a * (speed - _posSpeedF);
            float fcPos = SliderToCutoff(s.PositionSmoothing, 30f, 0.1f) + beta * 8f * _posSpeedF;
            _filt.P = Vector3.Lerp(_filt.P, raw.P, Alpha(fcPos, dt));
            float dist = Vector3.Distance(_filt.P, raw.P);
            if (dist > 0.10f) _filt.P = raw.P + (_filt.P - raw.P) * (0.10f / dist);
        }

        Quaternion LevelRoll(Quaternion q, float dt)
        {
            var f = Vector3.Normalize(Vector3.Transform(-Vector3.UnitZ, q));
            var horizontal = Vector3.Cross(f, Vector3.UnitY);
            float length = horizontal.Length();
            var right = length > 1e-5f ? horizontal / length : Vector3.UnitX;
            // Looking straight up/down, the horizon is undefined. Carry forward the last
            // right direction, then ease back to horizontal without a 180-degree snap.
            if (length < 0.14f || _nearPole)
            {
                var last = _levelRight - f * Vector3.Dot(_levelRight, f);
                _nearPole = length < 0.14f;
                if (last.LengthSquared() > 1e-6f)
                {
                    last = Vector3.Normalize(last);
                    float angle = MathF.Atan2(Vector3.Dot(Vector3.Cross(last, right), f), Vector3.Dot(last, right));
                    float limit = 240f * Rad * dt * Math.Clamp((length - 0.045f) / 0.095f, 0f, 1f);
                    if (MathF.Abs(angle) > limit)
                    {
                        right = Vector3.Transform(last, Quaternion.CreateFromAxisAngle(f, MathF.CopySign(limit, angle)));
                        _nearPole = true;
                    }
                }
            }
            _levelRight = right;
            var up = Vector3.Cross(right, f);
            var m = new Matrix4x4(
                right.X, right.Y, right.Z, 0,
                up.X, up.Y, up.Z, 0,
                -f.X, -f.Y, -f.Z, 0,
                0, 0, 0, 1);
            return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(m));
        }
    }
}
