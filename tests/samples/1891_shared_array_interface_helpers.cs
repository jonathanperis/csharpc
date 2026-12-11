using System;
using System.Collections;
using System.Collections.Generic;

struct Pt(int x, int y) : IEquatable<Pt>, IComparable<Pt>, IComparable
{
    public int X = x, Y = y;
    public bool Equals(Pt other) => X == other.X && Y == other.Y;
    public override bool Equals(object? obj) => obj is Pt p && Equals(p);
    public override int GetHashCode() => X * 31 + Y;
    public int CompareTo(Pt other) => X != other.X ? X.CompareTo(other.X) : Y.CompareTo(other.Y);
    public int CompareTo(object? obj) => obj is Pt p ? CompareTo(p) : throw new ArgumentException();
    public override string ToString() => $"({X},{Y})";
}

class Program
{
    static T As<T>(object o) => (T)o;

    static void Main()
    {
        // 1. Non-generic IList/ICollection/IEnumerable/ICloneable on struct[] and string[].
        Pt[] pts = [new(1, 2), new(3, 4), new(5, 6)];
        IList ptList = As<IList>(pts);
        Console.WriteLine($"pt-list:{ptList.Count},{ptList.IsReadOnly},{ptList.IsFixedSize},{ptList[1]},{ptList.IndexOf(new Pt(5, 6))},{ptList.Contains(new Pt(9, 9))}");
        ptList[1] = new Pt(7, 8);
        Console.WriteLine($"pt-set:{pts[1]}");

        var ptClone = (Pt[])As<ICloneable>(pts).Clone();
        Console.WriteLine($"pt-clone:{ptClone.GetType().Name}:{ptClone.Length}:{ptClone[0]}:{ptClone[1]}:{!ReferenceEquals(pts, ptClone)}");

        string[] strs = ["alpha", "beta", "gamma"];
        var strClone = As<ICloneable>(strs).Clone();
        Console.WriteLine($"str-clone:{strClone.GetType().Name}:{((string[])strClone)[1]}:{!ReferenceEquals(strs, strClone)}");

        // 2. ICollection.CopyTo: value->same, value->object[] (boxing), value->IComparable[], value->string[] (mismatch), ref->object[].
        Pt[] ptDst = new Pt[4];
        As<ICollection>(pts).CopyTo(ptDst, 1);
        Console.WriteLine($"copy-pt-same:{ptDst[0]},{ptDst[1]},{ptDst[2]},{ptDst[3]}");

        object[] objDst = new object[4];
        As<ICollection>(pts).CopyTo(objDst, 1);
        Console.WriteLine($"copy-pt-obj:{objDst[0] is null},{objDst[1]},{objDst[2]},{objDst[3]}");

        IComparable[] cmpDst = new IComparable[3];
        As<ICollection>(pts).CopyTo(cmpDst, 0);
        Console.WriteLine($"copy-pt-cmp:{cmpDst[0]},{cmpDst[2]}");

        try { As<ICollection>(pts).CopyTo(new string[3], 0); }
        catch (ArrayTypeMismatchException) { Console.WriteLine("copy-pt-str:ArrayTypeMismatchException"); }

        object[] strObjDst = new object[3];
        As<ICollection>(strs).CopyTo(strObjDst, 0);
        Console.WriteLine($"copy-str-obj:{strObjDst[0]},{strObjDst[2]}");

        // 3. IList.Clear on struct[] and string[].
        ptList.Clear();
        Console.WriteLine($"pt-clear:{pts[0]},{pts[1]},{pts[2]}");
        IList strList = As<IList>(strs);
        strList.Clear();
        Console.WriteLine($"str-clear:{strs[0] is null},{strs[1] is null},{strs[2] is null}");

        // 4. Non-generic IEnumerable.GetEnumerator (UntypedArrayEnumerator + Reset + Clone + Current exceptions).
        int[] nums = [10, 20, 30];
        IEnumerator e = As<IEnumerable>(nums).GetEnumerator();
        try { _ = e.Current; } catch (InvalidOperationException) { Console.WriteLine("enum-before:InvalidOperationException"); }
        var seen = new List<object?>();
        while (e.MoveNext()) seen.Add(e.Current);
        try { _ = e.Current; } catch (InvalidOperationException) { Console.WriteLine("enum-after:InvalidOperationException"); }
        e.Reset();
        e.MoveNext();
        var e2 = (IEnumerator)As<ICloneable>(e).Clone();
        Console.WriteLine($"enum:{string.Join(",", seen)}:reset={e.Current}:clone={e2.Current}:isGen={e is IEnumerator<int>}");

        // 5. IStructuralEquatable / IStructuralComparable on struct[] and string[].
        Pt[] p1 = [new(1, 2), new(3, 4)];
        Pt[] p2 = [new(1, 2), new(3, 4)];
        Pt[] p3 = [new(1, 2), new(3, 5)];
        Console.WriteLine($"struct-eq:{As<IStructuralEquatable>(p1).Equals(p2, EqualityComparer<object>.Default)},{As<IStructuralEquatable>(p1).Equals(p3, EqualityComparer<object>.Default)}");
        Console.WriteLine($"struct-cmp:{Math.Sign(As<IStructuralComparable>(p1).CompareTo(p2, Comparer<object>.Default))},{Math.Sign(As<IStructuralComparable>(p1).CompareTo(p3, Comparer<object>.Default))}");
        Console.WriteLine($"struct-hc:{As<IStructuralEquatable>(p1).GetHashCode(EqualityComparer<object>.Default) == As<IStructuralEquatable>(p2).GetHashCode(EqualityComparer<object>.Default)}");
        string[] sa = ["a", "b"];
        object[] oaSame = ["a", "b"];
        object[] oaDiff = ["a", "c"];
        int[] ia = [1, 2];
        long[] la = [1L, 2L];
        Console.WriteLine($"cross-eq:{As<IStructuralEquatable>(sa).Equals(oaSame, EqualityComparer<object>.Default)},{As<IStructuralEquatable>(sa).Equals(oaDiff, EqualityComparer<object>.Default)},{As<IStructuralEquatable>(ia).Equals(la, EqualityComparer<object>.Default)}");
        Console.WriteLine($"cross-cmp:{Math.Sign(As<IStructuralComparable>(sa).CompareTo(oaSame, Comparer<object>.Default))},{Math.Sign(As<IStructuralComparable>(sa).CompareTo(oaDiff, Comparer<object>.Default))}");

        // 6. Generic value-type array interface shared slots (Count, IsReadOnly, Clear, RemoveAt).
        IList<Pt> gPts = As<IList<Pt>>(p1);
        IReadOnlyList<Pt> roPts = As<IReadOnlyList<Pt>>(p1);
        Console.WriteLine($"gen-pt:{gPts.Count},{gPts.IsReadOnly},{roPts.Count},{roPts[1]}");
        try { gPts.Clear(); } catch (NotSupportedException) { Console.WriteLine("gen-clear:NotSupportedException"); }
        try { gPts.RemoveAt(0); } catch (NotSupportedException) { Console.WriteLine("gen-removeat:NotSupportedException"); }
    }
}
