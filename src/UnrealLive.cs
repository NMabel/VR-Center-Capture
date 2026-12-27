using System;
using System.IO;
using System.Threading;

namespace VRMirrorTools
{
    internal sealed class UnrealLive : IDisposable
    {
        readonly string id;
        internal readonly UnrealDirect Direct;
        readonly string request=Path.Combine(Path.GetTempPath(),"VMT-Unreal-request.txt");
        readonly string status=Path.Combine(Path.GetTempPath(),"VMT-Unreal-status.txt");
        long lastPulse,lastChange;
        int frame, baselineFrame;
        long baselineTime;
        string rate="Measuring camera fps";
        public string Status="Connecting to Unreal…";
        int width,height;
        int pendingWidth,pendingHeight;
        long changedAt;
        internal int CameraWidth {get;private set;}
        internal int CameraHeight {get;private set;}
        readonly Settings settings;
        readonly WindowTarget game;
        readonly long started=Environment.TickCount64;
        bool signaled;
        static string Name(WindowTarget target)=>@"Local\VMT_UnrealConnect_v3_"+target.ProcessId;
        public static WindowTarget FindGame()
        {
            WindowTarget found=null;
            foreach(var target in WindowTarget.Enumerate())
            {
                if(!EventWaitHandle.TryOpenExisting(Name(target),out var signal))continue;
                signal.Dispose();
                if(found!=null && found.ProcessId!=target.ProcessId)
                    throw new IOException("Multiple compatible games found. Leave one open.");
                found=target;
            }
            return found ?? throw new IOException("No active probe. Install v0.6.9 and start the game.");
        }
        readonly bool hud;
        public int Cap => Math.Min(settings.CaptureFps,settings.OutputFpsCap);
        public UnrealLive(bool includeHud, Settings config, WindowTarget target, bool direct)
        {
            settings=config;
            game=target;
            id=(direct?"d0":"a")+Guid.NewGuid().ToString("N");
            if(direct) Direct=new UnrealDirect(game);
            hud=includeHud;
        }
        internal static (int w,int h) ScaledSize(int outputWidth,int outputHeight,int percent)
        {
            int w=Math.Max(1,(outputWidth*percent+50)/100);
            int h=Math.Max(1,(outputHeight*percent+50)/100);
            // Keep large supersampling requests inside the probe allocation guard.
            double limit=Math.Min(8192.0/Math.Max(w,h),Math.Sqrt(16777216.0/((long)w*h)));
            if(limit<1) return (Math.Max(1,(int)(w*limit)),Math.Max(1,(int)(h*limit)));
            return (w,h);
        }

        public bool Ready(int outputWidth,int outputHeight)
        {
            long now=Environment.TickCount64;
            var (w,h)=ScaledSize(outputWidth,outputHeight,settings.UnrealScale);
            if(w!=pendingWidth || h!=pendingHeight)
            {
                pendingWidth=w; pendingHeight=h; changedAt=now;
            }
            // Collapse intermediate slider and window drag events into one allocation.
            if(width==0 || (now-changedAt>=300 && (width!=w || height!=h)))
            {
                width=w; height=h;
                Direct?.RequestSize(w,h);
                lastPulse=0;
            }
            if(now-lastPulse<90)return frame>=2 && now-lastChange<700;
            lastPulse=now;
            if(frame==0 && now-started>5000)throw new IOException("No camera response. Check the probe and reconnect.");
            if(frame>0 && now-lastChange>800)throw new IOException("Unreal stream stopped. Click Connect to retry.");
            try { File.WriteAllText(request,$"{id} {now} {(hud?1:0)} {Cap} {width} {height} {settings.UnrealFov}"); }
            catch(IOException) { return frame>=2 && now-lastChange<700; }
            if(!signaled)
            {
                using var signal=EventWaitHandle.OpenExisting(Name(game));
                signal.Set();
                signaled=true;
            }
            if(!File.Exists(status))return false;
            try {
                using var reader=new StreamReader(status);
                var buf=new char[96];
                string line=new string(buf,0,reader.ReadBlock(buf,0,buf.Length));
                if(!line.StartsWith(id+" ",StringComparison.Ordinal))return false;
                if(line.EndsWith(" stopped",StringComparison.Ordinal))throw new InvalidOperationException("Unreal camera stopped.");
                var parts=line.Split(' ');
                if(parts.Length==5 && int.TryParse(parts[1],out int n) && n>frame &&
                   int.TryParse(parts[2],out int cw) && int.TryParse(parts[3],out int ch) && int.TryParse(parts[4],out int fov)){
                    CameraWidth=cw;
                    CameraHeight=ch;
                    if (frame==0 || now-baselineTime>=1500)
                    {
                        if (frame!=0)
                            rate=$"Camera {(n-baselineFrame)*1000.0/(now-baselineTime):0.0} fps";
                        baselineFrame=n;
                        baselineTime=now;
                    }
                    frame=n;lastChange=now;
                    Status=$"{(Direct!=null?"Direct GPU":"Mirror")} · {rate} · {Cap} fps cap · {cw}×{ch} · {fov}°";
                }
            } catch(IOException) { return frame>=2 && now-lastChange<700; }
            return frame>=2 && now-lastChange<700;
        }
        public void Dispose(){
            Direct?.Dispose();
            try {
                if(new FileInfo(request) is { Exists:true, Length: <= 100 } && File.ReadAllText(request).StartsWith(id+" ",StringComparison.Ordinal))
                    File.Delete(request);
            } catch(IOException){} catch(UnauthorizedAccessException){}
        }
    }
}
