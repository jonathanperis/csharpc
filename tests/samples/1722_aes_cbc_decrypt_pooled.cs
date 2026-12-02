// AES-CBC decryption of 1 MiB through the framework (#449): it rents 1 MiB + 16 bytes from ArrayPool<byte>.Shared, kept
// per thread above 1 Mi elements as in .NET. The plaintext, the padding errors and the zeroed buffer it leaves in the
// pool are .NET's.
using System;
using System.Buffers;
using System.Security.Cryptography;

static class Program
{
    static void Main()
    {
        var pool = ArrayPool<byte>.Shared;
        byte[] data = new byte[1 << 20];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)(i * 31 + (i >> 7));
        using var aes = Aes.Create();
        aes.Key = data[..32];
        byte[] iv = data[32..48];
        byte[] ct = aes.EncryptCbc(data, iv);
        long sum = 0;
        for (int round = 0; round < 3; round++)
        {
            byte[] pt = aes.DecryptCbc(ct, iv);
            sum += pt.Length;
            Console.WriteLine($"{ct.Length} {pt.Length} {pt.AsSpan().SequenceEqual(data)} {pt[7]} {pt[^1]}");
        }
        byte[] left = pool.Rent(ct.Length);
        int nonZero = 0;
        for (int i = 0; i < ct.Length; i++) if (left[i] != 0) nonZero++;
        Console.WriteLine($"{sum} {left.Length} {nonZero}");
        pool.Return(left);

        byte[] tampered = (byte[])ct.Clone();
        tampered[^17] ^= 0x5A;
        try { aes.DecryptCbc(tampered, iv); Console.WriteLine("no error"); }
        catch (CryptographicException e) { Console.WriteLine($"{e.GetType().Name}: {e.Message}"); }
        byte[] none = aes.DecryptCbc(tampered, iv, PaddingMode.None);
        Console.WriteLine($"{none.Length} {none[^1]}");
        try { aes.DecryptCbc(ct.AsSpan(0, ct.Length - 1), iv); Console.WriteLine("no error"); }
        catch (CryptographicException e) { Console.WriteLine($"{e.GetType().Name}: {e.Message}"); }
        byte[] zeros = aes.DecryptCbc(ct, iv, PaddingMode.Zeros);
        Console.WriteLine($"{zeros.Length} {zeros[^1]}");
    }
}
