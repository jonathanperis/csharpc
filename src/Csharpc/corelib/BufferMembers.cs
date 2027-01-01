// System.Buffer.BlockCopy/ByteLength (byte offsets into arrays of primitives: System.Net.Http's and
// ASP.NET Core's WebUtilities buffers) and System.Threading.Tasks.TaskToAsyncResult (the APM wrappers
// Kestrel's and System.Net.Http's streams build BeginRead/EndRead from).
#nullable disable
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.Buffer")]
    internal static unsafe class BufferMembers
    {
        public static void BlockCopy(Array src, int srcOffset, Array dst, int dstOffset, int count)
        {
            ArgumentNullException.ThrowIfNull(src);
            ArgumentNullException.ThrowIfNull(dst);
            Span<byte> source = Bytes(src, "src");
            Span<byte> destination = src == dst ? source : Bytes(dst, "dst");
            ArgumentOutOfRangeException.ThrowIfNegative(srcOffset);
            ArgumentOutOfRangeException.ThrowIfNegative(dstOffset);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if ((ulong)source.Length < (ulong)srcOffset + (ulong)count || (ulong)destination.Length < (ulong)dstOffset + (ulong)count)
                throw new ArgumentException("Offset and length were out of bounds for the array or count is greater than the number of elements from index to the end of the source collection.");
            // Span.CopyTo handles overlapping ranges of one array, as Buffer.Memmove does.
            source.Slice(srcOffset, count).CopyTo(destination.Slice(dstOffset, count));
        }

        /// <summary>CoreLib's internal Buffer.Memmove&lt;T&gt;(ref T destination, ref T source, nuint elementCount): overlapping ranges are allowed (issue #191 part B).</summary>
        public static void Memmove<T>(ref T destination, ref T source, nuint elementCount)
        {
            if (elementCount <= (nuint)int.MaxValue)
            {
                System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref source, (int)elementCount)
                    .CopyTo(System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref destination, (int)elementCount));
                return;
            }
            MemmoveLarge(ref destination, ref source, elementCount);
        }

        private static void MemmoveLarge<T>(ref T destination, ref T source, nuint elementCount)
        {
            const nuint Chunk = 0x40000000;
            nuint byteOffset = (nuint)Unsafe.ByteOffset(ref source, ref destination);
            nuint totalBytes = checked(elementCount * (nuint)Unsafe.SizeOf<T>());
            if (byteOffset == 0) return;
            if (byteOffset < totalBytes)
            {
                nuint remaining = elementCount;
                while (remaining > 0)
                {
                    nuint take = remaining > Chunk ? Chunk : remaining;
                    remaining -= take;
                    System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref source, (nint)remaining), (int)take)
                        .CopyTo(System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, (nint)remaining), (int)take));
                }
            }
            else
            {
                nuint done = 0;
                while (done < elementCount)
                {
                    nuint take = elementCount - done;
                    if (take > Chunk) take = Chunk;
                    System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref source, (nint)done), (int)take)
                        .CopyTo(System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref Unsafe.Add(ref destination, (nint)done), (int)take));
                    done += take;
                }
            }
        }

        public static void MemoryCopy(void* source, void* destination, long destinationSizeInBytes, long sourceBytesToCopy)
        {
            if (sourceBytesToCopy > destinationSizeInBytes) throw new ArgumentOutOfRangeException("sourceBytesToCopy");
            Memmove(destination, source, checked((nuint)sourceBytesToCopy));
        }

        public static void MemoryCopy(void* source, void* destination, ulong destinationSizeInBytes, ulong sourceBytesToCopy)
        {
            if (sourceBytesToCopy > destinationSizeInBytes) throw new ArgumentOutOfRangeException("sourceBytesToCopy");
            Memmove(destination, source, checked((nuint)sourceBytesToCopy));
        }

        private static void Memmove(void* destination, void* source, nuint byteCount)
        {
            if (byteCount == 0) return;
            // (Unsafe.CopyBlockUnaligned lowers to an inline move for short copies; it takes a uint count)
            if (byteCount <= uint.MaxValue) System.Runtime.CompilerServices.Unsafe.CopyBlockUnaligned(destination, source, (uint)byteCount);
            else Libc.memmove(destination, source, byteCount);
        }

        public static int ByteLength(Array array)
        {
            ArgumentNullException.ThrowIfNull(array);
            return Bytes(array, "array").Length;
        }

        // The array's elements as bytes (csharpc's collector never moves objects, so the span stays valid).
        private static Span<byte> Bytes(Array array, string paramName)
        {
            switch (array)
            {
                case byte[] a: return a;
                case sbyte[] a: fixed (sbyte* p = a) return new Span<byte>(p, a.Length);
                case bool[] a: fixed (bool* p = a) return new Span<byte>(p, a.Length);
                case char[] a: fixed (char* p = a) return new Span<byte>(p, checked(a.Length * 2));
                case short[] a: fixed (short* p = a) return new Span<byte>(p, checked(a.Length * 2));
                case ushort[] a: fixed (ushort* p = a) return new Span<byte>(p, checked(a.Length * 2));
                case int[] a: fixed (int* p = a) return new Span<byte>(p, checked(a.Length * 4));
                case uint[] a: fixed (uint* p = a) return new Span<byte>(p, checked(a.Length * 4));
                case float[] a: fixed (float* p = a) return new Span<byte>(p, checked(a.Length * 4));
                case long[] a: fixed (long* p = a) return new Span<byte>(p, checked(a.Length * 8));
                case ulong[] a: fixed (ulong* p = a) return new Span<byte>(p, checked(a.Length * 8));
                case double[] a: fixed (double* p = a) return new Span<byte>(p, checked(a.Length * 8));
                case nint[] a: fixed (nint* p = a) return new Span<byte>(p, checked(a.Length * sizeof(nint)));
                case nuint[] a: fixed (nuint* p = a) return new Span<byte>(p, checked(a.Length * sizeof(nuint)));
                default:
                    if (array.Rank > 1)
                    {
                        int elemSize = PrimitiveSize(array.GetType().GetElementType());
                        if (elemSize > 0)
                            return new Span<byte>(Libc.csrt_array_data(CoreIntrinsics.ObjectToPointer(array)), checked(array.Length * elemSize));
                    }
                    throw new ArgumentException("Object must be an array of primitives.", paramName);
            }
        }

        private static int PrimitiveSize(Type t)
        {
            if (t == typeof(byte) || t == typeof(sbyte) || t == typeof(bool)) return 1;
            if (t == typeof(char) || t == typeof(short) || t == typeof(ushort)) return 2;
            if (t == typeof(int) || t == typeof(uint) || t == typeof(float)) return 4;
            if (t == typeof(long) || t == typeof(ulong) || t == typeof(double)) return 8;
            if (t == typeof(nint) || t == typeof(nuint)) return sizeof(nint);
            return 0;
        }
    }

    [Shadows("System.Threading.Tasks.TaskToAsyncResult")]
    public static class TaskToAsyncResultImpl
    {
        public static IAsyncResult Begin(Task task, AsyncCallback callback, object state)
        {
            ArgumentNullException.ThrowIfNull(task);
            return new TaskAsyncResult(task, state, callback);
        }

        public static void End(IAsyncResult asyncResult) => Unwrap(asyncResult).GetAwaiter().GetResult();

        public static TResult End<TResult>(IAsyncResult asyncResult) => Unwrap<TResult>(asyncResult).GetAwaiter().GetResult();

        public static Task Unwrap(IAsyncResult asyncResult)
        {
            ArgumentNullException.ThrowIfNull(asyncResult);
            if (!(asyncResult is TaskAsyncResult result)) throw new ArgumentException(null, "asyncResult");
            return result.Task;
        }

        public static Task<TResult> Unwrap<TResult>(IAsyncResult asyncResult)
        {
            if (Unwrap(asyncResult) is Task<TResult> task) return task;
            throw new ArgumentException(null, "asyncResult");
        }

        private sealed class TaskAsyncResult : IAsyncResult
        {
            internal readonly Task Task;
            private readonly object _state;

            internal TaskAsyncResult(Task task, object state, AsyncCallback callback)
            {
                Task = task;
                _state = state;
                if (task.IsCompleted)
                {
                    CompletedSynchronously = true;
                    callback?.Invoke(this);
                }
                else if (callback != null)
                    task.ContinueWith(_ => callback(this), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            public object AsyncState => _state;
            public bool CompletedSynchronously { get; }
            public bool IsCompleted => Task.IsCompleted;
            public WaitHandle AsyncWaitHandle => throw new NotSupportedException("IAsyncResult.AsyncWaitHandle of TaskToAsyncResult is not supported by csharpc yet.");
        }
    }
}
