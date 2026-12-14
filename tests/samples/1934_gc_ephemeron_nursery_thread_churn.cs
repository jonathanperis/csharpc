using System;
using System.Runtime.CompilerServices;
using System.Threading;

// Exercises GC optimizations:
// 1) Null writes & old->young writes into old-gen reference arrays (card tracking + minor GC soundness)
// 2) Ephemeron chains mixed with many ordinary WeakReferences (intrusive ephemeron list)
// 3) Major GC partial-chunk reuse and thread churn with concurrent GC ThreadLog detach/recycle
static class Program
{
    sealed class Node
    {
        public int Id;
        public Node? Next;
        public Node(int id, Node? next) { Id = id; Next = next; }
    }

    sealed class Key
    {
        public int Tag;
        public Key(int tag) { Tag = tag; }
    }

    sealed class Val
    {
        public int Score;
        public Key? NextKey;
        public Val(int score, Key? nextKey) { Score = score; NextKey = nextKey; }
    }

    static int TestOldToYoungAndNullWrites()
    {
        // Allocate old-gen container array and force promotion via GC.Collect().
        const int Count = 2048;
        var oldArr = new Node?[Count];
        for (int i = 0; i < Count; i++)
            oldArr[i] = new Node(i, null);
        GC.Collect();

        // Write null into odd slots (short-circuit path) and fresh young objects into even slots.
        for (int round = 0; round < 4; round++)
        {
            for (int i = 0; i < Count; i++)
            {
                if ((i & 1) == 1)
                    oldArr[i] = null;
                else
                    oldArr[i] = new Node(i + round * 1000, new Node(i * 3, null));
            }
            // Allocate young garbage to trigger minor collections under --gc-nursery.
            int sink = 0;
            for (int g = 0; g < 8000; g++)
            {
                var tmp = new Node(g, null);
                sink += tmp.Id & 1;
            }
            if (sink < 0) return -1;
        }

        int sum = 0;
        for (int i = 0; i < Count; i++)
        {
            if ((i & 1) == 1)
            {
                if (oldArr[i] != null) return -2;
            }
            else
            {
                var n = oldArr[i];
                if (n == null || n.Next == null) return -3;
                if (n.Id != i + 3000 || n.Next.Id != i * 3) return -4;
                sum += n.Id + n.Next.Id;
            }
        }
        return sum;
    }

    static int TestEphemeronChainWithWeakRefs()
    {
        var weaks = new WeakReference[1500];
        for (int i = 0; i < weaks.Length; i++)
            weaks[i] = new WeakReference(new Key(i));

        var cwt = new ConditionalWeakTable<Key, Val>();
        const int ChainLen = 32;
        Key? root = BuildChain(cwt, ChainLen);

        // Also add dead ephemerons to exercise removal/clearing.
        AddDeadEphemerons(cwt, 64);

        GC.Collect();
        GC.Collect();

        int sum = 0;
        Key? cur = root;
        for (int i = 0; i < ChainLen; i++)
        {
            if (cur == null || !cwt.TryGetValue(cur, out Val? val))
                return -10 - i;
            sum += cur.Tag + val.Score;
            cur = val.NextKey;
        }
        if (cur != null) return -99;

        // Explicitly remove half the chain entries to test ephemeron unlink.
        cwt.Remove(root!);
        if (cwt.TryGetValue(root!, out _)) return -100;

        GC.KeepAlive(weaks);
        GC.KeepAlive(cwt);
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Key BuildChain(ConditionalWeakTable<Key, Val> cwt, int len)
    {
        Key? next = null;
        for (int i = len - 1; i >= 0; i--)
        {
            var k = new Key(i + 1);
            cwt.Add(k, new Val((i + 1) * 10, next));
            next = k;
        }
        return next!;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AddDeadEphemerons(ConditionalWeakTable<Key, Val> cwt, int count)
    {
        for (int i = 0; i < count; i++)
            cwt.Add(new Key(1000 + i), new Val(2000 + i, null));
    }

    static int TestThreadChurnAndPartialReuse()
    {
        int total = 0;
        // 32 short-lived threads doing heap reference writes and exiting (exercises ThreadLog detach).
        for (int batch = 0; batch < 8; batch++)
        {
            var threads = new Thread?[4];
            var results = new int[4];
            for (int t = 0; t < 4; t++)
            {
                int idx = t;
                int b = batch;
                void Work()
                {
                    var arr = new Node?[128];
                    int acc = 0;
                    for (int i = 0; i < 128; i++)
                    {
                        var n = new Node(b * 100 + idx * 10 + i, null);
                        arr[i] = n;
                        acc += n.Id;
                        if ((i & 3) == 0) arr[i] = null;
                    }
                    results[idx] = acc;
                }
                var th = new Thread(Work);
                try
                {
                    th.Start();
                    threads[t] = th;
                }
                catch (PlatformNotSupportedException)
                {
                    Work();
                }
            }
            for (int t = 0; t < 4; t++)
            {
                threads[t]?.Join();
                total += results[t];
            }
            if ((batch & 1) == 1) GC.Collect();
        }
        return total;
    }

    static void Main()
    {
        Console.WriteLine("old_young=" + TestOldToYoungAndNullWrites());
        Console.WriteLine("ephemeron=" + TestEphemeronChainWithWeakRefs());
        Console.WriteLine("threads=" + TestThreadChurnAndPartialReuse());
    }
}
