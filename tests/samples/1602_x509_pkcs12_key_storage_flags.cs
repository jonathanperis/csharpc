// Where a PKCS#12 import puts its private key, by X509KeyStorageFlags: the default, user and machine key sets, ephemeral keys, persisted
// keys, and exportable or not, then whether the key signs and whether it exports again (as PKCS#8 and as PKCS#12). Real .NET keeps the key
// in a temporary keychain on macOS, in CNG / CryptoAPI key containers on Windows and in memory on Linux, and the platforms disagree on
// which flags they accept and what "not exportable" means (docs/adr/0022-tls.md); the recording is real .NET's on each. Keys are random,
// so only facts that do not depend on them are printed.
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using RSA key = RSA.Create(2048);
var req = new CertificateRequest("CN=csharpc 1602 key storage, O=csharpc", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
using X509Certificate2 made = req.CreateSelfSigned(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2045, 1, 1, 0, 0, 0, TimeSpan.Zero));
byte[] pfx = made.Export(X509ContentType.Pkcs12, "pw");
byte[] data = [7, 7, 7];

string Outcome(Func<string> f)
{
    try { return f(); }
    catch (Exception e) { return $"{e.GetType().Name}: {e.Message}"; }
}

foreach (X509KeyStorageFlags flags in new[]
{
    X509KeyStorageFlags.DefaultKeySet,
    X509KeyStorageFlags.Exportable,
    X509KeyStorageFlags.UserKeySet,
    X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable,
    X509KeyStorageFlags.EphemeralKeySet,
    X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable,
    X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.MachineKeySet,
    X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.PersistKeySet,
})
{
    Console.WriteLine($"{flags}:");
    X509Certificate2? cert = null;
    Console.WriteLine("  load: " + Outcome(() => { cert = X509CertificateLoader.LoadPkcs12(pfx, "pw", flags); return $"key={cert.HasPrivateKey}"; }));
    if (cert is null) continue;
    using (cert)
    {
        Console.WriteLine("  sign: " + Outcome(() =>
        {
            using RSA rsa = cert.GetRSAPrivateKey()!;
            byte[] sig = rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            return $"{sig.Length} verifies={made.GetRSAPublicKey()!.VerifyData(data, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)}";
        }));
        Console.WriteLine("  export pkcs8: " + Outcome(() =>
        {
            using RSA rsa = cert.GetRSAPrivateKey()!;
            byte[] pkcs8 = rsa.ExportEncryptedPkcs8PrivateKey("pw", new PbeParameters(PbeEncryptionAlgorithm.Aes128Cbc, HashAlgorithmName.SHA256, 1000));
            using RSA back = RSA.Create();
            back.ImportEncryptedPkcs8PrivateKey("pw", pkcs8, out _);
            return $"round trip={back.ExportRSAPublicKeyPem() == key.ExportRSAPublicKeyPem()}";
        }));
        Console.WriteLine("  export pkcs12: " + Outcome(() =>
        {
            using X509Certificate2 again = X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12, "pw2"), "pw2", X509KeyStorageFlags.EphemeralKeySet);
            return $"key={again.HasPrivateKey} same={again.Thumbprint == made.Thumbprint}";
        }));
    }
}
