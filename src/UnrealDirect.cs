using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;

namespace VRMirrorTools
{
    // Keep the last local frame visible during a surface change. Never wait for the game.
    internal sealed class UnrealDirect : IDisposable
    {
        readonly MemoryMappedFile mapping;
        readonly MemoryMappedViewAccessor header;
        readonly WindowTarget game;
        Texture2D shared, local;
        KeyedMutex mutex;
        ShaderResourceView view;
        long lastUpdate, handle;
        int sequence;
        internal int Published => (int)((uint)sequence >> 1);

        int width,height,requestedWidth,requestedHeight;
        public UnrealDirect(WindowTarget target)
        {
            game=target;
            game.Check();
            mapping=MemoryMappedFile.CreateNew(@"Local\VMT_UnrealLive_v3_"+target.ProcessId,40);
            header=mapping.CreateViewAccessor(0,40);
            header.Write(0,0x31554D56);
            header.Write(24,Environment.TickCount64);
        }

        internal void RequestSize(int w,int h)
        {
            requestedWidth=w;
            requestedHeight=h;
            header.Write(32,((long)h<<32)|(uint)w);
        }

        internal bool Poll(Device device,DrawParams dp,bool ready)
        {
            game.Check();
            long now=Environment.TickCount64;
            header.Write(24,now);
            if(!ready)return false;
            if(lastUpdate==0)lastUpdate=now;
            if(now-lastUpdate>1200)
                throw new IOException("Direct texture unavailable. Check probe and GPU, or use the desktop mirror.");
            int id=header.ReadInt32(4);
            if(id!=0 && id!=sequence && (id&1)==0 && now-header.ReadInt64(16)<700)
            {
                long incoming=header.ReadInt64(8);
                if(shared==null || handle!=incoming)
                {
                    var candidate=device.OpenSharedResource<Texture2D>(new IntPtr(incoming));
                    var d=candidate.Description;
                    if(d.Width!=requestedWidth || d.Height!=requestedHeight || d.Format!=Format.B8G8R8A8_UNorm ||
                        d.ArraySize!=1 || d.SampleDescription.Count!=1 || d.MipLevels!=1)
                    {
                        candidate.Dispose();
                        return Display(dp);
                    }
                    mutex?.Dispose();
                    shared?.Dispose();
                    shared=candidate;
                    mutex=shared.QueryInterface<KeyedMutex>();
                    handle=incoming;
                }
                if(mutex.Acquire(0,0).Code==0)
                {
                    try
                    {
                        if(header.ReadInt32(4)==id)
                        {
                            var d=shared.Description;
                            if(width!=d.Width || height!=d.Height)
                            {
                                view?.Dispose();
                                local?.Dispose();
                                d.OptionFlags=ResourceOptionFlags.None;
                                d.BindFlags=BindFlags.ShaderResource;
                                local=new Texture2D(device,d);
                                view=new ShaderResourceView(device,local);
                                width=d.Width;
                                height=d.Height;
                            }
                            device.ImmediateContext.CopyResource(shared,local);
                            sequence=id;
                            lastUpdate=now;
                        }
                    }
                    finally { mutex.Release(0); }
                }
            }
            return Display(dp);
        }

        bool Display(DrawParams dp)
        {
            if(sequence==0)return false;
            dp.Window=view;
            dp.WindowWidth=width;
            dp.WindowHeight=height;
            return true;
        }

        public void Dispose()
        {
            header.Write(24,0L);
            header.Dispose();
            mapping.Dispose();
            view?.Dispose();
            local?.Dispose();
            mutex?.Dispose();
            shared?.Dispose();
        }
    }
}
