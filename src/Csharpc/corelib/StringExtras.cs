// Static System.String members that need generics (the rest of string is src/runtime/strings.c intrinsics).
#nullable disable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace CsharpcCoreLib
{
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
    internal sealed class ShadowMembersAttribute : Attribute
    {
        public ShadowMembersAttribute(string name) { }
    }

    /// <summary>Formatting of `params ReadOnlySpan&lt;object&gt;` arguments that aren't literal lists (FunctionCodeGen.Spans.cs).</summary>
    internal static class ParamsSpans
    {
        public static string[] ToStrings(object[] values)
        {
            var strings = new string[values.Length];
            for (int i = 0; i < values.Length; i++) strings[i] = values[i]?.ToString() ?? "";
            return strings;
        }
    }

    [ShadowMembers("System.String")]
    internal static class StringExtras
    {
        [ShadowInstance] public static string ToString(string value, IFormatProvider provider) => value;
        // string.Intern / IsInterned as NativeAOT has them (#103; NativeAOT is the drop-in target where it and the JIT differ): a table
        // only Intern fills. Literals are not in it until interned (the JIT interns every literal up front), and Intern returns the
        // first string interned with that value, so Intern(new string("ab")) is not the literal "ab" unless the literal came first.
        // The table starts with string.Empty in it, as NativeAOT's does: IsInterned("") is string.Empty before anything was interned.
        private static readonly object s_internLock = new object();
        private static Dictionary<string, string> s_interned;

        private static Dictionary<string, string> InternTable() => s_interned ??= new Dictionary<string, string> { [string.Empty] = string.Empty };

        public static string Intern(string str)
        {
            if (str == null) throw new ArgumentNullException("str");
            lock (s_internLock)
            {
                var table = InternTable();
                if (!table.TryGetValue(str, out string canonical)) table.Add(str, canonical = str);
                return canonical;
            }
        }

        public static string IsInterned(string str)
        {
            if (str == null) throw new ArgumentNullException("str");
            lock (s_internLock) return InternTable().TryGetValue(str, out string canonical) ? canonical : null;
        }

        /// <summary>string.Clone: the string itself (strings are immutable), as .NET's.</summary>
        [ShadowInstance]
        public static object Clone(string s) => s;

        // The internal members of System.String that the framework's own CoreLib IL calls (docs/21-ownership.md, issue #191 part B);
        // the IL front-end resolves them here because the reference pack does not declare them (IlAssembly.ShadowedMember). Not through AsSpan:
        // with MemoryExtensions from the framework IL, AsSpan(string) is the framework's and calls GetRawStringData itself.
        public static void CheckStringComparison(StringComparison comparisonType) => CultureStrings.CheckStringComparison(comparisonType);
        public static System.Globalization.CompareOptions GetCaseCompareOfComparisonCulture(StringComparison comparisonType) => CultureStrings.OptionsFor(comparisonType);
        [ShadowInstance]
        public static ref char GetRawStringData(string s) => ref System.Runtime.CompilerServices.Unsafe.AsRef(in System.Runtime.InteropServices.MemoryMarshal.GetReference(CoreIntrinsics.StringChars(s)));
        [ShadowInstance]
        public static ref ushort GetRawStringDataAsUInt16(string s) => ref System.Runtime.CompilerServices.Unsafe.As<char, ushort>(ref GetRawStringData(s));
        [ShadowInstance]
        public static ref byte GetRawStringDataAsUInt8(string s) => ref System.Runtime.CompilerServices.Unsafe.As<char, byte>(ref GetRawStringData(s));
        [ShadowInstance]
        public static string ToUpperOrdinal(string s) => OrdinalCasing.ToUpperOrdinal(s);

        /// <summary>string.GetHashCodeOrdinalIgnoreCase (CompareInfo.GetHashCode with OrdinalIgnoreCase, #426): StringComparer.OrdinalIgnoreCase's hash of the same text.</summary>
        public static int GetHashCodeOrdinalIgnoreCase(ReadOnlySpan<char> value) => OrdinalCasing.GetHashCodeOrdinalIgnoreCase(value);

        /// <summary>string.TryGetSpan: the slice when the range is inside the string (CompareInfo's IL, #426).</summary>
        [ShadowInstance]
        public static bool TryGetSpan(string s, int startIndex, int count, out ReadOnlySpan<char> slice)
        {
            if ((uint)startIndex > (uint)s.Length || (uint)count > (uint)(s.Length - startIndex))
            {
                slice = default;
                return false;
            }
            slice = s.AsSpan(startIndex, count);
            return true;
        }

        /// <summary>A string of <paramref name="length"/> chars whose contents are not initialized (the caller fills them before the string escapes).</summary>
        public static string FastAllocateString(nint length) => CoreIntrinsics.FastAllocateString((int)length);

        /// <summary>The hash string.GetHashCode() gives the same characters.</summary>
        public static int GetHashCode(ReadOnlySpan<char> value) => OrdinalCasing.GetHashCode(value);

        /// <summary>CoreLib-internal: a one- or two-char string (Rune.ToString of a BMP or supplementary scalar).</summary>
        public static string CreateFromChar(char c) => new string(c, 1);

        public static string CreateFromChar(char c1, char c2)
        {
            string s = CoreIntrinsics.FastAllocateString(2);
            Span<char> chars = CoreIntrinsics.StringChars(s);
            chars[0] = c1;
            chars[1] = c2;
            return s;
        }

        /// <summary>CoreLib-internal string.CompareOrdinal over spans (EncodingTable's name lookup): SpanHelpers.SequenceCompareTo, as CoreLib's.</summary>
        public static int CompareOrdinal(ReadOnlySpan<char> strA, ReadOnlySpan<char> strB) => strA.SequenceCompareTo(strB);

        /// <summary>CoreLib-internal: the string an encoding decodes from native bytes (the framework's Encoding.GetString overloads).</summary>
        public static unsafe string CreateStringFromEncoding(byte* bytes, int byteLength, System.Text.Encoding encoding)
        {
            int stringLength = encoding.GetCharCount(bytes, byteLength);
            if (stringLength == 0) return string.Empty;
            string s = CoreIntrinsics.FastAllocateString(stringLength);
            fixed (char* chars = CoreIntrinsics.StringChars(s))
                encoding.GetChars(bytes, byteLength, chars, stringLength);
            return s;
        }

        public static int GetHashCode(ReadOnlySpan<char> value, StringComparison comparisonType)
        {
            if (comparisonType == StringComparison.Ordinal) return OrdinalCasing.GetHashCode(value);
            if (comparisonType == StringComparison.OrdinalIgnoreCase) return OrdinalCasing.GetHashCodeOrdinalIgnoreCase(value);
            return CultureStrings.CompareInfoFor(comparisonType).GetHashCode(value, CultureStrings.OptionsFor(comparisonType));
        }

        [ShadowInstance]
        public static int GetHashCode(string s, StringComparison comparisonType)
        {
            if (s == null) throw new NullReferenceException();
            if (comparisonType == StringComparison.Ordinal) return s.GetHashCode();
            if (comparisonType == StringComparison.OrdinalIgnoreCase) return OrdinalCasing.GetHashCodeOrdinalIgnoreCase(s.AsSpan());
            return CultureStrings.CompareInfoFor(comparisonType).GetHashCode(s, CultureStrings.OptionsFor(comparisonType));
        }

        // ReplaceLineEndings, Join, Concat over sequences and spans, Compare, Create and Format over a CompositeFormat: String's own IL
        // (src/Csharpc/upstream-types/System.String.txt).

        // string.Format with an IFormatProvider (the provider-less forms are codegen intrinsics).
        public static string Format(IFormatProvider provider, string format, object arg0) =>
            Number.FormatCompositeCore(provider, format, 1, arg0, null, null, default);
        public static string Format(IFormatProvider provider, string format, object arg0, object arg1) =>
            Number.FormatCompositeCore(provider, format, 2, arg0, arg1, null, default);
        public static string Format(IFormatProvider provider, string format, object arg0, object arg1, object arg2) =>
            Number.FormatCompositeCore(provider, format, 3, arg0, arg1, arg2, default);
        public static string Format(IFormatProvider provider, string format, params object[] args)
        {
            if (args == null) throw new ArgumentNullException(format == null ? "format" : "args");
            return Number.FormatCompositeWith(provider, format, args);
        }
        public static string Format(IFormatProvider provider, string format, params ReadOnlySpan<object> args) =>
            Number.FormatCompositeSpanWith(provider, format, args);
    }
}

namespace CsharpcCoreLib
{
    [ShadowMembers("System.Double")]
    internal static class DoubleExtras
    {
        public static bool IsNaN(double d) => d != d;
        public static bool IsInfinity(double d) => d == double.PositiveInfinity || d == double.NegativeInfinity;
        public static bool IsPositiveInfinity(double d) => d == double.PositiveInfinity;
        public static bool IsNegativeInfinity(double d) => d == double.NegativeInfinity;
        public static bool IsFinite(double d) => d == d && !IsInfinity(d);
    }

    [ShadowMembers("System.Boolean")]
    internal static class BooleanExtras
    {
        [ShadowInstance] public static string ToString(bool value, IFormatProvider provider) => value ? "True" : "False";

        // .NET: "True"/"False" in any case, ignoring leading/trailing white space and NUL characters.
        public static bool TryParse(string value, out bool result)
        {
            if (value == null) { result = false; return false; }
            return TryParse(value.AsSpan(), out result);
        }

        public static bool TryParse(ReadOnlySpan<char> value, out bool result)
        {
            var start = 0;
            var end = value.Length;
            while (start < end && (char.IsWhiteSpace(value[start]) || value[start] == '\0')) start++;
            while (end > start && (char.IsWhiteSpace(value[end - 1]) || value[end - 1] == '\0')) end--;
            var trimmed = value.Slice(start, end - start);
            if (IsWord(trimmed, "true")) { result = true; return true; }
            if (IsWord(trimmed, "false")) { result = false; return true; }
            result = false;
            return false;
        }

        // OrdinalIgnoreCase against an ASCII word without 'i' (no non-ASCII char upper-cases into one).
        private static bool IsWord(ReadOnlySpan<char> text, string lower)
        {
            if (text.Length != lower.Length) return false;
            for (var i = 0; i < text.Length; i++)
                if ((text[i] | 0x20) != lower[i]) return false;
            return true;
        }
    }

    [ShadowMembers("System.Single")]
    internal static class SingleExtras
    {
        public static bool IsNaN(float f) => f != f;
        public static bool IsInfinity(float f) => f == float.PositiveInfinity || f == float.NegativeInfinity;
        public static bool IsPositiveInfinity(float f) => f == float.PositiveInfinity;
        public static bool IsNegativeInfinity(float f) => f == float.NegativeInfinity;
        public static bool IsFinite(float f) => f == f && !IsInfinity(f);
    }

    [ShadowMembers("System.Math")]
    internal static class MathExtras
    {
        public static (nuint Quotient, nuint Remainder) DivRem(nuint left, nuint right)
        {
            nuint quotient = left / right;
            return (quotient, left - quotient * right);
        }

        public static (nint Quotient, nint Remainder) DivRem(nint left, nint right)
        {
            if (right == -1 && left == unchecked((nint)((nuint)1 << (IntPtr.Size * 8 - 1)))) throw new OverflowException("Arithmetic operation resulted in an overflow.");
            nint quotient = left / right;
            return (quotient, left - quotient * right);
        }

        /// <summary>The high 64 bits of the 128-bit product; the low ones through <paramref name="low"/>.</summary>
        public static ulong BigMul(ulong a, ulong b, out ulong low) => CoreDebug.BigMul(a, b, out low);

        public static UInt128 BigMul(ulong a, ulong b)
        {
            ulong high = CoreDebug.BigMul(a, b, out ulong low);
            return new UInt128(high, low);
        }

        public static long BigMul(long a, long b, out long low)
        {
            ulong high = CoreDebug.BigMul((ulong)a, (ulong)b, out ulong ulow);
            low = (long)ulow;
            // Signed correction of the unsigned product (as .NET's Math.BigMul(long, long, out long)).
            return (long)high - ((a >> 63) & b) - ((b >> 63) & a);
        }

        public static Int128 BigMul(long a, long b)
        {
            long high = BigMul(a, b, out long low);
            return new Int128((ulong)high, (ulong)low);
        }

        public static (int Quotient, int Remainder) DivRem(int left, int right)
        {
            int quotient = left / right;
            return (quotient, left - (quotient * right));
        }

        public static (long Quotient, long Remainder) DivRem(long left, long right)
        {
            long quotient = left / right;
            return (quotient, left - (quotient * right));
        }

        public static (uint Quotient, uint Remainder) DivRem(uint left, uint right)
        {
            uint quotient = left / right;
            return (quotient, left - (quotient * right));
        }

        public static (ulong Quotient, ulong Remainder) DivRem(ulong left, ulong right)
        {
            ulong quotient = left / right;
            return (quotient, left - (quotient * right));
        }

