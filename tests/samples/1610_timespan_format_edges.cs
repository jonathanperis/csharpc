// TimeSpan formatting (#447, CoreLib's TimeSpanFormat from the framework's IL): every ToString overload and TryFormat (UTF-16 and UTF-8)
// on negative values, the extremes, custom formats with quotes and escapes, "c"/"g"/"G" with cultures, interpolation holes and boxed
// TimeSpans in composite formatting, and TryFormat into destinations one element too small (false, nothing past the end).
using System;
using System.Globalization;
using System.Text;

TimeSpan[] spans =
{
    TimeSpan.Zero, new TimeSpan(1, 2, 3, 4, 567), new TimeSpan(-1, -2, -3, -4, -567), TimeSpan.FromTicks(1), TimeSpan.FromTicks(-1),
    TimeSpan.FromTicks(10_000_001), new TimeSpan(0, 0, 0, 59, 999), TimeSpan.FromDays(10675199), TimeSpan.MaxValue, TimeSpan.MinValue,
    TimeSpan.FromHours(-25.5), TimeSpan.FromMicroseconds(123),
};
string[] formats =
{
    "c", "g", "G", @"d\.hh\:mm\:ss\.fffffff", @"%d", @"hh\:mm", "dd'd 'hh'h 'mm'm'", "'['h']'", "\"q\"s\"q\"", @"\'s\'", @"\""m", @"FFFFFFF",
    @"fff\ \F", "ddddddd", @"%s\s", "s'\\''", "'a\\'b'F",
};
var cultures = new[] { CultureInfo.InvariantCulture, new CultureInfo("fr-FR"), new CultureInfo("de-DE"), new CultureInfo("ar-SA"), new CultureInfo("fa-IR"), new CultureInfo("en-US") };

foreach (var span in spans)
{
    var line = new StringBuilder();
    line.Append(span.ToString()).Append(" | ").Append(span.ToString(null)).Append(" | ").Append(span.ToString("")).Append(" | ").Append(span.ToString(null, null));
    foreach (var f in formats)
    {
        try { line.Append(" | ").Append(span.ToString(f, CultureInfo.InvariantCulture)); }
        catch (FormatException e) { line.Append(" | FormatException ").Append(e.Message); }
    }
    Console.WriteLine(line);
}

foreach (var culture in cultures)
{
    var span = new TimeSpan(-3, -4, -5, -6, -78);
    Console.WriteLine($"{culture.Name}: {span.ToString("c", culture)} {span.ToString("g", culture)} {span.ToString("G", culture)} {TimeSpan.FromTicks(15).ToString("g", culture)} {span.ToString(@"hh\:mm", culture)}");
    Console.WriteLine(string.Format(culture, "{0} {0:g} {0:G} {1:G} {0,20:c}|{0,-14:g}|", span, (object)TimeSpan.MaxValue));
    Console.WriteLine(span.ToString("G", culture.DateTimeFormat));
}

// Interpolation holes (with and without a format), and a boxed TimeSpan through object and IFormattable.
var t = new TimeSpan(4, 5, 6, 7, 89);
object boxed = t;
IFormattable formattable = t;
ISpanFormattable spanFormattable = t;
Console.WriteLine($"{t} {t:g} {t:G} {t,16} {t,-16:c}| {boxed} {formattable.ToString("G", new CultureInfo("fr-FR"))} {boxed:dd\\.hh}");
Span<char> scratch = stackalloc char[40];
Console.WriteLine(spanFormattable.TryFormat(scratch, out int n, "g", CultureInfo.InvariantCulture) + " " + scratch[..n].ToString());

// TryFormat at every destination size up to the text: false (and 0 written, nothing past the end) until it fits.
foreach (var (span, format, culture) in new[] { (t, "", (IFormatProvider?)null), (-t, "G", new CultureInfo("fr-FR")), (TimeSpan.MinValue, "c", null), (t, @"d\'' days'", null) })
{
    string expected = span.ToString(format, culture);
    var chars = new StringBuilder();
    var bytes = new StringBuilder();
    for (int size = 0; size <= expected.Length + 1; size++)
    {
        var c = new char[size + 2];
        c.AsSpan().Fill('#');
        bool ok = span.TryFormat(c.AsSpan(0, size), out int written, format, culture);
        chars.Append(ok ? $"[{written}:{new string(c, 0, written)}]" : $"[F{written}{(new string(c, size, 2) == "##" ? "" : "!overrun")}]");
        var b = new byte[size + 2];
        b.AsSpan().Fill((byte)'#');
        bool okUtf8 = span.TryFormat(b.AsSpan(0, size), out int bytesWritten, format, culture);
        bytes.Append(okUtf8 ? $"[{bytesWritten}:{Encoding.UTF8.GetString(b, 0, bytesWritten)}]" : $"[F{bytesWritten}{(b[size] == '#' && b[size + 1] == '#' ? "" : "!overrun")}]");
    }
    Console.WriteLine(expected);
    Console.WriteLine(chars);
    Console.WriteLine(bytes);
}

// Invalid formats from TryFormat and the UTF-8 path: the same FormatException as ToString.
foreach (var bad in new[] { "x", "hhh", "'open", @"h\", "%", "%%", "dddddddddd", "T" })
{
    Span<char> d = stackalloc char[64];
    Span<byte> u = stackalloc byte[64];
    string r1, r2;
    try { r1 = t.TryFormat(d, out int w, bad, null) ? d[..w].ToString() : "false"; } catch (FormatException e) { r1 = "FormatException: " + e.Message; }
    try { r2 = t.TryFormat(u, out int w, bad, null) ? Encoding.UTF8.GetString(u[..w]) : "false"; } catch (FormatException e) { r2 = "FormatException: " + e.Message; }
    Console.WriteLine($"{bad} -> {r1} / {r2}");
}

// Stopwatch.Elapsed and Stopwatch.ToString through the same formatter (a zero stopwatch, so the text is deterministic).
var sw = new System.Diagnostics.Stopwatch();
Console.WriteLine($"{sw.Elapsed} {sw} {sw.Elapsed:g}");
