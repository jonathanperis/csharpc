// MemoryExtensions' ArraySegment<T> overloads (ArraySegment<T> itself is served from upstream .NET 11 IL).
// A default segment (null array) gives an empty span, like new Span<T>(null, 0, 0).
#nullable disable
using System;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.MemoryExtensions")]
    internal static class ArraySegmentMemoryExtensions
    {
        private static Span<T> MakeSpan<T>(T[] array, int start, int length) => array == null ? default : new Span<T>(array, start, length);
        private static Memory<T> MakeMemory<T>(T[] array, int start, int length) => array == null ? default : new Memory<T>(array, start, length);

        public static Span<T> AsSpan<T>(ArraySegment<T> segment) => MakeSpan(segment.Array, segment.Offset, segment.Count);

        public static Span<T> AsSpan<T>(ArraySegment<T> segment, int start)
        {
            if ((uint)start > (uint)segment.Count) throw new ArgumentOutOfRangeException("start");
            return MakeSpan(segment.Array, segment.Offset + start, segment.Count - start);
        }

        public static Span<T> AsSpan<T>(ArraySegment<T> segment, Index startIndex) => AsSpan(segment, startIndex.GetOffset(segment.Count));

        public static Span<T> AsSpan<T>(ArraySegment<T> segment, int start, int length)
        {
            if ((uint)start > (uint)segment.Count) throw new ArgumentOutOfRangeException("start");
            if ((uint)length > (uint)(segment.Count - start)) throw new ArgumentOutOfRangeException("length");
            return MakeSpan(segment.Array, segment.Offset + start, length);
        }

        public static Span<T> AsSpan<T>(ArraySegment<T> segment, Range range)
        {
            int start = range.Start.GetOffset(segment.Count);
            int end = range.End.GetOffset(segment.Count);
            if ((uint)end > (uint)segment.Count || (uint)start > (uint)end) throw new ArgumentOutOfRangeException("length");
            int length = end - start;
            return MakeSpan(segment.Array, segment.Offset + start, length);
        }

        public static Memory<T> AsMemory<T>(ArraySegment<T> segment) => MakeMemory(segment.Array, segment.Offset, segment.Count);

        public static Memory<T> AsMemory<T>(ArraySegment<T> segment, int start)
        {
            if ((uint)start > (uint)segment.Count) throw new ArgumentOutOfRangeException("start");
            return MakeMemory(segment.Array, segment.Offset + start, segment.Count - start);
        }

        public static Memory<T> AsMemory<T>(ArraySegment<T> segment, int start, int length)
        {
            if ((uint)start > (uint)segment.Count) throw new ArgumentOutOfRangeException("start");
            if ((uint)length > (uint)(segment.Count - start)) throw new ArgumentOutOfRangeException("length");
            return MakeMemory(segment.Array, segment.Offset + start, length);
        }
    }
}
