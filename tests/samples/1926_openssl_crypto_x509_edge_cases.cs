// Regression test for OpenSSL/platform crypto edge cases: HKDF empty inputs, X.509 IP SAN vs CN
// matching and GetNameInfo, AES CBC round-trip, and DSA sign/verify/import/export.
using System;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

class Program
{
    static void Main()
    {
        // HKDF with empty IKM / salt / info (exercises empty-key handling in OpenSSL PAL).
        byte[] prk = HKDF.Extract(HashAlgorithmName.SHA256, Array.Empty<byte>(), Array.Empty<byte>());
        byte[] derived = HKDF.DeriveKey(HashAlgorithmName.SHA256, Array.Empty<byte>(), 32, Array.Empty<byte>(), Array.Empty<byte>());
        byte[] expanded = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, Array.Empty<byte>());
        byte[] spanDerived = new byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, "ikm"u8, spanDerived, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty);
        byte[] arrayDerived = HKDF.DeriveKey(HashAlgorithmName.SHA256, "ikm"u8.ToArray(), 32);
        Console.WriteLine($"hkdf: {derived.AsSpan().SequenceEqual(expanded)} {spanDerived.AsSpan().SequenceEqual(arrayDerived)}");

        // X.509 IP SAN vs CN matching and GetNameInfo.
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req1 = new CertificateRequest("CN=127.0.0.1", ecdsa, HashAlgorithmName.SHA256);
        var san1 = new SubjectAlternativeNameBuilder();
        san1.AddIpAddress(IPAddress.Parse("10.0.0.1"));
        req1.CertificateExtensions.Add(san1.Build());
        using var c1 = req1.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        Console.WriteLine($"x509-ip: {c1.MatchesHostname("127.0.0.1")} {c1.MatchesHostname("10.0.0.1")}");

        var req2 = new CertificateRequest("O=Acme, C=US", ecdsa, HashAlgorithmName.SHA256);
        using var c2 = req2.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        Console.WriteLine($"x509-name: {c2.GetNameInfo(X509NameType.SimpleName, false)}");

        // AES CBC round-trip (exercises EvpCipherReset IV length validation).
        using var aes = Aes.Create();
        aes.GenerateKey();
        aes.GenerateIV();
        byte[] pt = Encoding.UTF8.GetBytes("wave2a-crypto-payload");
        byte[] ct = aes.EncryptCbc(pt, aes.IV);
        byte[] rt = aes.DecryptCbc(ct, aes.IV);
        Console.WriteLine($"aes-cbc: {pt.AsSpan().SequenceEqual(rt)}");

        // DSA sign/verify + explicit parameter import/export on Linux (OpenSSL PAL).
        bool dsaOk = true;
        if (OperatingSystem.IsLinux())
        {
            using var dsa = DSA.Create(1024);
            byte[] msg = Encoding.UTF8.GetBytes("dsa-check");
            byte[] sig = dsa.SignData(msg, HashAlgorithmName.SHA256);
            dsaOk &= dsa.VerifyData(msg, sig, HashAlgorithmName.SHA256);
            DSAParameters parms = dsa.ExportParameters(includePrivateParameters: true);
            using var dsa2 = DSA.Create();
            dsa2.ImportParameters(parms);
            dsaOk &= dsa2.VerifyData(msg, sig, HashAlgorithmName.SHA256);
        }
        Console.WriteLine($"dsa: {dsaOk}");
    }
}
