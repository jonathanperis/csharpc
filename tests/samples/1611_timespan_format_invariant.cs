// TimeSpan formatting under invariant globalization mode (#447): only the invariant culture exists there (a named culture is a
// CultureNotFoundException), and "g"/"G" take their decimal separator from the culture's data, not its NumberFormat, so a copy with
// another NumberDecimalSeparator still prints '.'; custom formats, TryFormat (UTF-16 and UTF-8) and composite formatting too.
using System;
using System.Globalization;
using System.Text;

var spans = new[] { new TimeSpan(1, 2, 3, 4, 567), new TimeSpan(-2, -3, -4, -5, -6), TimeSpan.MinValue, TimeSpan.FromTicks(7) };
foreach (var separator in new[] { null, ",", "<sep>" })
{
    var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
    if (separator is not null) culture.NumberFormat.NumberDecimalSeparator = separator;
    string name = separator ?? "invariant";
    foreach (var span in spans)
        Console.WriteLine($"[{name}] {span.ToString("c", culture)} {span.ToString("g", culture)} {span.ToString("G", culture)} {span.ToString(@"d\:hh\-mm\'ss\""FFF", culture)} "
            + string.Format(culture, "{0:G}|{0,24:g}|", span));
}
var comma = (CultureInfo)CultureInfo.InvariantCulture.Clone();
comma.NumberFormat.NumberDecimalSeparator = ",";
CultureInfo.CurrentCulture = comma;
var t = new TimeSpan(0, 1, 2, 3, 400);
Console.WriteLine($"{t:G} {t:g} {t.ToString("G")} {t}");
Span<char> chars = stackalloc char[8];
Span<byte> bytes = stackalloc byte[30];
Console.WriteLine($"{t.TryFormat(chars, out int c, "G")} {c} {t.TryFormat(bytes, out int b, "G")} {b} {Encoding.UTF8.GetString(bytes[..b])}");
try { t.ToString("G", new CultureInfo("fr-FR")); } catch (CultureNotFoundException e) { Console.WriteLine(e.GetType().Name + " " + e.InvalidCultureName); }
