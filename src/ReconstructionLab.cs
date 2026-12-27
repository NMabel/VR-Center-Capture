using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using SharpDX.Direct3D11;
using System.Windows.Forms;

namespace VRMirrorTools
{
    // Only the settings that change the warp are saved. Never export process
    // names, launch arguments, shared handles or unrelated user preferences.
    internal sealed class ReconstructionLab : IDisposable
    {
        internal sealed class Sample
        {
            public int Version, Width,Height,OutputWidth,OutputHeight,Quality,PreferredEye,MaskShape,MaskSize,LayerCount;
            public long DisplayTime,Revision;
            public uint EstimatedNearMm;
            public HmdFrame Frame;
            public Pose OutputCamera;
            public float Fov;
            public bool MaskEnabled,MaskFill,Hud,Forward,AutoHud;
            public int HudSize,HudY,CaptureScale;
            public OpenXrSource.LayerRecord[] Layers;
        }
        static readonly JsonSerializerOptions Json=new(){IncludeFields=true,WriteIndented=true};
        const long Limit=96L*1024*1024;
        static long Bytes(Sample s) => 16L*s.Width*s.Height+4L*s.OutputWidth*s.OutputHeight;
        static void Validate(Sample s)
        {
            if(s==null || s.Version!=1 || s.Width is <1 or >8192 || s.Height is <1 or >8192 ||
                s.OutputWidth is <2 or >8192 || s.OutputHeight is <2 or >8192 || Bytes(s)>Limit ||
                s.Quality is <0 or >2 || s.PreferredEye is <0 or >1 || s.Fov is <50 or >140 ||
                s.Frame.IntrL.Left>=s.Frame.IntrL.Right || s.Frame.IntrR.Left>=s.Frame.IntrR.Right ||
                s.Frame.IntrL.Up+s.Frame.IntrL.Down<=0 || s.Frame.IntrR.Up+s.Frame.IntrR.Down<=0)
                throw new InvalidDataException("Unsupported sample or over 96 MiB. Reduce capture scale or OUTPUT size.");
        }

        internal void FinishWriting() {
            // Only wait for an already detached disk write, after VR has stopped.
            try { writer?.GetAwaiter().GetResult(); }
            catch(Exception e) {Console.Error.WriteLine(e.Message);}
        }
        Sample sample;
        readonly Texture2D[] staging=new Texture2D[3];
        Query ready;
        int index;
        long start;
        byte[][] data;
        Task<string> writer;
        string folder;
        public bool Busy => ready!=null || writer!=null;
        public string Status {get;private set;}="";
        public void Begin(Device device,DrawParams d,OpenXrSource source,Texture2D output,string path)
        {
            if(Busy)return;
            try {
                var s=d.S;
                if(!d.OpenXrDepth || !d.GameWarp || s.XrView!=XrPreview.Color || d.XrRevision!=source.Revision)
                    throw new InvalidOperationException("Choose centered Color with active stereo depth.");
                sample=new Sample { Version=1, Width=d.SrcWidth, Height=d.SrcHeight,
                    OutputWidth=output.Description.Width,OutputHeight=output.Description.Height,
                    Frame=d.Frame,OutputCamera=d.OutputCamera,DisplayTime=source.DisplayTime,Revision=d.XrRevision,
                    Layers=source.Layers,LayerCount=source.LayerCount,EstimatedNearMm=source.EstimatedNearMm,
                    Forward=s.XrForward,AutoHud=s.XrAutoHud,Quality=s.XrQuality,PreferredEye=s.SourceEye,Fov=s.OutputFovDeg,Hud=s.XrHud,HudSize=s.XrHudSize,HudY=s.XrHudY,
                    CaptureScale=s.CaptureScale,MaskEnabled=s.MaskEnabled,MaskShape=s.MaskShape,MaskFill=s.MaskFill,MaskSize=s.MaskSizePercent };
                Validate(sample);
                folder=path;
                data=new byte[3][];
                index=0;
                using var left=d.SrvL.ResourceAs<Texture2D>();
                using var right=d.SrvR.ResourceAs<Texture2D>();
                var ctx=device.ImmediateContext;
                ready=new Query(device,new QueryDescription {Type=QueryType.Event});
                int i=0;
                foreach(var tex in new[]{left,right,output}) {
                    var desc=tex.Description;
                    if(desc.Width!=(i==2?sample.OutputWidth:sample.Width) || desc.Height!=(i==2?sample.OutputHeight:sample.Height) ||
                       desc.Format!=(i==2?SharpDX.DXGI.Format.B8G8R8A8_UNorm:SharpDX.DXGI.Format.R16G16B16A16_Float))
                        throw new InvalidDataException("Unexpected sample texture");
                    desc.Usage=ResourceUsage.Staging;
                    desc.CpuAccessFlags=CpuAccessFlags.Read;
                    desc.BindFlags=BindFlags.None; desc.OptionFlags=ResourceOptionFlags.None;
                    staging[i]=new Texture2D(device,desc);
                    ctx.CopyResource(tex,staging[i++]);
                }
                ctx.End(ready);
                start=Environment.TickCount64;
                Status="Reading one frame…";
            } catch(Exception e){Dispose(); Status=e.Message;}
        }
        public void Poll(Device device)
        {
            try {
                if(writer!=null) {
                    if(writer.IsCompleted) {
                        var finished=writer; writer=null;
                        Status="Saved "+finished.GetAwaiter().GetResult();
                    }
                    return;
                }
                if(ready==null)return;
                if(Environment.TickCount64-start>5000)throw new TimeoutException("Sample readback timed out");
                var ctx=device.ImmediateContext;
                if(!ctx.GetData(ready,AsynchronousFlags.DoNotFlush,out int done)||done==0)return;
                var tex=staging[index]; var desc=tex.Description;
                int stride=desc.Width*(index==2?4:8);
                var box=ctx.MapSubresource(tex,0,MapMode.Read,MapFlags.DoNotWait);
                if(box.DataPointer==IntPtr.Zero)return;
                try {
                    data[index]=new byte[stride*desc.Height];
                    for(int y=0;y<desc.Height;y++)
                        Marshal.Copy(box.DataPointer+y*box.RowPitch,data[index],stride*y,stride);
                } finally {ctx.UnmapSubresource(tex,0);}
                tex.Dispose(); staging[index]=null;
                if(++index<3)return;
                var bytes=data; var meta=sample; var path=folder;
                Dispose();
                Status="Writing sample…";
                writer=Task.Run(()=>Save(path,meta,bytes));
            } catch(Exception e){Dispose();Status=e.Message;}
        }
        public void Dispose()
        {
            ready?.Dispose(); ready=null; data=null;
            for(int i=0;i<3;i++){staging[i]?.Dispose(); staging[i]=null;}
        }
        static string Save(string path,Sample s,byte[][] bytes)
        {
            Directory.CreateDirectory(path);
            File.WriteAllBytes(Path.Combine(path,"left.rgba16f"),bytes[0]);
            File.WriteAllBytes(Path.Combine(path,"right.rgba16f"),bytes[1]);
            using var image=new Bitmap(s.OutputWidth,s.OutputHeight,PixelFormat.Format32bppRgb);
            var bits=image.LockBits(new Rectangle(0,0,image.Width,image.Height),ImageLockMode.WriteOnly,PixelFormat.Format32bppRgb);
            try {
                for(int y=0;y<s.OutputHeight;y++)Marshal.Copy(bytes[2],4*y*s.OutputWidth,bits.Scan0+y*bits.Stride,4*s.OutputWidth);
            } finally {image.UnlockBits(bits);}
            image.Save(Path.Combine(path,"reference.png"),ImageFormat.Png);
            File.WriteAllText(Path.Combine(path,"sample.json"),JsonSerializer.Serialize(s,Json));
            return path;
        }

