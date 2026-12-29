#:property AllowUnsafeBlocks=true
using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

public static class Program
{
    private sealed class TrackedHandle : SafeHandle
    {
        public static int ReleasedCount;
        public TrackedHandle(IntPtr value, bool ownsHandle = true) : base(IntPtr.Zero, ownsHandle) => SetHandle(value);
        public override bool IsInvalid => handle == IntPtr.Zero;
        protected override bool ReleaseHandle()
        {
            Interlocked.Increment(ref ReleasedCount);
            return true;
        }
    }

    private class EventBase
    {
        public event EventHandler Ping { add { } remove { } }
    }

    private sealed class EventDerived : EventBase { }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DropHandles(int count, bool ownsHandle)
    {
        for (int i = 0; i < count; i++)
            _ = new TrackedHandle(new IntPtr(42), ownsHandle);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Exception MakeSetTraceEx() =>
        ExceptionDispatchInfo.SetCurrentStackTrace(new InvalidOperationException("edi"));

    public static void Main()
    {
        // 1. CB-01: MemoryExtensions.Split on last slot with RemoveEmptyEntries / TrimEntries
        Span<Range> dest = new Range[2];
        foreach (var s in new[] { "a,,b", "a,,b,c", "a, ,b,c", "a,,", ",a,b", "a,  ", ",,,", "a, b, c" })
        {
            foreach (var opt in new[]
            {
                StringSplitOptions.None,
                StringSplitOptions.RemoveEmptyEntries,
                StringSplitOptions.TrimEntries,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            })
            {
                int n = s.AsSpan().Split(dest, ',', opt);
                var parts = new string[n];
                for (int i = 0; i < n; i++) parts[i] = "'" + s[dest[i]] + "'";
                Console.WriteLine($"char \"{s}\" [{opt}] -> n={n} [{string.Join(", ", parts)}]");
            }
        }
        foreach (var s in new[] { "a,,,,b", "a,, ,b,,c", "a,,,,", ",,a,,b", "a,,  " })
        {
            foreach (var opt in new[]
            {
                StringSplitOptions.None,
                StringSplitOptions.RemoveEmptyEntries,
                StringSplitOptions.TrimEntries,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            })
            {
                int n = s.AsSpan().Split(dest, ",,".AsSpan(), opt);
                var parts = new string[n];
                for (int i = 0; i < n; i++) parts[i] = "'" + s[dest[i]] + "'";
                Console.WriteLine($"str \"{s}\" [{opt}] -> n={n} [{string.Join(", ", parts)}]");
            }
        }

        // 2. RA-05: TimeOnly.AddHours / AddMinutes on non-finite and huge values
        foreach (var baseT in new[] { TimeOnly.MinValue, new TimeOnly(1, 2, 3) })
        {
            foreach (var v in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, 1e20, -1e20, 25.5, -1.5, 1e8, -1e8 })
                Console.WriteLine($"{baseT:HH:mm:ss} +h({v})={baseT.AddHours(v):HH:mm:ss.fffffff}");
            foreach (var v in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, 1e20, -1e20, 1500.5, -90.5 })
                Console.WriteLine($"{baseT:HH:mm:ss} +m({v})={baseT.AddMinutes(v):HH:mm:ss.fffffff}");
        }

        // 3. RA-02: Array.Copy / ConstrainedCopy rank mismatch
        int[] a1Typed = new int[2];
        Array a1 = a1Typed;
        Array a2 = new int[1, 2];
        foreach (var (name, fn) in new (string, Action)[]
        {
            ("Copy(a1,a2)", () => Array.Copy(a1, a2, 1)),
            ("Copy(a1,0,a2,-1,1)", () => Array.Copy(a1, 0, a2, -1, 1)),
            ("ConstrainedCopy(a1Typed,0,a2,0,1)", () => Array.ConstrainedCopy(a1Typed, 0, a2, 0, 1)),
            ("ConstrainedCopy(a1Typed,0,a2,-1,1)", () => Array.ConstrainedCopy(a1Typed, 0, a2, -1, 1)),
        })
        {
            try { fn(); Console.WriteLine($"{name}: ok"); }
            catch (Exception e) { Console.WriteLine($"{name}: {e.GetType().Name}"); }
        }

