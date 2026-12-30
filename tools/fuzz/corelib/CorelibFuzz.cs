// Differential fuzzer for the C# corelib's input handling: number parsing and formatting, composite
// formatting, decimal, BigInteger, TimeSpan/DateTime formatting, string operations and
// System.Text.Json (reader, document, nodes, writer escaping, source-generated deserialization). Prints one
// line per case (the result, or the exception type and message); tools/fuzz/corelib.sh runs it under
// real .NET and as a csharpc-compiled native binary (with sanitizers) and diffs the output.
//   CorelibFuzz <seed> <cases> [culture]
// With "culture" the cases are culture-sensitive ones instead (ICU data: formatting, parsing, comparison
// and casing with cultures from a fixed list); corelib.sh runs that mode with ICU, the default mode in
// globalization-invariant mode.
// Inputs come from a private xorshift generator, so a (seed, cases) pair is reproducible everywhere.
// Each case reseeds from (seed, index): a case that throws early on one side and draws fewer values
// must not shift every later case.
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

ulong seed = args.Length > 0 ? (ulong)long.Parse(args[0]) : 1;
ulong state = 1;
int cases = args.Length > 1 ? int.Parse(args[1]) : 10000;
bool cultureMode = args.Length > 2 && args[2] == "culture";

for (int i = 0; i < cases; i++)
{
    state = (seed * 0x9E3779B97F4A7C15UL) ^ ((ulong)i * 0xD1B54A32D192ED03UL) ^ 0x2545F4914F6CDD1DUL;
    for (int k = 0; k < 4; k++) NextU64();
    int target = cultureMode ? Next(6) : Next(17);
    string line;
    try { line = cultureMode ? RunCulture(target) : Run(target); }
    catch (Exception e) { line = e.GetType().Name + ": " + e.Message; }
    Console.WriteLine(i + " " + target + " " + Escape(line));
}

