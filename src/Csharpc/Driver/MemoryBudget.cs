namespace Csharpc.Driver;

/// <summary>
/// How many partitions ParallelCodegen and ParallelOptimize may work on at once without running the
/// machine out of memory (docs/adr/0014-compile-time.md, section 6). Each worker parses the program's
/// whole bitcode image into a module of its own before keeping its part of it, and for a closed world
/// the size of Roslyn that module is gigabytes. The partitioning never depends on the thread count, so
/// fewer workers change the compile time, not the executable.
///
/// Measured on csharpc compiling itself (9 M instructions), peak RSS with two workers and with one:
/// -O0 8.0 and 5.3 GB (backend 122 and 219 s), -O2 7.6 and 5.5 GB.
/// </summary>
internal static class MemoryBudget
{
    /// <summary>
    /// Held while a worker parses the whole bitcode image and prunes it to its partition, then returns what pruning freed
    /// (<see cref="ReturnFreedMemory"/>): two whole parses at once took csharpc compiling itself to 14.3 GB at -O0 (#463).
    /// Optimization and code generation, most of the time, run outside it.
    /// </summary>
    internal static readonly object ParseGate = new();

    /// <summary>
    /// Gives the memory the program's freed module still holds back to the system (glibc's malloc_trim), before the partitions
    /// parse. glibc keeps freed memory in the arena of the thread that freed it: the calling thread's partition reused it, the
    /// other workers' arenas could not, and csharpc compiling itself peaked at 14.3 GB at -O0 with two workers (#463). With the
    /// memory returned, the next whole parse gets it from the system. False where there is no glibc.
    /// </summary>
    public static bool ReturnFreedMemory()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try { MallocTrim(0); return true; }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) { return false; }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "malloc_trim")]
    private static extern int MallocTrim(nuint pad);

    /// <summary>
    /// The one whole parse of the bitcode image, as a multiple of its size (some 30 bytes of bitcode per instruction are
    /// some 250 in memory): csharpc compiling itself at -O0 (475 MB image) went from 3.0 to 10.6 GB with two parses.
    /// </summary>
    internal const double BytesPerImageByte = 8.0;

    /// <summary>
    /// What each worker holds besides the one whole parse, as a multiple of the bitcode image: its pruned partition and the
    /// optimizer's or code generator's data. Roslyn hosted from IL at -O0 (231 MB image, three workers) held 3.7 per worker
    /// over the parse. 3.5 keeps csharpc compiling itself at -O2 on two workers on a 16 GB machine, where two whole parses at
    /// once (before the parse gate) peaked at 12.8 GB; fewer workers only cost compile time.
    /// </summary>
    internal const double WorkerBytesPerImageByte = 3.5;

    /// <summary>
    /// The same for WebAssembly's code generator, which holds far more per partition: 325_json_types at -O0 (139 MB image,
    /// 8 partitions, one worker) went from 1.5 GB pruned to 3.3 GB after emitting each partition, some 13 bytes per image byte;
    /// three workers sized with <see cref="WorkerBytesPerImageByte"/> took it past 5.5 GB (#590).
    /// </summary>
    internal const double WasmWorkerBytesPerImageByte = 14.0;

    /// <summary>
    /// Workers to run: <paramref name="wanted"/>, or fewer (at least one) when the rest of the memory budget
    /// does not hold them. Only one worker at a time holds the whole parsed image (<see cref="ParseGate"/>), charged once
    /// (<see cref="BytesPerImageByte"/>): `used` is measured after the freed memory went back to the system, so that parse
    /// is new memory. Every worker, the parsing one included, also holds a pruned partition (its context's types and
    /// constants survive the pruning) and its optimizer's or code generator's data: <see cref="WorkerBytesPerImageByte"/>.
    /// The budget is 90 % of the memory the process may use (the machine's, or its container's), or CSHARPC_MEMORY_MB.
    /// </summary>
    /// <summary>
    /// Memory budget for the process: explicit <c>CSHARPC_MEMORY_MB</c> when set; otherwise 90 % of the
    /// system/cgroup memory limit, further capped on Linux to <c>WorkingSet + 85 % of /proc/meminfo MemAvailable</c>
    /// so parallel workers scale down on busy hosts instead of pushing the machine into swap (#1178).
    /// </summary>
    internal static long BudgetBytes()
    {
        if (Environment.GetEnvironmentVariable("CSHARPC_MEMORY_MB") is { Length: > 0 } text && long.TryParse(text, out var mb) && mb > 0)
            return mb << 20;
        var totalBudget = (long)(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes * 0.9);
        if (ReadLinuxMemAvailableBytes() is { } memAvailable)
        {
            var availableBudget = Environment.WorkingSet + (long)(memAvailable * 0.85);
            if (availableBudget < totalBudget) return availableBudget;
        }
        return totalBudget;
    }

    private static long? ReadLinuxMemAvailableBytes()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try { return TryParseMemAvailableBytes(File.ReadLines("/proc/meminfo")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static long? TryParseMemAvailableBytes(IEnumerable<string> lines)
    {
        const string prefix = "MemAvailable:";
        foreach (var line in lines)
        {
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var span = line.AsSpan(prefix.Length).Trim();
            var end = 0;
            while (end < span.Length && char.IsAsciiDigit(span[end])) end++;
            if (end > 0 && long.TryParse(span[..end], System.Globalization.CultureInfo.InvariantCulture, out var kib) && kib >= 0)
                return kib << 10;
            return null;
        }
        return null;
    }

    /// <summary>
    /// How many workers may parse and prune the full bitcode image concurrently within a conservative 75 % share of
    /// the memory budget: 1 for multi-hundred-MB images (such as csharpc compiling itself, #463), and up to
    /// <paramref name="workers"/> when smaller images leave ample headroom so workers do not queue behind one lock.
    /// </summary>
    public static int ParseSlots(int workers, long imageBytes, double workerBytesPerImageByte = WorkerBytesPerImageByte)
    {
        if (workers <= 1) return 1;
        var budget = (long)(BudgetBytes() * 0.75);
        var used = Environment.WorkingSet;
        var parse = (long)(imageBytes * BytesPerImageByte);
        var working = (long)(imageBytes * workerBytesPerImageByte) * workers;
        return parse <= 0 ? workers : (int)Math.Clamp((budget - used - working) / parse, 1, workers);
    }

    public static int Workers(int wanted, long imageBytes, Action<string>? log, double workerBytesPerImageByte = WorkerBytesPerImageByte)
    {
        if (wanted <= 1) return 1;
        var budget = BudgetBytes();
        var used = Environment.WorkingSet;
        var parse = (long)(imageBytes * BytesPerImageByte);
        var each = (long)(imageBytes * workerBytesPerImageByte);
        var fit = each <= 0 ? wanted : (int)Math.Clamp((budget - used - parse) / each, 1, wanted);
        if (fit < wanted)
            log?.Invoke($"memory: {fit} of {wanted} worker(s) ({budget >> 20} MB budget, {used >> 20} MB in use, ~{parse >> 20} MB for the parse, ~{each >> 20} MB per worker)");
        return fit;
    }
}
