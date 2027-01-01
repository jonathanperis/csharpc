#:property AllowUnsafeBlocks=true
using System;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

delegate void OutStr(out string s);
delegate void OutInt(out int x);

class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void PoisonStack()
    {
        Span<ulong> buf = stackalloc ulong[128];
        buf.Fill(0x4141414141414141UL);
        GC.KeepAlive(buf.Length);
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void RunOutStr(OutStr del)
    {
        del(out string s);
        Console.WriteLine($"OutStr={s}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void RunOutInt(OutInt del)
    {
        del(out int x);
        Console.WriteLine($"OutInt={x}");
    }

    static void Main()
    {
        var ps = Expression.Parameter(typeof(string).MakeByRefType(), "s");
        var ds = Expression.Lambda<OutStr>(
            Expression.Block(
                Expression.Call(typeof(Console).GetMethod(nameof(Console.WriteLine), [typeof(object)])!, ps),
                Expression.Assign(ps, Expression.Constant("ok"))),
            ps).Compile(preferInterpretation: true);

        var pi = Expression.Parameter(typeof(int).MakeByRefType(), "x");
        var di = Expression.Lambda<OutInt>(
            Expression.Block(
                Expression.Call(typeof(Console).GetMethod(nameof(Console.WriteLine), [typeof(object)])!, Expression.Convert(pi, typeof(object))),
                Expression.Assign(pi, Expression.Constant(7))),
            pi).Compile(preferInterpretation: true);

        PoisonStack();
        RunOutStr(ds);
        PoisonStack();
        RunOutInt(di);
    }
}
