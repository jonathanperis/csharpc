#:property AllowUnsafeBlocks=true
// System.Reflection.Pointer.Box, Unbox, Equals, GetHashCode, ISerializable, and argument checks.
using System;
using System.Reflection;
using System.Runtime.Serialization;

unsafe class Program
{
    static void Expect(string label, Action action)
    {
        try
        {
            action();
            Console.WriteLine($"{label}: no exception");
        }
        catch (ArgumentException ex)
        {
            Console.WriteLine($"{label}: {ex.GetType().Name} param={ex.ParamName}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{label}: {ex.GetType().Name}");
        }
    }

    static void Main()
    {
        int x = 123;
        int y = 456;
        int* px = &x;
        int* py = &y;

        object boxed = Pointer.Box(px, typeof(int*));
        Console.WriteLine($"is Pointer: {boxed is Pointer}");
        Console.WriteLine($"unbox same: {Pointer.Unbox(boxed) == px}");
        Console.WriteLine($"unbox null ptr: {Pointer.Unbox(Pointer.Box(null, typeof(void*))) == null}");

        object samePtrDiffType = Pointer.Box(px, typeof(void*));
        object diffPtr = Pointer.Box(py, typeof(int*));
        Console.WriteLine($"eq diff type: {boxed.Equals(samePtrDiffType)}");
        Console.WriteLine($"eq diff ptr: {boxed.Equals(diffPtr)}");
        Console.WriteLine($"eq null: {boxed.Equals(null)}");
        Console.WriteLine($"eq string: {boxed.Equals("nope")}");
        Console.WriteLine($"hash eq: {boxed.GetHashCode() == ((IntPtr)px).GetHashCode()}");
        Console.WriteLine($"hash diff type eq: {boxed.GetHashCode() == samePtrDiffType.GetHashCode()}");

#pragma warning disable SYSLIB0050
        Expect("get object data", () => ((ISerializable)boxed).GetObjectData(null, default(StreamingContext)));
#pragma warning restore SYSLIB0050

        Expect("box null type", () => Pointer.Box(px, null));
        Expect("box non-pointer", () => Pointer.Box(px, typeof(int)));
        Expect("unbox null", () => Pointer.Unbox(null));
        Expect("unbox int", () => Pointer.Unbox(42));
        Expect("unbox IntPtr", () => Pointer.Unbox((IntPtr)px));
    }
}
