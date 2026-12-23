// KeyValuePair<TKey,TValue>, DictionaryEntry, and CollectionCopyChecks (static KeyValuePair and CollectionExtensions come from upstream .NET 11 IL).
#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;

namespace CsharpcCoreLib
{
    [Shadows("System.Collections.Generic.KeyValuePair`2")]
    public struct KeyValuePairImpl<TKey, TValue>
    {
        private readonly TKey key;
        private readonly TValue value;

        public KeyValuePairImpl(TKey key, TValue value)
        {
            this.key = key;
            this.value = value;
        }

        public TKey Key => key;
        public TValue Value => value;

        public void Deconstruct(out TKey key, out TValue value)
        {
            key = this.key;
            value = this.value;
        }

        public override string ToString()
        {
            var s = new StringBuilder();
            s.Append('[');
            if (key != null) s.Append(key.ToString());
            s.Append(", ");
            if (value != null) s.Append(value.ToString());
            s.Append(']');
            return s.ToString();
        }
    }

    [Shadows("System.Collections.DictionaryEntry")]
    public struct DictionaryEntryImpl
    {
        private object _key;
        private object _value;

        public DictionaryEntryImpl(object key, object value)
        {
            _key = key;
            _value = value;
        }

        public object Key { get => _key; set => _key = value; }
        public object Value { get => _value; set => _value = value; }

        public void Deconstruct(out object key, out object value)
        {
            key = _key;
            value = _value;
        }

        public override string ToString()
        {
            var s = new StringBuilder();
            s.Append('[');
            if (_key != null) s.Append(_key.ToString());
            s.Append(", ");
            if (_value != null) s.Append(_value.ToString());
            s.Append(']');
            return s.ToString();
        }
    }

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
