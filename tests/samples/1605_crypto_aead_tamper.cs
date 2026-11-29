// Authenticated encryption must reject tampered input (#449): AES-GCM and ChaCha20-Poly1305 with a changed tag, ciphertext or
// associated data, and AES key unwrap of a changed blob. On macOS these are CryptoKit's, called through Swift's convention: the
// failure comes back in Swift's error register, so a C call in its place would "decrypt" forged data.
using System.Security.Cryptography;
using System.Text;

static string Hex(byte[] b) => Convert.ToHexString(b);
static void Try(string what, Action action)
{
    try { action(); Console.WriteLine(what + ": accepted"); }
    catch (Exception e) { Console.WriteLine(what + ": " + e.GetType().Name + ": " + e.Message); }
}

byte[] key = new byte[32], nonce = new byte[12];
for (int i = 0; i < key.Length; i++) key[i] = (byte)(i * 7 + 1);
for (int i = 0; i < nonce.Length; i++) nonce[i] = (byte)(0xA0 + i);
byte[] text = Encoding.ASCII.GetBytes("attack at dawn, bring the keys");
byte[] aad = Encoding.ASCII.GetBytes("header v1");

void Aead(string name, Action<byte[], byte[], byte[], byte[]> encrypt, Action<byte[], byte[], byte[], byte[], byte[]> decrypt)
{
    byte[] ct = new byte[text.Length], tag = new byte[16], pt = new byte[text.Length];
    encrypt(ct, tag, text, aad);
    Console.WriteLine($"{name} {Hex(ct)} {Hex(tag)}");
    decrypt(ct, tag, pt, aad, text);
    Console.WriteLine($"{name} back {Encoding.ASCII.GetString(pt)}");
    for (int round = 0; round < 3; round++)
    {
        byte[] t = (byte[])tag.Clone(), c = (byte[])ct.Clone(), a = (byte[])aad.Clone(), p = new byte[text.Length];
        (round == 0 ? t : round == 1 ? c : a)[round] ^= 0x40;
        Try($"{name} tampered {(round == 0 ? "tag" : round == 1 ? "ciphertext" : "aad")}", () => decrypt(c, t, p, a, text));
        Console.WriteLine($"{name} output cleared {p.All(x => x == 0)}");
    }
}

using (var gcm = new AesGcm(key, 16))
    Aead("AES-GCM", (ct, tag, pt, ad) => gcm.Encrypt(nonce, pt, ct, tag, ad), (ct, tag, pt, ad, _) => gcm.Decrypt(nonce, ct, tag, pt, ad));
using (var chacha = new ChaCha20Poly1305(key))
    Aead("ChaCha20-Poly1305", (ct, tag, pt, ad) => chacha.Encrypt(nonce, pt, ct, tag, ad), (ct, tag, pt, ad, _) => chacha.Decrypt(nonce, ct, tag, pt, ad));

using (var aes = Aes.Create())
{
    aes.Key = key;
    byte[] wrapped = aes.EncryptKeyWrapPadded(text[..20]);
    Console.WriteLine("wrapped " + Hex(wrapped) + " " + Encoding.ASCII.GetString(aes.DecryptKeyWrapPadded(wrapped)));
    wrapped[3] ^= 1;
    // The failure's type and text are the provider's (OpenSSL's, CNG's, CryptoKit's): only that it is a CryptographicException is common.
    try { aes.DecryptKeyWrapPadded(wrapped); Console.WriteLine("unwrap tampered: accepted"); }
    catch (CryptographicException) { Console.WriteLine("unwrap tampered: CryptographicException"); }
}
