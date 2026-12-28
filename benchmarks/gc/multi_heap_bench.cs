using System;
using System.Diagnostics;

// Configurable multi-size live-heap GC benchmark (100 MiB / 1 GiB / 4 GiB via GC_HEAP_MB).
// Prints a deterministic checksum on stdout and wall/pause/gen metrics on stderr.
public static class Program
{
    sealed class Node
    {
        public byte[] Payload;
        public int Tag;
        public Node(int size, int tag) { Payload = new byte[size]; Tag = tag; }
    }

    public static void Main()
    {
        int heapMb = 100;
        if (Environment.GetEnvironmentVariable("GC_HEAP_MB") is { Length: > 0 } env && int.TryParse(env, out int parsed) && parsed > 0)
            heapMb = parsed;

        const int chunkBytes = 4096;
        int liveCount = Math.Max(64, (int)(((long)heapMb * 1024 * 1024) / chunkBytes));
        var live = new Node[liveCount];
        long checksum = 0;

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < liveCount; i++)
        {
            var n = new Node(chunkBytes, i);
            n.Payload[0] = (byte)(i & 0xFF);
            n.Payload[chunkBytes - 1] = (byte)((i * 7) & 0xFF);
            live[i] = n;
        }
        long buildMs = sw.ElapsedMilliseconds;

        int gen0Before = GC.CollectionCount(0);
        int rounds = Math.Min(liveCount, 50_000);
        sw.Restart();
        long maxStallTicks = 0;
        for (int i = 0; i < rounds; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            int slot = (i * 37) % liveCount;
            var replacement = new Node(chunkBytes, i + 1);
            replacement.Payload[0] = live[slot].Payload[0];
            replacement.Payload[chunkBytes - 1] = (byte)(i & 0xFF);
            live[slot] = replacement;
            long dt = Stopwatch.GetTimestamp() - t0;
            if (dt > maxStallTicks) maxStallTicks = dt;
        }
        long mutateMs = sw.ElapsedMilliseconds;
        int gen0Delta = GC.CollectionCount(0) - gen0Before;
        double maxStallUs = (maxStallTicks * 1_000_000.0) / Stopwatch.Frequency;

        for (int i = 0; i < liveCount; i += Math.Max(1, liveCount / 1024))
            checksum = (checksum * 31 + live[i].Tag + live[i].Payload[0] + live[i].Payload[chunkBytes - 1]) & 0x7FFF_FFFF;

        Console.WriteLine($"heap_mb={heapMb} live={liveCount} rounds={rounds} checksum={checksum}");
        Console.Error.WriteLine($"gc_multi_heap heap_mb={heapMb} build_ms={buildMs} mutate_ms={mutateMs} max_stall_us={maxStallUs:F0} gen0={gen0Delta}");
    }
}
