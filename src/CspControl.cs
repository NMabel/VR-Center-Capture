using System;
using System.IO.MemoryMappedFiles;

namespace VRMirrorTools
{
    // One aligned word: signature, heartbeat, then lighting/enable and two 7-bit values.
    internal sealed class CspControl : IDisposable
    {
        MemoryMappedFile map;
        MemoryMappedViewAccessor view;
        double next;
        // IDs shared with VmtCamera.lua. ID zero preserves the original 720p default.
        internal static readonly (int W, int H)[] Sizes = {
            (1280,720), (640,360), (854,480), (960,540), (1600,900), (1920,1080), (2560,1440)
        };
        uint heartbeat, previous;
        readonly string name;
        public CspControl(string name = @"Local\VMT_CSPControl_v1") => this.name = name;
        public string Error { get; private set; }

        internal static uint Payload(Settings s, bool compositorOnly = false)
        {
            if (compositorOnly || s.Source is not (CaptureSource.Auto or CaptureSource.AssettoCorsa)) return 0;
            return 0x4000u | (s.CspSceneLights ? 0x8000u : 0) |
                ((uint)Math.Clamp(s.CspFrameCap, 0, 120) << 7) |
                (s.CspCustomFov ? (uint)Math.Clamp(s.CspFov, 40, 120) : 0);
        }

        public void Update(double now, Settings settings, bool compositorOnly)
        {
            uint payload = Payload(settings, compositorOnly);
            if (payload != 0) payload |= (uint)settings.CspResolution << 21;
            if (now < next && payload == previous) return;
            previous = payload;
            next = now + 0.25;
            try
            {
                map ??= MemoryMappedFile.CreateOrOpen(name, 4);
                view ??= map.CreateViewAccessor(0, 4);
                view.Write(0, 0x56000000u | ((++heartbeat & 31u) << 16) | payload);
                Error = null;
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                next = now + 2;
            }
        }

        public void Dispose()
        {
            view?.Write(0, 0u);
            view?.Dispose();
            map?.Dispose();
        }
    }
}
