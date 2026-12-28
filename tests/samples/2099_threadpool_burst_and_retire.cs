using System;
using System.Threading;
using System.Threading.Tasks;

static void RunBurst(string label, int count)
{
    var started = new CountdownEvent(count);
    var gate = new ManualResetEventSlim(false);
    var tasks = new Task<int>[count];
    for (int i = 0; i < count; i++)
    {
        int id = i;
        tasks[i] = Task.Run(() =>
        {
            started.Signal();
            gate.Wait();
            return id;
        });
    }
    started.Wait();

    var localDone = new CountdownEvent(count);
    int localSum = 0;
    for (int i = 0; i < count; i++)
    {
        int v = i + 1;
        ThreadPool.QueueUserWorkItem(state =>
        {
            Interlocked.Add(ref localSum, state);
            localDone.Signal();
        }, v, preferLocal: true);
    }

    gate.Set();
    Task.WaitAll(tasks);
    localDone.Wait();

    int taskSum = 0;
    foreach (var t in tasks)
        taskSum += t.Result;

    Console.WriteLine($"{label}:tasks={taskSum}:local={localSum}");
    started.Dispose();
    gate.Dispose();
    localDone.Dispose();
}

RunBurst("burst1", 16);
Thread.Sleep(250);
RunBurst("burst2", 16);
