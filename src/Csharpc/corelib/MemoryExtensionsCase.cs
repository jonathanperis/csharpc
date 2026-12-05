// MemoryExtensions.ToLowerInvariant / ToUpperInvariant(ReadOnlySpan<char>, Span<char>): the invariant case
// mapping into a destination span (X.509 name and curve-name handling in System.Security.Cryptography).
// .NET: -1 when the destination is too short, an ArgumentException for overlapping spans; the culture is not consulted.
#nullable disable
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.MemoryExtensions")]
    internal static class MemoryExtensionsCase
    {
        public static int ToLowerInvariant(ReadOnlySpan<char> source, Span<char> destination)
        {
            if (source.Overlaps(destination)) throw new InvalidOperationException("This operation is invalid on overlapping buffers.");
            if (destination.Length < source.Length) return -1;
            for (int i = 0; i < source.Length; i++) destination[i] = char.ToLowerInvariant(source[i]);
            return source.Length;
        }

        // CoreLib-internal MemoryExtensions members the framework's own IL calls (issue #191 part B).
        // char.IsWhiteSpace is true only for U+0009-U+000D, U+0020, U+0085, U+00A0 and characters from U+1680 on, so eight characters
        // at a time, a block with none of those (letters, digits, punctuation) is skipped without asking IsWhiteSpace about each one,
        // as CoreLib's SearchValues version skips it. Guid.ParseExact strips white space with this on every input: the per-character
        // calls were 1 200 instructions of a "X"-format parse (1.45x NativeAOT's time).
        public static int IndexOfAnyWhiteSpace(ReadOnlySpan<char> span)
        {
            int i = 0;
            if (Vector128.IsHardwareAccelerated && span.Length >= Vector128<ushort>.Count)
            {
                ref ushort start = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(span));
                Vector128<ushort> space = Vector128.Create((ushort)0x20), nel = Vector128.Create((ushort)0x85);
                Vector128<ushort> nbsp = Vector128.Create((ushort)0xA0), belowOgham = Vector128.Create((ushort)0x167F);
                for (; i <= span.Length - Vector128<ushort>.Count; i += Vector128<ushort>.Count)
                {
                    Vector128<ushort> v = Vector128.LoadUnsafe(ref start, (nuint)i);
                    Vector128<ushort> candidates = Vector128.LessThanOrEqual(v, space) | Vector128.Equals(v, nel) | Vector128.Equals(v, nbsp)
                        | Vector128.GreaterThan(v, belowOgham);
                    if (candidates == Vector128<ushort>.Zero) continue;
                    for (int j = i; j < i + Vector128<ushort>.Count; j++) if (char.IsWhiteSpace(span[j])) return j;
                }
            }
            for (; i < span.Length; i++) if (char.IsWhiteSpace(span[i])) return i;
            return -1;
        }

        /// <summary>The span without leading and trailing ASCII white space (the UTF-8 form of Trim: CoreLib's Number.SpanTrim over bytes).</summary>
        public static ReadOnlySpan<byte> TrimUtf8(ReadOnlySpan<byte> span)
        {
            int start = 0, end = span.Length;
            while (start < end && (span[start] == (byte)' ' || (span[start] >= (byte)'\t' && span[start] <= (byte)'\r'))) start++;
            while (end > start && (span[end - 1] == (byte)' ' || (span[end - 1] >= (byte)'\t' && span[end - 1] <= (byte)'\r'))) end--;
            return span.Slice(start, end - start);
        }

        public static int ToUpperInvariant(ReadOnlySpan<char> source, Span<char> destination)
        {
            if (source.Overlaps(destination)) throw new InvalidOperationException("This operation is invalid on overlapping buffers.");
            if (destination.Length < source.Length) return -1;
            for (int i = 0; i < source.Length; i++) destination[i] = char.ToUpperInvariant(source[i]);
            return source.Length;
        }
    }
}
