#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;

[AttributeUsage(AttributeTargets.All, Inherited = true)]
sealed class MarkerAttribute : Attribute { }

class BaseRefl
{
    public int BaseField = 1;
    public int BaseProp { get; set; }
    public virtual void M([Marker] int x) { }
    public static int Widen(int x) => x + 1;
}

class DerivedRefl : BaseRefl
{
    public override void M(int x) { }
}

class WriteOnlyIndexer
{
    public int? this[int index] { set { _ = index; _ = value; } }
}

sealed class CountingScheduler : TaskScheduler
{
    public int Queued;
    public int Inlined;
    protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
    protected override void QueueTask(Task task)
    {
        Interlocked.Increment(ref Queued);
        TryExecuteTask(task);
    }
    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued)
    {
        Interlocked.Increment(ref Inlined);
        return TryExecuteTask(task);
    }
}

sealed class RejectingScheduler : TaskScheduler
{
    private readonly int _failOn;
    public int Queued;
    public int Running;
    public RejectingScheduler(int failOn) => _failOn = failOn;
    protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
    protected override void QueueTask(Task task)
    {
        if (Interlocked.Increment(ref Queued) == _failOn)
            throw new InvalidOperationException("reject");
        Interlocked.Increment(ref Running);
        try { TryExecuteTask(task); }
        finally { Interlocked.Decrement(ref Running); }
    }
    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
}

sealed class DynPart : Partitioner<int>
{
    private readonly int[] _items;
    public DynPart(int[] items) => _items = items;
    public override bool SupportsDynamicPartitions => true;
    public override IList<IEnumerator<int>> GetPartitions(int partitionCount) => new[] { ((IEnumerable<int>)_items).GetEnumerator() };
    public override IEnumerable<int> GetDynamicPartitions() => _items;
}

sealed class SyncAR : IAsyncResult
{
    public object? AsyncState => null;
    public WaitHandle AsyncWaitHandle { get; } = new ManualResetEvent(true);
    public bool CompletedSynchronously => true;
    public bool IsCompleted => true;
}

sealed class TestAlc : AssemblyLoadContext
{
    protected override Assembly? Load(AssemblyName assemblyName)
    {
        Console.WriteLine($"alc-load={assemblyName.Name}");
        return null;
    }
}

