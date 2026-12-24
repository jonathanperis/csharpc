// CollectionCopyChecks remains for ExceptionData (KeyValuePair, DictionaryEntry, and CollectionExtensions come from upstream .NET 11 IL).
#nullable disable
using System;

namespace CsharpcCoreLib
{
    /// <summary>ICollection.CopyTo(Array, int)'s argument checks, with .NET's exceptions (ExceptionData.cs).</summary>
    internal static class CollectionCopyChecks
    {
        internal static void Check(Array array, int index, int count)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (array.Rank != 1) throw new ArgumentException("Only single dimensional arrays are supported for the requested action.");
            if (array.GetLowerBound(0) != 0) throw new ArgumentException("The lower bound of target array must be zero.");
            if ((uint)index > (uint)array.Length) throw new ArgumentOutOfRangeException("index", "Non-negative number required.");
            if (array.Length - index < count) throw new ArgumentException("Destination array is not long enough to copy all the items in the collection. Check array index and length.");
        }
    }
}