string Run(int target)
{
    switch (target)
    {
        case 0:
        {
            string s = Text(NumberAlphabet, 12);
            var sb = new StringBuilder(Escape(s)).Append(" -> ");
            sb.Append(int.TryParse(s, out int a) ? a.ToString() : "no").Append(' ');
            sb.Append(long.TryParse(s, out long b) ? b.ToString() : "no").Append(' ');
            sb.Append(double.TryParse(s, out double c) ? c.ToString("R") : "no").Append(' ');
            sb.Append(TryOrException(() => int.Parse(s).ToString()));
            return sb.ToString();
        }
        case 1:
        {
            long v = Value();
            string f = Text(FormatAlphabet, 4);
            return v + " " + Escape(f) + " -> " + v.ToString(f) + " " + ((int)v).ToString(f);
        }
        case 2:
        {
            double v = Next(4) == 0 ? BitConverter.Int64BitsToDouble((long)NextU64()) : Value() / Math.Pow(10, Next(20));
            string f = Text(FormatAlphabet, 4);
            return v.ToString("R") + " " + Escape(f) + " -> " + v.ToString(f);
        }
        case 3:
        {
            string s = Text(NumberAlphabet, 20);
            decimal d = decimal.Parse(s);
            string f = Text(FormatAlphabet, 4);
            return Escape(s) + " -> " + d.ToString() + " " + d.ToString(f);
        }
        case 4:
        {
            string f = Text(CompositeAlphabet, 16);
            return Escape(f) + " -> " + string.Format(f, 42, "text", -1.5);
        }
        case 5:
        {
            var span = new TimeSpan(Value());
            var date = new DateTime((long)(NextU64() % (ulong)DateTime.MaxValue.Ticks), (DateTimeKind)Next(3));
            string f = Text(DateAlphabet, 8);
            return Escape(f) + " -> " + span.ToString() + " " + date.ToString(f) + " " + span.ToString(f);
        }
        case 6:
        {
            string s = Text(NumberAlphabet, 40);
            var big = BigInteger.Parse(s);
            return Escape(s) + " -> " + big.ToString() + " " + (big * big - 1).ToString() + " " + big.ToString("X");
        }
        case 7:
        {
            string s = Text(StringAlphabet, 16), from = Text(StringAlphabet, 3), to = Text(StringAlphabet, 3);
            int start = Next(20) - 2, length = Next(20) - 2, width = Next(24) - 2;
            var sb = new StringBuilder();
            sb.Append(TryOrException(() => Escape(s.Replace(from.Length > 0 ? from : "a", to)))).Append('|');
            sb.Append(TryOrException(() => string.Join("/", s.Split(from.Length > 0 ? from[0] : ',')))).Append('|');
            sb.Append(TryOrException(() => Escape(s.Trim()))).Append('|');
            sb.Append(TryOrException(() => Escape(s.PadLeft(width, '.')))).Append('|');
            sb.Append(TryOrException(() => s.IndexOf(from).ToString())).Append('|');
            sb.Append(TryOrException(() => Escape(s.Substring(start, length))));
            return sb.ToString();
        }
        case 9:
        {
            // JsonDocument: parse (with random reader options) and write back, optionally indented.
            string json = Json();
            var options = new JsonDocumentOptions { AllowTrailingCommas = Next(2) == 0, CommentHandling = Next(2) == 0 ? JsonCommentHandling.Skip : JsonCommentHandling.Disallow, MaxDepth = Next(3) == 0 ? Next(6) : 0 };
            using var doc = JsonDocument.Parse(json, options);
            var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = Next(2) == 0 }))
                doc.RootElement.WriteTo(writer);
            return Escape(json) + " -> " + doc.RootElement.ValueKind + " " + Escape(Encoding.UTF8.GetString(buffer.ToArray()));
        }
        case 10:
        {
            // Utf8JsonReader: the token stream with values.
            string json = Json();
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json), new JsonReaderOptions { AllowTrailingCommas = Next(2) == 0, CommentHandling = (JsonCommentHandling)Next(3), AllowMultipleValues = Next(4) == 0 });
            var sb = new StringBuilder(Escape(json)).Append(" ->");
            try
            {
                while (reader.Read())
                {
                    sb.Append(' ').Append(reader.TokenType).Append('@').Append(reader.TokenStartIndex).Append('/').Append(reader.CurrentDepth);
                    switch (reader.TokenType)
                    {
                        case JsonTokenType.String or JsonTokenType.PropertyName or JsonTokenType.Comment:
                            sb.Append('=').Append(Escape(reader.TokenType == JsonTokenType.Comment ? reader.GetComment() : reader.GetString()!));
                            break;
                        case JsonTokenType.Number:
                            sb.Append('=').Append(reader.TryGetInt64(out long l) ? l.ToString() : "-").Append(',').Append(reader.GetDouble().ToString("R")).Append(',')
                              .Append(reader.TryGetDecimal(out decimal m) ? m.ToString() : "-").Append(',').Append(reader.TryGetByte(out byte b) ? b.ToString() : "-");
                            break;
                    }
                }
                sb.Append(" end ").Append(reader.BytesConsumed);
            }
            catch (Exception e) { sb.Append(" ! ").Append(e.GetType().Name).Append(": ").Append(Escape(e.Message)); }
            return sb.ToString();
        }
        case 11:
        {
            // Writer escaping: strings with control characters, non-ASCII and (lone) surrogates.
            string text = Text(JsonStringAlphabet, 10);
            var sb = new StringBuilder(Escape(text)).Append(" -> ");
            sb.Append(Escape(JsonEncodedText.Encode(text).ToString())).Append(' ');
            sb.Append(Escape(JsonEncodedText.Encode(text, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString())).Append(' ');
            var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = Next(2) == 0 ? JavaScriptEncoder.UnsafeRelaxedJsonEscaping : null }))
            {
                writer.WriteStartObject();
                writer.WriteString(text, text);
                writer.WriteNumber("n", Value() / Math.Pow(10, Next(10)));
                writer.WriteEndObject();
            }
            return sb.Append(Escape(Encoding.UTF8.GetString(buffer.ToArray()))).ToString();
        }
        case 12:
        {
            // JsonNode round trips and source-generated deserialization of numbers, strings and collections.
            string json = Json();
            var sb = new StringBuilder(Escape(json)).Append(" -> ");
            try
            {
                JsonNode? node = JsonNode.Parse(json);
                sb.Append(node == null ? "null" : Escape(node.ToJsonString())).Append(' ').Append(node?.GetValueKind().ToString() ?? "-");
            }
            catch (Exception e) { sb.Append(e.GetType().Name).Append(": ").Append(Escape(e.Message)); }
            sb.Append(" | ");
            try
            {
                sb.Append(Next(5) switch
                {
                    0 => JsonSerializer.Deserialize(json, FuzzJsonContext.Default.Double).ToString("R"),
                    1 => JsonSerializer.Deserialize(json, FuzzJsonContext.Default.Int64).ToString(),
                    2 => JsonSerializer.Deserialize(json, FuzzJsonContext.Default.Decimal).ToString(),
                    3 => Escape(JsonSerializer.Deserialize(json, FuzzJsonContext.Default.String) ?? "null"),
                    _ => JsonSerializer.Serialize(JsonSerializer.Deserialize(json, FuzzJsonContext.Default.DictionaryStringListInt32), FuzzJsonContext.Default.DictionaryStringListInt32),
                });
            }
            catch (Exception e) { sb.Append(e.GetType().Name).Append(": ").Append(Escape(e.Message)); }
            return sb.ToString();
        }
        case 13:
        {
            // Base64 round-trip and malformed input handling.
            int n = Next(40);
            byte[] raw = new byte[n];
            for (int j = 0; j < n; j++) raw[j] = (byte)Next(256);
            string encoded = Convert.ToBase64String(raw);
            byte[] roundTrip = Convert.FromBase64String(encoded);
            string noisy = Text(Base64Alphabet, 24);
            byte[] dst = new byte[noisy.Length + 4];
            bool ok = Convert.TryFromBase64String(noisy, dst, out int bytesWritten);
            string strict = TryOrException(() => Convert.ToHexString(Convert.FromBase64String(noisy)));
            return n + " " + Escape(encoded) + " eq=" + raw.AsSpan().SequenceEqual(roundTrip)
                + " | " + Escape(noisy) + " -> " + ok + "/" + bytesWritten + " " + strict;
        }
        case 14:
        {
            // Hex upper/lower encoding and decoding.
            int n = Next(32);
            byte[] raw = new byte[n];
            for (int j = 0; j < n; j++) raw[j] = (byte)Next(256);
            string upper = Convert.ToHexString(raw);
            string lower = Convert.ToHexStringLower(raw);
            string noisy = Text(HexAlphabet, 20);
            string parsed = TryOrException(() => Convert.ToHexString(Convert.FromHexString(noisy)));
            return upper + "|" + lower + "|" + raw.AsSpan().SequenceEqual(Convert.FromHexString(upper))
                + "|" + raw.AsSpan().SequenceEqual(Convert.FromHexString(lower)) + "|" + Escape(noisy) + "->" + parsed;
        }
        case 15:
        {
            // UTF-8 encode/decode including lone surrogates and invalid byte sequences.
            string text = Text(JsonStringAlphabet, 16);
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            int byteCount = Encoding.UTF8.GetByteCount(text);
            string back = Encoding.UTF8.GetString(bytes);
            int bn = Next(24);
            byte[] arbitrary = new byte[bn];
            for (int j = 0; j < bn; j++) arbitrary[j] = (byte)Next(256);
            string decoded = Encoding.UTF8.GetString(arbitrary);
            return byteCount + "/" + bytes.Length + " " + Escape(back) + " | " + Escape(decoded);
        }
        case 16:
        {
            // Uri.TryCreate across absolute, relative, and combined forms.
            string raw = Text(UriAlphabet, 24);
            var kind = (UriKind)Next(3);
            bool ok = Uri.TryCreate(raw, kind, out Uri? uri);
            string baseStr = Pick("https://example.com/a/b/", "http://localhost:8080/x", "file:///tmp/dir/");
            bool relOk = Uri.TryCreate(new Uri(baseStr), raw, out Uri? combined);
            return Escape(raw) + " " + kind + " -> " + ok + " " + (uri != null ? Escape(uri.OriginalString) + "|" + uri.IsAbsoluteUri : "-")
                + " | " + relOk + " " + (combined != null ? Escape(combined.AbsoluteUri) : "-");
        }
        default:
        {
            string s = Text(NumberAlphabet, 10);
            var sb = new StringBuilder(Escape(s)).Append(" -> ");
            sb.Append(uint.TryParse(s, NumberStyles.Integer, null, out uint a) ? a.ToString() : "no").Append(' ');
            sb.Append(ulong.TryParse(s, NumberStyles.Integer, null, out ulong c) ? c.ToString() : "no").Append(' ');
            sb.Append(TryOrException(() => uint.Parse(s, NumberStyles.HexNumber).ToString()));
            return sb.ToString();
        }
    }
}

