#:property AllowUnsafeBlocks=true
using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

public static class Program
{
    private static readonly ManualResetEventSlim s_aEntered = new(false);
    private static readonly ManualResetEventSlim s_bEntered = new(false);
    private static int s_seenBFromA = -1;
    private static int s_seenAFromB = -1;

    private static class CycleA
    {
        public static readonly int Value;
        static CycleA()
        {
            s_aEntered.Set();
            if (!s_bEntered.Wait(5000)) throw new TimeoutException("CycleA waited too long for CycleB");
            s_seenBFromA = Volatile.Read(ref CycleB.Value);
            Value = 10;
        }
    }

    private static class CycleB
    {
        public static int Value;
        static CycleB()
        {
            s_bEntered.Set();
            if (!s_aEntered.Wait(5000)) throw new TimeoutException("CycleB waited too long for CycleA");
            s_seenAFromB = CycleA.Value;
            Value = 20;
        }
    }

    private struct LargePayload
    {
        public object A, B, C, D, E, F, G, H;
    }

    private static unsafe int TouchStackRange(object o)
    {
        LargePayload p = default;
        p.A = o;
        p.H = o;
        LargePayload* pp = &p;
        LargePayload copy = *pp;
        return copy.A == copy.H ? 1 : 0;
    }

    public static void Main()
    {
        // 1. Cross-thread .cctor cycle (F-13)
        int gotA = 0, gotB = 0;
        var t1 = new Thread(() => { gotA = CycleA.Value; });
        var t2 = new Thread(() => { gotB = Volatile.Read(ref CycleB.Value); });
        t1.Start();
        t2.Start();
        if (!t1.Join(10000) || !t2.Join(10000))
            throw new TimeoutException(".cctor cycle deadlocked");
        bool cycleValid = (s_seenBFromA == 0 && s_seenAFromB == 10) || (s_seenBFromA == 20 && s_seenAFromB == 0);
        Console.WriteLine($"cctor_cycle: valid={cycleValid} finalA={gotA} finalB={gotB}");

        // 2. Late GC.GetAllocatedBytesForCurrentThread() activation (F-06)
        var warm = new byte[64];
        for (int i = 0; i < 64; i++) warm[i] = (byte)i;
        GC.KeepAlive(warm);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var keep = new object[256];
        for (int i = 0; i < keep.Length; i++) keep[i] = new byte[1024];
        long after = GC.GetAllocatedBytesForCurrentThread();
        GC.KeepAlive(keep);
        Console.WriteLine($"late_alloc_ok={after - before >= 256 * 1024}");

        // 3. ICU collation & numeric patterns under concurrency (F5 / F6)
        string[] results = new string[2];
        var ja = CultureInfo.GetCultureInfo("ja-JP");
        var de = CultureInfo.GetCultureInfo("de-DE");
        var c1 = new Thread(() =>
        {
            int cmp1 = ja.CompareInfo.Compare("\u3042", "\u30A2", CompareOptions.IgnoreKanaType);
            int cmp2 = ja.CompareInfo.Compare("A", "\uFF21", CompareOptions.IgnoreWidth);
            int idx = ja.CompareInfo.IndexOf("abc\u30A2xyz", "\u3042", CompareOptions.IgnoreKanaType);
            results[0] = $"{cmp1},{cmp2},{idx},{ja.NumberFormat.CurrencyNegativePattern}";
        });
        var c2 = new Thread(() =>
        {
            int cmp = de.CompareInfo.Compare("strasse", "stra\u00DFe", CompareOptions.IgnoreCase);
            int idx = de.CompareInfo.IndexOf("abc\u00DFdef", "ss", CompareOptions.None);
            results[1] = $"{cmp},{idx},{de.NumberFormat.NumberNegativePattern},{de.NumberFormat.PercentPositivePattern}";
        });
        c1.Start();
        c2.Start();
        c1.Join();
        c2.Join();
        Console.WriteLine($"icu: {results[0]} | {results[1]}");

        // 4. Stack range copy + exited thread + GC cycle (F-04 / F-18)
        int rangeOk = 0;
        var rt = new Thread(() =>
        {
            object marker = new object();
            rangeOk = TouchStackRange(marker);
            GC.KeepAlive(marker);
        });
        rt.Start();
        rt.Join();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine($"range_ok={rangeOk}");

        // 5. Valid PosixSignalRegistration lifecycle (RB-11 / F-34)
        if (!OperatingSystem.IsWindows())
        {
            using var reg = PosixSignalRegistration.Create(PosixSignal.SIGWINCH, _ => { });
            Console.WriteLine($"signal_reg_ok={reg != null}");
        }
        else
        {
            Console.WriteLine("signal_reg_ok=True");
        }
    }
}
