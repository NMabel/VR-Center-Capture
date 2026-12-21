using System;
using System.Numerics;
using Valve.VR;

namespace VRMirrorTools
{
    /// <summary>Rigid transform: p_parent = Q * p_local + P  (OpenVR convention: +X right, +Y up, -Z forward).</summary>
    public struct Pose
    {
        public Quaternion Q;
        public Vector3 P;

        public static Pose Identity => new Pose { Q = Quaternion.Identity, P = Vector3.Zero };

        public Vector3 Apply(Vector3 v) => Vector3.Transform(v, Q) + P;

        /// <summary>a ∘ b : apply b first, then a.</summary>
        public static Pose Mul(Pose a, Pose b) => new Pose
        {
            // Quaternion.Concatenate(x, y) = "x then y"
            Q = Quaternion.Normalize(Quaternion.Concatenate(b.Q, a.Q)),
            P = a.Apply(b.P)
        };

        public Pose Inverse()
        {
            var qi = Quaternion.Conjugate(Q);
            return new Pose { Q = qi, P = -Vector3.Transform(P, qi) };
        }

        public static Pose FromHmd(HmdMatrix34_t m)
        {
            // OpenVR: row-major 3x4, column-vector convention (p' = R p + t).
            // System.Numerics is row-vector convention, so its matrix is the transpose of R.
            var M = new Matrix4x4(
                m.m0, m.m4, m.m8, 0,
                m.m1, m.m5, m.m9, 0,
                m.m2, m.m6, m.m10, 0,
                0, 0, 0, 1);
            return new Pose
            {
                Q = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(M)),
                P = new Vector3(m.m3, m.m7, m.m11)
            };
        }

        public static float AngleBetween(Quaternion a, Quaternion b)
        {
            // Acos(dot) rounds small but visible sub-pixel motions to zero in single precision.
            var d = Quaternion.Conjugate(a) * b;
            return 2f * MathF.Atan2(new Vector3(d.X, d.Y, d.Z).Length(), MathF.Abs(d.W));
        }

        /// <summary>Yaw / pitch / roll in degrees, for display only.</summary>
        public static Vector3 YawPitchRollDeg(Quaternion q)
        {
            var f = Vector3.Transform(new Vector3(0, 0, -1), q);
            var r = Vector3.Transform(new Vector3(1, 0, 0), q);
            float yaw = MathF.Atan2(-f.X, -f.Z) * 180f / MathF.PI;
            float pitch = MathF.Asin(Math.Clamp(f.Y, -1f, 1f)) * 180f / MathF.PI;
            float upY = Vector3.Transform(Vector3.UnitY, q).Y;
            float roll = r.Y * r.Y + upY * upY < 1e-10f ? 0f : MathF.Atan2(r.Y, upY) * 180f / MathF.PI;
            return new Vector3(yaw, pitch, roll);
        }
    }
}
