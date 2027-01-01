// Regression coverage for CoreLib string/comparer/memory/formatting audit fixes (BCL-15..21, BCL-25, BCL-26, BCL-52..55).
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

class Program
{
    static void Try(string name, Func<object> f)
    {
        try { Console.WriteLine($"{name}: {f() ?? "<null>"}"); }
        catch (Exception e)
        {
            string param = e is ArgumentException ae && ae.ParamName != null ? $" param={ae.ParamName}" : "";
            Console.WriteLine($"{name}: {e.GetType().Name}: {e.Message}{param}");
        }
    }

    static void ShowSplit(string label, ReadOnlySpan<char> s, int cap, char sep, StringSplitOptions opt)
    {
        Span<Range> r = stackalloc Range[cap];
        int n = s.Split(r, sep, opt);
        var parts = new string[n];
        for (int i = 0; i < n; i++) parts[i] = "'" + s[r[i]].ToString() + "'";
        Console.WriteLine($"SplitC {label}: {n} [{string.Join(", ", parts)}]");
    }

    static void ShowSplitS(string label, ReadOnlySpan<char> s, int cap, string sep, StringSplitOptions opt)
    {
        Span<Range> r = stackalloc Range[cap];
        int n = s.Split(r, sep.AsSpan(), opt);
        var parts = new string[n];
        for (int i = 0; i < n; i++) parts[i] = "'" + s[r[i]].ToString() + "'";
        Console.WriteLine($"SplitS {label}: {n} [{string.Join(", ", parts)}]");
    }

    sealed class MinValueComparer : IComparer<int>
    {
        public int Compare(int x, int y) => x < y ? int.MinValue : x > y ? 1 : 0;
    }

    sealed class NullableMinValueComparer : IComparer<int?>
    {
        public int Compare(int? x, int? y) => x < y ? int.MinValue : x > y ? 1 : 0;
    }

