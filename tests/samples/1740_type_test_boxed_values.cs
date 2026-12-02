// Type tests and casts against value types over boxes of every kind (#454): a box is only ever its own type, so `is int` on a
// boxed enum, a boxed long, a boxed struct, a string or null is false, and the pattern switch over a mixed payload picks the
// exact arm. Also the targets a value-type test must not be confused with: ValueType, Enum, interfaces, Nullable<T>.
using System;
using System.Collections.Generic;

enum Small : int { A = 1, B = 2 }
enum Wide : long { X = 3 }
struct Point : IEquatable<Point> { public int X, Y; public bool Equals(Point o) => X == o.X && Y == o.Y; }
struct Other { public int X, Y; }

class Program
{
    static string Kind(object value) => value switch
    {
        int i => "int " + i,
        long l => "long " + l,
        string s => "string " + s,
        double d => "double " + d.ToString(System.Globalization.CultureInfo.InvariantCulture),
        float f => "float " + f.ToString(System.Globalization.CultureInfo.InvariantCulture),
        byte b => "byte " + b,
        Small e => "Small " + e,
        Wide w => "Wide " + w,
        Point p => "Point " + p.X + "," + p.Y,
        Guid g => "Guid " + g,
        decimal m => "decimal " + m.ToString(System.Globalization.CultureInfo.InvariantCulture),
        DateTime t => "DateTime " + t.Ticks,
        Enum other => "Enum " + other,
        ValueType v => "ValueType " + v.GetType().Name,
        null => "null",
        _ => "other " + value.GetType().Name,
    };

    static bool Is<T>(object o) => o is T;

    static void Main()
    {
        object[] values = [1, 2L, "s", 1.5, 2.5f, (byte)7, Small.B, Wide.X, new Point { X = 1, Y = 2 }, new Other { X = 3 },
            Guid.Empty, 1.25m, new DateTime(5), (short)4, 'c', true, (uint)9, (int?)5, null, new object(), new List<int>()];
        foreach (var v in values) Console.WriteLine(Kind(v));

        // The same tests through generic code (shared and per-instantiation).
        foreach (var v in values)
            Console.WriteLine($"{(v is null ? "null" : v.GetType().Name)}: int {Is<int>(v)} Small {Is<Small>(v)} long {Is<long>(v)} "
                + $"Point {Is<Point>(v)} IEquatable<Point> {Is<IEquatable<Point>>(v)} ValueType {Is<ValueType>(v)} Enum {Is<Enum>(v)} IComparable {Is<IComparable>(v)}");

        // Casts: an exact box unboxes, anything else is .NET's InvalidCastException.
        foreach (var v in new object[] { 1, Small.A, 1L, "x", new Point() })
        {
            try { Console.WriteLine("(int) " + (int)v); }
            catch (InvalidCastException e) { Console.WriteLine("InvalidCastException: " + e.Message); }
            try { Console.WriteLine("(Point) " + ((Point)v).X); }
            catch (InvalidCastException e) { Console.WriteLine("InvalidCastException: " + e.Message); }
        }
        object boxedNull = null;
        try { int n = (int)boxedNull; Console.WriteLine(n); }
        catch (NullReferenceException) { Console.WriteLine("NullReferenceException"); }
        Console.WriteLine(boxedNull as int? is null);
        Console.WriteLine(((object)5) as int? ?? -1);
        Console.WriteLine(((object)5L) as int? ?? -1);

        // Arrays of value types are not boxes of their element.
        object array = new int[] { 1 };
        Console.WriteLine($"{array is int} {array is int[]} {array is Array} {array is ValueType}");

        long sum = 0;
        for (int i = 0; i < 1000; i++)
            foreach (var v in values)
                sum += v switch { int x => x, long l => l, byte b => b, Small s => (int)s, _ => 1 };
        Console.WriteLine(sum);
    }
}
