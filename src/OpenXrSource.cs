using System;
using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;

namespace VRMirrorTools
{
    internal sealed class OpenXrSource : IDisposable
    {
        readonly string Name;
        internal OpenXrSource(int testId=0) => Name=@"Local\VMT_OpenXR_D3D11_v5"+(testId>0?"_"+testId:"");
        const int Size = 1432;
        int ticket, options, request, previousBudget;
        long sampleTime;
        int unique, published;
        double uniqueHz, captureHz, readMs;
        public long Revision { get; private set; }
        public bool Changed { get; private set; }
        public bool Blocked { get; private set; }
        public int Sequence => channel?.ReadInt32(4) ?? 0;
        public int Skipped => channel?.ReadInt32(492) ?? 0;
        public string Performance()
        {
            if(channel==null)return "";
            long now=Environment.TickCount64;
            if(now-sampleTime>=1000) {
                int n=channel.ReadInt32(516);
                captureHz=(n-published)*1000.0/(now-sampleTime);
                uniqueHz=unique*1000.0/(now-sampleTime);
                unique=0; published=n; sampleTime=now;
            }
            int free=channel.ReadInt32(500);
            double interval=channel.ReadInt32(512)/1000.0;
            string Gpu(int offset) => channel.ReadInt32(offset) is int us && us>0 ? $"{(us-1)/1000.0:F3} ms" : "pending";
            string gpu=(options&16384)==0 ? "" : $"GPU sample · First copy {Gpu(520)} · Pack {Gpu(524)}\n";
            return gpu+$"Capture {captureHz:F1}/s · Unique {uniqueHz:F1}/s · Skipped {Skipped}\n"+
                $"App frame interval {interval:F1} ms · {(interval>0 ? 1000/interval : 0):F1} Hz (last)\n"+
                $"CPU submit · Copy {channel.ReadInt32(504)/1000.0:F2} ms · Pack {channel.ReadInt32(508)/1000.0:F2} ms · Read {readMs:F2} ms\n"+
                $"Estimated textures {channel.ReadInt32(496)} MiB · DXGI budget free {(free>0 ? free+" MiB" : "unknown")}";
        }
        enum Stage : uint { None, Created, Acquired, Waited, Snapshot, Texture, View, Copied,
            Released, Missing, Rectangle, Usage, Enumerate, AcquireError, WaitError, ReleaseError,
            Unsupported, Protected, Packing, Published, Ambiguous, NotReleased }
        static string Result(Stage stage,uint error) => (stage switch {
            Stage.Released => "acquired · SRV ready · copy queued · released",
            Stage.Snapshot => "incompatible image",
            Stage.Texture => "texture allocation failed",
            Stage.View => "shader view failed",
            Stage.Rectangle => "invalid subimage",
            Stage.Usage => "transfer usage rejected",
            Stage.Enumerate => "image enumeration failed",
            _ => stage.ToString()
        }) + (error==0 ? "" : $" (0x{error:X8}, {unchecked((int)error)})");
        [System.Runtime.CompilerServices.InlineArray(128)]
        struct RuntimeName { private byte first; }
        [StructLayout(LayoutKind.Sequential)]
        struct ViewInfo
        {
            public uint Width, Height;
            public Format Color;
            public uint Samples;
            public Format Depth;
            public uint DepthSamples, DepthWidth, DepthHeight;
            public float Near, Far;
            public uint Attached, Metadata;
            public Stage Step;
            public uint Error;
            public float Min, Max;
            public override string ToString()
            {
                string z = DepthSamples == 0 ? "no usable depth" :
                    $"{DepthWidth}×{DepthHeight} {Depth} ×{DepthSamples} · {(Near > Far ? "reversed" : "forward")} Z ({Near:G4} → {Far:G4} m)";
                string attachment=Attached==0 ? "detached" : Metadata==0 ? "invalid metadata" : "attached";
                if (DepthSamples==0 && Depth!=Format.Unknown) z+=$" · {DepthWidth}×{DepthHeight} {Depth}";
                if (DepthSamples!=0 && Metadata==0 && Near==0) z=$"{DepthWidth}×{DepthHeight} {Depth} · raw";
                return $"{Width}×{Height} {Color} ×{Samples}\nDepth  {z} · {attachment}\n"+
                    $"Range {Min:G4}–{Max:G4} · {Result(Step,Error)}";
            }
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Eye
        {
            public Quaternion Orientation;
            public Vector3 Position;
            public float Left, Right, Up, Down;
            public EyeIntrinsics Intrinsics => new EyeIntrinsics {
                Left = MathF.Tan(Left), Right = MathF.Tan(Right), Up = MathF.Tan(Up), Down = -MathF.Tan(Down)
            };
            public bool Valid => Orientation.LengthSquared() is > 0.9f and < 1.1f &&
                float.IsFinite(Position.LengthSquared()) && Left < Right && Down < Up &&
                Left > -1.571f && Right < 1.571f && Down > -1.571f && Up < 1.571f;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct Header
        {
            public uint Magic, Pid;
            public int Width, Height;
            public long Handle, Generation, Ticks, DisplayTime, Luid;
            public uint Depth, Reserved;
            public Eye Left, Right;
            public ViewInfo LeftInfo, RightInfo;
            public RuntimeName Runtime;
            public uint Extension, Layout, Chains, Matches, Request, Manual;
            public Stage Step;
            public uint Error;
        }
        MemoryMappedFile map;
        MemoryMappedViewAccessor channel;
        Texture2D atlas, left, right;
        ShaderResourceView srvL, srvR;
        KeyedMutex key;
        Header last;
        [StructLayout(LayoutKind.Sequential)]
        internal struct LayerRecord {
            public int Type;
            public uint Flags,Space,Views;
            public Pose Pose;
            public float Width,Height,Radius;
            public string Kind => Type switch {35=>"Projection",36=>"Quad",1000017000=>"Cylinder",_=>"Layer "+Type};
        }
        readonly LayerRecord[] layers=new LayerRecord[16];
        int layerCount,recorded;
        public LayerRecord[] Layers => layers[..recorded];
        public int LayerCount => layerCount;
        public long DisplayTime => last.DisplayTime;
        public uint EstimatedNearMm => last.Manual!=0 ? last.Request : 0;
        string LayerSummary() {
            var result="Composition layers "+layerCount;
            for(int i=0;i<recorded;i++)result+=" · "+layers[i].Kind;
            return result+(recorded<layerCount?" …":"");
        }
        int sequence;
        uint gamePid;
        string game;
        public string Diagnostics()
        {
            if (last.Handle == 0 || Environment.TickCount64-last.Ticks>1000)
                return LayerStatus();
            if (gamePid!=last.Pid)
            {
                gamePid=last.Pid;
                try { using var process=System.Diagnostics.Process.GetProcessById((int)gamePid); game=process.ProcessName; }
                catch { game="Unknown game"; }
            }
            ReadOnlySpan<byte> bytes=last.Runtime;
            int end=bytes.IndexOf((byte)0);
            string runtime=end<=0 ? "Unknown runtime" : System.Text.Encoding.UTF8.GetString(bytes[..end]);
            float ipd=Vector3.Distance(last.Left.Position,last.Right.Position)*1000;
            string layout=last.Layout switch { 1=>"separate", 2=>"array", _=>"shared subrects" };
            string mask=(last.Reserved&32768)==0 ? "off" : ((last.Reserved>>17)&3) switch {
                3=>"both eyes", 1=>"left only", 2=>"right only", _=>"unavailable" };
            return $"{game} (PID {gamePid}) · {runtime}\nLayer connected · D3D11 · IPD {ipd:F1} mm\n"+
                $"{LayerSummary()}\nStereo {layout} · Visibility mask {mask}\nDepth extension {(last.Extension!=0 ? "requested" : "not requested")}\n"+
                $"Depth chains {last.Chains} · Fresh matches {last.Matches}\n{Result(last.Step,last.Error)}\n"+
                $"Left    {last.LeftInfo}\nRight  {last.RightInfo}\n"+
                $"Display time {last.DisplayTime} ns · Frame age {Environment.TickCount64-last.Ticks} ms";
        }
        public int LaunchId => channel!=null && unchecked((uint)(Environment.TickCount-channel.ReadInt32(464)))<=15000 ?
            channel.ReadInt32(468) : 0;

        string LayerStatus()
        {
            if(channel==null || unchecked((uint)(Environment.TickCount-channel.ReadInt32(464)))>15000)
                return "No recent layer signal. Check Steam launch arguments and game API.";
            var state=channel.ReadInt32(456);
            string message=state switch {
                1=>"OpenXR instance initialized",
                2=>"Session without a compatible D3D11 device",
                3=>"D3D11 session initialized",
                4=>"Waiting for a supported stereo projection",
                5=>$"GPU packing failed (0x{channel.ReadInt32(460):X8})",
                6=>"Waiting for a new frame",
                10=>"Texture budget exceeded · reduce capture scale",
                11=>"Sustained stalls · capture stopped",
                12=>"GPU fence unavailable",
                13=>"Rejected inconsistent eye poses or subimages",
                15=>"Previous GPU work pending",
                14=>"Waiting for a stable stereo layout",
                7=>$"Stereo color unavailable (0x{channel.ReadInt32(460):X8})",
                8=>$"OpenXR instance failed ({channel.ReadInt32(460)})",
                9=>$"Session failed ({channel.ReadInt32(460)})",
                _=>"No layer signal"
            };
            return $"Layer PID {channel.ReadInt32(452)} · {message}";
        }
        int? startingSequence;
        public string Status { get; private set; } = "Waiting for an OpenXR game";
        public int Adapter { get; private set; } = -1;
        public bool HasDepth => last.Depth == 1;
        public static bool LayoutOk => Marshal.SizeOf<Header>() == 440 && Marshal.SizeOf<LayerRecord>()==56 && Marshal.OffsetOf<Header>("Left").ToInt32()==64;

        internal static HmdFrame PoseFrame(Eye l, Eye r, long time)
        {
            var head = new Pose { Q = Quaternion.Normalize(Quaternion.Slerp(l.Orientation,r.Orientation,0.5f)),
                P = (l.Position+r.Position)*0.5f };
            Pose Local(Eye eye) => Pose.Mul(head.Inverse(), new Pose { Q=eye.Orientation, P=eye.Position });
            return new HmdFrame { Head=head, EyeToHeadL=Local(l), EyeToHeadR=Local(r),
                IntrL=l.Intrinsics, IntrR=r.Intrinsics, RenderTime=time*1e-9 };
        }

        internal static int Options(Settings s,bool centered)
        {
            if(s==null) return 100;
            var view=centered?s.XrView:XrPreview.Color;
            bool color=view is XrPreview.LeftColor or XrPreview.RightColor;
            int eye=color ? (view==XrPreview.RightColor ? 1:0) : s.SourceEye;
            bool mono=!centered || color || (s.ForceXrFallback && !s.RequireXrDepth && view==XrPreview.Color);
            return (centered && !mono && s.XrVisibilityMask && view is not (XrPreview.LeftLinear or XrPreview.RightLinear or XrPreview.LeftRaw or XrPreview.RightRaw)?32768:0) | (s.ProfileXrGpu?16384:0) | Math.Clamp(s.CaptureScale,25,100) | (eye<<8) | (mono?512:0) |
                (s.ProtectHeadset?1024:0) | (s.PauseOnStalls?2048:0) | (s.SkipBusy?4096:0) |
                (view is XrPreview.LeftLinear or XrPreview.RightLinear ? 8192:0);
        }
        public void Request(Settings s,bool centered)
        {
            map ??= MemoryMappedFile.CreateOrOpen(Name,Size);
            bool opened = channel == null;
            channel ??= map.CreateViewAccessor(0,Size);
            if(opened) {
                if(channel.ReadInt32(0)==0 && (Sequence&1)!=0) channel.Write(4,0);
                startingSequence=Sequence;
                if(channel.ReadInt32(0)==0) channel.Write(456,0);
                ticket=Environment.TickCount;
                sampleTime=Environment.TickCount64;
                published=channel.ReadInt32(516);
            }
            int mode=RequestMode(s,centered), opt=Options(s,centered);
            int budget=s?.CaptureBudgetMiB??0;
            channel.Write(480,Math.Min(s?.CaptureFps??30,s?.OutputFpsCap??60));
            if(opened || opt!=options || mode!=request || budget!=previousBudget ||
                (channel.ReadInt32(488)==ticket && sequence==Sequence)) {
                request=mode; options=opt; previousBudget=budget;
                channel.Write(448,mode);
                channel.Write(476,opt);
                channel.Write(484,budget);
                if (++ticket==0) ++ticket;
                Thread.MemoryBarrier();
                channel.Write(472,ticket);
            }
            channel.Write(0,Environment.TickCount);
        }

        void Open(Device device, Header h)
        {
            Release();
            atlas = device.OpenSharedResource<Texture2D>(new IntPtr(h.Handle));
            var d = atlas.Description;
            bool mono=(h.Reserved&65536)!=0;
            if (d.Width != (mono?1:2)*h.Width || d.Height != h.Height || d.ArraySize!=1 ||
                d.Format!=(mono?Format.R8G8B8A8_UNorm:Format.R16G16B16A16_Float) || d.SampleDescription.Count!=1 || d.MipLevels!=1)
                throw new InvalidOperationException("Unexpected OpenXR texture");
            key = atlas.QueryInterface<KeyedMutex>();
            d.Width=h.Width;
            d.BindFlags=BindFlags.ShaderResource;
            d.OptionFlags=ResourceOptionFlags.None;
            if(!mono || (h.Reserved&256)==0) {
                left=new Texture2D(device,d);
                srvL=new ShaderResourceView(device,left);
            }
            if(!mono || (h.Reserved&256)!=0) {
                right=new Texture2D(device,d);
                srvR=new ShaderResourceView(device,right);
            }
        }

        public bool Read(Device device, DrawParams dp, bool centered, out HmdFrame frame)
        {
            frame=default;
            Adapter=-1;
            try
            {
                Changed=false;
                if(Blocked || dp.S?.CapturePaused==true) return false;
                Request(dp.S,centered);
                if(channel.ReadInt32(456) is 10 or 11 or 12) {
                    Block("OpenXR · "+LayerStatus()+" · Reconnect to retry");
                    return false;
                }
                int seq=channel.ReadInt32(4);
                Thread.MemoryBarrier();
                channel.Read(8,out Header h);
                Thread.MemoryBarrier();
                if ((seq&1)!=0 || channel.ReadInt32(4)!=seq) return Previous(dp,centered,out frame);
                // Require a new publication after a source switch or desktop restart.
                if (startingSequence == seq) {Status=LayerStatus(); return false;}
                startingSequence = null;
                if (h.Magic!=0x31525856 || h.Width is < 1 or > 8192 || h.Height is < 1 or > 8192 ||
                    h.Handle==0 || h.Depth>1 || !h.Left.Valid || !h.Right.Valid ||
                    Environment.TickCount64-h.Ticks is < 0 or > 1000)
                {
                    sequence=seq; // discard stale publication so the next ticket can be issued
                    Status="Waiting for D3D11 stereo · launch the game with Start OpenXR";
                    Release();
                    return false;
                }
                if (atlas==null || last.Generation!=h.Generation || last.Pid!=h.Pid || last.Handle!=h.Handle ||
                    ((h.Reserved&65536)!=0 && ((last.Reserved^h.Reserved)&256)!=0))
                {
                    using var dx=device.QueryInterface<SharpDX.DXGI.Device>();
                    using var adapter=dx.Adapter;
                    if (adapter.Description.Luid!=h.Luid)
                    {
                        using var factory=new Factory1();
                        for (int i=0;i<factory.GetAdapterCount1();i++)
                        {
                            using var candidate=factory.GetAdapter1(i);
                            if (candidate.Description1.Luid==h.Luid) { Adapter=i; break; }
                        }
                        Status="OpenXR requires the game's GPU";
                        Release();
                        return false;
                    }
                    Open(device,h);
                }
                if (seq!=sequence || last.Handle==0)
                {
                    long start=System.Diagnostics.Stopwatch.GetTimestamp();
                    if (key.Acquire(0,0).Code!=0) return Previous(dp,centered,out frame);
                    try
                    {
                        // A producer can publish between the metadata read and GPU acquisition.
                        if (channel.ReadInt32(4)!=seq) return Previous(dp,centered,out frame);
                        var ctx=device.ImmediateContext;
                        if(left!=null) ctx.CopySubresourceRegion(atlas,0,new ResourceRegion(0,0,0,h.Width,h.Height,1),left,0);
                        if(right!=null) {
                            int x=left==null ? 0:h.Width;
                            ctx.CopySubresourceRegion(atlas,0,new ResourceRegion(x,0,0,x+h.Width,h.Height,1),right,0);
                        }
                        layerCount=channel.ReadInt32(528);
                        recorded=Math.Clamp(channel.ReadInt32(532),0,16);
                        channel.ReadArray(536,layers,0,recorded);
                        unique++; Revision++; Changed=true;
                        last=h; sequence=seq;
                    }
                    finally { key.Release(0); readMs=System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds; }
                }
                return Previous(dp,centered,out frame);
            }
            catch (Exception e)
            {
                Status="OpenXR capture unavailable · "+e.Message;
                Release();
                return false;
            }
        }

        internal static int RequestMode(Settings s,bool centered)
        {
            if (!centered || s==null) return 0;
            if (s.XrView is XrPreview.LeftRaw or XrPreview.RightRaw) return 1;
            return s.XrManualDepth && !s.RequireXrDepth && !s.ForceXrFallback ? Math.Clamp(s.XrNearMm,2,1000) : 0;
        }

        bool Previous(DrawParams dp,bool centered,out HmdFrame frame)
        {
            frame=default;
            if (last.Handle==0 || Environment.TickCount64-last.Ticks>1000)
            {
                Status="Waiting for a fresh OpenXR frame";
                return false;
            }
            var view=centered ? dp.S?.XrView ?? XrPreview.Color : XrPreview.Color;
            if (last.Request!=RequestMode(dp.S,centered) || (last.Reserved&65535)!=Options(dp.S,centered))
            {
                Status="OpenXR · Waiting for new depth mode";
                return false;
            }
            bool direct=view is >=XrPreview.LeftColor and <=XrPreview.RightLinear;
            bool right=view is XrPreview.RightColor or XrPreview.RightRaw or XrPreview.RightLinear;
            bool raw=view is XrPreview.LeftRaw or XrPreview.RightRaw;
            bool linear=view is XrPreview.LeftLinear or XrPreview.RightLinear;
            if ((raw || linear) && (right ? last.RightInfo : last.LeftInfo).DepthSamples==0)
            {
                Status=$"OpenXR · {view} unavailable · see Diagnostics";
                return false;
            }
            bool require=centered && !direct && (dp.S?.RequireXrDepth==true || view!=XrPreview.Color);
            bool force=centered && !require && dp.S?.ForceXrFallback==true;
            if (require && !HasDepth)
            {
                Status="OpenXR · Depth required · missing stereo depth · OUTPUT black";
                return false;
            }
            frame=PoseFrame(last.Left,last.Right,last.DisplayTime);
            dp.SrcWidth=last.Width; dp.SrcHeight=last.Height;
            dp.SrvL=srvL; dp.SrvR=srvR; dp.HaveL=srvL!=null; dp.HaveR=srvR!=null;
            dp.SrcSrgb=(last.Reserved&65536)==0;
            dp.XrRevision=Revision;
            if (direct)
            {
                dp.XrDirect=raw ? 2 : linear ? 3 : 1;
                dp.XrRight=right;
                Status=$"OpenXR · {view} · diagnostic only";
                return true;
            }
            if (centered && HasDepth && !force)
            {
                dp.GameWarp=dp.OpenXrDepth=true;
                dp.DebugDepth=dp.S?.XrView==XrPreview.Depth;
                dp.DebugWarpMask=view==XrPreview.Coverage;
                dp.XrWireframe=dp.S?.XrView==XrPreview.Wireframe;
                dp.DepthL=srvL; dp.DepthR=srvR;
            }
            string mode=!centered ? "Eye projection" : force ? "Forced fallback · focus plane" :
                dp.DebugDepth ? "Stereo depth · depth map" : dp.XrWireframe ? "Stereo depth · wireframe" : HasDepth ? "Centered · stereo depth" : "No depth · focus-plane approximation";
            if (dp.DebugWarpMask) mode="Stereo coverage";
            if (dp.GameWarp && last.Manual!=0) mode=$"Estimated reversed Z · {last.Request} mm · {view}";
            Status=$"OpenXR · {mode} · {last.Width} × {last.Height}";
            return true;
        }

        void Release()
        {
            srvL?.Dispose(); srvR?.Dispose(); key?.Dispose();
            left?.Dispose(); right?.Dispose(); atlas?.Dispose();
            srvL=srvR=null; key=null; left=right=atlas=null;
            last=default;
        }
        public void Block(string reason)
        {
            channel?.Write(0,0);
            Release();
            Blocked=true;
            Status=reason;
        }
        public void Dispose()
        {
            Blocked=false; unique=0; uniqueHz=captureHz=0;
            Release();
            startingSequence = null;
            Status = "Waiting for an OpenXR game";
            channel?.Write(0,0);
            channel?.Dispose(); channel=null;
            map?.Dispose(); map=null;
        }
    }
}
