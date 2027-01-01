#:property AllowUnsafeBlocks=true
using System;
using System.Runtime.CompilerServices;
using System.Threading;

struct BoolWrap
{
    public bool Value;
}

class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool LoadVolatile(ref byte b) => Volatile.Read(ref Unsafe.As<byte, bool>(ref b));

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool LoadFromBox(object o) => (bool)o;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool LoadFromStruct(byte b)
    {
        var w = Unsafe.BitCast<byte, BoolWrap>(b);
        return w.Value;
    }

    static unsafe void Main()
    {
        foreach (byte b in new byte[] { 0, 1, 2, 0x80, 0xFE, 0xFF })
        {
            byte local = b;
            bool bitcast = Unsafe.BitCast<byte, bool>(local);
            bool ptr = *(bool*)&local;
            bool unaligned = Unsafe.ReadUnaligned<bool>(ref local);
            bool vol = LoadVolatile(ref local);
            bool wrap = LoadFromStruct(local);
            bool boxed = LoadFromBox(bitcast);
            Console.WriteLine($"{b:X2}:{bitcast},{ptr},{unaligned},{vol},{wrap},{boxed}");
        }
    }
}
