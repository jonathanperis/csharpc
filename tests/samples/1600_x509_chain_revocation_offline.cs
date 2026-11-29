// X509Chain over a chain made at run time (root, intermediate, leaf with CertificateRequest, RSA-2048 keys) and validated with
// each revocation mode that needs no network: NoCheck, and Offline with every revocation flag (the certificates carry no CRL
// distribution point, so Offline can only report that it does not know). Also a custom-root trust store, a missing
// intermediate, an expired leaf, an application-policy mismatch and the ignore flags. Real .NET answers these with
// OpenSSL on Linux, CryptoAPI on Windows and Security.framework on macOS (docs/adr/0022-tls.md); the dates are fixed and
// the keys random, so only facts that do not depend on the keys are printed. The names carry the sample's number, and nothing is added to
// a store, so no other test's chain building can find these certificates.
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

DateTimeOffset notBefore = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero), notAfter = new(2045, 1, 1, 0, 0, 0, TimeSpan.Zero);
DateTime at = new(2030, 6, 1, 0, 0, 0, DateTimeKind.Utc);

X509Certificate2 Make(string name, RSA key, X509Certificate2? issuer, RSA? issuerKey, bool ca, byte serial, DateTimeOffset from, DateTimeOffset to)
{
    var req = new CertificateRequest(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    req.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, false, 0, true));
    req.CertificateExtensions.Add(new X509KeyUsageExtension(ca ? X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign : X509KeyUsageFlags.DigitalSignature, true));
    if (!ca) req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
    req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
    if (issuer is null) return req.CreateSelfSigned(from, to);
    req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(issuer, true, false));
    return req.Create(issuer.SubjectName, X509SignatureGenerator.CreateForRSA(issuerKey!, RSASignaturePadding.Pkcs1), from, to, [0x20, serial]);
}

using RSA rootKey = RSA.Create(2048), midKey = RSA.Create(2048), leafKey = RSA.Create(2048);
using X509Certificate2 root = Make("CN=csharpc 1600 revocation root, O=csharpc", rootKey, null, null, true, 1, notBefore, notAfter);
using X509Certificate2 mid = Make("CN=csharpc 1600 revocation intermediate, O=csharpc", midKey, root, rootKey, true, 2, notBefore, notAfter);
using X509Certificate2 leaf = Make("CN=leaf.1600.csharpc.test", leafKey, mid, midKey, false, 3, notBefore, notAfter);
using X509Certificate2 expired = Make("CN=expired.1600.csharpc.test", leafKey, mid, midKey, false, 4, notBefore, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));

string Flags(X509ChainStatus[] statuses)
{
    X509ChainStatusFlags all = 0;
    foreach (X509ChainStatus s in statuses) all |= s.Status;
    return all == 0 ? "NoError" : all.ToString();
}

void Report(string label, X509Certificate2 target, Action<X509ChainPolicy> configure, bool withMid = true, bool customRoot = true)
{
    using var chain = new X509Chain();
    X509ChainPolicy p = chain.ChainPolicy;
    p.VerificationTime = at;
    p.RevocationMode = X509RevocationMode.NoCheck;
    p.DisableCertificateDownloads = true;
    if (customRoot) { p.TrustMode = X509ChainTrustMode.CustomRootTrust; p.CustomTrustStore.Add(root); }
    else p.ExtraStore.Add(root);
    if (withMid) p.ExtraStore.Add(mid);
    configure(p);
    bool ok = chain.Build(target);
    Console.WriteLine($"{label}: build={ok} elements={chain.ChainElements.Count} status={Flags(chain.ChainStatus)}");
    foreach (X509ChainElement e in chain.ChainElements)
        Console.WriteLine($"  {e.Certificate.GetNameInfo(X509NameType.SimpleName, false)}: {Flags(e.ChainElementStatus)}");
}

Console.WriteLine($"leaf issuer={leaf.Issuer} serial={leaf.SerialNumber} ca={((X509BasicConstraintsExtension)mid.Extensions["2.5.29.19"]!).CertificateAuthority}");
Report("nocheck", leaf, _ => { });
foreach (X509RevocationFlag flag in new[] { X509RevocationFlag.EndCertificateOnly, X509RevocationFlag.EntireChain, X509RevocationFlag.ExcludeRoot })
{
    Report($"offline {flag}", leaf, p => { p.RevocationMode = X509RevocationMode.Offline; p.RevocationFlag = flag; });
    Report($"offline {flag}, unknown revocation ignored", leaf, p =>
    {
        p.RevocationMode = X509RevocationMode.Offline;
        p.RevocationFlag = flag;
        p.VerificationFlags = X509VerificationFlags.IgnoreEndRevocationUnknown | X509VerificationFlags.IgnoreCertificateAuthorityRevocationUnknown
            | X509VerificationFlags.IgnoreRootRevocationUnknown;
    });
}
Report("no intermediate", leaf, _ => { }, withMid: false);
Report("expired", expired, _ => { });
Report("expired, time ignored", expired, p => p.VerificationFlags = X509VerificationFlags.IgnoreNotTimeValid);
Report("before the validity", leaf, p => p.VerificationTime = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc));
Report("client-auth policy", leaf, p => p.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.2")));
Report("server-auth policy", leaf, p => p.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")));
Report("untrusted root", leaf, _ => { }, customRoot: false);
Report("untrusted root, allowed", leaf, p => p.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority, customRoot: false);
Report("root itself", root, _ => { });
