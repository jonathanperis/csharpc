// System.Buffers.Text.Utf8Parser's integer parsing (dotnet/runtime Utf8Parser.Integer.*: the 'G'/'D'
// and 'X' formats): a leading sign for signed types, ASCII digits up to the first non-digit, false on
// overflow or when no digit is found. The 'N' format is not supported yet (NotSupportedException); other
// format characters throw FormatException as in .NET.
#nullable disable
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.Buffers.Text.Utf8Parser")]
    internal static class Utf8ParserImpl
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CheckFormat(char standardFormat, out bool hex)
        {
            switch (standardFormat)
            {
                case '\0': case 'G': case 'g': case 'D': case 'd': hex = false; return true;
                case 'X': case 'x': hex = true; return true;
                default: return CheckFormatSlow(standardFormat, out hex);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool CheckFormatSlow(char standardFormat, out bool hex)
        {
            hex = false;
            if (standardFormat is 'N' or 'n')
                throw new NotSupportedException("Utf8Parser with the 'N' format is not supported by csharpc yet.");
            throw new FormatException("Format specifier was invalid.");
        }

        // Magnitude of a decimal run of digits, with overflow detection past `limit` (no per-digit division).
        private static bool DecimalDigits(ReadOnlySpan<byte> source, int start, ulong limit, out ulong value, out int end)
        {
            ulong acc = 0;
            int len = source.Length;
            int i = start;
            ulong maxBeforeMul = limit / 10UL;
            uint maxLastDigit = (uint)(limit - maxBeforeMul * 10UL);
            ref byte p = ref MemoryMarshal.GetReference(source);
            while (i < len)
            {
                uint digit = (uint)(Unsafe.Add(ref p, i) - '0');
                if (digit > 9U) break;
                if (acc >= maxBeforeMul && (acc > maxBeforeMul || digit > maxLastDigit))
                {
                    value = 0;
                    end = start;
                    return false;
                }
                acc = acc * 10UL + digit;
                i++;
            }
            value = acc;
            end = i;
            return i > start;
        }

        // Magnitude of a hexadecimal run of digits, with overflow detection past `limit` (always 2^k - 1).
        private static bool HexDigits(ReadOnlySpan<byte> source, int start, ulong limit, out ulong value, out int end)
        {
            ulong acc = 0;
            int len = source.Length;
            int i = start;
            ulong maxBeforeShift = limit >> 4;
            ref byte p = ref MemoryMarshal.GetReference(source);
            while (i < len)
            {
                byte b = Unsafe.Add(ref p, i);
                uint digit;
                if ((uint)(b - '0') <= 9U) digit = (uint)(b - '0');
                else
                {
                    uint lower = (uint)((b | 0x20) - 'a');
                    if (lower <= 5U) digit = lower + 10U;
                    else break;
                }
                if (acc > maxBeforeShift)
                {
                    value = 0;
                    end = start;
                    return false;
                }
                acc = (acc << 4) | digit;
                i++;
            }
            value = acc;
            end = i;
            return i > start;
        }

        public static bool TryParse(ReadOnlySpan<byte> source, out sbyte value, out int bytesConsumed, char standardFormat = default)
        {
            value = 0; bytesConsumed = 0;
            CheckFormat(standardFormat, out bool hex);
            if (hex)
            {
                // 'X' reads the two's complement bits, as .NET's TryParseSByteX & co. do.
                if (!HexDigits(source, 0, 0xFFUL, out ulong bits, out int hexEnd)) return false;
                value = unchecked((sbyte)bits); bytesConsumed = hexEnd; return true;
            }
            int i = 0;
            bool negative = false;
            if (source.Length > 0 && (source[0] == '-' || source[0] == '+')) { negative = source[0] == '-'; i = 1; }
            if (!DecimalDigits(source, i, negative ? 128UL : 127UL, out ulong magnitude, out int end)) return false;
            value = negative ? unchecked((sbyte)(0 - (long)magnitude)) : (sbyte)magnitude;
            bytesConsumed = end;
            return true;
        }

        public static bool TryParse(ReadOnlySpan<byte> source, out short value, out int bytesConsumed, char standardFormat = default)
        {
            value = 0; bytesConsumed = 0;
            CheckFormat(standardFormat, out bool hex);
            if (hex)
            {
                // 'X' reads the two's complement bits, as .NET's TryParseSByteX & co. do.
                if (!HexDigits(source, 0, 0xFFFFUL, out ulong bits, out int hexEnd)) return false;
                value = unchecked((short)bits); bytesConsumed = hexEnd; return true;
            }
            int i = 0;
            bool negative = false;
            if (source.Length > 0 && (source[0] == '-' || source[0] == '+')) { negative = source[0] == '-'; i = 1; }
            if (!DecimalDigits(source, i, negative ? 32768UL : 32767UL, out ulong magnitude, out int end)) return false;
            value = negative ? unchecked((short)(0 - (long)magnitude)) : (short)magnitude;
            bytesConsumed = end;
            return true;
        }

        public static bool TryParse(ReadOnlySpan<byte> source, out int value, out int bytesConsumed, char standardFormat = default)
        {
            value = 0; bytesConsumed = 0;
            CheckFormat(standardFormat, out bool hex);
            if (hex)
            {
                // 'X' reads the two's complement bits, as .NET's TryParseSByteX & co. do.
                if (!HexDigits(source, 0, 0xFFFFFFFFUL, out ulong bits, out int hexEnd)) return false;
                value = unchecked((int)bits); bytesConsumed = hexEnd; return true;
            }
            int i = 0;
            bool negative = false;
            if (source.Length > 0 && (source[0] == '-' || source[0] == '+')) { negative = source[0] == '-'; i = 1; }
            if (!DecimalDigits(source, i, negative ? 2147483648UL : 2147483647UL, out ulong magnitude, out int end)) return false;
            value = negative ? unchecked((int)(0 - (long)magnitude)) : (int)magnitude;
            bytesConsumed = end;
            return true;
        }

        public static bool TryParse(ReadOnlySpan<byte> source, out long value, out int bytesConsumed, char standardFormat = default)
        {
            value = 0; bytesConsumed = 0;
            CheckFormat(standardFormat, out bool hex);
            if (hex)
            {
                // 'X' reads the two's complement bits, as .NET's TryParseSByteX & co. do.
                if (!HexDigits(source, 0, 0xFFFFFFFFFFFFFFFFUL, out ulong bits, out int hexEnd)) return false;
                value = unchecked((long)bits); bytesConsumed = hexEnd; return true;
            }
            int i = 0;
            bool negative = false;
            if (source.Length > 0 && (source[0] == '-' || source[0] == '+')) { negative = source[0] == '-'; i = 1; }
            if (!DecimalDigits(source, i, negative ? 9223372036854775808UL : 9223372036854775807UL, out ulong magnitude, out int end)) return false;
            value = negative ? unchecked((long)(0 - (long)magnitude)) : (long)magnitude;
            bytesConsumed = end;
            return true;
        }

        public static bool TryParse(ReadOnlySpan<byte> source, out byte value, out int bytesConsumed, char standardFormat = default)
        {
            value = 0; bytesConsumed = 0;
            CheckFormat(standardFormat, out bool hex);
            bool ok = hex ? HexDigits(source, 0, 255UL, out ulong magnitude, out int end) : DecimalDigits(source, 0, 255UL, out magnitude, out end);
            if (!ok) return false;
            value = (byte)magnitude;
            bytesConsumed = end;
            return true;
        }

        public static bool TryParse(ReadOnlySpan<byte> source, out ushort value, out int bytesConsumed, char standardFormat = default)
        {
            value = 0; bytesConsumed = 0;
            CheckFormat(standardFormat, out bool hex);
            bool ok = hex ? HexDigits(source, 0, 65535UL, out ulong magnitude, out int end) : DecimalDigits(source, 0, 65535UL, out magnitude, out end);
            if (!ok) return false;
            value = (ushort)magnitude;
            bytesConsumed = end;
            return true;
        }

        public static bool TryParse(ReadOnlySpan<byte> source, out uint value, out int bytesConsumed, char standardFormat = default)
        {
            value = 0; bytesConsumed = 0;
            CheckFormat(standardFormat, out bool hex);
            bool ok = hex ? HexDigits(source, 0, 4294967295UL, out ulong magnitude, out int end) : DecimalDigits(source, 0, 4294967295UL, out magnitude, out end);
            if (!ok) return false;
            value = (uint)magnitude;
            bytesConsumed = end;
            return true;
        }

        // Utf8Parser.Float.cs / Decimal.cs: [sign] digits [. digits] [e|E [sign] digits], no leading white space, parsed up to the first byte
        // that cannot continue the number ("12abc" is 12, "5." is 5, "-.5" is -0.5). An exponent marker must be followed by digits
        // ("1.5e" fails whole), 'F'/'f' takes no exponent and 'E'/'e' requires one, as recorded from .NET; 'G', 'g' and the default
        // take an optional one. The value is the invariant-culture parse of that run (correctly rounded); 0 is "not a number".
        private static int NumberRun(ReadOnlySpan<byte> source, char standardFormat)
        {
            switch (standardFormat)
            {
                case '\0': case 'G': case 'g': case 'E': case 'e': case 'F': case 'f': break;
                default: throw new FormatException("Format specifier was invalid.");
            }
            int i = 0;
            if (i < source.Length && (source[i] == '-' || source[i] == '+')) i++;
            int digits = 0;
            while (i < source.Length && source[i] >= '0' && source[i] <= '9') { i++; digits++; }
            if (i < source.Length && source[i] == '.')
            {
                i++;
                while (i < source.Length && source[i] >= '0' && source[i] <= '9') { i++; digits++; }
            }
            if (digits == 0) return 0;
            bool hasExponent = i < source.Length && (source[i] == 'e' || source[i] == 'E');
            if (hasExponent)
            {
                if (standardFormat is 'F' or 'f') return 0;
                int j = i + 1;
                if (j < source.Length && (source[j] == '-' || source[j] == '+')) j++;
                int exponentStart = j;
                while (j < source.Length && source[j] >= '0' && source[j] <= '9') j++;
                if (j == exponentStart) return 0;
                i = j;
            }
            else if (standardFormat is 'E' or 'e') return 0;
            return i;
        }

        // Utf8Parser.Boolean.cs: "true" or "false" in any case (both the default 'G' and 'l' read either spelling), the prefix consumed.
        public static bool TryParse(ReadOnlySpan<byte> source, out bool value, out int bytesConsumed, char standardFormat = default)
        {
            value = false; bytesConsumed = 0;
            if (standardFormat is not ('\0' or 'G' or 'l')) throw new FormatException("Format specifier was invalid.");
            static bool StartsWith(ReadOnlySpan<byte> source, string word)
            {
                if (source.Length < word.Length) return false;
                for (int i = 0; i < word.Length; i++)
                    if ((source[i] | 0x20) != word[i]) return false;
                return true;
            }
            if (StartsWith(source, "true")) { value = true; bytesConsumed = 4; return true; }
            if (StartsWith(source, "false")) { bytesConsumed = 5; return true; }
            return false;
        }

        private static string Ascii(ReadOnlySpan<byte> bytes) => System.Text.Encoding.ASCII.GetString(bytes);

        private static bool MatchAsciiIgnoreCase(ReadOnlySpan<byte> source, int offset, ReadOnlySpan<byte> word)
        {
            if (source.Length - offset < word.Length) return false;
            for (int i = 0; i < word.Length; i++)
                if ((source[offset + i] | 0x20) != word[i]) return false;
            return true;
        }

        private static bool TryParseSpecialFloat(ReadOnlySpan<byte> source, char standardFormat, out double value, out int bytesConsumed)
        {
            value = 0; bytesConsumed = 0;
            switch (standardFormat)
            {
                case '\0': case 'G': case 'g': case 'E': case 'e': case 'F': case 'f': break;
                default: throw new FormatException("Format specifier was invalid.");
            }
            int signLen = 0;
            bool negative = false;
            if (source.Length > 0 && (source[0] == '-' || source[0] == '+'))
            {
                signLen = 1;
                negative = source[0] == '-';
            }
            if (MatchAsciiIgnoreCase(source, signLen, "nan"u8))
            {
                value = double.NaN; bytesConsumed = signLen + 3; return true;
            }
            if (MatchAsciiIgnoreCase(source, signLen, "infinity"u8))
            {
                value = negative ? double.NegativeInfinity : double.PositiveInfinity;
                bytesConsumed = signLen + 8;
                return true;
            }
            return false;
        }

        public static bool TryParse(ReadOnlySpan<byte> source, out double value, out int bytesConsumed, char standardFormat = default)
        {
            value = 0; bytesConsumed = 0;
            if (TryParseSpecialFloat(source, standardFormat, out value, out bytesConsumed)) return true;
            int length = NumberRun(source, standardFormat);
            if (length == 0 || !double.TryParse(Ascii(source.Slice(0, length)), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value)) return false;
            bytesConsumed = length;
            return true;
        }

        public static bool TryParse(ReadOnlySpan<byte> source, out float value, out int bytesConsumed, char standardFormat = default)
        {
            value = 0; bytesConsumed = 0;
            if (TryParseSpecialFloat(source, standardFormat, out double special, out bytesConsumed)) { value = (float)special; return true; }
            int length = NumberRun(source, standardFormat);
            if (length == 0 || !float.TryParse(Ascii(source.Slice(0, length)), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value)) return false;
            bytesConsumed = length;
            return true;
        }

        public static bool TryParse(ReadOnlySpan<byte> source, out decimal value, out int bytesConsumed, char standardFormat = default)
        {
            value = 0; bytesConsumed = 0;
            int length = NumberRun(source, standardFormat);
            if (length == 0 || !decimal.TryParse(Ascii(source.Slice(0, length)), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value)) return false;
            bytesConsumed = length;
            return true;
        }

        // Utf8Parser.Guid.cs: exactly one Guid in the format ('D' by default, 'N', 'B', 'P'), no trailing bytes consumed.
        public static bool TryParse(ReadOnlySpan<byte> source, out Guid value, out int bytesConsumed, char standardFormat = default)
        {
            value = default; bytesConsumed = 0;
            int length;
            switch (standardFormat)
            {
                case '\0': case 'D': standardFormat = 'D'; length = 36; break;
                case 'N': length = 32; break;
                case 'B': case 'P': length = 38; break;
                default: throw new FormatException("Format specifier was invalid.");
            }
            if (source.Length < length) return false;
            if (!Guid.TryParseExact(Ascii(source.Slice(0, length)), standardFormat.ToString(), out value)) return false;
            bytesConsumed = length;
            return true;
        }

        // Utf8Parser.TimeSpan.cs for 'c' (the default; also 't' and 'T'): [-][d.]hh:mm:ss[.fffffff], the longest such run.
        public static bool TryParse(ReadOnlySpan<byte> source, out TimeSpan value, out int bytesConsumed, char standardFormat = default)
        {
            value = default; bytesConsumed = 0;
            if (standardFormat is not ('\0' or 'c' or 't' or 'T')) throw new NotSupportedException("Utf8Parser.TryParse(TimeSpan) with the '" + standardFormat + "' format is not supported by csharpc yet.");
            int length = 0;
            while (length < source.Length && (source[length] is (>= (byte)'0' and <= (byte)'9') or (byte)'.' or (byte)':' or (byte)'-')) length++;
            for (; length > 0; length--)
            {
                if (source[length - 1] == (byte)'.') continue; // a fraction needs digits: "13:30:15." is not a time span
                if (TimeSpan.TryParseExact(Ascii(source.Slice(0, length)), "c", System.Globalization.CultureInfo.InvariantCulture, out value))
                {
                    // A '.' or digit left after the longest valid run is a fraction/overflow the real parser rejects as a whole ("13:30:15." or "13:30:15.12345678").
                    if (length < source.Length && (source[length] == (byte)'.' || (source[length] >= (byte)'0' && source[length] <= (byte)'9'))) { value = default; return false; }
                    bytesConsumed = length;
                    return true;
                }
            }
            return false;
        }

        public static bool TryParse(ReadOnlySpan<byte> source, out ulong value, out int bytesConsumed, char standardFormat = default)
        {
            value = 0; bytesConsumed = 0;
            CheckFormat(standardFormat, out bool hex);
            bool ok = hex ? HexDigits(source, 0, 18446744073709551615UL, out ulong magnitude, out int end) : DecimalDigits(source, 0, 18446744073709551615UL, out magnitude, out end);
            if (!ok) return false;
            value = magnitude;
            bytesConsumed = end;
            return true;
        }
    }
}
