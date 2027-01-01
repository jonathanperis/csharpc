// A ConditionalWeakTable reachable only from a finalizable object keeps its entries while its keys live:
// the table is resurrected with its finalizable owner, as in .NET (dependent handles are cleared only after
// finalization). A finalizer that calls GC.WaitForPendingFinalizers returns at once instead of waiting on
// itself.
using System;
using System.Runtime.CompilerServices;

class Key { public string Name = "key"; }
class Value { public string Text = "value"; }

class Holder
{
    public ConditionalWeakTable<Key, Value> Table = new ConditionalWeakTable<Key, Value>();
    public static Key LiveKey = new Key();
    public static bool SawEntry;
    public static string Seen = "";

    ~Holder()
    {
        SawEntry = Table.TryGetValue(LiveKey, out Value v);
        Seen = v?.Text ?? "<none>";
    }
}

class Waiter
{
    public static bool Done;

    ~Waiter()
    {
        Console.WriteLine("finalizer: before wait");
        GC.WaitForPendingFinalizers();
        Console.WriteLine("finalizer: after wait");
        Done = true;
    }
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void MakeHolder()
    {
        var h = new Holder();
        h.Table.Add(Holder.LiveKey, new Value());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void MakeWaiter() { new Waiter(); }

    static void Main()
    {
        MakeHolder();
        for (int i = 0; i < 3 && Holder.Seen.Length == 0; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Console.WriteLine($"holder finalized: {Holder.Seen.Length != 0}, saw entry: {Holder.SawEntry}, value: {Holder.Seen}");

        MakeWaiter();
        for (int i = 0; i < 3 && !Waiter.Done; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Console.WriteLine($"waiter done: {Waiter.Done}");
    }
}
