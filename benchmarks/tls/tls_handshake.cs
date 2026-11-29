// In-process TLS handshakes over loopback TCP: an SslStream server with a self-signed RSA-2048 certificate and an SslStream
// client that pins it, one byte each way, then both closed; repeated, sequentially. Prints the mean time per handshake
// (benchmarks/tls/run.sh parses the "bench" lines). The certificate goes through a PKCS#12 round trip because SChannel
// needs a persisted key for a server certificate; the client's check compares the certificate itself (pinning), so
// validation stays on.
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

int count = args.Length > 0 ? int.Parse(args[0]) : 300;
using RSA key = RSA.Create(2048);
var req = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var san = new SubjectAlternativeNameBuilder();
san.AddDnsName("localhost");
req.CertificateExtensions.Add(san.Build());
req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
using X509Certificate2 made = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
using X509Certificate2 cert = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12, "bench"), "bench");
byte[] pinned = cert.RawData;

using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
int port = ((IPEndPoint)listener.LocalEndpoint).Port;
string protocol = "", cipher = "";

async Task Once()
{
    Task<TcpClient> accept = listener.AcceptTcpClientAsync();
    using var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, port);
    using TcpClient server = await accept;
    using var serverTls = new SslStream(server.GetStream());
    using var clientTls = new SslStream(client.GetStream(), false,
        (_, c, _, errors) => c is not null && c.GetRawCertData().AsSpan().SequenceEqual(pinned));
    Task serverAuth = serverTls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert });
    await clientTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" });
    await serverAuth;
    byte[] one = [42], back = new byte[1];
    await clientTls.WriteAsync(one);
    if (await serverTls.ReadAsync(back) != 1 || back[0] != 42) throw new InvalidOperationException("server read");
    await serverTls.WriteAsync(back);
    if (await clientTls.ReadAsync(one) != 1 || one[0] != 42) throw new InvalidOperationException("client read");
    protocol = clientTls.SslProtocol.ToString();
    cipher = clientTls.NegotiatedCipherSuite.ToString();
}

for (int i = 0; i < 20; i++) await Once(); // warm-up: first-use initialization, the OS's provider caches
var sw = Stopwatch.StartNew();
for (int i = 0; i < count; i++) await Once();
sw.Stop();
Console.WriteLine($"bench handshake_us {sw.Elapsed.TotalMicroseconds / count:F0}");
Console.WriteLine($"info {protocol} {cipher}");
