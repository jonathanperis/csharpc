// System.Uri from System.Private.Uri's IL (ADR 0023, #442): parsing, composing and escaping URIs, printed.
var uri = new Uri("https://User@Example.COM:8443/a/./b/../c%20d?q=1#top");
Console.WriteLine($"{uri.AbsoluteUri} {uri.Host} {uri.Port} {uri.AbsolutePath} {uri.Query} {uri.Fragment} {uri.UserInfo}");
Console.WriteLine(new Uri(uri, "../x/y.txt"));
Console.WriteLine(new UriBuilder("http", "example.org", 8080, "/p") { Query = "k=v" }.Uri);
Console.WriteLine(Uri.EscapeDataString("a b&c=d/é") + " " + Uri.UnescapeDataString("a%20b%2Fc"));
Console.WriteLine(Uri.TryCreate("not a uri", UriKind.Absolute, out _));
