#:property AllowUnsafeBlocks=true
// CoreLib memory-safety regressions: Buffer.MemoryCopy / multi-dim ByteLength & BlockCopy,
// TaskToAsyncResult.Unwrap<TResult> type checking, GCHandle double-free & pinned MD arrays,
// SafeBuffer refcount/bounds/32-bit-offset checks, MemoryMappedViewAccessor.Flush,
// FileSystemWatcher wildcard ReDoS & deep subtree cleanup, File.Copy, and Globalization.
#nullable disable
using System;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

sealed class TestSafeBuffer : SafeBuffer
{
    public TestSafeBuffer(int size) : base(true)
    {
        SetHandle(Marshal.AllocHGlobal(size));
        Initialize((ulong)size);
    }

    protected override bool ReleaseHandle()
    {
        Marshal.FreeHGlobal(handle);
        return true;
    }
}

class Program
{
    static string CatchType(Action action)
    {
        try
        {
            action();
            return "OK";
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }

    static unsafe void TestBuffer()
    {
        byte* src = stackalloc byte[8];
        byte* dst = stackalloc byte[8];
        for (int i = 0; i < 8; i++) src[i] = (byte)(i + 1);

        Console.WriteLine("memcopy neg-src: " + CatchType(() => Buffer.MemoryCopy(src, dst, 8L, -1L)));
        Console.WriteLine("memcopy neg-both: " + CatchType(() => Buffer.MemoryCopy(src, dst, -1L, -2L)));
        Console.WriteLine("memcopy neg-dest: " + CatchType(() => Buffer.MemoryCopy(src, dst, -1L, 0L)));
        Console.WriteLine("memcopy too-big: " + CatchType(() => Buffer.MemoryCopy(src, dst, 4L, 8L)));
        Console.WriteLine("memcopy zero-null: " + CatchType(() => Buffer.MemoryCopy(null, null, 0L, 0L)));

        Buffer.MemoryCopy(src, dst, 8L, 8L);
        Console.WriteLine($"memcopy ok: {dst[0]},{dst[3]},{dst[7]}");

        var md = new int[2, 3] { { 10, 20, 30 }, { 40, 50, 60 } };
        Console.WriteLine("bytelen md: " + Buffer.ByteLength(md));
        var flat = new int[6];
        Buffer.BlockCopy(md, 0, flat, 0, 24);
        Console.WriteLine("blockcopy md: " + string.Join(",", flat));
        Console.WriteLine("bytelen ref-md: " + CatchType(() => Buffer.ByteLength(new string[2, 2])));
    }

    static void TestTaskToAsyncResult()
    {
        var nonGeneric = TaskToAsyncResult.Begin(Task.CompletedTask, null, null);
        Console.WriteLine("unwrap non-generic: " + CatchType(() => TaskToAsyncResult.Unwrap<int>(nonGeneric)));

        var wrongType = TaskToAsyncResult.Begin(Task.FromResult("hello"), null, null);
        Console.WriteLine("unwrap wrong-type: " + CatchType(() => TaskToAsyncResult.Unwrap<int>(wrongType)));

        var rightType = TaskToAsyncResult.Begin(Task.FromResult(42), null, null);
        Console.WriteLine("unwrap right-type: " + TaskToAsyncResult.End<int>(rightType));
    }

    static unsafe void TestGCHandle()
    {
        var md = new int[2, 3] { { 10, 20, 30 }, { 40, 50, 60 } };
        var pinned = GCHandle.Alloc(md, GCHandleType.Pinned);
        try
        {
            int* p = (int*)pinned.AddrOfPinnedObject();
            Console.WriteLine($"pinned md: {p[0]},{p[1]},{p[2]},{p[3]},{p[4]},{p[5]}");
        }
        finally
        {
            pinned.Free();
        }

        // Double-free via a copied struct must not push the slot twice or alias later allocations.
        var h1 = GCHandle.Alloc("first");
        var h2 = h1;
        h1.Free();
        h2.Free();
        Console.WriteLine("refree cleared: " + CatchType(() => h1.Free()));

        var a = GCHandle.Alloc("alpha");
        var b = GCHandle.Alloc("beta");
        Console.WriteLine($"no-alias: {a.Target},{b.Target},{GCHandle.ToIntPtr(a) != GCHandle.ToIntPtr(b)}");
        a.Free();
        b.Free();

        // Double-free of a null-target handle must also stay safe.
        var n1 = GCHandle.Alloc(null);
        var n2 = n1;
        n1.Free();
        n2.Free();
        var c = GCHandle.Alloc("gamma");
        var d = GCHandle.Alloc("delta");
        Console.WriteLine($"no-alias-null: {c.Target},{d.Target},{GCHandle.ToIntPtr(c) != GCHandle.ToIntPtr(d)}");
        c.Free();
        d.Free();

        // Exercise ToIntPtr/FromIntPtr round-tripping and >512 slot-reuse cycles (generation wraparound on 32-bit wasm32).
        for (int iter = 0; iter < 600; iter++)
        {
            string val = "v" + iter;
            var h = GCHandle.Alloc(val);
            IntPtr raw = GCHandle.ToIntPtr(h);
            var rt = GCHandle.FromIntPtr(raw);
            if (!rt.IsAllocated || rt != h || (string)rt.Target != val)
                throw new Exception("GCHandle roundtrip failed at " + iter);
            rt.Target = "u" + iter;
            if ((string)h.Target != "u" + iter)
                throw new Exception("GCHandle Target set failed at " + iter);
            rt.Free();
        }
        Console.WriteLine("gchandle reuse-roundtrip: ok");
    }

    static void TestSafeBuffer()
    {
        using var buf = new TestSafeBuffer(64);
        buf.Write(0UL, 0x12345678);
        int readBack = buf.Read<int>(0UL);
        buf.WriteArray(8UL, new int[] { 7, 8, 9 }, 0, 3);
        var arr = new int[3];
        buf.ReadArray(8UL, arr, 0, 3);
        buf.WriteSpan(24UL, new ReadOnlySpan<byte>(new byte[] { 11, 22, 33, 44 }));
        Span<byte> sp = stackalloc byte[4];
        buf.ReadSpan(24UL, sp);
        Console.WriteLine($"safebuf ok: {readBack:X},{arr[0]},{arr[2]},{sp[0]},{sp[3]}");

        // Offset > 4 GiB must fail even on 32-bit targets (wasm32) without truncating to 0.
        Console.WriteLine("safebuf >4GiB read: " + CatchType(() => buf.Read<int>(0x1_0000_0000UL)));
        Console.WriteLine("safebuf >4GiB write: " + CatchType(() => buf.Write(0x1_0000_0000UL, 1)));
        Console.WriteLine("safebuf >4GiB span: " + CatchType(() =>
        {
            Span<byte> s = stackalloc byte[4];
            buf.ReadSpan(0x1_0000_0000UL, s);
        }));
        Console.WriteLine("safebuf oob: " + CatchType(() => buf.Read<int>(62UL)));

        buf.Dispose();
        Console.WriteLine("safebuf disposed: " + CatchType(() => buf.Read<int>(0UL)));
    }

    static void TestPlatformFeatures()
    {
        if (!OperatingSystem.IsWasi())
        {
            // Normalization.TryNormalize: empty destination returns false (matching .NET 11),
            // non-empty destination rejects lone surrogates with ArgumentException.
            string bad = "\uD800";
            if (bad.AsSpan().TryNormalize(Span<char>.Empty, out int w0, NormalizationForm.FormC) || w0 != 0)
                throw new Exception("Expected TryNormalize empty dest to return false, 0");
            bool threw = false;
            try { bad.AsSpan().TryNormalize(new char[4], out _, NormalizationForm.FormC); }
            catch (ArgumentException) { threw = true; }
            if (!threw) throw new Exception("Expected ArgumentException for lone surrogate");
            Span<char> normDst = stackalloc char[4];
            if (!"e\u0301".AsSpan().TryNormalize(normDst, out int w1, NormalizationForm.FormC) || w1 != 1 || normDst[0] != '\u00E9')
                throw new Exception("Unexpected normalization result");

            // MemoryMappedViewAccessor.Flush: succeeds on open view, throws ObjectDisposedException when closed.
            string tmpMmap = Path.Combine(Path.GetTempPath(), "csharpc-1927-mmap-" + Environment.ProcessId + ".bin");
            try
            {
                File.WriteAllBytes(tmpMmap, new byte[64]);
                using var fs = new FileStream(tmpMmap, FileMode.Open, FileAccess.ReadWrite);
                using var mmf = MemoryMappedFile.CreateFromFile(fs, null, 64, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, false);
                var acc = mmf.CreateViewAccessor(0, 64, MemoryMappedFileAccess.ReadWrite);
                acc.Write(0, 0x55AA1234);
                acc.Flush();
                if (acc.ReadInt32(0) != 0x55AA1234) throw new Exception("Mmap read mismatch");
                acc.Dispose();
                bool flushDisposedThrew = false;
                try { acc.Flush(); }
                catch (ObjectDisposedException) { flushDisposedThrew = true; }
                if (!flushDisposedThrew) throw new Exception("Expected ObjectDisposedException from disposed Flush");
            }
            finally
            {
                if (File.Exists(tmpMmap)) File.Delete(tmpMmap);
            }

            // File.Copy exercise.
            string tmpSrc = Path.Combine(Path.GetTempPath(), "csharpc-1927-src-" + Environment.ProcessId + ".bin");
            string tmpDst = Path.Combine(Path.GetTempPath(), "csharpc-1927-dst-" + Environment.ProcessId + ".bin");
            try
            {
                File.WriteAllText(tmpSrc, "copy-payload-1927");
                File.Copy(tmpSrc, tmpDst, overwrite: true);
                if (File.ReadAllText(tmpDst) != "copy-payload-1927") throw new Exception("File.Copy mismatch");
            }
            finally
            {
                if (File.Exists(tmpSrc)) File.Delete(tmpSrc);
                if (File.Exists(tmpDst)) File.Delete(tmpDst);
            }

            // Interop.Globalization.GetCalendars exercise.
            if (CultureInfo.GetCultureInfo("en-US").OptionalCalendars.Length < 1)
                throw new Exception("Expected at least one optional calendar");
        }
        Console.WriteLine("platform-io-glob: ok");

        if (OperatingSystem.IsLinux())
        {
            // FileSystemWatcher: adversarial wildcard pattern (immune to ReDoS) + deep subtree cleanup.
            string root = Path.Combine(Path.GetTempPath(), "csharpc-1927-fsw-" + Environment.ProcessId);
            Directory.CreateDirectory(Path.Combine(root, "d1", "d2", "d3"));
            try
            {
                using var fsw = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                };
                fsw.Filters.Add("*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*b");
                fsw.Filters.Add("match_*.txt");
                using var seen = new SemaphoreSlim(0);
                string matched = null;
                fsw.Created += (_, e) =>
                {
                    matched = Path.GetFileName(e.Name);
                    seen.Release();
                };
                fsw.EnableRaisingEvents = true;

                File.WriteAllText(Path.Combine(root, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"), "x");
                File.WriteAllText(Path.Combine(root, "d1", "d2", "d3", "match_deep.txt"), "y");
                if (!seen.Wait(5000) || matched != "match_deep.txt")
                    throw new Exception("FileSystemWatcher failed to match deep file: " + (matched ?? "null"));

                Directory.Delete(Path.Combine(root, "d1"), true);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }
        Console.WriteLine("fsw-safety: ok");
    }

    static void Main()
    {
        TestBuffer();
        TestTaskToAsyncResult();
        TestGCHandle();
        TestSafeBuffer();
        TestPlatformFeatures();
    }
}
