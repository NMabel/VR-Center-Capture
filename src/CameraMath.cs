using System;
using System.Numerics;

namespace CenterCapture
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

            // Output axes follow the head, even on headsets with canted eyes.
            var nudge = new Vector3(s.CenterNudgeXmm, s.CenterNudgeYmm, 0) * 0.001f;
            return new Pose { Q = headForView.Q, P = headForView.Apply(origin + nudge) };
        }
    }
}
