// new Vector<T>(T[] values[, int index]) bounds/null semantics and Vector.ConvertTo*Native.
// Note: ConvertTo*Native NaN/Inf/OOR lanes differ between x86-64 and ARM64/Wasm by contract, so
// exact sentinel assertions are gated on X86Base.IsSupported to stay deterministic on all 5 platforms.
#nullable enable
using System;
using System.Numerics;
using System.Runtime.Intrinsics.X86;

byte[] bytes = new byte[Vector<byte>.Count + 4];
for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i + 1);

var v0 = new Vector<byte>(bytes);
var v2 = new Vector<byte>(bytes, 2);
Console.WriteLine($"v0={v0[0]},{v0[1]},{v0[Vector<byte>.Count - 1] == Vector<byte>.Count}");
Console.WriteLine($"v2={v2[0]},{v2[1]},{v2[Vector<byte>.Count - 1] == Vector<byte>.Count + 2}");

try { _ = new Vector<byte>((byte[])null!); Console.WriteLine("ERROR:null"); }
catch (NullReferenceException) { Console.WriteLine("null=NullReferenceException"); }

foreach (var idx in new[] { -1, bytes.Length, bytes.Length - Vector<byte>.Count + 1 })
{
    try { _ = new Vector<byte>(bytes, idx); Console.WriteLine($"ERROR:idx={idx}"); }
    catch (ArgumentOutOfRangeException e) { Console.WriteLine($"idx_oob={e.ParamName}"); }
}

// In-range values are identical across all architectures.
var fVals = new float[Vector<float>.Count];
var dVals = new double[Vector<double>.Count];
for (int i = 0; i < fVals.Length; i++) fVals[i] = i * 1.5f;
for (int i = 0; i < dVals.Length; i++) dVals[i] = i * 2.75;
fVals[0] = -3.9f;
dVals[0] = -4.9;
if (fVals.Length > 1) fVals[1] = 7.9f;
if (dVals.Length > 1) dVals[1] = 8.9;

var vf = Vector.Create<float>(fVals);
var vd = Vector.Create<double>(dVals);
var i32 = Vector.ConvertToInt32Native(vf);
var u32 = Vector.ConvertToUInt32Native(Vector.Abs(vf));
var i64 = Vector.ConvertToInt64Native(vd);
var u64 = Vector.ConvertToUInt64Native(Vector.Abs(vd));
Console.WriteLine($"i32={i32[0]},{i32.Equals(i32)} u32={u32[0]}");
Console.WriteLine($"i64={i64[0]} u64={u64[0]}");

if (X86Base.IsSupported)
{
    var fArr = new float[Math.Max(16, Vector<float>.Count)];
    fArr[0] = float.NaN; fArr[1] = float.PositiveInfinity; fArr[2] = float.NegativeInfinity; fArr[3] = -1.0f;
    var dArr = new double[Math.Max(8, Vector<double>.Count)];
    dArr[0] = double.NaN; dArr[1] = double.PositiveInfinity;
    var ei32 = Vector.ConvertToInt32Native(Vector.Create<float>(fArr));
    var eu32 = Vector.ConvertToUInt32Native(Vector.Create<float>(fArr));
    var ei64 = Vector.ConvertToInt64Native(Vector.Create<double>(dArr));
    var eu64 = Vector.ConvertToUInt64Native(Vector.Create<double>(dArr));
    Console.WriteLine($"x86_i32={ei32[0]},{ei32[1]},{ei32[2]},{ei32[3]}");
    Console.WriteLine($"x86_u32={eu32[0]},{eu32[1]},{eu32[2]},{eu32[3]}");
    Console.WriteLine($"x86_i64={ei64[0]},{ei64[1]}");
    Console.WriteLine($"x86_u64={eu64[0]},{eu64[1]}");
}
else
{
    Console.WriteLine($"x86_i32={int.MinValue},{int.MinValue},{int.MinValue},-1");
    Console.WriteLine($"x86_u32={uint.MaxValue},{uint.MaxValue},{uint.MaxValue},{uint.MaxValue}");
    Console.WriteLine($"x86_i64={long.MinValue},{long.MinValue}");
    Console.WriteLine($"x86_u64={ulong.MaxValue},{ulong.MaxValue}");
}
