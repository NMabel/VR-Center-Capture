using System;
using SharpDX.Direct3D11;

namespace VRMirrorTools
{
    // Sample infrequently and never flush or block the render thread for statistics.
    internal sealed class GpuTimer : IDisposable
    {
        Query period, start, end;
        bool pending, measuring, unavailable;
        long next;
        public double Milliseconds { get; private set; }

        public void Begin(Device device, DeviceContext ctx)
        {
            if (unavailable) return;
            try
            {
                const AsynchronousFlags flags = AsynchronousFlags.DoNotFlush;
                if (pending)
                {
                    if (!ctx.GetData(period, flags, out QueryDataTimestampDisjoint info) ||
                        !ctx.GetData(start, flags, out long a) || !ctx.GetData(end, flags, out long b)) return;
                    pending = false;
                    Milliseconds = !info.Disjoint && info.Frequency > 0 && b > a ? (b - a) * 1000.0 / info.Frequency : 0;
                }
                if (Environment.TickCount64 < next) return;
                next = Environment.TickCount64 + 250;
                period ??= new Query(device, new QueryDescription { Type = QueryType.TimestampDisjoint });
                start ??= new Query(device, new QueryDescription { Type = QueryType.Timestamp });
                end ??= new Query(device, new QueryDescription { Type = QueryType.Timestamp });
                ctx.Begin(period);
                measuring = true;
                ctx.End(start);
            }
            catch (SharpDX.SharpDXException) { unavailable = true; Milliseconds = 0; }
        }

        public void End(DeviceContext ctx)
        {
            if (!measuring) return;
            measuring = false;
            try { ctx.End(end); ctx.End(period); pending = true; }
            catch (SharpDX.SharpDXException) { unavailable = true; Milliseconds = 0; }
        }

        internal void RequestSample() => next=0;
        internal double Collect(DeviceContext ctx) {
            if(!pending)return 0;
            ctx.Flush();
            long until=Environment.TickCount64+2000;
            do {
                if(ctx.GetData(period,AsynchronousFlags.DoNotFlush,out QueryDataTimestampDisjoint info) &&
                    ctx.GetData(start,AsynchronousFlags.DoNotFlush,out long a) &&
                    ctx.GetData(end,AsynchronousFlags.DoNotFlush,out long b)) {
                    pending=false;
                    return !info.Disjoint && info.Frequency>0 && b>a ? (b-a)*1000.0/info.Frequency : 0;
                }
                System.Threading.Thread.Sleep(1);
            } while(Environment.TickCount64<until);
            return 0;
        }
        public void Dispose() { end?.Dispose(); start?.Dispose(); period?.Dispose(); }
    }
}
