// Type.GetHashCode() agrees however it is reached (typeof, GetType(), through object, the default comparer, generic code), and
// collections keyed by Type find every key: Dictionary, HashSet, Hashtable, ConcurrentDictionary, a custom comparer, many types.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

class Program
{
    static int Hash<T>(T value) => EqualityComparer<T>.Default.GetHashCode(value!);
    static int Virtual(object o) => o.GetHashCode();

    sealed class ByName : IEqualityComparer<Type>
    {
        public bool Equals(Type? a, Type? b) => a == b;
        public int GetHashCode(Type t) => t.GetHashCode();
    }

    static void Main()
    {
        Type[] types = [typeof(int), typeof(string), typeof(object), typeof(List<int>), typeof(List<string>), typeof(Dictionary<string, int>), typeof(int[]),
            typeof(int[,]), typeof(Program), typeof(ByName), typeof(IEnumerable<int>), typeof(Func<int, string>), typeof(DayOfWeek), typeof(int?), typeof(void),
            typeof(List<>), typeof(Dictionary<,>), typeof(Exception), typeof(Uri), typeof(Hashtable), typeof(ValueTuple<int, int>), typeof(char), typeof(decimal)];
        bool same = true;
        foreach (var t in types)
        {
            int h = t.GetHashCode();
            same &= h == Virtual(t) && h == Hash(t) && h == EqualityComparer<Type>.Default.GetHashCode(t) && h == ((object)t).GetHashCode() && h == t.GetHashCode();
        }
        same &= typeof(int).GetHashCode() == 5.GetType().GetHashCode() && typeof(string).GetHashCode() == "x".GetType().GetHashCode()
            && typeof(List<int>).GetHashCode() == new List<int>().GetType().GetHashCode() && typeof(int[]).GetHashCode() == new int[1].GetType().GetHashCode();
        Console.WriteLine("consistent: " + same + ", identity hash stable: " + (RuntimeHelpers.GetHashCode(typeof(int)) == RuntimeHelpers.GetHashCode(typeof(int)))
            + ", equals the identity hash: " + types.All(t => t.GetHashCode() == RuntimeHelpers.GetHashCode(t)));

        var dictionary = types.Select((t, i) => (t, i)).ToDictionary(p => p.t, p => p.i);
        var set = new HashSet<Type>(types);
        var table = new Hashtable();
        var concurrent = new ConcurrentDictionary<Type, int>();
        var custom = new Dictionary<Type, int>(new ByName());
        for (int i = 0; i < types.Length; i++) { table[types[i]] = i; concurrent[types[i]] = i; custom[types[i]] = i; }
        int found = 0;
        for (int i = 0; i < types.Length; i++)
        {
            var key = Type.GetType(types[i].AssemblyQualifiedName ?? "") ?? types[i];
            if (dictionary[key] == i && set.Contains(key) && (int)table[key]! == i && concurrent[key] == i && custom[key] == i) found++;
        }
        Console.WriteLine($"found {found} of {types.Length}; set {set.Count}, table {table.Count}");
        var groups = types.GroupBy(t => t.IsValueType).Select(g => g.Key + ":" + g.Count());
        Console.WriteLine(string.Join(" ", groups) + " " + types.Distinct().Count() + " " + new HashSet<object>(types.Cast<object>().Concat(types)).Count);
    }
}
