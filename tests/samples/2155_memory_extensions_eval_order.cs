using System;

class Program
{
    static string Log = "";
    static int[] GetArr() { Log += "A"; return [10, 20, 30, 40]; }
    static string GetStr() { Log += "A"; return "abcd"; }
    static int GetStart() { Log += "S"; return 1; }
    static int GetLen() { Log += "L"; return 2; }

    static void Main()
    {
        Log = "";
        var s1 = MemoryExtensions.AsSpan(GetArr(), GetStart(), GetLen());
        Console.WriteLine($"{Log}:{s1[0]},{s1[1]}");

        Log = "";
        var m1 = MemoryExtensions.AsMemory(GetArr(), GetStart(), GetLen());
        Console.WriteLine($"{Log}:{m1.Span[0]},{m1.Span[1]}");

        Log = "";
        var s2 = MemoryExtensions.AsSpan(GetArr(), GetStart());
        Console.WriteLine($"{Log}:{s2[0]},{s2.Length}");

        Log = "";
        var s3 = MemoryExtensions.AsSpan(GetStr(), GetStart(), GetLen());
        Console.WriteLine($"{Log}:{s3[0]}{s3[1]}");

        Log = "";
        var m2 = MemoryExtensions.AsMemory(GetStr(), GetStart(), GetLen());
        Console.WriteLine($"{Log}:{m2.Span[0]}{m2.Span[1]}");
    }
}
