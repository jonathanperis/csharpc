// Regression and differential test for #892:
// - RuntimeLto preserving nocapture (param 0) and nounwind on csrt_gc_write / csrt_gc_cards_dirty
//   (never marking param 1 value of csrt_gc_write nocapture);
// - HeapToStack promotion of single-thread and multi-thread non-escaping ref-field objects
//   under --gc-nursery -O2 + NurseryBarrierElision on promoted allocas;
// - Escaping ref-field objects (including param 1 of csrt_gc_write, self-references, and
//   non-inlined callees executing write barriers) staying heap-allocated across minor/major GC.
using System;
using System.Runtime.CompilerServices;
using System.Threading;

static class Program
{
    private struct RefPair
    {
        public string? A;
        public object? B;
    }

    private sealed class Box
    {
        public int Id;
        public string? Text;
    }

    private sealed class NodeRef
    {
        public int Value;
        public string? Tag;
        public NodeRef? Next;
        public RefPair Pair;
    }

    private static NodeRef? s_oldRoot;
    private static NodeRef? s_selfRoot;
    private static RefPair s_staticPair;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadNode(NodeRef n) =>
        n.Value + (n.Tag?.Length ?? 0) + (n.Next?.Value ?? 0) + (n.Pair.A?.Length ?? 0) + (n.Pair.B is Box b ? b.Id : 0);

