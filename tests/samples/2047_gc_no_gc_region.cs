using System;
using System.Runtime;

class Program
{
    static void Show(string label, Action action)
    {
        try { action(); Console.WriteLine(label + ": OK"); }
        catch (Exception ex) { Console.WriteLine(label + ": " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void Main()
    {
        Console.WriteLine("initial=" + GCSettings.LatencyMode);
        Show("end-before-start", () => GC.EndNoGCRegion());
        Show("zero-size", () => GC.TryStartNoGCRegion(0));
        Show("neg-size", () => GC.TryStartNoGCRegion(-1));
        Show("neg-loh", () => GC.TryStartNoGCRegion(1024, -1));
        Show("loh-gt-total", () => GC.TryStartNoGCRegion(1024, 2048));

        bool started = GC.TryStartNoGCRegion(16 * 1024 * 1024);
        Console.WriteLine("started1=" + started + " mode=" + GCSettings.LatencyMode);
        byte[] buf = new byte[4096];
        buf[0] = 7;
        Console.WriteLine("alloc-in-region=" + buf[0]);
        Show("end1", () => GC.EndNoGCRegion());
        Console.WriteLine("after-end1=" + GCSettings.LatencyMode);

        started = GC.TryStartNoGCRegion(16 * 1024 * 1024);
        Console.WriteLine("started2=" + started + " mode=" + GCSettings.LatencyMode);
        Show("double-start", () => GC.TryStartNoGCRegion(1024));
        Console.WriteLine("after-double-start=" + GCSettings.LatencyMode);
        Show("end2", () => GC.EndNoGCRegion());

        started = GC.TryStartNoGCRegion(16 * 1024 * 1024, true);
        Console.WriteLine("started3=" + started + " mode=" + GCSettings.LatencyMode);
        GC.Collect();
        Console.WriteLine("after-collect=" + GCSettings.LatencyMode);
        Show("end-after-collect", () => GC.EndNoGCRegion());

        started = GC.TryStartNoGCRegion(16 * 1024 * 1024);
        Console.WriteLine("started4=" + started);
        Show("set-mode-during", () => GCSettings.LatencyMode = GCLatencyMode.LowLatency);
        Console.WriteLine("mode-after-set=" + GCSettings.LatencyMode);
        Show("end4", () => GC.EndNoGCRegion());
        Console.WriteLine("mode-after-end4=" + GCSettings.LatencyMode);

        Console.WriteLine("huge=" + GC.TryStartNoGCRegion(long.MaxValue) + " mode=" + GCSettings.LatencyMode);
        Console.WriteLine("huge-nofull=" + GC.TryStartNoGCRegion(long.MaxValue, true) + " mode=" + GCSettings.LatencyMode);
    }
}
