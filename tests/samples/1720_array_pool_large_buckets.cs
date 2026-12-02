// ArrayPool<T>.Shared keeps arrays above 1 Mi elements too, as .NET's does (one per bucket per thread): the next Rent
// of the bucket on the same thread gets the array returned last, with what its user left in it unless it was returned
// with clearArray (AES-CBC decryption of 1 MiB rents 1 MiB + 16 bytes, #449; sample 1722).
using System;
using System.Buffers;

static class Program
{
    static void Main()
    {
        var pool = ArrayPool<byte>.Shared;
        byte[] a = pool.Rent((1 << 20) + 16);
        Console.WriteLine(a.Length);
        a[0] = 42; a[(1 << 20) + 15] = 7;
        pool.Return(a);
        byte[] b = pool.Rent((1 << 21) - 1);
        Console.WriteLine($"{ReferenceEquals(a, b)} {b.Length} {b[0]} {b[(1 << 20) + 15]}");
        pool.Return(b, clearArray: true);
        byte[] c = pool.Rent(1 << 21);
        Console.WriteLine($"{ReferenceEquals(a, c)} {c[0]} {c[(1 << 20) + 15]}");
        byte[] d = pool.Rent(1 << 21);
        Console.WriteLine($"{ReferenceEquals(c, d)} {d.Length}");
        pool.Return(c);
        pool.Return(d);

        int[] big = ArrayPool<int>.Shared.Rent((1 << 22) + 1);
        ArrayPool<int>.Shared.Return(big);
        Console.WriteLine($"{big.Length} {ReferenceEquals(big, ArrayPool<int>.Shared.Rent(1 << 23))}");
    }
}
