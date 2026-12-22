using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using SharpDX.Direct3D11;

namespace VRMirrorTools
{
    internal static class OpenXrTests
    {
        static void Check(bool ok, string why)
        {
            if (!ok) throw new InvalidOperationException(why);
        }

        static void Sample(Device device, ShaderResourceView view, int component, bool depth)
        {
            using var tex = view.ResourceAs<Texture2D>();
            var d = tex.Description;
            d.BindFlags = BindFlags.None;
            d.Usage = ResourceUsage.Staging;
            d.CpuAccessFlags = CpuAccessFlags.Read;
            using var read = new Texture2D(device, d);
            var ctx = device.ImmediateContext;
            ctx.CopyResource(tex, read);
            var box = ctx.MapSubresource(read, 0, MapMode.Read, MapFlags.None);
            try
            {
                float Value(int i) => (float)BitConverter.Int16BitsToHalf(Marshal.ReadInt16(box.DataPointer, i*2));
                Check(Value(component)==1 && Value(1-component)==0, "Eye slice");
                Check(Math.Abs(Value(3)-(depth ? 1/0.55f : 0))<0.002f, "Depth in metres");
            }
            finally { ctx.UnmapSubresource(read, 0); }
        }

        internal static int Run(string dir, string exe)
        {
            Directory.CreateDirectory(dir);
            try
            {
                Check(OpenXrSource.LayoutOk, "Frame layout");
                using var window = new OutputForm();
                using var renderer = new Renderer(window.Handle,640,360,-1);
                using var source = new OpenXrSource();
                using var child = Process.Start(new ProcessStartInfo(Path.GetFullPath(exe)) {
                    UseShellExecute=false, RedirectStandardInput=true, RedirectStandardOutput=true, CreateNoWindow=true });
                foreach (bool depth in new[]{true,false,true})
                {
                    source.Request();
                    child.StandardInput.WriteLine(depth ? "depth" : "eyes");
                    Check(child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult()=="ok","Producer failed");
                    var settings = new Settings { Source=CaptureSource.OpenXrCenter, CenterOffset=100 };
                    var dp = new DrawParams { S=settings };
                    Check(source.Read(renderer.Device,dp,true,out var f),source.Status);
                    Check(dp.SrcWidth==240 && dp.SrcHeight==120 && dp.OpenXrDepth==depth && dp.GameWarp==depth,"Projection metadata");
                    Check(Math.Abs(f.Head.P.X)<0.001 && Math.Abs(f.EyeToHeadL.P.X+.032)<.001,"Pose");
                    Sample(renderer.Device,dp.SrvL,0,depth);
                    Sample(renderer.Device,dp.SrvR,1,depth);
                    dp.Frame=f;
                    dp.OutputCamera=depth ? CameraMath.GameOutputCamera(f,f.Head,settings) : CameraMath.OutputCamera(f,f.Head,settings);
                    if (!depth) { dp.HaveR=false; dp.SrvR=null; }
                    string path=Path.Combine(dir,depth?"depth.png":"fallback.png");
                    renderer.ShotPath=path;
                    Check(renderer.Draw(dp,true) && renderer.ShotResult=="ok",renderer.ShotResult);
                    using var bmp = new Bitmap(path);
                    var pixel=bmp.GetPixel(bmp.Width/2,bmp.Height/2);
                    Check((depth ? pixel.G>240 && pixel.R<10 : pixel.R>240 && pixel.G<10) && pixel.B<10,"Unexpected output "+pixel);
                    Console.WriteLine(source.Status+" "+pixel);
                }
                var eye = new DrawParams();
                Check(source.Read(renderer.Device,eye,false,out _) && !eye.GameWarp, "Headset mode");
                source.Dispose();
                Check(!source.Read(renderer.Device,new DrawParams(),true,out _), "Stale frame on reconnect");
                child.StandardInput.Close();
                Check(child.WaitForExit(5000) && child.ExitCode==0,"Shutdown");
                return 0;
            }
            catch(Exception e) { Console.Error.WriteLine(e); return 1; }
        }
    }
}
