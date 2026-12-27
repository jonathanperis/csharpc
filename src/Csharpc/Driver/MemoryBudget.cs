namespace Csharpc.Driver;

/// <summary>
/// How many partitions ParallelCodegen and ParallelOptimize may work on at once without running the
/// machine out of memory (docs/adr/0014-compile-time.md, section 6). Each worker opens the program's
/// bitcode image lazily (BitcodeImage.ParseLazy) into a context of its own, discards local value names,
/// strips unowned function bodies before materializing kept functions, and retains only its partition. The partitioning never depends on the thread count, so
/// fewer workers change the compile time, not the executable.
///
/// Measured on csharpc compiling itself at -O2 (7.27 M instructions, 318 MB bitcode image,
/// freed baseline RSS 2,585-2,602 MB):
/// - 1 worker: lazy open peaked at +542 MB (1.70x image); pruned partitions retained +391-589 MB
///   (1.23-1.85x); optimize+emit peaked at +953-1,140 MB (3.00-3.58x) on 12 partitions and
///   +661-963 MB (2.08-3.03x) on 24 partitions (+1,326 MB on P0 with TypeDataDetach reattached;
///   single-worker totals include glibc arena retention across sequential partitions).
/// - 4 concurrent workers on 24 partitions: 2,585 -> 5,256 MB peak (+2,671 MB total including P0
///   and active lazy open, ~2.10x/worker total or ~1.67x/worker net of the 542 MB lazy open).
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
    /// One lazy open and prune of the bitcode image (BitcodeImage.ParseLazy), as a multiple of its
    /// size: measured max opened delta on csharpc compiling itself at -O2 (318 MB image) was
    /// +542 MB (1.70x). 2.5 keeps ~47 % headroom without reintroducing the old eager-parse 8.0x
    /// overcharge that throttled 16 GB / 4-vCPU hosts down to 1 worker.
    /// </summary>
    internal const double BytesPerImageByte = 2.5;

    /// <summary>
    /// Upper bound on what each worker holds besides the active lazy parse, as a multiple of the
    /// bitcode image: its pruned partition and the optimizer's or code generator's data. Used
    /// directly for small partition counts; larger splits scale down via
    /// <see cref="WorkerBytesPerImageFor(int)"/>.
    /// </summary>
    internal const double WorkerBytesPerImageByte = 3.5;

    /// <summary>
    /// Per-worker image multiple scaled by partition count (1.5 base metadata/imports + 16 / N
    /// for the partition's owned functions and pass state), clamped to
    /// <see cref="WorkerBytesPerImageByte"/> so small splits never become stricter:
    /// 3.50x at &lt;= 8 partitions, 2.83x at 12, 2.17x at 24 (bounding the measured ~2.10x/worker
    /// concurrent peak across 4 workers including P0 and the active lazy open).
    /// </summary>
    internal static double WorkerBytesPerImageFor(int partitions) =>
        Math.Min(WorkerBytesPerImageByte, 1.5 + 16.0 / Math.Max(1, partitions));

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
