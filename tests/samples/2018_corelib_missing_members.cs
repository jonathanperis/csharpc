#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

static void CheckThrows(string label, Action action)
{
    try
    {
        action();
        Console.WriteLine($"{label}: no throw");
    }
    catch (Exception e)
    {
        Console.WriteLine($"{label}: {e.GetType().Name}");
    }
}

// 1. RuntimeHelpers.AllocateTypeAssociatedMemory
CheckThrows("alloc null type", () => RuntimeHelpers.AllocateTypeAssociatedMemory(null!, 8));
CheckThrows("alloc neg size", () => RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(int), -1));
CheckThrows("alloc align 0", () => RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(int), 16, 0));
CheckThrows("alloc align 3", () => RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(int), 16, 3));
CheckThrows("alloc align -4", () => RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(int), 16, -4));
CheckThrows("alloc align min", () => RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(int), 16, int.MinValue));
nint p0 = RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(int), 0);
nint p1 = RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(int), 16);
bool allZero = true;
for (int i = 0; i < 16; i++) allZero &= Marshal.ReadByte(p1, i) == 0;
Marshal.WriteInt32(p1, 0, 123456);
nint pAligned = RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(int), 24, 64);
Console.WriteLine($"alloc ok: p0={p0 != 0} p1={p1 != 0} zero={allZero} rw={Marshal.ReadInt32(p1, 0)} aligned={(pAligned & 63) == 0}");

// 2. Nullable.Equals / Compare / GetValueRefOrDefaultRef
int? nNull = null;
int? nA = 10;
int? nB = 10;
int? nC = 20;
Console.WriteLine($"eq: {Nullable.Equals(nNull, nNull)} {Nullable.Equals(nNull, nA)} {Nullable.Equals(nA, nNull)} {Nullable.Equals(nA, nB)} {Nullable.Equals(nA, nC)}");
Console.WriteLine($"cmp: {Nullable.Compare(nNull, nNull)} {Nullable.Compare(nNull, nA)} {Nullable.Compare(nA, nNull)} {Nullable.Compare(nA, nB)} {Nullable.Compare(nA, nC)} {Nullable.Compare(nC, nA)}");
Console.WriteLine($"ref: {Nullable.GetValueRefOrDefaultRef(in nNull)} {Nullable.GetValueRefOrDefaultRef(in nA)}");
Pair? pNull = null;
Pair? pVal = new Pair(3, 7);
Console.WriteLine($"pair: {Nullable.Equals(pNull, pVal)} {Nullable.Equals(pVal, new Pair(3, 7))} {Nullable.Compare(pNull, pVal)} {Nullable.Compare(pVal, new Pair(3, 9))} {Nullable.GetValueRefOrDefaultRef(in pVal).Y}");

// 3. Delegate.EnumerateInvocationList
List<string> log = [];
Action? dNull = null;
foreach (Action a in Delegate.EnumerateInvocationList(dNull)) a();
Console.WriteLine($"del null: {log.Count}");
Action dSingle = () => log.Add("S");
var eSingle = Delegate.EnumerateInvocationList(dSingle);
bool beforeNull = eSingle.Current == null;
foreach (Action a in eSingle) a();
Console.WriteLine($"del single: before={beforeNull} {string.Join(",", log)}");
log.Clear();
Action dMulti = dSingle + (() => log.Add("M2")) + (() => log.Add("M3"));
foreach (Action a in Delegate.EnumerateInvocationList(dMulti)) a();
Console.WriteLine($"del multi: {string.Join(",", log)}");
Func<int, int> fnMulti = x => x + 1;
fnMulti += x => x * 10;
List<int> fnOut = [];
foreach (Func<int, int> f in Delegate.EnumerateInvocationList(fnMulti)) fnOut.Add(f(3));
Console.WriteLine($"del func: {string.Join(",", fnOut)}");

// 4. Thread.VolatileRead / VolatileWrite (all 13 overloads)
#pragma warning disable SYSLIB0054
byte vByte = 0; Thread.VolatileWrite(ref vByte, (byte)7);
sbyte vSByte = 0; Thread.VolatileWrite(ref vSByte, (sbyte)-8);
short vShort = 0; Thread.VolatileWrite(ref vShort, (short)-9);
ushort vUShort = 0; Thread.VolatileWrite(ref vUShort, (ushort)10);
int vInt = 0; Thread.VolatileWrite(ref vInt, -11);
uint vUInt = 0; Thread.VolatileWrite(ref vUInt, 12u);
long vLong = 0; Thread.VolatileWrite(ref vLong, -13L);
ulong vULong = 0; Thread.VolatileWrite(ref vULong, 14UL);
nint vNInt = 0; Thread.VolatileWrite(ref vNInt, (nint)(-15));
nuint vNUInt = 0; Thread.VolatileWrite(ref vNUInt, (nuint)16);
float vFloat = 0; Thread.VolatileWrite(ref vFloat, 1.5f);
double vDouble = 0; Thread.VolatileWrite(ref vDouble, -2.25);
object vObj = "init"; Thread.VolatileWrite(ref vObj, "ok");
Console.WriteLine($"vol: {Thread.VolatileRead(ref vByte)} {Thread.VolatileRead(ref vSByte)} {Thread.VolatileRead(ref vShort)} {Thread.VolatileRead(ref vUShort)} {Thread.VolatileRead(ref vInt)} {Thread.VolatileRead(ref vUInt)} {Thread.VolatileRead(ref vLong)} {Thread.VolatileRead(ref vULong)} {Thread.VolatileRead(ref vNInt)} {Thread.VolatileRead(ref vNUInt)} {Thread.VolatileRead(ref vFloat)} {Thread.VolatileRead(ref vDouble)} {Thread.VolatileRead(ref vObj)}");
#pragma warning restore SYSLIB0054

// 5. NativeLibrary.TryLoad(string, Assembly, DllImportSearchPath?, out nint)
CheckThrows("tryload null name", () => NativeLibrary.TryLoad(null!, typeof(object).Assembly, null, out _));
CheckThrows("tryload null asm", () => NativeLibrary.TryLoad("foo", null!, null, out _));
bool found = NativeLibrary.TryLoad("definitely_nonexistent_library_csharpc_1960", typeof(object).Assembly, null, out nint handle);
Console.WriteLine($"tryload missing: {found} {handle == 0}");

readonly struct Pair(int x, int y) : IEquatable<Pair>, IComparable<Pair>
{
    public int X { get; } = x;
    public int Y { get; } = y;
    public bool Equals(Pair other) => X == other.X && Y == other.Y;
    public int CompareTo(Pair other) => X != other.X ? X.CompareTo(other.X) : Y.CompareTo(other.Y);
}
