using System;

namespace VRMirrorTools
{
    /// <summary>
    /// Shapes selectable for the output-stage virtual culling mask.
    /// The last three are aspect-locked camera frustum viewports.
    /// </summary>
    public enum CullingMaskShape
    {
        Square = 0,
        Rectangle = 1,      // 3:2
        Triangle = 2,       // equilateral, point up
        Circle = 3,
        Pentagon = 4,       // regular, point up
        Hexagon = 5,        // regular, point up
        Frustum16x9 = 6,
        Frustum21x9 = 7,
        Frustum4x3 = 8,
    }

    /// <summary>Mask placement in output pixels, shared by the renderer and tests.</summary>
    public struct MaskGeometry
    {
        public bool Enabled;
        public CullingMaskShape Shape;
        public float Scale;         // scale of the unit shape in q-space (qx = ndc.x * aspect, qy = ndc.y)
        public float ExtentX, ExtentY;
        public float Aspect;
        public int Left, Top, Right, Bottom; // scissor rectangle in output pixels

        public bool IsEmpty => Right <= Left || Bottom <= Top;
    }

    internal static class CullingMaskMath
    {
        internal const int ShapeCount = 9;
        internal const int MinSizePercent = 10;
        internal const int MaxSizePercent = 200;

        // Triangle/Pentagon/Hexagon unit vertices, matching the shader. Convex, counter-clockwise.
        internal static readonly (float x, float y)[] TriangleUnit =
        {
            (-1f, -0.8660254f), (1f, -0.8660254f), (0f, 0.8660254f)
        };

        internal static readonly (float x, float y)[] PentagonUnit =
        {
            (0f, 0.9045085f), (-0.9510565f, 0.2135255f), (-0.5877853f, -0.9045085f),
            (0.5877853f, -0.9045085f), (0.9510565f, 0.2135255f)
        };

        internal static readonly (float x, float y)[] HexagonUnit =
        {
            (0f, 1f), (-0.8660254f, 0.5f), (-0.8660254f, -0.5f),
            (0f, -1f), (0.8660254f, -0.5f), (0.8660254f, 0.5f)
        };

        internal static void Extents(CullingMaskShape shape, out float ex, out float ey)
        {
            switch (shape)
            {
                case CullingMaskShape.Square: ex = 1f; ey = 1f; break;
                case CullingMaskShape.Rectangle: ex = 1.5f; ey = 1f; break;
                case CullingMaskShape.Triangle: ex = 1f; ey = 0.8660254f; break;
                case CullingMaskShape.Circle: ex = 1f; ey = 1f; break;
                case CullingMaskShape.Pentagon: ex = 0.9510565f; ey = 0.9045085f; break;
                case CullingMaskShape.Hexagon: ex = 0.8660254f; ey = 1f; break;
                case CullingMaskShape.Frustum16x9: ex = 16f / 9f; ey = 1f; break;
                case CullingMaskShape.Frustum21x9: ex = 21f / 9f; ey = 1f; break;
                case CullingMaskShape.Frustum4x3: ex = 4f / 3f; ey = 1f; break;
                default: throw new ArgumentOutOfRangeException(nameof(shape));
            }
        }

        internal static MaskGeometry Compute(Settings s, int width, int height)
        {
            var m = new MaskGeometry { Enabled = false };
            if (s == null || !s.MaskEnabled || width <= 0 || height <= 0) return m;

            int shapeIndex = Math.Clamp(s.MaskShape, 0, ShapeCount - 1);
            var shape = (CullingMaskShape)shapeIndex;
            Extents(shape, out float ex, out float ey);
            float aspect = width / (float)height;
            // Fit: the whole shape is visible. Fill: its bounding box covers the window.
            // Both use a uniform scale, so the shape's proportions never change.
            float fit = MathF.Min(aspect / ex, 1f / ey);
            float fill = MathF.Max(aspect / ex, 1f / ey);
            float size = Math.Clamp(s.MaskSizePercent, MinSizePercent, MaxSizePercent) / 100f;
            float scale = (s.MaskFill ? fill : fit) * size;

            float halfW = scale * ex * height * 0.5f;
            float halfH = scale * ey * height * 0.5f;
            int left = (int)MathF.Floor(width * 0.5f - halfW);
            int right = (int)MathF.Ceiling(width * 0.5f + halfW);
            int top = (int)MathF.Floor(height * 0.5f - halfH);
            int bottom = (int)MathF.Ceiling(height * 0.5f + halfH);

            m.Enabled = true;
            m.Shape = shape;
            m.Scale = scale;
            m.ExtentX = ex;
            m.ExtentY = ey;
            m.Aspect = aspect;
            m.Left = Math.Clamp(left, 0, width);
            m.Top = Math.Clamp(top, 0, height);
            m.Right = Math.Clamp(right, 0, width);
            m.Bottom = Math.Clamp(bottom, 0, height);
            return m;
        }

        /// <summary>Reference point test in unit-shape coordinates; mirrors insideMask() in the shader.</summary>
        internal static bool Contains(CullingMaskShape shape, float u, float v)
        {
            Extents(shape, out float ex, out float ey);
            switch (shape)
            {
                case CullingMaskShape.Circle:
                    return u * u + v * v <= 1f;
                case CullingMaskShape.Triangle:
                    return v <= ey && v >= -ey && MathF.Abs(u) <= (ey - v) / (2f * ey);
                case CullingMaskShape.Pentagon:
                    return InsideConvex(PentagonUnit, u, v);
                case CullingMaskShape.Hexagon:
                    return InsideConvex(HexagonUnit, u, v);
                default:
                    return MathF.Abs(u) <= ex && MathF.Abs(v) <= ey;
            }
        }

        static bool InsideConvex((float x, float y)[] poly, float u, float v)
        {
            for (int i = 0; i < poly.Length; i++)
            {
                var a = poly[i];
                var b = poly[(i + 1) % poly.Length];
                float cross = (b.x - a.x) * (v - a.y) - (b.y - a.y) * (u - a.x);
                if (cross < -1e-5f) return false;
            }
            return true;
        }

        /// <summary>Maps an output pixel's centre into unit-shape coordinates.</summary>
        internal static void UnitAtPixel(MaskGeometry m, int x, int y, int width, int height, out float u, out float v)
        {
            float nx = ((x + 0.5f) / width) * 2f - 1f;
            float ny = 1f - ((y + 0.5f) / height) * 2f;
            float qx = nx * m.Aspect;
            float qy = ny;
            u = qx / m.Scale;
            v = qy / m.Scale;
        }
    }
}
