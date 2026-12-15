using System;
using System.Numerics;
using System.Text;

namespace CenterCapture
{
    internal static class PoseTests
    {
        const float Rad = MathF.PI / 180f;
        static Pose Head(float yaw, float pitch, float roll) => new Pose
        {
            Q = Quaternion.CreateFromYawPitchRoll(yaw * Rad, pitch * Rad, roll * Rad)
        };

        internal static bool Run(StringBuilder report)
        {
            bool ok = true;
            void Check(bool pass, string message)
            {
                if (!pass) { ok = false; report.AppendLine("Pose test failed - " + message); }
            }

            var s = new Settings();
            var a = new PoseSmoother();
            var tilted = Head(70, -38, 16);
            foreach (bool smooth in new[] { false, true })
            foreach (int amount in new[] { 0, 50, 100 })
            {
                s.SmoothingEnabled = smooth;
                s.HorizonLock = amount;
                var expected = Head(70, -38, 16 * (1f - amount / 100f));
                a.Reset();
                foreach (double t in new[] { 0.0, 0.01, 0.01, 1.0 })
                {
                    var actual = a.Process(tilted, t, s);
                    Check(Pose.AngleBetween(actual.Q, expected.Q) < 1e-5f,
                        $"lock {amount}%, smoothing {smooth}, time {t}");
                }
            }

            // A one-time trim must preserve intentional tilt, including at other pitches.
            s.SmoothingEnabled = false;
            s.HorizonLock = 0;
            s.LevelTrimDeg = PoseSmoother.MeasureRollDeg(tilted.Q);
            var trim = a.Process(Head(-20, 25, 23), 1.1, s);
            Check(Pose.AngleBetween(trim.Q, Head(-20, 25, 7).Q) < 1e-5f, "mounting trim");

            // Compare the same head movements with and without rapid, unrelated roll.
            s = new Settings { SmoothingEnabled = true, RotationSmoothing = 80, Responsiveness = 70,
                MaxDeviationDeg = 4, HorizonLock = 100 };
            a.Reset();
            var b = new PoseSmoother();
            float peak = 0, lag = 0;
            for (int i = 0; i < 600; i++)
            {
                float yaw = 55 * MathF.Sin(i * 0.018f), pitch = 20 * MathF.Cos(i * 0.033f);
                var raw = Head(yaw, pitch, 32 * MathF.Sin(i * 0.87f));
                if ((i & 1) != 0) raw.Q = -raw.Q; // q and -q represent the same orientation
                var still = a.Process(Head(yaw, pitch, 0), i / 90.0, s);
                var rolling = b.Process(raw, i / 90.0, s);
                peak = MathF.Max(peak, Pose.AngleBetween(still.Q, rolling.Q) / Rad);
                lag = MathF.Max(lag, b.DeviationDeg);
            }
            Check(peak < 0.001f, "roll affected the locked camera");
            Check(lag <= s.MaxDeviationDeg + 0.001f, "lag exceeded its limit");

            // Cross both vertical poles, where the horizon is undefined, then hold still.
            s.SmoothingEnabled = false;
            float step = 0;
            foreach (int amount in new[] { 50, 100 })
            foreach (int sign in new[] { -1, 1 })
            {
                s.HorizonLock = amount;
                a.Reset();
                var prev = a.Process(Head(32, sign * 80, 20), 0, s);
                for (int i = 1; i <= 220; i++)
                {
                    var raw = Head(32, sign * MathF.Min(102f, 80f + i * 0.2f), 20);
                    var next = a.Process(raw, i / 90.0, s);
                    step = MathF.Max(step, Pose.AngleBetween(prev.Q, next.Q) / Rad);
                    prev = next;
                }
                if (amount == 100)
                    Check(MathF.Abs(PoseSmoother.MeasureRollDeg(prev.Q)) < 0.001f, "failed to recover horizon");
            }
            Check(step < 3f, "vertical discontinuity");
            report.AppendLine($"Horizon lock peak difference with roll {peak:F6} deg, max vertical step {step:F3} deg");
            return ok;
        }
    }
}
