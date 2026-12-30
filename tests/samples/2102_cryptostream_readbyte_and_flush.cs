using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

using var aes = Aes.Create();
aes.Key = new byte[32] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32 };
aes.IV = new byte[16] { 10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120, 130, 140, 150, 160 };

byte[] plaintext = Encoding.UTF8.GetBytes("csharpc-wave7c-cryptostream-zeroization-test-payload!");
using var cipherStream = new MemoryStream();
using (var enc = new CryptoStream(cipherStream, aes.CreateEncryptor(), CryptoStreamMode.Write, leaveOpen: true))
{
    enc.Write(plaintext, 0, plaintext.Length);
    enc.FlushFinalBlock();
}
cipherStream.Position = 0;

using var dec = new CryptoStream(cipherStream, aes.CreateDecryptor(), CryptoStreamMode.Read);
using var outBytes = new MemoryStream();
int b;
while ((b = dec.ReadByte()) != -1) outBytes.WriteByte((byte)b);
Console.WriteLine($"roundtrip_match={Encoding.UTF8.GetString(outBytes.ToArray()) == Encoding.UTF8.GetString(plaintext)} len={outBytes.Length}");

// Verify FlushFinalBlock exception path still leaves the stream clean and finalized.
try
{
    using var bad = new CryptoStream(new ThrowingStream(), aes.CreateEncryptor(), CryptoStreamMode.Write);
    bad.Write(new byte[8], 0, 8);
    bad.FlushFinalBlock();
}
catch (IOException e)
{
    Console.WriteLine($"caught_flush={e.Message}");
}

// Verify .NET 11 EncryptCfb null behavior stays intact.
byte[]? nullBuf = null;
var emptyOut = aes.EncryptCfb(nullBuf!, aes.IV);
Console.WriteLine($"encryptcfb_null_pt_len={emptyOut.Length}");
try
{
    aes.EncryptCfb(new byte[16], nullBuf!);
}
catch (Exception e)
{
    Console.WriteLine($"encryptcfb_null_iv={e.GetType().Name}");
}

sealed class ThrowingStream : Stream
{
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => throw new IOException("flush-boom");
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new IOException("write-boom");
}
