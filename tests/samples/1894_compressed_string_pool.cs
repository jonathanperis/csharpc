#:property AllowUnsafeBlocks=true
using System;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

[Description("This long attribute description string is also loaded at runtime to test ReferenceEquals.")]
class AttributedTarget { }

class Program
{
    const string GiantChunkA =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" +
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" +
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" +
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    const string GiantChunkB = GiantChunkA + GiantChunkA + GiantChunkA + GiantChunkA; // 1024
    const string GiantChunkC = GiantChunkB + GiantChunkB + GiantChunkB + GiantChunkB; // 4096
    const string GiantLiteral = GiantChunkC + GiantChunkC + GiantChunkC + GiantChunkC + GiantChunkC; // 20480 (> 16 KiB)

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string GetLongAscii1() => "The quick brown fox jumps over the lazy dog near the riverbank.";

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string GetLongAscii2() => "The quick brown fox jumps over the lazy dog near the riverbank.";

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string GetLongUnicode1() => "Olá mundo — 日本語テスト — café \u0000 embedded null — 😀🚀✨";

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string GetLongUnicode2() => "Olá mundo — 日本語テスト — café \u0000 embedded null — 😀🚀✨";

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string GetSharedWithAttribute() => "This long attribute description string is also loaded at runtime to test ReferenceEquals.";

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string GetSharedWithAttribute2() => "This long attribute description string is also loaded at runtime to test ReferenceEquals.";

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string GetGiant1() => GiantLiteral;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string GetGiant2() => GiantLiteral;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string GetRaceString(int i) => i switch
    {
        0 => "Concurrent pool materialization string zero with enough length to enter pool.",
        1 => "Concurrent pool materialization string one with unicode café — 日本語 — 🚀.",
        2 => "Concurrent pool materialization string two with embedded \0 null character.",
        _ => "Concurrent pool materialization string three with enough length to enter pool.",
    };

    static unsafe bool HasTrailingNull(string s)
    {
        fixed (char* p = s)
            return p[s.Length] == '\0';
    }

    static void Main()
    {
        string a1 = GetLongAscii1();
        string a2 = GetLongAscii2();
        Console.WriteLine($"ascii_len={a1.Length} ref_eq={ReferenceEquals(a1, a2)} nul={HasTrailingNull(a1)} text={a1}");

        string u1 = GetLongUnicode1();
        string u2 = GetLongUnicode2();
        Console.WriteLine($"unicode_len={u1.Length} ref_eq={ReferenceEquals(u1, u2)} nul={HasTrailingNull(u1)} nul_idx={u1.IndexOf('\0')} end={u1[^2..]}");

        // Same string emitted both in constant attribute metadata and at runtime stays equal and interned at runtime.
        var attr = typeof(AttributedTarget).GetCustomAttribute<DescriptionAttribute>()!;
        string rtAttr = GetSharedWithAttribute();
        string rtAttr2 = GetSharedWithAttribute2();
        Console.WriteLine($"attr_eq={attr.Description == rtAttr} rt_ref_eq={ReferenceEquals(rtAttr, rtAttr2)}");

        // Dedicated > 16 KiB string chunk.
        string g1 = GetGiant1();
        string g2 = GetGiant2();
        Console.WriteLine($"giant_len={g1.Length} ref_eq={ReferenceEquals(g1, g2)} nul={HasTrailingNull(g1)} head={g1[..8]} tail={g1[^8..]}");

        // Multi-threaded concurrent materialization must return identical references for every thread.
        const int ThreadCount = 4;
        var results = new string[ThreadCount, 4];
        if (OperatingSystem.IsWasi())
        {
            for (int t = 0; t < ThreadCount; t++)
                for (int i = 0; i < 4; i++)
                    results[t, i] = GetRaceString(i);
        }
        else
        {
            var barrier = new ManualResetEventSlim(false);
            var threads = new Thread[ThreadCount];
            for (int t = 0; t < ThreadCount; t++)
            {
                int tid = t;
                threads[t] = new Thread(() =>
                {
                    barrier.Wait();
                    for (int i = 0; i < 4; i++)
                        results[tid, i] = GetRaceString(i);
                });
                threads[t].Start();
            }
            barrier.Set();
            foreach (var th in threads) th.Join();
        }
        bool allRefEq = true;
        for (int i = 0; i < 4; i++)
            for (int t = 1; t < ThreadCount; t++)
                if (!ReferenceEquals(results[0, i], results[t, i]))
                    allRefEq = false;
        Console.WriteLine($"mt_ref_eq={allRefEq} mt_len={results[0, 0].Length},{results[0, 1].Length},{results[0, 2].Length},{results[0, 3].Length}");

        // Short and empty strings unchanged.
        Console.WriteLine($"empty_ref_eq={ReferenceEquals("", string.Empty)}");
    }
}
