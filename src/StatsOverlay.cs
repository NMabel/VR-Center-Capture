using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using SharpDX.Direct3D11;

namespace VRMirrorTools
{
    // The flip-model swap chain owns OUTPUT. Composite into the actual back buffer
    // so the opt-in diagnostics survive Present, recording and screenshots.
    internal sealed class StatsOverlay
    {
        const int Width = 450, Height = 30;
        readonly byte[] pixels = new byte[Width * Height * 4];
        string last;
        public void Draw(DeviceContext context, Texture2D target, string text, int width, int height)
        {
            if (last != text)
            {
                using var bitmap = new Bitmap(Width, Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bitmap))
                using (var font = new Font("Segoe UI Semibold", 14, GraphicsUnit.Pixel))
                {
                    g.Clear(Color.FromArgb(20, 37, 54));
                    g.DrawString(text, font, Brushes.White, 6, 5);
                }
                var data = bitmap.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.ReadOnly, bitmap.PixelFormat);
                try { Marshal.Copy(data.Scan0, pixels, 0, pixels.Length); }
                finally { bitmap.UnlockBits(data); }
                last = text;
            }
            context.UpdateSubresource(pixels, target, 0, Width * 4, 0,
                new ResourceRegion(0, 0, 0, Math.Min(width, Width), Math.Min(height, Height), 1));
        }
    }
}
