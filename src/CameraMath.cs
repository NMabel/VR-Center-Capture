using System;
using System.Numerics;

namespace VRMirrorTools
{
    internal static class CameraMath
    {
        // OpenVR's "bottom" value points toward +Y and "top" toward -Y.
        // Keep the shader's upper and lower half-angles as positive tangents.
        internal static EyeIntrinsics FromRaw(float l, float r, float t, float b)
            => new EyeIntrinsics { Left = l, Right = r, Up = b, Down = -t };

        // Focal length in output pixels divided by the focus distance in mm.
        // The horizontal FOV and square pixels give the same scale on both axes.
        internal static float PixelsPerMm(Settings s)
            => s.OutputWidth / (2000f * s.FocusDistance * MathF.Tan(s.OutputFovDeg * MathF.PI / 360f));

        internal static Pose OutputCamera(HmdFrame frame, Pose headForView, Settings s)
        {
            var left = frame.EyeToHeadL.P;
            var right = frame.EyeToHeadR.P;
            var origin = (left + right) * 0.5f;
            if (s.EyeMixMode == EyeMixMode.CenterCamera)
            {
                // Interpolate only the eye separation. Both source images must
                // project to the same camera, with full head smoothing at 0% too.
                var eye = s.SourceEye == 1 ? right : left;
                origin = Vector3.Lerp(eye, origin, Math.Clamp(s.CenterOffset, 0, 100) / 100f);
            }
            return HeadChildCamera(headForView, origin, s);
        }

        // Tier 2 (game eye color + real depth): a single centered mono camera at
        // the midpoint between the two eyes, fed by warping the eye views through
        // real depth. This removes the stereo separation / parallax for spectators
        // while still following the HMD with the same rig offset and aim. The
        // OpenVR View nudges (Left/Right/Both mm) do not apply here; use the rig.
        internal static Pose GameOutputCamera(HmdFrame frame, Pose headForView, Settings s)
        {
            var origin = (frame.EyeToHeadL.P + frame.EyeToHeadR.P) * 0.5f;
            var parent = new Pose { Q = headForView.Q, P = headForView.Apply(origin) };
            var rig = CameraRig.LocalPose(s);
            if (rig.P == Vector3.Zero && rig.Q == Quaternion.Identity) return parent;
            return Pose.Mul(parent, rig);
        }

        static Pose HeadChildCamera(Pose headForView, Vector3 eyeOrigin, Settings s)
        {
            // Output axes follow the head, even on headsets with canted eyes.
            var nudge = new Vector3(s.CenterNudgeXmm, s.CenterNudgeYmm, 0) * 0.001f;
            var parent = new Pose { Q = headForView.Q, P = headForView.Apply(eyeOrigin + nudge) };
            // The rig is a child of the HMD parent: local offset/rotation, constrained per axis.
            var rig = CameraRig.LocalPose(s);
            if (rig.P == Vector3.Zero && rig.Q == Quaternion.Identity) return parent;
            return Pose.Mul(parent, rig);
        }
        // The same focus plane and eye transform as the compositor pixel shader.
        // A convex frustum contains the entire image if it contains its four corners.
        internal static float SafeScale(Pose eyeFromOutput, EyeIntrinsics intr, float tanH, float aspect, float distance)
        {
            bool Fits(float scale)
            {
                float dx = (intr.Right - intr.Left) * 0.021f;
                float dy = (intr.Up + intr.Down) * 0.021f;
                for (int i = 0; i < 4; i++)
                {
                    float x = ((i & 1) == 0 ? -1 : 1) * tanH * scale;
                    float y = ((i & 2) == 0 ? -1 : 1) * tanH * scale / aspect;
                    var p = eyeFromOutput.Apply(new Vector3(x, y, -1) * distance);
                    float z = -p.Z;
                    if (z <= 0 || p.X < (intr.Left + dx) * z || p.X > (intr.Right - dx) * z ||
                        p.Y < (-intr.Down + dy) * z || p.Y > (intr.Up - dy) * z) return false;
                }
                return true;
            }
            if (Fits(1)) return 1;
            float lo = 0.70f, hi = 1;
            for (int i = 0; i < 9; i++)
            {
                float mid = (lo + hi) / 2;
                if (Fits(mid)) lo = mid; else hi = mid;
            }
            return lo;
        }
    }
}
