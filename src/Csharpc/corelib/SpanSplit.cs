// MemoryExtensions.Split(this ReadOnlySpan<T>, T / ReadOnlySpan<T>) and SplitAny(ReadOnlySpan<T> / SearchValues<T>):
// the enumerator over the ranges between separators (MemoryExtensions.SpanSplitEnumerator<T> in .NET). It yields one
// range more than there are separators, empty ones included, and a single empty range for an empty source.
#nullable disable
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;

namespace CsharpcCoreLib
{
    [Shadows("System.MemoryExtensions+SpanSplitEnumerator`1")]
    public ref struct SpanSplitEnumeratorImpl<T> : IEnumerator<Range> where T : IEquatable<T>
    {
        private readonly ReadOnlySpan<T> _span;
        private readonly T _separator;
        private readonly ReadOnlySpan<T> _separatorSequence;
        private readonly SearchValues<T> _searchValues;
        private readonly byte _kind; // 0 = single, 1 = sequence, 2 = any span, 3 = SearchValues
        private int _startCurrent;
        private int _endCurrent;
        private int _startNext;

        internal SpanSplitEnumeratorImpl(ReadOnlySpan<T> span, T separator, ReadOnlySpan<T> separatorSequence, bool sequence)
        {
            _span = span;
            _separator = separator;
            _separatorSequence = separatorSequence;
            _searchValues = null;
            _kind = sequence ? (byte)1 : (byte)0;
            _startCurrent = 0;
            _endCurrent = 0;
            _startNext = 0;
        }

        internal SpanSplitEnumeratorImpl(ReadOnlySpan<T> span, ReadOnlySpan<T> separators)
        {
            _span = span;
            _separator = default;
            _separatorSequence = separators;
            _searchValues = null;
            _kind = 2;
            _startCurrent = 0;
            _endCurrent = 0;
            _startNext = 0;
        }

        internal SpanSplitEnumeratorImpl(ReadOnlySpan<T> span, SearchValues<T> searchValues)
        {
            _span = span;
            _separator = default;
            _separatorSequence = default;
            _searchValues = searchValues;
            _kind = 3;
            _startCurrent = 0;
            _endCurrent = 0;
            _startNext = 0;
        }

        public SpanSplitEnumeratorImpl<T> GetEnumerator() => this;

        public Range Current => new Range(_startCurrent, _endCurrent);

        public bool MoveNext()
        {
            if (_startNext > _span.Length) return false;
            ReadOnlySpan<T> slice = _span.Slice(_startNext);
            int separatorIndex;
            switch (_kind)
            {
                case 1:
                    separatorIndex = _separatorSequence.IsEmpty ? -1 : slice.IndexOf(_separatorSequence);
                    break;
                case 2:
                    separatorIndex = _separatorSequence.IsEmpty ? -1 : slice.IndexOfAny(_separatorSequence);
                    break;
                case 3:
                    // Matches .NET 11: SplitAny(SearchValues<T>) throws ArgumentNullException("values") on MoveNext(), not construction.
                    if (_searchValues is null) throw new ArgumentNullException("values");
                    separatorIndex = slice.IndexOfAny(_searchValues);
                    break;
                default:
                    separatorIndex = slice.IndexOf(_separator);
                    break;
            }
            int separatorLength = _kind == 1 ? _separatorSequence.Length : 1;
            _startCurrent = _startNext;
            if (separatorIndex >= 0)
            {
                _endCurrent = _startCurrent + separatorIndex;
                _startNext = _endCurrent + separatorLength;
            }
            else
            {
                _startNext = _span.Length + 1;
                _endCurrent = _span.Length;
            }
            return true;
        }

        // .NET implements IEnumerator<Range> on the ref struct (foreach in IL disposes it through IDisposable).
        object IEnumerator.Current => Current;
        void IEnumerator.Reset() => throw new NotSupportedException();
        void IDisposable.Dispose() { }
    }
}
