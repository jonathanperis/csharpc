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
        private readonly string[] _values;
        private readonly StringComparison _comparison;

        internal StringSearchValues(ReadOnlySpan<string> values, StringComparison comparison) : base(null)
        {
            _comparison = comparison;
            _set = new HashSet<string>(comparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            foreach (string value in values)
            {
                if (value == null) throw new ArgumentNullException("values");
                _set.Add(value);
            }
            _values = new string[_set.Count];
            _set.CopyTo(_values);
        }

        internal override bool ContainsValue(string value) => value != null && _set.Contains(value);

        // The first position where any of the strings starts, as SearchValues<string>.IndexOfAny reports it.
        internal int IndexOfAny(ReadOnlySpan<char> span)
        {
            for (int i = 0; i < span.Length; i++)
                foreach (string value in _values)
                    if (value.Length <= span.Length - i && span.Slice(i, value.Length).Equals(value.AsSpan(), _comparison)) return i;
            foreach (string value in _values) if (value.Length == 0) return 0;
            return -1;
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

        internal SearchValuesImpl(bool[] map)
        {
            Map = map;
            if ((typeof(T) != typeof(byte) && typeof(T) != typeof(char)) || map == null || (!Ssse3.IsSupported && !AdvSimd.Arm64.IsSupported)) return;
            for (int v = 128; v < map.Length; v++) if (map[v]) return;
            Span<byte> table = stackalloc byte[16];
            table.Clear();
            for (int v = 0; v < 128 && v < map.Length; v++) if (map[v]) table[v & 15] |= (byte)(1 << (v >> 4));
            AsciiBitmap = Vector128.Create((ReadOnlySpan<byte>)table);
            AsciiBytes = true;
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
        internal static int IndexOfAsciiChars(ReadOnlySpan<T> span, SearchValuesImpl<T> values, bool member)
        {
            ref ushort start = ref Unsafe.As<T, ushort>(ref MemoryMarshal.GetReference(span));
            int n = span.Length, i = 0;
            Vector128<byte> bitmap = values.AsciiBitmap;
            if (AdvSimd.Arm64.IsSupported) return IndexOfAsciiCharsAdvSimd(ref start, n, bitmap, values.Map, member);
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
                int outside = Sse2.MoveMask(Sse2.CompareEqual(found.AsUInt16(), Vector128<ushort>.Zero).AsByte());
                int hits = member ? ~outside & 0xFFFF : outside;
                if (hits != 0) return i + (BitOperations.TrailingZeroCount(hits) >> 1);
            }
            bool[] map = values.Map;
            int mapLen = map.Length;
            for (; i < n; i++)
            {
                uint c = Unsafe.Add(ref start, i);
                if ((c < (uint)mapLen && map[c]) == member) return i;
            }
            return -1;
        }

        private static int IndexOfAsciiCharsAdvSimd(ref ushort start, int n, Vector128<byte> bitmap, bool[] map, bool member)
        {
            Vector128<byte> bits = Vector128.Create((byte)1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0);
            Vector128<byte> nibble = Vector128.Create((byte)15);
            Vector128<ushort> nonAsciiMask = Vector128.Create((ushort)0xFF80);
            Vector128<byte> evenByte = Vector128.Create((ushort)0x00FF).AsByte();
            Vector128<ushort> flip = member ? Vector128.Create((ushort)0xFFFF) : Vector128<ushort>.Zero;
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
                Vector128<ushort> hits = AdvSimd.Xor(AdvSimd.CompareEqual(found.AsUInt16(), Vector128<ushort>.Zero), flip);
                Vector64<byte> narrow = AdvSimd.ShiftRightLogicalNarrowingLower(hits, 4);
                ulong mask = Vector128.Create(narrow, narrow).AsUInt64().GetElement(0);
                if (mask != 0) return i + (BitOperations.TrailingZeroCount(mask) >> 3);
            }
            int mapLen = map.Length;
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
            if (typeof(T) == typeof(byte) && AsciiBytes) return IndexOfAsciiBytes(span, this, member);
            if (typeof(T) == typeof(char) && AsciiBytes) return IndexOfAsciiChars(span, this, member);
            bool[] map = Map;
            int mapLen = map.Length;
            ref T start = ref MemoryMarshal.GetReference(span);
            int n = span.Length;
            for (int i = 0; i < n; i++)
            {
                uint code = (uint)Code(Unsafe.Add(ref start, i));
                if ((code < (uint)mapLen && map[code]) == member) return i;
            }
            return -1;
        }

        internal int LastIndexOf(ReadOnlySpan<T> span, bool member)
        {
            bool[] map = Map;
            int mapLen = map.Length;
            ref T start = ref MemoryMarshal.GetReference(span);
            for (int i = span.Length - 1; i >= 0; i--)
            {
                uint code = (uint)Code(Unsafe.Add(ref start, i));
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

        public static int IndexOfAny(ReadOnlySpan<char> span, SearchValues<string> values) =>
            ((StringSearchValues)SearchValuesImpl<string>.Of(values)).IndexOfAny(span);
        public static int IndexOfAny(Span<char> span, SearchValues<string> values) => IndexOfAny((ReadOnlySpan<char>)span, values);
        public static bool ContainsAny(ReadOnlySpan<char> span, SearchValues<string> values) => IndexOfAny(span, values) >= 0;
        public static bool ContainsAny(Span<char> span, SearchValues<string> values) => IndexOfAny((ReadOnlySpan<char>)span, values) >= 0;
    }
}
