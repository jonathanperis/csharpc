// MemoryExtensions.SplitAny<T>(ReadOnlySpan<T>, SearchValues<T>): char/byte splitting, edge cases,
// and deferred ArgumentNullException("values") thrown in MoveNext() (not construction).
#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;

static string JoinRanges(ReadOnlySpan<char> span, SearchValues<char> seps)
{
    var parts = new List<string>();
    foreach (var range in span.SplitAny(seps))
        parts.Add(span[range].ToString());
    return string.Join("|", parts);
}

static string JoinByteRanges(ReadOnlySpan<byte> span, SearchValues<byte> seps)
{
    var parts = new List<string>();
    foreach (var range in span.SplitAny(seps))
        parts.Add(string.Join(",", span[range].ToArray()));
    return string.Join("|", parts);
}

var charSeps = SearchValues.Create(",;|");
Console.WriteLine($"basic={JoinRanges("a,b;c|d,".AsSpan(), charSeps)}");
Console.WriteLine($"empty={JoinRanges("".AsSpan(), charSeps)}");
Console.WriteLine($"none={JoinRanges("hello".AsSpan(), charSeps)}");
Console.WriteLine($"consec={JoinRanges(",;a||b".AsSpan(), charSeps)}");

var byteSeps = SearchValues.Create(new byte[] { 0, 255 });
Console.WriteLine($"bytes={JoinByteRanges(new byte[] { 1, 2, 0, 3, 255, 255, 4 }, byteSeps)}");

var constructed = false;
try
{
    var enumerator = "abc".AsSpan().SplitAny((SearchValues<char>)null!);
    constructed = true;
    _ = enumerator.MoveNext();
    Console.WriteLine("ERROR: expected throw");
}
catch (ArgumentNullException e)
{
    Console.WriteLine($"null:constructed={constructed} param={e.ParamName}");
}
