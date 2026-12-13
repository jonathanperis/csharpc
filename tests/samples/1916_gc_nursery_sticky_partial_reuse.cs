// Reusing partially-occupied old chunks under --gc-nursery must keep old survivors sticky-marked
// while allocating fresh slots as young objects so minor sweeps reclaim dead churn and preserve
// old->young edges, weak references, and suspended async frames in mixed chunks.
using System;
using System.Threading.Tasks;

sealed class Anchor
{
    public readonly int Id;
    public Anchor? Child;
    public string Tag;
    public Anchor(int id, string tag) { Id = id; Tag = tag; }
}

static class Program
{
    static long s_sink;

    static async Task<long> HeldAcrossMixedReuse(Anchor[] anchors)
    {
        var kept = new Anchor(99999, "async-kept");
        await Task.Yield();
        // Churn the same size classes so reused partial chunks hold both old anchors and dead young objects.
        for (int round = 0; round < 6; round++)
        {
            for (int i = 0; i < 60_000; i++)
            {
                var tmp = new Anchor(i, "tmp-" + (i & 255));
                s_sink += tmp.Id + tmp.Tag.Length;
            }
            // Write fresh young objects into old anchors (old->young cards in mixed chunks).
            for (int a = 0; a < anchors.Length; a += 7)
                anchors[a].Child = new Anchor(round * 10000 + a, "edge-" + round);
        }
        await Task.Yield();
        return kept.Id + kept.Tag.Length;
    }

    static async Task Main()
    {
        // Build sparse survivors (~3% occupancy per chunk) so GC.Collect() puts many chunks on sc->partial.
        const int Total = 64_000;
        const int Stride = 32;
        var anchors = new Anchor[Total / Stride];
        var anchorWeaks = new WeakReference<Anchor>[64];
        for (int i = 0; i < Total; i++)
        {
            var a = new Anchor(i, "anchor-" + (i % 97));
            if (i % Stride == 0)
            {
                int slot = i / Stride;
                anchors[slot] = a;
                if (slot < anchorWeaks.Length) anchorWeaks[slot] = new WeakReference<Anchor>(a);
            }
        }
        GC.Collect();

        long asyncResult = await HeldAcrossMixedReuse(anchors);

        // Verify all old anchors and their old->young children survived intact.
        long anchorSum = 0;
        long childSum = 0;
        int aliveWeaks = 0;
        for (int i = 0; i < anchors.Length; i++)
        {
            var a = anchors[i];
            if (a.Id != i * Stride || a.Tag != "anchor-" + ((i * Stride) % 97))
                throw new Exception("corrupted anchor " + i);
            anchorSum += a.Id;
            if (i % 7 == 0)
            {
                var c = a.Child ?? throw new Exception("missing child " + i);
                if (c.Id != 50000 + i || c.Tag != "edge-5")
                    throw new Exception("corrupted child " + i);
                childSum += c.Id;
            }
        }
        for (int i = 0; i < anchorWeaks.Length; i++)
            if (anchorWeaks[i].TryGetTarget(out var target) && target.Id == i * Stride)
                aliveWeaks++;

        Console.WriteLine($"async={asyncResult} anchors={anchorSum} children={childSum} weaks={aliveWeaks} sink={s_sink > 0}");
    }
}