        internal static string Replay(string file)
        {
            if(new FileInfo(file).Length>65536)throw new InvalidDataException("Invalid manifest size");
            var s=JsonSerializer.Deserialize<Sample>(File.ReadAllText(file),Json);
            Validate(s);
            string dir=Path.GetDirectoryName(Path.GetFullPath(file));
            string result=Path.Combine(dir,"analysis-"+Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(result);
            using var window=new OutputForm();
            using var r=new Renderer(window.Handle,s.OutputWidth,s.OutputHeight,-1);
            ShaderResourceView Load(string name) {
                using var stream=File.OpenRead(Path.Combine(dir,name+".rgba16f"));
                int size=s.Width*s.Height*8;
                if(stream.Length!=size)throw new InvalidDataException("Wrong eye texture size");
                byte[] pixels=new byte[size];
                stream.ReadExactly(pixels);
                using var tex=new Texture2D(r.Device,new Texture2DDescription {
                    Width=s.Width,Height=s.Height,MipLevels=1,ArraySize=1,Format=SharpDX.DXGI.Format.R16G16B16A16_Float,
                    BindFlags=BindFlags.ShaderResource,SampleDescription=new SharpDX.DXGI.SampleDescription(1,0)});
                r.Device.ImmediateContext.UpdateSubresource(pixels,tex,0,s.Width*8,0);
                return new ShaderResourceView(r.Device,tex);
            }
            using var l=Load("left"); using var right=Load("right");
            var settings=new Settings { Source=CaptureSource.OpenXrCenter, OutputFovDeg=s.Fov, SourceEye=s.PreferredEye,
                XrForward=s.Forward,XrAutoHud=s.AutoHud,XrHud=s.Hud,XrHudSize=s.HudSize,XrHudY=s.HudY,VSync=false,MaskEnabled=s.MaskEnabled,
                MaskShape=s.MaskShape,MaskFill=s.MaskFill,MaskSizePercent=s.MaskSize,XrQuality=s.Quality };
            var dp=new DrawParams { S=settings,Frame=s.Frame,OutputCamera=s.OutputCamera,SrcWidth=s.Width,SrcHeight=s.Height,
                SrvL=l,SrvR=right,DepthL=l,DepthR=right,HaveL=true,HaveR=true,GameWarp=true,OpenXrDepth=true,SrcSrgb=true };
            string Shot(string name) {
                string path=Path.Combine(result,name+".png");
                r.ShotPath=path;
                if(!r.Draw(dp,true)||r.ShotResult!="ok")throw new InvalidOperationException(r.ShotResult);
                if(r.ForwardError!=null)throw new InvalidOperationException(r.ForwardError);
                return path;
            }
            Shot("replay");
            settings.XrForward=false;
            var times=new double?[3];
            string[] names={"performance","balanced","quality"};
            for(int i=0;i<3;i++) {
                settings.XrQuality=i;
                Shot(names[i]);
                times[i]=r.Benchmark(dp);
            }
            settings.XrQuality=s.Quality;
            settings.XrForward=true;
            settings.XrHud=settings.XrAutoHud=false;
            Shot("forward");
            double? forwardTime=r.Benchmark(dp);
            settings.XrAutoHud=true;
            Shot("forward-auto");
            double? autoTime=r.Benchmark(dp);
            dp.HudDiagnostic=true;Shot("hud-detection");dp.HudDiagnostic=false;
            settings.XrAutoHud=false;
            settings.MaskEnabled=false;
            dp.DebugDepth=true; Shot("forward-depth"); dp.DebugDepth=false;
            dp.DebugWarpMask=true; var forwardMap=Shot("forward-coverage");dp.DebugWarpMask=false;
            settings.XrForward=false;
            // Exclude any user crop from the diagnostics so black mask pixels
            // aren't counted as reconstruction failures.
            settings.MaskEnabled=false;
            dp.DebugWarpMask=true;
            var coverage=Shot("coverage");
            dp.DebugWarpMask=false;
            dp.DebugDepth=true; Shot("depth"); dp.DebugDepth=false;
            dp.LabView=1; var confidence=Shot("confidence");
            dp.LabView=2; Shot("contribution");
            dp.LabView=3; var edge=Shot("depth-edges");
            long Count(string path,Func<byte,byte,byte,bool> match) {
                using var bmp=new Bitmap(path);
                var b=bmp.LockBits(new Rectangle(0,0,bmp.Width,bmp.Height),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
                long n=0;
                try {
                    byte[] row=new byte[bmp.Width*4];
                    for(int y=0;y<bmp.Height;y++){
                        Marshal.Copy(b.Scan0+y*b.Stride,row,0,row.Length);
                        for(int x=0;x<row.Length;x+=4)if(match(row[x+2],row[x+1],row[x]))n++;
                    }
                }finally{bmp.UnlockBits(b);}
                return n;
            }
            long total=(long)s.OutputWidth*s.OutputHeight;
            // Measure proximity to resolved depth edges, not ground-truth accuracy.
            long boundary=0, boundaryMissing=0;
            using(var edgesMap=new Bitmap(edge))
            using(var visibility=new Bitmap(coverage)) {
                byte[] Pixels(Bitmap b) {
                    var region=b.LockBits(new Rectangle(0,0,b.Width,b.Height),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
                    try {
                        byte[] values=new byte[b.Width*b.Height*4];
                        for(int y=0;y<b.Height;y++)
                            Marshal.Copy(region.Scan0+y*region.Stride,values,y*b.Width*4,b.Width*4);
                        return values;
                    } finally {b.UnlockBits(region);}
                }
                var edgesData=Pixels(edgesMap); var valid=Pixels(visibility);
                int stride=s.OutputWidth*4;
                for(int y=1;y<s.OutputHeight-1;y++)for(int x=1;x<s.OutputWidth-1;x++) {
                    int k=y*stride+x*4;
                    if((edgesData[k]|edgesData[k-4]|edgesData[k+4]|edgesData[k-stride]|edgesData[k+stride])==0)continue;
                    boundary++;
                    if((valid[k+1]|valid[k+2])==0)boundaryMissing++;
                }
            }
            long missing=Count(coverage,(a,b,c)=>a==0&&b==0);
            long both=Count(coverage,(a,b,c)=>a>0&&b>0);
            long disagree=Count(confidence,(a,b,c)=>a>200&&b<10);
            long edges=Count(edge,(a,b,c)=>a>200);
            File.WriteAllText(Path.Combine(result,"report.json"),JsonSerializer.Serialize(new {
                s.DisplayTime,s.Quality,s.LayerCount,s.EstimatedNearMm,SampleBytes=Bytes(s),OutputPixels=total,
                MissingPercent=100.0*missing/total,BothEyesPixels=both,DisagreementPixels=disagree,
                DisagreementPercentOfOverlap=both==0?(double?)null:100.0*disagree/both,DepthEdgePixels=edges,
                EdgeNeighborhoodPixels=boundary,MissingNearEdgePixels=boundaryMissing,
                EdgeNeighborhoodCoveragePercent=boundary==0?(double?)null:100.0*(boundary-boundaryMissing)/boundary,
                ForwardMissingPercent=100.0*Count(forwardMap,(a,b,c)=>a==0&&b==0)/total,
                ForwardBufferBytes=8*total,
                GpuDrawMedianMs=new {Forward=forwardTime,ForwardAutoHud=autoTime,Performance=times[0],Balanced=times[1],Quality=times[2]}
            },Json));
            return result;
        }
    }
}
