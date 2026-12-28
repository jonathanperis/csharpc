// Generic System.Array static members, in C# (sorting uses the .NET-faithful introsort in Core.cs).
// Hand-written intrinsics for the same members, if any, take priority (CoreLib.Map).
#nullable disable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.Array")]
    internal static class ArrayExtras
    {
        /// <summary>The largest length of any array (.NET's 0x7FFFFFC7, the same for every element type).</summary>
        public static int MaxLength => 0x7FFFFFC7;

        /// <summary>Array.GetEnumerator(): the array's own IEnumerable implementation.</summary>
        [ShadowInstance]
        public static System.Collections.IEnumerator GetEnumerator(Array array) => ((System.Collections.IEnumerable)array).GetEnumerator();

        public static System.Collections.ObjectModel.ReadOnlyCollection<T> AsReadOnly<T>(T[] array)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            return new System.Collections.ObjectModel.ReadOnlyCollection<T>(array);
        }

        public static void Sort<T>(T[] array)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            SortHelper<T>.SortDefault(array, 0, array.Length);
        }

        public static void Sort<T>(T[] array, Comparison<T> comparison)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (comparison == null) ThrowHelper.ArgumentNull("comparison");
            SortHelper<T>.Sort(array, 0, array.Length, comparison);
        }

        public static void Sort<T>(T[] array, IComparer<T> comparer)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            SortHelper<T>.Sort(array, 0, array.Length, comparer);
        }

        public static void Sort<T>(T[] array, int index, int length)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            ArrayChecks.IndexLength(array.Length, index, length);
            SortHelper<T>.Sort(array, index, length, (IComparer<T>)null);
        }

        public static void Sort<T>(T[] array, int index, int length, IComparer<T> comparer)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            ArrayChecks.IndexLength(array.Length, index, length);
            SortHelper<T>.Sort(array, index, length, comparer);
        }

        public static void Sort<TKey, TValue>(TKey[] keys, TValue[] items)
        {
            if (keys == null) ThrowHelper.ArgumentNull("keys");
            Sort(keys, items, 0, keys.Length, null);
        }

        public static void Sort<TKey, TValue>(TKey[] keys, TValue[] items, IComparer<TKey> comparer)
        {
            if (keys == null) ThrowHelper.ArgumentNull("keys");
            Sort(keys, items, 0, keys.Length, comparer);
        }

        public static void Sort<TKey, TValue>(TKey[] keys, TValue[] items, int index, int length) => Sort(keys, items, index, length, null);

        public static void Sort<TKey, TValue>(TKey[] keys, TValue[] items, int index, int length, IComparer<TKey> comparer)
        {
            if (keys == null) ThrowHelper.ArgumentNull("keys");
            if (index < 0 || length < 0) ThrowHelper.ArgumentOutOfRange(length < 0 ? "length" : "index", "Non-negative number required.");
            if ((long)index + length > keys.Length || (items != null && (long)index + length > items.Length))
                throw new ArgumentException("Offset and length were out of bounds for the array or count is greater than the number of elements from index to the end of the source collection.");
            if (length <= 1) return;
            if (items == null)
            {
                SortHelper<TKey>.Sort(keys, index, length, comparer);
                return;
            }
            // Sorts items along with keys in-place using the same introsort.
            SortHelper<TKey>.SortPairs(
                MemoryMarshal.CreateSpan(ref MemoryMarshal.GetArrayDataReference(keys), keys.Length).Slice(index, length),
                MemoryMarshal.CreateSpan(ref MemoryMarshal.GetArrayDataReference(items), items.Length).Slice(index, length),
                comparer);
        }

        public static void Reverse<T>(T[] array)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            Reverse(array, 0, array.Length);
        }

        public static void Reverse<T>(T[] array, int index, int length)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (index < 0) ThrowHelper.ArgumentOutOfRange("index", "Non-negative number required.");
            if (length < 0) ThrowHelper.ArgumentOutOfRange("length", "Non-negative number required.");
            if ((long)index + length > array.Length) ThrowHelper.Argument(ArrayChecks.InvalidOffLen);
            int i = index, j = index + length - 1;
            while (i < j) { T t = array[i]; array[i] = array[j]; array[j] = t; i++; j--; }
        }

        public static int IndexOf<T>(T[] array, T value)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            return IndexOf(array, value, 0, array.Length);
        }

        public static int IndexOf<T>(T[] array, T value, int startIndex)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            return IndexOf(array, value, startIndex, array.Length - startIndex);
        }

        public static int IndexOf<T>(T[] array, T value, int startIndex, int count)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            ArrayChecks.StartIndexCount(array.Length, startIndex, count);
            if (CoreIntrinsics.IsBitwiseEquatable<T>())
            {
                // Integers, chars, enums: the runtime's vectorized search for the bits (what EqualityComparer<T>.Default would answer).
                int found = RuntimeSpans.IndexOfBitwise(new ReadOnlySpan<T>(array, startIndex, count), value);
                return found < 0 ? -1 : startIndex + found;
            }
            for (int i = startIndex; i < startIndex + count; i++)
                if (CoreIntrinsics.AreEqual(array[i], value)) return i;
            return -1;
        }

        public static int LastIndexOf<T>(T[] array, T value)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (CoreIntrinsics.IsBitwiseEquatable<T>())
                return RuntimeSpans.LastIndexOfBitwise(new ReadOnlySpan<T>(array), value);
            for (int i = array.Length - 1; i >= 0; i--)
                if (CoreIntrinsics.AreEqual(array[i], value)) return i;
            return -1;
        }

        public static int LastIndexOf<T>(T[] array, T value, int startIndex)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            return LastIndexOf(array, value, startIndex, array.Length == 0 ? 0 : startIndex + 1);
        }

        // .NET's argument checks: the range is [startIndex - count + 1, startIndex], searched backwards.
        public static int LastIndexOf<T>(T[] array, T value, int startIndex, int count)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            const string IndexMustBeLess = "Index was out of range. Must be non-negative and less than the size of the collection.";
            const string BadCount = "Count must be positive and count must refer to a location within the string/array/collection.";
            if (array.Length == 0)
            {
                if (startIndex != -1 && startIndex != 0) ThrowHelper.ArgumentOutOfRange("startIndex", IndexMustBeLess);
                if (count != 0) ThrowHelper.ArgumentOutOfRange("count", BadCount);
                return -1;
            }
            if ((uint)startIndex >= (uint)array.Length) ThrowHelper.ArgumentOutOfRange("startIndex", IndexMustBeLess);
            if (count < 0 || startIndex - count + 1 < 0) ThrowHelper.ArgumentOutOfRange("count", BadCount);
            if (count == 0) return -1;
            if (CoreIntrinsics.IsBitwiseEquatable<T>())
            {
                int start = startIndex - count + 1;
                int found = RuntimeSpans.LastIndexOfBitwise(new ReadOnlySpan<T>(array, start, count), value);
                return found < 0 ? -1 : start + found;
            }
            for (int i = startIndex; i > startIndex - count; i--)
                if (CoreIntrinsics.AreEqual(array[i], value)) return i;
            return -1;
        }

        public static void Resize<T>(ref T[] array, int newSize)
        {
            if (newSize < 0) ThrowHelper.ArgumentOutOfRange("newSize", "Non-negative number required.");
            T[] larray = array;
            if (larray == null) { array = new T[newSize]; return; }
            if (larray.Length != newSize)
            {
                T[] newArray = new T[newSize];
                int n = Math.Min(larray.Length, newSize);
                Array.Copy(larray, newArray, n);
                array = newArray;
            }
        }

        public static void Fill<T>(T[] array, T value)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (typeof(T).IsValueType || array.GetType() == typeof(T[]))
                new Span<T>(array).Fill(value);
            else
                for (int i = 0; i < array.Length; i++) array[i] = value;
        }

        public static void Fill<T>(T[] array, T value, int startIndex, int count)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            ArrayChecks.StartIndexCount(array.Length, startIndex, count);
            if (typeof(T).IsValueType || array.GetType() == typeof(T[]))
                new Span<T>(array, startIndex, count).Fill(value);
            else
                for (int i = startIndex; i < startIndex + count; i++) array[i] = value;
        }

        // One instance per element type, as .NET's (ReferenceEquals(Array.Empty<T>(), Array.Empty<T>()) holds).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T[] Empty<T>() => CoreIntrinsics.EmptyArray<T>();

        public static bool Exists<T>(T[] array, Predicate<T> match) => FindIndex(array, match) != -1;

        public static T Find<T>(T[] array, Predicate<T> match)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (match == null) ThrowHelper.ArgumentNull("match");
            for (int i = 0; i < array.Length; i++) if (match(array[i])) return array[i];
            return default(T);
        }

        public static T FindLast<T>(T[] array, Predicate<T> match)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (match == null) ThrowHelper.ArgumentNull("match");
            for (int i = array.Length - 1; i >= 0; i--) if (match(array[i])) return array[i];
            return default(T);
        }

        public static T[] FindAll<T>(T[] array, Predicate<T> match)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (match == null) ThrowHelper.ArgumentNull("match");
            var list = new List<T>();
            for (int i = 0; i < array.Length; i++) if (match(array[i])) list.Add(array[i]);
            return list.ToArray();
        }

        public static int FindIndex<T>(T[] array, Predicate<T> match)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (match == null) ThrowHelper.ArgumentNull("match");
            for (int i = 0; i < array.Length; i++) if (match(array[i])) return i;
            return -1;
        }

        public static int FindIndex<T>(T[] array, int startIndex, Predicate<T> match)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            return FindIndex(array, startIndex, array.Length - startIndex, match);
        }

        public static int FindIndex<T>(T[] array, int startIndex, int count, Predicate<T> match)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if ((uint)startIndex > (uint)array.Length)
                throw new ArgumentOutOfRangeException("startIndex", "Index was out of range. Must be non-negative and less than the size of the collection.");
            if (count < 0 || startIndex > array.Length - count)
                throw new ArgumentOutOfRangeException("count", "Count must be positive and count must refer to a location within the string/array/collection.");
            if (match == null) ThrowHelper.ArgumentNull("match");
            int endIndex = startIndex + count;
            for (int i = startIndex; i < endIndex; i++) if (match(array[i])) return i;
            return -1;
        }

        public static int FindLastIndex<T>(T[] array, Predicate<T> match)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (match == null) ThrowHelper.ArgumentNull("match");
            for (int i = array.Length - 1; i >= 0; i--) if (match(array[i])) return i;
            return -1;
        }

        public static bool TrueForAll<T>(T[] array, Predicate<T> match)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (match == null) ThrowHelper.ArgumentNull("match");
            for (int i = 0; i < array.Length; i++) if (!match(array[i])) return false;
            return true;
        }

        public static TOutput[] ConvertAll<TInput, TOutput>(TInput[] array, Converter<TInput, TOutput> converter)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (converter == null) ThrowHelper.ArgumentNull("converter");
            var result = new TOutput[array.Length];
            for (int i = 0; i < array.Length; i++) result[i] = converter(array[i]);
            return result;
        }

        public static void ForEach<T>(T[] array, Action<T> action)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (action == null) ThrowHelper.ArgumentNull("action");
            for (int i = 0; i < array.Length; i++) action(array[i]);
        }

        public static int BinarySearch<T>(T[] array, T value)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            return SortHelper<T>.BinarySearch(array, 0, array.Length, value, null);
        }

        public static int BinarySearch<T>(T[] array, T value, IComparer<T> comparer)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            return SortHelper<T>.BinarySearch(array, 0, array.Length, value, comparer);
        }

        public static int BinarySearch<T>(T[] array, int index, int length, T value) => BinarySearch(array, index, length, value, null);

        // Non-generic element access: reference-type arrays (including CreateInstance-synthesized T[])
        // go through the runtime; value-type elements still box through IList.
        [ShadowInstance]
        public static object GetValue(Array array, int index)
        {
            if (array.Rank != 1) throw new ArgumentException("Array was not a one-dimensional array.");
            try { return ReflectionRuntime.GetValue(array, index); }
            catch (NotSupportedException) { return ((System.Collections.IList)array)[index]; }
        }

        [ShadowInstance]
        public static void SetValue(Array array, object value, int index)
        {
            if (array.Rank != 1) throw new ArgumentException("Array was not a one-dimensional array.");
            // Reference-type elements: the runtime's assignability check and .NET's message
            // (ReflectionRuntime.SetValue); value-type elements unbox through the array's IList.
            try { ReflectionRuntime.SetValue(array, value, index); }
            catch (NotSupportedException) { ((System.Collections.IList)array)[index] = value; }
        }

        private static int MdFlatIndex(Array array, ReadOnlySpan<int> indices)
        {
            long flat = 0;
            for (int d = 0; d < indices.Length; d++)
            {
                int idx = indices[d];
                int len = array.GetLength(d);
                if ((uint)idx >= (uint)len) throw new IndexOutOfRangeException("Index was outside the bounds of the array.");
                flat = flat * len + idx;
            }
            return checked((int)flat);
        }

        private static int MdFlatIndex(Array array, int index1, int index2)
        {
            int len0 = array.GetLength(0);
            if ((uint)index1 >= (uint)len0) throw new IndexOutOfRangeException("Index was outside the bounds of the array.");
            int len1 = array.GetLength(1);
            if ((uint)index2 >= (uint)len1) throw new IndexOutOfRangeException("Index was outside the bounds of the array.");
            return checked((int)((long)index1 * len1 + index2));
        }

        private static int MdFlatIndex(Array array, int index1, int index2, int index3)
        {
            int len0 = array.GetLength(0);
            if ((uint)index1 >= (uint)len0) throw new IndexOutOfRangeException("Index was outside the bounds of the array.");
            int len1 = array.GetLength(1);
            if ((uint)index2 >= (uint)len1) throw new IndexOutOfRangeException("Index was outside the bounds of the array.");
            int len2 = array.GetLength(2);
            if ((uint)index3 >= (uint)len2) throw new IndexOutOfRangeException("Index was outside the bounds of the array.");
            return checked((int)(((long)index1 * len1 + index2) * len2 + index3));
        }

        [ShadowInstance]
        public static object GetValue(Array array, int index1, int index2)
        {
            if (array.Rank != 2) throw new ArgumentException("Array was not a two-dimensional array.");
            return ReflectionRuntime.GetValueFlat(array, MdFlatIndex(array, index1, index2));
        }

        [ShadowInstance]
        public static object GetValue(Array array, int index1, int index2, int index3)
        {
            if (array.Rank != 3) throw new ArgumentException("Array was not a three-dimensional array.");
            return ReflectionRuntime.GetValueFlat(array, MdFlatIndex(array, index1, index2, index3));
        }

        [ShadowInstance]
        public static object GetValue(Array array, int[] indices)
        {
            if (indices == null) throw new ArgumentNullException("indices");
            if (array.Rank != indices.Length) throw new ArgumentException("Indices length does not match the array rank.");
            if (indices.Length == 1) return GetValue(array, indices[0]);
            return ReflectionRuntime.GetValueFlat(array, MdFlatIndex(array, indices.AsSpan()));
        }

        [ShadowInstance]
        public static void SetValue(Array array, object value, int index1, int index2)
        {
            if (array.Rank != 2) throw new ArgumentException("Array was not a two-dimensional array.");
            ReflectionRuntime.SetValueFlat(array, value, MdFlatIndex(array, index1, index2));
        }

        [ShadowInstance]
        public static void SetValue(Array array, object value, int index1, int index2, int index3)
        {
            if (array.Rank != 3) throw new ArgumentException("Array was not a three-dimensional array.");
            ReflectionRuntime.SetValueFlat(array, value, MdFlatIndex(array, index1, index2, index3));
        }

        [ShadowInstance]
        public static void SetValue(Array array, object value, int[] indices)
        {
            if (indices == null) throw new ArgumentNullException("indices");
            if (array.Rank != indices.Length) throw new ArgumentException("Indices length does not match the array rank.");
            if (indices.Length == 1) { SetValue(array, value, indices[0]); return; }
            ReflectionRuntime.SetValueFlat(array, value, MdFlatIndex(array, indices.AsSpan()));
        }

        /// <summary>A new array of `arrayType` (closed world: a type csharpc emitted, e.g. through typeof(X[])).</summary>
        public static Array CreateInstanceFromArrayType(Type arrayType, int length)
        {
            ArgumentNullException.ThrowIfNull(arrayType);
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            switch (CoreIntrinsics.csrt_array_type_kind(arrayType))
            {
                case 1:
                    if (arrayType.IsArray)
                    {
                        if (!arrayType.IsSZArray)
                            throw new ArgumentException("Only single dimensional arrays are supported for the requested action.", "arrayType");
                        throw new NotSupportedException($"Array.CreateInstanceFromArrayType of '{arrayType}' is not supported by csharpc yet.");
                    }
                    throw new ArgumentException("Must be an array type.", "arrayType");
                case 2: throw new ArgumentException("Only single dimensional arrays are supported for the requested action.", "arrayType");
            }
            return CoreIntrinsics.csrt_array_new_of_type(arrayType, length);
        }

        /// <summary>
        /// Array.CreateInstanceFromArrayType(Type, params int[] lengths) (#104), with .NET's checks and messages: one length per dimension,
        /// none negative. A one-dimensional array type is created as above; a rectangular one from a run-time Type is not supported yet.
        /// </summary>
        public static Array CreateInstanceFromArrayType(Type arrayType, int[] lengths)
        {
            ArgumentNullException.ThrowIfNull(arrayType);
            ArgumentNullException.ThrowIfNull(lengths);
            if (!arrayType.IsArray) throw new ArgumentException("Must be an array type.", "arrayType");
            if (arrayType.GetArrayRank() != lengths.Length) throw new ArgumentException("Indices length does not match the array rank.");
            for (int i = 0; i < lengths.Length; i++)
                if (lengths[i] < 0) throw new ArgumentOutOfRangeException("lengths[" + i + "]", "Non-negative number required.");
            if (lengths.Length != 1)
                throw new NotSupportedException("Array.CreateInstanceFromArrayType of a multi-dimensional array type is not supported by csharpc yet.");
            return CreateInstanceFromArrayType(arrayType, lengths[0]);
        }

        /// <summary>Array.Sort(Array, IComparer) of a one-dimensional array: delegates to the range overload so object[] sorts in-place.</summary>
        public static void Sort(Array array, System.Collections.IComparer comparer)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (array.Rank != 1) throw new RankException("Only single dimension arrays are supported here.");
            Sort(array, 0, array.Length, comparer);
        }

        /// <summary>
        /// Array.Sort(Array, int, int, IComparer) for an element type known only at run time (ArrayList.Sort's object[], #372): .NET's
        /// checks in its order, then the range sorted as objects (the same introsort, so equal elements end where .NET puts them).
        /// </summary>
        public static void Sort(Array keys, int index, int length, System.Collections.IComparer comparer)
        {
            if (keys == null) ThrowHelper.ArgumentNull("keys");
            if (keys.Rank != 1) throw new RankException("Only single dimension arrays are supported here.");
            if (index < 0) throw new ArgumentOutOfRangeException("index", "Non-negative number required.");
            if (length < 0) throw new ArgumentOutOfRangeException("length", "Non-negative number required.");
            if (keys.Length - index < length)
                throw new ArgumentException("Offset and length were out of bounds for the array or count is greater than the number of elements from index to the end of the source collection.");
            if (length <= 1) return;
            comparer ??= System.Collections.Comparer.Default;
            if (keys is object[] objects)
            {
                SortHelper<object>.Sort(objects, index, length, new ComparerAdapter(comparer));
                return;
            }
            var items = new object[length];
            for (int i = 0; i < length; i++) items[i] = keys.GetValue(index + i);
            SortHelper<object>.Sort(items, 0, length, new ComparerAdapter(comparer));
            for (int i = 0; i < length; i++) keys.SetValue(items[i], index + i);
        }

        /// <summary>
        /// Array.IndexOf(Array, object, int, int) for an element type known only at run time (ArrayList.IndexOf, #372). .NET's checks in
        /// its order; then the first element in the range for which element.Equals(value) holds (or that is null when value is), which
        /// is what each of .NET's paths (object[], the primitive fast paths, GetValue) computes.
        /// </summary>
        public static int IndexOf(Array array, object value, int startIndex, int count)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (array.Rank != 1) throw new RankException("Only single dimension arrays are supported here.");
            if (startIndex < 0 || startIndex > array.Length)
                throw new ArgumentOutOfRangeException("startIndex", "Index was out of range. Must be non-negative and less than or equal to the size of the collection.");
            if (count < 0 || count > array.Length - startIndex)
                throw new ArgumentOutOfRangeException("count", "Count must be positive and count must refer to a location within the string/array/collection.");
            int end = startIndex + count;
            for (int i = startIndex; i < end; i++)
                if (ElementMatches(array, i, value)) return i;
            return -1;
        }

        public static int IndexOf(Array array, object value) => IndexOf(array, value, 0, array == null ? 0 : array.Length);

        public static int IndexOf(Array array, object value, int startIndex) => IndexOf(array, value, startIndex, array == null ? 0 : array.Length - startIndex);

        /// <summary>Array.LastIndexOf(Array, object, int, int): .NET's checks in its order (the empty array first), then the range from the end.</summary>
        public static int LastIndexOf(Array array, object value, int startIndex, int count)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (array.Length == 0) return -1;
            if (startIndex < 0 || startIndex >= array.Length)
                throw new ArgumentOutOfRangeException("startIndex", "Index was out of range. Must be non-negative and less than the size of the collection.");
            if (count < 0)
                throw new ArgumentOutOfRangeException("count", "Count must be positive and count must refer to a location within the string/array/collection.");
            if (count > startIndex + 1) throw new ArgumentOutOfRangeException("endIndex", "endIndex cannot be greater than startIndex.");
            if (array.Rank != 1) throw new RankException("Only single dimension arrays are supported here.");
            int end = startIndex - count + 1;
            for (int i = startIndex; i >= end; i--)
                if (ElementMatches(array, i, value)) return i;
            return -1;
        }

        public static int LastIndexOf(Array array, object value) => LastIndexOf(array, value, array == null ? 0 : array.Length - 1, array == null ? 0 : array.Length);

        public static int LastIndexOf(Array array, object value, int startIndex) => LastIndexOf(array, value, startIndex, startIndex + 1);

        private static bool ElementMatches(Array array, int index, object value)
        {
            object element = array is object[] objects ? objects[index] : array.GetValue(index);
            return element == null ? value == null : element.Equals(value);
        }

        private sealed class ComparerAdapter : IComparer<object>
        {
            private readonly System.Collections.IComparer _comparer;
            public ComparerAdapter(System.Collections.IComparer comparer) => _comparer = comparer;
            public int Compare(object x, object y) => _comparer.Compare(x, y);
        }

        public static int BinarySearch(Array array, object value) => BinarySearch(array, value, null);

        public static int BinarySearch(Array array, object value, System.Collections.IComparer comparer)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            return BinarySearch(array, 0, array.Length, value, comparer);
        }

        public static int BinarySearch(Array array, int index, int length, object value) => BinarySearch(array, index, length, value, null);

        public static int BinarySearch(Array array, int index, int length, object value, System.Collections.IComparer comparer)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            if (array.Rank != 1) throw new RankException("Only single dimension arrays are supported here.");
            if (index < 0 || length < 0) throw new ArgumentOutOfRangeException(index < 0 ? "index" : "length", "Non-negative number required.");
            if (array.Length - index < length)
                throw new ArgumentException("Offset and length were out of bounds for the array or count is greater than the number of elements from index to the end of the source collection.");
            comparer ??= System.Collections.Comparer.Default;
            var list = (System.Collections.IList)array;
            int lo = index, hi = index + length - 1;
            while (lo <= hi)
            {
                int i = lo + ((hi - lo) >> 1);
                int c;
                try { c = comparer.Compare(list[i], value); }
                catch (Exception e) { throw new InvalidOperationException("Failed to compare two elements in the array.", e); }
                if (c == 0) return i;
                if (c < 0) lo = i + 1;
                else hi = i - 1;
            }
            return ~lo;
        }

        public static int BinarySearch<T>(T[] array, int index, int length, T value, IComparer<T> comparer)
        {
            if (array == null) ThrowHelper.ArgumentNull("array");
            ArrayChecks.IndexLength(array.Length, index, length);
            return SortHelper<T>.BinarySearch(array, index, length, value, comparer);
        }
    }

    /// <summary>
    /// Argument validation of the non-generic Array.Copy overloads, in .NET's order and with its
    /// exact exceptions (the element copy itself is an intrinsic over csrt_array_copy).
    /// </summary>
    internal static class ArrayChecks
    {
        /// <summary>`span is "text"`: the chars equal the constant's.</summary>
        public static bool SpanEqualsString(ReadOnlySpan<char> span, string value)
        {
            if (span.Length != value.Length) return false;
            for (int i = 0; i < span.Length; i++)
                if (span[i] != value[i]) return false;
            return true;
        }

        /// <summary>T[].Clone(): a shallow copy.</summary>
        public static T[] CloneArray<T>(T[] array)
        {
            if (array == null) throw new NullReferenceException();
            T[] copy = new T[array.Length];
            Array.Copy(array, copy, array.Length);
            return copy;
        }

        public const string InvalidOffLen =
            "Offset and length were out of bounds for the array or count is greater than the number of elements from index to the end of the source collection.";

        /// <summary>(index, length) ranges of Sort/BinarySearch: blames index first, like .NET.</summary>
        public static void IndexLength(int arrayLength, int index, int length)
        {
            if (index < 0 || length < 0) ThrowHelper.ArgumentOutOfRange(index < 0 ? "index" : "length", "Non-negative number required.");
            if (arrayLength - index < length) ThrowHelper.Argument(InvalidOffLen);
        }

        /// <summary>(startIndex, count) ranges of IndexOf/Fill.</summary>
        public static void StartIndexCount(int arrayLength, int startIndex, int count)
        {
            if ((uint)startIndex > (uint)arrayLength)
                ThrowHelper.ArgumentOutOfRange("startIndex", "Index was out of range. Must be non-negative and less than or equal to the size of the collection.");
            if ((uint)count > (uint)(arrayLength - startIndex))
                ThrowHelper.ArgumentOutOfRange("count", "Count must be positive and count must refer to a location within the string/array/collection.");
        }

        /// <summary>
        /// Array.Copy(T[], ..., Array, ...) where the destination's element type is only known at run time
        /// (ICollection.CopyTo implementations): same element type, or object[] (elements boxed).
        /// </summary>
        // Array.Copy's element conversions (#365; BclValueTypes.ConvertingArrayCopy checked the arguments and chose the kind).
        // The arrays' runtime element types decide, as Array.CopyImpl's CanAssignArrayType does: a covariant destination (an object[]
        // that is a string[]) or source (an object[] that is a string[]) the elements cannot go to throws before anything is copied.
        // The static element types are the type arguments; only a covariant array (its runtime type differs) needs the reflection check.
        public static void CopyBoxing<T, TDestination>(T[] source, long sourceIndex, object[] destination, long destinationIndex, long length)
        {
            if (destination.GetType() != typeof(TDestination[])
                && !AcceptsElement(destination.GetType().GetElementType(), typeof(T)))
                ThrowArrayTypeMismatch();
            for (long i = 0; i < length; i++) destination[destinationIndex + i] = CoreIntrinsics.Box(source[sourceIndex + i]);
        }

        private const string InvalidCastCopy = "At least one element in the source array could not be cast down to the destination array type.";

        public static void CopyUnboxing<TSource, T>(object[] source, long sourceIndex, T[] destination, long destinationIndex, long length)
        {
            if (source.GetType() != typeof(TSource[])
                && !AcceptsElement(source.GetType().GetElementType(), typeof(T)))
                ThrowArrayTypeMismatch();
            for (long i = 0; i < length; i++)
            {
                object o = source[sourceIndex + i];
                // Array.CopyImpl unboxes the exact type only; a null element is a Nullable<T>'s null, else the copy stops here.
                if (o is T value) destination[destinationIndex + i] = value;
                else if (o == null && default(T) == null) destination[destinationIndex + i] = default;
                else throw new InvalidCastException(InvalidCastCopy);
            }
        }

        // Whether a reference array of `element` and a value-type array of `valueType` can be copied into each other (CanAssignArrayType):
        // the value type is assignable to the element type. Nullable<T> is assignable only to its base classes, object and ValueType: it
        // implements none of T's interfaces (an int?[] doesn't copy to an IComparable[]), unlike C#'s boxing conversion.
        internal static bool AcceptsElement(Type element, Type valueType) =>
            Nullable.GetUnderlyingType(valueType) != null ? element == typeof(object) || element == typeof(ValueType) : element.IsAssignableFrom(valueType);

        public static void ThrowArrayTypeMismatch() =>
            throw new ArrayTypeMismatchException("Source array type cannot be assigned to destination array type.");

        private static void CopyLongBounds(long sourceIndex, long destinationIndex, long length)
        {
            if (sourceIndex > int.MaxValue || sourceIndex < int.MinValue)
                throw new ArgumentOutOfRangeException("sourceIndex", "Arrays larger than 2GB are not supported.");
            if (destinationIndex > int.MaxValue || destinationIndex < int.MinValue)
                throw new ArgumentOutOfRangeException("destinationIndex", "Arrays larger than 2GB are not supported.");
            if (length > int.MaxValue || length < int.MinValue)
                throw new ArgumentOutOfRangeException("length", "Arrays larger than 2GB are not supported.");
        }

        public static void CopyToUntyped<T>(T[] source, long sourceIndex, Array destination, long destinationIndex, long length, bool longLength)
        {
            if (longLength) CopyLongBounds(sourceIndex, destinationIndex, length);
            if (source != null && destination != null && source.Rank != destination.Rank)
                throw new RankException("The specified arrays must have the same number of dimensions.");
            Copy(source, sourceIndex, destination, destinationIndex, length, false);
            if (!CoreIntrinsics.IsValueType<T>())
            {
                if (destination is object[])
                {
                    CoreIntrinsics.csrt_array_copy_checked(source, sourceIndex, destination, destinationIndex, length, null);
                    return;
                }
                if (CoreIntrinsics.csrt_array_copy_untyped(source, sourceIndex, destination, destinationIndex, length) == 0) return;
                throw new NotSupportedException("csharpc: Array.Copy unboxing into an untyped non-primitive value-type array is not supported yet.");
            }
            if (destination is object[] objects)
            {
                if (!CoreIntrinsics.ArrayAcceptsValueType<T>(destination)) ThrowArrayTypeMismatch();
                int from = (int)sourceIndex, to = (int)destinationIndex, count = (int)length;
                for (int i = 0; i < count; i++) objects[to + i] = CoreIntrinsics.Box(source[from + i]);
                return;
            }
            if (CoreIntrinsics.csrt_array_copy_untyped(source, sourceIndex, destination, destinationIndex, length) == 0) return;
            throw new NotSupportedException("csharpc: Array.Copy into an array of another element type is not supported yet.");
        }

        public static void CopyFromUntyped<T>(Array source, long sourceIndex, T[] destination, long destinationIndex, long length, bool longLength)
        {
            if (longLength) CopyLongBounds(sourceIndex, destinationIndex, length);
            if (source != null && destination != null && source.Rank != destination.Rank)
                throw new RankException("The specified arrays must have the same number of dimensions.");
            Copy(source, sourceIndex, destination, destinationIndex, length, false);
            if (CoreIntrinsics.IsValueType<T>() && source is object[] objects)
            {
                if (!CoreIntrinsics.ArrayAcceptsValueType<T>(source)) ThrowArrayTypeMismatch();
                int from = (int)sourceIndex, to = (int)destinationIndex, count = (int)length;
                for (int i = 0; i < count; i++)
                {
                    object o = objects[from + i];
                    if (o is T value) destination[to + i] = value;
                    else if (o == null && default(T) == null) destination[to + i] = default;
                    else throw new InvalidCastException(InvalidCastCopy);
                }
                return;
            }
            int mode = CoreIntrinsics.csrt_array_copy_untyped(source, sourceIndex, destination, destinationIndex, length);
            if (mode == 0) return;
            if (mode == 1) { CopyUntypedBox(source, sourceIndex, destination, destinationIndex, length); return; }
            throw new NotSupportedException("csharpc: Array.Copy from this array type is not supported yet.");
        }

        public static void CopyUntyped(Array source, long sourceIndex, Array destination, long destinationIndex, long length, bool longLength)
        {
            if (longLength) CopyLongBounds(sourceIndex, destinationIndex, length);
            if (source != null && destination != null && source.Rank != destination.Rank)
                throw new RankException("The specified arrays must have the same number of dimensions.");
            Copy(source, sourceIndex, destination, destinationIndex, length, false);
            int mode = CoreIntrinsics.csrt_array_copy_untyped(source, sourceIndex, destination, destinationIndex, length);
            if (mode == 0) return;
            if (mode == 1) { CopyUntypedBox(source, sourceIndex, destination, destinationIndex, length); return; }
            if (mode == 2) { CopyUntypedUnbox(source, sourceIndex, destination, destinationIndex, length); return; }
            throw new NotSupportedException("csharpc: Array.Copy between multi-dimensional arrays of different element types is not supported yet.");
        }

        private static void CopyUntypedBox(Array source, long sourceIndex, Array destination, long destinationIndex, long length)
        {
            Type srcElem = source.GetType().GetElementType();
            Type dstElem = destination.GetType().GetElementType();
            if (srcElem != null && dstElem != null && !AcceptsElement(dstElem, srcElem))
                ThrowArrayTypeMismatch();
            var srcList = (System.Collections.IList)source;
            var dstObjs = (object[])destination;
            int from = (int)sourceIndex, to = (int)destinationIndex, count = (int)length;
            for (int i = 0; i < count; i++) dstObjs[to + i] = srcList[from + i];
        }

        private static void CopyUntypedUnbox(Array source, long sourceIndex, Array destination, long destinationIndex, long length)
        {
            Type srcElem = source.GetType().GetElementType();
            Type dstElem = destination.GetType().GetElementType();
            if (srcElem != null && dstElem != null && !AcceptsElement(srcElem, dstElem))
                ThrowArrayTypeMismatch();
            Type expected = dstElem == null ? null : (Nullable.GetUnderlyingType(dstElem) ?? dstElem);
            bool nullable = expected != dstElem;
            var srcObjs = (object[])source;
            var dstList = (System.Collections.IList)destination;
            int from = (int)sourceIndex, to = (int)destinationIndex, count = (int)length;
            for (int i = 0; i < count; i++)
            {
                object o = srcObjs[from + i];
                if (o == null)
                {
                    if (!nullable) throw new InvalidCastException(InvalidCastCopy);
                    dstList[to + i] = null;
                }
                else if (expected != null && o.GetType() != expected)
                    throw new InvalidCastException(InvalidCastCopy);
                else
                {
                    try { dstList[to + i] = o; }
                    catch (InvalidCastException) { throw new InvalidCastException(InvalidCastCopy); }
                }
            }
        }

        public static void CopyBoxingChecked<T>(T[] source, long sourceIndex, object[] destination, long destinationIndex, long length)
        {
            if (!AcceptsElement(destination.GetType().GetElementType(), typeof(T)))
                ThrowArrayTypeMismatch();
            for (long i = 0; i < length; i++) destination[destinationIndex + i] = CoreIntrinsics.Box(source[sourceIndex + i]);
        }

        public static void CopyUnboxingChecked<T>(object[] source, long sourceIndex, T[] destination, long destinationIndex, long length)
        {
            if (!AcceptsElement(source.GetType().GetElementType(), typeof(T)))
                ThrowArrayTypeMismatch();
            for (long i = 0; i < length; i++)
            {
                object o = source[sourceIndex + i];
                if (o is T value) destination[destinationIndex + i] = value;
                else if (o == null && default(T) == null) destination[destinationIndex + i] = default;
                else throw new InvalidCastException(InvalidCastCopy);
            }
        }

        public static void CopyToUntypedRef(Array source, long sourceIndex, Array destination, long destinationIndex, long length, bool longLength)
        {
            Copy(source, sourceIndex, destination, destinationIndex, length, longLength);
            if (destination is object[])
            {
                CoreIntrinsics.csrt_array_copy_checked(source, sourceIndex, destination, destinationIndex, length, null);
                return;
            }
            if (destination.Rank == 1 && !AcceptsElement(source.GetType().GetElementType(), destination.GetType().GetElementType()))
                ThrowArrayTypeMismatch();
            throw new NotSupportedException("csharpc: Array.Copy into an array of another element type is not supported yet.");
        }

        public static void ConstrainedCopyRef(Array source, long sourceIndex, Array destination, long destinationIndex, long length)
        {
            if (source != null && destination != null && source.Rank != destination.Rank)
                throw new RankException("The specified arrays must have the same number of dimensions.");
            Type srcElem = source.GetType().GetElementType();
            Type dstElem = destination.GetType().GetElementType();
            if (srcElem == null || dstElem == null || srcElem.IsValueType != dstElem.IsValueType || (srcElem != dstElem && !dstElem.IsAssignableFrom(srcElem)))
                ThrowArrayTypeMismatch();
            CoreIntrinsics.csrt_array_copy_checked(source, sourceIndex, destination, destinationIndex, length, null);
        }

        public static void ConstrainedCopyUntypedRef(Array source, long sourceIndex, Array destination, long destinationIndex, long length)
        {
            Copy(source, sourceIndex, destination, destinationIndex, length, false);
            if (destination is object[])
            {
                ConstrainedCopyRef(source, sourceIndex, destination, destinationIndex, length);
                return;
            }
            ThrowArrayTypeMismatch();
        }

        public static void ConstrainedCopyUntyped<T>(T[] source, long sourceIndex, Array destination, long destinationIndex, long length)
        {
            Copy(source, sourceIndex, destination, destinationIndex, length, false);
            if (destination is T[] typed)
            {
                Array.Copy(source, (int)sourceIndex, typed, (int)destinationIndex, (int)length);
                return;
            }
            ThrowArrayTypeMismatch();
        }

        public static void Copy(Array sourceArray, long sourceIndex, Array destinationArray, long destinationIndex, long length, bool longLength)
        {
            if (longLength) CopyLongBounds(sourceIndex, destinationIndex, length);
            // The frames are .NET 11's (Array.Copy's overloads all check in CopyImpl).
            if (sourceArray == null)
                throw CoreIntrinsics.LibraryFrames(new ArgumentNullException("sourceArray"), "System.ArgumentNullException.Throw(String paramName)\nSystem.Array.CopyImpl(Array sourceArray, Int32 sourceIndex, Array destinationArray, Int32 destinationIndex, Int32 length, Boolean reliable)");
            if (destinationArray == null)
                throw CoreIntrinsics.LibraryFrames(new ArgumentNullException("destinationArray"), "System.ArgumentNullException.Throw(String paramName)\nSystem.Array.CopyImpl(Array sourceArray, Int32 sourceIndex, Array destinationArray, Int32 destinationIndex, Int32 length, Boolean reliable)");
            if (sourceArray.Rank != destinationArray.Rank)
                throw CoreIntrinsics.LibraryFrames(new RankException("The specified arrays must have the same number of dimensions."), "System.Array.CopyImpl(Array sourceArray, Int32 sourceIndex, Array destinationArray, Int32 destinationIndex, Int32 length, Boolean reliable)");
            if (length < 0)
                throw CoreIntrinsics.LibraryFrames(new ArgumentOutOfRangeException("length", length, "length ('" + length + "') must be a non-negative value."),
                    "System.ArgumentOutOfRangeException.ThrowNegative[T](T value, String paramName)\nSystem.Array.CopyImpl(Array sourceArray, Int32 sourceIndex, Array destinationArray, Int32 destinationIndex, Int32 length, Boolean reliable)");
            if (sourceIndex < 0)
                throw CoreIntrinsics.LibraryFrames(new ArgumentOutOfRangeException("sourceIndex", sourceIndex, "sourceIndex ('" + sourceIndex + "') must be greater than or equal to '0'."),
                    "System.ArgumentOutOfRangeException.ThrowLess[T](T value, T other, String paramName)\nSystem.Array.CopyImpl(Array sourceArray, Int32 sourceIndex, Array destinationArray, Int32 destinationIndex, Int32 length, Boolean reliable)");
            if (destinationIndex < 0)
                throw CoreIntrinsics.LibraryFrames(new ArgumentOutOfRangeException("destinationIndex", destinationIndex, "destinationIndex ('" + destinationIndex + "') must be greater than or equal to '0'."),
                    "System.ArgumentOutOfRangeException.ThrowLess[T](T value, T other, String paramName)\nSystem.Array.CopyImpl(Array sourceArray, Int32 sourceIndex, Array destinationArray, Int32 destinationIndex, Int32 length, Boolean reliable)");
            if (sourceIndex > sourceArray.Length - length)
                throw CoreIntrinsics.LibraryFrames(new ArgumentException("Source array was not long enough. Check the source index, length, and the array's lower bounds.", "sourceArray"), "System.Array.CopyImpl(Array sourceArray, Int32 sourceIndex, Array destinationArray, Int32 destinationIndex, Int32 length, Boolean reliable)");
            if (destinationIndex > destinationArray.Length - length)
                throw CoreIntrinsics.LibraryFrames(new ArgumentException("Destination array was not long enough. Check the destination index, length, and the array's lower bounds.", "destinationArray"), "System.Array.CopyImpl(Array sourceArray, Int32 sourceIndex, Array destinationArray, Int32 destinationIndex, Int32 length, Boolean reliable)");
        }
    }
}