// ---- culture-sensitive cases (ICU) ----------------------------------------------------------------

CultureInfo Culture() => CultureInfo.GetCultureInfo(Pick("", "en-US", "pt-BR", "de-DE", "fr-FR", "de-CH", "es-ES", "it-IT", "ja-JP", "hi-IN",
    "sv-SE", "nl-NL", "ru-RU", "pl-PL", "en-GB", "tr-TR", "ar-EG", "fa-IR", "zh-CN", "ko-KR", "da-DK", "cs-CZ", "fi-FI", "nb-NO", "pt-PT", "en-IN"));

string StandardOrCustom(string custom) => Next(3) == 0 ? Text(custom, 6) : Pick("G", "N", "C", "P", "F", "E", "R", "D", "X", "") + (Next(2) == 0 ? Next(12).ToString() : "");

string RunCulture(int target)
{
    var c = Culture();
    switch (target)
    {
        case 0:
        {
            string f = StandardOrCustom(FormatAlphabet);
            double v = Next(5) == 0 ? BitConverter.Int64BitsToDouble((long)NextU64()) : Value() / Math.Pow(10, Next(12));
            long n = Value();
            decimal m = (decimal)(Value() % 1000000000) / (decimal)Math.Pow(10, Next(8));
            return c.Name + " " + Escape(f) + " -> " + Escape(v.ToString(f, c)) + " | " + Escape(n.ToString(f, c)) + " | " + Escape(m.ToString(f, c))
                + " | " + Escape(((float)v).ToString(c)) + " | " + Escape(string.Format(c, "{0} {1:N} {2}", v, n, m));
        }
        case 1:
        {
            var date = new DateTime((long)(NextU64() % (ulong)DateTime.MaxValue.Ticks), Next(2) == 0 ? DateTimeKind.Utc : DateTimeKind.Unspecified);
            string f = Next(2) == 0 ? Pick("d", "D", "f", "F", "g", "G", "m", "M", "t", "T", "y", "Y", "o", "r", "s", "u", "U", "") : Text(DateAlphabet, 8);
            return c.Name + " " + Escape(f) + " -> " + Escape(date.ToString(f, c)) + " | " + Escape(new TimeSpan(Value()).ToString(Pick("c", "g", "G"), c));
        }
        case 2:
        {
            var nf = c.NumberFormat;
            string alphabet = "0123456789000 eE" + nf.NumberDecimalSeparator + nf.NumberGroupSeparator + nf.CurrencySymbol + nf.NegativeSign + nf.PositiveSign
                + nf.CurrencyDecimalSeparator + nf.CurrencyGroupSeparator + "()-+.,  %";
            string s = Next(8) == 0 ? Pick(nf.NaNSymbol, nf.PositiveInfinitySymbol, nf.NegativeInfinitySymbol, "-" + nf.NaNSymbol, " " + nf.PositiveInfinitySymbol + " ") : Text(alphabet, 14);
            var style = Next(3) == 0 ? (NumberStyles)(Next(1024) & ~0x200) : PickStyle(NumberStyles.Any, NumberStyles.Float | NumberStyles.AllowThousands, NumberStyles.Number, NumberStyles.Currency, NumberStyles.Integer);
            var sb = new StringBuilder(c.Name).Append(' ').Append(Escape(s)).Append(' ').Append((int)style).Append(" -> ");
            sb.Append(double.TryParse(s, style, c, out double d) ? d.ToString("R", CultureInfo.InvariantCulture) : "no").Append(' ');
            sb.Append(decimal.TryParse(s, style, c, out decimal m) ? m.ToString(CultureInfo.InvariantCulture) : "no").Append(' ');
            sb.Append(int.TryParse(s, style, c, out int i) ? i.ToString(CultureInfo.InvariantCulture) : "no").Append(' ');
            sb.Append(long.Parse(s, style, c));
            return sb.ToString();
        }
        case 3:
        {
            var date = new DateTime(1900 + Next(250), 1 + Next(12), 1 + Next(28), Next(24), Next(60), Next(60));
            string f = Pick("d", "D", "f", "F", "g", "G", "m", "t", "T", "y", "");
            string text = date.ToString(f, c);
            if (Next(3) == 0 && text.Length > 0) text = text.Remove(Next(text.Length), 1);
            var sb = new StringBuilder(c.Name).Append(' ').Append(Escape(text)).Append(" -> ");
            sb.Append(DateTime.TryParse(text, c, DateTimeStyles.None, out DateTime parsed) ? parsed.ToString("o") : "no").Append(' ');
            sb.Append(DateTime.TryParseExact(text, f.Length == 0 ? "G" : f, c, DateTimeStyles.None, out parsed) ? parsed.ToString("o") : "no");
            return sb.ToString();
        }
        case 4:
        {
            string a = Text(CompareAlphabet, 6), b = Text(CompareAlphabet, 6);
            var options = (CompareOptions)(Next(4) == 0 ? 0 : Next(32));
            var ci = c.CompareInfo;
            return c.Name + " " + Escape(a) + " " + Escape(b) + " " + (int)options + " -> " + Math.Sign(ci.Compare(a, b, options)) + " " + ci.IndexOf(a, b, options)
                + " " + ci.LastIndexOf(a, b, options) + " " + ci.IsPrefix(a, b, options) + " " + ci.IsSuffix(a, b, options) + " " + Math.Sign(string.Compare(a, b, c, CompareOptions.None));
        }
        default:
        {
            string s = Text(CompareAlphabet, 10);
            var ti = c.TextInfo;
            return c.Name + " " + Escape(s) + " -> " + Escape(ti.ToUpper(s)) + " " + Escape(ti.ToLower(s)) + " " + Escape(s.ToUpperInvariant()) + " " + Escape(ti.ToTitleCase(s));
        }
    }
}

