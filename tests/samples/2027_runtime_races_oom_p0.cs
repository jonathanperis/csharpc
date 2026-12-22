// Regression sample for runtime concurrency & validation fixes (#1058):
// concurrent [Flags] enum formatting, concurrent finalizer registration,
// WaitHandle/CountdownEvent state queries, Task.WhenAll faults, ProcessorCount,
// and MethodInfo.CreateDelegate with a ref parameter.
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

[Flags]
enum Perms { None = 0, Read = 1, Write = 2, Exec = 4 }

sealed class Finalizable
{
    public int Id;
    ~Finalizable() { GC.KeepAlive(Id); }
}

static class Program
{
    static void AddOne(ref int x) => x += 1;
    delegate void RefAction(ref int x);

    static void Main()
    {
        // 1. Concurrent [Flags] formatting (records.c separator CAS publish).
        var flagResults = new string[8];
        var start = new ManualResetEventSlim(false);
        var threads = new Thread[8];
        for (int i = 0; i < threads.Length; i++)
        {
            int idx = i;
            threads[i] = new Thread(() =>
            {
                start.Wait();
                flagResults[idx] = (Perms.Read | Perms.Write | Perms.Exec).ToString();
                // 2. Concurrent ProcessorCount (threads.c strtok_r in cgroup_cpu_limit).
                if (Environment.ProcessorCount <= 0)
                    throw new InvalidOperationException("bad processor count");
                // 3. Concurrent finalizer registration (gc.c fin_register claim).
                GC.KeepAlive(new Finalizable { Id = idx });
            });
            threads[i].Start();
        }
        start.Set();
        foreach (var t in threads) t.Join();
        Console.WriteLine("flags=" + flagResults.All(r => r == "Read, Write, Exec") + " " + flagResults[0]);

        // 4. WaitHandle / CountdownEvent IsSet & CurrentCount (threads.c event_resolve).
        using var mre = new ManualResetEventSlim(false);
        bool b0 = mre.IsSet;
        mre.Set();
        bool b1 = mre.IsSet;
        mre.Reset();
        bool b2 = mre.IsSet;
        using var cd = new CountdownEvent(2);
        int c0 = cd.CurrentCount;
        bool cs0 = cd.IsSet;
        cd.Signal();
        int c1 = cd.CurrentCount;
        cd.Signal();
        Console.WriteLine($"mre={b0},{b1},{b2} cd={c0},{cs0},{c1},{cd.CurrentCount},{cd.IsSet}");

        // 5. Task.WhenAll with multiple faulted tasks (async.c append_exceptions / when_all_step).
        var t1 = Task.FromException(new InvalidOperationException("e1"));
        var t2 = Task.FromException(new ArgumentException("e2"));
        var all = Task.WhenAll(t1, t2);
        try { all.GetAwaiter().GetResult(); } catch (InvalidOperationException) { }
        Console.WriteLine($"whenall={all.Exception!.InnerExceptions.Count}");

        // 6. WeakReference live target sanity.
        var obj = new object();
        var wr = new WeakReference(obj);
        Console.WriteLine("weak=" + (wr.Target == obj));
        GC.KeepAlive(obj);

        // 7. CreateDelegate with ref parameter (csrt_DelegateSignature.byRefMask).
        var mi = typeof(Program).GetMethod(nameof(AddOne), BindingFlags.NonPublic | BindingFlags.Static)!;
        var del = (RefAction)mi.CreateDelegate(typeof(RefAction));
        int v = 41;
        del(ref v);
        Console.WriteLine("refdel=" + v);

        // 8. Finalizer drain sanity.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("done");
    }
}
