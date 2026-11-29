// System.Uri throughput, the program behind the NativeAOT column of docs/il-first/System.Private.Uri.md (tools/il-first/measure-aot.sh):
// parsing absolute URIs and reading their parts, composing with UriBuilder and base + relative resolution, and the static escaping
// helpers. Only URIs the corelib's former hand-written Uri accepted, so the same program measured both routes. The output is checksums only.
using System;

long check = 0;
var baseUri = new Uri("http://example.com/a/b/c/");
for (int i = 0; i < 400_000; i++)
{
    var uri = new Uri($"https://Host{i & 63}.Example.com:8443/path/{i}/item.html?q={i & 1023}#frag");
    check += uri.Host.Length + uri.Port + uri.AbsolutePath.Length + uri.Query.Length + uri.Fragment.Length + uri.AbsoluteUri.Length;
    var builder = new UriBuilder("http", "example.org", 8000 + (i & 7), "/x/" + i) { Query = "k=" + (i & 255) };
    check += builder.Uri.ToString().Length;
    check += new Uri(baseUri, "../d/" + (i & 511) + "/e.txt").AbsolutePath.Length;
    var escaped = Uri.EscapeDataString("name " + i + "/value & more=" + (i & 15));
    check += escaped.Length + Uri.UnescapeDataString(escaped).Length;
}
Console.WriteLine(check);
