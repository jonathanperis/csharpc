// System.Runtime.InteropServices.MemoryMarshal over spans' raw memory (csharpc's GC never moves
// objects, so an element address stays valid while the span is reachable). Semantics and exceptions
// follow dotnet/runtime's MemoryMarshal.cs: casts require element types without references (.NET throws
// ArgumentException for those), lengths are checked, Read/Write check the span's length.
// GetReference and GetArrayDataReference are lowered directly (FunctionCodeGen.IlCalls.cs for IL,
// FunctionCodeGen.UnsafeClass.cs for source).
#nullable disable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.Runtime.InteropServices.MemoryMarshal")]
    internal static unsafe class MemoryMarshalImpl
    {
        /// <summary>
        /// CoreLib-internal: the span's first element, or a non-null dummy reference for an empty span (pinning gives a non-null pointer
        /// either way), which the framework's globalization IL passes to native code with the length 0 (#426).
        /// </summary>
        public static ref T GetNonNullPinnableReference<T>(ReadOnlySpan<T> span) =>
            ref span.Length != 0 ? ref MemoryMarshal.GetReference(span) : ref Unsafe.AsRef<T>((void*)1);

        public static ref T GetNonNullPinnableReference<T>(Span<T> span) =>
            ref span.Length != 0 ? ref MemoryMarshal.GetReference(span) : ref Unsafe.AsRef<T>((void*)1);

        /// <summary>
        /// The array behind a Memory: csharpc's Memory&lt;T&gt; is a bare { pointer, length }, so the array is the heap
        /// object the pointer is in, when that is a T[] (not a string, native or MemoryManager memory).
        /// </summary>
        public static bool TryGetArray<T>(ReadOnlyMemory<T> memory, out ArraySegment<T> segment)
        {
            if (memory.IsEmpty)
            {
                // .NET reports an empty array-backed memory as an empty segment of its array; csharpc's empty
                // memory has no array left: the empty segment of an empty array.
                segment = new ArraySegment<T>(Array.Empty<T>());
                return true;
            }
            byte* data = (byte*)CoreIntrinsics.SpanAddress(memory.Span);
            byte* start = (byte*)CoreIntrinsics.csrt_gc_object_base(data);
            if (start != null && CoreIntrinsics.PointerToObject((nint)start) is T[] array)
            {
                byte* elem0 = (byte*)Libc.csrt_array_data((nint)start);
                nuint elemSize = (nuint)CoreIntrinsics.SizeOf<T>();
                if (data >= elem0 && elemSize != 0)
                {
                    nuint byteOffset = (nuint)(data - elem0);
                    if (byteOffset % elemSize == 0)
                    {
                        int offset = (int)(byteOffset / elemSize);
                        if ((uint)offset <= (uint)array.Length && (uint)memory.Length <= (uint)(array.Length - offset))
                        {
                            segment = new ArraySegment<T>(array, offset, memory.Length);
                            return true;
                        }
                    }
                }
            }
            segment = default;
            return false;
        }

        /// <summary>
        /// The string behind a ReadOnlyMemory&lt;char&gt;, found like the array in TryGetArray: the heap object the data
        /// pointer is in, when that is a string, or a non-GC constant/pooled string registered for the module (#1126).
        /// A default memory (no pointer) is not string-backed.
        /// </summary>
        public static bool TryGetString(ReadOnlyMemory<char> memory, out string text, out int start, out int length)
        {
            byte* data = (byte*)CoreIntrinsics.SpanAddress(memory.Span);
            if (data != null)
            {
                byte* head = (byte*)CoreIntrinsics.csrt_gc_object_base(data);
                if (head != null && *(nint*)head == CoreIntrinsics.csrt_type_handle(typeof(string)))
                {
                    text = CoreIntrinsics.ReinterpretAs<string>(CoreIntrinsics.PointerToObject((nint)head));
                    int offset = (int)((data - (head + sizeof(nint) + 4)) / 2); // { mt, int32 length, chars }
                    if ((uint)offset <= (uint)text.Length && (uint)memory.Length <= (uint)(text.Length - offset))
                    {
                        start = offset;
                        length = memory.Length;
                        return true;
                    }
                }
                else if (head == null)
                {
                    byte* found = (byte*)CoreIntrinsics.csrt_find_constant_string(CoreIntrinsics.ConstantStringsDescriptor(), data);
                    if (found != null)
                    {
                        text = CoreIntrinsics.ReinterpretAs<string>(CoreIntrinsics.PointerToObject((nint)found));
                        int offset = (int)((data - (found + sizeof(nint) + 4)) / 2);
                        if ((uint)offset <= (uint)text.Length && (uint)memory.Length <= (uint)(text.Length - offset))
                        {
                            start = offset;
                            length = memory.Length;
                            return true;
                        }
                    }
                }
            }
            text = null;
            start = 0;
            length = 0;
            return false;
        }

        // csharpc's memories are bare { pointer, length }: a MemoryManager<T> can't be what one was made from
        // (its Memory property isn't available), so there is never a manager to report.
        public static bool TryGetMemoryManager<T, TManager>(ReadOnlyMemory<T> memory, out TManager manager) where TManager : MemoryManager<T>
        {
            manager = null;
            return false;
        }

        public static bool TryGetMemoryManager<T, TManager>(ReadOnlyMemory<T> memory, out TManager manager, out int start, out int length) where TManager : MemoryManager<T>
        {
            manager = null;
            start = 0;
            length = 0;
            return false;
        }

        public static IEnumerable<T> ToEnumerable<T>(ReadOnlyMemory<T> memory)
        {
            for (int i = 0; i < memory.Length; i++) yield return memory.Span[i];
        }

        public static ref T AsRef<T>(Span<byte> span) where T : struct
        {
            ThrowIfReferences<T>();
            if (CoreIntrinsics.SizeOf<T>() > span.Length) throw new ArgumentOutOfRangeException("length");
            return ref Unsafe.AsRef<T>((void*)CoreIntrinsics.SpanAddress<byte>(span));
        }

        public static ref readonly T AsRef<T>(ReadOnlySpan<byte> span) where T : struct
        {
            ThrowIfReferences<T>();
            if (CoreIntrinsics.SizeOf<T>() > span.Length) throw new ArgumentOutOfRangeException("length");
            return ref Unsafe.AsRef<T>((void*)CoreIntrinsics.SpanAddress(span));
        }

        public static ReadOnlySpan<byte> CreateReadOnlySpanFromNullTerminated(byte* value)
        {
            if (value == null) return default;
            int length = 0;
            while (value[length] != 0) length++;
            return new ReadOnlySpan<byte>(value, length);
        }

        public static ReadOnlySpan<char> CreateReadOnlySpanFromNullTerminated(char* value)
        {
            if (value == null) return default;
            int length = 0;
            while (value[length] != 0) length++;
            return new ReadOnlySpan<char>(value, length);
        }

        /// <summary>Memory over a pinned array: every array is pinned for csharpc's non-moving collector.</summary>
        public static Memory<T> CreateFromPinnedArray<T>(T[] array, int start, int length)
        {
            if (array == null)
            {
                if (start != 0 || length != 0) throw new ArgumentOutOfRangeException();
                return default;
            }
            return new Memory<T>(array, start, length);
        }

        private static void ThrowIfReferences<T>()
        {
            if (System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                throw new ArgumentException("The type '" + typeof(T) + "' is not supported because it contains references.");
        }

        public static ReadOnlySpan<byte> AsBytes<T>(ReadOnlySpan<T> span) where T : struct
        {
            ThrowIfReferences<T>();
            return new ReadOnlySpan<byte>((void*)CoreIntrinsics.SpanAddress(span), checked(span.Length * CoreIntrinsics.SizeOf<T>()));
        }

        public static Span<byte> AsBytes<T>(Span<T> span) where T : struct
        {
            ThrowIfReferences<T>();
            return new Span<byte>((void*)CoreIntrinsics.SpanAddress<T>(span), checked(span.Length * CoreIntrinsics.SizeOf<T>()));
        }

        public static Span<TTo> Cast<TFrom, TTo>(Span<TFrom> span) where TFrom : struct where TTo : struct
        {
            ThrowIfReferences<TFrom>();
            ThrowIfReferences<TTo>();
            long bytes = (long)span.Length * CoreIntrinsics.SizeOf<TFrom>();
            return new Span<TTo>((void*)CoreIntrinsics.SpanAddress<TFrom>(span), checked((int)(bytes / CoreIntrinsics.SizeOf<TTo>())));
        }

        public static ReadOnlySpan<TTo> Cast<TFrom, TTo>(ReadOnlySpan<TFrom> span) where TFrom : struct where TTo : struct
        {
            ThrowIfReferences<TFrom>();
            ThrowIfReferences<TTo>();
            long bytes = (long)span.Length * CoreIntrinsics.SizeOf<TFrom>();
            return new ReadOnlySpan<TTo>((void*)CoreIntrinsics.SpanAddress(span), checked((int)(bytes / CoreIntrinsics.SizeOf<TTo>())));
        }

        public static Span<T> CreateSpan<T>(ref T reference, int length)
        {
            return CoreIntrinsics.SpanOf(ref reference, length);
        }

        public static ReadOnlySpan<T> CreateReadOnlySpan<T>(ref readonly T reference, int length)
        {
            return CoreIntrinsics.ReadOnlySpanOf(in reference, length);
        }

        public static T Read<T>(ReadOnlySpan<byte> source) where T : unmanaged
        {
            ThrowIfReferences<T>();
            if (CoreIntrinsics.SizeOf<T>() > source.Length) throw new ArgumentOutOfRangeException("length");
            return Unsafe.ReadUnaligned<T>(ref MemoryMarshal.GetReference(source));
        }

        public static bool TryRead<T>(ReadOnlySpan<byte> source, out T value) where T : unmanaged
        {
            ThrowIfReferences<T>();
            if (CoreIntrinsics.SizeOf<T>() > source.Length) { value = default; return false; }
            value = Unsafe.ReadUnaligned<T>(ref MemoryMarshal.GetReference(source));
            return true;
        }

        public static void Write<T>(Span<byte> destination, in T value) where T : unmanaged
        {
            ThrowIfReferences<T>();
            if (CoreIntrinsics.SizeOf<T>() > destination.Length) throw new ArgumentOutOfRangeException("length");
            Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(destination), value);
        }

        public static bool TryWrite<T>(Span<byte> destination, in T value) where T : unmanaged
        {
            ThrowIfReferences<T>();
            if (CoreIntrinsics.SizeOf<T>() > destination.Length) return false;
            Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(destination), value);
            return true;
        }
    }
}
