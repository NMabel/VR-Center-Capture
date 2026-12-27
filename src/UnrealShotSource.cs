using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text.RegularExpressions;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;

namespace VRMirrorTools
{
    internal sealed class UnrealShotSource : IDisposable
    {
        ShaderResourceView view;
        string last;
        long next;
        IntPtr device;
        internal string Status {get;private set;}="Waiting for Ctrl+Shift+F8 in game";
        internal static string Latest()
        {
            string folder=Path.GetTempPath();
            using var reader=new StreamReader(Path.Combine(folder,"VMT-Unreal-last.txt"));
            char[] buf=new char[96];
            string name=new string(buf,0,reader.ReadBlock(buf,0,buf.Length)).Trim();
            if(!Regex.IsMatch(name,@"\AVMT-Probe-[0-9]{1,16}-(view|yaw|hud)\.png\z"))return null;
            return Path.Combine(folder,name);
        }

        System.IO.MemoryMappedFiles.MemoryMappedViewAccessor channel;
        System.IO.MemoryMappedFiles.MemoryMappedFile mapping;
        int sequence;
        long tryAgain;
        bool TryShared(Device dev)
        {
            if(Environment.TickCount64<tryAgain)return false;
            try {
                if(channel==null) {
                    mapping=System.IO.MemoryMappedFiles.MemoryMappedFile.CreateOrOpen(@"Local\VMT_UnrealSnapshot_v1",32);
                    channel=mapping.CreateViewAccessor(0,32);
                    channel.Write(0,0x31554D56);
                }
                long now=Environment.TickCount64;
                channel.Write(24,now);
                int id=channel.ReadInt32(4);
                if(id==sequence || (id&1)!=0 || id==0)return false;
                long handle=channel.ReadInt64(8);
                long age=now-channel.ReadInt64(16);
                if(handle==0 || age<0 || age>1500)return false;
                using var tex=dev.OpenSharedResource<Texture2D>(new IntPtr(handle));
                var d=tex.Description;
                if(d.Width!=640 || d.Height!=360 || d.Format!=Format.B8G8R8A8_UNorm ||
                   d.MipLevels!=1 || d.ArraySize!=1 || d.SampleDescription.Count!=1)return false;
                using var key=tex.QueryInterface<KeyedMutex>();
                d.OptionFlags=ResourceOptionFlags.None;
                d.BindFlags=BindFlags.ShaderResource;
                using var copy=new Texture2D(dev,d);
                if(key.Acquire(0,0).Code!=0)return false;
                try {
                    if(channel.ReadInt32(4)!=id)return false;
                    dev.ImmediateContext.CopyResource(tex,copy);
                } finally { key.Release(0); }
                var nextView=new ShaderResourceView(dev,copy);
                view?.Dispose();view=nextView;
                sequence=id;
                Status="GPU snapshot · 640 × 360";
                return true;
            } catch(Exception e) when(e is SharpDXException or IOException or UnauthorizedAccessException or ArgumentException) {
                tryAgain=Environment.TickCount64+1500;
                return false;
            }
        }

        internal bool Poll(Device dev,DrawParams dp)
        {
            if(device!=dev.NativePointer){Dispose();device=dev.NativePointer;}
            if(Environment.TickCount64>=next){
                next=Environment.TickCount64+350;
                try {
                    var path=Latest();
                    if(path!=null && path!=last) {
                        using var bmp=new Bitmap(path);
                        if(bmp.Width!=640 || bmp.Height!=360)throw new InvalidDataException();
                        var data=bmp.LockBits(new System.Drawing.Rectangle(0,0,640,360),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
                        try {
                            using var tex=new Texture2D(dev,new Texture2DDescription {
                                Width=640,Height=360,MipLevels=1,ArraySize=1,Format=Format.B8G8R8A8_UNorm,
                                SampleDescription=new SampleDescription(1,0),Usage=ResourceUsage.Immutable,
                                BindFlags=BindFlags.ShaderResource
                            },new DataRectangle(data.Scan0,data.Stride));
                            var nextView=new ShaderResourceView(dev,tex);
                            view?.Dispose();view=nextView;last=path;
                            Status="Still · "+Path.GetFileName(path);
                        } finally {bmp.UnlockBits(data);}
                    }
                } catch(FileNotFoundException) { }
                catch(Exception) {Status="Cannot open new shot · retrying";}
            }
            TryShared(dev);
            dp.Window=view;
            dp.WindowWidth=640;dp.WindowHeight=360;
            return view!=null;
        }
        public void Dispose(){
            channel?.Dispose();channel=null;mapping?.Dispose();mapping=null;sequence=0;
            view?.Dispose();view=null;last=null;next=0;Status="Waiting for Ctrl+Shift+F8 in game";}
    }
}
