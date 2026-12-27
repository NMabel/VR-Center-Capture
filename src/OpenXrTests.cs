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

        static void Sample(Device device, ShaderResourceView view, int component, float expected)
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
                Check(Math.Abs(Value(3)-expected)<0.002f, "Depth in metres");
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
                using var source = new OpenXrSource(Environment.ProcessId);
                var start = new ProcessStartInfo(Path.GetFullPath(exe)) {
                    UseShellExecute=false, RedirectStandardInput=true, RedirectStandardOutput=true, CreateNoWindow=true };
                start.Environment["VMT_XR_TEST_CHANNEL"]=Environment.ProcessId.ToString();
                using var child = Process.Start(start);
                void Send(string cmd)
                {
                    child.StandardInput.WriteLine(cmd);
                    Check(child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult()=="ok","Producer failed");
                }
                void Publish(Settings settings,string mode,bool center)
                {
                    source.Request(settings,center);
                    int before=source.Sequence;
                    for(int i=0;i<60;i++) {
                        System.Threading.Thread.Sleep(10);
                        source.Request(settings,center);
                        Send(mode);
                        if(source.Sequence!=before) return;
                    }
                    throw new Exception(mode+" "+settings.XrView+" timeout "+source.Diagnostics()+" "+source.Performance());
                }
                foreach (string mode in new[]{"depth","partial","eyes","invalid","d16","msaa","wide","detached","stale","depth"})
                {
                    bool wide=mode is "wide" or "detached" or "stale";
                    bool depth=mode is "depth" or "d16" or "msaa" or "wide";
                    var settings=new Settings { Source=CaptureSource.OpenXrCenter, CenterOffset=100, ProfileXrGpu=true, CaptureScale=100, PauseOnStalls=false, ProtectHeadset=false };
                    DrawParams Frame(bool expected)
                    {
                        Publish(settings,mode,true);
                        var d=new DrawParams { S=settings };
                        bool have=source.Read(renderer.Device,d,true,out var f);
                        Check(have==expected,$"{mode} {settings.XrView} {source.Status} {source.Diagnostics()}");
                        if (!have) return d;
                        Check(d.SrcWidth==(wide?512:240) && d.SrcHeight==(wide?512:120),"Projection metadata");
                        Check(Math.Abs(f.Head.P.X)<0.001 && Math.Abs(f.EyeToHeadL.P.X+.032)<.001,"Pose");
                        d.Frame=f;
                        d.OutputCamera=d.GameWarp ? CameraMath.GameOutputCamera(f,f.Head,settings) : CameraMath.OutputCamera(f,f.Head,settings);
                        if(!d.GameWarp && d.XrDirect==0) { d.HaveR=false; d.SrvR=null; }
                        return d;
                    }
                    Color Render(DrawParams d,bool have,string label)
                    {
                        string path=Path.Combine(dir,$"{mode}-{label}.png");
                        renderer.ShotPath=path;
                        Check(renderer.Draw(d,have) && renderer.ShotResult=="ok",renderer.ShotResult);
                        using var image=new Bitmap(path);
                        return image.GetPixel(320,180);
                    }
                    var dp=Frame(true);
                    string info=source.Diagnostics();
                    Console.WriteLine($"{mode} · {source.Status}");
                    File.WriteAllText(Path.Combine(dir,mode+".txt"),info);
                    Check(info.Contains("Synthetic XR") && info.Contains("requested") && info.Contains(64f.ToString("F1")),info);
                    Check(dp.GameWarp==depth && dp.OpenXrDepth==depth,info);
                    float metres=wide?0.2f:1/0.55f;
                    if(depth) Sample(renderer.Device,dp.SrvL,0,metres);
                    using var lab=new ReconstructionLab();
                    string sampleDir=Path.Combine(dir,"lab");
                    if(mode=="depth") {
                        Check(source.LayerCount==2 && source.Layers[1].Kind=="Quad" && source.Layers[1].Width==1.2f,"Layer report");
                        renderer.SampleFrame=output=>lab.Begin(renderer.Device,dp,source,output,sampleDir);
                    }
                    var pixel=Render(dp,true,"default");
                    if(mode=="depth") {
                        for(int n=0;lab.Busy && n<500;n++) {
                            System.Threading.Thread.Sleep(10);
                            lab.Poll(renderer.Device);
                        }
                        Check(lab.Status.StartsWith("Saved"),lab.Status);
                        Console.WriteLine(lab.Status);
                    }
                    Check((pixel.R>240 && pixel.G<10) && pixel.B<10,"Unexpected output "+pixel);
                    if(mode=="depth") {
                        Check(info.Contains("Visibility mask left only"),info);
                        using(var masked=new Bitmap(Path.Combine(dir,"depth-default.png")))
                            Check(masked.GetPixel(520,180).G>240,"Hidden strip must use other eye");
                        settings.XrVisibilityMask=false;
                        dp=Frame(true);
                        Render(dp,true,"unmasked");
                        using(var unmasked=new Bitmap(Path.Combine(dir,"depth-unmasked.png")))
                            Check(unmasked.GetPixel(520,180).R>240,"Disabled mask");
                        // Isolate filtering from parallax. A red near surface borders
                        // a blue background with a one-texel gap in both depth maps.
                        dp.Frame.EyeToHeadL=dp.Frame.EyeToHeadR=Pose.Identity;
                        dp.OutputCamera=dp.Frame.Head;
                        var pixels=new ushort[240*120*4];
                        for(int i=0;i<pixels.Length/4;i++) {
                            int x=i%240;
                            pixels[i*4+(x<100?0:2)]=0x3c00;
                            pixels[i*4+3]=(ushort)(x<100?0x3c00:x==120?0:0x4900);
                        }
                        foreach(var view in new[]{dp.SrvL,dp.SrvR}) {
                            using var tex=view.ResourceAs<Texture2D>();
                            renderer.Device.ImmediateContext.UpdateSubresource(pixels,tex,0,240*8,0);
                        }
                        dp.LabView=3;
                        Render(dp,true,"edge-diagnostic");
                        using(var map=new Bitmap(Path.Combine(dir,"depth-edge-diagnostic.png"))) {
                            bool found=false;
                            for(int x=240;x<300;x++)found|=map.GetPixel(x,180).R>240;
                            Check(found,"Silhouette diagnostic");
                        }
                        dp.LabView=0;
                        dp.DebugDepth=true;
                        var hole=Render(dp,true,"edge-depth");
                        Check(hole.R>240 && hole.B>240 && hole.G<10,"Missing depth must stay visible");
                        dp.DebugDepth=false;
                        var filled=Render(dp,true,"edge-color");
                        Check(filled.B>240 && filled.R<10,"Unfilled narrow crack "+filled);
                        using(var edge=new Bitmap(Path.Combine(dir,"depth-edge-color.png"))) {
                            for(int x=240;x<300;x++) {
                                var c=edge.GetPixel(x,180);
                                Check(Math.Max(c.R,c.B)>240 && Math.Min(c.R,c.B)<10,"Mixed silhouette "+c);
                            }
                        }
                        settings.XrCompareDepth=true;
                        for(int i=0;i<pixels.Length/4;i++) {
                            pixels[i*4]=0x3c00; pixels[i*4+2]=0; pixels[i*4+3]=0x3c00;
                        }
                        using(var near=dp.SrvR.ResourceAs<Texture2D>())
                            renderer.Device.ImmediateContext.UpdateSubresource(pixels,near,0,240*8,0);
                        Check(Render(dp,true,"balanced").R>240,"Near foreground must win");
                        settings.FastWarp=false;
                        Check(Render(dp,true,"quality").R>240,"Quality near foreground");
                        settings.XrHud=true;
                        // Both eyes valid at the center. Preferred eye has blue overlay.
                        for(int i=0;i<pixels.Length/4;i++) {
                            pixels[i*4]=0; pixels[i*4+2]=0x3c00; pixels[i*4+3]=0x4900;
                        }
                        using(var far=dp.SrvL.ResourceAs<Texture2D>())
                            renderer.Device.ImmediateContext.UpdateSubresource(pixels,far,0,240*8,0);
                        Check(Render(dp,true,"hud").B>240,"HUD preferred eye");
                        settings.XrHud=false;
                        Check(Render(dp,true,"quality-foreground").R>240,"Closer eye wins over valid far eye");
                        settings.XrForward=true;
                        Check(Render(dp,true,"forward-near").R>240 && renderer.ForwardError==null,"Forward z-buffer "+renderer.ForwardError);
                        settings.XrAutoHud=true;
                        dp.HudDiagnostic=true;
                        var hudMask=Render(dp,true,"forward-no-overlay");
                        Check(hudMask.R==0 && renderer.ForwardError==null,"False HUD detection on solid foreground");
                        dp.HudDiagnostic=false;
                        settings.XrAutoHud=false;
                        settings.XrForward=false;
                        // A second fixture deliberately replaces the eye pixels.
                        // Verify the lab separately from live metadata acquisition.
                        for(int i=0;i<pixels.Length/4;i++) {
                            int x=i%240;
                            pixels[i*4+3]=(ushort)(x<140?0x3c00:x==150?0:0x4900);
                        }
                        using(var split=dp.SrvR.ResourceAs<Texture2D>())
                            renderer.Device.ImmediateContext.UpdateSubresource(pixels,split,0,240*8,0);
                        renderer.SampleFrame=output=>lab.Begin(renderer.Device,dp,source,output,Path.Combine(dir,"lab-split"));
                        Render(dp,true,"split");
                        for(int n=0;lab.Busy && n<500;n++) {
                            System.Threading.Thread.Sleep(10);
                            lab.Poll(renderer.Device);
                        }
                        Check(lab.Status.StartsWith("Saved"),lab.Status);
                        dp.LabView=1;
                        Check(Render(dp,true,"disagree").R>240,"Depth disagreement");
                        dp.LabView=2;
                        Check(Render(dp,true,"near-right").R>240,"Right contribution");
                        dp.LabView=0;
                        settings.FastWarp=true;
                        settings.XrCompareDepth=false;
                        settings.XrVisibilityMask=true;
                        settings.SourceEye=1;
                        Check(Render(Frame(true),true,"right-primary").G>240,"Right primary");
                        settings.SourceEye=0;
                    }
                    settings.ForceXrFallback=true;
                    Check(!Frame(true).GameWarp && source.Status.Contains("Forced"),"Force fallback");
                    settings.ForceXrFallback=false;
                    if(mode is "detached" or "stale")
                    {
                        settings.XrManualDepth=true;
                        var recovered=Frame(true);
                        Check(recovered.GameWarp==(mode=="detached"),"Fresh double-wide check");
                        if(recovered.GameWarp)
                        {
                            Sample(renderer.Device,recovered.SrvR,1,0.2f);
                            Check(Render(recovered,true,"recovered").R>240 && source.Status.Contains("Estimated"),"Estimated warp");
                        }
                        settings.RequireXrDepth=true;
                        Frame(false);
                        settings.XrManualDepth=false;
                    }
                    foreach(var preview in Enum.GetValues<XrPreview>())
                    {
                        settings.XrView=preview;
                        settings.RequireXrDepth=preview==XrPreview.Color;
                        bool have=preview switch {
                            XrPreview.LeftColor or XrPreview.RightColor=>true,
                            XrPreview.LeftRaw=>mode!="stale",
                            XrPreview.RightRaw=>mode!="stale" && mode!="partial",
                            XrPreview.LeftLinear=>depth || mode=="partial",
                            _=>depth
                        };
                        var test=Frame(have);
                        var mid=Render(test,have,preview.ToString());
                        if(!have) Check(mid.R+mid.G+mid.B==0,"Stale pixels");
                        else if(preview==XrPreview.LeftColor) Check(mid.R>240 && mid.G<10,"Left");
                        else if(preview==XrPreview.RightColor) Check(mid.G>240 && mid.R<10,"Right");
                        else if(preview is XrPreview.LeftRaw or XrPreview.RightRaw)
                            Check(Math.Abs(mid.R-128)<2 && mid.R==mid.G,"Raw Z "+mid);
                        else if(preview is XrPreview.Depth or XrPreview.LeftLinear or XrPreview.RightLinear)
                            Check(mid.R==mid.G && mid.G==mid.B && Math.Abs(mid.R-(wide?229:148))<3,"Metric depth map "+mid);
                        else if(preview==XrPreview.Wireframe && !wide)
                            Check(mid.B>80,"Missing grid "+mid);
                        else if(preview==XrPreview.Coverage)
                            Check(mid.R>240 && mid.G>240 && mid.B<10,"Stereo coverage "+mid);
                    }
                }
                int stable=source.Sequence;
                System.Threading.Thread.Sleep(45);
                Send("depth");
                Check(stable==source.Sequence,"Copied without demand");
                var mono=new Settings { CaptureScale=50, SourceEye=1, ProtectHeadset=false, PauseOnStalls=false };
                source.Request(mono,false);
                Send("flip");
                Check(stable==source.Sequence,"Reversed pair");
                Publish(mono,"depth",false);
                var eye = new DrawParams { S=mono };
                Check(source.Read(renderer.Device,eye,false,out _) && !eye.GameWarp && eye.SrcWidth==120, "Headset mode");
                Check(eye.HaveR && !eye.HaveL,"Wrong mono eye");
                mono.CaptureBudgetMiB=1;
                mono.CaptureScale=100;
                source.Request(mono,true);
                for(int i=0;i<8 && !source.Blocked;i++) {
                    System.Threading.Thread.Sleep(40);
                    Send("wide");
                    source.Read(renderer.Device,new DrawParams { S=mono },true,out _);
                }
                Check(source.Blocked && source.Status.Contains("budget"),"Budget protection "+source.Status);
                source.Dispose();
                Send("wide");
                mono.CaptureBudgetMiB=0;
                mono.PauseOnStalls=true;
                Publish(mono,"depth",false);
                for(int i=0;i<4;i++) {
                    System.Threading.Thread.Sleep(80);
                    Send("depth");
                }
                Check(!source.Read(renderer.Device,new DrawParams { S=mono },false,out _) && source.Blocked &&
                    source.Status.Contains("stalls"),"Pacing protection "+source.Status);
                source.Dispose();
                Send("depth");
                Check(!source.Read(renderer.Device,new DrawParams(),true,out _), "Stale frame on reconnect");
                child.StandardInput.Close();
                Check(child.WaitForExit(5000) && child.ExitCode==0,"Shutdown");
                return 0;
            }
            catch(Exception e) { Console.Error.WriteLine(e); return 1; }
        }
    }
}
