// Regression for shared-generic arrays and type tests of anonymous types:
// LINQ GroupBy with an anonymous element type must use GetAnonymousLayout's MethodTable
// for array covariance checks (csrt_array_store_check) and `is`/castclass.
using System;
using System.Linq;

record Student(string FirstName, string LastName, int[] Scores);

static class Program
{
    static void Main()
    {
        var students = new[]
        {
            new Student("Ada", "Lovelace", [92, 95, 91]),
            new Student("Grace", "Hopper", [82, 85, 88]),
            new Student("Alan", "Turing", [90, 94, 96]),
            new Student("Edsger", "Dijkstra", [81, 84, 86]),
        };

        var query =
            from s in students
            let bucket = (int)s.Scores.Average() / 10
            group new { s.FirstName, s.LastName } by bucket into g
            orderby g.Key
            select g;

        foreach (var g in query)
        {
            Console.WriteLine($"Bucket {g.Key}");
            foreach (var item in g)
            {
                Console.WriteLine($"  {item.FirstName} {item.LastName}");
                object boxed = item;
                if (!CheckType(boxed, item))
                    throw new InvalidOperationException("anonymous type test failed");
            }
        }
    }

    static bool CheckType<T>(object value, T sample) => value is T;
}