string Pick(params string[] items) => items[Next(items.Length)];
NumberStyles PickStyle(params NumberStyles[] items) => items[Next(items.Length)];

ulong NextU64()
{
    state ^= state << 13; state ^= state >> 7; state ^= state << 17;
    return state;
}

int Next(int bound) => (int)(NextU64() % (ulong)bound);

// Mostly well-formed JSON (objects, arrays, escaped strings, numbers, literals, whitespace and
// comments), then sometimes a character inserted, deleted or replaced.
string Json()
{
    var sb = new StringBuilder();
    JsonValue(sb, 0);
    for (int edits = Next(4) == 0 ? 1 + Next(2) : 0; edits > 0 && sb.Length > 0; edits--)
    {
        int at = Next(sb.Length);
        switch (Next(3))
        {
            case 0: sb.Insert(at, JsonNoise[Next(JsonNoise.Length)]); break;
            case 1: sb.Remove(at, 1); break;
            default: sb[at] = JsonNoise[Next(JsonNoise.Length)]; break;
        }
    }
    return sb.ToString();
}

void JsonValue(StringBuilder sb, int depth)
{
    Space(sb);
    switch (depth > 4 ? 2 + Next(4) : Next(7))
    {
        case 0:
        {
            sb.Append('{');
            for (int i = 0, n = Next(4); i < n; i++)
            {
                if (i > 0) sb.Append(',');
                Space(sb);
                JsonString(sb);
                Space(sb);
                sb.Append(':');
                JsonValue(sb, depth + 1);
            }
            if (Next(8) == 0) sb.Append(',');
            Space(sb);
            sb.Append('}');
            break;
        }
        case 1:
        {
            sb.Append('[');
            for (int i = 0, n = Next(4); i < n; i++)
            {
                if (i > 0) sb.Append(',');
                JsonValue(sb, depth + 1);
            }
            if (Next(8) == 0) sb.Append(',');
            Space(sb);
            sb.Append(']');
            break;
        }
        case 2: JsonString(sb); break;
        case 3: sb.Append(Next(6) == 0 ? Text(NumberAlphabet, 8) : JsonNumber()); break;
        case 4: sb.Append(Next(3) switch { 0 => "true", 1 => "false", _ => "null" }); break;
        default: sb.Append(JsonNumber()); break;
    }
    Space(sb);
}