    sealed class BadSpanFormattable : ISpanFormattable
    {
        private readonly int _written;
        public BadSpanFormattable(int written) => _written = written;
        public string ToString(string format, IFormatProvider formatProvider) => "fallback";
        public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider provider)
        {
            charsWritten = _written;
            return true;
        }
    }

    static void Main()
    {
        // BCL-15: MemoryExtensions.Split final-slot trimming and separator stripping
        ShowSplit("1 comma RT", "  ,  ", 1, ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ShowSplit("1 comma R", "  ,  ", 1, ',', StringSplitOptions.RemoveEmptyEntries);
        ShowSplit("1 comma T", "  ,  ", 1, ',', StringSplitOptions.TrimEntries);
        ShowSplit("1 trailing T", "abc  ", 1, ',', StringSplitOptions.TrimEntries);
        ShowSplit("1 ws RT", "   ", 1, ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ShowSplit("2 a,,ws RT", "a,,  ", 2, ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ShowSplit("2 a, ,b, RT", "a, ,b, ", 2, ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ShowSplit("2 a,,, R", "a,,,", 2, ',', StringSplitOptions.RemoveEmptyEntries);
        ShowSplit("2 a, , , R", "a, , , ", 2, ',', StringSplitOptions.RemoveEmptyEntries);
        ShowSplitS("1 :: RT", "  ::  ", 1, "::", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ShowSplitS("2 a:::: RT", "a::::  ", 2, "::", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ShowSplitS("2 a:: :: RT", "a:: :: ", 2, "::", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ShowSplitS("1 emptySep RT", " a ", 1, "", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ShowSplitS("2 emptySep ws RT", "   ", 2, "", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // BCL-16 (covariant array half): string[] as ReadOnlyMemory<object>
        string[] strs = { "alpha", "beta" };
        ReadOnlyMemory<object> romObj = strs;
        Console.WriteLine($"cov: {MemoryMarshal.TryGetArray(romObj, out var seg)} {seg.Offset} {seg.Count} {seg.Array?.GetType().Name}");
        Console.WriteLine($"covSlice: {MemoryMarshal.TryGetArray(romObj.Slice(1, 1), out var seg2)} {seg2.Offset} {seg2.Count}");

        // BCL-17: StringComparer.Equals(object, object) for non-strings
        Console.WriteLine($"eq42: {StringComparer.Ordinal.Equals((object)42, (object)42)}");
        Console.WriteLine($"eq42s: {StringComparer.Ordinal.Equals((object)42, "42")}");
        Console.WriteLine($"eqNull: {StringComparer.Ordinal.Equals((object)null, (object)42)}");
        Console.WriteLine($"eqBothNull: {StringComparer.Ordinal.Equals((object)null, (object)null)}");

        // BCL-18: StringComparer.Create validates CompareOptions
        Try("sc Ordinal", () => StringComparer.Create(CultureInfo.InvariantCulture, CompareOptions.Ordinal));
        Try("sc OrdinalIC", () => StringComparer.Create(CultureInfo.InvariantCulture, CompareOptions.OrdinalIgnoreCase));
        Try("sc bad", () => StringComparer.Create(CultureInfo.InvariantCulture, (CompareOptions)0x10000));
        Try("sc Numeric", () => StringComparer.Create(CultureInfo.InvariantCulture, CompareOptions.NumericOrdering) != null);

        // BCL-19: MemoryExtensions.Min/Max when Compare returns int.MinValue
        int[] vals = { 1, 5, 3 };
        Console.WriteLine($"maxMinVal: {MemoryExtensions.Max(vals.AsSpan(), new MinValueComparer())}");
        Console.WriteLine($"minMinVal: {MemoryExtensions.Min(vals.AsSpan(), new MinValueComparer())}");
        int?[] nvals = { 1, 5 };
        Console.WriteLine($"nmaxMinVal: {MemoryExtensions.Max(nvals.AsSpan(), new NullableMinValueComparer())}");

        // BCL-20: Comparer<T>.Create(null)
        Try("comparerNull", () => Comparer<int>.Create(null));

        // BCL-21: RuntimeInformation.IsOSPlatform(default)
        Try("isOsDefault", () => RuntimeInformation.IsOSPlatform(default));

        // BCL-25: string.Format null args validation
        Try("fmtHelloNull", () => string.Format("hello", (object[])null));
        Try("fmtItemNull", () => string.Format("{0}", (object[])null));
        Try("fmtNullNull", () => string.Format(null, (object[])null));
        Try("fmtProvNull", () => string.Format(CultureInfo.InvariantCulture, "hello", (object[])null));

        // BCL-26: IntPtr.ToString width-aware formatting (portable output for 32-bit/64-bit)
        nint neg = -1;
        Console.WriteLine($"nintHexLen: {neg.ToString("X").Length == nint.Size * 2}");
        Console.WriteLine($"nintFmt: {((nint)0x1A2B).ToString("X4", CultureInfo.InvariantCulture)}");
        Console.WriteLine($"nintProv: {((nint)(-42)).ToString(CultureInfo.InvariantCulture)}");

        // BCL-52: MemoryExtensions.Overlaps
        int[] buf = { 1, 2, 3, 4, 5 };
        Console.WriteLine($"ov1: {buf.AsSpan(0, 3).Overlaps(buf.AsSpan(2, 3))}");
        Console.WriteLine($"ov2: {buf.AsSpan(0, 2).Overlaps(buf.AsSpan(2, 3))}");
        Console.WriteLine($"ov3: {buf.AsSpan(2, 3).Overlaps(buf.AsSpan(0, 3), out int off)} {off}");

        // BCL-53: OperatingSystem(PlatformID.Other, ...).VersionString
        Console.WriteLine($"osOther: '{new OperatingSystem(PlatformID.Other, new Version(1, 0)).VersionString}'");

        // BCL-54: MemoryExtensions.Sort(keys, items) mismatch wording
        Try("sortMismatch", () => { MemoryExtensions.Sort(new int[2].AsSpan(), new int[1].AsSpan()); return "ok"; });

        // BCL-55: bad charsWritten from ISpanFormattable.TryFormat
        Try("badWrittenNeg", () => string.Format("{0}", new BadSpanFormattable(-1)));
        Try("badWrittenBig", () => string.Format("{0}", new BadSpanFormattable(10000)));
    }
}