class Program
{
    static void Main()
    {
        // PeriodicTimer validation, disposed Period mutation, and cancellation token propagation.
        try { _ = new PeriodicTimer(TimeSpan.Zero, null!); }
        catch (ArgumentOutOfRangeException) { Console.WriteLine("pt-period-first=ok"); }
        try { _ = new PeriodicTimer(TimeSpan.FromSeconds(1), null!); }
        catch (ArgumentNullException e) { Console.WriteLine($"pt-null-tp={e.ParamName}"); }

        var pt = new PeriodicTimer(TimeSpan.FromSeconds(1));
        using (var cts = new CancellationTokenSource())
        {
            var vt = pt.WaitForNextTickAsync(cts.Token);
            cts.Cancel();
            try { vt.AsTask().GetAwaiter().GetResult(); }
            catch (OperationCanceledException e) { Console.WriteLine($"pt-cancel={e.GetType().Name} tok={e.CancellationToken == cts.Token}"); }
        }
        pt.Dispose();
        try { pt.Period = TimeSpan.FromSeconds(5); }
        catch (ObjectDisposedException) { Console.WriteLine($"pt-disposed-period={pt.Period}"); }
        try { pt.Period = TimeSpan.Zero; }
        catch (ArgumentOutOfRangeException) { Console.WriteLine("pt-disposed-zero=ok"); }

        // Parallel bounds, scheduler honoring, OCE token matching, and non-orderable Partitioner Break().
        int psum = 0;
        Parallel.For(0, 4, new ParallelOptions { MaxDegreeOfParallelism = int.MaxValue }, i => Interlocked.Add(ref psum, i));
        Console.WriteLine($"pfor-maxdeg={psum}");

        int lcount = 0;
        Parallel.For(long.MinValue, long.MinValue + 3, new ParallelOptions { MaxDegreeOfParallelism = 1 }, _ => lcount++);
        Console.WriteLine($"pfor-minlong={lcount}");

        var psched = new CountingScheduler();
        Parallel.For(0, 4, new ParallelOptions { MaxDegreeOfParallelism = 2, TaskScheduler = psched }, _ => { });
        Console.WriteLine($"pfor-sched={psched.Queued > 0}");

        using (var c1 = new CancellationTokenSource())
        using (var c2 = new CancellationTokenSource())
        {
            try
            {
                Parallel.For(0, 3, new ParallelOptions { MaxDegreeOfParallelism = 1, CancellationToken = c1.Token }, _ =>
                {
                    c1.Cancel();
                    throw new OperationCanceledException(c2.Token);
                });
            }
            catch (AggregateException) { Console.WriteLine("pfor-mismatch=agg"); }
        }
        using (var c1 = new CancellationTokenSource())
        {
            try
            {
                Parallel.For(0, 3, new ParallelOptions { MaxDegreeOfParallelism = 1, CancellationToken = c1.Token }, _ =>
                {
                    c1.Cancel();
                    throw new OperationCanceledException(c1.Token);
                });
            }
            catch (OperationCanceledException e) { Console.WriteLine($"pfor-match=oce tok={e.CancellationToken == c1.Token}"); }
        }

        var partRes = Parallel.ForEach(new DynPart(new[] { 1, 2, 3, 4, 5 }), new ParallelOptions { MaxDegreeOfParallelism = 1 }, (x, st) =>
        {
            Console.Write($"{x},");
            if (x == 3) st.Break();
        });
        Console.WriteLine($"|done={partRes.IsCompleted}|low={partRes.LowestBreakIteration}");

        // Task.Factory.StartNew OCE token match vs mismatch, RunSynchronously scheduler, WaitAsync, Unwrap, FromAsync.
        using (var c1 = new CancellationTokenSource())
        using (var c2 = new CancellationTokenSource())
        {
            var tMis = Task.Factory.StartNew((Action)(() =>
            {
                c1.Cancel();
                throw new OperationCanceledException(c2.Token);
            }), c1.Token, TaskCreationOptions.None, TaskScheduler.Default);
            try { tMis.Wait(); }
            catch (AggregateException ae) { Console.WriteLine($"startnew-mis={tMis.Status}:{ae.InnerException?.GetType().Name}"); }
        }
        using (var c1 = new CancellationTokenSource())
        {
            var tMat = Task.Factory.StartNew((Action)(() =>
            {
                c1.Cancel();
                throw new OperationCanceledException(c1.Token);
            }), c1.Token, TaskCreationOptions.None, TaskScheduler.Default);
            try { tMat.Wait(); }
            catch (AggregateException ae) { Console.WriteLine($"startnew-mat={tMat.Status}:{ae.InnerException?.GetType().Name}"); }
        }

        var rsSched = new CountingScheduler();
        var cold = new Task(() => Console.WriteLine("cold-run=ok"));
        cold.RunSynchronously(rsSched);
        Console.WriteLine($"cold-sched={rsSched.Inlined > 0 || rsSched.Queued > 0}");

        var multi = new TaskCompletionSource();
        multi.SetException(new Exception[] { new InvalidOperationException("a"), new ArgumentException("b") });
        try { multi.Task.WaitAsync(TimeSpan.FromSeconds(5)).Wait(); }
        catch (AggregateException ae) { Console.WriteLine($"waitasync-multi={ae.InnerExceptions.Count}"); }

        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            try { new TaskCompletionSource().Task.WaitAsync(cts.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException e) { Console.WriteLine($"waitasync-cancel={e.CancellationToken == cts.Token}"); }

            var fromAr = Task.Factory.FromAsync((_, _) => new SyncAR(), _ => { throw new OperationCanceledException(cts.Token); }, null);
            try { fromAr.GetAwaiter().GetResult(); }
            catch (OperationCanceledException e) { Console.WriteLine($"fromasync-cancel={fromAr.Status}:{e.CancellationToken == cts.Token}"); }
        }

        var unwrapped = Task.FromResult(multi.Task).Unwrap();
        try { unwrapped.Wait(); }
        catch (AggregateException ae) { Console.WriteLine($"unwrap-multi={ae.InnerExceptions.Count}"); }

        // CancellationToken.Register captures flow unless suppressed; UnsafeRegister does not.
        var al = new AsyncLocal<string?>();
        al.Value = "reg";
        using (var cts = new CancellationTokenSource())
        {
            cts.Token.Register(() => Console.WriteLine($"ct-reg={al.Value}"));
            cts.Token.UnsafeRegister(_ => Console.WriteLine($"ct-unsafe={al.Value}"), null);
            using (ExecutionContext.SuppressFlow())
                cts.Token.Register(() => Console.WriteLine($"ct-supp={al.Value}"));
            al.Value = "cancel";
            cts.Cancel();
            Console.WriteLine($"ct-after={al.Value}");
        }

        // Reflection: Activator(int?), ReflectedType, BindToMethod widening, ALC, NullabilityInfoContext, ParameterInfo.IsDefined.
        var act = Activator.CreateInstance(typeof(int?));
        var uninit = RuntimeHelpers.GetUninitializedObject(typeof(int?));
        Console.WriteLine($"nullable-act={(act == null ? "null" : act)} uninit={uninit}");

        Reflect(typeof(BaseRefl), typeof(DerivedRefl));

        var widenMethod = typeof(BaseRefl).GetMethod("Widen")!;
        object[] args = new object[] { (byte)41 };
        var bound = Type.DefaultBinder.BindToMethod(BindingFlags.Public | BindingFlags.Static, new MethodBase[] { widenMethod }, ref args, null, null, null, out _);
        Console.WriteLine($"widen={bound.Invoke(null, args)} argType={args[0].GetType().Name}");

        var alc = new TestAlc();
        alc.Resolving += (_, n) => { Console.WriteLine($"alc-resolving={n.Name}"); return null; };
        try { alc.LoadFromAssemblyName(new AssemblyName("Missing_2025_Asm")); }
        catch (System.IO.FileNotFoundException) { Console.WriteLine("alc-fnf=ok"); }

        var idxProp = typeof(WriteOnlyIndexer).GetProperty("Item")!;
        var ninfo = new NullabilityInfoContext().Create(idxProp);
        Console.WriteLine($"indexer-write-nullability={ninfo.Type.Name}:{ninfo.WriteState}");

        var derivedParam = typeof(DerivedRefl).GetMethod("M")!.GetParameters()[0];
        Console.WriteLine($"param-isdef-false={Attribute.IsDefined(derivedParam, typeof(MarkerAttribute), false)}");

        // Custom scheduler rejecting QueueTask must wait for started workers and surface AggregateException(TaskSchedulerException).
        var rejFor = new RejectingScheduler(2);
        try
        {
            Parallel.For(0, 4, new ParallelOptions { MaxDegreeOfParallelism = 3, TaskScheduler = rejFor }, _ => { });
            Console.WriteLine("pfor-reject=none");
        }
        catch (AggregateException ae) { Console.WriteLine($"pfor-reject={ae.InnerException?.GetType().Name} active={Volatile.Read(ref rejFor.Running)}"); }

        var rejForEach = new RejectingScheduler(2);
        try
        {
            Parallel.ForEach(new[] { 1, 2, 3, 4 }, new ParallelOptions { MaxDegreeOfParallelism = 3, TaskScheduler = rejForEach }, _ => { });
            Console.WriteLine("pforeach-reject=none");
        }
        catch (AggregateException ae) { Console.WriteLine($"pforeach-reject={ae.InnerException?.GetType().Name} active={Volatile.Read(ref rejForEach.Running)}"); }

        var rejAsync = new RejectingScheduler(1);
        try
        {
            Parallel.ForEachAsync(new[] { 1, 2, 3, 4 }, new ParallelOptions { MaxDegreeOfParallelism = 3, TaskScheduler = rejAsync }, (_, _) => ValueTask.CompletedTask).Wait();
            Console.WriteLine("pforeachasync-reject=none");
        }
        catch (AggregateException ae) { Console.WriteLine($"pforeachasync-reject={ae.InnerException?.GetType().Name} active={Volatile.Read(ref rejAsync.Running)}"); }
    }

    static void Reflect(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] Type b,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] Type d)
    {
        var bf = b.GetField("BaseField")!;
        var df = d.GetField("BaseField")!;
        Console.WriteLine($"field-refl={df.DeclaringType?.Name}/{df.ReflectedType?.Name}/eq={bf == df}");
        var bp = b.GetProperty("BaseProp")!;
        var dp = d.GetProperty("BaseProp")!;
        Console.WriteLine($"prop-refl={dp.DeclaringType?.Name}/{dp.ReflectedType?.Name}/eq={bp == dp}/get={dp.GetGetMethod()?.ReflectedType?.Name}");
        var bm = b.GetMethod("ToString")!;
        var dm = d.GetMethod("ToString")!;
        Console.WriteLine($"meth-refl={dm.DeclaringType?.Name}/{dm.ReflectedType?.Name}/eq={bm == dm}");
    }
}