    // Non-inlined callee executing csrt_gc_write on param 0: LLVM infers nocapture on `n` once
    // csrt_gc_write param 0 is nocapture, so HeapToStack.CalleeAvoidsBarriers must keep `n` on the heap.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MutateNode(NodeRef n, string tag, NodeRef next, RefPair pair)
    {
        n.Tag = tag;
        n.Next = next;
        n.Pair = pair;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int MaybeThrow(int x, bool fail)
    {
        if (fail) throw new InvalidOperationException("err-" + x);
        return x * 2;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SingleThreadLocalRefObjects(int rounds, NodeRef anchor)
    {
        long sum = 0;
        for (int i = 0; i < rounds; i++)
        {
            // Fresh object zero-initialization must hold on reused stack slots across iterations.
            var n = new NodeRef();
            if (n.Value != 0 || n.Tag is not null || n.Next is not null || n.Pair.A is not null || n.Pair.B is not null)
                return -1;

            n.Value = i + 1;
            n.Tag = "t" + (i % 13);
            n.Next = anchor;
            n.Pair = new RefPair
            {
                A = "p" + (i % 7),
                B = new Box { Id = i % 11, Text = "b" + (i % 5) }
            };

            if ((i & 127) == 0)
            {
                // Keep heap objects referenced only through the stack-promoted NodeRef across GC.
                GC.Collect();
            }

            sum += ReadNode(n);
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long TryCatchLocalRefObject(int x, NodeRef anchor)
    {
        long acc = 0;
        for (int step = 0; step < 2; step++)
        {
            try
            {
                var n = new NodeRef
                {
                    Value = x + step,
                    Tag = "try-" + step,
                    Next = anchor,
                    Pair = new RefPair { A = "aa" + step, B = new Box { Id = step + 9 } }
                };
                acc += ReadNode(n);
                acc += MaybeThrow(n.Value, step == 1);
            }
            catch (InvalidOperationException ex)
            {
                acc += ex.Message.Length;
            }
        }
        return acc;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long NonInlinedBarrierCalleeCase(NodeRef anchor)
    {
        long sum = 0;
        for (int i = 0; i < 8; i++)
        {
            var n = new NodeRef { Value = 100 + i };
            MutateNode(n, "mut-" + i, anchor, new RefPair { A = "mp-" + i, B = new Box { Id = i + 3 } });
            if ((i & 3) == 0) GC.Collect();
            sum += ReadNode(n);
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SetupEscapingObjects(int seed)
    {
        var oldHolder = new NodeRef { Value = seed };
        var self = new NodeRef { Value = seed + 50, Tag = "self-" + seed };
        self.Next = self;
        s_oldRoot = oldHolder;
        s_selfRoot = self;

        // Promote holders to old generation so subsequent stores exercise old->young barriers.
        GC.Collect();

        var child = new NodeRef
        {
            Value = seed + 1,
            Tag = "child-" + seed,
            Pair = new RefPair { A = "cp-" + seed, B = new Box { Id = seed + 2, Text = "bx" } }
        };
        // `child` is param 1 (`value`) of csrt_gc_write: must NEVER be stack-promoted.
        oldHolder.Next = child;
        oldHolder.Tag = "old-" + seed;
        oldHolder.Pair = new RefPair { A = "op-" + seed, B = new Box { Id = seed + 4 } };

        s_staticPair = new RefPair { A = "sp-" + seed, B = new Box { Id = seed + 8 } };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ExerciseOldToYoungBarriersAndElision()
    {
        var slots = new NodeRef?[16];
        var fresh = new NodeRef { Value = 11, Tag = "fresh-1" };
        slots[0] = fresh;
        // Allocate churn so `slots` promotes to old gen.
        for (int i = 0; i < 1200; i++) _ = new NodeRef { Value = i, Tag = "churn-" + (i & 7) };
        GC.Collect();

        // Store young objects into old slots via csrt_gc_write, Interlocked.Exchange, and Span.CopyTo.
        var young = new NodeRef { Value = 22, Tag = "young-22", Pair = new RefPair { A = "ya", B = new Box { Id = 33 } } };
        slots[1] = young;

        var exchanged = new NodeRef { Value = 44, Tag = "exch-44" };
        var prev = Interlocked.Exchange(ref slots[0], exchanged);

        var src = new NodeRef?[4];
        for (int i = 0; i < src.Length; i++)
            src[i] = new NodeRef { Value = 50 + i, Tag = "copy-" + i };
        src.AsSpan().CopyTo(slots.AsSpan(4, 4));
        src = null;

        // Minor-GC allocation churn while old slots hold the only references to young objects.
        for (int i = 0; i < 4000; i++)
        {
            var tmp = new NodeRef { Value = i, Tag = "m" + (i & 15) };
            if (tmp.Value < 0) slots[15] = tmp;
        }

        long total = prev?.Value ?? 0;
        for (int i = 0; i < 8; i++)
            if (slots[i] is { } item) total += ReadNode(item);
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long WorkerLoop(int tid, int count, NodeRef anchor)
    {
        long sum = 0;
        var localOld = new NodeRef { Value = tid + 1 };
        for (int i = 0; i < count; i++)
        {
            // Non-escaping ref-field allocation (stack-promoted under --gc-nursery -O2).
            var n = new NodeRef
            {
                Value = i + tid,
                Tag = "w" + (i & 7),
                Next = anchor
            };
            sum += n.Value + n.Tag.Length + n.Next!.Value;

            if ((i & 2047) == 0)
            {
                localOld.Next = new NodeRef { Value = (i & 255) + tid, Tag = "keep" };
                sum += localOld.Next.Value;
            }
        }
        return sum + (localOld.Next?.Value ?? 0);
    }

    static void Main()
    {
        var anchor = new NodeRef { Value = 7, Tag = "anchor" };

        long single = SingleThreadLocalRefObjects(1000, anchor);
        long tryRes = TryCatchLocalRefObject(10, anchor);
        long mutRes = NonInlinedBarrierCalleeCase(anchor);

        SetupEscapingObjects(30);
        // Overwrite stack slots with churn before reading back static roots.
        for (int i = 0; i < 3000; i++) _ = new NodeRef { Value = i, Tag = "g" + (i & 3) };
        GC.Collect();

        long escSum = ReadNode(s_oldRoot!) + ReadNode(s_oldRoot!.Next!) + ReadNode(s_selfRoot!)
            + (ReferenceEquals(s_selfRoot, s_selfRoot!.Next) ? 1000 : 0)
            + (s_staticPair.A?.Length ?? 0) + (((Box)s_staticPair.B!).Id);

        long barrierSum = ExerciseOldToYoungBarriersAndElision();

        const int Workers = 4;
        const int CountPerWorker = 20_000;
        var results = new long[Workers];
        if (!OperatingSystem.IsWasi())
        {
            var threads = new Thread[Workers];
            for (int t = 0; t < Workers; t++)
            {
                int id = t;
                threads[t] = new Thread(() => results[id] = WorkerLoop(id, CountPerWorker, anchor));
                threads[t].Start();
            }
            for (int t = 0; t < Workers; t++) threads[t].Join();
        }
        else
        {
            for (int t = 0; t < Workers; t++) results[t] = WorkerLoop(t, CountPerWorker, anchor);
        }

        long mtSum = 0;
        for (int t = 0; t < Workers; t++) mtSum += results[t];

        Console.WriteLine($"single={single}");
        Console.WriteLine($"try={tryRes}");
        Console.WriteLine($"mut={mutRes}");
        Console.WriteLine($"esc={escSum}");
        Console.WriteLine($"barriers={barrierSum}");
        Console.WriteLine($"mt={mtSum}");
    }
}
