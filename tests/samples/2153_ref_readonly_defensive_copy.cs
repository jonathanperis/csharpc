using System;

struct Counter
{
    public int Value;
    public int Inc() => ++Value;
}

class Holder
{
    public Counter C = new() { Value = 10 };
    public ref readonly Counter GetRO() => ref C;
    public ref readonly Counter PropRO => ref C;
    public ref Counter GetRW() => ref C;
}

class Program
{
    static void Main()
    {
        var arr = new[] { new Counter { Value = 5 } };
        ReadOnlySpan<Counter> ro = arr;
        int a = ro[0].Inc();
        Console.WriteLine($"ROSPAN_RET:{a} ROSPAN_MUT:{arr[0].Value}");

        var h = new Holder();
        int b = h.GetRO().Inc();
        Console.WriteLine($"ROREF_RET:{b} ROREF_MUT:{h.C.Value}");

        int c = h.PropRO.Inc();
        Console.WriteLine($"ROPROP_RET:{c} ROPROP_MUT:{h.C.Value}");

        int d = h.GetRW().Inc();
        Console.WriteLine($"RWREF_RET:{d} RWREF_MUT:{h.C.Value}");
    }
}
