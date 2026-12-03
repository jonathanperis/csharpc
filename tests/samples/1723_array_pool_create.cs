// ArrayPool<T>.Create()'s pools (#572): above the maximum length Rent gives exactly the length asked and Return drops the
// array unchecked; maxArraysPerBucket bounds what a bucket hands out and keeps, with the next bucket tried before an
// unpooled array; argument errors are .NET's, also for ArrayPool<T>.Shared.
using System;
using System.Buffers;

static class Program
{
    static void Try(string name, Action action)
    {
        try { action(); Console.WriteLine($"{name}: ok"); }
        catch (Exception e) { Console.WriteLine($"{name}: {e.GetType().Name}: {e.Message}"); }
    }

    static void Main()
    {
        // The issue's program.
        Console.WriteLine(ArrayPool<byte>.Create(1024, 4).Rent(1500).Length);
        Console.WriteLine(ArrayPool<byte>.Create().Rent((1 << 20) + 1).Length);

        // The maximum: rounded up to its bucket, at least 16.
        foreach (int max in new[] { 1, 16, 17, 100, 1024, 1 << 22, int.MaxValue })
        {
            var p = ArrayPool<int>.Create(max, 1);
            Console.Write($"{max}:");
            foreach (int length in new[] { 0, 1, 16, 17, 32, 33, 128, 129, 1024, 1025, 3000 }) Console.Write($" {p.Rent(length).Length}");
            Console.WriteLine();
        }
        var larger = ArrayPool<byte>.Create(1 << 22, 2);
        byte[] l = larger.Rent((1 << 21) + 1);
        larger.Return(l);
        Console.WriteLine($"{l.Length} {ReferenceEquals(l, larger.Rent(1 << 22))} {larger.Rent((1 << 22) + 1).Length}");

        // Over the maximum nothing is kept, cleared or checked.
        var small = ArrayPool<byte>.Create(100, 2);
        byte[] over = small.Rent(129);
        over[0] = 7;
        small.Return(over, clearArray: true);
        Console.WriteLine($"{over[0]} {ReferenceEquals(over, small.Rent(129))}");
        Try("over, foreign", () => small.Return(new byte[1000]));

        // Two slots per bucket: the third Rent spills to the next bucket, the fifth is not pooled.
        var two = ArrayPool<byte>.Create(64, 2);
        byte[][] r = new byte[8][];
        for (int i = 0; i < r.Length; i++) r[i] = two.Rent(20);
        foreach (byte[] a in r) Console.Write($"{a.Length} ");
        Console.WriteLine();
        for (int i = 0; i < r.Length; i++) { r[i][0] = (byte)(i + 1); two.Return(r[i], clearArray: i == 1); }
        for (int i = 0; i < r.Length; i++)
        {
            byte[] a = two.Rent(20);
            Console.Write($"{a.Length}/{Array.IndexOf(r, a)}/{a[0]} ");
        }
        Console.WriteLine();

        // A slot emptied by one array is filled by any other of its length; with no slot out the array is dropped.
        var one = ArrayPool<string>.Create(64, 1);
        string[] foreign = new string[16];
        one.Return(foreign);
        Console.WriteLine(ReferenceEquals(foreign, one.Rent(16)));
        one.Return(foreign);
        Console.WriteLine(ReferenceEquals(foreign, one.Rent(16)));

        // The default keeps 50 arrays per bucket.
        var fifty = ArrayPool<byte>.Create();
        byte[][] many = new byte[120][];
        for (int i = 0; i < many.Length; i++) many[i] = fifty.Rent(16);
        int sixteen = 0, thirtyTwo = 0;
        foreach (byte[] a in many) { if (a.Length == 16) sixteen++; else if (a.Length == 32) thirtyTwo++; }
        Console.WriteLine($"{sixteen} {thirtyTwo}");

        Try("create 0,1", () => ArrayPool<byte>.Create(0, 1));
        Try("create 1,0", () => ArrayPool<byte>.Create(1, 0));
        Try("create -1,-1", () => ArrayPool<byte>.Create(-1, -1));
        foreach (var (name, p) in new[] { ("shared", ArrayPool<byte>.Shared), ("created", ArrayPool<byte>.Create(64, 1)) })
        {
            Try($"{name} rent -1", () => p.Rent(-1));
            Try($"{name} rent min", () => p.Rent(int.MinValue));
            Try($"{name} return null", () => p.Return(null!));
            Try($"{name} return empty", () => p.Return(new byte[0], clearArray: true));
            Try($"{name} return 5", () => p.Return(new byte[5]));
            byte[] odd = new byte[20];
            odd[0] = 9;
            Try($"{name} return 20", () => p.Return(odd, clearArray: true));
            Console.WriteLine(odd[0]);
        }
    }
}