string JsonNumber()
{
    var sb = new StringBuilder();
    if (Next(3) == 0) sb.Append('-');
    sb.Append(Next(4) == 0 ? "0" : (Next(3) == 0 ? Value() : Next(1000)).ToString().TrimStart('-'));
    if (Next(3) == 0) sb.Append('.').Append(Text("0123456789", 6 ) is { Length: > 0 } f ? f : "5");
    if (Next(4) == 0) sb.Append(Next(2) == 0 ? 'e' : 'E').Append(Next(3) switch { 0 => "+", 1 => "-", _ => "" }).Append(Next(400));
    return sb.ToString();
}

void JsonString(StringBuilder sb)
{
    sb.Append('"');
    for (int i = 0, n = Next(8); i < n; i++)
    {
        if (Next(5) == 0) sb.Append(Next(9) switch { 0 => "\\n", 1 => "\\\"", 2 => "\\u00e9", 3 => "\\ud83d\\ude00", 4 => "\\ud800", 5 => "\\/", 6 => "\\t", 7 => "\\x", _ => "\\u12G4" });
        else sb.Append(JsonStringAlphabet[Next(JsonStringAlphabet.Length)]);
    }
    sb.Append('"');
}

void Space(StringBuilder sb)
{
    switch (Next(10))
    {
        case 0: sb.Append(' '); break;
        case 1: sb.Append("\n  "); break;
        case 2: sb.Append(Next(2) == 0 ? "/* c */" : "// c\n"); break;
    }
}

