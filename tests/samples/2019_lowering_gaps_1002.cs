#:property AllowUnsafeBlocks=true
#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

static void CheckThrows(string label, Action action)
{
    try { action(); Console.WriteLine($"{label}: no throw"); }
    catch (Exception e) { Console.WriteLine($"{label}: {e.GetType().Name}"); }
}

// 1. Explicit-layout union with Size larger than largest field (and stricter smaller field)
XEventLike ev = default;
ev.Type = 12;
Console.WriteLine($"union: size={Unsafe.SizeOf<XEventLike>()} type={ev.Type} pad={ev.Pad.A}");
ev.Pad = new ThreeLongs { A = 0x1122334455667788L, B = 2, C = 3 };
StricterAlignUnion su = default;
su.A = new ThreeInts { A = 1, B = 2, C = 3 };
Console.WriteLine($"union2: size={Unsafe.SizeOf<XEventLike>()} type=0x{ev.Type:x} small={Unsafe.SizeOf<SmallerSizeUnion>()} align={Unsafe.SizeOf<StricterAlignUnion>()} su={su.A.C}:{su.B}");

// 2. new string(sbyte*, int, int)
unsafe
{
    Console.WriteLine($"sbyte empty: '{new string((sbyte*)null, 0, 0)}'");
    CheckThrows("sbyte null", () => _ = new string((sbyte*)null, 0, 1));
    CheckThrows("sbyte neg start", () => _ = new string((sbyte*)null, -1, 0));
    CheckThrows("sbyte neg len", () => _ = new string((sbyte*)null, 0, -1));
    byte[] data = [(byte)'x', (byte)'H', (byte)'i', 0, (byte)'!', (byte)'z'];
    fixed (byte* p = data)
    {
        string s = new string((sbyte*)p, 1, 4);
        Console.WriteLine($"sbyte slice: len={s.Length} chars={(int)s[0]},{(int)s[1]},{(int)s[2]},{(int)s[3]}");
    }
}

// 3. Array.Clone() on statically-typed System.Array and multi-dimensional arrays
int[] oneD = [10, 20, 30];
Array asArray = oneD;
int[] cloned1 = (int[])asArray.Clone();
cloned1[0] = 99;
Console.WriteLine($"clone1: {oneD[0]} {cloned1[0]} {cloned1.GetType() == typeof(int[])}");
object[] cov = new string[] { "a", "b" };
Array covAsArray = cov;
object[] clonedCov = (object[])covAsArray.Clone();
Console.WriteLine($"cloneCov: {clonedCov.GetType() == typeof(string[])} {clonedCov[1]}");
int[,] twoD = { { 1, 2 }, { 3, 4 } };
Array twoDAsArray = twoD;
int[,] cloned2 = (int[,])twoDAsArray.Clone();
int[,] cloned2Direct = (int[,])twoD.Clone();
cloned2[1, 0] = 77;
cloned2Direct[0, 1] = 88;
Console.WriteLine($"clone2: {twoD[1, 0]} {cloned2[1, 0]} {twoD[0, 1]} {cloned2Direct[0, 1]}");
string[] viaIface = ["p", "q"];
string[] clonedIface = (string[])((ICloneable)viaIface).Clone();
Console.WriteLine($"cloneIface: {clonedIface.GetType() == typeof(string[])} {clonedIface[0]}{clonedIface[1]}");

// 4. Vector128.ConvertToInt32 / UInt32 / Int64 / UInt64
var vf1 = Vector128.Create(1.9f, -1.9f, float.NaN, 1e20f);
var vf2 = Vector128.Create(-5.5f, float.PositiveInfinity, float.NegativeInfinity, -0.0f);
var vd1 = Vector128.Create(1.9, -1e30);
var vd2 = Vector128.Create(double.NaN, 1e30);
Console.WriteLine("v i32: " + Vector128.ConvertToInt32(vf1).ToString() + " " + Vector128.ConvertToInt32(vf2).ToString());
Console.WriteLine("v u32: " + Vector128.ConvertToUInt32(vf1).ToString() + " " + Vector128.ConvertToUInt32(vf2).ToString());
Console.WriteLine("v i64: " + Vector128.ConvertToInt64(vd1).ToString() + " " + Vector128.ConvertToInt64(vd2).ToString());
Console.WriteLine("v u64: " + Vector128.ConvertToUInt64(vd1).ToString() + " " + Vector128.ConvertToUInt64(vd2).ToString());

// 5. Assignment and compound assignment through Index on List<T>, IList<T>, and custom indexers
List<string> words = ["a", "b", "x"];
words[^1] = "c";
words[^2] += "!";
Console.WriteLine($"list str: {string.Join(",", words)}");
List<int> nums = [1, 2, 10];
int prev = nums[^1]++;
Console.WriteLine($"list int: prev={prev} cur={nums[^1]}");
IList<int> iface = nums;
iface[^2] = 99;
Console.WriteLine($"ilist: {iface[^2]} {string.Join(",", nums)}");

var box = new TrackedBox();
TrackedBox GetBox() { Console.WriteLine("GetBox"); return box; }
Index GetIdx() { Console.WriteLine("GetIdx"); return ^1; }
string GetVal() { Console.WriteLine("GetVal"); return "new"; }
GetBox()[GetIdx()] = GetVal();
GetBox()[GetIdx()] += GetVal();
Console.WriteLine($"box: {box[0]}");

struct ThreeLongs { public long A, B, C; }
struct ThreeInts { public int A, B, C; }

[StructLayout(LayoutKind.Explicit, Size = 192)]
struct XEventLike
{
    [FieldOffset(0)] public int Type;
    [FieldOffset(0)] public ThreeLongs Pad;
}

[StructLayout(LayoutKind.Explicit, Size = 4)]
struct SmallerSizeUnion
{
    [FieldOffset(0)] public long A;
    [FieldOffset(0)] public int B;
}

[StructLayout(LayoutKind.Explicit)]
struct StricterAlignUnion
{
    [FieldOffset(0)] public ThreeInts A;
    [FieldOffset(0)] public long B;
}

class TrackedBox
{
    readonly string[] _a = ["old"];
    public int Count { get { Console.WriteLine("get_Count"); return _a.Length; } }
    public string this[int i]
    {
        get { Console.WriteLine($"get_Item({i})"); return _a[i]; }
        set { Console.WriteLine($"set_Item({i},{value})"); _a[i] = value; }
    }
}
