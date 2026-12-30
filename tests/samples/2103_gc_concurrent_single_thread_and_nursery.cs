using System;

// Regression: single-threaded --gc-concurrent activation (csrt_gc_init), --gc-nursery
// active-word marked clearing and conditional card clearing, and interior-slot retention
// across steady-state replacement churn (~18 MiB live, ~96 MiB churn).
public static class Program
{
    sealed class Node
    {
        public readonly byte[] Payload;
        public readonly int Tag;

        public Node(int size, int tag)
        {
            Payload = new byte[size];
            Tag = tag;
        }
    }

    public static void Main()
    {
        const int PayloadBytes = 4096;
        const int LiveCount = 4608;   // ~18 MiB live payload
        const int Rounds = 24576;     // ~96 MiB churn (triggers concurrent cycle naturally after first STW)

        var live = new Node[LiveCount];
        for (int i = 0; i < LiveCount; i++)
        {
            var n = new Node(PayloadBytes, i);
            n.Payload[0] = (byte)(i & 0xFF);
            n.Payload[PayloadBytes - 1] = (byte)((i * 7 + 3) & 0xFF);
            live[i] = n;
        }

        long rolling = 0;
        for (int i = 0; i < Rounds; i++)
        {
            int slot = (i * 37) % LiveCount;
            Node prev = live[slot];
            var next = new Node(PayloadBytes, i + 1);
            next.Payload[0] = (byte)((prev.Payload[0] + i) & 0xFF);
            next.Payload[PayloadBytes - 1] = (byte)((prev.Payload[PayloadBytes - 1] ^ (i & 0xFF)) & 0xFF);
            live[slot] = next;
            if ((i & 511) == 0)
                rolling = (rolling * 31 + next.Tag + next.Payload[0] + next.Payload[PayloadBytes - 1]) & 0x7FFF_FFFF;
        }

        GC.Collect(0);
        GC.Collect();

        long checksum = rolling;
        for (int i = 0; i < LiveCount; i += 9)
        {
            Node n = live[i];
            checksum = (checksum * 31 + n.Tag + n.Payload[0] + n.Payload[PayloadBytes - 1]) & 0x7FFF_FFFF;
        }

        Console.WriteLine($"live={LiveCount} rounds={Rounds} checksum={checksum}");
    }
}
