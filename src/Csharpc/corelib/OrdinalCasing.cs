// StringComparison.OrdinalIgnoreCase, as .NET's Ordinal.CompareStringIgnoreCase / OrdinalCasing:
// code points (valid surrogate pairs decoded) are upper-cased with the invariant simple mapping and
// compared; the result is the difference of the first differing upper-cased code points, else the
// difference of the lengths. Matches .NET's own Unicode data (what .NET uses in invariant
// globalization mode, which is csharpc's culture model).
#nullable disable
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CsharpcCoreLib
{
    internal static class OrdinalCasing
    {
        [DllImport("__Internal", EntryPoint = "csrt_string_hash_chars")]
        internal static extern unsafe int HashChars(char* chars, int length);

        [DllImport("__Internal", EntryPoint = "csrt_string_hash_seed")]
        private static extern ulong HashSeed();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint Rotl32(uint v, int n) => (v << n) | (v >> (32 - n));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void MarvinBlock(ref uint p0, ref uint p1)
        {
            p1 ^= p0; p0 = Rotl32(p0, 20);
            p0 += p1; p1 = Rotl32(p1, 9);
            p1 ^= p0; p0 = Rotl32(p0, 27);
            p0 += p1; p1 = Rotl32(p1, 19);
        }

        private static void HashUnit(ushort u, ref bool havePending, ref ushort pending, ref uint p0, ref uint p1)
        {
            if (!havePending)
            {
                pending = u;
                havePending = true;
            }
            else
            {
                p0 += (uint)pending | ((uint)u << 16);
                MarvinBlock(ref p0, ref p1);
                havePending = false;
            }
        }

        internal static unsafe int GetHashCode(ReadOnlySpan<char> value)
        {
            fixed (char* p = value) return HashChars(p, value.Length);
        }

        internal static int GetHashCodeOrdinalIgnoreCase(ReadOnlySpan<char> value)
        {
            ulong seed = HashSeed();
            uint p0 = (uint)seed, p1 = (uint)(seed >> 32);
            int len = value.Length;
            int i = 0;
            if (BitConverter.IsLittleEndian)
            {
                ref char r = ref MemoryMarshal.GetReference(value);
                while (len - i >= 2)
                {
                    uint pair = Unsafe.ReadUnaligned<uint>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref r, i)));
                    if ((pair & 0xFF80FF80u) != 0) break;
                    // For ASCII lanes (< 0x80), add 0x1F sets bit 7 at >= 'a' and add 0x05 sets bit 7 at > 'z'; no cross-lane carry.
                    uint mask = ((pair + 0x001F001Fu) & ~(pair + 0x00050005u) & 0x00800080u) >> 2;
                    p0 += pair ^ mask;
                    MarvinBlock(ref p0, ref p1);
                    i += 2;
                }
                if (len - i == 1)
                {
                    char c = Unsafe.Add(ref r, i);
                    if (c < 128)
                    {
                        ushort u = (uint)(c - 'a') <= 'z' - 'a' ? (ushort)(c - 32) : c;
                        p0 += (0x80u << 16) | u;
                        MarvinBlock(ref p0, ref p1);
                        MarvinBlock(ref p0, ref p1);
                        return (int)(p1 ^ p0);
                    }
                }
                else if (i == len)
                {
                    p0 += 0x80u;
                    MarvinBlock(ref p0, ref p1);
                    MarvinBlock(ref p0, ref p1);
                    return (int)(p1 ^ p0);
                }
            }
            bool havePending = false;
            ushort pending = 0;
            for (; i < len;)
            {
                char c = value[i];
                if (c < 128)
                {
                    ushort u = (uint)(c - 'a') <= 'z' - 'a' ? (ushort)(c - 32) : c;
                    HashUnit(u, ref havePending, ref pending, ref p0, ref p1);
                    i++;
                    continue;
                }
                int cp = ToUpper(CodePointAt(value, i, out int width));
                if (width == 2)
                {
                    HashUnit((ushort)(0xD800 + ((cp - 0x10000) >> 10)), ref havePending, ref pending, ref p0, ref p1);
                    HashUnit((ushort)(0xDC00 + ((cp - 0x10000) & 0x3FF)), ref havePending, ref pending, ref p0, ref p1);
                }
                else
                {
                    HashUnit((ushort)cp, ref havePending, ref pending, ref p0, ref p1);
                }
                i += width;
            }
            uint last = havePending ? (0x80u << 16) | pending : 0x80u;
            p0 += last;
            MarvinBlock(ref p0, ref p1);
            MarvinBlock(ref p0, ref p1);
            return (int)(p1 ^ p0);
        }
        // The invariant simple case mappings of the BMP, from .NET's own Unicode data (UnicodeData.g.cs, generated by
        // tools/unicode/GenUnicodeTables.cs).
        private static int Decode(ReadOnlySpan<byte> table, int index) =>
            ((table[index] - '0') << 12) | ((table[index + 1] - '0') << 6) | (table[index + 2] - '0');

        private static char MapCase(char c, ReadOnlySpan<byte> dense, ReadOnlySpan<byte> runs, int runCount)
        {
            if (c < UnicodeData.DenseCaseLimit) return (char)(c + Decode(dense, c * 3));
            int lo = 0, hi = runCount - 1;
            while (lo <= hi)
            {
                int mid = (int)((uint)(lo + hi) >> 1);
                int at = mid * 12;
                int start = Decode(runs, at);
                if (c < start) hi = mid - 1;
                else if (c > Decode(runs, at + 3)) lo = mid + 1;
                else return (c - start) % Decode(runs, at + 6) == 0 ? (char)(c + Decode(runs, at + 9)) : c;
            }
            return c;
        }

        internal static char ToUpperTable(char c)
        {
            if (c < 128) return (uint)(c - 'a') <= 'z' - 'a' ? (char)(c - 32) : c;
            return MapCase(c, UnicodeData.UpperDense, UnicodeData.UpperRuns, UnicodeData.UpperRunCount);
        }

        internal static char ToLowerTable(char c)
        {
            if (c < 128) return (uint)(c - 'A') <= 'Z' - 'A' ? (char)(c + 32) : c;
            return MapCase(c, UnicodeData.LowerDense, UnicodeData.LowerRuns, UnicodeData.LowerRunCount);
        }

        /// <summary>Simple upper-case mapping of a code point for ordinal ignore-case operations.</summary>
        public static int ToUpper(int cp)
        {
            if (cp < 0x10000)
            {
                // .NET's ordinal casing leaves U+017F (long s) alone, unlike some ToUpperInvariant data.
                if (cp == 0x017F) return cp;
                return ToUpperTable((char)cp);
            }
            // Supplementary-plane case pairs (Deseret, Osage, Vithkuqi, Old Hungarian, Garay,
            // Warang Citi, Medefaidrin, Adlam), from .NET 11's Unicode data.
            if (cp >= 0x10428 && cp <= 0x1044F) return cp - 40;
            if (cp >= 0x104D8 && cp <= 0x104FB) return cp - 40;
            if (cp >= 0x10597 && cp <= 0x105BC && cp != 0x105A2 && cp != 0x105B2 && cp != 0x105BA) return cp - 39;
            if (cp >= 0x10CC0 && cp <= 0x10CF2) return cp - 64;
            if (cp >= 0x10D70 && cp <= 0x10D85) return cp - 32;
            if (cp >= 0x118C0 && cp <= 0x118DF) return cp - 32;
            if (cp >= 0x16E60 && cp <= 0x16E7F) return cp - 32;
            if (cp >= 0x1E922 && cp <= 0x1E943) return cp - 34;
            return cp;
        }

        /// <summary>Simple lower-case mapping of a code point (the inverse of the supplementary pairs above).</summary>
        public static int ToLower(int cp)
        {
            if (cp < 0x10000) return ToLowerTable((char)cp);
            if (cp >= 0x10400 && cp <= 0x10427) return cp + 40;
            if (cp >= 0x104B0 && cp <= 0x104D3) return cp + 40;
            if (cp >= 0x10570 && cp <= 0x10595 && cp != 0x1057B && cp != 0x1058B && cp != 0x10593) return cp + 39;
            if (cp >= 0x10C80 && cp <= 0x10CB2) return cp + 64;
            if (cp >= 0x10D50 && cp <= 0x10D65) return cp + 32;
            if (cp >= 0x118A0 && cp <= 0x118BF) return cp + 32;
            if (cp >= 0x16E40 && cp <= 0x16E5F) return cp + 32;
            if (cp >= 0x1E900 && cp <= 0x1E921) return cp + 34;
            return cp;
        }

        /// <summary>Code point at i (a valid surrogate pair decoded, anything else as is) and its length in chars.</summary>
        private static int CodePointAt(ReadOnlySpan<char> s, int i, out int width)
        {
            char c = s[i];
            if (c >= 0xD800 && c <= 0xDBFF && i + 1 < s.Length && s[i + 1] >= 0xDC00 && s[i + 1] <= 0xDFFF)
            {
                width = 2;
                return 0x10000 + ((c - 0xD800) << 10) + (s[i + 1] - 0xDC00);
            }
            width = 1;
            return c;
        }

        public static int Compare(string strA, string strB)
        {
            if ((object)strA == strB) return 0;
            if (strA == null) return -1;
            if (strB == null) return 1;
            return CompareSpan(strA.AsSpan(), strB.AsSpan());
        }

        public static int CompareSpan(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
        {
            int lenA = a.Length, lenB = b.Length;
            int minLen = lenA < lenB ? lenA : lenB;
            ref char rA = ref MemoryMarshal.GetReference(a);
            ref char rB = ref MemoryMarshal.GetReference(b);
            if (Unsafe.AreSame(ref rA, ref rB)) return lenA - lenB;
            int i = 0;
            if (Vector256.IsHardwareAccelerated && minLen >= 16)
            {
                ref ushort uA = ref Unsafe.As<char, ushort>(ref rA);
                ref ushort uB = ref Unsafe.As<char, ushort>(ref rB);
                Vector256<ushort> nonAsciiMask = Vector256.Create((ushort)0xFF80);
                Vector256<ushort> upperA = Vector256.Create((ushort)'A');
                Vector256<ushort> spanAZ = Vector256.Create((ushort)('Z' - 'A'));
                Vector256<ushort> bit20 = Vector256.Create((ushort)0x0020);
                for (; i <= minLen - 16; i += 16)
                {
                    Vector256<ushort> va = Vector256.LoadUnsafe(ref uA, (nuint)i);
                    Vector256<ushort> vb = Vector256.LoadUnsafe(ref uB, (nuint)i);
                    if (va == vb) continue;
                    if (((va | vb) & nonAsciiMask) != Vector256<ushort>.Zero) goto UnicodeTail;
                    va |= Vector256.LessThanOrEqual(va - upperA, spanAZ) & bit20;
                    vb |= Vector256.LessThanOrEqual(vb - upperA, spanAZ) & bit20;
                    if (va != vb) break;
                }
            }
            if (Vector128.IsHardwareAccelerated && minLen - i >= 8)
            {
                ref ushort uA = ref Unsafe.As<char, ushort>(ref rA);
                ref ushort uB = ref Unsafe.As<char, ushort>(ref rB);
                Vector128<ushort> nonAsciiMask = Vector128.Create((ushort)0xFF80);
                Vector128<ushort> upperA = Vector128.Create((ushort)'A');
                Vector128<ushort> spanAZ = Vector128.Create((ushort)('Z' - 'A'));
                Vector128<ushort> bit20 = Vector128.Create((ushort)0x0020);
                for (; i <= minLen - 8; i += 8)
                {
                    Vector128<ushort> va = Vector128.LoadUnsafe(ref uA, (nuint)i);
                    Vector128<ushort> vb = Vector128.LoadUnsafe(ref uB, (nuint)i);
                    if (va == vb) continue;
                    if (((va | vb) & nonAsciiMask) != Vector128<ushort>.Zero) goto UnicodeTail;
                    va |= Vector128.LessThanOrEqual(va - upperA, spanAZ) & bit20;
                    vb |= Vector128.LessThanOrEqual(vb - upperA, spanAZ) & bit20;
                    if (va != vb) break;
                }
            }
            while (i < minLen)
            {
                char x = Unsafe.Add(ref rA, i), y = Unsafe.Add(ref rB, i);
                if (x >= 0x80 || y >= 0x80) goto UnicodeTail;
                if ((uint)(x - 'a') <= 'z' - 'a') x = (char)(x - 32);
                if ((uint)(y - 'a') <= 'z' - 'a') y = (char)(y - 32);
                if (x != y) return x - y;
                i++;
            }
            return lenA - lenB;

        UnicodeTail:
            // Back up if a surrogate pair started at the end of a previously equal vector chunk.
            if (i > 0 && (char.IsHighSurrogate(Unsafe.Add(ref rA, i - 1)) || char.IsHighSurrogate(Unsafe.Add(ref rB, i - 1)))) i--;
            int j = i;
            while (i < lenA && j < lenB)
            {
                char x = Unsafe.Add(ref rA, i), y = Unsafe.Add(ref rB, j);
                if (x < 0x80 && y < 0x80)
                {
                    if ((uint)(x - 'a') <= 'z' - 'a') x = (char)(x - 32);
                    if ((uint)(y - 'a') <= 'z' - 'a') y = (char)(y - 32);
                    if (x != y) return x - y;
                    i++; j++;
                    continue;
                }
                int p = ToUpper(CodePointAt(a, i, out int wa)), q = ToUpper(CodePointAt(b, j, out int wb));
                if (p != q) return p - q;
                i += wa; j += wb;
            }
            return lenA - lenB;
        }

        private static bool EqualsSpan(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
        {
            int len = a.Length;
            if (len == 0) return true;
            ref char rA = ref MemoryMarshal.GetReference(a);
            ref char rB = ref MemoryMarshal.GetReference(b);
            if (Unsafe.AreSame(ref rA, ref rB)) return true;
            int i = 0;
            if (Vector256.IsHardwareAccelerated && len >= 16)
            {
                ref ushort uA = ref Unsafe.As<char, ushort>(ref rA);
                ref ushort uB = ref Unsafe.As<char, ushort>(ref rB);
                Vector256<ushort> nonAsciiMask = Vector256.Create((ushort)0xFF80);
                Vector256<ushort> upperA = Vector256.Create((ushort)'A');
                Vector256<ushort> spanAZ = Vector256.Create((ushort)('Z' - 'A'));
                Vector256<ushort> bit20 = Vector256.Create((ushort)0x0020);
                for (; i <= len - 16; i += 16)
                {
                    Vector256<ushort> va = Vector256.LoadUnsafe(ref uA, (nuint)i);
                    Vector256<ushort> vb = Vector256.LoadUnsafe(ref uB, (nuint)i);
                    if (va == vb) continue;
                    if (((va | vb) & nonAsciiMask) != Vector256<ushort>.Zero) goto UnicodeFallback;
                    va |= Vector256.LessThanOrEqual(va - upperA, spanAZ) & bit20;
                    vb |= Vector256.LessThanOrEqual(vb - upperA, spanAZ) & bit20;
                    if (va != vb) return false;
                }
                if (i < len)
                {
                    int tail = len - 16;
                    Vector256<ushort> va = Vector256.LoadUnsafe(ref uA, (nuint)tail);
                    Vector256<ushort> vb = Vector256.LoadUnsafe(ref uB, (nuint)tail);
                    if (va == vb) return true;
                    if (((va | vb) & nonAsciiMask) != Vector256<ushort>.Zero) goto UnicodeFallback;
                    va |= Vector256.LessThanOrEqual(va - upperA, spanAZ) & bit20;
                    vb |= Vector256.LessThanOrEqual(vb - upperA, spanAZ) & bit20;
                    return va == vb;
                }
                return true;
            }
            if (Vector128.IsHardwareAccelerated && len >= 8)
            {
                ref ushort uA = ref Unsafe.As<char, ushort>(ref rA);
                ref ushort uB = ref Unsafe.As<char, ushort>(ref rB);
                Vector128<ushort> nonAsciiMask = Vector128.Create((ushort)0xFF80);
                Vector128<ushort> upperA = Vector128.Create((ushort)'A');
                Vector128<ushort> spanAZ = Vector128.Create((ushort)('Z' - 'A'));
                Vector128<ushort> bit20 = Vector128.Create((ushort)0x0020);
                for (; i <= len - 8; i += 8)
                {
                    Vector128<ushort> va = Vector128.LoadUnsafe(ref uA, (nuint)i);
                    Vector128<ushort> vb = Vector128.LoadUnsafe(ref uB, (nuint)i);
                    if (va == vb) continue;
                    if (((va | vb) & nonAsciiMask) != Vector128<ushort>.Zero) goto UnicodeFallback;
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
                    if (((va | vb) & nonAsciiMask) != Vector128<ushort>.Zero) goto UnicodeFallback;
                    va |= Vector128.LessThanOrEqual(va - upperA, spanAZ) & bit20;
                    vb |= Vector128.LessThanOrEqual(vb - upperA, spanAZ) & bit20;
                    return va == vb;
                }
                return true;
            }
            for (; i < len; i++)
            {
                char x = Unsafe.Add(ref rA, i), y = Unsafe.Add(ref rB, i);
                if (x == y) continue;
                if (x >= 0x80 || y >= 0x80) goto UnicodeFallback;
                if ((uint)(x - 'a') <= 'z' - 'a') x = (char)(x - 32);
                if ((uint)(y - 'a') <= 'z' - 'a') y = (char)(y - 32);
                if (x != y) return false;
            }
            return true;

        UnicodeFallback:
            if (i > 0 && (char.IsHighSurrogate(Unsafe.Add(ref rA, i - 1)) || char.IsHighSurrogate(Unsafe.Add(ref rB, i - 1)))) i--;
            return CompareSpan(a.Slice(i), b.Slice(i)) == 0;
        }

        /// <summary>string.Equals(s, ascii, OrdinalIgnoreCase) with a non-null ASCII constant (BclValueTypes).</summary>
        public static bool EqualsAsciiIgnoreCase(string s, string ascii)
        {
            if (s == null || s.Length != ascii.Length) return false;
            int len = s.Length;
            ref char rA = ref MemoryMarshal.GetReference(s.AsSpan());
            ref char rB = ref MemoryMarshal.GetReference(ascii.AsSpan());
            int i = 0;
            if (Vector128.IsHardwareAccelerated && len >= 8)
            {
                ref ushort uA = ref Unsafe.As<char, ushort>(ref rA);
                ref ushort uB = ref Unsafe.As<char, ushort>(ref rB);
                Vector128<ushort> nonAsciiMask = Vector128.Create((ushort)0xFF80);
                Vector128<ushort> upperA = Vector128.Create((ushort)'A');
                Vector128<ushort> spanAZ = Vector128.Create((ushort)('Z' - 'A'));
                Vector128<ushort> bit20 = Vector128.Create((ushort)0x0020);
                for (; i <= len - 8; i += 8)
                {
                    Vector128<ushort> va = Vector128.LoadUnsafe(ref uA, (nuint)i);
                    Vector128<ushort> vb = Vector128.LoadUnsafe(ref uB, (nuint)i);
                    if (va == vb) continue;
                    if (((va | vb) & nonAsciiMask) != Vector128<ushort>.Zero) return false;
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
                    if (((va | vb) & nonAsciiMask) != Vector128<ushort>.Zero) return false;
                    va |= Vector128.LessThanOrEqual(va - upperA, spanAZ) & bit20;
                    vb |= Vector128.LessThanOrEqual(vb - upperA, spanAZ) & bit20;
                    return va == vb;
                }
                return true;
            }
            for (; i < len; i++)
            {
                int x = Unsafe.Add(ref rA, i), y = Unsafe.Add(ref rB, i);
                if (x == y) continue;
                if ((uint)((x | 0x20) - 'a') > 'z' - 'a' || (x | 0x20) != (y | 0x20)) return false;
            }
            return true;
        }

        public static bool Equals(string a, string b)
        {
            if ((object)a == b) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            return EqualsSpan(a.AsSpan(), b.AsSpan());
        }

        /// <summary>The string upper-cased the way Compare sees it (for ignore-case hash codes).</summary>
        public static string ToUpperOrdinal(string s)
        {
            ReadOnlySpan<char> src = s.AsSpan();
            int len = src.Length;
            string result = CoreIntrinsics.FastAllocateString(len);
            Span<char> dst = CoreIntrinsics.StringChars(result);
            ref char rSrc = ref MemoryMarshal.GetReference(src);
            ref char rDst = ref MemoryMarshal.GetReference(dst);
            int i = 0;
            if (Vector256.IsHardwareAccelerated && len >= 16)
            {
                ref ushort uSrc = ref Unsafe.As<char, ushort>(ref rSrc);
                ref ushort uDst = ref Unsafe.As<char, ushort>(ref rDst);
                Vector256<ushort> nonAsciiMask = Vector256.Create((ushort)0xFF80);
                Vector256<ushort> lowerA = Vector256.Create((ushort)'a');
                Vector256<ushort> spanAZ = Vector256.Create((ushort)('z' - 'a'));
                Vector256<ushort> bit20 = Vector256.Create((ushort)0x0020);
                for (; i <= len - 16; i += 16)
                {
                    Vector256<ushort> v = Vector256.LoadUnsafe(ref uSrc, (nuint)i);
                    if ((v & nonAsciiMask) != Vector256<ushort>.Zero) goto UnicodeTail;
                    v ^= Vector256.LessThanOrEqual(v - lowerA, spanAZ) & bit20;
                    v.StoreUnsafe(ref uDst, (nuint)i);
                }
            }
            if (Vector128.IsHardwareAccelerated && len - i >= 8)
            {
                ref ushort uSrc = ref Unsafe.As<char, ushort>(ref rSrc);
                ref ushort uDst = ref Unsafe.As<char, ushort>(ref rDst);
                Vector128<ushort> nonAsciiMask = Vector128.Create((ushort)0xFF80);
                Vector128<ushort> lowerA = Vector128.Create((ushort)'a');
                Vector128<ushort> spanAZ = Vector128.Create((ushort)('z' - 'a'));
                Vector128<ushort> bit20 = Vector128.Create((ushort)0x0020);
                for (; i <= len - 8; i += 8)
                {
                    Vector128<ushort> v = Vector128.LoadUnsafe(ref uSrc, (nuint)i);
                    if ((v & nonAsciiMask) != Vector128<ushort>.Zero) goto UnicodeTail;
                    v ^= Vector128.LessThanOrEqual(v - lowerA, spanAZ) & bit20;
                    v.StoreUnsafe(ref uDst, (nuint)i);
                }
            }
            for (; i < len; i++)
            {
                char c = Unsafe.Add(ref rSrc, i);
                if (c >= 128) goto UnicodeTail;
                Unsafe.Add(ref rDst, i) = (uint)(c - 'a') <= 'z' - 'a' ? (char)(c - 32) : c;
            }
            return result;

        UnicodeTail:
            if (i > 0 && char.IsHighSurrogate(Unsafe.Add(ref rSrc, i - 1))) i--;
            for (; i < len;)
            {
                int cp = ToUpper(CodePointAt(src, i, out int width));
                if (width == 2)
                {
                    dst[i] = (char)(0xD800 + ((cp - 0x10000) >> 10));
                    dst[i + 1] = (char)(0xDC00 + ((cp - 0x10000) & 0x3FF));
                }
                else dst[i] = (char)cp;
                i += width;
            }
            return result;
        }

        /// <summary>string.Compare/Equals(a, b, StringComparison): ordinal ignore-case here, the rest in csrt.</summary>
        public static int CompareWith(string a, string b, StringComparison comparisonType)
        {
            if ((uint)comparisonType > (uint)StringComparison.OrdinalIgnoreCase)
                throw new ArgumentException("The string comparison type passed in is currently not supported.", "comparisonType");
            if (comparisonType == StringComparison.OrdinalIgnoreCase) return Compare(a, b);
            return CoreIntrinsics.CompareStringsWith(a, b, (int)comparisonType);
        }

        public static bool EqualsWith(string a, string b, StringComparison comparisonType)
        {
            if ((uint)comparisonType > (uint)StringComparison.OrdinalIgnoreCase)
                throw new ArgumentException("The string comparison type passed in is currently not supported.", "comparisonType");
            if (comparisonType == StringComparison.OrdinalIgnoreCase) return Equals(a, b);
            return CoreIntrinsics.CompareStringsWith(a, b, (int)comparisonType) == 0;
        }
    }
}
