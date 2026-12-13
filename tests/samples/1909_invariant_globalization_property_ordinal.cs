#:property InvariantGlobalization=true
// InvariantGlobalization=true: culture-aware comparisons are ordinal, as in .NET's invariant mode ("Banana" < "apple"). On WASI,
// which has no ICU, csharpc approximates ICU's root collation for programs that did not ask for invariant mode; one that asks
// gets .NET's ordinal order there too (367_culture_invariant_mode covers DOTNET_SYSTEM_GLOBALIZATION_INVARIANT).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

var words = new List<string> { "__Dis", "_After", "AllowUnsafe", "abc", "Zed", "zed", "Banana", "apple", "a-b", "ab", "é", "e", "f" };
words.Sort();
Console.WriteLine(string.Join(",", words));
Console.WriteLine(string.Join(",", words.OrderBy(w => w, StringComparer.CurrentCultureIgnoreCase)));
Console.WriteLine(string.Join(",", words.OrderBy(w => w, StringComparer.InvariantCulture).Reverse()));
Console.WriteLine(Math.Sign(string.Compare("__Dis", "_After")) + " " + Math.Sign(string.Compare("Banana", "apple"))
    + " " + Math.Sign(string.Compare("a-b", "ab")) + " " + Math.Sign(string.Compare("Zed", "abc", StringComparison.CurrentCultureIgnoreCase))
    + " " + Math.Sign(CultureInfo.InvariantCulture.CompareInfo.Compare("é", "f")) + " " + Math.Sign("x".CompareTo("X")));
