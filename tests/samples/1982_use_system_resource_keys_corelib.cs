#:property UseSystemResourceKeys=true
// UseSystemResourceKeys=true emits exact resource keys across CoreLib constructors, reflection, runtime exceptions, throw helpers, AggregateException, Dictionary, and TypeInitializationException.
using System;
using System.Collections.Generic;

static void Show(string label, Action action)
{
    try { action(); }
    catch (Exception e) { Console.WriteLine($"{label}: {e.GetType().Name}: {e.Message.Replace("\r\n", "\\n").Replace("\n", "\\n")}"); }
}

Console.WriteLine($"nre={new NullReferenceException().Message}");
Console.WriteLine($"exc={new Exception().Message}");
Console.WriteLine($"arg={new ArgumentException(null, "p").Message}");
Console.WriteLine($"aor={new ArgumentOutOfRangeException("p", 5, null).Message.Replace("\r\n", "\\n").Replace("\n", "\\n")}");
Console.WriteLine($"ode={new ObjectDisposedException("obj").Message.Replace("\r\n", "\\n").Replace("\n", "\\n")}");
Console.WriteLine($"agg={new AggregateException(new NullReferenceException()).Message}");
Show("iface-map", () => typeof(int[]).GetInterfaceMap(typeof(IEnumerable<int>)));
Show("null-or-empty", () => { string s = ""; ArgumentException.ThrowIfNullOrEmpty(s); });
Show("null-or-ws", () => { string s = " "; ArgumentException.ThrowIfNullOrWhiteSpace(s); });
Show("neg", () => { int x = -1; ArgumentOutOfRangeException.ThrowIfNegative(x); });
Show("zero", () => { int x = 0; ArgumentOutOfRangeException.ThrowIfZero(x); });
Show("neg-zero", () => { int x = 0; ArgumentOutOfRangeException.ThrowIfNegativeOrZero(x); });
Show("less", () => { int x = 1; ArgumentOutOfRangeException.ThrowIfLessThan(x, 2); });
Show("dict-missing", () => { var d = new Dictionary<int, int>(); _ = d[99]; });
Show("dict-dup", () => { var d = new Dictionary<int, int> { [1] = 2 }; d.Add(1, 3); });
Show("type-init", () => _ = BadCctor.Value);

class BadCctor
{
    public static int Value = Fail();
    static int Fail() => throw new InvalidOperationException();
}
