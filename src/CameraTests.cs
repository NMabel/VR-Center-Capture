using System;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace CenterCapture
{
    internal static class CameraTests
    {
        internal static bool Run(StringBuilder report)
        {
            bool ok = true;
            void Check(bool condition, string name)
            {
                if (condition) return;
                report.AppendLine("Camera failed: " + name);
                ok = false;
            }

            var k = CameraMath.FromRaw(-1.3f, 0.9f, -1.1f, 1.4f);
            Check(k.Left == -1.3f && k.Right == 0.9f && k.Up == 1.4f && k.Down == 1.1f,
                "unequal OpenVR vertical projection bounds");

            var s = new Settings { OutputFovDeg = 95, FocusDistance = 2.5f, OutputWidth = 1920 };
            Check(MathF.Abs(CameraMath.PixelsPerMm(s) * 4.5f - 1.58342f) < 0.0001f, "4.5 mm calibration");
            s.OutputFovDeg = 90;
            s.OutputWidth = 2000;
            s.FocusDistance = 1;
            Check(MathF.Abs(CameraMath.PixelsPerMm(s) - 1f) < 0.0001f, "one pixel per mm");
            s.FocusDistance = 2;
            Check(MathF.Abs(CameraMath.PixelsPerMm(s) - 0.5f) < 0.0001f, "focus change");

            // Deliberately asymmetric eyes. The midpoint is 2, 3, -10 mm in head space.
            var frame = new HmdFrame
            {
                Head = Pose.Identity,
                EyeToHeadL = new Pose { P = new Vector3(-0.030f, 0.002f, -0.012f), Q = Quaternion.CreateFromYawPitchRoll(0.1f, 0, 0) },
                EyeToHeadR = new Pose { P = new Vector3( 0.034f, 0.004f, -0.008f), Q = Quaternion.CreateFromYawPitchRoll(-0.1f, 0, 0) }
            };
            var view = new Pose { P = new Vector3(1, 2, 3), Q = Quaternion.CreateFromYawPitchRoll(MathF.PI / 2, 0, 0) };
            void Expect(int eye, int offset, float x, float y, float z)
            {
                s.SourceEye = eye;
                s.CenterOffset = offset;
                var camera = CameraMath.OutputCamera(frame, view, s);
                // A 90 degree yaw maps (x,y,z) to (z,y,-x).
                var expected = view.P + new Vector3(z, y, -x) * 0.001f;
                Check(Vector3.Distance(camera.P, expected) < 1e-5f && camera.Q == view.Q,
                    $"mode {s.EyeMixMode}, eye {eye}, offset {offset}%, expected {expected}, got {camera.P}");
            }
            s.EyeMixMode = EyeMixMode.CenterCamera;
            Expect(0, 0, -30, 2, -12);
            Expect(1, 0, 34, 4, -8);
            Expect(0, 50, -14, 2.5f, -11);
            Expect(1, 50, 18, 3.5f, -9);
            Expect(0, 100, 2, 3, -10);
            Expect(1, 100, 2, 3, -10);
            s.CenterNudgeXmm = -250;
            s.CenterNudgeYmm = 250;
            Expect(1, 100, -248, 253, -10);
            s.CenterNudgeXmm = s.CenterNudgeYmm = 0;
            s.EyeMixMode = EyeMixMode.Stitch;
            Expect(0, 0, 2, 3, -10);
            s.EyeMixMode = EyeMixMode.Blend;
            Expect(1, 50, 2, 3, -10);

            var migrated = Settings.Parse("""{"EyeMixMode":3,"CenterNudgeXmm":4.5,"CenterNudgeYmm":-6}""");
            Check(migrated.EyeMixMode == EyeMixMode.CenterCamera && migrated.SourceEye == 1 &&
                  migrated.CenterOffset == 100 && migrated.CenterNudgeXmm == 4.5f && migrated.CenterNudgeYmm == -6,
                "legacy right eye settings");
            migrated.CenterNudgeXmm = 250;
            migrated.CenterNudgeYmm = -125;
            migrated.SourceEye = 0;
            Check(migrated.CenterNudgeXmm == 4.5f && migrated.CenterNudgeYmm == -6, "independent left eye");
            migrated.EyeMixMode = EyeMixMode.Blend;
            Check(migrated.CenterNudgeXmm == 4.5f && migrated.CenterNudgeYmm == -6, "shared stereo migration");
            migrated.CenterNudgeXmm = -80;
            migrated.WindowMode = migrated.LegacyCapture = true;
            migrated.WindowZoom = 150;
            var saved = Settings.Parse(JsonSerializer.Serialize(migrated));
            Check(saved.WindowMode && saved.LegacyCapture && saved.WindowZoom == 150 &&
                  saved.EyeMixMode == EyeMixMode.Blend && saved.CenterNudgeXmm == -80, "window and stereo settings");
            saved.EyeMixMode = EyeMixMode.CenterCamera;
            saved.SourceEye = 1;
            Check(saved.CenterNudgeXmm == 250 && saved.CenterNudgeYmm == -125, "extended nudge round trip");
            var clamped = Settings.Parse("""{"CenterOffset":50,"LeftXmm":-300,"LeftYmm":300}""");
            Check(clamped.CenterOffset == 50 && clamped.CenterNudgeXmm == -250 && clamped.CenterNudgeYmm == 250,
                "preserve offset and clamp nudges");
            if (ok) report.AppendLine("Camera geometry and units PASS");
            return ok;
        }
    }
}
