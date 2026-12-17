using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

sealed class ManualSource : IValueTaskSource<int>
{
    private ManualResetValueTaskSourceCore<int> _core;
    public short Version => _core.Version;
    public void SetResult(int v) => _core.SetResult(v);
    public int GetResult(short token) => _core.GetResult(token);
    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => _core.OnCompleted(continuation, state, token, flags);
}

class Program
{
    static void Main()
    {
        // 1. Pending ValueTask<int>.AsTask() carries Task<int> runtime MT (TaskToAsyncResult.End<int>)
        var src = new ManualSource();
        var vt = new ValueTask<int>(src, src.Version);
        Task asTask = vt.AsTask();
        Console.WriteLine("isTaskInt=" + (asTask is Task<int>));
        var ar = TaskToAsyncResult.Begin(asTask, null, null);
        ThreadPool.QueueUserWorkItem(_ => src.SetResult(123));
        int result = TaskToAsyncResult.End<int>(ar);
        Console.WriteLine("vtResult=" + result);

        // 2. Dynamic rectangular Array.CreateInstance ranks 1..5 + GetValue/SetValue + Expression.ArrayAccess
        for (int rank = 1; rank <= 5; rank++)
        {
            Array arr = Array.CreateInstance(typeof(string), Enumerable.Repeat(1, rank).ToArray());
            if (rank == 2) arr.SetValue("v2", 0, 0);
            else if (rank == 3) arr.SetValue("v3", 0, 0, 0);
            else arr.SetValue("v" + rank, Enumerable.Repeat(0, rank).ToArray());

            bool isArr = typeof(Array).IsInstanceOfType(arr);
            bool baseArr = arr.GetType().BaseType == typeof(Array);
            object? direct = rank == 2 ? arr.GetValue(0, 0) : rank == 3 ? arr.GetValue(0, 0, 0) : arr.GetValue(Enumerable.Repeat(0, rank).ToArray());

            var ce = Expression.Constant(arr);
            var idxs = Enumerable.Repeat(Expression.Default(typeof(int)), rank);
            var fn = Expression.Lambda<Func<string>>(Expression.ArrayAccess(ce, idxs)).Compile(preferInterpretation: true);
            Console.WriteLine($"rank={rank} isArr={isArr} base={baseArr} direct={direct} expr={fn()}");
        }
    }
}
