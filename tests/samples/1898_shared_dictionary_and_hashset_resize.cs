using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

sealed class KeyA(string id)
{
    public string Id { get; } = id;
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Id);
    public override bool Equals(object? obj) => obj is KeyA other && other.Id == Id;
}

sealed class KeyB(string id)
{
    public string Id { get; } = id;
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Id);
    public override bool Equals(object? obj) => obj is KeyB other && other.Id == Id;
}

sealed class ValA(int n) { public int N { get; } = n; }
sealed class ValB(int n) { public int N { get; } = n; }

static class Program
{
    static void Main()
    {
        // Trigger multiple Resize() / SetCapacity() / GrowTable() calls across distinct reference-type instantiations.
        var d1 = new Dictionary<KeyA, ValA>();
        var d2 = new Dictionary<KeyB, ValB>();
        var s1 = new HashSet<KeyA>();
        var s2 = new HashSet<KeyB>();
        var c1 = new ConcurrentDictionary<KeyA, ValA>();
        var c2 = new ConcurrentDictionary<KeyB, ValB>();

        for (int i = 0; i < 64; i++)
        {
            var ka = new KeyA("a" + i);
            var kb = new KeyB("b" + i);
            d1[ka] = new ValA(i * 2);
            d2[kb] = new ValB(i * 3);
            s1.Add(ka);
            s2.Add(kb);
            c1[ka] = new ValA(i * 5);
            c2[kb] = new ValB(i * 7);
        }

        d1.EnsureCapacity(150);
        d1.TrimExcess();
        s2.TrimExcess();

        // Also exercise untyped ICollection.CopyTo(Array, int) on both dictionaries (stays exact).
        var pairs = new KeyValuePair<KeyA, ValA>[d1.Count];
        ((System.Collections.ICollection)d1).CopyTo(pairs, 0);
        Array objPairs = new object[d2.Count];
        ((System.Collections.ICollection)d2).CopyTo(objPairs, 0);

        Console.WriteLine($"d1={d1.Count}:{d1[new KeyA("a42")].N} d2={d2.Count}:{d2[new KeyB("b42")].N}");
        Console.WriteLine($"s1={s1.Count}:{s1.Contains(new KeyA("a63"))} s2={s2.Count}:{s2.Contains(new KeyB("b0"))}");
        Console.WriteLine($"c1={c1.Count}:{c1[new KeyA("a17")].N} c2={c2.Count}:{c2[new KeyB("b17")].N}");
        Console.WriteLine($"copyTo={pairs.Sum(p => p.Value.N)} objPairs={objPairs.Length}");
    }
}