        // 4. RA-03: ExceptionDispatchInfo.SetCurrentStackTrace
        var ex = MakeSetTraceEx();
        Console.WriteLine($"edi_has_trace={ex.StackTrace != null && ex.StackTrace.Contains("MakeSetTraceEx")}");
        Console.WriteLine($"edi_has_boundary={ex.StackTrace != null && ex.StackTrace.Contains("previous location")}");
        try { ExceptionDispatchInfo.SetCurrentStackTrace(ex); Console.WriteLine("edi_2nd=ok"); }
        catch (InvalidOperationException) { Console.WriteLine("edi_2nd=InvalidOperationException"); }
        var exThrown = new InvalidOperationException("thrown");
        try { throw exThrown; } catch (InvalidOperationException) { }
        try { ExceptionDispatchInfo.SetCurrentStackTrace(exThrown); Console.WriteLine("edi_thrown=ok"); }
        catch (InvalidOperationException) { Console.WriteLine("edi_thrown=InvalidOperationException"); }

        // 5. SB-05: EventInfo ReflectedType across inheritance
        var baseEv = typeof(EventBase).GetEvent("Ping");
        var derEv = typeof(EventDerived).GetEvent("Ping");
        Console.WriteLine($"ev_reflected: base={baseEv?.ReflectedType?.Name} der={derEv?.ReflectedType?.Name} same={ReferenceEquals(baseEv, derEv)}");

        // 6. RA-04: ManualResetValueTaskSourceCore double completion & post-completion OnCompleted
        var core = new ManualResetValueTaskSourceCore<int>();
        short tok = core.Version;
        core.SetResult(7);
        try { core.SetResult(8); Console.WriteLine("vts_double=ok"); }
        catch (InvalidOperationException) { Console.WriteLine("vts_double=InvalidOperationException"); }
        using var mres = new ManualResetEventSlim(false);
        core.OnCompleted(s => ((ManualResetEventSlim)s).Set(), mres, tok, ValueTaskSourceOnCompletedFlags.None);
        Console.WriteLine($"vts_post={mres.Wait(5000)} val={core.GetResult(tok)}");

        // 7. SB-01: Named Mutex(initiallyOwned: true) contention check (named mutexes are not implemented on Windows yet; see 1241)
        if (!OperatingSystem.IsWindows())
        {
            string mutexName = "csharpc_w3e_" + Environment.ProcessId;
            using (var m1 = new Mutex(initiallyOwned: true, mutexName, out bool created1))
            {
                bool acquiredByOther = false;
                var t = new Thread(() =>
                {
                    using var m2 = new Mutex(initiallyOwned: false, mutexName, out bool created2);
                    acquiredByOther = m2.WaitOne(0);
                    if (acquiredByOther) m2.ReleaseMutex();
                    Console.WriteLine($"mutex_other: created={created2} got={acquiredByOther}");
                });
                t.Start();
                t.Join();
                m1.ReleaseMutex();
                Console.WriteLine($"mutex_owner: created={created1}");
            }
        }

        // 8. RB-02: AnsiStringMarshaller round-trip
        unsafe
        {
            byte* p = AnsiStringMarshaller.ConvertToUnmanaged("hello-ansi");
            try { Console.WriteLine($"ansi={AnsiStringMarshaller.ConvertToManaged(p)}"); }
            finally { AnsiStringMarshaller.Free(p); }
        }

        // 9. RB-10: SafeHandle finalizer releases dropped owned handles, skips non-owning handles
        // Allocate in bulk in a non-inlined helper and drain repeatedly (matching 973_finalizers / 1922)
        // so conservative stack scanning never pins the lone handle and there is no thread-detach race.
        const int HandleBatch = 40;
        DropHandles(HandleBatch, ownsHandle: false);
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Console.WriteLine($"safehandle_nonowning_released={Volatile.Read(ref TrackedHandle.ReleasedCount) > 0}");
        DropHandles(HandleBatch, ownsHandle: true);
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Console.WriteLine($"safehandle_finalized={Volatile.Read(ref TrackedHandle.ReleasedCount) >= HandleBatch * 3 / 4}");
    }
}
