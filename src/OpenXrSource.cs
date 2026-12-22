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
        const string Name = @"Local\VMT_OpenXR_D3D11_v2";
        const int Size = 368;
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
            public override string ToString()
            {
                string z = DepthSamples == 0 ? "no usable depth" :
                    $"{DepthWidth}×{DepthHeight} {Depth} ×{DepthSamples} · {(Near > Far ? "reversed" : "forward")} Z ({Near:G4} → {Far:G4} m)";
                return $"{Width}×{Height} {Color} ×{Samples}\nDepth  {z}";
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
        }
        MemoryMappedFile map;
        MemoryMappedViewAccessor channel;
        Texture2D atlas, left, right;
        ShaderResourceView srvL, srvR;
        KeyedMutex key;
        Header last;
        int sequence;
        uint gamePid;
        string game;
        public string Diagnostics()
        {
            if (last.Handle == 0 || Environment.TickCount64-last.Ticks>1000)
                return "No live D3D11 projection received.";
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
            return $"{game} (PID {gamePid}) · {runtime}\nLayer connected · D3D11 · IPD {ipd:F1} mm\n"+
                $"Left    {last.LeftInfo}\nRight  {last.RightInfo}\n"+
                $"Display time {last.DisplayTime} ns · Frame age {Environment.TickCount64-last.Ticks} ms";
        }
        int? startingSequence;
        public string Status { get; private set; } = "Waiting for an OpenXR game";
        public int Adapter { get; private set; } = -1;
        public bool HasDepth => last.Depth == 1;
        public static bool LayoutOk => Marshal.SizeOf<Header>() == Size-8 && Marshal.OffsetOf<Header>("Left").ToInt32()==64;

        internal static HmdFrame PoseFrame(Eye l, Eye r, long time)
        {
            var head = new Pose { Q = Quaternion.Normalize(Quaternion.Slerp(l.Orientation,r.Orientation,0.5f)),
                P = (l.Position+r.Position)*0.5f };
            Pose Local(Eye eye) => Pose.Mul(head.Inverse(), new Pose { Q=eye.Orientation, P=eye.Position });
            return new HmdFrame { Head=head, EyeToHeadL=Local(l), EyeToHeadR=Local(r),
                IntrL=l.Intrinsics, IntrR=r.Intrinsics, RenderTime=time*1e-9 };
        }

        public void Request()
        {
            map ??= MemoryMappedFile.CreateOrOpen(Name,Size);
            bool opened = channel == null;
            channel ??= map.CreateViewAccessor(0,Size);
            if (channel.ReadInt32(0) == 0 && (channel.ReadInt32(4)&1)!=0)
                channel.Write(4,0);
            if (opened) startingSequence = channel.ReadInt32(4);
            channel.Write(0,Environment.TickCount);
        }

        void Open(Device device, Header h)
        {
            Release();
            atlas = device.OpenSharedResource<Texture2D>(new IntPtr(h.Handle));
            var d = atlas.Description;
            if (d.Width != 2*h.Width || d.Height != h.Height || d.ArraySize!=1 ||
                d.Format!=Format.R16G16B16A16_Float || d.SampleDescription.Count!=1 || d.MipLevels!=1)
                throw new InvalidOperationException("Unexpected OpenXR texture");
            key = atlas.QueryInterface<KeyedMutex>();
            d.Width=h.Width;
            d.BindFlags=BindFlags.ShaderResource;
            d.OptionFlags=ResourceOptionFlags.None;
            left=new Texture2D(device,d);
            right=new Texture2D(device,d);
            srvL=new ShaderResourceView(device,left);
            srvR=new ShaderResourceView(device,right);
        }

        public bool Read(Device device, DrawParams dp, bool centered, out HmdFrame frame)
        {
            frame=default;
            Adapter=-1;
            try
            {
                Request();
                int seq=channel.ReadInt32(4);
                Thread.MemoryBarrier();
                channel.Read(8,out Header h);
                Thread.MemoryBarrier();
                if ((seq&1)!=0 || channel.ReadInt32(4)!=seq) return Previous(dp,centered,out frame);
                // Require a new publication after a source switch or desktop restart.
                if (startingSequence == seq) return false;
                startingSequence = null;
                if (h.Magic!=0x31525856 || h.Width is < 1 or > 8192 || h.Height is < 1 or > 8192 ||
                    h.Handle==0 || h.Depth>1 || !h.Left.Valid || !h.Right.Valid ||
                    Environment.TickCount64-h.Ticks is < 0 or > 1000)
                {
                    Status="Waiting for D3D11 stereo · launch the game with Start OpenXR";
                    Release();
                    return false;
                }
                if (atlas==null || last.Generation!=h.Generation || last.Pid!=h.Pid || last.Handle!=h.Handle)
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
                    if (key.Acquire(0,0).Code!=0) return Previous(dp,centered,out frame);
                    try
                    {
                        // A producer can publish between the metadata read and GPU acquisition.
                        if (channel.ReadInt32(4)!=seq) return Previous(dp,centered,out frame);
                        var ctx=device.ImmediateContext;
                        ctx.CopySubresourceRegion(atlas,0,new ResourceRegion(0,0,0,h.Width,h.Height,1),left,0);
                        ctx.CopySubresourceRegion(atlas,0,new ResourceRegion(h.Width,0,0,2*h.Width,h.Height,1),right,0);
                        ctx.Flush();
                        last=h; sequence=seq;
                    }
                    finally { key.Release(0); }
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

        bool Previous(DrawParams dp,bool centered,out HmdFrame frame)
        {
            frame=default;
            if (last.Handle==0 || Environment.TickCount64-last.Ticks>1000)
            {
                Status="Waiting for a fresh OpenXR frame";
                return false;
            }
            bool require=centered && (dp.S?.RequireXrDepth==true || dp.S?.XrView is XrPreview.Depth or XrPreview.Wireframe);
            bool force=centered && !require && dp.S?.ForceXrFallback==true;
            if (require && !HasDepth)
            {
                Status="OpenXR · Depth required · missing stereo depth · OUTPUT black";
                return false;
            }
            frame=PoseFrame(last.Left,last.Right,last.DisplayTime);
            dp.SrcWidth=last.Width; dp.SrcHeight=last.Height;
            dp.SrvL=srvL; dp.SrvR=srvR; dp.HaveL=dp.HaveR=true;
            dp.SrcSrgb=true; // packed linear RGB requires display encoding
            if (centered && HasDepth && !force)
            {
                dp.GameWarp=dp.OpenXrDepth=true;
                dp.DebugDepth=dp.S?.XrView==XrPreview.Depth;
                dp.XrWireframe=dp.S?.XrView==XrPreview.Wireframe;
                dp.DepthL=srvL; dp.DepthR=srvR;
            }
            string mode=!centered ? "Eye projection" : force ? "Forced fallback · focus plane" :
                dp.DebugDepth ? "Stereo depth · depth map" : dp.XrWireframe ? "Stereo depth · wireframe" : HasDepth ? "Centered · stereo depth" : "No depth · focus-plane approximation";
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
        public void Dispose()
        {
            Release();
            startingSequence = null;
            Status = "Waiting for an OpenXR game";
            channel?.Write(0,0);
            channel?.Dispose(); channel=null;
            map?.Dispose(); map=null;
        }
    }
}
