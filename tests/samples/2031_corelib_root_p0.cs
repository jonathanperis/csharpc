#:property AllowUnsafeBlocks=true
#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Resources;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;

#pragma warning disable CA1418

class Program
{
    static void Show(string label, Action action)
    {
        try { action(); Console.WriteLine($"{label}=OK"); }
        catch (Exception ex) { Console.WriteLine($"{label}={ex.GetType().Name}"); }
    }

    static void Main()
    {
        // EqualityComparer<T> / Comparer<T> non-generic null & wrong-type checks.
        IEqualityComparer eqInt = EqualityComparer<int>.Default;
        Console.WriteLine($"eq-null={eqInt.Equals(null, 1)}/{eqInt.Equals(null, null)}/{eqInt.GetHashCode(null!)}");
        Show("eq-bad", () => eqInt.Equals("x", 1));
        Show("eq-bad-hash", () => eqInt.GetHashCode("x"));

        IComparer cmpInt = Comparer<int>.Default;
        Console.WriteLine($"cmp-null={cmpInt.Compare(null, 1)}/{cmpInt.Compare(1, null)}");
        Show("cmp-bad", () => cmpInt.Compare("x", 1));

        // SearchValues<string> over ReadOnlySpan<string>.
        var sv = SearchValues.Create(new[] { "foo", "bar" }, StringComparison.Ordinal);
        ReadOnlySpan<string?> words = new string?[] { null, "bar", "x", "foo" };
        Console.WriteLine($"sv-str={MemoryExtensions.IndexOfAny(words!, sv)}/{MemoryExtensions.LastIndexOfAny(words!, sv)}/{MemoryExtensions.ContainsAny(words!, sv)}/{MemoryExtensions.IndexOfAnyExcept(words!, sv)}");

        // OperatingSystem.IsOSPlatform uses ordinal case-insensitive comparison.
        Console.WriteLine($"isos-longs={OperatingSystem.IsOSPlatform("linu\u017f")}/{OperatingSystem.IsOSPlatform("maco\u017f")}");

        // Utf8Parser TimeSpan 8+ fractional digits and double/float NaN/Infinity.
        Console.WriteLine($"ts8={Utf8Parser.TryParse("00:00:01.12345678"u8, out TimeSpan _, out int c1)}/{c1}");
        Console.WriteLine($"ts7={Utf8Parser.TryParse("00:00:01.1234567"u8, out TimeSpan ts7, out int c2)}/{c2}/{ts7.Ticks}");
        Console.WriteLine($"dbl-nan={Utf8Parser.TryParse("NaN"u8, out double d1, out int c3)}/{double.IsNaN(d1)}/{c3}");
        Console.WriteLine($"dbl-ninf={Utf8Parser.TryParse("-Infinity"u8, out double d2, out int c4)}/{double.IsNegativeInfinity(d2)}/{c4}");
        Console.WriteLine($"dbl-infF={Utf8Parser.TryParse("Infinity"u8, out double d3, out int c5, 'F')}/{double.IsPositiveInfinity(d3)}/{c5}");
        Console.WriteLine($"dbl-inf={Utf8Parser.TryParse("inf"u8, out double _, out int c6)}/{c6}");
        Console.WriteLine($"flt-nan={Utf8Parser.TryParse("nan"u8, out float f1, out int c7)}/{float.IsNaN(f1)}/{c7}");
        Console.WriteLine($"dbl-pnan={Utf8Parser.TryParse("+NaN"u8, out double dp, out int cp)}/{double.IsNaN(dp)}/{cp}");
        Console.WriteLine($"dbl-mnan={Utf8Parser.TryParse("-NaN"u8, out double dm2, out int cm)}/{double.IsNaN(dm2)}/{cm}");
        Console.WriteLine($"flt-pnan={Utf8Parser.TryParse("+nan"u8, out float fp, out int cfp)}/{float.IsNaN(fp)}/{cfp}");
        Console.WriteLine($"flt-mnan={Utf8Parser.TryParse("-NAN"u8, out float fm, out int cfm)}/{float.IsNaN(fm)}/{cfm}");

        using (var ss = new SecureString())
        {
            ss.AppendChar('a');
            try { ss.InsertAt(2, 'b'); } catch (ArgumentOutOfRangeException e) { Console.WriteLine($"ss-ins={e.ParamName}|{e.Message}"); }
            try { ss.RemoveAt(1); } catch (ArgumentOutOfRangeException e) { Console.WriteLine($"ss-rem={e.ParamName}|{e.Message}"); }
            try { ss.SetAt(1, 'b'); } catch (ArgumentOutOfRangeException e) { Console.WriteLine($"ss-set={e.ParamName}|{e.Message}"); }
        }

        // PinnedGCHandle<T>.GetAddressOfObjectData() on null target.
        var pg = new PinnedGCHandle<object?>(null);
        unsafe { Console.WriteLine($"pinned-null={(nint)pg.GetAddressOfObjectData()}"); }
        pg.Dispose();

        // StringComparer non-generic Compare/GetHashCode.
        IComparer sc = StringComparer.Ordinal;
        IEqualityComparer sce = StringComparer.Ordinal;
        Show("sc-cmp-bad", () => sc.Compare("a", 1));
        Show("sc-hash-null", () => sce.GetHashCode(null!));
        Console.WriteLine($"sc-hash-int={sce.GetHashCode(42)}");

        // BinaryPrimitives.ReverseEndianness with overlapping source and destination.
        int[] rev = { 0x01020304, 0x05060708, 0x090A0B0C };
        BinaryPrimitives.ReverseEndianness(rev.AsSpan(0, 2), rev.AsSpan(1, 2));
        Console.WriteLine($"rev-overlap={rev[0]:X8},{rev[1]:X8},{rev[2]:X8}");

        // Array bounds and IStructuralComparable messages.
        Show("arr-sort-ovf", () => Array.Sort(new[] { 1, 2 }, 1, int.MaxValue));
        Show("arr-rev-ovf", () => Array.Reverse(new[] { 1, 2 }, 1, int.MaxValue));
        Show("arr-copyto-ovf", () => ((ICollection<int>)new[] { 1, 2 }).CopyTo(new int[1], int.MaxValue));
        try { ((IStructuralComparable)new[] { 1, 2 }).CompareTo(new[] { 1 }, Comparer<int>.Default); }
        catch (ArgumentException ex) { Console.WriteLine($"struct-cmp-msg={ex.Message.StartsWith("The object is not an array", StringComparison.Ordinal)}"); }

        // ArraySegment<T>.Empty identity.
        Console.WriteLine($"seg-empty-eq={ReferenceEquals(ArraySegment<int>.Empty.Array, ArraySegment<int>.Empty.Array)}");

        // DateTimeOffset.TryParse failure leaves default; Decimal multiplication high scale.
        Console.WriteLine($"dto-fail={DateTimeOffset.TryParse("not-a-date", out DateTimeOffset dto)}/{dto == default}");
        decimal dm = 0.0000000000000000000000000001m * 0.0000000000000000000000000001m;
        Console.WriteLine($"dec-tiny={dm}");

        // CollectionExtensions null checks.
        Show("ce-gvod-null", () => CollectionExtensions.GetValueOrDefault((IReadOnlyDictionary<string, int>)null!, "k"));
        Show("ce-tryadd-null", () => CollectionExtensions.TryAdd((IDictionary<string, int>)null!, "k", 1));
        Show("ce-remove-null", () => CollectionExtensions.Remove((IDictionary<string, int>)null!, "k", out _));

        // Exception.Data enumerator bounds & CopyTo bounds.
        var exData = new Exception("e").Data;
        exData["k"] = "v";
        Show("exdata-copy-neg", () => exData.CopyTo(new DictionaryEntry[1], -1));
        var it = exData.GetEnumerator();
        Show("exdata-before", () => _ = it.Key);
        it.MoveNext();
        Console.WriteLine($"exdata-cur={it.Key}:{it.Value}");
        it.MoveNext();
        Show("exdata-after", () => _ = it.Value);

        // ResourceReader Decimal (code 14) + Reset after Dispose.
        using (var ms = new MemoryStream())
        {
            using (var rw = new ResourceWriter(ms))
            {
                rw.AddResource("dec", 123.456m);
                rw.Generate();
                var rr = new ResourceReader(new MemoryStream(ms.ToArray()));
                var en = rr.GetEnumerator();
                en.MoveNext();
                Console.WriteLine($"res-dec={en.Key}:{en.Value}");
                rr.Dispose();
                Show("res-reset-closed", () => en.Reset());
            }
        }

        // Lazy<T> PublicationOnly & ExecutionAndPublication.
        var lazyPub = new Lazy<int>(() => 77, LazyThreadSafetyMode.PublicationOnly);
        Console.WriteLine($"lazy-pub={lazyPub.Value}/{lazyPub.IsValueCreated}");
        var lazyExec = new Lazy<int>(() => 88, LazyThreadSafetyMode.ExecutionAndPublication);
        Console.WriteLine($"lazy-exec={lazyExec.Value}/{lazyExec.IsValueCreated}");
    }
}