        public static (byte Quotient, byte Remainder) DivRem(byte left, byte right)
        {
            byte quotient = (byte)(left / right);
            return (quotient, (byte)(left - (quotient * right)));
        }

        public static (ushort Quotient, ushort Remainder) DivRem(ushort left, ushort right)
        {
            ushort quotient = (ushort)(left / right);
            return (quotient, (ushort)(left - (quotient * right)));
        }

        public static (short Quotient, short Remainder) DivRem(short left, short right)
        {
            short quotient = (short)(left / right);
            return (quotient, (short)(left - (quotient * right)));
        }

        public static (sbyte Quotient, sbyte Remainder) DivRem(sbyte left, sbyte right)
        {
            sbyte quotient = (sbyte)(left / right);
            return (quotient, (sbyte)(left - (quotient * right)));
        }

        public static long DivRem(long a, long b, out long result)
        {
            long quotient = a / b;
            result = a - (quotient * b);
            return quotient;
        }
    }
}

namespace CsharpcCoreLib
{
    using System;
    using System.Collections.Generic;

    // .NET 11's span aggregates. With C# 14 first-class span conversions, `array.Min()` / `array.Max()`
    // bind to these instead of System.Linq.Enumerable.
    [ShadowMembers("System.MemoryExtensions")]
    internal static class MemoryExtensionsExtras
    {
        /// <summary>.NET's MemoryExtensions.Split: up to destination.Length ranges, the last one holding the rest.</summary>
        public static int Split(ReadOnlySpan<char> source, Span<Range> destination, char separator, StringSplitOptions options = StringSplitOptions.None)
        {
            if ((options & ~(StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) != 0)
                throw new ArgumentException("Value of flags is invalid.", "options");
            if (destination.IsEmpty) return 0;
            bool keepEmpty = (options & StringSplitOptions.RemoveEmptyEntries) == 0;
            bool trim = (options & StringSplitOptions.TrimEntries) != 0;
            int count = 0, start = 0;
            while (true)
            {
                if (count == destination.Length - 1)
                {
                    int rs = start, re = source.Length;
                    if (trim)
                    {
                        while (rs < re && char.IsWhiteSpace(source[rs])) rs++;
                        while (re > rs && char.IsWhiteSpace(source[re - 1])) re--;
                    }
                    if (!keepEmpty && destination.Length > 1)
                    {
                        while (rs < re && source[rs] == separator)
                        {
                            rs++;
                            if (trim)
                            {
                                while (rs < re && char.IsWhiteSpace(source[rs])) rs++;
                            }
                        }
                    }
                    if (keepEmpty || re > rs)
                        destination[count++] = new Range(rs, re);
                    break;
                }
                int index = source.Slice(start).IndexOf(separator);
                int end = index < 0 ? source.Length : start + index;
                int s = start, e = end;
                if (trim)
                {
                    while (s < e && char.IsWhiteSpace(source[s])) s++;
                    while (e > s && char.IsWhiteSpace(source[e - 1])) e--;
                }
                if (keepEmpty || e > s)
                {
                    destination[count++] = new Range(s, e);
                    if (count == destination.Length) break;
                }
                if (index < 0) break;
                start = end + 1;
            }
            return count;
        }

        /// <summary>text.AsSpan(range): a null string is an empty span only for the whole range.</summary>
        public static ReadOnlySpan<char> AsSpan(string text, Range range)
        {
            if (text == null)
            {
                if (!range.Equals(Range.All)) throw new ArgumentNullException("text");
                return default;
            }
            // Range.GetOffsetAndLength
            int start = range.Start.GetOffset(text.Length);
            int end = range.End.GetOffset(text.Length);
            if ((uint)end > (uint)text.Length || (uint)start > (uint)end) throw new ArgumentOutOfRangeException("length");
            return text.AsSpan(start, end - start);
        }

        /// <summary>span.Split(separator): the ranges between separators (EnumConverter.ConvertFrom splits flag lists with it).</summary>
        public static SpanSplitEnumeratorImpl<T> Split<T>(ReadOnlySpan<T> source, T separator) where T : IEquatable<T> =>
            new SpanSplitEnumeratorImpl<T>(source, separator, default, false);

        /// <summary>span.Split(separatorSequence): the sequence is one separator.</summary>
        public static SpanSplitEnumeratorImpl<T> Split<T>(ReadOnlySpan<T> source, ReadOnlySpan<T> separator) where T : IEquatable<T> =>
            new SpanSplitEnumeratorImpl<T>(source, default, separator, true);

        /// <summary>span.SplitAny(separators): any single element of separators splits the span.</summary>
        public static SpanSplitEnumeratorImpl<T> SplitAny<T>(ReadOnlySpan<T> source, ReadOnlySpan<T> separators) where T : IEquatable<T> =>
            new SpanSplitEnumeratorImpl<T>(source, separators);

        /// <summary>span.SplitAny(searchValues): any element matched by searchValues splits the span.</summary>
        public static SpanSplitEnumeratorImpl<T> SplitAny<T>(ReadOnlySpan<T> source, System.Buffers.SearchValues<T> separators) where T : IEquatable<T> =>
            new SpanSplitEnumeratorImpl<T>(source, separators);

        /// <summary>The string-separator form (PointConverter splits "10, 20" on the culture's list separator); an empty separator leaves the source whole.</summary>
        public static int Split(ReadOnlySpan<char> source, Span<Range> destination, ReadOnlySpan<char> separator, StringSplitOptions options = StringSplitOptions.None)
        {
            if ((options & ~(StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) != 0)
                throw new ArgumentException("Value of flags is invalid.", "options");
            if (destination.IsEmpty) return 0;
            bool keepEmpty = (options & StringSplitOptions.RemoveEmptyEntries) == 0;
            bool trim = (options & StringSplitOptions.TrimEntries) != 0;
            int count = 0, start = 0;
            while (true)
            {
                if (separator.IsEmpty || count == destination.Length - 1)
                {
                    int rs = start, re = source.Length;
                    if (trim)
                    {
                        while (rs < re && char.IsWhiteSpace(source[rs])) rs++;
                        while (re > rs && char.IsWhiteSpace(source[re - 1])) re--;
                    }
                    if (!keepEmpty && !separator.IsEmpty && destination.Length > 1)
                    {
                        while (rs < re && source.Slice(rs, re - rs).StartsWith(separator))
                        {
                            rs += separator.Length;
                            if (trim)
                            {
                                while (rs < re && char.IsWhiteSpace(source[rs])) rs++;
                            }
                        }
                    }
                    if (keepEmpty || re > rs)
                        destination[count++] = new Range(rs, re);
                    break;
                }
                int index = source.Slice(start).IndexOf(separator);
                int end = index < 0 ? source.Length : start + index;
                int s = start, e = end;
                if (trim)
                {
                    while (s < e && char.IsWhiteSpace(source[s])) s++;
                    while (e > s && char.IsWhiteSpace(source[e - 1])) e--;
                }
                if (keepEmpty || e > s)
                {
                    destination[count++] = new Range(s, e);
                    if (count == destination.Length) break;
                }
                if (index < 0) break;
                start = end + separator.Length;
            }
            return count;
        }

        public static int SequenceCompareTo<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> other) where T : IComparable<T>
        {
            // .NET's SpanHelpers.SequenceCompareTo: chars and bytes return the difference of the first
            // differing elements, then of the lengths; other types their CompareTo.
            if (typeof(T) == typeof(byte))
                return SequenceCompareToBytes(
                    ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(span)), span.Length,
                    ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(other)), other.Length);
            if (typeof(T) == typeof(char))
                return SequenceCompareToChars(
                    ref Unsafe.As<T, char>(ref MemoryMarshal.GetReference(span)), span.Length,
                    ref Unsafe.As<T, char>(ref MemoryMarshal.GetReference(other)), other.Length);
            int n = span.Length < other.Length ? span.Length : other.Length;
            for (int i = 0; i < n; i++)
            {
                int c = CoreIntrinsics.Compare(span[i], other[i]);
                if (c != 0) return c;
            }
            return span.Length.CompareTo(other.Length);
        }

        private static int SequenceCompareToBytes(ref byte first, int firstLength, ref byte second, int secondLength)
        {
            if (Unsafe.AreSame(ref first, ref second)) return firstLength - secondLength;
            nuint n = (nuint)(firstLength < secondLength ? firstLength : secondLength);
            if (n == 0) return firstLength - secondLength;
            int d0 = first - second;
            if (d0 != 0) return d0;
            nuint idx = CommonPrefixBytes(ref first, ref second, n);
            return idx < n ? Unsafe.Add(ref first, idx) - Unsafe.Add(ref second, idx) : firstLength - secondLength;
        }

        private static int SequenceCompareToChars(ref char first, int firstLength, ref char second, int secondLength)
        {
            if (Unsafe.AreSame(ref first, ref second)) return firstLength - secondLength;
            nuint n = (nuint)(firstLength < secondLength ? firstLength : secondLength);
            if (n == 0) return firstLength - secondLength;
            int d0 = first - second;
            if (d0 != 0) return d0;
            nuint byteLen = n * 2;
            nuint matched = CommonPrefixBytes(ref Unsafe.As<char, byte>(ref first), ref Unsafe.As<char, byte>(ref second), byteLen);
            if (matched < byteLen)
            {
                nuint idx = matched >> 1;
                return Unsafe.Add(ref first, idx) - Unsafe.Add(ref second, idx);
            }
            return firstLength - secondLength;
        }

