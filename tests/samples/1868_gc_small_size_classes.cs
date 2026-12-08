// Exercises 8-byte GC small size classes (16, 24, 32, 40, 48, 56, 64 B), cross-class chunk reuse,
// StringBuilder multi-chunk operations, 16-byte coroutine frame alignment across Vector128/Int128 spills,
// and finalization of 8-byte-aligned objects.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

static class Program
{
    sealed class Obj16(long a) { public long A = a; }
    sealed class Obj24(long a, long b) { public long A = a, B = b; }
    sealed class Obj32(long a, long b, long c) { public long A = a, B = b, C = c; }
    sealed class Obj40(long a, long b, long c, long d) { public long A = a, B = b, C = c, D = d; }
    sealed class Obj48(long a, long b, long c, long d, long e) { public long A = a, B = b, C = c, D = d, E = e; }
    sealed class Obj56(long a, long b, long c, long d, long e, long f) { public long A = a, B = b, C = c, D = d, E = e, F = f; }
    sealed class Obj64(long a, long b, long c, long d, long e, long f, long g) { public long A = a, B = b, C = c, D = d, E = e, F = f, G = g; }

    sealed class Node24(Node40? next, long tag) { public Node40? Next = next; public long Tag = tag; }
    sealed class Node40(Node56? next, object? aux, long a, long b) { public Node56? Next = next; public object? Aux = aux; public long A = a, B = b; }
    sealed class Node56(Node24? next, object? aux, long a, long b, long c, long d) { public Node24? Next = next; public object? Aux = aux; public long A = a, B = b, C = c, D = d; }

    sealed class Fin24(int id, int[] counters)
    {
        public long Payload = id * 17L;
        ~Fin24()
        {
            if (Payload >= 0) Interlocked.Increment(ref counters[0]);
        }
    }

    sealed class Fin40(int id, int[] counters)
    {
        public long A = id, B = id * 3L, C = id * 5L;
        ~Fin40()
        {
            if (A + B + C >= 0) Interlocked.Increment(ref counters[1]);
        }
    }

    sealed class Fin56(int id, int[] counters)
    {
        public long A = id, B = id * 2L, C = id * 4L, D = id * 6L, E = id * 8L;
        ~Fin56()
        {
            if (A + B + C + D + E >= 0) Interlocked.Increment(ref counters[2]);
        }
    }

    static long CheckClassesAndArrays()
    {
        long sum = 0;
        var o16 = new Obj16(1);
        var o24 = new Obj24(2, 3);
        var o32 = new Obj32(4, 5, 6);
        var o40 = new Obj40(7, 8, 9, 10);
        var o48 = new Obj48(11, 12, 13, 14, 15);
        var o56 = new Obj56(16, 17, 18, 19, 20, 21);
        var o64 = new Obj64(22, 23, 24, 25, 26, 27, 28);
        sum += o16.A
            + o24.A + o24.B
            + o32.A + o32.B + o32.C
            + o40.A + o40.B + o40.C + o40.D
            + o48.A + o48.B + o48.C + o48.D + o48.E
            + o56.A + o56.B + o56.C + o56.D + o56.E + o56.F
            + o64.A + o64.B + o64.C + o64.D + o64.E + o64.F + o64.G;

        for (int len = 0; len <= 30; len++)
        {
            string s = new string((char)('a' + (len % 26)), len);
            sum += s.Length * 7 + (s.Length > 0 ? s[s.Length - 1] : 0);
        }
        for (int len = 1; len <= 20; len++)
        {
            var ca = new char[len];
            var ia = new int[len];
            for (int j = 0; j < len; j++) { ca[j] = (char)('0' + (j % 10)); ia[j] = len * 100 + j; }
            sum += ca[len - 1] + ia[len - 1];
        }
        return sum;
    }

