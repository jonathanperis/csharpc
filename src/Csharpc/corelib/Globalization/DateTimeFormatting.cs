// DateTime, DateTimeOffset, DateOnly and TimeOnly formatting and parsing are CoreLib's own DateTimeFormat and DateTimeParse (and TimeSpan's
// compiler entry points CoreLib's TimeSpanFormat, #447), served from
// the framework's IL with the rest of globalization (#426, src/Csharpc/upstream-types/System.Globalization.txt). The corelib keeps those
// types' representation and their thin public members, which call the framework's code through these accessors (bound at compile time:
// CodeGen/FunctionCodeGen.UnsafeAccessor.cs). The signatures are CoreLib's.
#nullable enable annotations

using System;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace CsharpcCoreLib.Globalization
{
    // (repeated inside the namespace: they must win over global-namespace types of the program)
    using System;
    using System.Globalization;
    using System.Runtime.CompilerServices;

    internal static class DateTimeFormat
    {
        private const string Type = "CsharpcCoreLib.Upstream.System.DateTimeFormat, CsharpcUpstream";

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Format")]
        private static extern string UpstreamFormat([UnsafeAccessorType(Type)] object? type, DateTime dateTime, string? format, IFormatProvider? provider);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Format")]
        private static extern string UpstreamFormat([UnsafeAccessorType(Type)] object? type, DateTime dateTime, string? format, IFormatProvider? provider, TimeSpan offset);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "TryFormat")]
        private static extern bool UpstreamTryFormat<TChar>([UnsafeAccessorType(Type)] object? type, DateTime dateTime, Span<TChar> destination, out int charsWritten,
            ReadOnlySpan<char> format, IFormatProvider? provider) where TChar : unmanaged;

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "TryFormat")]
        private static extern bool UpstreamTryFormat<TChar>([UnsafeAccessorType(Type)] object? type, DateTime dateTime, Span<TChar> destination, out int charsWritten,
            ReadOnlySpan<char> format, IFormatProvider? provider, TimeSpan offset) where TChar : unmanaged;

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GetAllDateTimes")]
        private static extern string[] UpstreamGetAllDateTimes([UnsafeAccessorType(Type)] object? type, DateTime dateTime, DateTimeFormatInfo dtfi);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GetAllDateTimes")]
        private static extern string[] UpstreamGetAllDateTimes([UnsafeAccessorType(Type)] object? type, DateTime dateTime, char format, DateTimeFormatInfo dtfi);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "IsValidCustomDateOnlyFormat")]
        private static extern bool UpstreamIsValidCustomDateOnlyFormat([UnsafeAccessorType(Type)] object? type, ReadOnlySpan<char> format, bool throwOnError);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "IsValidCustomTimeOnlyFormat")]
        private static extern bool UpstreamIsValidCustomTimeOnlyFormat([UnsafeAccessorType(Type)] object? type, ReadOnlySpan<char> format, bool throwOnError);

        internal static string Format(DateTime dateTime, string? format, IFormatProvider? provider) => UpstreamFormat(null, dateTime, format, provider);

        internal static string Format(DateTime dateTime, string? format, IFormatProvider? provider, TimeSpan offset) =>
            UpstreamFormat(null, dateTime, format, provider, offset);

        internal static bool TryFormat(DateTime dateTime, Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider) =>
            UpstreamTryFormat(null, dateTime, destination, out charsWritten, format, provider);

        internal static bool TryFormat(DateTime dateTime, Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider, TimeSpan offset) =>
            UpstreamTryFormat(null, dateTime, destination, out charsWritten, format, provider, offset);

        internal static bool TryFormat(DateTime dateTime, Span<byte> destination, out int bytesWritten, ReadOnlySpan<char> format, IFormatProvider? provider) =>
            UpstreamTryFormat(null, dateTime, destination, out bytesWritten, format, provider);

        internal static bool TryFormat(DateTime dateTime, Span<byte> destination, out int bytesWritten, ReadOnlySpan<char> format, IFormatProvider? provider, TimeSpan offset) =>
            UpstreamTryFormat(null, dateTime, destination, out bytesWritten, format, provider, offset);

        internal static string[] GetAllDateTimes(DateTime dateTime, DateTimeFormatInfo dtfi) => UpstreamGetAllDateTimes(null, dateTime, dtfi);

        internal static string[] GetAllDateTimes(DateTime dateTime, char format, DateTimeFormatInfo dtfi) => UpstreamGetAllDateTimes(null, dateTime, format, dtfi);

        internal static bool IsValidCustomDateOnlyFormat(ReadOnlySpan<char> format, bool throwOnError) => UpstreamIsValidCustomDateOnlyFormat(null, format, throwOnError);

        internal static bool IsValidCustomTimeOnlyFormat(ReadOnlySpan<char> format, bool throwOnError) => UpstreamIsValidCustomTimeOnlyFormat(null, format, throwOnError);
    }

    /// <summary>CoreLib's TimeSpanFormat (#447): TimeSpan's own ToString/TryFormat are hosted from their IL; these serve the compiler's
    /// entry points (interpolation holes, boxed TimeSpans in composite formatting, Stopwatch.ToString).</summary>
    internal static class TimeSpanFormat
    {
        private const string Type = "CsharpcCoreLib.Upstream.System.Globalization.TimeSpanFormat, CsharpcUpstream";

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "FormatC")]
        private static extern string UpstreamFormatC([UnsafeAccessorType(Type)] object? type, TimeSpan value);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Format")]
        private static extern string UpstreamFormat([UnsafeAccessorType(Type)] object? type, TimeSpan value, string? format, IFormatProvider? formatProvider);

        internal static string FormatC(TimeSpan value) => UpstreamFormatC(null, value);

        internal static string Format(TimeSpan value, string? format, IFormatProvider? formatProvider) => UpstreamFormat(null, value, format, formatProvider);
    }

    internal static class DateTimeParse
    {
        private const string Type = "CsharpcCoreLib.Upstream.System.DateTimeParse, CsharpcUpstream";

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Parse")]
        private static extern DateTime UpstreamParse([UnsafeAccessorType(Type)] object? type, ReadOnlySpan<char> s, DateTimeFormatInfo dtfi, DateTimeStyles styles);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Parse")]
        private static extern DateTime UpstreamParse([UnsafeAccessorType(Type)] object? type, ReadOnlySpan<char> s, DateTimeFormatInfo dtfi, DateTimeStyles styles, out TimeSpan offset);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "TryParse")]
        private static extern bool UpstreamTryParse([UnsafeAccessorType(Type)] object? type, ReadOnlySpan<char> s, DateTimeFormatInfo dtfi, DateTimeStyles styles, out DateTime result);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "TryParse")]
        private static extern bool UpstreamTryParse([UnsafeAccessorType(Type)] object? type, ReadOnlySpan<char> s, DateTimeFormatInfo dtfi, DateTimeStyles styles, out DateTime result, out TimeSpan offset);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ParseExact")]
        private static extern DateTime UpstreamParseExact([UnsafeAccessorType(Type)] object? type, ReadOnlySpan<char> s, ReadOnlySpan<char> format, DateTimeFormatInfo dtfi, DateTimeStyles style);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ParseExact")]
        private static extern DateTime UpstreamParseExact([UnsafeAccessorType(Type)] object? type, ReadOnlySpan<char> s, ReadOnlySpan<char> format, DateTimeFormatInfo dtfi, DateTimeStyles style, out TimeSpan offset);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "TryParseExact")]
        private static extern bool UpstreamTryParseExact([UnsafeAccessorType(Type)] object? type, ReadOnlySpan<char> s, ReadOnlySpan<char> format, DateTimeFormatInfo dtfi, DateTimeStyles style, out DateTime result);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "TryParseExact")]
        private static extern bool UpstreamTryParseExact([UnsafeAccessorType(Type)] object? type, ReadOnlySpan<char> s, ReadOnlySpan<char> format, DateTimeFormatInfo dtfi, DateTimeStyles style, out DateTime result, out TimeSpan offset);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ParseExactMultiple")]
        private static extern DateTime UpstreamParseExactMultiple([UnsafeAccessorType(Type)] object? type, ReadOnlySpan<char> s, string?[]? formats, DateTimeFormatInfo dtfi, DateTimeStyles style);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ParseExactMultiple")]
        private static extern DateTime UpstreamParseExactMultiple([UnsafeAccessorType(Type)] object? type, ReadOnlySpan<char> s, string?[]? formats, DateTimeFormatInfo dtfi, DateTimeStyles style, out TimeSpan offset);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "TryParseExactMultiple")]
        private static extern bool UpstreamTryParseExactMultiple([UnsafeAccessorType(Type)] object? type, ReadOnlySpan<char> s, string?[]? formats, DateTimeFormatInfo dtfi, DateTimeStyles style, out DateTime result);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "TryParseExactMultiple")]
        private static extern bool UpstreamTryParseExactMultiple([UnsafeAccessorType(Type)] object? type, ReadOnlySpan<char> s, string?[]? formats, DateTimeFormatInfo dtfi, DateTimeStyles style, out DateTime result, out TimeSpan offset);

        internal static DateTime Parse(ReadOnlySpan<char> s, DateTimeFormatInfo dtfi, DateTimeStyles styles) => UpstreamParse(null, s, dtfi, styles);
        internal static DateTime Parse(ReadOnlySpan<char> s, DateTimeFormatInfo dtfi, DateTimeStyles styles, out TimeSpan offset) => UpstreamParse(null, s, dtfi, styles, out offset);
        internal static bool TryParse(ReadOnlySpan<char> s, DateTimeFormatInfo dtfi, DateTimeStyles styles, out DateTime result) => UpstreamTryParse(null, s, dtfi, styles, out result);
        internal static bool TryParse(ReadOnlySpan<char> s, DateTimeFormatInfo dtfi, DateTimeStyles styles, out DateTime result, out TimeSpan offset) =>
            UpstreamTryParse(null, s, dtfi, styles, out result, out offset);
        internal static DateTime ParseExact(ReadOnlySpan<char> s, ReadOnlySpan<char> format, DateTimeFormatInfo dtfi, DateTimeStyles style) => UpstreamParseExact(null, s, format, dtfi, style);
        internal static DateTime ParseExact(ReadOnlySpan<char> s, ReadOnlySpan<char> format, DateTimeFormatInfo dtfi, DateTimeStyles style, out TimeSpan offset) =>
            UpstreamParseExact(null, s, format, dtfi, style, out offset);
        internal static bool TryParseExact(ReadOnlySpan<char> s, ReadOnlySpan<char> format, DateTimeFormatInfo dtfi, DateTimeStyles style, out DateTime result) =>
            UpstreamTryParseExact(null, s, format, dtfi, style, out result);
        internal static bool TryParseExact(ReadOnlySpan<char> s, ReadOnlySpan<char> format, DateTimeFormatInfo dtfi, DateTimeStyles style, out DateTime result, out TimeSpan offset) =>
            UpstreamTryParseExact(null, s, format, dtfi, style, out result, out offset);
        internal static DateTime ParseExactMultiple(ReadOnlySpan<char> s, string?[]? formats, DateTimeFormatInfo dtfi, DateTimeStyles style) =>
            UpstreamParseExactMultiple(null, s, formats, dtfi, style);
        internal static DateTime ParseExactMultiple(ReadOnlySpan<char> s, string?[]? formats, DateTimeFormatInfo dtfi, DateTimeStyles style, out TimeSpan offset) =>
            UpstreamParseExactMultiple(null, s, formats, dtfi, style, out offset);
        internal static bool TryParseExactMultiple(ReadOnlySpan<char> s, string?[]? formats, DateTimeFormatInfo dtfi, DateTimeStyles style, out DateTime result) =>
            UpstreamTryParseExactMultiple(null, s, formats, dtfi, style, out result);
        internal static bool TryParseExactMultiple(ReadOnlySpan<char> s, string?[]? formats, DateTimeFormatInfo dtfi, DateTimeStyles style, out DateTime result, out TimeSpan offset) =>
            UpstreamTryParseExactMultiple(null, s, formats, dtfi, style, out result, out offset);
    }

    /// <summary>DateTimeFormatInfo's internal style check, which DateTime's parsing members call first.</summary>
    internal static class DateTimeFormatInfoInternals
    {
        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ValidateStyles")]
        private static extern void UpstreamValidateStyles([UnsafeAccessorType("CsharpcCoreLib.Upstream.System.Globalization.DateTimeFormatInfo, CsharpcUpstream")] object? type,
            DateTimeStyles style, bool styles);

        internal static void ValidateStyles(DateTimeStyles style, bool styles = false) => UpstreamValidateStyles(null, style, styles);

        /// <summary>The culture's decimal separator for TimeSpan's "g" and "G" formats (its NumberFormatInfo's).</summary>
        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_DecimalSeparator")]
        internal static extern string DecimalSeparator(DateTimeFormatInfo dtfi);
    }

    /// <summary>DateOnly's and TimeOnly's ToString(format, provider), as DateOnly.cs and TimeOnly.cs do it (their parsing is hosted from IL).</summary>
    internal static class DateOnlyTimeOnlyCulture
    {
        private const string DayNames = "SunMonTueWedThuFriSat";
        private const string MonthNames = "JanFebMarAprMayJunJulAugSepOctNovDec";

        private static void DateParts(long dayNumber, out uint year, out uint month, out uint day)
        {
            uint n = (uint)dayNumber;
            uint y400 = n / 146097u; n -= y400 * 146097u;
            uint y100 = n / 36524u; if (y100 == 4u) y100 = 3u; n -= y100 * 36524u;
            uint y4 = n / 1461u; n -= y4 * 1461u;
            uint y1 = n / 365u; if (y1 == 4u) y1 = 3u;
            year = y400 * 400u + y100 * 100u + y4 * 4u + y1 + 1u;
            n -= y1 * 365u;
            bool leap = y1 == 3u && (y4 != 24u || y100 == 3u);
            int m = (int)(n >> 5) + 1;
            if ((int)n >= DateTimeOps.DaysToMonth(leap, m)) m++;
            month = (uint)m;
            day = (uint)((int)n - DateTimeOps.DaysToMonth(leap, m - 1) + 1);
        }

        private static void TimeParts(long ticks, out uint hour, out uint minute, out uint second, out uint frac)
        {
            ulong totalSec = (ulong)ticks / 10000000UL;
            frac = (uint)((ulong)ticks - totalSec * 10000000UL);
            ulong totalMin = totalSec / 60UL;
            second = (uint)(totalSec - totalMin * 60UL);
            ulong totalHr = totalMin / 60UL;
            minute = (uint)(totalMin - totalHr * 60UL);
            hour = (uint)totalHr;
        }

        private static void Write2(Span<char> d, int i, uint v)
        {
            uint q = v / 10u;
            d[i] = (char)('0' + q);
            d[i + 1] = (char)('0' + (v - q * 10u));
        }

        private static void Write2(Span<byte> d, int i, uint v)
        {
            uint q = v / 10u;
            d[i] = (byte)('0' + q);
            d[i + 1] = (byte)('0' + (v - q * 10u));
        }

        private static void Write4(Span<char> d, int i, uint v)
        {
            uint hi = v / 100u;
            Write2(d, i, hi);
            Write2(d, i + 2, v - hi * 100u);
        }

        private static void Write4(Span<byte> d, int i, uint v)
        {
            uint hi = v / 100u;
            Write2(d, i, hi);
            Write2(d, i + 2, v - hi * 100u);
        }

        private static void WriteDateO(long dayNumber, Span<char> d)
        {
            DateParts(dayNumber, out uint y, out uint m, out uint day);
            Write4(d, 0, y);
            d[4] = '-';
            Write2(d, 5, m);
            d[7] = '-';
            Write2(d, 8, day);
        }

        private static void WriteDateO(long dayNumber, Span<byte> d)
        {
            DateParts(dayNumber, out uint y, out uint m, out uint day);
            Write4(d, 0, y);
            d[4] = (byte)'-';
            Write2(d, 5, m);
            d[7] = (byte)'-';
            Write2(d, 8, day);
        }

        private static void WriteDateR(long dayNumber, Span<char> d)
        {
            DateParts(dayNumber, out uint y, out uint m, out uint day);
            int dow = (int)(((uint)dayNumber + 1u) % 7u) * 3;
            int mo = (int)(m - 1u) * 3;
            d[0] = DayNames[dow]; d[1] = DayNames[dow + 1]; d[2] = DayNames[dow + 2];
            d[3] = ','; d[4] = ' ';
            Write2(d, 5, day);
            d[7] = ' ';
            d[8] = MonthNames[mo]; d[9] = MonthNames[mo + 1]; d[10] = MonthNames[mo + 2];
            d[11] = ' ';
            Write4(d, 12, y);
        }

        private static void WriteDateR(long dayNumber, Span<byte> d)
        {
            DateParts(dayNumber, out uint y, out uint m, out uint day);
            int dow = (int)(((uint)dayNumber + 1u) % 7u) * 3;
            int mo = (int)(m - 1u) * 3;
            d[0] = (byte)DayNames[dow]; d[1] = (byte)DayNames[dow + 1]; d[2] = (byte)DayNames[dow + 2];
            d[3] = (byte)','; d[4] = (byte)' ';
            Write2(d, 5, day);
            d[7] = (byte)' ';
            d[8] = (byte)MonthNames[mo]; d[9] = (byte)MonthNames[mo + 1]; d[10] = (byte)MonthNames[mo + 2];
            d[11] = (byte)' ';
            Write4(d, 12, y);
        }

        private static void WriteTimeO(long ticks, Span<char> d)
        {
            TimeParts(ticks, out uint h, out uint m, out uint s, out uint f);
            Write2(d, 0, h); d[2] = ':'; Write2(d, 3, m); d[5] = ':'; Write2(d, 6, s); d[8] = '.';
            uint q1 = f / 1000000u; f -= q1 * 1000000u; d[9] = (char)('0' + q1);
            uint q2 = f / 10000u; f -= q2 * 10000u; Write2(d, 10, q2);
            uint q3 = f / 100u; f -= q3 * 100u; Write2(d, 12, q3);
            Write2(d, 14, f);
        }

        private static void WriteTimeO(long ticks, Span<byte> d)
        {
            TimeParts(ticks, out uint h, out uint m, out uint s, out uint f);
            Write2(d, 0, h); d[2] = (byte)':'; Write2(d, 3, m); d[5] = (byte)':'; Write2(d, 6, s); d[8] = (byte)'.';
            uint q1 = f / 1000000u; f -= q1 * 1000000u; d[9] = (byte)('0' + q1);
            uint q2 = f / 10000u; f -= q2 * 10000u; Write2(d, 10, q2);
            uint q3 = f / 100u; f -= q3 * 100u; Write2(d, 12, q3);
            Write2(d, 14, f);
        }

        private static void WriteTimeR(long ticks, Span<char> d)
        {
            TimeParts(ticks, out uint h, out uint m, out uint s, out _);
            Write2(d, 0, h); d[2] = ':'; Write2(d, 3, m); d[5] = ':'; Write2(d, 6, s);
        }

        private static void WriteTimeR(long ticks, Span<byte> d)
        {
            TimeParts(ticks, out uint h, out uint m, out uint s, out _);
            Write2(d, 0, h); d[2] = (byte)':'; Write2(d, 3, m); d[5] = (byte)':'; Write2(d, 6, s);
        }

        internal static string FormatDate(long dayNumber, string? format, IFormatProvider? provider)
        {
            if (string.IsNullOrEmpty(format)) format = "d";
            if (format.Length == 1)
            {
                switch (format[0] | 0x20)
                {
                    case 'o':
                    {
                        string s = CoreIntrinsics.FastAllocateString(10);
                        WriteDateO(dayNumber, CoreIntrinsics.StringChars(s));
                        return s;
                    }
                    case 'r':
                    {
                        string s = CoreIntrinsics.FastAllocateString(16);
                        WriteDateR(dayNumber, CoreIntrinsics.StringChars(s));
                        return s;
                    }
                    case 'm':
                    case 'd':
                    case 'y': return DateTimeFormat.Format(new DateTime(dayNumber * TimeSpan.TicksPerDay), format, provider);
                    default: throw new FormatException("Input string was not in a correct format.");
                }
            }
            DateTimeFormat.IsValidCustomDateOnlyFormat(format.AsSpan(), throwOnError: true);
            return DateTimeFormat.Format(new DateTime(dayNumber * TimeSpan.TicksPerDay), format, provider);
        }

        internal static string FormatTime(long ticks, string? format, IFormatProvider? provider)
        {
            if (string.IsNullOrEmpty(format)) format = "t";
            if (format.Length == 1)
            {
                switch (format[0] | 0x20)
                {
                    case 'o':
                    {
                        string s = CoreIntrinsics.FastAllocateString(16);
                        WriteTimeO(ticks, CoreIntrinsics.StringChars(s));
                        return s;
                    }
                    case 'r':
                    {
                        string s = CoreIntrinsics.FastAllocateString(8);
                        WriteTimeR(ticks, CoreIntrinsics.StringChars(s));
                        return s;
                    }
                    case 't': return DateTimeFormat.Format(new DateTime(ticks), format, provider);
                    default: throw new FormatException("Input string was not in a correct format.");
                }
            }
            DateTimeFormat.IsValidCustomTimeOnlyFormat(format.AsSpan(), throwOnError: true);
            return DateTimeFormat.Format(new DateTime(ticks), format, provider);
        }

        internal static bool TryFormatDate(long dayNumber, Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
        {
            if (format.Length == 0) format = "d".AsSpan();
            if (format.Length == 1)
            {
                switch (format[0] | 0x20)
                {
                    case 'o':
                        if (destination.Length < 10) { charsWritten = 0; return false; }
                        WriteDateO(dayNumber, destination);
                        charsWritten = 10;
                        return true;
                    case 'r':
                        if (destination.Length < 16) { charsWritten = 0; return false; }
                        WriteDateR(dayNumber, destination);
                        charsWritten = 16;
                        return true;
                    case 'm':
                    case 'd':
                    case 'y': return DateTimeFormat.TryFormat(new DateTime(dayNumber * TimeSpan.TicksPerDay), destination, out charsWritten, format, provider);
                    default: throw new FormatException("Input string was not in a correct format.");
                }
            }
            DateTimeFormat.IsValidCustomDateOnlyFormat(format, throwOnError: true);
            return DateTimeFormat.TryFormat(new DateTime(dayNumber * TimeSpan.TicksPerDay), destination, out charsWritten, format, provider);
        }

        internal static bool TryFormatDate(long dayNumber, Span<byte> destination, out int bytesWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
        {
            if (format.Length == 0) format = "d".AsSpan();
            if (format.Length == 1)
            {
                switch (format[0] | 0x20)
                {
                    case 'o':
                        if (destination.Length < 10) { bytesWritten = 0; return false; }
                        WriteDateO(dayNumber, destination);
                        bytesWritten = 10;
                        return true;
                    case 'r':
                        if (destination.Length < 16) { bytesWritten = 0; return false; }
                        WriteDateR(dayNumber, destination);
                        bytesWritten = 16;
                        return true;
                    case 'm':
                    case 'd':
                    case 'y': return DateTimeFormat.TryFormat(new DateTime(dayNumber * TimeSpan.TicksPerDay), destination, out bytesWritten, format, provider);
                    default: throw new FormatException("Input string was not in a correct format.");
                }
            }
            DateTimeFormat.IsValidCustomDateOnlyFormat(format, throwOnError: true);
            return DateTimeFormat.TryFormat(new DateTime(dayNumber * TimeSpan.TicksPerDay), destination, out bytesWritten, format, provider);
        }

        internal static bool TryFormatTime(long ticks, Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
        {
            if (format.Length == 0) format = "t".AsSpan();
            if (format.Length == 1)
            {
                switch (format[0] | 0x20)
                {
                    case 'o':
                        if (destination.Length < 16) { charsWritten = 0; return false; }
                        WriteTimeO(ticks, destination);
                        charsWritten = 16;
                        return true;
                    case 'r':
                        if (destination.Length < 8) { charsWritten = 0; return false; }
                        WriteTimeR(ticks, destination);
                        charsWritten = 8;
                        return true;
                    case 't': return DateTimeFormat.TryFormat(new DateTime(ticks), destination, out charsWritten, format, provider);
                    default: throw new FormatException("Input string was not in a correct format.");
                }
            }
            DateTimeFormat.IsValidCustomTimeOnlyFormat(format, throwOnError: true);
            return DateTimeFormat.TryFormat(new DateTime(ticks), destination, out charsWritten, format, provider);
        }

        internal static bool TryFormatTime(long ticks, Span<byte> destination, out int bytesWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
        {
            if (format.Length == 0) format = "t".AsSpan();
            if (format.Length == 1)
            {
                switch (format[0] | 0x20)
                {
                    case 'o':
                        if (destination.Length < 16) { bytesWritten = 0; return false; }
                        WriteTimeO(ticks, destination);
                        bytesWritten = 16;
                        return true;
                    case 'r':
                        if (destination.Length < 8) { bytesWritten = 0; return false; }
                        WriteTimeR(ticks, destination);
                        bytesWritten = 8;
                        return true;
                    case 't': return DateTimeFormat.TryFormat(new DateTime(ticks), destination, out bytesWritten, format, provider);
                    default: throw new FormatException("Input string was not in a correct format.");
                }
            }
            DateTimeFormat.IsValidCustomTimeOnlyFormat(format, throwOnError: true);
            return DateTimeFormat.TryFormat(new DateTime(ticks), destination, out bytesWritten, format, provider);
        }
    }
}
