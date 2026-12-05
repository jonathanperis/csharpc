#:property AllowUnsafeBlocks=true
#pragma warning disable CS0649, CS0169, CS0168, CS0219
// The runtime's automatic layout (#603), as NativeAOT lays structs out on x64 and arm64: LayoutKind.Auto structs, structs holding a
// reference (whatever their declared layout), ValueTuples (declared Auto) and Nullable<T>: references first, then primitives by size, then
// other value types; Pack and Size ignored; up to 8 bytes the size is the next power of two; in a struct holding a reference a nested struct
// is aligned to at most 8 and Int128 sits at a multiple of 16 but aligns the struct to 8; Vector<T> aligned to 8. Also the empty ValueTuple.
// The output is the field order, the same on every target; the exact sizes and offsets (which follow the pointer size) are checked against
// NativeAOT's, recorded on x64 and arm64, on 64-bit targets.
using System; using System.Numerics; using System.Runtime.CompilerServices; using System.Runtime.InteropServices; using System.Runtime.Intrinsics;
struct SeqRef1 { public byte a; public object o; public byte b; }
struct SeqRef2 { public byte a; public string s; public int i; public object o; public short h; }
struct SeqRefV { public byte a; public object o; public Vector<int> v; public byte b; }
struct SeqRefV128 { public byte a; public object o; public Vector128<int> v; public byte b; }
struct SeqNoRef { public byte a; public long l; public byte b; }
struct WithInt128 { public byte a; public object o; public Int128 x; public byte b; }
struct HoldsWide { public object o; public byte a; public SeqWide w; }
struct SeqWide { public byte a; public Int128 x; }
[StructLayout(LayoutKind.Sequential, Pack = 1)] struct PackedRef { public byte a; public object o; public int i; }
struct SeqNested { public byte a; public SeqRef1 n; public byte b; }
[StructLayout(LayoutKind.Auto)] struct Auto1 { public byte a; public long l; public byte b; }
[StructLayout(LayoutKind.Auto)] struct Auto2 { public byte a; public int i; public byte b; public short h; }
[StructLayout(LayoutKind.Auto)] struct Auto3 { public byte a; public double d; public int i; public object o; public short h; public byte b; }
[StructLayout(LayoutKind.Auto)] struct Auto4 { public short h; public byte a; public int i; public byte b; public long l; public char c; public bool z; }
[StructLayout(LayoutKind.Auto)] struct Auto5 { public byte a; public Vector128<int> v; public byte b; public long l; }
[StructLayout(LayoutKind.Auto)] struct Auto6 { public byte a; public Vector<int> v; public byte b; public long l; }
[StructLayout(LayoutKind.Auto)] struct Auto7 { public byte a; public SeqNoRef s; public byte b; public int i; }
[StructLayout(LayoutKind.Auto)] struct Auto8 { public byte a; public decimal m; public byte b; }
[StructLayout(LayoutKind.Auto)] struct Auto9 { public int i; public object o; public byte a; public string s; public long l; }
[StructLayout(LayoutKind.Auto)] struct Auto10 { public byte a; public Guid g; public short h; public nint n; }
[StructLayout(LayoutKind.Auto)] struct Auto11 { public byte a; public Auto1 x; public byte b; }
[StructLayout(LayoutKind.Auto)] struct Auto12 { public float f; public double d; public float g; public byte a; }
struct Seq12 { public float f; public double d; public float g; public byte a; }
[StructLayout(LayoutKind.Auto)] struct AutoRefStruct { public byte a; public SeqRef1 r; public byte b; public long l; }
[StructLayout(LayoutKind.Sequential, Size = 4)] struct SeqRefSmall { public byte a; public object o; public int i; }
[StructLayout(LayoutKind.Sequential, Size = 64)] struct SeqRefLarge { public byte a; public object o; public int i; }
[StructLayout(LayoutKind.Sequential, Size = 20)] struct SeqRefOdd { public byte a; public object o; public short h; }
[StructLayout(LayoutKind.Auto, Size = 4)] struct AutoSmall { public byte a; public long l; public byte b; }
[StructLayout(LayoutKind.Auto, Size = 40)] struct AutoLarge { public byte a; public long l; public byte b; }
[StructLayout(LayoutKind.Auto, Size = 40)] struct AutoRefLarge { public byte a; public string s; public long l; }
[StructLayout(LayoutKind.Sequential, Size = 40, Pack = 1)] struct SeqRefPackSize { public byte a; public object o; public int i; }
struct HoldsLarge { public byte x; public SeqRefLarge n; public byte y; }
struct WithEmpty { public byte a; public ValueTuple e; public byte b; }
struct RefWithEmpty { public ValueTuple e; public object o; public byte b; }
struct Empty { }
struct One { public byte v; }
struct Three { public byte a, b, c; }
[StructLayout(LayoutKind.Auto)] struct A3B { public byte a, b, c; }
[StructLayout(LayoutKind.Auto)] struct ABS { public byte a; public short s; }
[StructLayout(LayoutKind.Auto)] struct ABE { public byte a; public Empty e; }
[StructLayout(LayoutKind.Auto)] struct ABEB { public byte a; public Empty e; public byte b; }
[StructLayout(LayoutKind.Auto)] struct ABOne { public byte a; public One o; public byte b; }
[StructLayout(LayoutKind.Auto)] struct ABThree { public byte a; public Three t; }
[StructLayout(LayoutKind.Auto)] struct AEE { public Empty e; public Empty f; }
[StructLayout(LayoutKind.Auto)] struct AShortThree { public short s; public Three t; }
[StructLayout(LayoutKind.Auto)] struct AIntOne { public int i; public One o; }
static class P { static long Off<T,F>(ref T t, ref F f) => (long)Unsafe.ByteOffset(ref Unsafe.As<T,byte>(ref t), ref Unsafe.As<F,byte>(ref f));
 static void Main(){
  { SeqRef1 x=default; Emit("SeqRef1 "+Unsafe.SizeOf<SeqRef1>()+" a@"+Off(ref x, ref x.a)+" o@"+Off(ref x, ref x.o)+" b@"+Off(ref x, ref x.b)); }
  { SeqRef2 x=default; Emit("SeqRef2 "+Unsafe.SizeOf<SeqRef2>()+" a@"+Off(ref x, ref x.a)+" s@"+Off(ref x, ref x.s)+" i@"+Off(ref x, ref x.i)+" o@"+Off(ref x, ref x.o)+" h@"+Off(ref x, ref x.h)); }
  { SeqRefV x=default; Emit("SeqRefV "+Unsafe.SizeOf<SeqRefV>()+" a@"+Off(ref x, ref x.a)+" o@"+Off(ref x, ref x.o)+" v@"+Off(ref x, ref x.v)+" b@"+Off(ref x, ref x.b)); }
  { SeqRefV128 x=default; Emit("SeqRefV128 "+Unsafe.SizeOf<SeqRefV128>()+" a@"+Off(ref x, ref x.a)+" o@"+Off(ref x, ref x.o)+" v@"+Off(ref x, ref x.v)+" b@"+Off(ref x, ref x.b)); }
  { SeqNoRef x=default; Emit("SeqNoRef "+Unsafe.SizeOf<SeqNoRef>()+" a@"+Off(ref x, ref x.a)+" l@"+Off(ref x, ref x.l)+" b@"+Off(ref x, ref x.b)); }
  { SeqNested x=default; Emit("SeqNested "+Unsafe.SizeOf<SeqNested>()+" a@"+Off(ref x, ref x.a)+" n@"+Off(ref x, ref x.n)+" b@"+Off(ref x, ref x.b)); }
  { Auto1 x=default; Emit("Auto1 "+Unsafe.SizeOf<Auto1>()+" a@"+Off(ref x, ref x.a)+" l@"+Off(ref x, ref x.l)+" b@"+Off(ref x, ref x.b)); }
  { Auto2 x=default; Emit("Auto2 "+Unsafe.SizeOf<Auto2>()+" a@"+Off(ref x, ref x.a)+" i@"+Off(ref x, ref x.i)+" b@"+Off(ref x, ref x.b)+" h@"+Off(ref x, ref x.h)); }
  { Auto3 x=default; Emit("Auto3 "+Unsafe.SizeOf<Auto3>()+" a@"+Off(ref x, ref x.a)+" d@"+Off(ref x, ref x.d)+" i@"+Off(ref x, ref x.i)+" o@"+Off(ref x, ref x.o)+" h@"+Off(ref x, ref x.h)+" b@"+Off(ref x, ref x.b)); }
  { Auto4 x=default; Emit("Auto4 "+Unsafe.SizeOf<Auto4>()+" h@"+Off(ref x, ref x.h)+" a@"+Off(ref x, ref x.a)+" i@"+Off(ref x, ref x.i)+" b@"+Off(ref x, ref x.b)+" l@"+Off(ref x, ref x.l)+" c@"+Off(ref x, ref x.c)+" z@"+Off(ref x, ref x.z)); }
  { Auto5 x=default; Emit("Auto5 "+Unsafe.SizeOf<Auto5>()+" a@"+Off(ref x, ref x.a)+" v@"+Off(ref x, ref x.v)+" b@"+Off(ref x, ref x.b)+" l@"+Off(ref x, ref x.l)); }
  { Auto6 x=default; Emit("Auto6 "+Unsafe.SizeOf<Auto6>()+" a@"+Off(ref x, ref x.a)+" v@"+Off(ref x, ref x.v)+" b@"+Off(ref x, ref x.b)+" l@"+Off(ref x, ref x.l)); }
  { Auto7 x=default; Emit("Auto7 "+Unsafe.SizeOf<Auto7>()+" a@"+Off(ref x, ref x.a)+" s@"+Off(ref x, ref x.s)+" b@"+Off(ref x, ref x.b)+" i@"+Off(ref x, ref x.i)); }
  { Auto8 x=default; Emit("Auto8 "+Unsafe.SizeOf<Auto8>()+" a@"+Off(ref x, ref x.a)+" m@"+Off(ref x, ref x.m)+" b@"+Off(ref x, ref x.b)); }
  { Auto9 x=default; Emit("Auto9 "+Unsafe.SizeOf<Auto9>()+" i@"+Off(ref x, ref x.i)+" o@"+Off(ref x, ref x.o)+" a@"+Off(ref x, ref x.a)+" s@"+Off(ref x, ref x.s)+" l@"+Off(ref x, ref x.l)); }
  { Auto10 x=default; Emit("Auto10 "+Unsafe.SizeOf<Auto10>()+" a@"+Off(ref x, ref x.a)+" g@"+Off(ref x, ref x.g)+" h@"+Off(ref x, ref x.h)+" n@"+Off(ref x, ref x.n)); }
  { Auto11 x=default; Emit("Auto11 "+Unsafe.SizeOf<Auto11>()+" a@"+Off(ref x, ref x.a)+" x@"+Off(ref x, ref x.x)+" b@"+Off(ref x, ref x.b)); }
  { Auto12 x=default; Emit("Auto12 "+Unsafe.SizeOf<Auto12>()+" f@"+Off(ref x, ref x.f)+" d@"+Off(ref x, ref x.d)+" g@"+Off(ref x, ref x.g)+" a@"+Off(ref x, ref x.a)); }
  { Seq12 x=default; Emit("Seq12 "+Unsafe.SizeOf<Seq12>()+" f@"+Off(ref x, ref x.f)+" d@"+Off(ref x, ref x.d)+" g@"+Off(ref x, ref x.g)+" a@"+Off(ref x, ref x.a)); }
  { AutoRefStruct x=default; Emit("AutoRefStruct "+Unsafe.SizeOf<AutoRefStruct>()+" a@"+Off(ref x, ref x.a)+" r@"+Off(ref x, ref x.r)+" b@"+Off(ref x, ref x.b)+" l@"+Off(ref x, ref x.l)); }
  { var x=default((byte,long,byte)); Emit("(byte,long,byte) "+Unsafe.SizeOf<(byte,long,byte)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)); }
  { var x=default((byte,int,short,byte)); Emit("(byte,int,short,byte) "+Unsafe.SizeOf<(byte,int,short,byte)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)+" 4@"+Off(ref x, ref x.Item4)); }
  { var x=default((object,byte,long)); Emit("(object,byte,long) "+Unsafe.SizeOf<(object,byte,long)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)); }
  { var x=default((byte,object)); Emit("(byte,object) "+Unsafe.SizeOf<(byte,object)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)); }
  { var x=default((long,byte,object,int)); Emit("(long,byte,object,int) "+Unsafe.SizeOf<(long,byte,object,int)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)+" 4@"+Off(ref x, ref x.Item4)); }
  { var x=default((byte,Vector<int>)); Emit("(byte,Vector<int>) "+Unsafe.SizeOf<(byte,Vector<int>)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)); }
  { var x=default((Vector<int>,byte)); Emit("(Vector<int>,byte) "+Unsafe.SizeOf<(Vector<int>,byte)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)); }
  { var x=default((byte,Vector128<int>,byte)); Emit("(byte,Vector128<int>,byte) "+Unsafe.SizeOf<(byte,Vector128<int>,byte)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)); }
  { var x=default((byte,double,byte,float)); Emit("(byte,double,byte,float) "+Unsafe.SizeOf<(byte,double,byte,float)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)+" 4@"+Off(ref x, ref x.Item4)); }
  { var x=default((byte,byte,int,long,short)); Emit("(byte,byte,int,long,short) "+Unsafe.SizeOf<(byte,byte,int,long,short)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)+" 4@"+Off(ref x, ref x.Item4)+" 5@"+Off(ref x, ref x.Item5)); }
  { var x=default((int,(byte,long),byte)); Emit("(int,(byte,long),byte) "+Unsafe.SizeOf<(int,(byte,long),byte)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)); }
  { var x=default((byte,decimal)); Emit("(byte,decimal) "+Unsafe.SizeOf<(byte,decimal)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)); }
  { Vector<int>? x=default; Emit("Nullable<Vector<int>> "+Unsafe.SizeOf<Vector<int>?>()); }
  { Vector128<int>? x=default; Emit("Nullable<Vector128<int>> "+Unsafe.SizeOf<Vector128<int>?>()); }
  { WithInt128 x=default; Emit("WithInt128 "+Unsafe.SizeOf<WithInt128>()+" a@"+Off(ref x, ref x.a)+" o@"+Off(ref x, ref x.o)+" x@"+Off(ref x, ref x.x)+" b@"+Off(ref x, ref x.b)); }
  { HoldsWide x=default; Emit("HoldsWide "+Unsafe.SizeOf<HoldsWide>()+" o@"+Off(ref x, ref x.o)+" a@"+Off(ref x, ref x.a)+" w@"+Off(ref x, ref x.w)); }
  { PackedRef x=default; Emit("PackedRef "+Unsafe.SizeOf<PackedRef>()+" a@"+Off(ref x, ref x.a)+" o@"+Off(ref x, ref x.o)+" i@"+Off(ref x, ref x.i)); }
  { var x=default((byte,Int128,DateTime)); Emit("(byte,Int128,DateTime) "+Unsafe.SizeOf<(byte,Int128,DateTime)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)); }
  { var x=default((byte,string,short,long,object,int,byte,double,char,string)); Emit("10-tuple "+Unsafe.SizeOf<(byte,string,short,long,object,int,byte,double,char,string)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)+" 4@"+Off(ref x, ref x.Item4)+" 5@"+Off(ref x, ref x.Item5)+" 6@"+Off(ref x, ref x.Item6)+" 7@"+Off(ref x, ref x.Item7)+" 8@"+Off(ref x, ref x.Item8)+" 9@"+Off(ref x, ref x.Item9)+" 10@"+Off(ref x, ref x.Item10)+" rest@"+Off(ref x, ref x.Rest)); }
  { var x=default((byte,byte,byte,byte,byte,byte,byte,long)); Emit("8-tuple "+Unsafe.SizeOf<(byte,byte,byte,byte,byte,byte,byte,long)>()+" 1@"+Off(ref x, ref x.Item1)+" 7@"+Off(ref x, ref x.Item7)+" 8@"+Off(ref x, ref x.Item8)+" rest@"+Off(ref x, ref x.Rest)); }
  { var x=default((byte,Vector128<int>,object)); Emit("(byte,Vector128<int>,object) "+Unsafe.SizeOf<(byte,Vector128<int>,object)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)); }
  { var x=default((byte,(byte,Vector128<int>),byte)); Emit("(byte,(byte,Vector128<int>),byte) "+Unsafe.SizeOf<(byte,(byte,Vector128<int>),byte)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)); }
  { (string,int)? x=default; Emit("Nullable<(string,int)> "+Unsafe.SizeOf<(string,int)?>()); }
  { SeqRefV128? x=default; Emit("Nullable<SeqRefV128> "+Unsafe.SizeOf<SeqRefV128?>()); }
  { WithInt128? x=default; Emit("Nullable<WithInt128> "+Unsafe.SizeOf<WithInt128?>()); }
  { Emit("arrays "+Unsafe.SizeOf<(object,byte)>()+" "+Unsafe.SizeOf<Auto1>()+" "+Unsafe.SizeOf<SeqRefV>()); }
  { long? x=default; Emit("Nullable<long> "+Unsafe.SizeOf<long?>()); }
  { byte? x=default; Emit("Nullable<byte> "+Unsafe.SizeOf<byte?>()); }
  { SeqNoRef? x=default; Emit("Nullable<SeqNoRef> "+Unsafe.SizeOf<SeqNoRef?>()); }
  { decimal? x=default; Emit("Nullable<decimal> "+Unsafe.SizeOf<decimal?>()); }
  { (byte,long)? x=default; Emit("Nullable<(byte,long)> "+Unsafe.SizeOf<(byte,long)?>()); }

  { SeqRefSmall x=default; Emit($"SeqRefSmall {Unsafe.SizeOf<SeqRefSmall>()} a@{Off(ref x, ref x.a)} o@{Off(ref x, ref x.o)} i@{Off(ref x, ref x.i)}"); }
  { SeqRefLarge x=default; Emit($"SeqRefLarge {Unsafe.SizeOf<SeqRefLarge>()} a@{Off(ref x, ref x.a)} o@{Off(ref x, ref x.o)} i@{Off(ref x, ref x.i)}"); }
  { SeqRefOdd x=default; Emit($"SeqRefOdd {Unsafe.SizeOf<SeqRefOdd>()} a@{Off(ref x, ref x.a)} o@{Off(ref x, ref x.o)} h@{Off(ref x, ref x.h)}"); }
  { AutoSmall x=default; Emit($"AutoSmall {Unsafe.SizeOf<AutoSmall>()} a@{Off(ref x, ref x.a)} l@{Off(ref x, ref x.l)} b@{Off(ref x, ref x.b)}"); }
  { AutoLarge x=default; Emit($"AutoLarge {Unsafe.SizeOf<AutoLarge>()} a@{Off(ref x, ref x.a)} l@{Off(ref x, ref x.l)} b@{Off(ref x, ref x.b)}"); }
  { AutoRefLarge x=default; Emit($"AutoRefLarge {Unsafe.SizeOf<AutoRefLarge>()} a@{Off(ref x, ref x.a)} s@{Off(ref x, ref x.s)} l@{Off(ref x, ref x.l)}"); }
  { SeqRefPackSize x=default; Emit($"SeqRefPackSize {Unsafe.SizeOf<SeqRefPackSize>()} a@{Off(ref x, ref x.a)} o@{Off(ref x, ref x.o)} i@{Off(ref x, ref x.i)}"); }
  { HoldsLarge x=default; Emit($"HoldsLarge {Unsafe.SizeOf<HoldsLarge>()} x@{Off(ref x, ref x.x)} n@{Off(ref x, ref x.n)} y@{Off(ref x, ref x.y)}"); }
  { var arr = new SeqRefLarge[2]; Emit($"SeqRefLarge[] stride {Off(ref arr[0], ref arr[1])}"); }
  { var arr = new SeqRefSmall[2]; Emit($"SeqRefSmall[] stride {Off(ref arr[0], ref arr[1])}"); }
  Emit($"ValueTuple {Unsafe.SizeOf<ValueTuple>()}");
  { WithEmpty x=default; Emit($"WithEmpty {Unsafe.SizeOf<WithEmpty>()} a@{Off(ref x, ref x.a)} e@{Off(ref x, ref x.e)} b@{Off(ref x, ref x.b)}"); }
  { RefWithEmpty x=default; Emit($"RefWithEmpty {Unsafe.SizeOf<RefWithEmpty>()} e@{Off(ref x, ref x.e)} o@{Off(ref x, ref x.o)} b@{Off(ref x, ref x.b)}"); }
  { var x=default((byte, ValueTuple, byte)); Emit($"(byte,ValueTuple,byte) {Unsafe.SizeOf<(byte, ValueTuple, byte)>()} 1@{Off(ref x, ref x.Item1)} 2@{Off(ref x, ref x.Item2)} 3@{Off(ref x, ref x.Item3)}"); }
  { var x=default((ValueTuple, long)); Emit($"(ValueTuple,long) {Unsafe.SizeOf<(ValueTuple, long)>()} 1@{Off(ref x, ref x.Item1)} 2@{Off(ref x, ref x.Item2)}"); }
  { ValueTuple? x=default; Emit($"ValueTuple? {Unsafe.SizeOf<ValueTuple?>()} {x.HasValue}"); }
  var e = default(ValueTuple); Emit($"{e} {e.Equals(default(ValueTuple))} {(object)e}");

  { A3B x=default; Emit($"A3B {Unsafe.SizeOf<A3B>()} a@{Off(ref x, ref x.a)} b@{Off(ref x, ref x.b)} c@{Off(ref x, ref x.c)}"); }
  { ABS x=default; Emit($"ABS {Unsafe.SizeOf<ABS>()} a@{Off(ref x, ref x.a)} s@{Off(ref x, ref x.s)}"); }
  { ABE x=default; Emit($"ABE {Unsafe.SizeOf<ABE>()} a@{Off(ref x, ref x.a)} e@{Off(ref x, ref x.e)}"); }
  { ABEB x=default; Emit($"ABEB {Unsafe.SizeOf<ABEB>()} a@{Off(ref x, ref x.a)} e@{Off(ref x, ref x.e)} b@{Off(ref x, ref x.b)}"); }
  { ABOne x=default; Emit($"ABOne {Unsafe.SizeOf<ABOne>()} a@{Off(ref x, ref x.a)} o@{Off(ref x, ref x.o)} b@{Off(ref x, ref x.b)}"); }
  { ABThree x=default; Emit($"ABThree {Unsafe.SizeOf<ABThree>()} a@{Off(ref x, ref x.a)} t@{Off(ref x, ref x.t)}"); }
  { AEE x=default; Emit($"AEE {Unsafe.SizeOf<AEE>()} e@{Off(ref x, ref x.e)} f@{Off(ref x, ref x.f)}"); }
  { AShortThree x=default; Emit($"AShortThree {Unsafe.SizeOf<AShortThree>()} s@{Off(ref x, ref x.s)} t@{Off(ref x, ref x.t)}"); }
  { AIntOne x=default; Emit($"AIntOne {Unsafe.SizeOf<AIntOne>()} i@{Off(ref x, ref x.i)} o@{Off(ref x, ref x.o)}"); }
  { var x=default((byte,byte,byte)); Emit($"(b,b,b) {Unsafe.SizeOf<(byte,byte,byte)>()} 1@{Off(ref x, ref x.Item1)} 2@{Off(ref x, ref x.Item2)} 3@{Off(ref x, ref x.Item3)}"); }
  { var x=default((byte,ValueTuple)); Emit($"(b,VT) {Unsafe.SizeOf<(byte,ValueTuple)>()} 1@{Off(ref x, ref x.Item1)} 2@{Off(ref x, ref x.Item2)}"); }
  { var x=default((byte,One,byte)); Emit($"(b,One,b) {Unsafe.SizeOf<(byte,One,byte)>()} 1@{Off(ref x, ref x.Item1)} 2@{Off(ref x, ref x.Item2)} 3@{Off(ref x, ref x.Item3)}"); }
  { var x=default((ValueTuple,ValueTuple)); Emit($"(VT,VT) {Unsafe.SizeOf<(ValueTuple,ValueTuple)>()} 1@{Off(ref x, ref x.Item1)} 2@{Off(ref x, ref x.Item2)}"); }
  { var x=default((short,Three)); Emit($"(s,Three) {Unsafe.SizeOf<(short,Three)>()} 1@{Off(ref x, ref x.Item1)} 2@{Off(ref x, ref x.Item2)}"); }

  var expected64 = Expected64.Split('\n');
  for (var i = 0; i < Lines.Count; i++)
   Console.WriteLine(Describe(Lines[i]) + (IntPtr.Size == 8 && (i >= expected64.Length || Lines[i] != expected64[i]) ? " MISMATCH: " + Lines[i] : ""));
 }
 static readonly System.Collections.Generic.List<string> Lines = new();
 static void Emit(string line) => Lines.Add(line);
 // The field order (names by offset), which is the same on every target; sizes and offsets depend on the pointer size.
 static string Describe(string line)
 {
  var parts = line.Split(' ');
  var fields = new System.Collections.Generic.List<(long Offset, int Index, string Name)>();
  for (var i = 1; i < parts.Length; i++)
   if (parts[i].IndexOf('@') is var at and > 0) fields.Add((long.Parse(parts[i][(at + 1)..]), i, parts[i][..at]));
  fields.Sort();
  return fields.Count == 0 ? parts[0] : parts[0] + " order " + string.Join(",", fields.ConvertAll(f => f.Name));
 }
 // NativeAOT's sizes and offsets on x64 and arm64 (identical on both), checked on 64-bit targets.
 const string Expected64 = """
SeqRef1 16 a@8 o@0 b@9
SeqRef2 24 a@22 s@0 i@16 o@8 h@20
SeqRefV 32 a@8 o@0 v@16 b@9
SeqRefV128 32 a@8 o@0 v@16 b@9
SeqNoRef 24 a@0 l@8 b@16
SeqNested 24 a@0 n@8 b@1
Auto1 16 a@8 l@0 b@9
Auto2 8 a@6 i@0 b@7 h@4
Auto3 24 a@22 d@8 i@16 o@0 h@20 b@23
Auto4 24 h@12 a@16 i@8 b@17 l@0 c@14 z@18
Auto5 32 a@8 v@16 b@9 l@0
Auto6 32 a@8 v@16 b@9 l@0
Auto7 32 a@4 s@8 b@5 i@0
Auto8 24 a@0 m@8 b@1
Auto9 32 i@24 o@0 a@28 s@8 l@16
Auto10 32 a@10 g@12 h@8 n@0
Auto11 24 a@0 x@8 b@1
Auto12 24 f@8 d@0 g@12 a@16
Seq12 24 f@0 d@8 g@16 a@20
AutoRefStruct 32 a@8 r@16 b@9 l@0
(byte,long,byte) 16 1@8 2@0 3@9
(byte,int,short,byte) 8 1@6 2@0 3@4 4@7
(object,byte,long) 24 1@0 2@16 3@8
(byte,object) 16 1@8 2@0
(long,byte,object,int) 24 1@8 2@20 3@0 4@16
(byte,Vector<int>) 24 1@0 2@8
(Vector<int>,byte) 24 1@8 2@0
(byte,Vector128<int>,byte) 32 1@0 2@16 3@1
(byte,double,byte,float) 16 1@12 2@0 3@13 4@8
(byte,byte,int,long,short) 16 1@14 2@15 3@8 4@0 5@12
(int,(byte,long),byte) 24 1@0 2@8
(byte,decimal) 24 1@0 2@8
Nullable<Vector<int>> 24
Nullable<Vector128<int>> 32
WithInt128 32 a@8 o@0 x@16 b@9
HoldsWide 48 o@0 a@8 w@16
PackedRef 16 a@12 o@0 i@8
(byte,Int128,DateTime) 48 1@0 2@16 3@32
10-tuple 56 1@30 2@0 3@28 4@16 5@8 6@24 7@31 8@40 9@48 10@32 rest@32
8-tuple 16 1@0 7@6 8@8 rest@8
(byte,Vector128<int>,object) 32 1@8 2@16 3@0
(byte,(byte,Vector128<int>),byte) 48 1@0 2@16 3@1
Nullable<(string,int)> 24
Nullable<SeqRefV128> 40
Nullable<WithInt128> 40
arrays 16 16 32
Nullable<long> 16
Nullable<byte> 2
Nullable<SeqNoRef> 32
Nullable<decimal> 24
Nullable<(byte,long)> 24
SeqRefSmall 16 a@12 o@0 i@8
SeqRefLarge 16 a@12 o@0 i@8
SeqRefOdd 16 a@10 o@0 h@8
AutoSmall 16 a@8 l@0 b@9
AutoLarge 16 a@8 l@0 b@9
AutoRefLarge 24 a@16 s@0 l@8
SeqRefPackSize 16 a@12 o@0 i@8
HoldsLarge 24 x@0 n@8 y@1
SeqRefLarge[] stride 16
SeqRefSmall[] stride 16
ValueTuple 1
WithEmpty 3 a@0 e@1 b@2
RefWithEmpty 16 e@9 o@0 b@8
(byte,ValueTuple,byte) 4 1@0 2@2 3@1
(ValueTuple,long) 16 1@8 2@0
ValueTuple? 2 False
() True ()
A3B 4 a@0 b@1 c@2
ABS 4 a@2 s@0
ABE 2 a@0 e@1
ABEB 4 a@0 e@2 b@1
ABOne 4 a@0 o@2 b@1
ABThree 4 a@0 t@1
AEE 2 e@0 f@1
AShortThree 8 s@0 t@2
AIntOne 8 i@0 o@4
(b,b,b) 4 1@0 2@1 3@2
(b,VT) 2 1@0 2@1
(b,One,b) 4 1@0 2@2 3@1
(VT,VT) 2 1@0 2@1
(s,Three) 8 1@0 2@2
""";
}
