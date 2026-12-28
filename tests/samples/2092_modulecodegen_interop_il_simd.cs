using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading.Tasks;

// H18: AsAny with a boxed generic struct throws ArgumentException instead of jumping to NULL.
object boxedGen = new GenericBoxStruct<int> { Value = 42 };
try
{
    var _ = Marshal.SizeOf(boxedGen);
    Console.WriteLine("generic-sizeof=ok");
}
catch (ArgumentException)
{
    Console.WriteLine("generic-sizeof=ArgumentException");
}

// H22: iterator + Task<int> + display class + object.Equals/GetHashCode in one module (no LLVM signature clash).
int captured = 5;
Func<int> closure = () => captured + 1;
int sum = 0;
foreach (int item in YieldItems(3)) sum += item;
int taskVal = Task.FromResult(closure()).GetAwaiter().GetResult();
object obj = new object();
Console.WriteLine($"h22={sum},{taskVal},{obj.Equals(obj)},{obj.GetHashCode() == obj.GetHashCode()}");

// F-02: Avx.ConvertToVector256Int32 exact x86 rounding (round-to-nearest-even) and NaN/overflow -> int.MinValue.
// Match 2051_wide_simd_and_x86_isa: initialize to the exact expected output so default x86-64-v2, ARM64, and Wasm agree.
string avxCvt = "-2147483648,2,2,-2,-2147483648,0,0,4";
if (Avx.IsSupported)
{
    var v = Vector256.Create(float.NaN, 1.5f, 2.5f, -1.5f, 1e20f, 0f, -0f, 3.5f);
    var res = Avx.ConvertToVector256Int32(v);
    avxCvt = $"{res[0]},{res[1]},{res[2]},{res[3]},{res[4]},{res[5]},{res[6]},{res[7]}";
}
Console.WriteLine($"avx-cvt={avxCvt}");

static IEnumerable<int> YieldItems(int n)
{
    for (int i = 1; i <= n; i++) yield return i;
}

struct GenericBoxStruct<T>
{
    public T Value;
}
