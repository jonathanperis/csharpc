// RSA without TLS (#143): a key pair from RSA.Create, PKCS#1 v1.5 and PSS signatures over SHA-256, verified. On Windows it must stay
// CNG alone (System.Security.Cryptography from the framework's IL), without System.Net.Security or the certificate stores.
using System.Security.Cryptography;
using System.Text;

using var rsa = RSA.Create(2048);
byte[] data = Encoding.UTF8.GetBytes("csharpc");
byte[] sig = rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
Console.WriteLine($"{rsa.KeySize} {sig.Length} {rsa.VerifyData(data, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)}");
byte[] pss = rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
Console.WriteLine(rsa.VerifyData(data, pss, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
data[0] ^= 1;
Console.WriteLine(rsa.VerifyData(data, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
