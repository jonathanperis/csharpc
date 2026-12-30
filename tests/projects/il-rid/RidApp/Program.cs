using System.Runtime.InteropServices;

Console.WriteLine(RidPkg.Info.Describe());
Console.WriteLine(RidPkg.Info.Twice(21));
Console.WriteLine(Native.rid_native_answer());
Console.WriteLine(Native.rid_native_add(40, 2));
var result = Native.rid_native_transform(new Pair { X = 30, Y = 12 }, new Scale { X = 2, Y = 3 }, out long sum);
Console.WriteLine($"{result.X} {result.Y} {result.Z} {sum}");
Console.WriteLine(NativeLibrary.TryLoad("no_such_native_library", out _));

struct Pair { public long X, Y; }
struct Scale { public double X, Y; }
public struct Triple { public long X, Y, Z; }

static unsafe partial class Native
{
    [DllImport("ridnative")] public static extern int rid_native_answer();
    [DllImport("ridnative")] public static extern int rid_native_add(int a, int b);
    [LibraryImport("ridnative")] public static partial Triple rid_native_transform(Pair p, Scale scale, out long sum);
}
