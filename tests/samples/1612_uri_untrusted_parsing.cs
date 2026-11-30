// System.Uri over untrusted text (#442: the framework's URI parser replaced csharpc's hand-written one). Host parsing (IDN, IPv4
// shorthand, IPv6 with scope ids, user info, ports), normalization (case, percent-encoded unreserved characters, dot segments,
// backslashes), escaping of Unicode and control characters, and the inputs the parser must reject.
using System;
using System.Text;

string[] inputs =
[
    "HTTP://WWW.Example.COM:80/A/./B/../C?Q=1#F",
    "http://bücher.example/straße?ä=ö#ü",
    "http://xn--bcher-kva.example/",
    "http://127.1/", "http://0x7f.0.0.1/", "http://2130706433/", "http://017700000001/", "http://256.1.1.1/",
    "http://[::1]:8080/x", "http://[fe80::1%25eth0]/", "http://[2001:DB8::0:1]/", "http://[::ffff:192.168.1.1]/", "http://[::1/",
    "http://user:p%40ss@host.example:65535/", "http://host.example:65536/", "http://host.example:-1/", "http://host.example:/",
    "http://host.example/%41%42%43/%7e%2F%2f%25", "http://host.example/a%2e%2E/b", "http://host.example/a/b/../../../../c",
    "http://host.example\\a\\b\\..\\c", "http://host.example/a b?c d#e f", "http://host.example/\u0001\u007f",
    "http://host.example/%zz%4", "http://host.example/%C3%A9%E2%82%AC%F0%9F%98%80", "http://host.example/%C3%28",
    "http://ho st.example/", "http://host..example/", "http://-host.example/", "http://host_name.example/", "http:///path",
    "https://example.com:443/", "ftp://ftp.example.com:21/pub", "ws://example.com:80/chat", "wss://example.com:443/",
    "mailto:someone@example.com?subject=hi", "urn:isbn:0451450523", "news:comp.lang.c", "tel:+1-816-555-1212",
    "custom-scheme://Authority/Path?Q", "file:///etc/passwd", "file://server/share/file.txt", "file:///C:/dir/../x.txt",
    "javascript:alert(1)", "data:text/plain;base64,SGVsbG8=", "http://example.com/" + new string('a', 300),
    "", " ", "http://", "http:", "//example.com/path", "/relative/path", "relative/../path", "?query", "#frag",
    "http://example.com/path?%", "http://example.com/\uD800", "http://[v1.fe80::a]/", "http://example.com:8080:9090/",
];

foreach (var input in inputs)
{
    var shown = Show(input);
    if (!Uri.TryCreate(input, UriKind.RelativeOrAbsolute, out var uri)) { Console.WriteLine($"{shown}: rejected"); continue; }
    if (!uri.IsAbsoluteUri) { Console.WriteLine($"{shown}: relative {Show(uri.OriginalString)} -> {Show(uri.ToString())}"); continue; }
    Console.WriteLine($"{shown}:");
    Console.WriteLine($"  abs={Show(uri.AbsoluteUri)} str={Show(uri.ToString())}");
    Console.WriteLine($"  scheme={uri.Scheme} host={Show(uri.Host)} idn={Show(uri.IdnHost)} dns={Show(uri.DnsSafeHost)} type={uri.HostNameType} port={uri.Port} default={uri.IsDefaultPort}");
    Console.WriteLine($"  user={Show(uri.UserInfo)} path={Show(uri.AbsolutePath)} query={Show(uri.Query)} frag={Show(uri.Fragment)} loopback={uri.IsLoopback} unc={uri.IsUnc} file={uri.IsFile}");
    Console.WriteLine($"  segments={string.Join("|", uri.Segments)} local={Show(uri.LocalPath)}");
    Console.WriteLine($"  safe={Show(uri.GetComponents(UriComponents.PathAndQuery, UriFormat.SafeUnescaped))} unescaped={Show(uri.GetComponents(UriComponents.PathAndQuery, UriFormat.Unescaped))}");
}

foreach (var kind in new[] { UriKind.Absolute, UriKind.Relative })
    foreach (var input in new[] { "http://example.com/a b", "http://example.com/a%20b", "a b", "a%20b", "http://exa mple.com/" })
        Console.WriteLine($"well-formed {kind} {Show(input)}: {Uri.IsWellFormedUriString(input, kind)}");

var baseUri = new Uri("http://a/b/c/d;p?q");
foreach (var reference in new[] { "g:h", "g", "./g", "g/", "/g", "//g", "?y", "g?y", "#s", "g#s", "g?y#s", ";x", "g;x", "", ".", "./", "..", "../", "../g", "../..", "../../", "../../g", "../../../g", "../../../../g", "/./g", "/../g", "g.", ".g", "g..", "..g", "./../g", "./g/.", "g/./h", "g/../h", "g;x=1/./y", "g;x=1/../y", "g?y/./x", "g?y/../x", "g#s/./x", "g#s/../x", "http:g" })
    Console.WriteLine($"resolve {Show(reference)} -> {(Uri.TryCreate(baseUri, reference, out var resolved) ? resolved.ToString() : "rejected")}");

foreach (var text in new[] { "a b+c&d=e/f?g#h", "\u00e9\u20ac\U0001F600", "\uD800x", "x\uDC00", "~-._", "%41" })
    Console.WriteLine($"escape {Show(text)}: {Uri.EscapeDataString(text)}");
foreach (var text in new[] { "%41%42", "%zz", "%4", "%C3%A9", "%C3%28", "%F0%9F%98%80", "%E2%82", "+%2B" })
    Console.WriteLine($"unescape {text}: {Show(Uri.UnescapeDataString(text))}");
foreach (var text in new[] { "example.com", "127.0.0.1", "::1", "[::1]", "ex ample", "", "bücher.example", "a_b" })
    Console.WriteLine($"check host {Show(text)}: {Uri.CheckHostName(text)}");
foreach (var text in new[] { "http", "h+t.t-p", "1http", "", "ht tp" })
    Console.WriteLine($"check scheme {Show(text)}: {Uri.CheckSchemeName(text)}");

try { _ = new Uri("http://host.example:99999/"); }
catch (UriFormatException e) { Console.WriteLine($"{e.GetType().Name}: {e.Message}"); }
try { _ = new Uri("relative/only", UriKind.Absolute); }
catch (UriFormatException e) { Console.WriteLine($"{e.GetType().Name}: {e.Message}"); }
try { _ = new Uri("http://example.com/", UriKind.Relative); }
catch (UriFormatException e) { Console.WriteLine($"{e.GetType().Name}: {e.Message}"); }

var left = new Uri("http://Example.com/a/b/c.html");
Console.WriteLine(left.MakeRelativeUri(new Uri("http://example.com/a/x/y.html")));
Console.WriteLine(left.IsBaseOf(new Uri("http://example.com/a/b/d")));
Console.WriteLine(Uri.Compare(left, new Uri("HTTP://EXAMPLE.COM/a/b/c.html"), UriComponents.AbsoluteUri, UriFormat.SafeUnescaped, StringComparison.Ordinal));
Console.WriteLine(left == new Uri("http://example.com:80/a/b/c.html#x"));

static string Show(string s)
{
    var b = new StringBuilder();
    foreach (var c in s) b.Append(c is < ' ' or > '~' ? $"\\u{(int)c:x4}" : c.ToString());
    return b.ToString();
}
