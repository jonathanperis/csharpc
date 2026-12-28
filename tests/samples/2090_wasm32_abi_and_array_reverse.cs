#:property AllowUnsafeBlocks=true
using System;
using System.Runtime.InteropServices;

unsafe
{
    // 1. Single-cast and multicast delegates (emits csrt.dmt.* tables verified at i32 16 on wasm32).
    Func<int, int> single = x => x + 1;
    Console.WriteLine($"single={single(41)}");

    int acc = 0;
    Action a1 = () => acc += 10;
    Action a2 = () => acc += 32;
    var multi = (Action)Delegate.Combine(a1, a2)!;
    multi();
    Console.WriteLine($"multi={acc}");

    // 2. GCHandle.AddrOfPinnedObject on boxed value type.
    object boxed = new Pair { A = 123, B = 456 };
    GCHandle gh = GCHandle.Alloc(boxed, GCHandleType.Pinned);
    try
    {
        Pair* p = (Pair*)gh.AddrOfPinnedObject();
        Console.WriteLine($"gchandle={p->A},{p->B}");
    }
    finally
    {
        gh.Free();
    }

    // 3. PinnedGCHandle<object>.GetAddressOfObjectData on boxed struct, array, string, class.
    using (var pBox = new PinnedGCHandle<object>(boxed))
    {
        Pair* p = (Pair*)pBox.GetAddressOfObjectData();
        Console.WriteLine($"pbox={p->A},{p->B}");
    }

    int[] nums = [7, 8, 9];
    using (var pArr = new PinnedGCHandle<object>(nums))
    {
        int len = *(int*)pArr.GetAddressOfObjectData();
        Console.WriteLine($"parrlen={len}");
    }

    string text = "hi";
    using (var pStr = new PinnedGCHandle<object>(text))
    {
        int len = *(int*)pStr.GetAddressOfObjectData();
        Console.WriteLine($"pstrlen={len}");
    }

    var holder = new Holder { Value = 99 };
    var copy = holder.Copy();
    Console.WriteLine($"copy={copy.Value}");
    using (var pObj = new PinnedGCHandle<object>(holder))
    {
        int val = *(int*)pObj.GetAddressOfObjectData();
        Console.WriteLine($"pobj={val}");
    }

    // 4. Array.Reverse valid subranges and bounds checks.
    int[] arr = [1, 2, 3, 4, 5];
    Array.Reverse(arr, 1, 3);
    Console.WriteLine($"rev={string.Join(",", arr)}");

    try { Array.Reverse(arr, -1, 1); Console.WriteLine("neg-idx=none"); }
    catch (ArgumentOutOfRangeException ex) { Console.WriteLine($"neg-idx={ex.ParamName}"); }

    try { Array.Reverse(arr, 0, -1); Console.WriteLine("neg-len=none"); }
    catch (ArgumentOutOfRangeException ex) { Console.WriteLine($"neg-len={ex.ParamName}"); }

    try { Array.Reverse(arr, 3, 4); Console.WriteLine("oor-len=none"); }
    catch (ArgumentException) { Console.WriteLine("oor-len=ArgumentException"); }

    // 5. Array.Sort(string[]) and BinarySearch(string[]).
    string[] words = ["pear", "apple", "orange", "banana"];
    Array.Sort(words);
    Console.WriteLine($"words={string.Join(",", words)}");
    Console.WriteLine($"bs={Array.BinarySearch(words, "orange")}");
}

struct Pair
{
    public int A;
    public int B;
}

class Holder
{
    public int Value;
    public Holder Copy() => (Holder)MemberwiseClone();
}
