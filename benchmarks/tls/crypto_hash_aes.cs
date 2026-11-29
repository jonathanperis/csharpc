// Hashing, HMAC, AES, PBKDF2 and random numbers through the platform's provider (OpenSSL on Linux, CNG on Windows, CommonCrypto on
// macOS): the per-call cost on small inputs and the throughput on 1 MiB. Prints the mean time of each operation (benchmarks/tls/run.sh
// parses the "bench" lines); the "info" line is a checksum of the outputs, so every engine must print the same one.
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

int scale = args.Length > 0 ? int.Parse(args[0]) : 1;
byte[] big = new byte[1 << 20];
for (int i = 0; i < big.Length; i++) big[i] = (byte)(i * 31 + (i >> 7));
byte[] key = big[..32], iv = big[32..48];
byte[] digest = new byte[64];
long check = 0;

double Mean(int n, Action op)
{
    op(); // warm-up
    var sw = Stopwatch.StartNew();
    for (int i = 0; i < n; i++) op();
    return sw.Elapsed.TotalMicroseconds / n;
}

Console.WriteLine($"bench sha256_64B_us {Mean(200_000 * scale, () => { SHA256.HashData(big.AsSpan(0, 64), digest); check += digest[0]; }):F3}");
Console.WriteLine($"bench sha1_64B_us {Mean(200_000 * scale, () => { SHA1.HashData(big.AsSpan(0, 64), digest); check += digest[1]; }):F3}");
Console.WriteLine($"bench md5_64B_us {Mean(200_000 * scale, () => { MD5.HashData(big.AsSpan(0, 64), digest); check += digest[2]; }):F3}");
Console.WriteLine($"bench hmacsha256_64B_us {Mean(200_000 * scale, () => { HMACSHA256.HashData(key, big.AsSpan(0, 64), digest); check += digest[3]; }):F3}");
Console.WriteLine($"bench sha256_1MiB_us {Mean(50 * scale, () => check += SHA256.HashData(big)[4]):F1}");
Console.WriteLine($"bench sha512_1MiB_us {Mean(50 * scale, () => check += SHA512.HashData(big)[5]):F1}");
using (var inc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
    Console.WriteLine($"bench incremental_sha256_97B_us {Mean(200_000 * scale, () => inc.AppendData(big, 0, 97)):F3}");
using (var aes = Aes.Create())
{
    aes.Key = key;
    Console.WriteLine($"bench aes_cbc_encrypt_1MiB_us {Mean(30 * scale, () => check += aes.EncryptCbc(big, iv)[6]):F1}");
    byte[] ct = aes.EncryptCbc(big, iv);
    Console.WriteLine($"bench aes_cbc_decrypt_1MiB_us {Mean(30 * scale, () => check += aes.DecryptCbc(ct, iv)[7]):F1}");
    Console.WriteLine($"bench aes_ecb_16B_us {Mean(100_000 * scale, () => check += aes.EncryptEcb(big.AsSpan(0, 16), PaddingMode.None)[8]):F3}");
    Console.WriteLine($"bench cryptostream_256KiB_us {Mean(16 * scale, () =>
    {
        using var ms = new MemoryStream();
        using (var cs = new CryptoStream(ms, aes.CreateEncryptor(key, iv), CryptoStreamMode.Write)) cs.Write(big, 0, 256 * 1024);
        check += ms.ToArray()[9];
    }):F1}");
}
Console.WriteLine($"bench pbkdf2_sha256_10k_us {Mean(10 * scale, () => check += Rfc2898DeriveBytes.Pbkdf2(big.AsSpan(0, 16), big.AsSpan(16, 16), 10_000, HashAlgorithmName.SHA256, 32)[10]):F0}");
byte[] random = new byte[4096];
Console.WriteLine($"bench rng_4KiB_us {Mean(20_000 * scale, () => RandomNumberGenerator.Fill(random)):F3}");
Console.WriteLine($"info checksum {check}");