// Mostly small and boundary-adjacent values, sometimes any 64-bit pattern.
long Value() => Next(4) switch
{
    0 => (long)NextU64(),
    1 => Next(3) switch { 0 => long.MaxValue - Next(3), 1 => long.MinValue + Next(3), _ => int.MinValue + Next(3) },
    _ => (long)(NextU64() % 2000001) - 1000000,
};

string Text(string alphabet, int maxLength)
{
    int n = Next(maxLength + 1);
    var chars = new char[n];
    for (int i = 0; i < n; i++) chars[i] = alphabet[Next(alphabet.Length)];
    return new string(chars);
}

static string TryOrException(Func<string> action)
{
    try { return action(); }
    catch (Exception e) { return "!" + e.GetType().Name; }
}

static string Escape(string s)
{
    var sb = new StringBuilder();
    foreach (char c in s)
    {
        if (c < 0x20 || c > 0x7E) sb.Append("\\u").Append(((int)c).ToString("X4"));
        else sb.Append(c);
    }
    return sb.ToString();
}

partial class Program
{
    const string CompareAlphabet = "aAbBcCzZeéEÉe\u0301äÄåÅöiIİıßs-_ \u00AD\u0000chll1";
    const string NumberAlphabet = "0123456789000111999-+.,eE xX_()$abcdefABCDEF \t";
    const string FormatAlphabet = "0123456789#.,;%‰eE+-NnFfGgCcPpXxDdRrEe'\\ ";
    const string CompositeAlphabet = "{}{}{}012,:-5XN2D3Ee0#.ab ";
    const string DateAlphabet = "dddHHhhmmssfffFFFtzyyyMMMgK:/.-' \\%";
    const string StringAlphabet = "ab, \t.aéb ";
    const string JsonStringAlphabet = "aZ09 é€<>&'+\u0001\u001f\u007f\u2028\ud83d\ude00\udc00";
    const string Base64Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/= \r\n\t!?";
    const string HexAlphabet = "0123456789abcdefABCDEF \t-+xZ";
    const string UriAlphabet = "http://example.com:8080/a/b/../c?q=1&k=%20#frag \\[]@";
    const string JsonNoise = "{}[]:,\"\\0-.eE tfn/*\u0000";
}

[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(Dictionary<string, List<int>>))]
internal partial class FuzzJsonContext : JsonSerializerContext { }
