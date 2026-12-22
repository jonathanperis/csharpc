using System;
using System.Collections.Generic;

int[] sorted = [1, 3, 5, 7, 9];
int[] empty = [];
int[] dups = [1, 2, 2, 2, 3];
string[] words = ["alpha", "delta", "gamma", "omega"];

void Check(string label, Func<int> action)
{
    try
    {
        Console.WriteLine($"{label}: {action()}");
    }
    catch (Exception e)
    {
        Console.WriteLine($"{label}: {e.GetType().Name}: {e.Message}");
    }
}

// ReadOnlySpan<T>.BinarySearch<T, TComparable>
ReadOnlySpan<int> ro = sorted;
Console.WriteLine($"ro: {ro.BinarySearch(1)} {ro.BinarySearch(5)} {ro.BinarySearch(9)} {ro.BinarySearch(0)} {ro.BinarySearch(4)} {ro.BinarySearch(10)}");
ReadOnlySpan<int> roEmpty = empty;
Console.WriteLine($"ro empty: {roEmpty.BinarySearch(4)}");
ReadOnlySpan<int> roDups = dups;
Console.WriteLine($"ro dups: {roDups.BinarySearch(2)}");
ReadOnlySpan<string> roWords = words;
Console.WriteLine($"ro words: {roWords.BinarySearch("gamma")} {roWords.BinarySearch("beta")}");

// Span<T>.BinarySearch<T, TComparable>
Span<int> sp = sorted;
Console.WriteLine($"sp: {sp.BinarySearch(1)} {sp.BinarySearch(5)} {sp.BinarySearch(9)} {sp.BinarySearch(4)}");
Span<int> spEmpty = empty;
Console.WriteLine($"sp empty: {spEmpty.BinarySearch(4)}");

// IComparable<T> overloads (non-generic TComparable)
IComparable<int> target = new BoxedComparable(7);
IComparable<int> miss = new BoxedComparable(6);
Console.WriteLine($"ro IComparable: {ro.BinarySearch(target)} {ro.BinarySearch(miss)}");
Console.WriteLine($"sp IComparable: {sp.BinarySearch(target)} {sp.BinarySearch(miss)}");

// Struct and reference IComparer<T> overloads
int[] desc = [9, 7, 5, 3, 1];
ReadOnlySpan<int> roDesc = desc;
Span<int> spDesc = desc;
var rev = new ReverseIntComparer();
IComparer<int> revIface = rev;
Console.WriteLine($"ro struct cmp: {roDesc.BinarySearch(7, rev)} {roDesc.BinarySearch(6, rev)}");
Console.WriteLine($"sp struct cmp: {spDesc.BinarySearch(3, rev)} {spDesc.BinarySearch(8, rev)}");
Console.WriteLine($"ro iface cmp: {roDesc.BinarySearch(5, revIface)} {roDesc.BinarySearch(0, revIface)}");
Console.WriteLine($"sp iface cmp: {spDesc.BinarySearch(1, revIface)} {spDesc.BinarySearch(10, revIface)}");
Console.WriteLine($"ro empty cmp: {roEmpty.BinarySearch(5, rev)}");

// Null checks (must fire even on empty spans)
Check("ro null IComparable", () => ((ReadOnlySpan<int>)sorted).BinarySearch((IComparable<int>)null!));
Check("empty null IComparable", () => ((ReadOnlySpan<int>)empty).BinarySearch((IComparable<int>)null!));
Check("ro generic null comparable", () => ((ReadOnlySpan<int>)sorted).BinarySearch<int, IComparable<int>>(null!));
Check("empty generic null comparable", () => ((ReadOnlySpan<int>)empty).BinarySearch<int, IComparable<int>>(null!));
Check("ro null string", () => ((ReadOnlySpan<string>)words).BinarySearch((string)null!));
Check("ro null comparer", () => ((ReadOnlySpan<int>)sorted).BinarySearch(5, (IComparer<int>)null!));
Check("empty null comparer", () => ((ReadOnlySpan<int>)empty).BinarySearch(5, (IComparer<int>)null!));
Check("sp null comparer", () => ((Span<int>)sorted).BinarySearch(5, (IComparer<int>)null!));

// Comparison argument order and unwrapped exceptions
Check("boom comparer", () => ((ReadOnlySpan<int>)sorted).BinarySearch(5, new BoomComparer()));
Check("boom comparable", () => ((ReadOnlySpan<int>)sorted).BinarySearch(new BoomComparable()));

sealed class BoxedComparable(int value) : IComparable<int>
{
    public int CompareTo(int other) => value.CompareTo(other);
}

readonly struct ReverseIntComparer : IComparer<int>
{
    public int Compare(int x, int y) => y.CompareTo(x);
}

sealed class BoomComparer : IComparer<int>
{
    public int Compare(int x, int y)
    {
        Console.WriteLine($"cmp({x}, {y})");
        throw new FormatException("boom");
    }
}

sealed class BoomComparable : IComparable<int>
{
    public int CompareTo(int other)
    {
        Console.WriteLine($"cmpTo({other})");
        throw new FormatException("boom2");
    }
}
