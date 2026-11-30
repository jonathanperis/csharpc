// Hashing, HMAC and AES without TLS (#449): SHA-256 one-shot and incremental, HMAC-SHA256 and AES-CBC through the platform's provider
// (OpenSSL on Linux, CNG on Windows, CommonCrypto on macOS; csharpc's managed copies on WebAssembly).
using System.Security.Cryptography;
using System.Text;

byte[] data = Encoding.UTF8.GetBytes("csharpc");
Console.WriteLine(Convert.ToHexString(SHA256.HashData(data)));
using (var inc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
{
    inc.AppendData(data);
    inc.AppendData(data);
    Console.WriteLine(Convert.ToHexString(inc.GetHashAndReset()));
}
byte[] key = SHA256.HashData(Encoding.UTF8.GetBytes("key"));
Console.WriteLine(Convert.ToHexString(HMACSHA256.HashData(key, data)));
using var aes = Aes.Create();
aes.Key = key;
byte[] iv = new byte[16];
byte[] ct = aes.EncryptCbc(data, iv);
Console.WriteLine(Convert.ToHexString(ct));
Console.WriteLine(Encoding.UTF8.GetString(aes.DecryptCbc(ct, iv)));
