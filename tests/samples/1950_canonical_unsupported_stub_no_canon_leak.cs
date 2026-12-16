using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Regression: lowering an unsupported type inside a shared canonical method must report an
// explicit CSLLVM0001 diagnostic instead of crashing with CSLLVM0004 (canonical marker leak).
class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Touch<T>()
    {
        _ = new ArrayWithOffset(null, 0);
    }

    static void Main()
    {
        Touch<string>();
        Touch<object>();
    }
}
