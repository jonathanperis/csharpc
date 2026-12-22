// System.Buffers.SearchValues for bytes and chars (ASP.NET Core's HTTP parsers, System.Net.Http and
// Microsoft.Net.Http.Headers classify characters with them) and MemoryExtensions' searches over them.
// .NET picks a vectorized strategy per value set; the results are the same as this membership table.
// Strings (SearchValues.Create(ReadOnlySpan<string>, Ordinal / OrdinalIgnoreCase)) are a hash set.
#nullable disable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace CsharpcCoreLib
{
    [Shadows("System.Buffers.SearchValues")]
    public static class SearchValuesFactory
    {
        public static SearchValues<byte> Create(ReadOnlySpan<byte> values)
        {
            var map = new bool[256];
            for (int i = 0; i < values.Length; i++) map[values[i]] = true;
            return (SearchValues<byte>)(object)new SearchValuesImpl<byte>(map);
        }

        public static SearchValues<char> Create(ReadOnlySpan<char> values)
        {
            int max = -1;
            for (int i = 0; i < values.Length; i++) if (values[i] > max) max = values[i];
            var map = new bool[max + 1];
            for (int i = 0; i < values.Length; i++) map[values[i]] = true;
            return (SearchValues<char>)(object)new SearchValuesImpl<char>(map);
        }

        public static SearchValues<string> Create(ReadOnlySpan<string> values, StringComparison comparisonType)
        {
            if (comparisonType != StringComparison.Ordinal && comparisonType != StringComparison.OrdinalIgnoreCase)
                throw new ArgumentException("SearchValues<string> supports only StringComparison.Ordinal and StringComparison.OrdinalIgnoreCase.", "comparisonType");
            return (SearchValues<string>)(object)new StringSearchValues(values, comparisonType);
        }
    }

    internal sealed class StringSearchValues : SearchValuesImpl<string>
    {
        private readonly HashSet<string> _set;
        private readonly StringComparison _comparison;
        private readonly bool _hasEmpty;
        private readonly int _minLength;
        private readonly string[] _values;
        private readonly string[][] _asciiBuckets;
        private readonly string[] _nonAsciiValues;
        private readonly int[] _nonAsciiFirstUpper;
        private readonly Vector128<byte> _asciiBitmap;
        private readonly bool _useSimd;
        private readonly string[][] _teddyBuckets;
        private readonly Vector128<byte> _teddyLo0, _teddyHi0, _teddyLo1, _teddyHi1, _teddyLo2, _teddyHi2;
        private readonly int _teddyPrefixLen;

        internal StringSearchValues(ReadOnlySpan<string> values, StringComparison comparison) : base(null)
        {
            _comparison = comparison;
            _set = new HashSet<string>(comparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            foreach (string value in values)
            {
                if (value == null) throw new ArgumentNullException("values");
                if (value.Length == 0) _hasEmpty = true;
                _set.Add(value);
            }
            if (_hasEmpty || _set.Count == 0)
            {
                _values = Array.Empty<string>();
                return;
            }
            _values = new string[_set.Count];
            _set.CopyTo(_values);
            bool ignoreCase = comparison == StringComparison.OrdinalIgnoreCase;
            int minLength = int.MaxValue;
            for (int k = 0; k < _values.Length; k++)
                if (_values[k].Length < minLength) minLength = _values[k].Length;
            _minLength = minLength;

            int prefixLen = minLength >= 3 ? 3 : minLength;
            for (int d = 0; d < prefixLen; d++)
            {
                for (int k = 0; k < _values.Length; k++)
                {
                    if (_values[k][d] >= 128) { prefixLen = d; break; }
                }
            }
            if (prefixLen >= 2 && Ssse3.IsSupported)
            {
                _teddyPrefixLen = prefixLen;
                int[] tCounts = new int[8];
                for (int k = 0; k < _values.Length; k++) tCounts[k & 7]++;
                _teddyBuckets = new string[8][];
                int[] tFill = new int[8];
                for (int b = 0; b < 8; b++)
                    if (tCounts[b] > 0) _teddyBuckets[b] = new string[tCounts[b]];
                for (int k = 0; k < _values.Length; k++)
                {
                    int b = k & 7;
                    _teddyBuckets[b][tFill[b]++] = _values[k];
                }
                for (int b = 0; b < 8; b++)
                    if (tCounts[b] > 1) SortByLength(_teddyBuckets[b]);
                (_teddyLo0, _teddyHi0) = BuildTeddyPosition(_values, 0, ignoreCase);
                (_teddyLo1, _teddyHi1) = BuildTeddyPosition(_values, 1, ignoreCase);
                if (prefixLen == 3) (_teddyLo2, _teddyHi2) = BuildTeddyPosition(_values, 2, ignoreCase);
            }

            if (_values.Length == 1) return;

            int[] counts = new int[128];
            bool hasAscii = false;
            int nonAsciiCount = 0;
            for (int k = 0; k < _values.Length; k++)
            {
                string v = _values[k];
                char c0 = v[0];
                if (c0 < 128)
                {
                    int key = ignoreCase && (uint)((c0 | 0x20) - 'a') <= 'z' - 'a' ? (c0 | 0x20) : c0;
                    counts[key]++;
                    hasAscii = true;
                }
                else
                {
                    nonAsciiCount++;
                }
            }

            if (hasAscii)
            {
                _asciiBuckets = new string[128][];
                int[] fill = new int[128];
                for (int c = 0; c < 128; c++)
                {
                    if (counts[c] == 0) continue;
                    var bucket = new string[counts[c]];
                    _asciiBuckets[c] = bucket;
                    if (ignoreCase && (uint)(c - 'a') <= 'z' - 'a') _asciiBuckets[c & ~0x20] = bucket;
                }
                for (int k = 0; k < _values.Length; k++)
                {
                    string v = _values[k];
                    char c0 = v[0];
                    if (c0 >= 128) continue;
                    int key = ignoreCase && (uint)((c0 | 0x20) - 'a') <= 'z' - 'a' ? (c0 | 0x20) : c0;
                    _asciiBuckets[key][fill[key]++] = v;
                }
                for (int c = 0; c < 128; c++)
                    if (counts[c] > 1) SortByLength(_asciiBuckets[c]);
            }

            if (nonAsciiCount > 0)
            {
                _nonAsciiValues = new string[nonAsciiCount];
                int nIdx = 0;
                for (int k = 0; k < _values.Length; k++)
                    if (_values[k][0] >= 128) _nonAsciiValues[nIdx++] = _values[k];
                if (nonAsciiCount > 1) SortByLength(_nonAsciiValues);
                _nonAsciiFirstUpper = new int[nonAsciiCount];
                for (int k = 0; k < nonAsciiCount; k++)
                {
                    char c0 = _nonAsciiValues[k][0];
                    _nonAsciiFirstUpper[k] = ignoreCase ? OrdinalCasing.ToUpper(c0) : c0;
                }
            }

            if (Ssse3.IsSupported || AdvSimd.Arm64.IsSupported)
            {
                Span<byte> table = stackalloc byte[16];
                table.Clear();
                if (hasAscii)
                    for (int c = 0; c < 128; c++)
                        if (_asciiBuckets[c] != null) table[c & 15] |= (byte)(1 << (c >> 4));
                _asciiBitmap = Vector128.Create((ReadOnlySpan<byte>)table);
                _useSimd = true;
            }
        }

        private static (Vector128<byte> lo, Vector128<byte> hi) BuildTeddyPosition(string[] values, int pos, bool ignoreCase)
        {
            Span<byte> loArr = stackalloc byte[16];
            Span<byte> hiArr = stackalloc byte[16];
            loArr.Clear();
            hiArr.Clear();
            for (int k = 0; k < values.Length; k++)
            {
                byte bit = (byte)(1 << (k & 7));
                char c = values[k][pos];
                loArr[c & 15] |= bit;
                hiArr[c >> 4] |= bit;
                if (ignoreCase && (uint)((c | 0x20) - 'a') <= 'z' - 'a')
                    hiArr[(c ^ 0x20) >> 4] |= bit;
            }
            return (Vector128.Create((ReadOnlySpan<byte>)loArr), Vector128.Create((ReadOnlySpan<byte>)hiArr));
        }

        private static void SortByLength(string[] items)
        {
            for (int i = 1; i < items.Length; i++)
            {
                string item = items[i];
                int j = i - 1;
                while (j >= 0 && items[j].Length > item.Length) { items[j + 1] = items[j]; j--; }
                items[j + 1] = item;
            }
        }

        internal override bool ContainsValue(string value) => value != null && _set.Contains(value);

        // The first position where any of the strings starts, as SearchValues<string>.IndexOfAny reports it.
        internal int IndexOfStrings(ReadOnlySpan<string> span, bool member)
        {
            for (int i = 0; i < span.Length; i++)
            {
                string s = span[i];
                if ((s != null && _set.Contains(s)) == member) return i;
            }
            return -1;
        }

        internal int LastIndexOfStrings(ReadOnlySpan<string> span, bool member)
        {
            for (int i = span.Length - 1; i >= 0; i--)
            {
                string s = span[i];
                if ((s != null && _set.Contains(s)) == member) return i;
            }
            return -1;
        }

        internal int IndexOfAny(ReadOnlySpan<char> span)
        {
            if (_hasEmpty) return 0;
            if (_values.Length == 0 || span.Length < _minLength) return -1;
            int searchLen = span.Length - _minLength + 1;
            ref char start = ref MemoryMarshal.GetReference(span);
            int i = 0;
            if (_teddyPrefixLen >= 2 && searchLen >= 16 && span.Length >= 32)
            {
                int teddyHit = IndexOfAnyTeddySse(span, ref start, searchLen, out i);
                if (teddyHit >= 0) return teddyHit;
                if (i >= searchLen) return -1;
            }
            if (_values.Length == 1)
            {
                string single = _values[0];
                ReadOnlySpan<char> rest = i == 0 ? span : span.Slice(i);
                int hit = _comparison == StringComparison.Ordinal
                    ? IndexOfSingleOrdinal(rest, single)
                    : MemoryExtensionsExtras.IndexOf(rest, single.AsSpan(), StringComparison.OrdinalIgnoreCase);
                return hit < 0 ? -1 : i + hit;
            }

            bool hasNonAscii = _nonAsciiValues != null;
            if (_useSimd && i + 8 <= searchLen)
            {
                int hit = AdvSimd.Arm64.IsSupported
                    ? IndexOfAnyAdvSimd(span, ref start, i, searchLen, hasNonAscii, out i)
                    : IndexOfAnySse(span, ref start, i, searchLen, hasNonAscii, out i);
                if (hit >= 0) return hit;
            }
            string[][] buckets = _asciiBuckets;
            for (; i < searchLen; i++)
            {
                char c = Unsafe.Add(ref start, i);
                if (c < 128)
                {
                    if (buckets != null && buckets[c] is { } bucket && MatchBucket(span, ref start, i, bucket)) return i;
                }
                else if (hasNonAscii && MatchNonAscii(span, i, c))
                {
                    return i;
                }
            }
            return -1;
        }

        private int IndexOfAnyTeddySse(ReadOnlySpan<char> span, ref char start, int searchLen, out int index)
        {
            ref ushort uStart = ref Unsafe.As<char, ushort>(ref start);
            Vector128<ushort> nonAsciiMask = Vector128.Create((ushort)0xFF80);
            Vector128<ushort> v0 = Vector128.LoadUnsafe(ref uStart, 0);
            Vector128<ushort> v1 = Vector128.LoadUnsafe(ref uStart, 8);
            if (Sse2.MoveMask(Sse2.CompareEqual(Sse2.And(Sse2.Or(v0, v1), nonAsciiMask), Vector128<ushort>.Zero).AsByte()) != 0xFFFF)
            {
                index = 0;
                return -1;
            }
            Vector128<byte> p0 = Sse2.PackUnsignedSaturate(v0.AsInt16(), v1.AsInt16());
            Vector128<byte> nibble = Vector128.Create((byte)15);
            Vector128<byte> lo0 = _teddyLo0, hi0 = _teddyHi0;
            Vector128<byte> lo1 = _teddyLo1, hi1 = _teddyHi1;
            Vector128<byte> lo2 = _teddyLo2, hi2 = _teddyHi2;
            bool three = _teddyPrefixLen == 3;
            int i = 0;
            for (; i + 16 <= searchLen && i + 32 <= span.Length; i += 16)
            {
                Vector128<ushort> v2 = Vector128.LoadUnsafe(ref uStart, (nuint)(i + 16));
                Vector128<ushort> v3 = Vector128.LoadUnsafe(ref uStart, (nuint)(i + 24));
                if (Sse2.MoveMask(Sse2.CompareEqual(Sse2.And(Sse2.Or(v2, v3), nonAsciiMask), Vector128<ushort>.Zero).AsByte()) != 0xFFFF)
                    break;
                Vector128<byte> pNext = Sse2.PackUnsignedSaturate(v2.AsInt16(), v3.AsInt16());
                Vector128<byte> p1 = Ssse3.AlignRight(pNext, p0, 1);
                Vector128<byte> m0 = Sse2.And(
                    Ssse3.Shuffle(lo0, Sse2.And(p0, nibble)),
                    Ssse3.Shuffle(hi0, Sse2.And(Sse2.ShiftRightLogical(p0.AsUInt16(), 4).AsByte(), nibble)));
                Vector128<byte> m1 = Sse2.And(
                    Ssse3.Shuffle(lo1, Sse2.And(p1, nibble)),
                    Ssse3.Shuffle(hi1, Sse2.And(Sse2.ShiftRightLogical(p1.AsUInt16(), 4).AsByte(), nibble)));
                Vector128<byte> both = Sse2.And(m0, m1);
                if (three)
                {
                    Vector128<byte> p2 = Ssse3.AlignRight(pNext, p0, 2);
                    Vector128<byte> m2 = Sse2.And(
                        Ssse3.Shuffle(lo2, Sse2.And(p2, nibble)),
                        Ssse3.Shuffle(hi2, Sse2.And(Sse2.ShiftRightLogical(p2.AsUInt16(), 4).AsByte(), nibble)));
                    both = Sse2.And(both, m2);
                }
                int hits = ~Sse2.MoveMask(Sse2.CompareEqual(both, Vector128<byte>.Zero)) & 0xFFFF;
                while (hits != 0)
                {
                    int lane = BitOperations.TrailingZeroCount(hits);
                    int pos = i + lane;
                    if (MatchTeddyMask(span, ref start, pos, both.GetElement(lane)))
                    {
                        index = i;
                        return pos;
                    }
                    hits &= hits - 1;
                }
                p0 = pNext;
            }
            index = i;
            return -1;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool MatchTeddyMask(ReadOnlySpan<char> span, ref char start, int pos, byte mask)
        {
            int remaining = span.Length - pos;
            bool ordinal = _comparison == StringComparison.Ordinal;
            string[][] tBuckets = _teddyBuckets;
            while (mask != 0)
            {
                int b = BitOperations.TrailingZeroCount(mask);
                string[] bucket = tBuckets[b];
                for (int k = 0; k < bucket.Length; k++)
                {
                    string needle = bucket[k];
                    if (needle.Length > remaining) continue;
                    if (ordinal)
                    {
                        if (Unsafe.Add(ref start, pos) == needle[0]
                            && span.Slice(pos + 1, needle.Length - 1).SequenceEqual(needle.AsSpan(1)))
                            return true;
                    }
                    else if (MemoryExtensionsExtras.EqualsOrdinalIgnoreCaseCore(span.Slice(pos, needle.Length), needle.AsSpan()))
                    {
                        return true;
                    }
                }
                mask &= (byte)(mask - 1);
            }
            return false;
        }

        private static int IndexOfSingleOrdinal(ReadOnlySpan<char> span, string needle)
        {
            char c0 = needle[0];
            if (needle.Length == 1) return span.IndexOf(c0);
            int limit = span.Length - needle.Length;
            ReadOnlySpan<char> firstChars = span.Slice(0, limit + 1);
            char c1 = needle[1];
            ReadOnlySpan<char> tail = needle.AsSpan(2);
            ref char rSpan = ref MemoryMarshal.GetReference(span);
            int pos = 0;
            while (pos <= limit)
            {
                int hit = firstChars.Slice(pos).IndexOf(c0);
                if (hit < 0) return -1;
                pos += hit;
                if (Unsafe.Add(ref rSpan, pos + 1) == c1
                    && (tail.Length == 0 || span.Slice(pos + 2, tail.Length).SequenceEqual(tail)))
                    return pos;
                pos++;
            }
            return -1;
        }

        private int IndexOfAnySse(ReadOnlySpan<char> span, ref char start, int i, int searchLen, bool hasNonAscii, out int index)
        {
            ref ushort uStart = ref Unsafe.As<char, ushort>(ref start);
            Vector128<byte> bitmap = _asciiBitmap;
            Vector128<byte> bits = Vector128.Create((byte)1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0);
            Vector128<byte> nibble = Vector128.Create((byte)15);
            Vector128<ushort> nonAsciiMask = Vector128.Create((ushort)0xFF80);
            Vector128<byte> evenByte = Vector128.Create((ushort)0x00FF).AsByte();
            string[][] buckets = _asciiBuckets;
            for (; i + 8 <= searchLen; i += 8)
            {
                Vector128<ushort> v = Vector128.LoadUnsafe(ref uStart, (nuint)i);
                Vector128<ushort> isAscii = Sse2.CompareEqual(Sse2.And(v, nonAsciiMask), Vector128<ushort>.Zero);
                Vector128<byte> high = Sse2.And(Sse2.ShiftRightLogical(v, 4).AsByte(), nibble);
                Vector128<byte> found = Sse2.And(Ssse3.Shuffle(bitmap, Sse2.And(v.AsByte(), nibble)), Ssse3.Shuffle(bits, high));
                found = Sse2.And(found, Sse2.And(isAscii.AsByte(), evenByte));
                if (hasNonAscii) found = Sse2.Or(found, Sse2.AndNot(isAscii.AsByte(), evenByte));
                int outside = Sse2.MoveMask(Sse2.CompareEqual(found.AsUInt16(), Vector128<ushort>.Zero).AsByte());
                int hits = ~outside & 0x5555;
                while (hits != 0)
                {
                    int pos = i + (BitOperations.TrailingZeroCount(hits) >> 1);
                    char c = Unsafe.Add(ref start, pos);
                    if (!hasNonAscii)
                    {
                        if (MatchBucket(span, ref start, pos, buckets[c])) { index = i; return pos; }
                    }
                    else if (c < 128)
                    {
                        if (buckets != null && buckets[c] is { } bucket && MatchBucket(span, ref start, pos, bucket)) { index = i; return pos; }
                    }
                    else if (MatchNonAscii(span, pos, c))
                    {
                        index = i;
                        return pos;
                    }
                    hits &= hits - 1;
                }
            }
            index = i;
            return -1;
        }

        private int IndexOfAnyAdvSimd(ReadOnlySpan<char> span, ref char start, int i, int searchLen, bool hasNonAscii, out int index)
        {
            ref ushort uStart = ref Unsafe.As<char, ushort>(ref start);
            Vector128<byte> bitmap = _asciiBitmap;
            Vector128<byte> bits = Vector128.Create((byte)1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0);
            Vector128<byte> nibble = Vector128.Create((byte)15);
            Vector128<ushort> nonAsciiMask = Vector128.Create((ushort)0xFF80);
            Vector128<byte> evenByte = Vector128.Create((ushort)0x00FF).AsByte();
            Vector128<ushort> allOnes = Vector128.Create((ushort)0xFFFF);
            string[][] buckets = _asciiBuckets;
            for (; i + 8 <= searchLen; i += 8)
            {
                Vector128<ushort> v = Vector128.LoadUnsafe(ref uStart, (nuint)i);
                Vector128<ushort> isAscii = AdvSimd.CompareEqual(AdvSimd.And(v, nonAsciiMask), Vector128<ushort>.Zero);
                Vector128<byte> high = AdvSimd.And(AdvSimd.ShiftRightLogical(v, 4).AsByte(), nibble);
                Vector128<byte> found = AdvSimd.And(
                    AdvSimd.Arm64.VectorTableLookup(bitmap, AdvSimd.And(v.AsByte(), nibble)),
                    AdvSimd.Arm64.VectorTableLookup(bits, high));
                found = AdvSimd.And(found, AdvSimd.And(isAscii.AsByte(), evenByte));
                if (hasNonAscii) found = AdvSimd.Or(found, AdvSimd.BitwiseClear(evenByte, isAscii.AsByte()));
                Vector128<ushort> hitsVec = AdvSimd.Xor(AdvSimd.CompareEqual(found.AsUInt16(), Vector128<ushort>.Zero), allOnes);
                Vector64<byte> narrow = AdvSimd.ShiftRightLogicalNarrowingLower(hitsVec, 4);
                ulong mask = Vector128.Create(narrow, narrow).AsUInt64().GetElement(0) & 0x0101010101010101UL;
                while (mask != 0)
                {
                    int pos = i + (BitOperations.TrailingZeroCount(mask) >> 3);
                    char c = Unsafe.Add(ref start, pos);
                    if (!hasNonAscii)
                    {
                        if (MatchBucket(span, ref start, pos, buckets[c])) { index = i; return pos; }
                    }
                    else if (c < 128)
                    {
                        if (buckets != null && buckets[c] is { } bucket && MatchBucket(span, ref start, pos, bucket)) { index = i; return pos; }
                    }
                    else if (MatchNonAscii(span, pos, c))
                    {
                        index = i;
                        return pos;
                    }
                    mask &= mask - 1;
                }
            }
            index = i;
            return -1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool MatchBucket(ReadOnlySpan<char> span, ref char start, int pos, string[] bucket)
        {
            int remaining = span.Length - pos;
            bool ordinal = _comparison == StringComparison.Ordinal;
            for (int k = 0; k < bucket.Length; k++)
            {
                string needle = bucket[k];
                if (needle.Length > remaining) continue;
                if (needle.Length == 1) return true;
                char c1 = needle[1];
                char sc1 = Unsafe.Add(ref start, pos + 1);
                if (ordinal)
                {
                    if (sc1 == c1 && (needle.Length == 2 || span.Slice(pos + 2, needle.Length - 2).SequenceEqual(needle.AsSpan(2))))
                        return true;
                }
                else if (c1 < 128)
                {
                    uint c1Fold = (uint)(c1 | 0x20);
                    if ((sc1 == c1 || (c1Fold - 'a' <= 'z' - 'a' && (uint)(sc1 | 0x20) == c1Fold))
                        && (needle.Length == 2 || MemoryExtensionsExtras.EqualsOrdinalIgnoreCaseCore(span.Slice(pos + 2, needle.Length - 2), needle.AsSpan(2))))
                        return true;
                }
                else if (MemoryExtensionsExtras.EqualsOrdinalIgnoreCaseCore(span.Slice(pos + 1, needle.Length - 1), needle.AsSpan(1)))
                {
                    return true;
                }
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool MatchNonAscii(ReadOnlySpan<char> span, int pos, char c)
        {
            int remaining = span.Length - pos;
            string[] nonAscii = _nonAsciiValues;
            int[] firstUpper = _nonAsciiFirstUpper;
            bool ordinal = _comparison == StringComparison.Ordinal;
            int cUpper = ordinal ? c : OrdinalCasing.ToUpper(c);
            for (int k = 0; k < nonAscii.Length; k++)
            {
                string needle = nonAscii[k];
                if (needle.Length > remaining) continue;
                if (c != needle[0] && cUpper != firstUpper[k]) continue;
                if (needle.Length == 1) return true;
                if (ordinal)
                {
                    if (span.Slice(pos, needle.Length).SequenceEqual(needle.AsSpan())) return true;
                }
                else if (MemoryExtensionsExtras.EqualsOrdinalIgnoreCaseCore(span.Slice(pos, needle.Length), needle.AsSpan()))
                {
                    return true;
                }
            }
            return false;
        }
    }

    [Shadows("System.Buffers.SearchValues`1")]
    public class SearchValuesImpl<T> where T : IEquatable<T>
    {
        /// <summary>Membership by code unit (byte or char value); codes past the end are not members.</summary>
        internal readonly bool[] Map;

        /// <summary>
        /// For a byte set of ASCII values only: bit (v >> 4) of entry (v &amp; 15) set for each value v, the table .NET's IndexOfAnyAsciiSearcher
        /// shuffles with Ssse3 or AdvSimd (Base64's validation and the HTTP parsers' sets are such sets).
        /// </summary>
        internal readonly Vector128<byte> AsciiBitmap;
        internal readonly bool AsciiBytes;
        internal readonly bool MixedChars;

        internal SearchValuesImpl(bool[] map)
        {
            Map = map;
            if ((typeof(T) != typeof(byte) && typeof(T) != typeof(char)) || map == null || (!Ssse3.IsSupported && !AdvSimd.Arm64.IsSupported)) return;
            bool hasNonAscii = false;
            for (int v = 128; v < map.Length; v++) if (map[v]) { hasNonAscii = true; break; }
            if (hasNonAscii && typeof(T) == typeof(byte)) return;
            Span<byte> table = stackalloc byte[16];
            table.Clear();
            for (int v = 0; v < 128 && v < map.Length; v++) if (map[v]) table[v & 15] |= (byte)(1 << (v >> 4));
            AsciiBitmap = Vector128.Create((ReadOnlySpan<byte>)table);
            if (hasNonAscii) MixedChars = true;
            else AsciiBytes = true;
        }

        /// <summary>
        /// The first index whose byte is (<paramref name="member"/>) or is not a member, 16 bytes at a time: each byte's low nibble picks its
        /// bitmap row, its high nibble the bit (zero for bytes from 128 on, never members). The same answers as the scalar loop.
        /// </summary>
        internal static int IndexOfAsciiBytes(ReadOnlySpan<T> span, SearchValuesImpl<T> values, bool member)
        {
            ref byte start = ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(span));
            int n = span.Length, i = 0;
            bool[] map = values.Map;
            ref bool mapRef = ref MemoryMarshal.GetArrayDataReference(map);
            if (n < 16)
            {
                for (; i < n; i++) if (Unsafe.Add(ref mapRef, Unsafe.Add(ref start, i)) == member) return i;
                return -1;
            }
            Vector128<byte> bitmap = values.AsciiBitmap;
            if (AdvSimd.Arm64.IsSupported) return IndexOfAsciiBytesAdvSimd(ref start, n, bitmap, map, member);
            Vector128<byte> bits = Vector128.Create((byte)1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0);
            Vector128<byte> nibble = Vector128.Create((byte)15);
            for (; i + 16 <= n; i += 16)
            {
                Vector128<byte> v = Vector128.LoadUnsafe(ref start, (nuint)i);
                Vector128<byte> high = Sse2.And(Sse2.ShiftRightLogical(v.AsUInt16(), 4).AsByte(), nibble);
                Vector128<byte> found = Sse2.And(Ssse3.Shuffle(bitmap, Sse2.And(v, nibble)), Ssse3.Shuffle(bits, high));
                int outside = Sse2.MoveMask(Sse2.CompareEqual(found, Vector128<byte>.Zero));
                int hits = member ? ~outside & 0xFFFF : outside;
                if (hits != 0) return i + BitOperations.TrailingZeroCount(hits);
            }
            for (; i < n; i++) if (Unsafe.Add(ref mapRef, Unsafe.Add(ref start, i)) == member) return i;
            return -1;
        }

        private static int IndexOfAsciiBytesAdvSimd(ref byte start, int n, Vector128<byte> bitmap, bool[] map, bool member)
        {
            Vector128<byte> bits = Vector128.Create((byte)1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0);
            Vector128<byte> nibble = Vector128.Create((byte)15);
            Vector128<byte> flip = member ? Vector128.Create((byte)255) : Vector128<byte>.Zero;
            int i = 0;
            for (; i + 16 <= n; i += 16)
            {
                Vector128<byte> v = Vector128.LoadUnsafe(ref start, (nuint)i);
                Vector128<byte> found = AdvSimd.And(AdvSimd.Arm64.VectorTableLookup(bitmap, AdvSimd.And(v, nibble)), AdvSimd.Arm64.VectorTableLookup(bits, AdvSimd.ShiftRightLogical(v, 4)));
                Vector128<byte> hits = AdvSimd.Xor(AdvSimd.CompareEqual(found, Vector128<byte>.Zero), flip);
                // four bits a byte (SHRN): arm64 has no move-mask instruction
                Vector64<byte> narrow = AdvSimd.ShiftRightLogicalNarrowingLower(hits.AsUInt16(), 4);
                ulong mask = Vector128.Create(narrow, narrow).AsUInt64().GetElement(0);
                if (mask != 0) return i + (BitOperations.TrailingZeroCount(mask) >> 2);
            }
            ref bool mapRef = ref MemoryMarshal.GetArrayDataReference(map);
            for (; i < n; i++) if (Unsafe.Add(ref mapRef, Unsafe.Add(ref start, i)) == member) return i;
            return -1;
        }

        /// <summary>
        /// The first index whose UTF-16 char is (<paramref name="member"/>) or is not a member of an ASCII-only set,
        /// 8 chars at a time: even lanes look up the ASCII nibble bitmap while non-ASCII chars (any bit in 0xFF80 set)
        /// and odd bytes are masked to zero so non-ASCII chars never match.
        /// </summary>
        internal static int IndexOfCharsSimd(ReadOnlySpan<T> span, SearchValuesImpl<T> values, bool member, bool hasNonAscii)
        {
            ref ushort start = ref Unsafe.As<T, ushort>(ref MemoryMarshal.GetReference(span));
            int n = span.Length, i = 0;
            Vector128<byte> bitmap = values.AsciiBitmap;
            bool[] map = values.Map;
            int mapLen = map.Length;
            if (AdvSimd.Arm64.IsSupported) return IndexOfCharsSimdAdvSimd(ref start, n, bitmap, map, member, hasNonAscii);
            Vector128<byte> bits = Vector128.Create((byte)1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0);
            Vector128<byte> nibble = Vector128.Create((byte)15);
            Vector128<ushort> nonAsciiMask = Vector128.Create((ushort)0xFF80);
            Vector128<byte> evenByte = Vector128.Create((ushort)0x00FF).AsByte();
            for (; i + 8 <= n; i += 8)
            {
                Vector128<ushort> v = Vector128.LoadUnsafe(ref start, (nuint)i);
                Vector128<ushort> isAscii = Sse2.CompareEqual(Sse2.And(v, nonAsciiMask), Vector128<ushort>.Zero);
                Vector128<byte> high = Sse2.And(Sse2.ShiftRightLogical(v, 4).AsByte(), nibble);
                Vector128<byte> found = Sse2.And(Ssse3.Shuffle(bitmap, Sse2.And(v.AsByte(), nibble)), Ssse3.Shuffle(bits, high));
                found = Sse2.And(found, Sse2.And(isAscii.AsByte(), evenByte));
                if (!hasNonAscii)
                {
                    int outside = Sse2.MoveMask(Sse2.CompareEqual(found.AsUInt16(), Vector128<ushort>.Zero).AsByte());
                    int hits = member ? ~outside & 0xFFFF : outside;
                    if (hits != 0) return i + (BitOperations.TrailingZeroCount(hits) >> 1);
                }
                else if (member)
                {
                    Vector128<byte> cand = Sse2.Or(found, Sse2.AndNot(isAscii.AsByte(), evenByte));
                    int hits = ~Sse2.MoveMask(Sse2.CompareEqual(cand.AsUInt16(), Vector128<ushort>.Zero).AsByte()) & 0x5555;
                    while (hits != 0)
                    {
                        int pos = i + (BitOperations.TrailingZeroCount(hits) >> 1);
                        uint c = Unsafe.Add(ref start, pos);
                        if (c < 128 || (c < (uint)mapLen && map[c])) return pos;
                        hits &= hits - 1;
                    }
                }
                else
                {
                    int hits = Sse2.MoveMask(Sse2.CompareEqual(found.AsUInt16(), Vector128<ushort>.Zero).AsByte()) & 0x5555;
                    while (hits != 0)
                    {
                        int pos = i + (BitOperations.TrailingZeroCount(hits) >> 1);
                        uint c = Unsafe.Add(ref start, pos);
                        if (c < 128 || c >= (uint)mapLen || !map[c]) return pos;
                        hits &= hits - 1;
                    }
                }
            }
            for (; i < n; i++)
            {
                uint c = Unsafe.Add(ref start, i);
                if ((c < (uint)mapLen && map[c]) == member) return i;
            }
            return -1;
        }

        private static int IndexOfCharsSimdAdvSimd(ref ushort start, int n, Vector128<byte> bitmap, bool[] map, bool member, bool hasNonAscii)
        {
            Vector128<byte> bits = Vector128.Create((byte)1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0);
            Vector128<byte> nibble = Vector128.Create((byte)15);
            Vector128<ushort> nonAsciiMask = Vector128.Create((ushort)0xFF80);
            Vector128<byte> evenByte = Vector128.Create((ushort)0x00FF).AsByte();
            Vector128<ushort> flip = member ? Vector128.Create((ushort)0xFFFF) : Vector128<ushort>.Zero;
            int mapLen = map.Length;
            int i = 0;
            for (; i + 8 <= n; i += 8)
            {
                Vector128<ushort> v = Vector128.LoadUnsafe(ref start, (nuint)i);
                Vector128<ushort> isAscii = AdvSimd.CompareEqual(AdvSimd.And(v, nonAsciiMask), Vector128<ushort>.Zero);
                Vector128<byte> high = AdvSimd.And(AdvSimd.ShiftRightLogical(v, 4).AsByte(), nibble);
                Vector128<byte> found = AdvSimd.And(
                    AdvSimd.Arm64.VectorTableLookup(bitmap, AdvSimd.And(v.AsByte(), nibble)),
                    AdvSimd.Arm64.VectorTableLookup(bits, high));
                found = AdvSimd.And(found, AdvSimd.And(isAscii.AsByte(), evenByte));
                if (!hasNonAscii)
                {
                    Vector128<ushort> hits = AdvSimd.Xor(AdvSimd.CompareEqual(found.AsUInt16(), Vector128<ushort>.Zero), flip);
                    Vector64<byte> narrow = AdvSimd.ShiftRightLogicalNarrowingLower(hits, 4);
                    ulong mask = Vector128.Create(narrow, narrow).AsUInt64().GetElement(0);
                    if (mask != 0) return i + (BitOperations.TrailingZeroCount(mask) >> 3);
                }
                else
                {
                    Vector128<byte> cand = member ? AdvSimd.Or(found, AdvSimd.BitwiseClear(evenByte, isAscii.AsByte())) : found;
                    Vector128<ushort> hitsVec = AdvSimd.Xor(AdvSimd.CompareEqual(cand.AsUInt16(), Vector128<ushort>.Zero), flip);
                    Vector64<byte> narrow = AdvSimd.ShiftRightLogicalNarrowingLower(hitsVec, 4);
                    ulong mask = Vector128.Create(narrow, narrow).AsUInt64().GetElement(0) & 0x0101010101010101UL;
                    while (mask != 0)
                    {
                        int pos = i + (BitOperations.TrailingZeroCount(mask) >> 3);
                        uint c = Unsafe.Add(ref start, pos);
                        if (c < 128 || (c < (uint)mapLen && map[c]) == member) return pos;
                        mask &= mask - 1;
                    }
                }
            }
            for (; i < n; i++)
            {
                uint c = Unsafe.Add(ref start, i);
                if ((c < (uint)mapLen && map[c]) == member) return i;
            }
            return -1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Contains(T value) => typeof(T) == typeof(string) ? ContainsValue(value) : Has(Code(value));

        internal virtual bool ContainsValue(T value) => Has(Code(value));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool Has(int code)
        {
            if (typeof(T) == typeof(byte)) return Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Map), (byte)code);
            bool[] map = Map;
            return (uint)code < (uint)map.Length && map[code];
        }

        // The internal virtual surface of System.Buffers.SearchValues<T> that MemoryExtensions' IL calls (values.IndexOfAny(span), ...):
        // MemoryExtensions served from the framework's IL (tests/slicer.sh's MemoryExtensions slice) binds to these on this shadow.
        // Not virtual here (a callvirt to them still binds): virtual slots would be lowered for every SearchValues<T>
        // instantiation whether a program searches with it or not.
        internal int IndexOfAny(ReadOnlySpan<T> span) => IndexOf(span, true);
        internal int IndexOfAnyExcept(ReadOnlySpan<T> span) => IndexOf(span, false);
        internal int LastIndexOfAny(ReadOnlySpan<T> span) => LastIndexOf(span, true);
        internal int LastIndexOfAnyExcept(ReadOnlySpan<T> span) => LastIndexOf(span, false);
        internal bool ContainsAny(ReadOnlySpan<T> span) => IndexOf(span, true) >= 0;
        internal bool ContainsAnyExcept(ReadOnlySpan<T> span) => IndexOf(span, false) >= 0;
        internal int IndexOfAnyMultiString(ReadOnlySpan<char> span) => ((StringSearchValues)(object)this).IndexOfAny(span);

        internal int IndexOf(ReadOnlySpan<T> span, bool member)
        {
            if (typeof(T) == typeof(string)) return ((StringSearchValues)(object)this).IndexOfStrings(Unsafe.As<ReadOnlySpan<T>, ReadOnlySpan<string>>(ref span), member);
            if (typeof(T) == typeof(byte) && AsciiBytes) return IndexOfAsciiBytes(span, this, member);
            if (typeof(T) == typeof(char) && (AsciiBytes || MixedChars)) return IndexOfCharsSimd(span, this, member, MixedChars);
            bool[] map = Map;
            int mapLen = map.Length;
            for (int i = 0; i < span.Length; i++)
            {
                uint code = (uint)Code(span[i]);
                if ((code < (uint)mapLen && map[code]) == member) return i;
            }
            return -1;
        }

        internal int LastIndexOf(ReadOnlySpan<T> span, bool member)
        {
            if (typeof(T) == typeof(string)) return ((StringSearchValues)(object)this).LastIndexOfStrings(Unsafe.As<ReadOnlySpan<T>, ReadOnlySpan<string>>(ref span), member);
            bool[] map = Map;
            int mapLen = map.Length;
            for (int i = span.Length - 1; i >= 0; i--)
            {
                uint code = (uint)Code(span[i]);
                if ((code < (uint)mapLen && map[code]) == member) return i;
            }
            return -1;
        }

        // Reinterpreted, not (char)(object)value: the cast through object boxed every character the HTTP
        // parser classified (the typeof test folds after monomorphization; the box didn't).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int Code(T value) => typeof(T) == typeof(char) ? Unsafe.As<T, char>(ref value) : Unsafe.As<T, byte>(ref value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static SearchValuesImpl<T> Of(SearchValues<T> values)
        {
            if (values == null) throw new ArgumentNullException("values");
            return (SearchValuesImpl<T>)(object)values;
        }
    }

    [ShadowMembers("System.MemoryExtensions")]
    internal static class SearchValuesMemoryExtensions
    {
        public static int IndexOfAny<T>(ReadOnlySpan<T> span, SearchValues<T> values) where T : IEquatable<T> => SearchValuesImpl<T>.Of(values).IndexOf(span, true);
        public static int IndexOfAny<T>(Span<T> span, SearchValues<T> values) where T : IEquatable<T> => SearchValuesImpl<T>.Of(values).IndexOf((ReadOnlySpan<T>)span, true);
        public static int IndexOfAnyExcept<T>(ReadOnlySpan<T> span, SearchValues<T> values) where T : IEquatable<T> => SearchValuesImpl<T>.Of(values).IndexOf(span, false);
        public static int IndexOfAnyExcept<T>(Span<T> span, SearchValues<T> values) where T : IEquatable<T> => SearchValuesImpl<T>.Of(values).IndexOf((ReadOnlySpan<T>)span, false);
        public static int LastIndexOfAny<T>(ReadOnlySpan<T> span, SearchValues<T> values) where T : IEquatable<T> => SearchValuesImpl<T>.Of(values).LastIndexOf(span, true);
        public static int LastIndexOfAny<T>(Span<T> span, SearchValues<T> values) where T : IEquatable<T> => SearchValuesImpl<T>.Of(values).LastIndexOf((ReadOnlySpan<T>)span, true);
        public static int LastIndexOfAnyExcept<T>(ReadOnlySpan<T> span, SearchValues<T> values) where T : IEquatable<T> => SearchValuesImpl<T>.Of(values).LastIndexOf(span, false);
        public static int LastIndexOfAnyExcept<T>(Span<T> span, SearchValues<T> values) where T : IEquatable<T> => SearchValuesImpl<T>.Of(values).LastIndexOf((ReadOnlySpan<T>)span, false);
        public static bool ContainsAny<T>(ReadOnlySpan<T> span, SearchValues<T> values) where T : IEquatable<T> => SearchValuesImpl<T>.Of(values).IndexOf(span, true) >= 0;
        public static bool ContainsAny<T>(Span<T> span, SearchValues<T> values) where T : IEquatable<T> => SearchValuesImpl<T>.Of(values).IndexOf((ReadOnlySpan<T>)span, true) >= 0;
        public static bool ContainsAnyExcept<T>(ReadOnlySpan<T> span, SearchValues<T> values) where T : IEquatable<T> => SearchValuesImpl<T>.Of(values).IndexOf(span, false) >= 0;
        public static bool ContainsAnyExcept<T>(Span<T> span, SearchValues<T> values) where T : IEquatable<T> => SearchValuesImpl<T>.Of(values).IndexOf((ReadOnlySpan<T>)span, false) >= 0;

        public static int IndexOfAny(ReadOnlySpan<char> span, SearchValues<string> values)
        {
            if (values == null) throw new ArgumentNullException("values");
            return ((StringSearchValues)(object)values).IndexOfAny(span);
        }
        public static int IndexOfAny(Span<char> span, SearchValues<string> values) => IndexOfAny((ReadOnlySpan<char>)span, values);
        public static bool ContainsAny(ReadOnlySpan<char> span, SearchValues<string> values) => IndexOfAny(span, values) >= 0;
        public static bool ContainsAny(Span<char> span, SearchValues<string> values) => IndexOfAny((ReadOnlySpan<char>)span, values) >= 0;
    }
}
