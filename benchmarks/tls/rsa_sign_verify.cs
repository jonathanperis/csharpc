// RSA-2048 through the platform's provider (OpenSSL on Linux, CNG on Windows, Security.framework on macOS): key generation,
// PKCS#1 v1.5 and PSS signatures over SHA-256, and their verification. Prints the mean time of each operation
// (benchmarks/tls/run.sh parses the "bench" lines); every signature is checked.
using System.Diagnostics;
using System.Security.Cryptography;

int scale = args.Length > 0 ? int.Parse(args[0]) : 1;
byte[] data = new byte[1024];
for (int i = 0; i < data.Length; i++) data[i] = (byte)(i * 31);

double Mean(int n, Action op)
{
    op(); // warm-up
    var sw = Stopwatch.StartNew();
    for (int i = 0; i < n; i++) op();
    return sw.Elapsed.TotalMicroseconds / n;
}

Console.WriteLine($"bench keygen_us {Mean(10 * scale, () => { using RSA k = RSA.Create(2048); k.ExportParameters(false); }):F0}");
using RSA rsa = RSA.Create(2048);
byte[] pkcs1 = rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
byte[] pss = rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
Console.WriteLine($"bench sign_pkcs1_us {Mean(300 * scale, () => rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)):F1}");
Console.WriteLine($"bench verify_pkcs1_us {Mean(3000 * scale, () => { if (!rsa.VerifyData(data, pkcs1, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw new CryptographicException("pkcs1"); }):F1}");
Console.WriteLine($"bench sign_pss_us {Mean(300 * scale, () => rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)):F1}");
Console.WriteLine($"bench verify_pss_us {Mean(3000 * scale, () => { if (!rsa.VerifyData(data, pss, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)) throw new CryptographicException("pss"); }):F1}");
Console.WriteLine($"info {rsa.GetType().Name} {rsa.KeySize}");
