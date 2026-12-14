// Regression (#859): concurrent GC large-object table growth with ephemerons/weak references,
// Array.Copy / List<T> growth write barriers under --gc-concurrent and --gc-nursery, and
// reflection/array value-type boxing write barriers (Type.GetGenericArguments, GetInterfaces,
// Array.GetValue / Array.SetValue).
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

interface IMarkerA { }
interface IMarkerB { }
sealed class GenericImpl<T1, T2> : IMarkerA, IMarkerB { }

struct RefHolder
{
    public int Id;
    public string Name;
    public RefHolder(int id, string name) { Id = id; Name = name; }
}

sealed class EphemeronKey
{
    public int Id;
    public EphemeronKey(int id) { Id = id; }
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] MakeLargePayload(int seed)
    {
        // > 8208 B -> large-object heap.
        var buf = new byte[12_288];
        buf[0] = (byte)(seed & 0xFF);
        buf[4096] = (byte)((seed * 7) & 0xFF);
        buf[buf.Length - 1] = (byte)((seed * 13) & 0xFF);
        return buf;
    }

    static void TestConcurrentArrayCopyAndLargeWeakRefs()
    {
        const int KeyCount = 96;
        var cwt = new ConditionalWeakTable<EphemeronKey, byte[]>();
        var keys = new EphemeronKey[KeyCount];
        var weaks = new WeakReference<byte[]>[KeyCount];

        for (int i = 0; i < KeyCount; i++)
        {
            keys[i] = new EphemeronKey(i);
            var payload = MakeLargePayload(i + 1);
            cwt.Add(keys[i], payload);
            weaks[i] = new WeakReference<byte[]>(payload);
        }

        // Run parallel mutator threads (inline on WASI, which has no threads) that grow
        // List<string> (Array.Copy), churn small and large objects (forcing g.large table
        // regrowth during concurrent cycles), and verify copied items.
        static long RunWorker(int tid)
        {
            var list = new List<string>(4);
            var copyTarget = new string[256];
            long acc = 0;
            for (int round = 0; round < 60; round++)
            {
                list.Clear();
                for (int i = 0; i < 128; i++)
                    list.Add($"t{tid}-r{round}-i{i}");
                var arr = list.ToArray();
                Array.Copy(arr, 0, copyTarget, 0, arr.Length);

                // Allocate transient large objects so g.large regrows past initial capacity.
                var tmpLarge = MakeLargePayload(tid * 1000 + round);
                acc += tmpLarge[0] + tmpLarge[4096] + copyTarget[round & 127].Length;
            }
            for (int i = 0; i < 128; i++)
            {
                string expected = $"t{tid}-r59-i{i}";
                if (copyTarget[i] != expected)
                    throw new Exception($"Array.Copy corruption: got '{copyTarget[i]}', expected '{expected}'");
                acc += copyTarget[i].Length;
            }
            return acc;
        }

        const int ThreadCount = 3;
        var sums = new long[ThreadCount];
        if (OperatingSystem.IsWasi())
        {
            for (int t = 0; t < ThreadCount; t++) sums[t] = RunWorker(t);
        }
        else
        {
            var threads = new Thread[ThreadCount];
            for (int t = 0; t < ThreadCount; t++)
            {
                int tid = t;
                threads[t] = new Thread(() => sums[tid] = RunWorker(tid));
                threads[t].Start();
            }
            for (int t = 0; t < ThreadCount; t++) threads[t].Join();
        }
        long total = 0;
        for (int t = 0; t < ThreadCount; t++) total += sums[t];

        GC.Collect();

        // Every ephemeron-retained large payload must still be alive and uncorrupted.
        int alive = 0;
        for (int i = 0; i < KeyCount; i++)
        {
            if (!cwt.TryGetValue(keys[i], out var payload))
                throw new Exception("lost CWT large payload " + i);
            if (payload[0] != (byte)((i + 1) & 0xFF) ||
                payload[4096] != (byte)(((i + 1) * 7) & 0xFF) ||
                payload[payload.Length - 1] != (byte)(((i + 1) * 13) & 0xFF))
                throw new Exception("corrupted CWT large payload " + i);
            if (weaks[i].TryGetTarget(out var w) && ReferenceEquals(w, payload))
                alive++;
        }
        Console.WriteLine($"concurrent_ok={total > 0} cwt_alive={alive}/{KeyCount}");
    }

    static void TestTypeAndArrayValueBarriers()
    {
        var t = typeof(GenericImpl<string, int>);
        var args = t.GetGenericArguments();
        var ifaces = t.GetInterfaces();
        GC.Collect();
        Console.WriteLine($"gen_args={args.Length}:{args[0].Name},{args[1].Name} ifaces={ifaces.Length}");

        // Array.SetValue / Array.GetValue on a struct array holding string references.
        Array arr = new RefHolder[16];
        for (int i = 0; i < arr.Length; i++)
            arr.SetValue(new RefHolder(i, "val-" + i), i);

        var boxes = new object?[arr.Length];
        for (int i = 0; i < arr.Length; i++)
            boxes[i] = arr.GetValue(i);

        // Drop original array contents and force GC so boxed structs must keep their strings alive.
        for (int i = 0; i < arr.Length; i++)
            arr.SetValue(null, i);
        GC.Collect();

        int ok = 0;
        for (int i = 0; i < boxes.Length; i++)
        {
            var h = (RefHolder)boxes[i]!;
            if (h.Id != i || h.Name != "val-" + i)
                throw new Exception("corrupted boxed RefHolder at " + i);
            ok++;
        }
        Console.WriteLine($"boxed_ok={ok}/{boxes.Length}");
    }

    static void Main()
    {
        TestConcurrentArrayCopyAndLargeWeakRefs();
        TestTypeAndArrayValueBarriers();
    }
}
