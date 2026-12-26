// Vectorized searches over byte and char spans (src/runtime/span.c): MemoryExtensions.IndexOfAny and
// IndexOfAnyExcept with up to three values, the calls Kestrel's HTTP parser makes for every header.
// T is byte or char here (the callers' typeof tests fold after monomorphization).
#nullable disable
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    internal static unsafe class SpanSearch
    {
        // `except` is an int: P/Invoke marshals bool as a 4-byte BOOL, which doesn't match C's bool (a
        // signature mismatch WebAssembly traps on).
        [DllImport("__Internal", EntryPoint = "csrt_span_index_of_any_u8")]
        private static extern int AnyU8(byte* p, int length, byte a, byte b, byte c, int except);

        [DllImport("__Internal", EntryPoint = "csrt_span_index_of_any_u16")]
        private static extern int AnyU16(ushort* p, int length, ushort a, ushort b, ushort c, int except);  // not char: P/Invoke would narrow it to an ANSI byte

        [DllImport("__Internal", EntryPoint = "csrt_span_last_index_of_any_u8")]
        private static extern int LastAnyU8(byte* p, int length, byte a, byte b, byte c, int except);

        [DllImport("__Internal", EntryPoint = "csrt_span_last_index_of_any_u16")]
        private static extern int LastAnyU16(void* p, int length, ushort a, ushort b, ushort c, int except);

        [DllImport("__Internal", EntryPoint = "csrt_span_count_u8")]
        private static extern int CountU8(byte* p, int length, byte value);

        [DllImport("__Internal", EntryPoint = "csrt_span_count_u16")]
        private static extern int CountU16(void* p, int length, ushort value);

        [DllImport("__Internal", EntryPoint = "csrt_span_count_u32")]
        private static extern int CountU32(void* p, int length, uint value);

        internal static int Count<T>(ReadOnlySpan<T> span, T value)
        {
            if (span.Length == 0) return 0;
            void* p = Unsafe.AsPointer(ref MemoryMarshal.GetReference(span));
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(sbyte))
                return CountU8((byte*)p, span.Length, Unsafe.As<T, byte>(ref value));
            if (typeof(T) == typeof(char) || typeof(T) == typeof(ushort) || typeof(T) == typeof(short))
                return CountU16(p, span.Length, Unsafe.As<T, ushort>(ref value));
            return CountU32(p, span.Length, Unsafe.As<T, uint>(ref value));
        }

        internal static int IndexOfAny<T>(ReadOnlySpan<T> span, T a, T b, T c, bool except)
        {
            // The collector doesn't move objects: the span's memory stays put during the call.
            void* p = Unsafe.AsPointer(ref MemoryMarshal.GetReference(span));
            if (typeof(T) == typeof(byte))
                return AnyU8((byte*)p, span.Length, Unsafe.As<T, byte>(ref a), Unsafe.As<T, byte>(ref b), Unsafe.As<T, byte>(ref c), except ? 1 : 0);
            return AnyU16((ushort*)p, span.Length, Unsafe.As<T, ushort>(ref a), Unsafe.As<T, ushort>(ref b), Unsafe.As<T, ushort>(ref c), except ? 1 : 0);
        }

        internal static int LastIndexOfAny<T>(ReadOnlySpan<T> span, T a, T b, T c, bool except)
        {
            void* p = Unsafe.AsPointer(ref MemoryMarshal.GetReference(span));
            if (typeof(T) == typeof(byte))
                return LastAnyU8((byte*)p, span.Length, Unsafe.As<T, byte>(ref a), Unsafe.As<T, byte>(ref b), Unsafe.As<T, byte>(ref c), except ? 1 : 0);
            return LastAnyU16(p, span.Length, Unsafe.As<T, ushort>(ref a), Unsafe.As<T, ushort>(ref b), Unsafe.As<T, ushort>(ref c), except ? 1 : 0);
        }
    }
}
