using System;
using System.Numerics;

namespace VRMirrorTools
{
    /// <summary>
    /// GoPro-style camera mounted on the HMD. The local pose is always expressed in the
    /// parent HMD frame: +X right, +Y up, +Z forward. Rotation offsets use the same yaw/pitch/roll
    /// convention as <see cref="Pose.YawPitchRollDeg"/>. Each axis is clamped by its symmetric limit
    /// before it is composed with the parent pose.
    /// </summary>
    internal static class CameraRig
    {
        const float Rad = MathF.PI / 180f;

        internal static Vector3 EffectiveOffsetMm(Settings s) => new Vector3(
            Math.Clamp(s.CameraOffsetXmm, -s.CameraLimitXmm, s.CameraLimitXmm),
            Math.Clamp(s.CameraOffsetYmm, -s.CameraLimitYmm, s.CameraLimitYmm),
            Math.Clamp(s.CameraOffsetZmm, -s.CameraLimitZmm, s.CameraLimitZmm));

        internal static Vector3 EffectiveRotationDeg(Settings s) => new Vector3(
            Math.Clamp(s.CameraOffsetYawDeg, -s.CameraLimitYawDeg, s.CameraLimitYawDeg),
            Math.Clamp(s.CameraOffsetPitchDeg, -s.CameraLimitPitchDeg, s.CameraLimitPitchDeg),
            Math.Clamp(s.CameraOffsetRollDeg, -s.CameraLimitRollDeg, s.CameraLimitRollDeg));

        internal static Pose LocalPose(Settings s)
        {
            var t = EffectiveOffsetMm(s);
            var r = EffectiveRotationDeg(s);
            return new Pose
            {
                // Forward (+Z in the rig UI) is -Z in OpenVR / System.Numerics camera space.
                P = new Vector3(t.X, t.Y, -t.Z) * 0.001f,
                Q = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(r.X * Rad, r.Y * Rad, r.Z * Rad))
            };
        }
    }
}
