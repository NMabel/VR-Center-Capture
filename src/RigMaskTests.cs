using System;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace VRMirrorTools
{
    internal static class RigMaskTests
    {
        internal static bool Run(StringBuilder report)
        {
            bool ok = true;
            void Check(bool condition, string name)
            {
                if (condition) return;
                report.AppendLine("Rig/mask failed: " + name);
                ok = false;
            }

            var frame = new HmdFrame
            {
                Head = Pose.Identity,
                EyeToHeadL = Pose.Identity,
                EyeToHeadR = Pose.Identity
            };
            var s = new Settings { EyeMixMode = EyeMixMode.CenterCamera, CenterOffset = 100 };
            var parent = new Pose { P = new Vector3(1, 2, 3), Q = Quaternion.CreateFromYawPitchRoll(0.7f, -0.3f, 0.2f) };

            // Zero rig offsets keep the existing centre camera unchanged.
            var baseCam = CameraMath.OutputCamera(frame, parent, s);
            Check(baseCam.P == parent.P && baseCam.Q == parent.Q, "zero rig leaves camera at HMD centre");

            // Local translation: +X right, +Y up, +Z forward (-Z in camera space).
            s.CameraOffsetXmm = 100;
            s.CameraOffsetYmm = -50;
            s.CameraOffsetZmm = 250;
            var moved = CameraMath.OutputCamera(frame, parent, s);
            var expectedLocal = new Vector3(0.1f, -0.05f, -0.25f);
            Check(Vector3.Distance(moved.P, parent.Apply(expectedLocal)) < 1e-5f, "local XYZ offset follows parent rotation");
            Check(Pose.AngleBetween(moved.Q, parent.Q) < 1e-6f, "translation-only rig keeps orientation");

            // Local rotation offsets compose in HMD space and stay rigidly attached.
            s.CameraOffsetYawDeg = 30;
            s.CameraOffsetPitchDeg = -15;
            s.CameraOffsetRollDeg = 10;
            var rigLocal = new Pose
            {
                P = expectedLocal,
                Q = Quaternion.CreateFromYawPitchRoll(30f * MathF.PI / 180f, -15f * MathF.PI / 180f, 10f * MathF.PI / 180f)
            };
            var rotated = CameraMath.OutputCamera(frame, parent, s);
            var relative = Pose.Mul(parent.Inverse(), rotated);
            Check(Vector3.Distance(relative.P, rigLocal.P) < 1e-5f && Pose.AngleBetween(relative.Q, rigLocal.Q) < 1e-5f,
                "rig pose is a local child of the HMD");

            var parent2 = new Pose { P = new Vector3(-4, 0.5f, 8), Q = Quaternion.CreateFromYawPitchRoll(-1.1f, 0.6f, -0.4f) };
            var rotated2 = CameraMath.OutputCamera(frame, parent2, s);
            var relative2 = Pose.Mul(parent2.Inverse(), rotated2);
            Check(Vector3.Distance(relative2.P, relative.P) < 1e-5f && Pose.AngleBetween(relative2.Q, relative.Q) < 1e-5f,
                "rig offset stays relative when parent moves");

            // Symmetric constraints clamp both translation and rotation per axis.
            s.CameraLimitXmm = 50;
            s.CameraLimitYmm = 20;
            s.CameraLimitZmm = 100;
            s.CameraLimitYawDeg = 45;
            s.CameraLimitPitchDeg = 10;
            s.CameraLimitRollDeg = 5;
            s.CameraOffsetXmm = 900;
            s.CameraOffsetYmm = -900;
            s.CameraOffsetZmm = -900;
            s.CameraOffsetYawDeg = 120;
            s.CameraOffsetPitchDeg = -80;
            s.CameraOffsetRollDeg = 70;
            Check(CameraRig.EffectiveOffsetMm(s) == new Vector3(50, -20, -100), "translation constraints clamp");
            Check(CameraRig.EffectiveRotationDeg(s) == new Vector3(45, -10, 5), "rotation constraints clamp");
            var clamped = CameraMath.OutputCamera(frame, parent, s);
            var clampedLocal = Pose.Mul(parent.Inverse(), clamped);
            Check(Vector3.Distance(clampedLocal.P, new Vector3(0.05f, -0.02f, 0.1f)) < 1e-5f, "clamped local position");
            var expectedClampedQ = Quaternion.CreateFromYawPitchRoll(45f * MathF.PI / 180f, -10f * MathF.PI / 180f, 5f * MathF.PI / 180f);
            Check(Pose.AngleBetween(clampedLocal.Q, expectedClampedQ) < 1e-5f, "clamped local rotation");

            // Persistence and validation.
            var saved = Settings.Parse(JsonSerializer.Serialize(new Settings
            {
                CameraOffsetXmm = 12.5f, CameraOffsetYmm = -3.5f, CameraOffsetZmm = 77f,
                CameraOffsetYawDeg = 8f, CameraOffsetPitchDeg = -4f, CameraOffsetRollDeg = 2.5f,
                CameraLimitXmm = 100f, CameraLimitYmm = 200f, CameraLimitZmm = 300f,
                CameraLimitYawDeg = 60f, CameraLimitPitchDeg = 30f, CameraLimitRollDeg = 45f,
                MaskEnabled = true, MaskShape = (int)CullingMaskShape.Frustum21x9, MaskFill = true, MaskSizePercent = 135
            }));
            Check(saved.CameraOffsetXmm == 12.5f && saved.CameraOffsetZmm == 77f && saved.CameraOffsetPitchDeg == -4f &&
                  saved.CameraLimitZmm == 300f && saved.CameraLimitRollDeg == 45f, "rig round trip");
            Check(saved.MaskEnabled && saved.MaskShape == (int)CullingMaskShape.Frustum21x9 && saved.MaskFill && saved.MaskSizePercent == 135,
                "mask round trip");
            var invalid = Settings.Parse("""
                {"CameraLimitXmm":-5,"CameraOffsetXmm":50,"CameraLimitYmm":5000,"CameraOffsetYmm":-9999,
                 "CameraLimitPitchDeg":500,"CameraOffsetPitchDeg":200,"MaskShape":99,"MaskSizePercent":900}
                """);
            Check(invalid.CameraLimitXmm == 0 && invalid.CameraOffsetXmm == 0, "negative limit clamps to zero");
            Check(invalid.CameraLimitYmm == Settings.MaxCameraOffsetMm && invalid.CameraOffsetYmm == -Settings.MaxCameraOffsetMm,
                "offset clamps to maximum travel");
            Check(invalid.CameraLimitPitchDeg == Settings.MaxCameraPitchDeg && invalid.CameraOffsetPitchDeg == Settings.MaxCameraPitchDeg,
                "pitch constraint clamps");
            Check(invalid.MaskShape == CullingMaskMath.ShapeCount - 1 && invalid.MaskSizePercent == CullingMaskMath.MaxSizePercent,
                "mask settings clamp");

            // ---- Mask geometry ----
            Check(Enum.GetValues(typeof(CullingMaskShape)).Length == CullingMaskMath.ShapeCount, "nine mask shapes");
            var off = Settings.Parse("""{"MaskEnabled":false}""");
            Check(!CullingMaskMath.Compute(off, 1280, 720).Enabled, "disabled mask reports off");

            MaskGeometry Geo(int shape, bool fill, int size, int w, int h)
            {
                var ms = new Settings { MaskEnabled = true, MaskShape = shape, MaskFill = fill, MaskSizePercent = size };
                return CullingMaskMath.Compute(ms, w, h);
            }
            void Bounds(MaskGeometry m, int l, int t, int r, int b, string name) =>
                Check(m.Left == l && m.Top == t && m.Right == r && m.Bottom == b,
                    $"{name}: expected [{l},{t},{r},{b}], got [{m.Left},{m.Top},{m.Right},{m.Bottom}]");
            float Near(float a, float b) => MathF.Abs(a - b);

            var sqFit = Geo((int)CullingMaskShape.Square, false, 100, 1280, 720);
            Bounds(sqFit, 280, 0, 1000, 720, "square fit");
            var sqFill = Geo((int)CullingMaskShape.Square, true, 100, 1280, 720);
            Check(sqFill.Left == 0 && sqFill.Right == 1280 && Near(sqFill.Scale, 1280f / 720f) < 1e-5f, "square fill covers window");
            Bounds(Geo((int)CullingMaskShape.Square, false, 50, 1280, 720), 460, 180, 820, 540, "square fit 50%");

            var rectFit = Geo((int)CullingMaskShape.Rectangle, false, 100, 1280, 720);
            Bounds(rectFit, 100, 0, 1180, 720, "3:2 rectangle fit");
            var rectFill = Geo((int)CullingMaskShape.Rectangle, true, 100, 1280, 720);
            Bounds(rectFill, 0, 0, 1280, 720, "3:2 rectangle fill");

            var f169 = Geo((int)CullingMaskShape.Frustum16x9, false, 100, 1280, 720);
            Bounds(f169, 0, 0, 1280, 720, "16:9 fit on 16:9 window");
            var f169sq = Geo((int)CullingMaskShape.Frustum16x9, false, 100, 1000, 1000);
            Bounds(f169sq, 0, 218, 1000, 782, "16:9 fit on square window");
            Check(Near(f169sq.Scale, 0.5625f) < 1e-5f, "16:9 square scale");

            var f219Fit = Geo((int)CullingMaskShape.Frustum21x9, false, 100, 1280, 720);
            Bounds(f219Fit, 0, 85, 1280, 635, "21:9 fit on 16:9 window");
            var f219Fill = Geo((int)CullingMaskShape.Frustum21x9, true, 100, 1280, 720);
            Check(f219Fill.Left == 0 && f219Fill.Right == 1280 && f219Fill.Top == 0 && f219Fill.Bottom == 720 &&
                  Near(f219Fill.Scale, 1f) < 1e-5f, "21:9 fill covers 16:9 window");

            var f43Fit = Geo((int)CullingMaskShape.Frustum4x3, false, 100, 1280, 720);
            Bounds(f43Fit, 160, 0, 1120, 720, "4:3 fit on 16:9 window");
            var f43Fill = Geo((int)CullingMaskShape.Frustum4x3, true, 100, 1280, 720);
            Check(f43Fill.Left == 0 && f43Fill.Right == 1280 && f43Fill.Top == 0 && f43Fill.Bottom == 720 &&
                  Near(f43Fill.Scale, 4f / 3f) < 1e-5f, "4:3 fill covers 16:9 window");

            // Unit-shape reference tests used by the rendered pixel checks.
            Check(CullingMaskMath.Contains(CullingMaskShape.Circle, 0f, 0f) &&
                  CullingMaskMath.Contains(CullingMaskShape.Circle, 0.7f, 0.7f) &&
                  !CullingMaskMath.Contains(CullingMaskShape.Circle, 0.8f, 0.8f), "circle unit test");
            Check(CullingMaskMath.Contains(CullingMaskShape.Triangle, 0f, 0f) &&
                  !CullingMaskMath.Contains(CullingMaskShape.Triangle, 0.9f, 0.8f) &&
                  CullingMaskMath.Contains(CullingMaskShape.Triangle, 0.4f, -0.7f), "triangle unit test");
            Check(CullingMaskMath.Contains(CullingMaskShape.Pentagon, 0f, 0f) &&
                  !CullingMaskMath.Contains(CullingMaskShape.Pentagon, 0.95f, 0.9f), "pentagon unit test");
            Check(CullingMaskMath.Contains(CullingMaskShape.Hexagon, 0f, 0f) &&
                  !CullingMaskMath.Contains(CullingMaskShape.Hexagon, 0.8f, 0.8f) &&
                  CullingMaskMath.Contains(CullingMaskShape.Hexagon, 0.7f, 0.4f), "hexagon unit test");

            if (ok) report.AppendLine("Camera rig, constraints and culling mask geometry PASS");
            return ok;
        }
    }
}
