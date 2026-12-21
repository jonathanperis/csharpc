using System;
using System.Runtime.CompilerServices;

class Phoenix1
{
    public static int FinCount;
    ~Phoenix1()
    {
        FinCount++;
        if (FinCount < 3) GC.ReRegisterForFinalize(this);
    }
}

class Phoenix2
{
    public static Phoenix2? Instance;
    public static int FinCount;
    ~Phoenix2()
    {
        FinCount++;
        Instance = this;
    }
}

class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Make1() { _ = new Phoenix1(); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Make2() { _ = new Phoenix2(); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ReRegisterAndRelease()
    {
        var z = Phoenix2.Instance;
        if (z != null)
        {
            GC.ReRegisterForFinalize(z);
            Phoenix2.Instance = null;
        }
    }

    static void Main()
    {
        Make1();
        for (int i = 0; i < 30 && Phoenix1.FinCount < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Console.WriteLine("phoenix=" + Phoenix1.FinCount);

        Make2();
        for (int i = 0; i < 20 && Phoenix2.FinCount < 1; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Console.WriteLine("fin1=" + Phoenix2.FinCount);
        ReRegisterAndRelease();
        for (int i = 0; i < 20 && Phoenix2.FinCount < 2; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Console.WriteLine("fin2=" + Phoenix2.FinCount);
    }
}
