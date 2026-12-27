using System;

static class Program
{
    static void Main()
    {
        Console.WriteLine($"bw={Console.BufferWidth > 0}");
        Console.WriteLine($"wh={Console.WindowHeight > 0}");
        try
        {
            _ = Console.CursorVisible;
            Console.WriteLine("curGet=ok");
        }
        catch (PlatformNotSupportedException)
        {
            Console.WriteLine("curGet=pnse");
        }
        Console.CursorVisible = false;
        Console.CursorVisible = true;
        Console.WriteLine("curSet=ok");
    }
}
