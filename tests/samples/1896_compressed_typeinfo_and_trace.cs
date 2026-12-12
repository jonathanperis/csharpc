using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

interface IBaseMarker { }
interface IGenericMarker<out T> : IBaseMarker { }

class BoxA<T1, T2> : IGenericMarker<T1> { }
class BoxB<T1, T2> : IGenericMarker<T2> { }
struct Tag0 { } struct Tag1 { } struct Tag2 { } struct Tag3 { }
struct Tag4 { } struct Tag5 { } struct Tag6 { } struct Tag7 { }
struct Tag8 { } struct Tag9 { } struct Tag10 { } struct Tag11 { }
struct Tag12 { } struct Tag13 { } struct Tag14 { } struct Tag15 { }

static class Program
{
    static Type[] MakePairs<T>() =>
    [
        typeof(BoxA<T, Tag0>), typeof(BoxA<T, Tag1>), typeof(BoxA<T, Tag2>), typeof(BoxA<T, Tag3>),
        typeof(BoxA<T, Tag4>), typeof(BoxA<T, Tag5>), typeof(BoxA<T, Tag6>), typeof(BoxA<T, Tag7>),
        typeof(BoxA<T, Tag8>), typeof(BoxA<T, Tag9>), typeof(BoxA<T, Tag10>), typeof(BoxA<T, Tag11>),
        typeof(BoxA<T, Tag12>), typeof(BoxA<T, Tag13>), typeof(BoxA<T, Tag14>), typeof(BoxA<T, Tag15>),
        typeof(BoxB<T, Tag0>), typeof(BoxB<T, Tag1>), typeof(BoxB<T, Tag2>), typeof(BoxB<T, Tag3>),
        typeof(BoxB<T, Tag4>), typeof(BoxB<T, Tag5>), typeof(BoxB<T, Tag6>), typeof(BoxB<T, Tag7>),
        typeof(BoxB<T, Tag8>), typeof(BoxB<T, Tag9>), typeof(BoxB<T, Tag10>), typeof(BoxB<T, Tag11>),
        typeof(BoxB<T, Tag12>), typeof(BoxB<T, Tag13>), typeof(BoxB<T, Tag14>), typeof(BoxB<T, Tag15>),
    ];

    static void Main()
    {
        // >300 closed generic types + interfaces: exceeds the 8 KiB TypeInfo compression threshold.
        Type[][] groups =
        [
            MakePairs<Tag0>(), MakePairs<Tag1>(), MakePairs<Tag2>(), MakePairs<Tag3>(),
            MakePairs<Tag4>(), MakePairs<Tag5>(), MakePairs<Tag6>(), MakePairs<Tag7>(),
            MakePairs<string>(), MakePairs<object>(),
        ];
        Type[] all = groups.SelectMany(g => g).ToArray();

        // Concurrent TypeInfo inflation across threads.
        var results = new int[4];
        Parallel.For(0, 4, w =>
        {
            int hits = 0;
            for (int i = w; i < all.Length; i += 4)
            {
                Type t = all[i];
                if (t.IsClass && t.IsGenericType && typeof(IBaseMarker).IsAssignableFrom(t) && t.GetGenericArguments().Length == 2)
                    hits++;
            }
            results[w] = hits;
        });
        Console.WriteLine($"total={all.Length} hits={results.Sum()}");

        // MakeGenericType, GetGenericTypeDefinition, GetInterfaces (including lazy interfaces), MakeArrayType, Type.GetType.
        Type sample = typeof(BoxA<string, Tag7>);
        Type def = sample.GetGenericTypeDefinition();
        Type rebuilt = def.MakeGenericType(typeof(string), typeof(Tag7));
        Console.WriteLine($"rebuilt={rebuilt == sample}");
        Console.WriteLine($"ifaces={string.Join(",", sample.GetInterfaces().Select(i => i.Name).OrderBy(n => n, StringComparer.Ordinal))}");
        Console.WriteLine($"int_ifaces={typeof(int).GetInterfaces().Length > 5}");
        Console.WriteLine($"covariant={typeof(IGenericMarker<object>).IsAssignableFrom(sample)}");
        Type arr = typeof(BoxB<object, Tag15>).MakeArrayType();
        Console.WriteLine($"arr={arr.IsArray} elem={arr.GetElementType() == typeof(BoxB<object, Tag15>)}");
        Type? found = Type.GetType("Tag12");
        Console.WriteLine($"find={found == typeof(Tag12)} vt={found!.IsValueType}");

        // Exercise compressed stack-trace inline table through framework code.
        try
        {
            _ = int.Parse("not_a_number");
        }
        catch (FormatException ex)
        {
            string st = ex.StackTrace ?? "";
            Console.WriteLine($"trace_has_parse={st.Contains("Parse", StringComparison.Ordinal)} trace_has_main={st.Contains("Main", StringComparison.Ordinal)}");
        }
    }
}
