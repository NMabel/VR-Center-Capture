using System;
using System.IO.MemoryMappedFiles;

namespace VRMirrorTools
{
    internal sealed class LegacyDemand : IDisposable
    {
        MemoryMappedFile map;
        MemoryMappedViewAccessor view;
        int last;
        long next;
        public void Update(bool raw,bool game)
        {
            int mask=(raw?1:0)|(game?2:0);
            long now=Environment.TickCount64;
            if(mask==last && (mask==0 || now<next))return;
            last=mask;
            next=now+250;
            try
            {
                map ??= MemoryMappedFile.CreateOrOpen(@"Local\VMT_Demand_v1",8);
                view ??= map.CreateViewAccessor(0,8);
                view.Write(0,raw ? (int)now:0);
                view.Write(4,game ? (int)now:0);
            }
            catch(Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        }
        public void Dispose()
        {
            Update(false,false);
            view?.Dispose();
            map?.Dispose();
        }
    }
}
