using System;
using System.Runtime.CompilerServices;

ref struct HasRef
{
    public ref int X;
}

ref struct HasReadOnlyRef
{
    public ref readonly int Y;
}

ref struct NestedRef
{
    public HasRef Inner;
}

ref struct PlainRefStruct
{
    public int Value;
}

class Program
{
    static void Main()
    {
        Console.WriteLine($"HasRef={RuntimeHelpers.IsReferenceOrContainsReferences<HasRef>()}");
        Console.WriteLine($"HasReadOnlyRef={RuntimeHelpers.IsReferenceOrContainsReferences<HasReadOnlyRef>()}");
        Console.WriteLine($"NestedRef={RuntimeHelpers.IsReferenceOrContainsReferences<NestedRef>()}");
        Console.WriteLine($"PlainRefStruct={RuntimeHelpers.IsReferenceOrContainsReferences<PlainRefStruct>()}");
    }
}
