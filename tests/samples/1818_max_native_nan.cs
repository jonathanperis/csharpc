// MaxNative/MinNative and ClampNative with NaN and signed-zero operands (#626), as NativeAOT runs them: where it expands the call, the
// platform's instruction (FMAX/FMIN on arm64: a NaN operand gives NaN, -0 is below +0; MAXPS/MINPS on x64: the second operand unless the
// first is strictly greater/smaller); through a delegate (a method group), the method's IL, CoreLib's portable `x > y ? x : y`. Vector128
// and Vector<T>, float and double, the scalar float/double forms, lambdas, and operands from arguments, fields and array elements.
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

static class Program
{
    static readonly float[] F = [BitConverter.Int32BitsToSingle(0x7fc00000), BitConverter.Int32BitsToSingle(unchecked((int)0xffc00000)),
        BitConverter.Int32BitsToSingle(0x7fc00123), 1.5f, -2f, 0f, -0f];
    static readonly double[] D = [BitConverter.Int64BitsToDouble(0x7ff8000000000000), BitConverter.Int64BitsToDouble(unchecked((long)0xfff8000000000000)),
        BitConverter.Int64BitsToDouble(0x7ff8000000000123), 1.5, -2.0, 0.0, -0.0];
    static Vector128<float> field = Vector128.Create(F[0]);

    [MethodImpl(MethodImplOptions.NoInlining)] static float Op(float x) => x;
    [MethodImpl(MethodImplOptions.NoInlining)] static double Op(double x) => x;
    static string H(float x) => BitConverter.SingleToInt32Bits(x).ToString("x8");
    static string H(double x) => BitConverter.DoubleToInt64Bits(x).ToString("x16");

    static void Main()
    {
        foreach (var x in F)
        {
            var line = H(x) + ":";
            foreach (var y in F)
            {
                var (a, b) = (Vector128.Create(Op(x)), Vector128.Create(Op(y)));
                line += " " + H(Vector128.MaxNative(a, b).GetElement(0)) + "/" + H(Vector128.MinNative(a, b).GetElement(3));
            }
            Console.WriteLine(line);
        }
        foreach (var x in D)
        {
            var line = H(x) + ":";
            foreach (var y in D)
            {
                var (a, b) = (Vector128.Create(Op(x)), Vector128.Create(Op(y)));
                line += " " + H(Vector128.MaxNative(a, b).GetElement(1)) + "/" + H(Vector128.MinNative(a, b).GetElement(0));
            }
            Console.WriteLine(line);
        }
        float nan = Op(F[0]), number = Op(1.5f);
        Console.WriteLine("Vector<T> " + Vector.MaxNative(new Vector<float>(nan), new Vector<float>(number))[0] + " " + Vector.MinNative(new Vector<double>(number), new Vector<double>(nan))[0]);
        Console.WriteLine("field " + Vector128.MaxNative(field, Vector128.Create(number)).GetElement(0) + " " + Vector128.MinNative(Vector128.Create(number), field).GetElement(0));
        var array = new[] { Vector128.Create(nan), Vector128.Create(number) };
        Console.WriteLine("array " + Vector128.MaxNative(array[0], array[1]).GetElement(0) + " " + Vector128.MaxNative(array[1], array[0]).GetElement(0));
        Console.WriteLine("clamp " + Vector128.ClampNative(Vector128.Create(nan), Vector128.Create(-1f), Vector128.Create(1f)).GetElement(0)
            + " " + Vector128.ClampNative(Vector128.Create(3f), Vector128.Create(nan), Vector128.Create(1f)).GetElement(0));
        Func<Vector128<float>, Vector128<float>, Vector128<float>> group = Vector128.MaxNative, minGroup = Vector128.MinNative, lambda = (x, y) => Vector128.MaxNative(x, y);
        Func<Vector128<double>, Vector128<double>, Vector128<double>> doubleGroup = Vector128.MaxNative<double>;
        Console.WriteLine("delegates " + group(Vector128.Create(nan), Vector128.Create(number)).GetElement(0) + " " + minGroup(Vector128.Create(nan), Vector128.Create(number)).GetElement(0)
            + " " + H(group(Vector128.Create(Op(0f)), Vector128.Create(Op(-0f))).GetElement(0)) + " " + lambda(Vector128.Create(nan), Vector128.Create(number)).GetElement(0)
            + " " + doubleGroup(Vector128.Create(Op(D[0])), Vector128.Create(2.5)).GetElement(0));
        Func<float, float, float> scalarGroup = float.MaxNative;
        Func<double, double, double> scalarMinGroup = double.MinNative;
        Console.WriteLine("scalar delegates " + scalarGroup(nan, number) + " " + scalarMinGroup(Op(D[0]), 2.5) + " " + H(scalarGroup(Op(0f), Op(-0f))));
        Console.WriteLine("scalar " + float.MaxNative(nan, number) + " " + float.MinNative(number, nan) + " " + double.MaxNative(Op(D[0]), 2.5) + " " + double.MinNative(2.5, Op(D[0])) + " " + H(float.MaxNative(Op(-0f), Op(0f))) + " " + H(float.MinNative(Op(0f), Op(-0f))));
    }
}
