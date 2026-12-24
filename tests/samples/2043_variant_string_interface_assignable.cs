// Variant generic assignability when an interface MT (e.g. IEnumerable<char>) carries string's
// interface slot table in its `base` field: argument_assignable must not walk `base` on interfaces.
using System;
using System.Collections.Generic;

IEnumerable<char> chars = "ab";
using (var it = chars.GetEnumerator())
    Console.WriteLine(it.MoveNext());

object[] arrays =
{
    new string[1],
    new IEnumerable<char>[1],
};
foreach (var a in arrays)
{
    Console.WriteLine(
        $"{a.GetType().Name}: " +
        $"{a is IEnumerable<Action<string>>} " +
        $"{a is IEnumerable<string>} " +
        $"{a is IEnumerable<object>} " +
        $"{a is IReadOnlyCollection<IEnumerable<char>>} " +
        $"{a is IList<string>}");
}
