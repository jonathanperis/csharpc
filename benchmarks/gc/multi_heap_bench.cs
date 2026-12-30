using System;
using System.Diagnostics;
using System.Threading;

// Configurable multi-size steady-state live-heap GC benchmark (100 MiB / 1 GiB / 4 GiB via GC_HEAP_MB).
// Env overrides: GC_HEAP_MB (default 100), GC_THREADS (default 4), GC_CHURN_MB (adaptive default).
// Prints a deterministic checksum on stdout and build/steady/pause/gen/live metrics on stderr.
public static class Program
{
    sealed class Node
    {
        public readonly byte[] Payload;
        public readonly int Tag;
        public Node(int size, int tag) { Payload = new byte[size]; Tag = tag; }
    }

    public static void Main()
    {
        int heapMb = ReadPositiveEnv("GC_HEAP_MB", 100);
        int threads = ReadPositiveEnv("GC_THREADS", 4);
        int defaultChurnMb = heapMb <= 256 ? 1024 : heapMb <= 1536 ? 3072 : 6144;
        int churnMb = ReadPositiveEnv("GC_CHURN_MB", defaultChurnMb);

        const int ChunkBytes = 4096;
        const int MaxSamplesPerThread = 65_536;

        int liveCount = Math.Max(64, (int)(((long)heapMb * 1024 * 1024) / ChunkBytes));
        if (threads > liveCount) threads = liveCount;
        var live = new Node[liveCount];

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < liveCount; i++)
        {
            var n = new Node(ChunkBytes, i);
            n.Payload[0] = (byte)(i & 0xFF);
            n.Payload[ChunkBytes - 1] = (byte)((i * 7) & 0xFF);
            live[i] = n;
        }
        long buildMs = sw.ElapsedMilliseconds;

        long totalOpsLong = Math.Max(threads, ((long)churnMb * 1024 * 1024) / ChunkBytes);
        int opsPerThread = (int)Math.Min(int.MaxValue, totalOpsLong / threads);
        long actualOps = (long)opsPerThread * threads;
        int stride = Math.Max(1, opsPerThread / MaxSamplesPerThread);
        int capPerThread = Math.Min(MaxSamplesPerThread, (opsPerThread + stride - 1) / stride);

        long[][] threadSamples = new long[threads][];
        int[] sampleCounts = new int[threads];
        long[] maxStalls = new long[threads];
        for (int t = 0; t < threads; t++)
            threadSamples[t] = new long[capPerThread];

        int gen0Before = GC.CollectionCount(0);
        int gen2Before = GC.CollectionCount(2);
        TimeSpan pauseBefore = GC.GetTotalPauseDuration();

        int ready = 0;
        int go = 0;
        int slice = liveCount / threads;
        var workers = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            int tid = t;
            int lo = tid * slice;
            int len = tid == threads - 1 ? liveCount - lo : slice;
            workers[t] = new Thread(() =>
            {
                long[] samples = threadSamples[tid];
                int count = 0;
                long maxT = 0;
                if (threads > 1)
                {
                    Interlocked.Increment(ref ready);
                    while (Volatile.Read(ref go) == 0) Thread.Yield();
                }
                for (int i = 0; i < opsPerThread; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    int slot = lo + (int)(((long)i * 37) % len);
                    var replacement = new Node(ChunkBytes, i + 1);
                    replacement.Payload[0] = live[slot].Payload[0];
                    replacement.Payload[ChunkBytes - 1] = (byte)(i & 0xFF);
                    live[slot] = replacement;
                    long dt = Stopwatch.GetTimestamp() - t0;
                    if (dt > maxT) maxT = dt;
                    if (i % stride == 0 && count < samples.Length)
                        samples[count++] = dt;
                }
                sampleCounts[tid] = count;
                maxStalls[tid] = maxT;
            });
        }

        if (threads == 1)
        {
            sw.Restart();
            long[] samples = threadSamples[0];
            int count = 0;
            long maxT = 0;
            for (int i = 0; i < opsPerThread; i++)
            {
                long t0 = Stopwatch.GetTimestamp();
                int slot = (int)(((long)i * 37) % liveCount);
                var replacement = new Node(ChunkBytes, i + 1);
                replacement.Payload[0] = live[slot].Payload[0];
                replacement.Payload[ChunkBytes - 1] = (byte)(i & 0xFF);
                live[slot] = replacement;
                long dt = Stopwatch.GetTimestamp() - t0;
                if (dt > maxT) maxT = dt;
                if (i % stride == 0 && count < samples.Length)
                    samples[count++] = dt;
            }
            sampleCounts[0] = count;
            maxStalls[0] = maxT;
        }
        else
        {
            for (int t = 0; t < threads; t++) workers[t].Start();
            while (Volatile.Read(ref ready) < threads) Thread.Yield();
            sw.Restart();
            Volatile.Write(ref go, 1);
            for (int t = 0; t < threads; t++) workers[t].Join();
        }
        long steadyMs = sw.ElapsedMilliseconds;
        int gen0Delta = GC.CollectionCount(0) - gen0Before;
        int gen2Delta = GC.CollectionCount(2) - gen2Before;
        double pauseMs = (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds;
        double liveMib = GC.GetTotalMemory(false) / (1024.0 * 1024.0);

        int totalSamples = 0;
        long maxTAll = 0;
        for (int t = 0; t < threads; t++)
        {
            totalSamples += sampleCounts[t];
            if (maxStalls[t] > maxTAll) maxTAll = maxStalls[t];
        }
        long[] allSamples = new long[totalSamples];
        int offset = 0;
        for (int t = 0; t < threads; t++)
        {
            Array.Copy(threadSamples[t], 0, allSamples, offset, sampleCounts[t]);
            offset += sampleCounts[t];
        }
        Array.Sort(allSamples);

        double freqToUs = 1_000_000.0 / Stopwatch.Frequency;
        double p50Us = totalSamples > 0 ? allSamples[totalSamples / 2] * freqToUs : 0.0;
        double p99Us = totalSamples > 0 ? allSamples[(int)Math.Min(totalSamples - 1, ((long)totalSamples * 99) / 100)] * freqToUs : 0.0;
        double maxUs = maxTAll * freqToUs;
        long opsPerSec = (actualOps * 1000L) / Math.Max(1L, steadyMs);

        long checksum = 0;
        int step = Math.Max(1, liveCount / 1024);
        for (int i = 0; i < liveCount; i += step)
            checksum = (checksum * 31 + live[i].Tag + live[i].Payload[0] + live[i].Payload[ChunkBytes - 1]) & 0x7FFF_FFFF;

        Console.WriteLine($"heap_mb={heapMb} churn_mb={churnMb} threads={threads} live={liveCount} ops={actualOps} checksum={checksum}");
        Console.Error.WriteLine($"gc_multi_heap heap_mb={heapMb} churn_mb={churnMb} threads={threads} build_ms={buildMs} steady_ms={steadyMs} ops_s={opsPerSec} p50_us={p50Us:F1} p99_us={p99Us:F1} max_us={maxUs:F0} pause_ms={pauseMs:F1} gen0={gen0Delta} gen2={gen2Delta} live_mib={liveMib:F1}");
    }

    static int ReadPositiveEnv(string name, int fallback)
    {
        if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } raw && int.TryParse(raw, out int parsed) && parsed > 0)
            return parsed;
        return fallback;
    }
}
