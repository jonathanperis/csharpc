using System;
using System.Runtime.CompilerServices;

struct L8 { public string? S; }
struct L7 { public L8 Next; }
struct L6 { public L7 Next; }
struct L5 { public L6 Next; }
struct L4 { public L5 Next; }
struct L3 { public L4 Next; }
struct L2 { public L3 Next; }
struct L1 { public L2 Next; }

sealed class DeepBox
{
    public L1 Root;
}

class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string? ReadDeep(string tag)
    {
        var box = new DeepBox();
        box.Root.Next.Next.Next.Next.Next.Next.Next.S = tag;
        return box.Root.Next.Next.Next.Next.Next.Next.Next.S;
    }

    static void Main()
    {
        string result = "";
        for (int i = 0; i < 50; i++)
            result = ReadDeep("v" + i);
        Console.WriteLine(result);
    }
}
