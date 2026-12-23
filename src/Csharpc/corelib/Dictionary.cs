// System.Collections.Generic.Dictionary<TKey,TValue> and KeyValuePair<TKey,TValue> — a port of .NET's
// buckets + entries + free-list design, so enumeration order matches .NET exactly (insertion order,
// with removed slots reused LIFO by later additions).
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

    [Shadows("System.Collections.Generic.KeyValuePair")]
    public static class KeyValuePairStatics
    {
        public static KeyValuePair<TKey, TValue> Create<TKey, TValue>(TKey key, TValue value) => new KeyValuePair<TKey, TValue>(key, value);
    }


    [Shadows("System.Collections.Generic.CollectionExtensions")]
    public static class CollectionExtensionsImpl
    {
        // AsReadOnly (#104): read-only wrappers over the list or dictionary, as .NET's (the wrapper's constructor rejects null).
        public static System.Collections.ObjectModel.ReadOnlyCollection<T> AsReadOnly<T>(IList<T> list) => new System.Collections.ObjectModel.ReadOnlyCollection<T>(list);

        public static System.Collections.ObjectModel.ReadOnlyDictionary<TKey, TValue> AsReadOnly<TKey, TValue>(IDictionary<TKey, TValue> dictionary) where TKey : notnull =>
            new System.Collections.ObjectModel.ReadOnlyDictionary<TKey, TValue>(dictionary);

        public static TValue GetValueOrDefault<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> dictionary, TKey key)
        {
            ArgumentNullException.ThrowIfNull(dictionary);
            return dictionary.TryGetValue(key, out TValue value) ? value : default(TValue);
        }

        public static TValue GetValueOrDefault<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> dictionary, TKey key, TValue defaultValue)
        {
            ArgumentNullException.ThrowIfNull(dictionary);
            return dictionary.TryGetValue(key, out TValue value) ? value : defaultValue;
        }

        public static void AddRange<T>(List<T> list, ReadOnlySpan<T> source)
        {
            if (list == null) throw new ArgumentNullException("list");
            if (source.Length == 0) return;
            list.EnsureCapacity(list.Count + source.Length);
            for (int i = 0; i < source.Length; i++) list.Add(source[i]);
        }

        public static bool TryAdd<TKey, TValue>(IDictionary<TKey, TValue> dictionary, TKey key, TValue value)
        {
            ArgumentNullException.ThrowIfNull(dictionary);
            if (dictionary.ContainsKey(key)) return false;
            dictionary.Add(key, value);
            return true;
        }

        public static bool Remove<TKey, TValue>(IDictionary<TKey, TValue> dictionary, TKey key, out TValue value)
        {
            ArgumentNullException.ThrowIfNull(dictionary);
            if (dictionary.TryGetValue(key, out value))
            {
                dictionary.Remove(key);
                return true;
            }
            value = default(TValue);
            return false;
        }
    }

    /// <summary>ICollection.CopyTo(Array, int)'s argument checks, with .NET's exceptions (Dictionary.cs).</summary>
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
