using System;
using System.Threading;

class Emitter
{
    public event Action? Ev;
    public int Count() => Ev?.GetInvocationList().Length ?? 0;

    public static event Action? StaticEv;
    public static int StaticCount() => StaticEv?.GetInvocationList().Length ?? 0;
}

class Program
{
    static void Main()
    {
        var em = new Emitter();
        Action seed = () => { };
        em.Ev += seed;
        Emitter.StaticEv += seed;

        const int threads = 8;
        const int iters = 20000;
        using var start = new Barrier(threads);
        var workers = new Thread[threads];
        for (int t = 0; t < threads; t++)
        {
            workers[t] = new Thread(() =>
            {
                Action h = () => { };
                start.SignalAndWait();
                for (int i = 0; i < iters; i++)
                {
                    em.Ev += h;
                    em.Ev -= h;
                    Emitter.StaticEv += h;
                    Emitter.StaticEv -= h;
                }
            });
            workers[t].Start();
        }
        foreach (var w in workers) w.Join();

        Console.WriteLine($"EV_LEFT:{em.Count()} STATIC_LEFT:{Emitter.StaticCount()}");
    }
}
