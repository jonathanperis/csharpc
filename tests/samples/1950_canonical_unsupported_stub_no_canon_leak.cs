using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Regression: lowering an unsupported explicit-layout generic type inside a shared canonical method must
// report an explicit CSLLVM0001 diagnostic instead of crashing with CSLLVM0004 (canonical marker leak).
[StructLayout(LayoutKind.Explicit)]
class ExplicitGeneric<T>
{
    [FieldOffset(0)]
    public int Value;
}

class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Touch<T>()
    {
        _ = new ExplicitGeneric<object>();
    }

    static void Main()
    {
        Touch<string>();
        Touch<object>();
    }
}
