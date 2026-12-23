// Monitor.Wait(TimeSpan), Monitor.Wait(int/TimeSpan, bool exitContext), Monitor.TryEnter(TimeSpan[, ref bool]),
// Monitor.Enter/TryEnter lockTaken checks, and Lock.TryEnter(int/TimeSpan) (#1124).
using System;
using System.Threading;

static class Program
{
    static void Check(string name, Action action)
    {
        try
        {
            action();
            Console.WriteLine($"{name}: OK");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{name}: {ex.GetType().Name}: {ex.Message.Replace("\r", "").Replace("\n", "\\n")}");
        }
    }

    static bool EvalExitContext(string label, bool value)
    {
        Console.WriteLine($"eval {label}");
        return value;
    }

    static void Main()
    {
        object gate = new();
        Lock lk = new();

        for (int i = 0; i < 2; i++)
            lock (gate) { }
        Check("lock(null)", () => { lock ((object)null!) { } });

        lock (gate)
        {
            Console.WriteLine($"Wait(0ms): {Monitor.Wait(gate, TimeSpan.Zero)}, entered={Monitor.IsEntered(gate)}");
            Console.WriteLine($"Wait(5ms): {Monitor.Wait(gate, TimeSpan.FromMilliseconds(5))}, entered={Monitor.IsEntered(gate)}");
            Console.WriteLine($"Wait(5ms,true): {Monitor.Wait(gate, TimeSpan.FromMilliseconds(5), EvalExitContext("ts", true))}, entered={Monitor.IsEntered(gate)}");
            Console.WriteLine($"Wait(5,false): {Monitor.Wait(gate, 5, EvalExitContext("int", false))}, entered={Monitor.IsEntered(gate)}");
        }

        // Pulsed Wait(TimeSpan): coordinate via state flag so the pulse cannot be missed.
        bool waiting = false;
        bool signaled = false;
        var pulseThread = new Thread(() =>
        {
            lock (gate)
            {
                while (!waiting) Monitor.Wait(gate, TimeSpan.FromSeconds(5));
                signaled = true;
                Monitor.Pulse(gate);
            }
        });
        pulseThread.Start();
        lock (gate)
        {
            waiting = true;
            Monitor.Pulse(gate);
            bool woken = true;
            while (!signaled) woken = Monitor.Wait(gate, TimeSpan.FromSeconds(5));
            Console.WriteLine($"Wait(5s) pulsed: woken={woken}, signaled={signaled}, entered={Monitor.IsEntered(gate)}");
        }
        pulseThread.Join();

        // TryEnter(TimeSpan[, ref bool]) uncontended and contended.
        Console.WriteLine($"TryEnter(0ms): {Monitor.TryEnter(gate, TimeSpan.Zero)}");
        Monitor.Exit(gate);

        bool taken = false;
        Monitor.TryEnter(gate, TimeSpan.FromMilliseconds(5), ref taken);
        Console.WriteLine($"TryEnter(5ms, ref): taken={taken}, entered={Monitor.IsEntered(gate)}");
        Monitor.Exit(gate);

        bool lockTakenFromOther = true;
        bool enterResult = true;
        bool lockTryFromOther = true;
        lock (gate)
        {
            var t = new Thread(() =>
            {
                enterResult = Monitor.TryEnter(gate, TimeSpan.FromMilliseconds(5));
                lockTakenFromOther = false;
                Monitor.TryEnter(gate, TimeSpan.FromMilliseconds(5), ref lockTakenFromOther);
            });
            t.Start();
            t.Join();
        }
        Console.WriteLine($"contended Monitor.TryEnter: direct={enterResult}, ref={lockTakenFromOther}");

        Console.WriteLine($"Lock.TryEnter(0ms): {lk.TryEnter(TimeSpan.Zero)}");
        lk.Exit();
        using (lk.EnterScope())
        {
            var t = new Thread(() => lockTryFromOther = lk.TryEnter(TimeSpan.FromMilliseconds(5)));
            t.Start();
            t.Join();
        }
        Console.WriteLine($"contended Lock.TryEnter(5ms): {lockTryFromOther}");

        // Exact .NET 11 validation order and exception messages.
        Check("Wait(null,-2)", () => Monitor.Wait(null!, -2));
        Check("Wait(null,ts-2)", () => Monitor.Wait(null!, TimeSpan.FromMilliseconds(-2)));
        Check("Wait(null,tsMax+1)", () => Monitor.Wait(null!, TimeSpan.FromMilliseconds((double)int.MaxValue + 1)));
        Check("Wait(o,-2)", () => Monitor.Wait(gate, -2));
        Check("Wait(o,ts-2)", () => Monitor.Wait(gate, TimeSpan.FromMilliseconds(-2)));
        Check("Wait(o,ts-2,true)", () => Monitor.Wait(gate, TimeSpan.FromMilliseconds(-2), true));
        Check("Wait(o,-2,true)", () => Monitor.Wait(gate, -2, true));
        Check("TryEnter(null,-2)", () => Monitor.TryEnter(null!, -2));
        Check("TryEnter(null,ts-2)", () => Monitor.TryEnter(null!, TimeSpan.FromMilliseconds(-2)));
        Check("TryEnter(o,-2)", () => Monitor.TryEnter(gate, -2));
        Check("TryEnter(o,ts-2)", () => Monitor.TryEnter(gate, TimeSpan.FromMilliseconds(-2)));
        Check("TryEnter(o,tsMax+1)", () => Monitor.TryEnter(gate, TimeSpan.FromMilliseconds((double)int.MaxValue + 1)));
        Check("TryEnter(o,-2,ref true)", () => { bool t = true; Monitor.TryEnter(gate, -2, ref t); });
        Check("TryEnter(o,ts-2,ref true)", () => { bool t = true; Monitor.TryEnter(gate, TimeSpan.FromMilliseconds(-2), ref t); });
        Check("Enter(null,ref true)", () => { bool t = true; Monitor.Enter(null!, ref t); });
        Check("Lock.TryEnter(-2)", () => lk.TryEnter(-2));
        Check("Lock.TryEnter(ts-2)", () => lk.TryEnter(TimeSpan.FromMilliseconds(-2)));
        Check("Lock.TryEnter(tsMax+1)", () => lk.TryEnter(TimeSpan.FromMilliseconds((double)int.MaxValue + 1)));
        Check("nullLock.TryEnter(-2)", () => ((Lock)null!).TryEnter(-2));
        Check("nullLock.TryEnter(ts-2)", () => ((Lock)null!).TryEnter(TimeSpan.FromMilliseconds(-2)));
    }
}
