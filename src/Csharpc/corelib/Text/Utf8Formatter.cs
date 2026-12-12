// System.Buffers.Text.Utf8Formatter for the integers (Utf8Formatter.Integer.cs): 'G'/'D' (with a precision:
// zero-padded to that many digits) and 'X'/'x', in invariant digits; false when the destination is too small.
#nullable disable
using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.Buffers.Text.Utf8Formatter")]
    internal static class Utf8FormatterMembers
    {
        public static bool TryFormat(int value, Span<byte> destination, out int bytesWritten, StandardFormat format = default) =>
            TryFormatInteger(value < 0, value < 0 ? (ulong)(-(long)value) : (ulong)value, (uint)value, destination, out bytesWritten, format);
        public static bool TryFormat(long value, Span<byte> destination, out int bytesWritten, StandardFormat format = default) =>
            TryFormatInteger(value < 0, value < 0 ? (ulong)(-value) : (ulong)value, (ulong)value, destination, out bytesWritten, format);
        public static bool TryFormat(uint value, Span<byte> destination, out int bytesWritten, StandardFormat format = default) =>
            TryFormatInteger(false, value, value, destination, out bytesWritten, format);
        public static bool TryFormat(ulong value, Span<byte> destination, out int bytesWritten, StandardFormat format = default) =>
            TryFormatInteger(false, value, value, destination, out bytesWritten, format);
        public static bool TryFormat(short value, Span<byte> destination, out int bytesWritten, StandardFormat format = default) =>
            TryFormatInteger(value < 0, value < 0 ? (ulong)(-(long)value) : (ulong)value, (ushort)value, destination, out bytesWritten, format);
        public static bool TryFormat(ushort value, Span<byte> destination, out int bytesWritten, StandardFormat format = default) =>
            TryFormatInteger(false, value, value, destination, out bytesWritten, format);
        public static bool TryFormat(byte value, Span<byte> destination, out int bytesWritten, StandardFormat format = default) =>
            TryFormatInteger(false, value, value, destination, out bytesWritten, format);
        public static bool TryFormat(sbyte value, Span<byte> destination, out int bytesWritten, StandardFormat format = default) =>
            TryFormatInteger(value < 0, value < 0 ? (ulong)(-(long)value) : (ulong)value, (byte)value, destination, out bytesWritten, format);

        // Utf8Formatter.Boolean.cs: 'G' (default) "True"/"False", 'l' "true"/"false"; false when it doesn't fit.
        public static bool TryFormat(bool value, Span<byte> destination, out int bytesWritten, StandardFormat format = default)
        {
            char symbol = format.IsDefault ? 'G' : format.Symbol;
            if (symbol != 'G' && symbol != 'l') throw new FormatException("Format specifier was invalid.");
            ReadOnlySpan<byte> text = value ? (symbol == 'G' ? "True"u8 : "true"u8) : (symbol == 'G' ? "False"u8 : "false"u8);
            if (!text.TryCopyTo(destination)) { bytesWritten = 0; return false; }
            bytesWritten = text.Length;
            return true;
        }

        // Utf8Formatter.Float.cs / Decimal.cs: 'G' (the default, shortest round-trippable for float and double), 'g', 'F', 'f',
        // 'E', 'e' with an optional precision, written as the invariant culture's ASCII text.
        public static bool TryFormat(double value, Span<byte> destination, out int bytesWritten, StandardFormat format = default) =>
            CopyAscii(value.ToString(FloatFormat(format), System.Globalization.CultureInfo.InvariantCulture), destination, out bytesWritten);
        public static bool TryFormat(float value, Span<byte> destination, out int bytesWritten, StandardFormat format = default) =>
            CopyAscii(value.ToString(FloatFormat(format), System.Globalization.CultureInfo.InvariantCulture), destination, out bytesWritten);
        public static bool TryFormat(decimal value, Span<byte> destination, out int bytesWritten, StandardFormat format = default) =>
            CopyAscii(value.ToString(FloatFormat(format), System.Globalization.CultureInfo.InvariantCulture), destination, out bytesWritten);

        // Utf8Formatter.Guid.cs: 'D' (the default), 'N', 'B' and 'P', lower-case hex.
        public static bool TryFormat(Guid value, Span<byte> destination, out int bytesWritten, StandardFormat format = default)
        {
            char symbol = format.IsDefault ? 'D' : format.Symbol;
            if (symbol is not ('D' or 'N' or 'B' or 'P')) throw new FormatException("Format specifier was invalid.");
            return CopyAscii(value.ToString(symbol.ToString()), destination, out bytesWritten);
        }

        // Utf8Formatter.TimeSpan.cs: 'c' (the default; also 't' and 'T'), 'G' and 'g', the invariant culture's text.
        public static bool TryFormat(TimeSpan value, Span<byte> destination, out int bytesWritten, StandardFormat format = default)
        {
            char symbol = format.IsDefault ? 'c' : format.Symbol;
            string text = symbol switch
            {
                'c' or 't' or 'T' => value.ToString("c", System.Globalization.CultureInfo.InvariantCulture),
                'G' or 'g' => value.ToString(symbol.ToString(), System.Globalization.CultureInfo.InvariantCulture),
                _ => throw new FormatException("Format specifier was invalid."),
            };
            return CopyAscii(text, destination, out bytesWritten);
        }

        private static string FloatFormat(StandardFormat format)
        {
            char symbol = format.IsDefault ? 'G' : format.Symbol;
            if (symbol is not ('G' or 'g' or 'F' or 'f' or 'E' or 'e')) throw new FormatException("Format specifier was invalid.");
            // (default(StandardFormat) reports HasPrecision with precision 0, but means plain 'G')
            return !format.IsDefault && format.HasPrecision ? symbol + format.Precision.ToString(System.Globalization.CultureInfo.InvariantCulture) : symbol.ToString();
        }

        // Dates (Utf8Formatter.Date.cs): each standard format is the invariant culture's custom pattern, so
        // ToString with the pattern gives the same ASCII text .NET writes.
        public static bool TryFormat(DateTime value, Span<byte> destination, out int bytesWritten, StandardFormat format = default)
        {
            string text = (format.IsDefault ? 'G' : format.Symbol) switch
            {
                'R' => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                'l' => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture).ToLowerInvariant(),
                'O' => value.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                'G' => value.ToString("MM/dd/yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                _ => throw new FormatException("Format specifier was invalid."),
            };
            return CopyAscii(text, destination, out bytesWritten);
        }

        public static bool TryFormat(DateTimeOffset value, Span<byte> destination, out int bytesWritten, StandardFormat format = default)
        {
            var invariant = System.Globalization.CultureInfo.InvariantCulture;
            string text = format.IsDefault ? value.ToString("MM/dd/yyyy HH:mm:ss zzz", invariant) : format.Symbol switch
            {
                'R' => value.UtcDateTime.ToString("R", invariant),
                'l' => value.UtcDateTime.ToString("R", invariant).ToLowerInvariant(),
                'O' => value.ToString("O", invariant),
                'G' => value.DateTime.ToString("MM/dd/yyyy HH:mm:ss", invariant),
                _ => throw new FormatException("Format specifier was invalid."),
            };
            return CopyAscii(text, destination, out bytesWritten);
        }

        private static bool CopyAscii(string text, Span<byte> destination, out int bytesWritten)
        {
            if (destination.Length < text.Length)
            {
                bytesWritten = 0;
                return false;
            }
            for (int i = 0; i < text.Length; i++) destination[i] = (byte)text[i];
            bytesWritten = text.Length;
            return true;
        }

        // "000102...99" for writing two decimal digits per division (same idea as .NET's Number.WriteTwoDigits).
        private static ReadOnlySpan<byte> TwoDigits =>
            "00010203040506070809101112131415161718192021222324252627282930313233343536373839404142434445464748495051525354555657585960616263646566676869707172737475767778798081828384858687888990919293949596979899"u8;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int CountDigits(ulong value)
        {
            // Fast O(1) decimal digit count without divisions.
            int digits = 1;
            uint part;
            if (value >= 10000000UL)
            {
                if (value >= 100000000000000UL)
                {
                    part = (uint)(value / 100000000000000UL);
                    digits += 14;
                }
                else
                {
                    part = (uint)(value / 10000000UL);
                    digits += 7;
                }
            }
            else
            {
                part = (uint)value;
            }
            if (part < 10) return digits;
            if (part < 100) return digits + 1;
            if (part < 1000) return digits + 2;
            if (part < 10000) return digits + 3;
            if (part < 100000) return digits + 4;
            if (part < 1000000) return digits + 5;
            return digits + 6;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryFormatDecimalFast(bool negative, ulong value, Span<byte> destination, out int bytesWritten)
        {
            int digits = CountDigits(value);
            int total = digits + (negative ? 1 : 0);
            if ((uint)total > (uint)destination.Length)
            {
                bytesWritten = 0;
                return false;
            }
            ref byte dst = ref MemoryMarshal.GetReference(destination);
            if (negative) dst = (byte)'-';
            int pos = total;
            ref byte pairTable = ref MemoryMarshal.GetReference(TwoDigits);
            while (value >= 100UL)
            {
                ulong q = value / 100UL;
                int rem = (int)(value - q * 100UL);
                value = q;
                pos -= 2;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, pos), Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref pairTable, rem * 2)));
            }
            if (value >= 10UL)
            {
                int rem = (int)value;
                pos -= 2;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, pos), Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref pairTable, rem * 2)));
            }
            else
            {
                Unsafe.Add(ref dst, pos - 1) = (byte)('0' + (int)value);
            }
            bytesWritten = total;
            return true;
        }

        private static bool TryFormatInteger(bool negative, ulong magnitude, ulong bits, Span<byte> destination, out int bytesWritten, StandardFormat format)
        {
            if (format.IsDefault) return TryFormatDecimalFast(negative, magnitude, destination, out bytesWritten);
            bytesWritten = 0;
            char symbol = format.Symbol;
            int precision = format.HasPrecision ? format.Precision : 0;
            if (symbol is 'G' or 'g' or 'D' or 'd')
            {
                if (precision == 0) return TryFormatDecimalFast(negative, magnitude, destination, out bytesWritten);
                int count = CountDigits(magnitude);
                int total = Math.Max(count, precision) + (negative ? 1 : 0);
                if ((uint)total > (uint)destination.Length) return false;
                ref byte dst = ref MemoryMarshal.GetReference(destination);
                int first = 0;
                if (negative) dst = (byte)'-';
                if (negative) first = 1;
                int pos = total;
                ulong v = magnitude;
                ref byte pairTable = ref MemoryMarshal.GetReference(TwoDigits);
                while (v >= 100UL)
                {
                    ulong q = v / 100UL;
                    int rem = (int)(v - q * 100UL);
                    v = q;
                    pos -= 2;
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, pos), Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref pairTable, rem * 2)));
                }
                if (v >= 10UL)
                {
                    pos -= 2;
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, pos), Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref pairTable, (int)v * 2)));
                }
                else
                {
                    Unsafe.Add(ref dst, --pos) = (byte)('0' + (int)v);
                }
                while (pos > first) Unsafe.Add(ref dst, --pos) = (byte)'0';
                bytesWritten = total;
                return true;
            }
            if (symbol is 'X' or 'x')
            {
                ulong v = bits;
                int count = 1;
                for (ulong rest = v; rest >= 16UL; rest >>= 4) count++;
                int total = Math.Max(count, precision);
                if ((uint)total > (uint)destination.Length) return false;
                ref byte dst = ref MemoryMarshal.GetReference(destination);
                int hexBase = symbol == 'X' ? 'A' - 10 : 'a' - 10;
                for (int i = total - 1; i >= 0; i--)
                {
                    int digit = (int)(v & 15UL);
                    v >>= 4;
                    Unsafe.Add(ref dst, i) = (byte)(digit < 10 ? '0' + digit : hexBase + digit);
                }
                bytesWritten = total;
                return true;
            }
            throw new NotSupportedException("Utf8Formatter standard format '" + symbol + "' is not supported by csharpc yet.");
        }
    }
}