        private static nuint CommonPrefixBytes(ref byte bA, ref byte bB, nuint byteLength)
        {
            if (Vector256.IsHardwareAccelerated && byteLength >= 32)
            {
                nuint offset = 0;
                nuint last = byteLength - 32;
                while (offset < last)
                {
                    Vector256<byte> va = Vector256.LoadUnsafe(ref bA, offset);
                    Vector256<byte> vb = Vector256.LoadUnsafe(ref bB, offset);
                    if (va != vb)
                    {
                        uint diff = ~Vector256.ExtractMostSignificantBits(Vector256.Equals(va, vb));
                        return offset + (nuint)BitOperations.TrailingZeroCount(diff);
                    }
                    offset += 32;
                }
                Vector256<byte> ta = Vector256.LoadUnsafe(ref bA, last);
                Vector256<byte> tb = Vector256.LoadUnsafe(ref bB, last);
                if (ta != tb)
                {
                    uint diff = ~Vector256.ExtractMostSignificantBits(Vector256.Equals(ta, tb));
                    return last + (nuint)BitOperations.TrailingZeroCount(diff);
                }
                return byteLength;
            }
            if (Vector128.IsHardwareAccelerated && byteLength >= 16)
            {
                nuint offset = 0;
                nuint last = byteLength - 16;
                while (offset < last)
                {
                    Vector128<byte> va = Vector128.LoadUnsafe(ref bA, offset);
                    Vector128<byte> vb = Vector128.LoadUnsafe(ref bB, offset);
                    if (va != vb)
                    {
                        uint diff = ~Vector128.ExtractMostSignificantBits(Vector128.Equals(va, vb));
                        return offset + (nuint)BitOperations.TrailingZeroCount(diff);
                    }
                    offset += 16;
                }
                Vector128<byte> ta = Vector128.LoadUnsafe(ref bA, last);
                Vector128<byte> tb = Vector128.LoadUnsafe(ref bB, last);
                if (ta != tb)
                {
                    uint diff = ~Vector128.ExtractMostSignificantBits(Vector128.Equals(ta, tb));
                    return last + (nuint)BitOperations.TrailingZeroCount(diff);
                }
                return byteLength;
            }
            nuint i = 0;
            while (byteLength - i >= 8)
            {
                ulong a = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bA, i));
                ulong b = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bB, i));
                if (a != b)
                    return i + (nuint)(BitOperations.TrailingZeroCount(a ^ b) >> 3);
                i += 8;
            }
            for (; i < byteLength; i++)
                if (Unsafe.Add(ref bA, i) != Unsafe.Add(ref bB, i)) return i;
            return byteLength;
        }

        public static int LastIndexOfAnyExcept<T>(ReadOnlySpan<T> span, T value) where T : IEquatable<T>
        {
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(char)) return SpanSearch.LastIndexOfAny(span, value, value, value, true);
            for (int i = span.Length - 1; i >= 0; i--)
                if (!CoreIntrinsics.AreEqual(span[i], value)) return i;
            return -1;
        }

        public static bool ContainsAnyExcept<T>(ReadOnlySpan<T> span, T value) where T : IEquatable<T>
        {
            for (int i = 0; i < span.Length; i++)
                if (!CoreIntrinsics.AreEqual(span[i], value)) return true;
            return false;
        }

        public static bool ContainsAny<T>(ReadOnlySpan<T> span, T value0, T value1) where T : IEquatable<T>
        {
            for (int i = 0; i < span.Length; i++)
                if (CoreIntrinsics.AreEqual(span[i], value0) || CoreIntrinsics.AreEqual(span[i], value1)) return true;
            return false;
        }

        public static bool ContainsAny<T>(Span<T> span, T value0, T value1) where T : IEquatable<T> => ContainsAny((ReadOnlySpan<T>)span, value0, value1);
        public static bool ContainsAny<T>(Span<T> span, T value0, T value1, T value2) where T : IEquatable<T> => ContainsAny((ReadOnlySpan<T>)span, value0, value1, value2);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Equals(ReadOnlySpan<char> span, ReadOnlySpan<char> other, StringComparison comparisonType)
        {
            if (comparisonType == StringComparison.Ordinal)
                return EqualsOrdinal(span, other);
            if (comparisonType == StringComparison.OrdinalIgnoreCase)
                return EqualsOrdinalIgnoreCase(span, other);
            return EqualsCulture(span, other, comparisonType);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool EqualsOrdinal(ReadOnlySpan<char> span, ReadOnlySpan<char> other) =>
            span.Length == other.Length && span.SequenceEqual(other);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool EqualsOrdinalIgnoreCase(ReadOnlySpan<char> span, ReadOnlySpan<char> other) =>
            span.Length == other.Length && EqualsOrdinalIgnoreCaseCore(span, other);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool EqualsCulture(ReadOnlySpan<char> span, ReadOnlySpan<char> other, StringComparison comparisonType) =>
            CultureStrings.CompareInfoFor(comparisonType).Compare(span, other, CultureStrings.OptionsFor(comparisonType)) == 0;

        public static T Min<T>(ReadOnlySpan<T> span) => MinMax(span, null, 1);
        public static T Max<T>(ReadOnlySpan<T> span) => MinMax(span, null, -1);
        public static T Min<T>(ReadOnlySpan<T> span, IComparer<T> comparer) => MinMax(span, comparer, 1);
        public static T Max<T>(ReadOnlySpan<T> span, IComparer<T> comparer) => MinMax(span, comparer, -1);

        private static T MinMax<T>(ReadOnlySpan<T> span, IComparer<T> comparer, int sign)
        {
            T best = default(T);
            if (best == null)
            {
                // Reference and nullable types (.NET's MemoryExtensions.MinMax): nulls are skipped; an empty or
                // all-null span gives null.
                int i = 0;
                for (; i < span.Length; i++)
                {
                    best = span[i];
                    if (best != null) { i++; break; }
                }
                for (; i < span.Length; i++)
                {
                    T next = span[i];
                    if (next != null)
                    {
                        int c = comparer != null ? comparer.Compare(best, next) : CoreIntrinsics.Compare(best, next);
                        if (sign > 0 ? c > 0 : c < 0) best = next;
                    }
                }
                return best;
            }
            // MemoryExtensions' wording ends with a period (Enumerable's doesn't).
            if (span.Length == 0) throw new InvalidOperationException("Sequence contains no elements.");
            if (comparer == null && RuntimeSpans.TryMinMaxPrimitive(span, sign < 0, out best)) return best; // vector reductions, same answer
            best = span[0];
            for (int i = 1; i < span.Length; i++)
            {
                T v = span[i];
                int c = comparer != null ? comparer.Compare(best, v) : CoreIntrinsics.Compare(best, v);
                if (sign > 0 ? c > 0 : c < 0) best = v;
            }
            return best;
        }

        public static int Count<T>(ReadOnlySpan<T> span, T value)
        {
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(sbyte) || typeof(T) == typeof(char) || typeof(T) == typeof(ushort) || typeof(T) == typeof(short) || typeof(T) == typeof(int) || typeof(T) == typeof(uint))
                return SpanSearch.Count(span, value);
            int n = 0;
            for (int i = 0; i < span.Length; i++) if (CoreIntrinsics.AreEqual(span[i], value)) n++;
            return n;
        }

        public static int Count<T>(Span<T> span, T value) => Count((ReadOnlySpan<T>)span, value);

        public static int Count<T>(ReadOnlySpan<T> span, T value, IEqualityComparer<T> comparer)
        {
            if (comparer == null) return Count(span, value);
            int n = 0;
            for (int i = 0; i < span.Length; i++)
                if (comparer.Equals(span[i], value)) n++;
            return n;
        }

        public static int Count<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> value) where T : IEquatable<T>
        {
            if (value.IsEmpty) return 0;
            if (value.Length == 1) return Count(span, value[0]);
            int n = 0;
            int i = 0;
            while (i <= span.Length - value.Length)
            {
                int idx = span.Slice(i).IndexOf(value);
                if (idx < 0) break;
                n++;
                i += idx + value.Length;
            }
            return n;
        }

        public static int Count<T>(Span<T> span, ReadOnlySpan<T> value) where T : IEquatable<T> => Count((ReadOnlySpan<T>)span, value);

        // Searching. Element equality is EqualityComparer<T>.Default's (IEquatable<T>), ranges compare with
        // Comparer<T>.Default (IComparable<T>), as in .NET.
        public static int IndexOfAny<T>(ReadOnlySpan<T> span, T value0, T value1)
        {
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(char)) return SpanSearch.IndexOfAny(span, value0, value1, value1, false);
            for (int i = 0; i < span.Length; i++)
                if (CoreIntrinsics.AreEqual(span[i], value0) || CoreIntrinsics.AreEqual(span[i], value1)) return i;
            return -1;
        }

        public static int IndexOfAny<T>(Span<T> span, T value0, T value1) => IndexOfAny((ReadOnlySpan<T>)span, value0, value1);

        public static int IndexOfAny<T>(ReadOnlySpan<T> span, T value0, T value1, T value2)
        {
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(char)) return SpanSearch.IndexOfAny(span, value0, value1, value2, false);
            for (int i = 0; i < span.Length; i++)
                if (CoreIntrinsics.AreEqual(span[i], value0) || CoreIntrinsics.AreEqual(span[i], value1) || CoreIntrinsics.AreEqual(span[i], value2)) return i;
            return -1;
        }

        public static int IndexOfAny<T>(Span<T> span, T value0, T value1, T value2) => IndexOfAny((ReadOnlySpan<T>)span, value0, value1, value2);

        public static int IndexOfAny<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> values)
        {
            if (values.Length == 0) return -1;
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(char))
            {
                if (values.Length == 1) return SpanSearch.IndexOfAny(span, values[0], values[0], values[0], false);
                if (values.Length == 2) return SpanSearch.IndexOfAny(span, values[0], values[1], values[1], false);
                if (values.Length == 3) return SpanSearch.IndexOfAny(span, values[0], values[1], values[2], false);
            }
            for (int i = 0; i < span.Length; i++)
                if (Contains(values, span[i])) return i;
            return -1;
        }

        public static int IndexOfAny<T>(Span<T> span, ReadOnlySpan<T> values) => IndexOfAny((ReadOnlySpan<T>)span, values);

        public static int LastIndexOfAny<T>(Span<T> span, T value0, T value1) => LastIndexOfAny((ReadOnlySpan<T>)span, value0, value1);

        public static int LastIndexOfAny<T>(Span<T> span, T value0, T value1, T value2) => LastIndexOfAny((ReadOnlySpan<T>)span, value0, value1, value2);

        public static int LastIndexOfAny<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> values)
        {
            if (values.Length == 0) return -1;
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(char))
            {
                if (values.Length == 1) return SpanSearch.LastIndexOfAny(span, values[0], values[0], values[0], false);
                if (values.Length == 2) return SpanSearch.LastIndexOfAny(span, values[0], values[1], values[1], false);
                if (values.Length == 3) return SpanSearch.LastIndexOfAny(span, values[0], values[1], values[2], false);
            }
            for (int i = span.Length - 1; i >= 0; i--)
                if (Contains(values, span[i])) return i;
            return -1;
        }

        public static int LastIndexOfAny<T>(Span<T> span, ReadOnlySpan<T> values) => LastIndexOfAny((ReadOnlySpan<T>)span, values);

        public static int IndexOfAnyExcept<T>(ReadOnlySpan<T> span, T value)
        {
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(char)) return SpanSearch.IndexOfAny(span, value, value, value, true);
            for (int i = 0; i < span.Length; i++)
                if (!CoreIntrinsics.AreEqual(span[i], value)) return i;
            return -1;
        }

        public static int IndexOfAnyExcept<T>(Span<T> span, T value) => IndexOfAnyExcept((ReadOnlySpan<T>)span, value);

        public static int IndexOfAnyExcept<T>(ReadOnlySpan<T> span, T value0, T value1)
        {
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(char)) return SpanSearch.IndexOfAny(span, value0, value1, value1, true);
            for (int i = 0; i < span.Length; i++)
                if (!CoreIntrinsics.AreEqual(span[i], value0) && !CoreIntrinsics.AreEqual(span[i], value1)) return i;
            return -1;
        }

        public static int IndexOfAnyExcept<T>(Span<T> span, T value0, T value1) => IndexOfAnyExcept((ReadOnlySpan<T>)span, value0, value1);

        public static int IndexOfAnyExcept<T>(ReadOnlySpan<T> span, T value0, T value1, T value2)
        {
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(char)) return SpanSearch.IndexOfAny(span, value0, value1, value2, true);
            for (int i = 0; i < span.Length; i++)
                if (!CoreIntrinsics.AreEqual(span[i], value0) && !CoreIntrinsics.AreEqual(span[i], value1) && !CoreIntrinsics.AreEqual(span[i], value2)) return i;
            return -1;
        }

        public static int IndexOfAnyExcept<T>(Span<T> span, T value0, T value1, T value2) => IndexOfAnyExcept((ReadOnlySpan<T>)span, value0, value1, value2);

        public static int IndexOfAnyExcept<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> values)
        {
            if (values.Length == 0) return span.Length > 0 ? 0 : -1;
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(char))
            {
                if (values.Length == 1) return SpanSearch.IndexOfAny(span, values[0], values[0], values[0], true);
                if (values.Length == 2) return SpanSearch.IndexOfAny(span, values[0], values[1], values[1], true);
                if (values.Length == 3) return SpanSearch.IndexOfAny(span, values[0], values[1], values[2], true);
            }
            for (int i = 0; i < span.Length; i++)
                if (!Contains(values, span[i])) return i;
            return -1;
        }

        public static int IndexOfAnyExcept<T>(Span<T> span, ReadOnlySpan<T> values) => IndexOfAnyExcept((ReadOnlySpan<T>)span, values);

        public static int LastIndexOfAnyExcept<T>(Span<T> span, T value) where T : IEquatable<T> => LastIndexOfAnyExcept((ReadOnlySpan<T>)span, value);

        public static int LastIndexOfAnyExcept<T>(ReadOnlySpan<T> span, T value0, T value1)
        {
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(char)) return SpanSearch.LastIndexOfAny(span, value0, value1, value1, true);
            for (int i = span.Length - 1; i >= 0; i--)
                if (!CoreIntrinsics.AreEqual(span[i], value0) && !CoreIntrinsics.AreEqual(span[i], value1)) return i;
            return -1;
        }

        public static int LastIndexOfAnyExcept<T>(Span<T> span, T value0, T value1) => LastIndexOfAnyExcept((ReadOnlySpan<T>)span, value0, value1);

        public static int LastIndexOfAnyExcept<T>(ReadOnlySpan<T> span, T value0, T value1, T value2)
        {
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(char)) return SpanSearch.LastIndexOfAny(span, value0, value1, value2, true);
            for (int i = span.Length - 1; i >= 0; i--)
                if (!CoreIntrinsics.AreEqual(span[i], value0) && !CoreIntrinsics.AreEqual(span[i], value1) && !CoreIntrinsics.AreEqual(span[i], value2)) return i;
            return -1;
        }

        public static int LastIndexOfAnyExcept<T>(Span<T> span, T value0, T value1, T value2) => LastIndexOfAnyExcept((ReadOnlySpan<T>)span, value0, value1, value2);

        public static int LastIndexOfAnyExcept<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> values)
        {
            if (values.Length == 0) return span.Length - 1;
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(char))
            {
                if (values.Length == 1) return SpanSearch.LastIndexOfAny(span, values[0], values[0], values[0], true);
                if (values.Length == 2) return SpanSearch.LastIndexOfAny(span, values[0], values[1], values[1], true);
                if (values.Length == 3) return SpanSearch.LastIndexOfAny(span, values[0], values[1], values[2], true);
            }
            for (int i = span.Length - 1; i >= 0; i--)
                if (!Contains(values, span[i])) return i;
            return -1;
        }

        public static int LastIndexOfAnyExcept<T>(Span<T> span, ReadOnlySpan<T> values) => LastIndexOfAnyExcept((ReadOnlySpan<T>)span, values);

        public static int IndexOfAnyInRange<T>(ReadOnlySpan<T> span, T lowInclusive, T highInclusive)
        {
            if (span.IsEmpty) return -1;
            if (TryIndexOfAnyInRangeFast(span, lowInclusive, highInclusive, except: false, out int index)) return index;
            for (int i = 0; i < span.Length; i++)
                if (CoreIntrinsics.Compare(span[i], lowInclusive) >= 0 && CoreIntrinsics.Compare(span[i], highInclusive) <= 0) return i;
            return -1;
        }

        public static int IndexOfAnyInRange<T>(Span<T> span, T lowInclusive, T highInclusive) => IndexOfAnyInRange((ReadOnlySpan<T>)span, lowInclusive, highInclusive);

        public static int IndexOfAnyExceptInRange<T>(ReadOnlySpan<T> span, T lowInclusive, T highInclusive)
        {
            if (span.IsEmpty) return -1;
            if (TryIndexOfAnyInRangeFast(span, lowInclusive, highInclusive, except: true, out int index)) return index;
            for (int i = 0; i < span.Length; i++)
                if (CoreIntrinsics.Compare(span[i], lowInclusive) < 0 || CoreIntrinsics.Compare(span[i], highInclusive) > 0) return i;
            return -1;
        }

        public static int IndexOfAnyExceptInRange<T>(Span<T> span, T lowInclusive, T highInclusive) => IndexOfAnyExceptInRange((ReadOnlySpan<T>)span, lowInclusive, highInclusive);

        private static bool TryIndexOfAnyInRangeFast<T>(ReadOnlySpan<T> span, T lowInclusive, T highInclusive, bool except, out int index)
        {
            nuint length = (nuint)(uint)span.Length;
            ref T r = ref MemoryMarshal.GetReference(span);
            if (typeof(T) == typeof(byte))
            {
                byte lo = Unsafe.As<T, byte>(ref lowInclusive), hi = Unsafe.As<T, byte>(ref highInclusive);
                if (lo > hi) { index = except ? 0 : -1; return true; }
                byte range = unchecked((byte)(hi - lo));
                if (range == byte.MaxValue) { index = except ? -1 : 0; return true; }
                index = IndexOfAnyInRangeU8(ref Unsafe.As<T, byte>(ref r), length, lo, range, except);
                return true;
            }
            if (typeof(T) == typeof(sbyte))
            {
                sbyte lo = Unsafe.As<T, sbyte>(ref lowInclusive), hi = Unsafe.As<T, sbyte>(ref highInclusive);
                if (lo > hi) { index = except ? 0 : -1; return true; }
                byte range = unchecked((byte)((byte)hi - (byte)lo));
                if (range == byte.MaxValue) { index = except ? -1 : 0; return true; }
                index = IndexOfAnyInRangeU8(ref Unsafe.As<T, byte>(ref r), length, (byte)lo, range, except);
                return true;
            }
            if (typeof(T) == typeof(char) || typeof(T) == typeof(ushort))
            {
                ushort lo = Unsafe.As<T, ushort>(ref lowInclusive), hi = Unsafe.As<T, ushort>(ref highInclusive);
                if (lo > hi) { index = except ? 0 : -1; return true; }
                ushort range = unchecked((ushort)(hi - lo));
                if (range == ushort.MaxValue) { index = except ? -1 : 0; return true; }
                index = IndexOfAnyInRangeU16(ref Unsafe.As<T, ushort>(ref r), length, lo, range, except);
                return true;
            }
            if (typeof(T) == typeof(short))
            {
                short lo = Unsafe.As<T, short>(ref lowInclusive), hi = Unsafe.As<T, short>(ref highInclusive);
                if (lo > hi) { index = except ? 0 : -1; return true; }
                ushort range = unchecked((ushort)((ushort)hi - (ushort)lo));
                if (range == ushort.MaxValue) { index = except ? -1 : 0; return true; }
                index = IndexOfAnyInRangeU16(ref Unsafe.As<T, ushort>(ref r), length, (ushort)lo, range, except);
                return true;
            }
            if (typeof(T) == typeof(uint))
            {
                uint lo = Unsafe.As<T, uint>(ref lowInclusive), hi = Unsafe.As<T, uint>(ref highInclusive);
                if (lo > hi) { index = except ? 0 : -1; return true; }
                uint range = unchecked(hi - lo);
                if (range == uint.MaxValue) { index = except ? -1 : 0; return true; }
                index = IndexOfAnyInRangeU32(ref Unsafe.As<T, uint>(ref r), length, lo, range, except);
                return true;
            }
            if (typeof(T) == typeof(int))
            {
                int lo = Unsafe.As<T, int>(ref lowInclusive), hi = Unsafe.As<T, int>(ref highInclusive);
                if (lo > hi) { index = except ? 0 : -1; return true; }
                uint range = unchecked((uint)hi - (uint)lo);
                if (range == uint.MaxValue) { index = except ? -1 : 0; return true; }
                index = IndexOfAnyInRangeU32(ref Unsafe.As<T, uint>(ref r), length, (uint)lo, range, except);
                return true;
            }
            index = -1;
            return false;
        }

        private static int IndexOfAnyInRangeU8(ref byte r, nuint length, byte low, byte range, bool except)
        {
            if (Vector256.IsHardwareAccelerated && length >= 32)
            {
                Vector256<byte> vLow = Vector256.Create(low);
                Vector256<byte> vRange = Vector256.Create(range);
                nuint last = length - 32;
                nuint i = 0;
                if (!except)
                {
                    while (i < last)
                    {
                        Vector256<byte> mask = Vector256.LessThanOrEqual(Vector256.LoadUnsafe(ref r, i) - vLow, vRange);
                        if (mask != Vector256<byte>.Zero)
                            return (int)(i + (nuint)BitOperations.TrailingZeroCount(Vector256.ExtractMostSignificantBits(mask)));
                        i += 32;
                    }
                    Vector256<byte> tail = Vector256.LessThanOrEqual(Vector256.LoadUnsafe(ref r, last) - vLow, vRange);
                    if (tail != Vector256<byte>.Zero)
                        return (int)(last + (nuint)BitOperations.TrailingZeroCount(Vector256.ExtractMostSignificantBits(tail)));
                }
                else
                {
                    while (i < last)
                    {
                        Vector256<byte> mask = Vector256.GreaterThan(Vector256.LoadUnsafe(ref r, i) - vLow, vRange);
                        if (mask != Vector256<byte>.Zero)
                            return (int)(i + (nuint)BitOperations.TrailingZeroCount(Vector256.ExtractMostSignificantBits(mask)));
                        i += 32;
                    }
                    Vector256<byte> tail = Vector256.GreaterThan(Vector256.LoadUnsafe(ref r, last) - vLow, vRange);
                    if (tail != Vector256<byte>.Zero)
                        return (int)(last + (nuint)BitOperations.TrailingZeroCount(Vector256.ExtractMostSignificantBits(tail)));
                }
                return -1;
            }
            if (Vector128.IsHardwareAccelerated && length >= 16)
            {
                Vector128<byte> vLow = Vector128.Create(low);
                Vector128<byte> vRange = Vector128.Create(range);
                nuint last = length - 16;
                nuint i = 0;
                if (!except)
                {
                    while (i < last)
                    {
                        Vector128<byte> mask = Vector128.LessThanOrEqual(Vector128.LoadUnsafe(ref r, i) - vLow, vRange);
                        if (mask != Vector128<byte>.Zero)
                            return (int)(i + (nuint)BitOperations.TrailingZeroCount(Vector128.ExtractMostSignificantBits(mask)));
                        i += 16;
                    }
                    Vector128<byte> tail = Vector128.LessThanOrEqual(Vector128.LoadUnsafe(ref r, last) - vLow, vRange);
                    if (tail != Vector128<byte>.Zero)
                        return (int)(last + (nuint)BitOperations.TrailingZeroCount(Vector128.ExtractMostSignificantBits(tail)));
                }
                else
                {
                    while (i < last)
                    {
                        Vector128<byte> mask = Vector128.GreaterThan(Vector128.LoadUnsafe(ref r, i) - vLow, vRange);
                        if (mask != Vector128<byte>.Zero)
                            return (int)(i + (nuint)BitOperations.TrailingZeroCount(Vector128.ExtractMostSignificantBits(mask)));
                        i += 16;
                    }
                    Vector128<byte> tail = Vector128.GreaterThan(Vector128.LoadUnsafe(ref r, last) - vLow, vRange);
                    if (tail != Vector128<byte>.Zero)
                        return (int)(last + (nuint)BitOperations.TrailingZeroCount(Vector128.ExtractMostSignificantBits(tail)));
                }
                return -1;
            }
            if (!except)
            {
                for (nuint i = 0; i < length; i++)
                    if (unchecked((byte)(Unsafe.Add(ref r, i) - low)) <= range) return (int)i;
            }
            else
            {
                for (nuint i = 0; i < length; i++)
                    if (unchecked((byte)(Unsafe.Add(ref r, i) - low)) > range) return (int)i;
            }
            return -1;
        }

        private static int IndexOfAnyInRangeU16(ref ushort r, nuint length, ushort low, ushort range, bool except)
        {
            if (Vector256.IsHardwareAccelerated && length >= 16)
            {
                Vector256<ushort> vLow = Vector256.Create(low);
                Vector256<ushort> vRange = Vector256.Create(range);
                nuint last = length - 16;
                nuint i = 0;
                if (!except)
                {
                    while (i < last)
                    {
                        Vector256<ushort> mask = Vector256.LessThanOrEqual(Vector256.LoadUnsafe(ref r, i) - vLow, vRange);
                        if (mask != Vector256<ushort>.Zero)
                            return (int)(i + (nuint)BitOperations.TrailingZeroCount(Vector256.ExtractMostSignificantBits(mask)));
                        i += 16;
                    }
                    Vector256<ushort> tail = Vector256.LessThanOrEqual(Vector256.LoadUnsafe(ref r, last) - vLow, vRange);
                    if (tail != Vector256<ushort>.Zero)
                        return (int)(last + (nuint)BitOperations.TrailingZeroCount(Vector256.ExtractMostSignificantBits(tail)));
                }
                else
                {
                    while (i < last)
                    {
                        Vector256<ushort> mask = Vector256.GreaterThan(Vector256.LoadUnsafe(ref r, i) - vLow, vRange);
                        if (mask != Vector256<ushort>.Zero)
                            return (int)(i + (nuint)BitOperations.TrailingZeroCount(Vector256.ExtractMostSignificantBits(mask)));
                        i += 16;
                    }
                    Vector256<ushort> tail = Vector256.GreaterThan(Vector256.LoadUnsafe(ref r, last) - vLow, vRange);
                    if (tail != Vector256<ushort>.Zero)
                        return (int)(last + (nuint)BitOperations.TrailingZeroCount(Vector256.ExtractMostSignificantBits(tail)));
                }
                return -1;
            }
            if (Vector128.IsHardwareAccelerated && length >= 8)
            {
                Vector128<ushort> vLow = Vector128.Create(low);
                Vector128<ushort> vRange = Vector128.Create(range);
                nuint last = length - 8;
                nuint i = 0;
                if (!except)
                {
                    while (i < last)
                    {
                        Vector128<ushort> mask = Vector128.LessThanOrEqual(Vector128.LoadUnsafe(ref r, i) - vLow, vRange);
                        if (mask != Vector128<ushort>.Zero)
                            return (int)(i + (nuint)BitOperations.TrailingZeroCount(Vector128.ExtractMostSignificantBits(mask)));
                        i += 8;
                    }
                    Vector128<ushort> tail = Vector128.LessThanOrEqual(Vector128.LoadUnsafe(ref r, last) - vLow, vRange);
                    if (tail != Vector128<ushort>.Zero)
                        return (int)(last + (nuint)BitOperations.TrailingZeroCount(Vector128.ExtractMostSignificantBits(tail)));
                }
                else
                {
                    while (i < last)
                    {
                        Vector128<ushort> mask = Vector128.GreaterThan(Vector128.LoadUnsafe(ref r, i) - vLow, vRange);
                        if (mask != Vector128<ushort>.Zero)
                            return (int)(i + (nuint)BitOperations.TrailingZeroCount(Vector128.ExtractMostSignificantBits(mask)));
                        i += 8;
                    }
                    Vector128<ushort> tail = Vector128.GreaterThan(Vector128.LoadUnsafe(ref r, last) - vLow, vRange);
                    if (tail != Vector128<ushort>.Zero)
                        return (int)(last + (nuint)BitOperations.TrailingZeroCount(Vector128.ExtractMostSignificantBits(tail)));
                }
                return -1;
            }
            if (!except)
            {
                for (nuint i = 0; i < length; i++)
                    if (unchecked((ushort)(Unsafe.Add(ref r, i) - low)) <= range) return (int)i;
            }
            else
            {
                for (nuint i = 0; i < length; i++)
                    if (unchecked((ushort)(Unsafe.Add(ref r, i) - low)) > range) return (int)i;
            }
            return -1;
        }

        private static int IndexOfAnyInRangeU32(ref uint r, nuint length, uint low, uint range, bool except)
        {
            if (Vector256.IsHardwareAccelerated && length >= 8)
            {
                Vector256<uint> vLow = Vector256.Create(low);
                Vector256<uint> vRange = Vector256.Create(range);
                nuint last = length - 8;
                nuint i = 0;
                if (!except)
                {
                    while (i < last)
                    {
                        Vector256<uint> mask = Vector256.LessThanOrEqual(Vector256.LoadUnsafe(ref r, i) - vLow, vRange);
                        if (mask != Vector256<uint>.Zero)
                            return (int)(i + (nuint)BitOperations.TrailingZeroCount(Vector256.ExtractMostSignificantBits(mask)));
                        i += 8;
                    }
                    Vector256<uint> tail = Vector256.LessThanOrEqual(Vector256.LoadUnsafe(ref r, last) - vLow, vRange);
                    if (tail != Vector256<uint>.Zero)
                        return (int)(last + (nuint)BitOperations.TrailingZeroCount(Vector256.ExtractMostSignificantBits(tail)));
                }
                else
                {
                    while (i < last)
                    {
                        Vector256<uint> mask = Vector256.GreaterThan(Vector256.LoadUnsafe(ref r, i) - vLow, vRange);
                        if (mask != Vector256<uint>.Zero)
                            return (int)(i + (nuint)BitOperations.TrailingZeroCount(Vector256.ExtractMostSignificantBits(mask)));
                        i += 8;
                    }
                    Vector256<uint> tail = Vector256.GreaterThan(Vector256.LoadUnsafe(ref r, last) - vLow, vRange);
                    if (tail != Vector256<uint>.Zero)
                        return (int)(last + (nuint)BitOperations.TrailingZeroCount(Vector256.ExtractMostSignificantBits(tail)));
                }
                return -1;
            }
            if (Vector128.IsHardwareAccelerated && length >= 4)
            {
                Vector128<uint> vLow = Vector128.Create(low);
                Vector128<uint> vRange = Vector128.Create(range);
                nuint last = length - 4;
                nuint i = 0;
                if (!except)
                {
                    while (i < last)
                    {
                        Vector128<uint> mask = Vector128.LessThanOrEqual(Vector128.LoadUnsafe(ref r, i) - vLow, vRange);
                        if (mask != Vector128<uint>.Zero)
                            return (int)(i + (nuint)BitOperations.TrailingZeroCount(Vector128.ExtractMostSignificantBits(mask)));
                        i += 4;
                    }
                    Vector128<uint> tail = Vector128.LessThanOrEqual(Vector128.LoadUnsafe(ref r, last) - vLow, vRange);
                    if (tail != Vector128<uint>.Zero)
                        return (int)(last + (nuint)BitOperations.TrailingZeroCount(Vector128.ExtractMostSignificantBits(tail)));
                }
                else
                {
                    while (i < last)
                    {
                        Vector128<uint> mask = Vector128.GreaterThan(Vector128.LoadUnsafe(ref r, i) - vLow, vRange);
                        if (mask != Vector128<uint>.Zero)
                            return (int)(i + (nuint)BitOperations.TrailingZeroCount(Vector128.ExtractMostSignificantBits(mask)));
                        i += 4;
                    }
                    Vector128<uint> tail = Vector128.GreaterThan(Vector128.LoadUnsafe(ref r, last) - vLow, vRange);
                    if (tail != Vector128<uint>.Zero)
                        return (int)(last + (nuint)BitOperations.TrailingZeroCount(Vector128.ExtractMostSignificantBits(tail)));
                }
                return -1;
            }
            if (!except)
            {
                for (nuint i = 0; i < length; i++)
                    if (unchecked(Unsafe.Add(ref r, i) - low) <= range) return (int)i;
            }
            else
            {
                for (nuint i = 0; i < length; i++)
                    if (unchecked(Unsafe.Add(ref r, i) - low) > range) return (int)i;
            }
            return -1;
        }

        public static bool ContainsAnyInRange<T>(ReadOnlySpan<T> span, T lowInclusive, T highInclusive) => IndexOfAnyInRange(span, lowInclusive, highInclusive) >= 0;
        public static bool ContainsAnyInRange<T>(Span<T> span, T lowInclusive, T highInclusive) => IndexOfAnyInRange((ReadOnlySpan<T>)span, lowInclusive, highInclusive) >= 0;
        public static bool ContainsAnyExceptInRange<T>(ReadOnlySpan<T> span, T lowInclusive, T highInclusive) => IndexOfAnyExceptInRange(span, lowInclusive, highInclusive) >= 0;
        public static bool ContainsAnyExceptInRange<T>(Span<T> span, T lowInclusive, T highInclusive) => IndexOfAnyExceptInRange((ReadOnlySpan<T>)span, lowInclusive, highInclusive) >= 0;

        public static int LastIndexOfAny<T>(ReadOnlySpan<T> span, T value0, T value1)
        {
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(char)) return SpanSearch.LastIndexOfAny(span, value0, value1, value1, false);
            for (int i = span.Length - 1; i >= 0; i--)
                if (CoreIntrinsics.AreEqual(span[i], value0) || CoreIntrinsics.AreEqual(span[i], value1)) return i;
            return -1;
        }

        public static int LastIndexOfAny<T>(ReadOnlySpan<T> span, T value0, T value1, T value2)
        {
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(char)) return SpanSearch.LastIndexOfAny(span, value0, value1, value2, false);
            for (int i = span.Length - 1; i >= 0; i--)
                if (CoreIntrinsics.AreEqual(span[i], value0) || CoreIntrinsics.AreEqual(span[i], value1) || CoreIntrinsics.AreEqual(span[i], value2)) return i;
            return -1;
        }

        // Trim(span, element): the span without leading/trailing copies of the element.
        public static ReadOnlySpan<T> Trim<T>(ReadOnlySpan<T> span, T trimElement) where T : IEquatable<T> => TrimEnd(TrimStart(span, trimElement), trimElement);

        public static ReadOnlySpan<T> TrimStart<T>(ReadOnlySpan<T> span, T trimElement) where T : IEquatable<T>
        {
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(char))
            {
                int found = SpanSearch.IndexOfAny(span, trimElement, trimElement, trimElement, true);
                return found < 0 ? default : span.Slice(found);
            }
            int start = 0;
            while (start < span.Length && CoreIntrinsics.AreEqual(span[start], trimElement)) start++;
            return span.Slice(start);
        }

        public static ReadOnlySpan<T> TrimEnd<T>(ReadOnlySpan<T> span, T trimElement) where T : IEquatable<T>
        {
            int end = span.Length - 1;
            while (end >= 0 && CoreIntrinsics.AreEqual(span[end], trimElement)) end--;
            return span.Slice(0, end + 1);
        }

        // Trim(span, elements) (MemoryExtensions.Trim.cs): no elements trim nothing — except for the char
        // overloads, where they mean white space.
        public static ReadOnlySpan<T> Trim<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> trimElements) where T : IEquatable<T> =>
            TrimEnd(TrimStart(span, trimElements), trimElements);

        public static ReadOnlySpan<T> TrimStart<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> trimElements) where T : IEquatable<T>
        {
            int start = 0;
            while (start < span.Length && IndexIn(trimElements, span[start])) start++;
            return span.Slice(start);
        }

        public static ReadOnlySpan<T> TrimEnd<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> trimElements) where T : IEquatable<T>
        {
            int end = span.Length - 1;
            while (end >= 0 && IndexIn(trimElements, span[end])) end--;
            return span.Slice(0, end + 1);
        }

        private static bool IndexIn<T>(ReadOnlySpan<T> values, T value)
        {
            for (int i = 0; i < values.Length; i++)
                if (CoreIntrinsics.AreEqual(values[i], value)) return true;
            return false;
        }

        // .NET 11's char overloads: the generic ones' result for one char, without the IEquatable dispatch.
        public static ReadOnlySpan<char> Trim(ReadOnlySpan<char> span, char trimChar) => TrimEnd(TrimStart(span, trimChar), trimChar);

        public static ReadOnlySpan<char> TrimStart(ReadOnlySpan<char> span, char trimChar)
        {
            int found = SpanSearch.IndexOfAny(span, trimChar, trimChar, trimChar, true);
            return found < 0 ? default : span.Slice(found);
        }

        public static ReadOnlySpan<char> TrimEnd(ReadOnlySpan<char> span, char trimChar)
        {
            int end = span.Length - 1;
            while (end >= 0 && span[end] == trimChar) end--;
            return span.Slice(0, end + 1);
        }

        /// <summary>True when every char is white space (an empty span is).</summary>
        public static bool IsWhiteSpace(ReadOnlySpan<char> span)
        {
            for (int i = 0; i < span.Length; i++)
                if (!char.IsWhiteSpace(span[i])) return false;
            return true;
        }

        public static ReadOnlySpan<char> Trim(ReadOnlySpan<char> span, ReadOnlySpan<char> trimChars) =>
            TrimEnd(TrimStart(span, trimChars), trimChars);

        public static ReadOnlySpan<char> TrimStart(ReadOnlySpan<char> span, ReadOnlySpan<char> trimChars)
        {
            int start = 0;
            if (trimChars.IsEmpty)
                while (start < span.Length && char.IsWhiteSpace(span[start])) start++;
            else
                while (start < span.Length && IndexIn(trimChars, span[start])) start++;
            return span.Slice(start);
        }

        public static ReadOnlySpan<char> TrimEnd(ReadOnlySpan<char> span, ReadOnlySpan<char> trimChars)
        {
            int end = span.Length - 1;
            if (trimChars.IsEmpty)
                while (end >= 0 && char.IsWhiteSpace(span[end])) end--;
            else
                while (end >= 0 && IndexIn(trimChars, span[end])) end--;
            return span.Slice(0, end + 1);
        }

        public static bool ContainsAny<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> values) where T : IEquatable<T>
        {
            for (int i = 0; i < span.Length; i++)
                if (IndexIn(values, span[i])) return true;
            return false;
        }

        public static bool ContainsAny<T>(Span<T> span, ReadOnlySpan<T> values) where T : IEquatable<T> => ContainsAny((ReadOnlySpan<T>)span, values);

        public static bool ContainsAnyExcept<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> values) where T : IEquatable<T>
        {
            for (int i = 0; i < span.Length; i++)
                if (!IndexIn(values, span[i])) return true;
            return false;
        }

        public static bool ContainsAnyExcept<T>(Span<T> span, ReadOnlySpan<T> values) where T : IEquatable<T> => ContainsAnyExcept((ReadOnlySpan<T>)span, values);

        public static bool ContainsAny<T>(ReadOnlySpan<T> span, T value0, T value1, T value2) where T : IEquatable<T> =>
            IndexOfAny(span, value0, value1, value2) >= 0;
        public static bool ContainsAnyExcept<T>(Span<T> span, T value) where T : IEquatable<T> =>
            IndexOfAnyExcept((ReadOnlySpan<T>)span, value) >= 0;
        public static bool ContainsAnyExcept<T>(ReadOnlySpan<T> span, T value0, T value1) where T : IEquatable<T> =>
            IndexOfAnyExcept(span, value0, value1) >= 0;
        public static bool ContainsAnyExcept<T>(Span<T> span, T value0, T value1) where T : IEquatable<T> =>
            IndexOfAnyExcept((ReadOnlySpan<T>)span, value0, value1) >= 0;
        public static bool ContainsAnyExcept<T>(ReadOnlySpan<T> span, T value0, T value1, T value2) where T : IEquatable<T> =>
            IndexOfAnyExcept(span, value0, value1, value2) >= 0;
        public static bool ContainsAnyExcept<T>(Span<T> span, T value0, T value1, T value2) where T : IEquatable<T> =>
            IndexOfAnyExcept((ReadOnlySpan<T>)span, value0, value1, value2) >= 0;

        /// <summary>Replace(source, destination, old, new): a copy with every `oldValue` replaced (MemoryExtensions.Replace).</summary>
        public static void Replace<T>(ReadOnlySpan<T> source, Span<T> destination, T oldValue, T newValue) where T : IEquatable<T>
        {
            if (source.Length > destination.Length) throw new ArgumentException("Destination is too short.", "destination");
            ref T srcRef = ref MemoryMarshal.GetReference(source);
            ref T dstRef = ref MemoryMarshal.GetReference(destination);
            bool same = Unsafe.AreSame(ref srcRef, ref dstRef);
            if (!same && source.Overlaps(destination)) throw new ArgumentException("This operation is invalid on overlapping buffers.");
            if (source.IsEmpty) return;
            if (CoreIntrinsics.IsBitwiseEquatable<T>())
            {
                nuint length = (nuint)(uint)source.Length;
                int size = Unsafe.SizeOf<T>();
                if (size == 1)
                {
                    byte ov = Unsafe.As<T, byte>(ref oldValue), nv = Unsafe.As<T, byte>(ref newValue);
                    if (ov == nv) { if (!same) source.CopyTo(destination); return; }
                    ReplaceBytes(ref Unsafe.As<T, byte>(ref srcRef), ref Unsafe.As<T, byte>(ref dstRef), length, ov, nv);
                    return;
                }
                if (size == 2)
                {
                    ushort ov = Unsafe.As<T, ushort>(ref oldValue), nv = Unsafe.As<T, ushort>(ref newValue);
                    if (ov == nv) { if (!same) source.CopyTo(destination); return; }
                    ReplaceUInt16(ref Unsafe.As<T, ushort>(ref srcRef), ref Unsafe.As<T, ushort>(ref dstRef), length, ov, nv);
                    return;
                }
                if (size == 4)
                {
                    uint ov = Unsafe.As<T, uint>(ref oldValue), nv = Unsafe.As<T, uint>(ref newValue);
                    if (ov == nv) { if (!same) source.CopyTo(destination); return; }
                    ReplaceUInt32(ref Unsafe.As<T, uint>(ref srcRef), ref Unsafe.As<T, uint>(ref dstRef), length, ov, nv);
                    return;
                }
                if (size == 8)
                {
                    ulong ov = Unsafe.As<T, ulong>(ref oldValue), nv = Unsafe.As<T, ulong>(ref newValue);
                    if (ov == nv) { if (!same) source.CopyTo(destination); return; }
                    ReplaceUInt64(ref Unsafe.As<T, ulong>(ref srcRef), ref Unsafe.As<T, ulong>(ref dstRef), length, ov, nv);
                    return;
                }
            }
            for (int i = 0; i < source.Length; i++)
            {
                T value = source[i];
                destination[i] = CoreIntrinsics.AreEqual(value, oldValue) ? newValue : value;
            }
        }

        public static void Replace<T>(Span<T> span, T oldValue, T newValue) where T : IEquatable<T>
        {
            if (span.IsEmpty) return;
            if (CoreIntrinsics.IsBitwiseEquatable<T>())
            {
                ref T r = ref MemoryMarshal.GetReference(span);
                nuint length = (nuint)(uint)span.Length;
                int size = Unsafe.SizeOf<T>();
                if (size == 1)
                {
                    byte ov = Unsafe.As<T, byte>(ref oldValue), nv = Unsafe.As<T, byte>(ref newValue);
                    if (ov == nv) return;
                    ReplaceBytes(ref Unsafe.As<T, byte>(ref r), ref Unsafe.As<T, byte>(ref r), length, ov, nv);
                    return;
                }
                if (size == 2)
                {
                    ushort ov = Unsafe.As<T, ushort>(ref oldValue), nv = Unsafe.As<T, ushort>(ref newValue);
                    if (ov == nv) return;
                    ReplaceUInt16(ref Unsafe.As<T, ushort>(ref r), ref Unsafe.As<T, ushort>(ref r), length, ov, nv);
                    return;
                }
                if (size == 4)
                {
                    uint ov = Unsafe.As<T, uint>(ref oldValue), nv = Unsafe.As<T, uint>(ref newValue);
                    if (ov == nv) return;
                    ReplaceUInt32(ref Unsafe.As<T, uint>(ref r), ref Unsafe.As<T, uint>(ref r), length, ov, nv);
                    return;
                }
                if (size == 8)
                {
                    ulong ov = Unsafe.As<T, ulong>(ref oldValue), nv = Unsafe.As<T, ulong>(ref newValue);
                    if (ov == nv) return;
                    ReplaceUInt64(ref Unsafe.As<T, ulong>(ref r), ref Unsafe.As<T, ulong>(ref r), length, ov, nv);
                    return;
                }
            }
            for (int i = 0; i < span.Length; i++)
                if (CoreIntrinsics.AreEqual(span[i], oldValue)) span[i] = newValue;
        }

        // Precondition: src and dst are either disjoint or the exact same start with oldValue != newValue,
        // so the overlapping final SIMD vector at (length - step) is safe and idempotent.
        private static void ReplaceBytes(ref byte src, ref byte dst, nuint length, byte oldValue, byte newValue)
        {
            if (Vector256.IsHardwareAccelerated && length >= 32)
            {
                Vector256<byte> vOld = Vector256.Create(oldValue);
                Vector256<byte> vNew = Vector256.Create(newValue);
                nuint last = length - 32;
                nuint i = 0;
                while (i < last)
                {
                    Vector256<byte> v = Vector256.LoadUnsafe(ref src, i);
                    Vector256.StoreUnsafe(Vector256.ConditionalSelect(Vector256.Equals(v, vOld), vNew, v), ref dst, i);
                    i += 32;
                }
                Vector256<byte> vt = Vector256.LoadUnsafe(ref src, last);
                Vector256.StoreUnsafe(Vector256.ConditionalSelect(Vector256.Equals(vt, vOld), vNew, vt), ref dst, last);
                return;
            }
            if (Vector128.IsHardwareAccelerated && length >= 16)
            {
                Vector128<byte> vOld = Vector128.Create(oldValue);
                Vector128<byte> vNew = Vector128.Create(newValue);
                nuint last = length - 16;
                nuint i = 0;
                while (i < last)
                {
                    Vector128<byte> v = Vector128.LoadUnsafe(ref src, i);
                    Vector128.StoreUnsafe(Vector128.ConditionalSelect(Vector128.Equals(v, vOld), vNew, v), ref dst, i);
                    i += 16;
                }
                Vector128<byte> vt = Vector128.LoadUnsafe(ref src, last);
                Vector128.StoreUnsafe(Vector128.ConditionalSelect(Vector128.Equals(vt, vOld), vNew, vt), ref dst, last);
                return;
            }
            for (nuint i = 0; i < length; i++)
            {
                byte v = Unsafe.Add(ref src, i);
                Unsafe.Add(ref dst, i) = v == oldValue ? newValue : v;
            }
        }

        private static void ReplaceUInt16(ref ushort src, ref ushort dst, nuint length, ushort oldValue, ushort newValue)
        {
            if (Vector256.IsHardwareAccelerated && length >= 16)
            {
                Vector256<ushort> vOld = Vector256.Create(oldValue);
                Vector256<ushort> vNew = Vector256.Create(newValue);
                nuint last = length - 16;
                nuint i = 0;
                while (i < last)
                {
                    Vector256<ushort> v = Vector256.LoadUnsafe(ref src, i);
                    Vector256.StoreUnsafe(Vector256.ConditionalSelect(Vector256.Equals(v, vOld), vNew, v), ref dst, i);
                    i += 16;
                }
                Vector256<ushort> vt = Vector256.LoadUnsafe(ref src, last);
                Vector256.StoreUnsafe(Vector256.ConditionalSelect(Vector256.Equals(vt, vOld), vNew, vt), ref dst, last);
                return;
            }
            if (Vector128.IsHardwareAccelerated && length >= 8)
            {
                Vector128<ushort> vOld = Vector128.Create(oldValue);
                Vector128<ushort> vNew = Vector128.Create(newValue);
                nuint last = length - 8;
                nuint i = 0;
                while (i < last)
                {
                    Vector128<ushort> v = Vector128.LoadUnsafe(ref src, i);
                    Vector128.StoreUnsafe(Vector128.ConditionalSelect(Vector128.Equals(v, vOld), vNew, v), ref dst, i);
                    i += 8;
                }
                Vector128<ushort> vt = Vector128.LoadUnsafe(ref src, last);
                Vector128.StoreUnsafe(Vector128.ConditionalSelect(Vector128.Equals(vt, vOld), vNew, vt), ref dst, last);
                return;
            }
            for (nuint i = 0; i < length; i++)
            {
                ushort v = Unsafe.Add(ref src, i);
                Unsafe.Add(ref dst, i) = v == oldValue ? newValue : v;
            }
        }

        private static void ReplaceUInt32(ref uint src, ref uint dst, nuint length, uint oldValue, uint newValue)
        {
            if (Vector256.IsHardwareAccelerated && length >= 8)
            {
                Vector256<uint> vOld = Vector256.Create(oldValue);
                Vector256<uint> vNew = Vector256.Create(newValue);
                nuint last = length - 8;
                nuint i = 0;
                while (i < last)
                {
                    Vector256<uint> v = Vector256.LoadUnsafe(ref src, i);
                    Vector256.StoreUnsafe(Vector256.ConditionalSelect(Vector256.Equals(v, vOld), vNew, v), ref dst, i);
                    i += 8;
                }
                Vector256<uint> vt = Vector256.LoadUnsafe(ref src, last);
                Vector256.StoreUnsafe(Vector256.ConditionalSelect(Vector256.Equals(vt, vOld), vNew, vt), ref dst, last);
                return;
            }
            if (Vector128.IsHardwareAccelerated && length >= 4)
            {
                Vector128<uint> vOld = Vector128.Create(oldValue);
                Vector128<uint> vNew = Vector128.Create(newValue);
                nuint last = length - 4;
                nuint i = 0;
                while (i < last)
                {
                    Vector128<uint> v = Vector128.LoadUnsafe(ref src, i);
                    Vector128.StoreUnsafe(Vector128.ConditionalSelect(Vector128.Equals(v, vOld), vNew, v), ref dst, i);
                    i += 4;
                }
                Vector128<uint> vt = Vector128.LoadUnsafe(ref src, last);
                Vector128.StoreUnsafe(Vector128.ConditionalSelect(Vector128.Equals(vt, vOld), vNew, vt), ref dst, last);
                return;
            }
            for (nuint i = 0; i < length; i++)
            {
                uint v = Unsafe.Add(ref src, i);
                Unsafe.Add(ref dst, i) = v == oldValue ? newValue : v;
            }
        }

        private static void ReplaceUInt64(ref ulong src, ref ulong dst, nuint length, ulong oldValue, ulong newValue)
        {
            if (Vector256.IsHardwareAccelerated && length >= 4)
            {
                Vector256<ulong> vOld = Vector256.Create(oldValue);
                Vector256<ulong> vNew = Vector256.Create(newValue);
                nuint last = length - 4;
                nuint i = 0;
                while (i < last)
                {
                    Vector256<ulong> v = Vector256.LoadUnsafe(ref src, i);
                    Vector256.StoreUnsafe(Vector256.ConditionalSelect(Vector256.Equals(v, vOld), vNew, v), ref dst, i);
                    i += 4;
                }
                Vector256<ulong> vt = Vector256.LoadUnsafe(ref src, last);
                Vector256.StoreUnsafe(Vector256.ConditionalSelect(Vector256.Equals(vt, vOld), vNew, vt), ref dst, last);
                return;
            }
            if (Vector128.IsHardwareAccelerated && length >= 2)
            {
                Vector128<ulong> vOld = Vector128.Create(oldValue);
                Vector128<ulong> vNew = Vector128.Create(newValue);
                nuint last = length - 2;
                nuint i = 0;
                while (i < last)
                {
                    Vector128<ulong> v = Vector128.LoadUnsafe(ref src, i);
                    Vector128.StoreUnsafe(Vector128.ConditionalSelect(Vector128.Equals(v, vOld), vNew, v), ref dst, i);
                    i += 2;
                }
                Vector128<ulong> vt = Vector128.LoadUnsafe(ref src, last);
                Vector128.StoreUnsafe(Vector128.ConditionalSelect(Vector128.Equals(vt, vOld), vNew, vt), ref dst, last);
                return;
            }
            for (nuint i = 0; i < length; i++)
            {
                ulong v = Unsafe.Add(ref src, i);
                Unsafe.Add(ref dst, i) = v == oldValue ? newValue : v;
            }
        }

        public static Span<T> Trim<T>(Span<T> span, T trimElement) where T : IEquatable<T>
        {
            int start = TrimStart((ReadOnlySpan<T>)span, trimElement).Length;
            Span<T> rest = span.Slice(span.Length - start);
            return rest.Slice(0, TrimEnd((ReadOnlySpan<T>)rest, trimElement).Length);
        }

        /// <summary>array.CopyTo(span) (MemoryExtensions.CopyTo): the whole array, ArgumentException if it doesn't fit.</summary>
        public static void CopyTo<T>(T[] source, Span<T> destination) => new ReadOnlySpan<T>(source).CopyTo(destination);

        public static int LastIndexOf<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> value)
        {
            if (value.Length == 0) return span.Length;
            if (value.Length > span.Length) return -1;
            if (CoreIntrinsics.IsBitwiseEquatable<T>())
            {
                if (value.Length == 1) return RuntimeSpans.LastIndexOfBitwise(span, value[0]);
                T first = value[0];
                int searchEnd = span.Length - value.Length + 1;
                while (searchEnd > 0)
                {
                    int i = RuntimeSpans.LastIndexOfBitwise(span.Slice(0, searchEnd), first);
                    if (i < 0) return -1;
                    if (SequenceEqualAt(span, i, value)) return i;
                    searchEnd = i;
                }
                return -1;
            }
            for (int i = span.Length - value.Length; i >= 0; i--)
                if (SequenceEqualAt(span, i, value)) return i;
            return -1;
        }

        public static int CommonPrefixLength<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> other)
        {
            int length = Math.Min(span.Length, other.Length);
            if (length == 0) return 0;
            if (CoreIntrinsics.IsBitwiseEquatable<T>())
            {
                ref T rA = ref MemoryMarshal.GetReference(span);
                ref T rB = ref MemoryMarshal.GetReference(other);
                if (Unsafe.AreSame(ref rA, ref rB)) return length;
                nuint elemSize = (nuint)Unsafe.SizeOf<T>();
                nuint byteLength = (nuint)(uint)length * elemSize;
                nuint matched = CommonPrefixBytes(ref Unsafe.As<T, byte>(ref rA), ref Unsafe.As<T, byte>(ref rB), byteLength);
                return (int)(matched / elemSize);
            }
            for (int i = 0; i < length; i++)
                if (!CoreIntrinsics.AreEqual(span[i], other[i])) return i;
            return length;
        }

        public static int IndexOf(ReadOnlySpan<char> span, ReadOnlySpan<char> value, StringComparison comparisonType)
        {
            if (comparisonType == StringComparison.Ordinal) return MemoryExtensions.IndexOf(span, value);
            if (comparisonType == StringComparison.OrdinalIgnoreCase) return IndexOfOrdinalIgnoreCase(span, value);
            return CultureStrings.CompareInfoFor(comparisonType).IndexOf(span, value, CultureStrings.OptionsFor(comparisonType));
        }

        public static bool StartsWith(ReadOnlySpan<char> span, ReadOnlySpan<char> value, StringComparison comparisonType)
        {
            if (comparisonType == StringComparison.Ordinal)
                return value.Length <= span.Length && span.Slice(0, value.Length).SequenceEqual(value);
            if (comparisonType == StringComparison.OrdinalIgnoreCase)
                return value.Length <= span.Length && EqualsOrdinalIgnoreCaseCore(span.Slice(0, value.Length), value);
            return CultureStrings.CompareInfoFor(comparisonType).IsPrefix(span, value, CultureStrings.OptionsFor(comparisonType));
        }

        public static bool EndsWith(ReadOnlySpan<char> span, ReadOnlySpan<char> value, StringComparison comparisonType)
        {
            if (comparisonType == StringComparison.Ordinal)
                return value.Length <= span.Length && span.Slice(span.Length - value.Length).SequenceEqual(value);
            if (comparisonType == StringComparison.OrdinalIgnoreCase)
                return value.Length <= span.Length && EqualsOrdinalIgnoreCaseCore(span.Slice(span.Length - value.Length), value);
            return CultureStrings.CompareInfoFor(comparisonType).IsSuffix(span, value, CultureStrings.OptionsFor(comparisonType));
        }

        public static bool Contains(ReadOnlySpan<char> span, ReadOnlySpan<char> value, StringComparison comparisonType) =>
            IndexOf(span, value, comparisonType) >= 0;

        public static int LastIndexOf(ReadOnlySpan<char> span, ReadOnlySpan<char> value, StringComparison comparisonType)
        {
            if (comparisonType == StringComparison.Ordinal) return LastIndexOfOrdinal(span, value);
            if (comparisonType == StringComparison.OrdinalIgnoreCase) return LastIndexOfOrdinalIgnoreCase(span, value);
            return CultureStrings.CompareInfoFor(comparisonType).LastIndexOf(span, value, CultureStrings.OptionsFor(comparisonType));
        }

        // The ordinal comparisons answer like SpanHelpers.SequenceCompareTo (the difference of the first
        // differing chars, else of the lengths), which string.CompareOrdinal does too.
        public static int CompareTo(ReadOnlySpan<char> span, ReadOnlySpan<char> other, StringComparison comparisonType)
        {
            if (comparisonType == StringComparison.Ordinal)
                return SequenceCompareToChars(
                    ref MemoryMarshal.GetReference(span), span.Length,
                    ref MemoryMarshal.GetReference(other), other.Length);
            if (comparisonType == StringComparison.OrdinalIgnoreCase)
                return OrdinalCasing.CompareSpan(span, other);
            return CultureStrings.CompareInfoFor(comparisonType).Compare(span, other, CultureStrings.OptionsFor(comparisonType));
        }

        private static int IndexOfOrdinalIgnoreCase(ReadOnlySpan<char> span, ReadOnlySpan<char> value)
        {
            if (value.Length == 0) return 0;
            if (value.Length > span.Length) return -1;
            char c0 = value[0];
            if (c0 < 128)
            {
                uint c0Fold = (uint)(c0 | 0x20);
                bool isLetter = c0Fold - 'a' <= 'z' - 'a';
                char lower = isLetter ? (char)c0Fold : c0;
                char upper = isLetter ? (char)(c0Fold & ~0x20u) : c0;
                if (value.Length == 1)
                    return isLetter ? span.IndexOfAny(lower, upper) : span.IndexOf(c0);
                int limit = span.Length - value.Length;
                ReadOnlySpan<char> firstChars = span.Slice(0, limit + 1);
                char c1 = value[1];
                uint c1Fold = (uint)(c1 | 0x20);
                bool c1Letter = c1 < 128 && c1Fold - 'a' <= 'z' - 'a';
                ref char rSpan = ref MemoryMarshal.GetReference(span);
                int pos = 0;
                while (pos <= limit)
                {
                    int hit = isLetter
                        ? firstChars.Slice(pos).IndexOfAny(lower, upper)
                        : firstChars.Slice(pos).IndexOf(c0);
                    if (hit < 0) return -1;
                    pos += hit;
                    if (c1 < 128)
                    {
                        char sc1 = Unsafe.Add(ref rSpan, pos + 1);
                        if ((sc1 == c1 || (c1Letter && (uint)(sc1 | 0x20) == c1Fold))
                            && (value.Length == 2 || EqualsOrdinalIgnoreCaseCore(span.Slice(pos + 2, value.Length - 2), value.Slice(2))))
                            return pos;
                    }
                    else if (EqualsOrdinalIgnoreCaseCore(span.Slice(pos + 1, value.Length - 1), value.Slice(1)))
                        return pos;
                    pos++;
                }
                return -1;
            }
            int u0 = OrdinalCasing.ToUpper(c0);
            int maxStart = span.Length - value.Length;
            ref char rStart = ref MemoryMarshal.GetReference(span);
            for (int i = 0; i <= maxStart; i++)
            {
                char sc = Unsafe.Add(ref rStart, i);
                if ((sc == c0 || (sc >= 128 && OrdinalCasing.ToUpper(sc) == u0))
                    && (value.Length == 1 || EqualsOrdinalIgnoreCaseCore(span.Slice(i, value.Length), value)))
                    return i;
            }
            return -1;
        }

        private static int LastIndexOfOrdinal(ReadOnlySpan<char> span, ReadOnlySpan<char> value)
        {
            if (value.Length == 0) return span.Length;
            if (value.Length > span.Length) return -1;
            if (value.Length == 1) return MemoryExtensions.LastIndexOf(span, value[0]);
            char c0 = value[0], c1 = value[1];
            ReadOnlySpan<char> tail = value.Slice(2);
            ref char rSpan = ref MemoryMarshal.GetReference(span);
            int pos = span.Length - value.Length;
            while (pos >= 0)
            {
                int hit = span.Slice(0, pos + 1).LastIndexOf(c0);
                if (hit < 0) return -1;
                pos = hit;
                if (Unsafe.Add(ref rSpan, pos + 1) == c1
                    && (tail.Length == 0 || span.Slice(pos + 2, tail.Length).SequenceEqual(tail)))
                    return pos;
                pos--;
            }
            return -1;
        }

        private static int LastIndexOfOrdinalIgnoreCase(ReadOnlySpan<char> span, ReadOnlySpan<char> value)
        {
            if (value.Length == 0) return span.Length;
            if (value.Length > span.Length) return -1;
            char c0 = value[0];
            ref char rSpan = ref MemoryMarshal.GetReference(span);
            if (c0 < 128)
            {
                uint c0Fold = (uint)(c0 | 0x20);
                bool isLetter = c0Fold - 'a' <= 'z' - 'a';
                char lower = isLetter ? (char)c0Fold : c0;
                char upper = isLetter ? (char)(c0Fold & ~0x20u) : c0;
                if (value.Length == 1)
                    return isLetter ? span.LastIndexOfAny(lower, upper) : span.LastIndexOf(c0);
                char c1 = value[1];
                uint c1Fold = (uint)(c1 | 0x20);
                bool c1Letter = c1 < 128 && c1Fold - 'a' <= 'z' - 'a';
                int pos = span.Length - value.Length;
                while (pos >= 0)
                {
                    ReadOnlySpan<char> search = span.Slice(0, pos + 1);
                    int hit = isLetter ? search.LastIndexOfAny(lower, upper) : search.LastIndexOf(c0);
                    if (hit < 0) return -1;
                    pos = hit;
                    if (c1 < 128)
                    {
                        char sc1 = Unsafe.Add(ref rSpan, pos + 1);
                        if ((sc1 == c1 || (c1Letter && (uint)(sc1 | 0x20) == c1Fold))
                            && (value.Length == 2 || EqualsOrdinalIgnoreCaseCore(span.Slice(pos + 2, value.Length - 2), value.Slice(2))))
                            return pos;
                    }
                    else if (EqualsOrdinalIgnoreCaseCore(span.Slice(pos + 1, value.Length - 1), value.Slice(1)))
                        return pos;
                    pos--;
                }
                return -1;
            }
            int u0 = OrdinalCasing.ToUpper(c0);
            for (int i = span.Length - value.Length; i >= 0; i--)
            {
                char sc = Unsafe.Add(ref rSpan, i);
                if ((sc == c0 || (sc >= 128 && OrdinalCasing.ToUpper(sc) == u0))
                    && (value.Length == 1 || EqualsOrdinalIgnoreCaseCore(span.Slice(i, value.Length), value)))
                    return i;
            }
            return -1;
        }

        private static bool Contains<T>(ReadOnlySpan<T> values, T value)
        {
            for (int j = 0; j < values.Length; j++)
                if (CoreIntrinsics.AreEqual(values[j], value)) return true;
            return false;
        }

        private static bool SequenceEqualAt<T>(ReadOnlySpan<T> span, int start, ReadOnlySpan<T> value)
        {
            for (int j = 0; j < value.Length; j++)
                if (!CoreIntrinsics.AreEqual(span[start + j], value[j])) return false;
            return true;
        }

        // OrdinalIgnoreCase: Vector128 ASCII fast path + scalar ASCII loop, falling back to OrdinalCasing for non-ASCII / surrogate pairs.
        internal static bool EqualsOrdinalIgnoreCaseCore(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
        {
            int len = a.Length;
            if (len == 0) return true;
            ref char rA = ref MemoryMarshal.GetReference(a);
            ref char rB = ref MemoryMarshal.GetReference(b);
            if (Unsafe.AreSame(ref rA, ref rB)) return true;
            int i = 0;
            if (Vector128.IsHardwareAccelerated && len >= 8)
            {
                ref ushort uA = ref Unsafe.As<char, ushort>(ref rA);
                ref ushort uB = ref Unsafe.As<char, ushort>(ref rB);
                Vector128<ushort> nonAsciiMask = Vector128.Create((ushort)0xFF80);
                Vector128<ushort> upperA = Vector128.Create((ushort)'A');
                Vector128<ushort> spanAZ = Vector128.Create((ushort)('Z' - 'A'));
                Vector128<ushort> bit20 = Vector128.Create((ushort)0x0020);
                for (; i + 8 <= len; i += 8)
                {
                    Vector128<ushort> va = Vector128.LoadUnsafe(ref uA, (nuint)i);
                    Vector128<ushort> vb = Vector128.LoadUnsafe(ref uB, (nuint)i);
                    if (va == vb) continue;
                    if (((va | vb) & nonAsciiMask) != Vector128<ushort>.Zero) goto ScalarOrNonAscii;
                    va |= Vector128.LessThanOrEqual(va - upperA, spanAZ) & bit20;
                    vb |= Vector128.LessThanOrEqual(vb - upperA, spanAZ) & bit20;
                    if (va != vb) return false;
                }
                if (i < len)
                {
                    int tail = len - 8;
                    Vector128<ushort> va = Vector128.LoadUnsafe(ref uA, (nuint)tail);
                    Vector128<ushort> vb = Vector128.LoadUnsafe(ref uB, (nuint)tail);
                    if (va == vb) return true;
                    if (((va | vb) & nonAsciiMask) == Vector128<ushort>.Zero)
                    {
                        va |= Vector128.LessThanOrEqual(va - upperA, spanAZ) & bit20;
                        vb |= Vector128.LessThanOrEqual(vb - upperA, spanAZ) & bit20;
                        return va == vb;
                    }
                }
                else
                {
                    return true;
                }
            }
        ScalarOrNonAscii:
            for (; i < len; i++)
            {
                char c1 = Unsafe.Add(ref rA, i);
                char c2 = Unsafe.Add(ref rB, i);
                if (c1 == c2) continue;
                if ((uint)(c1 | c2) < 128)
                {
                    uint folded = (uint)(c1 | 0x20);
                    if (folded - 'a' > 'z' - 'a' || folded != (uint)(c2 | 0x20)) return false;
                    continue;
                }
                return EqualsOrdinalIgnoreCaseNonAscii(ref rA, ref rB, i, len);
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool EqualsOrdinalIgnoreCaseNonAscii(ref char rA, ref char rB, int i, int len)
        {
            // Step back if mismatch hit the low surrogate of a pair whose high surrogates already matched.
            if (i > 0 && ((uint)(Unsafe.Add(ref rA, i) - 0xDC00) <= 0x3FF || (uint)(Unsafe.Add(ref rB, i) - 0xDC00) <= 0x3FF)
                && (uint)(Unsafe.Add(ref rA, i - 1) - 0xD800) <= 0x3FF
                && (uint)(Unsafe.Add(ref rB, i - 1) - 0xD800) <= 0x3FF)
                i--;
            while (i < len)
            {
                char c1 = Unsafe.Add(ref rA, i);
                char c2 = Unsafe.Add(ref rB, i);
                if ((uint)(c1 | c2) < 128)
                {
                    if (c1 != c2)
                    {
                        uint folded = (uint)(c1 | 0x20);
                        if (folded - 'a' > 'z' - 'a' || folded != (uint)(c2 | 0x20)) return false;
                    }
                    i++;
                    continue;
                }
                int wa = 1, wb = 1;
                int cp1 = c1, cp2 = c2;
                if ((uint)(c1 - 0xD800) <= 0x3FF && i + 1 < len)
                {
                    char lo = Unsafe.Add(ref rA, i + 1);
                    if ((uint)(lo - 0xDC00) <= 0x3FF) { cp1 = 0x10000 + ((c1 - 0xD800) << 10) + (lo - 0xDC00); wa = 2; }
                }
                if ((uint)(c2 - 0xD800) <= 0x3FF && i + 1 < len)
                {
                    char lo = Unsafe.Add(ref rB, i + 1);
                    if ((uint)(lo - 0xDC00) <= 0x3FF) { cp2 = 0x10000 + ((c2 - 0xD800) << 10) + (lo - 0xDC00); wb = 2; }
                }
                if (wa != wb) return false;
                if (cp1 != cp2 && OrdinalCasing.ToUpper(cp1) != OrdinalCasing.ToUpper(cp2)) return false;
                i += wa;
            }
            return true;
        }
    }

}

namespace CsharpcCoreLib
{
    using System.Collections.Generic;
    using System.Threading.Tasks;

    // Task combinators over IEnumerable: materialize, then use the runtime's array overloads.
    [ShadowMembers("System.Threading.Tasks.Task")]
    internal static class TaskExtras
    {
        // The checks .NET makes on the collection itself (a null one is ArgumentNullException 'tasks', not 'source').
        private static T[] TasksArray<T>(IEnumerable<T> tasks)
        {
            if (tasks == null) throw new ArgumentNullException("tasks");
            if (tasks is ICollection<T> col)
            {
                int count = col.Count;
                if (count == 0) return Array.Empty<T>();
                var array = new T[count];
                col.CopyTo(array, 0);
                return array;
            }
            return new List<T>(tasks).ToArray();
        }
        public static Task<TResult[]> WhenAll<TResult>(IEnumerable<Task<TResult>> tasks) => Task.WhenAll(TasksArray(tasks));
        public static Task WhenAll(IEnumerable<Task> tasks) => Task.WhenAll(TasksArray(tasks));
        public static Task<Task> WhenAny(IEnumerable<Task> tasks) => Task.WhenAny(TasksArray(tasks));
        public static Task<Task<TResult>> WhenAny<TResult>(IEnumerable<Task<TResult>> tasks) => Task.WhenAny(TasksArray(tasks));
    }
}

namespace CsharpcCoreLib
{
    using System;
    using System.Collections;
    using System.Collections.Generic;

    /// <summary>System.StringComparer: the six standard comparers (culture = the invariant culture).</summary>
    [Shadows("System.StringComparer")]
    public abstract class StringComparerImpl : IComparer<string>, IEqualityComparer<string>, IComparer, IEqualityComparer
    {
        // Lazily created (no static initializers in the corelib).
        private static StringComparerImpl s_ordinal, s_ordinalIgnoreCase, s_invariant, s_invariantIgnoreCase;
        public static StringComparerImpl Ordinal => s_ordinal ??= new Standard(StringComparison.Ordinal);
        public static StringComparerImpl OrdinalIgnoreCase => s_ordinalIgnoreCase ??= new Standard(StringComparison.OrdinalIgnoreCase);
        public static StringComparerImpl InvariantCulture => s_invariant ??=
            new CultureAware(System.Globalization.CultureInfo.InvariantCulture.CompareInfo, System.Globalization.CompareOptions.None);
        public static StringComparerImpl InvariantCultureIgnoreCase => s_invariantIgnoreCase ??=
            new CultureAware(System.Globalization.CultureInfo.InvariantCulture.CompareInfo, System.Globalization.CompareOptions.IgnoreCase);
        // .NET creates these on each access, for the culture current at that moment.
        public static StringComparerImpl CurrentCulture =>
            new CultureAware(System.Globalization.CultureInfo.CurrentCulture.CompareInfo, System.Globalization.CompareOptions.None);
        public static StringComparerImpl CurrentCultureIgnoreCase =>
            new CultureAware(System.Globalization.CultureInfo.CurrentCulture.CompareInfo, System.Globalization.CompareOptions.IgnoreCase);

        public static StringComparerImpl Create(System.Globalization.CultureInfo culture, bool ignoreCase)
        {
            if (culture == null) throw new ArgumentNullException(nameof(culture));
            return new CultureAware(((System.Globalization.CultureInfo)(object)culture).CompareInfo,
                ignoreCase ? System.Globalization.CompareOptions.IgnoreCase : System.Globalization.CompareOptions.None);
        }

        private const System.Globalization.CompareOptions ValidCultureCompareOptions =
            System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreSymbols
            | System.Globalization.CompareOptions.IgnoreNonSpace | System.Globalization.CompareOptions.IgnoreWidth
            | System.Globalization.CompareOptions.IgnoreKanaType | System.Globalization.CompareOptions.StringSort
            | System.Globalization.CompareOptions.NumericOrdering;

        public static StringComparerImpl Create(System.Globalization.CultureInfo culture, System.Globalization.CompareOptions options)
        {
            if (culture == null) throw new ArgumentNullException(nameof(culture));
            if ((options & ~ValidCultureCompareOptions) != 0) throw new ArgumentException("Value of flags is invalid.", nameof(options));
            return new CultureAware(((System.Globalization.CultureInfo)(object)culture).CompareInfo, options);
        }

        /// <summary>
        /// compareInfo.GetStringComparer(options) (GlobalizationExtensions): the ordinal comparers for Ordinal and
        /// OrdinalIgnoreCase, else a CultureAwareComparer, whose constructor rejects the flags Compare doesn't take.
        /// </summary>
        internal static StringComparerImpl ForCompareInfo(System.Globalization.CompareInfo compareInfo, System.Globalization.CompareOptions options)
        {
            if (compareInfo == null) throw new ArgumentNullException(nameof(compareInfo));
            if (options == System.Globalization.CompareOptions.Ordinal) return Ordinal;
            if (options == System.Globalization.CompareOptions.OrdinalIgnoreCase) return OrdinalIgnoreCase;
            const System.Globalization.CompareOptions valid = System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreSymbols
                | System.Globalization.CompareOptions.IgnoreNonSpace | System.Globalization.CompareOptions.IgnoreWidth | System.Globalization.CompareOptions.IgnoreKanaType
                | System.Globalization.CompareOptions.StringSort | System.Globalization.CompareOptions.NumericOrdering;
            if ((options & ~ValidCultureCompareOptions) != 0) throw new ArgumentException("Value of flags is invalid.", nameof(options));
            return new CultureAware((System.Globalization.CompareInfo)(object)compareInfo, options);
        }

        public static StringComparerImpl FromComparison(StringComparison comparisonType) => comparisonType switch
        {
            StringComparison.CurrentCulture => CurrentCulture,
            StringComparison.CurrentCultureIgnoreCase => CurrentCultureIgnoreCase,
            StringComparison.InvariantCulture => InvariantCulture,
            StringComparison.InvariantCultureIgnoreCase => InvariantCultureIgnoreCase,
            StringComparison.Ordinal => Ordinal,
            StringComparison.OrdinalIgnoreCase => OrdinalIgnoreCase,
            _ => throw new ArgumentException("The string comparison type passed in is currently not supported.", nameof(comparisonType)),
        };

        public abstract int Compare(string x, string y);
        public abstract bool Equals(string x, string y);
        public abstract int GetHashCode(string obj);

        /// <summary>
        /// The wrapper Dictionary and HashSet hold for string keys (.NET's NonRandomizedStringEqualityComparer.GetStringComparer) when this is
        /// the Ordinal or OrdinalIgnoreCase comparer, else null. Asked of the comparer, so that a program that never creates these comparers does not
        /// carry the code of their wrappers (UpstreamSupport.cs).
        /// </summary>
        internal virtual UpstreamNonRandomizedStringEqualityComparer CreateNonRandomizedWrapper() => null;

        public int Compare(object x, object y)
        {
            if (x == y) return 0;
            if (x == null) return -1;
            if (y == null) return 1;
            if (x is string sa && y is string sb) return Compare(sa, sb);
            if (x is string || y is string) throw new ArgumentException("Object must be of type String.");
            return ObjectComparison.Compare(x, y);
        }
        public new bool Equals(object x, object y)
        {
            if (x == y) return true;
            if (x == null || y == null) return false;
            if (x is string a && y is string b) return Equals(a, b);
            return x.Equals(y);
        }
        public int GetHashCode(object obj)
        {
            if (obj == null) throw new ArgumentNullException("obj");
            return obj is string s ? GetHashCode(s) : obj.GetHashCode();
        }

        // StringComparer.Ordinal / OrdinalIgnoreCase take span keys too, as .NET's OrdinalComparer does (alternate
        // lookups of string-keyed collections); a span hashes as the string with its chars.
        private sealed class Standard(StringComparison comparison) : StringComparerImpl, IAlternateEqualityComparer<ReadOnlySpan<char>, string>
        {
            public bool Equals(ReadOnlySpan<char> alternate, string other) => other != null && alternate.Equals(other.AsSpan(), comparison);
            // (through the base type: in Standard itself this overload would win over GetHashCode(string), as string converts to a span)
            public int GetHashCode(ReadOnlySpan<char> alternate) =>
                comparison == StringComparison.OrdinalIgnoreCase ? OrdinalCasing.GetHashCodeOrdinalIgnoreCase(alternate) : OrdinalCasing.GetHashCode(alternate);
            public string Create(ReadOnlySpan<char> alternate) => new string(alternate);

            private UpstreamNonRandomizedStringEqualityComparer _nonRandomizedWrapper;
            internal override UpstreamNonRandomizedStringEqualityComparer CreateNonRandomizedWrapper() =>
                comparison switch
                {
                    StringComparison.Ordinal => _nonRandomizedWrapper ??= UpstreamNonRandomizedStringEqualityComparer.ForOrdinal(this),
                    StringComparison.OrdinalIgnoreCase => _nonRandomizedWrapper ??= UpstreamNonRandomizedStringEqualityComparer.ForOrdinalIgnoreCase(this),
                    _ => null,
                };

            public override int Compare(string x, string y) => string.Compare(x, y, comparison);
            public override bool Equals(string x, string y) => string.Equals(x, y, comparison);
            public override int GetHashCode(string obj)
            {
                if (obj == null) throw new ArgumentNullException(nameof(obj));
                if (comparison == StringComparison.OrdinalIgnoreCase) return OrdinalCasing.GetHashCodeOrdinalIgnoreCase(obj.AsSpan());
                return obj.GetHashCode();
            }
        }

        /// <summary>System.CultureAwareComparer: a CompareInfo and CompareOptions.</summary>
        private sealed class CultureAware : StringComparerImpl
        {
            private readonly System.Globalization.CompareInfo _compareInfo;
            private readonly System.Globalization.CompareOptions _options;

            internal CultureAware(System.Globalization.CompareInfo compareInfo, System.Globalization.CompareOptions options)
            {
                _compareInfo = compareInfo;
                _options = options;
            }

            public override int Compare(string x, string y)
            {
                if (object.ReferenceEquals(x, y)) return 0;
                if (x == null) return -1;
                if (y == null) return 1;
                return _compareInfo.Compare(x, y, _options);
            }

            public override bool Equals(string x, string y)
            {
                if (object.ReferenceEquals(x, y)) return true;
                if (x == null || y == null) return false;
                return _compareInfo.Compare(x, y, _options) == 0;
            }

            public override int GetHashCode(string obj)
            {
                if (obj == null) throw new ArgumentNullException(nameof(obj));
                return _compareInfo.GetHashCode(obj, _options);
            }
        }
    }

    [ShadowMembers("System.Globalization.GlobalizationExtensions")]
    internal static class GlobalizationExtensionsMembers
    {
        public static StringComparer GetStringComparer(System.Globalization.CompareInfo compareInfo, System.Globalization.CompareOptions options) =>
            (StringComparer)(object)StringComparerImpl.ForCompareInfo(compareInfo, options);
    }
}
