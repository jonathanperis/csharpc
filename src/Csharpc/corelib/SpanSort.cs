// MemoryExtensions.Sort over spans: in-place via the corelib's introsort (SortHelper<T>), which also
// wraps what a comparison throws in InvalidOperationException as .NET's ArraySortHelper does.
#nullable disable
using System;
using System.Collections.Generic;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.MemoryExtensions")]
    internal static class MemoryExtensionsSort
    {
        public static void Sort<T>(Span<T> span) => SortHelper<T>.SortDefault(span);

        public static void Sort<T>(Span<T> span, Comparison<T> comparison)
        {
            if (comparison == null) throw new ArgumentNullException("comparison");
            SortHelper<T>.Sort(span, comparison);
        }

        // MemoryExtensions.Sort(keys, items): the items follow their keys (in-place introsort, so the order of
        // equal keys is as unspecified as in .NET; System.Text.Json sorts on a unique (key, index) pair).
        public static void Sort<TKey, TValue>(Span<TKey> keys, Span<TValue> items)
        {
            if (keys.Length != items.Length) throw new ArgumentException("Length of items must be at least the length of keys.", "items");
            SortHelper<TKey>.SortPairs(keys, items, null);
        }

        public static void Sort<T, TComparer>(Span<T> span, TComparer comparer) where TComparer : IComparer<T> =>
            SortHelper<T>.Sort(span, comparer);
    }
}