    static long CheckStringBuilder()
    {
        var sb = new StringBuilder(16);
        for (int i = 0; i < 64; i++)
        {
            sb.Append("the quick brown fox ");
            _ = new char[16];
            if ((i & 3) == 0) sb.Insert(i * 3 % sb.Length, "[X]");
        }
        for (int round = 0; round < 6; round++)
        {
            sb.Replace("fox", "foxes");
            sb.Replace("brown", "red");
            sb.Replace("foxes", "fox");
            sb.Replace("red", "brown");
        }
        sb.Remove(10, 5);
        string final = sb.ToString();
        long hash = 0;
        for (int i = 0; i < final.Length; i++) hash = unchecked(hash * 31 + final[i]);
        return final.Length + (hash & 0x7fffffff);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Churn24_40_56()
    {
        for (int i = 0; i < 12000; i++) _ = new Obj24(i, i + 1);
        for (int i = 0; i < 8000; i++) _ = new Obj40(i, i + 1, i + 2, i + 3);
        for (int i = 0; i < 6000; i++) _ = new Obj56(i, i + 1, i + 2, i + 3, i + 4, i + 5);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long ChurnReuseAcrossClasses()
    {
        long s = 0;
        for (int i = 0; i < 8000; i++) { var o = new Obj48(i, 1, 2, 3, 4); s += o.A + o.E; }
        for (int i = 0; i < 10000; i++) { var o = new Obj32(i, 2, 3); s += o.A + o.C; }
        for (int i = 0; i < 6000; i++) { var o = new Obj64(i, 1, 2, 3, 4, 5, 6); s += o.A + o.G; }
        for (int i = 0; i < 8000; i++) { var o = new Obj40(i, 1, 2, 3); s += o.A + o.D; }
        return s;
    }

    static long CheckChunkReuse()
    {
        var backing = new char[] { 'h', 'e', 'l', 'l', 'o', '_', 'g', 'c', '_', 'w', 'o', 'r', 'l', 'd', '!', '?' };
        Memory<char> interior = backing.AsMemory(6, 5); // "gc_wo"
        var n56 = new Node56(null, backing, 10, 20, 30, 40);
        var n40 = new Node40(n56, "kept", 50, 60);
        var n24 = new Node24(n40, 70);
        n56.Next = n24;

        Churn24_40_56();
        GC.Collect();
        long reuseSum = ChurnReuseAcrossClasses();
        GC.Collect();

        var span = interior.Span;
        long liveCheck = n24.Tag + n24.Next!.A + n40.Next!.A + n40.B
            + n56.A + n56.B + n56.C + n56.D + n56.Next!.Tag
            + ((string)n40.Aux!).Length + ((char[])n56.Aux!).Length + span[0] + span[4];
        GC.KeepAlive(n24);
        GC.KeepAlive(backing);
        return reuseSum + liveCheck;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task AsyncVoidLikeWithSpills(Task gate)
    {
        Vector128<int> v1 = Vector128.Create(11, 22, 33, 44);
        Int128 big = ((Int128)0x123456789ABCDEF0L << 64) | 0x0FEDCBA987654321UL;
        _ = new Obj24(1, 2);
        await gate;
        Vector128<int> v2 = v1 + Vector128.Create(1, 2, 3, 4);
        if (v2.GetElement(3) != 48 || (long)(big & 0xffffffff) != 0x87654321L)
            throw new InvalidOperationException("coroutine spill mismatch");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task<Vector128<int>> AsyncVectorWithSpills(Task gate1, Task gate2, int bias)
    {
        Vector128<int> a = Vector128.Create(bias, bias + 1, bias + 2, bias + 3);
        Vector128<int> b = Vector128.Create(10, 20, 30, 40);
        _ = new Obj40(bias, 2, 3, 4);
        await gate1;
        Vector128<int> mid = a + b;
        Int128 acc = ((Int128)bias << 64) + (ulong)(mid.GetElement(0) + mid.GetElement(3));
        _ = new Obj56(1, 2, 3, 4, 5, 6);
        await gate2;
        return mid + Vector128.Create((int)(acc & 0xffff), 1, 2, (int)(acc >> 64));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task<Int128> AsyncInt128WithSpills(Task gate, long hi, ulong lo)
    {
        Int128 x = ((Int128)hi << 64) | lo;
        Vector128<int> v = Vector128.Create((int)hi, (int)(lo >> 32), (int)lo, 7);
        _ = new Obj24(hi, (long)lo);
        await gate;
        return x + v.GetElement(0) + v.GetElement(3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static IEnumerable<int> IterVector(int seed)
    {
        Vector128<int> v = Vector128.Create(seed, seed + 2, seed + 4, seed + 6);
        Int128 s = (Int128)seed << 64;
        _ = new Obj40(1, 2, 3, 4);
        yield return v.GetElement(0) + v.GetElement(1) + v.GetElement(2) + v.GetElement(3);
        v += Vector128.Create(10, 20, 30, 40);
        s += 100;
        _ = new Obj56(1, 2, 3, 4, 5, 6);
        var v2 = v + Vector128.Create((int)(s & 0xff), 0, 0, (int)(s >> 64));
        yield return v2.GetElement(0) + v2.GetElement(1) + v2.GetElement(2) + v2.GetElement(3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static IEnumerable<long> IterInt128(long hi, ulong lo)
    {
        Int128 val = ((Int128)hi << 64) | lo;
        _ = new Obj24(hi, 0);
        yield return (long)(val >> 64) + (long)(val & 0xffffffff);
        yield return (long)((val + 42) >> 64) + (long)((val + 42) & 0xffffffff);
    }

    static string CheckCoroutines()
    {
        var g1 = new TaskCompletionSource();
        var g2 = new TaskCompletionSource();
        _ = new Obj24(1, 2);
        var tVoid = AsyncVoidLikeWithSpills(g1.Task);
        _ = new Obj40(1, 2, 3, 4);
        var tVec = AsyncVectorWithSpills(g1.Task, g2.Task, 5);
        _ = new Obj56(1, 2, 3, 4, 5, 6);
        var tI128 = AsyncInt128WithSpills(g2.Task, 3, 99);
        g1.SetResult();
        g2.SetResult();
        tVoid.GetAwaiter().GetResult();
        var rv = tVec.GetAwaiter().GetResult();
        var ri = tI128.GetAwaiter().GetResult();

        int vsum = 0;
        foreach (var v in IterVector(3)) vsum += v;
        long isum = 0;
        foreach (var x in IterInt128(1, 50)) isum += x;

        return $"{rv.GetElement(0)},{rv.GetElement(1)},{rv.GetElement(2)},{rv.GetElement(3)}|{(long)(ri >> 64)}:{(long)(ri & 0xffffffff)}|{vsum}|{isum}";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void SpawnFinalizables(int n, int[] counters)
    {
        for (int i = 0; i < n; i++)
        {
            var f24 = new Fin24(i, counters);
            var f40 = new Fin40(i, counters);
            var f56 = new Fin56(i, counters);
            if ((i & 1) == 0) GC.SuppressFinalize(f24);
            GC.SuppressFinalize(f40);
            GC.ReRegisterForFinalize(f40);
            if (i == 0) GC.KeepAlive(f56);
        }
    }

    static bool CheckFinalizers()
    {
        const int N = 40;
        var counters = new int[3];
        SpawnFinalizables(N, counters);
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        return counters[0] >= (N / 2) * 3 / 4
            && counters[1] >= N * 3 / 4
            && counters[2] >= N * 3 / 4;
    }

    static void Main()
    {
        Console.WriteLine($"classes={CheckClassesAndArrays()}");
        Console.WriteLine($"sb={CheckStringBuilder()}");
        Console.WriteLine($"reuse={CheckChunkReuse()}");
        Console.WriteLine($"coro={CheckCoroutines()}");
        Console.WriteLine($"fin={CheckFinalizers()}");
    }
}
