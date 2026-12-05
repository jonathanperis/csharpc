#:property AllowUnsafeBlocks=true
#pragma warning disable CS0649, CS0169, CS0168, CS0219
// The runtime's automatic layout (#603), as NativeAOT lays structs out on x64 and arm64: LayoutKind.Auto structs, structs holding a
// reference (whatever their declared layout), ValueTuples (declared Auto) and Nullable<T>: references first, then primitives by size, then
// other value types; a nested struct aligned to at most 8, Int128 at a multiple of 16 that aligns the struct to 8, Vector<T> aligned to 8.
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
static class P { static long Off<T,F>(ref T t, ref F f) => (long)Unsafe.ByteOffset(ref Unsafe.As<T,byte>(ref t), ref Unsafe.As<F,byte>(ref f));
 static void Main(){
  { SeqRef1 x=default; Console.WriteLine("SeqRef1 "+Unsafe.SizeOf<SeqRef1>()+" a@"+Off(ref x, ref x.a)+" o@"+Off(ref x, ref x.o)+" b@"+Off(ref x, ref x.b)); }
  { SeqRef2 x=default; Console.WriteLine("SeqRef2 "+Unsafe.SizeOf<SeqRef2>()+" a@"+Off(ref x, ref x.a)+" s@"+Off(ref x, ref x.s)+" i@"+Off(ref x, ref x.i)+" o@"+Off(ref x, ref x.o)+" h@"+Off(ref x, ref x.h)); }
  { SeqRefV x=default; Console.WriteLine("SeqRefV "+Unsafe.SizeOf<SeqRefV>()+" a@"+Off(ref x, ref x.a)+" o@"+Off(ref x, ref x.o)+" v@"+Off(ref x, ref x.v)+" b@"+Off(ref x, ref x.b)); }
  { SeqRefV128 x=default; Console.WriteLine("SeqRefV128 "+Unsafe.SizeOf<SeqRefV128>()+" a@"+Off(ref x, ref x.a)+" o@"+Off(ref x, ref x.o)+" v@"+Off(ref x, ref x.v)+" b@"+Off(ref x, ref x.b)); }
  { SeqNoRef x=default; Console.WriteLine("SeqNoRef "+Unsafe.SizeOf<SeqNoRef>()+" a@"+Off(ref x, ref x.a)+" l@"+Off(ref x, ref x.l)+" b@"+Off(ref x, ref x.b)); }
  { SeqNested x=default; Console.WriteLine("SeqNested "+Unsafe.SizeOf<SeqNested>()+" a@"+Off(ref x, ref x.a)+" n@"+Off(ref x, ref x.n)+" b@"+Off(ref x, ref x.b)); }
  { Auto1 x=default; Console.WriteLine("Auto1 "+Unsafe.SizeOf<Auto1>()+" a@"+Off(ref x, ref x.a)+" l@"+Off(ref x, ref x.l)+" b@"+Off(ref x, ref x.b)); }
  { Auto2 x=default; Console.WriteLine("Auto2 "+Unsafe.SizeOf<Auto2>()+" a@"+Off(ref x, ref x.a)+" i@"+Off(ref x, ref x.i)+" b@"+Off(ref x, ref x.b)+" h@"+Off(ref x, ref x.h)); }
  { Auto3 x=default; Console.WriteLine("Auto3 "+Unsafe.SizeOf<Auto3>()+" a@"+Off(ref x, ref x.a)+" d@"+Off(ref x, ref x.d)+" i@"+Off(ref x, ref x.i)+" o@"+Off(ref x, ref x.o)+" h@"+Off(ref x, ref x.h)+" b@"+Off(ref x, ref x.b)); }
  { Auto4 x=default; Console.WriteLine("Auto4 "+Unsafe.SizeOf<Auto4>()+" h@"+Off(ref x, ref x.h)+" a@"+Off(ref x, ref x.a)+" i@"+Off(ref x, ref x.i)+" b@"+Off(ref x, ref x.b)+" l@"+Off(ref x, ref x.l)+" c@"+Off(ref x, ref x.c)+" z@"+Off(ref x, ref x.z)); }
  { Auto5 x=default; Console.WriteLine("Auto5 "+Unsafe.SizeOf<Auto5>()+" a@"+Off(ref x, ref x.a)+" v@"+Off(ref x, ref x.v)+" b@"+Off(ref x, ref x.b)+" l@"+Off(ref x, ref x.l)); }
  { Auto6 x=default; Console.WriteLine("Auto6 "+Unsafe.SizeOf<Auto6>()+" a@"+Off(ref x, ref x.a)+" v@"+Off(ref x, ref x.v)+" b@"+Off(ref x, ref x.b)+" l@"+Off(ref x, ref x.l)); }
  { Auto7 x=default; Console.WriteLine("Auto7 "+Unsafe.SizeOf<Auto7>()+" a@"+Off(ref x, ref x.a)+" s@"+Off(ref x, ref x.s)+" b@"+Off(ref x, ref x.b)+" i@"+Off(ref x, ref x.i)); }
  { Auto8 x=default; Console.WriteLine("Auto8 "+Unsafe.SizeOf<Auto8>()+" a@"+Off(ref x, ref x.a)+" m@"+Off(ref x, ref x.m)+" b@"+Off(ref x, ref x.b)); }
  { Auto9 x=default; Console.WriteLine("Auto9 "+Unsafe.SizeOf<Auto9>()+" i@"+Off(ref x, ref x.i)+" o@"+Off(ref x, ref x.o)+" a@"+Off(ref x, ref x.a)+" s@"+Off(ref x, ref x.s)+" l@"+Off(ref x, ref x.l)); }
  { Auto10 x=default; Console.WriteLine("Auto10 "+Unsafe.SizeOf<Auto10>()+" a@"+Off(ref x, ref x.a)+" g@"+Off(ref x, ref x.g)+" h@"+Off(ref x, ref x.h)+" n@"+Off(ref x, ref x.n)); }
  { Auto11 x=default; Console.WriteLine("Auto11 "+Unsafe.SizeOf<Auto11>()+" a@"+Off(ref x, ref x.a)+" x@"+Off(ref x, ref x.x)+" b@"+Off(ref x, ref x.b)); }
  { Auto12 x=default; Console.WriteLine("Auto12 "+Unsafe.SizeOf<Auto12>()+" f@"+Off(ref x, ref x.f)+" d@"+Off(ref x, ref x.d)+" g@"+Off(ref x, ref x.g)+" a@"+Off(ref x, ref x.a)); }
  { Seq12 x=default; Console.WriteLine("Seq12 "+Unsafe.SizeOf<Seq12>()+" f@"+Off(ref x, ref x.f)+" d@"+Off(ref x, ref x.d)+" g@"+Off(ref x, ref x.g)+" a@"+Off(ref x, ref x.a)); }
  { AutoRefStruct x=default; Console.WriteLine("AutoRefStruct "+Unsafe.SizeOf<AutoRefStruct>()+" a@"+Off(ref x, ref x.a)+" r@"+Off(ref x, ref x.r)+" b@"+Off(ref x, ref x.b)+" l@"+Off(ref x, ref x.l)); }
  { var x=default((byte,long,byte)); Console.WriteLine("(byte,long,byte) "+Unsafe.SizeOf<(byte,long,byte)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)); }
  { var x=default((byte,int,short,byte)); Console.WriteLine("(byte,int,short,byte) "+Unsafe.SizeOf<(byte,int,short,byte)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)+" 4@"+Off(ref x, ref x.Item4)); }
  { var x=default((object,byte,long)); Console.WriteLine("(object,byte,long) "+Unsafe.SizeOf<(object,byte,long)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)); }
  { var x=default((byte,object)); Console.WriteLine("(byte,object) "+Unsafe.SizeOf<(byte,object)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)); }
  { var x=default((long,byte,object,int)); Console.WriteLine("(long,byte,object,int) "+Unsafe.SizeOf<(long,byte,object,int)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)+" 4@"+Off(ref x, ref x.Item4)); }
  { var x=default((byte,Vector<int>)); Console.WriteLine("(byte,Vector<int>) "+Unsafe.SizeOf<(byte,Vector<int>)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)); }
  { var x=default((Vector<int>,byte)); Console.WriteLine("(Vector<int>,byte) "+Unsafe.SizeOf<(Vector<int>,byte)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)); }
  { var x=default((byte,Vector128<int>,byte)); Console.WriteLine("(byte,Vector128<int>,byte) "+Unsafe.SizeOf<(byte,Vector128<int>,byte)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)); }
  { var x=default((byte,double,byte,float)); Console.WriteLine("(byte,double,byte,float) "+Unsafe.SizeOf<(byte,double,byte,float)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)+" 4@"+Off(ref x, ref x.Item4)); }
  { var x=default((byte,byte,int,long,short)); Console.WriteLine("(byte,byte,int,long,short) "+Unsafe.SizeOf<(byte,byte,int,long,short)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)+" 4@"+Off(ref x, ref x.Item4)+" 5@"+Off(ref x, ref x.Item5)); }
  { var x=default((int,(byte,long),byte)); Console.WriteLine("(int,(byte,long),byte) "+Unsafe.SizeOf<(int,(byte,long),byte)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)); }
  { var x=default((byte,decimal)); Console.WriteLine("(byte,decimal) "+Unsafe.SizeOf<(byte,decimal)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)); }
  { Vector<int>? x=default; Console.WriteLine("Nullable<Vector<int>> "+Unsafe.SizeOf<Vector<int>?>()); }
  { Vector128<int>? x=default; Console.WriteLine("Nullable<Vector128<int>> "+Unsafe.SizeOf<Vector128<int>?>()); }
  { WithInt128 x=default; Console.WriteLine("WithInt128 "+Unsafe.SizeOf<WithInt128>()+" a@"+Off(ref x, ref x.a)+" o@"+Off(ref x, ref x.o)+" x@"+Off(ref x, ref x.x)+" b@"+Off(ref x, ref x.b)); }
  { HoldsWide x=default; Console.WriteLine("HoldsWide "+Unsafe.SizeOf<HoldsWide>()+" o@"+Off(ref x, ref x.o)+" a@"+Off(ref x, ref x.a)+" w@"+Off(ref x, ref x.w)); }
  { PackedRef x=default; Console.WriteLine("PackedRef "+Unsafe.SizeOf<PackedRef>()+" a@"+Off(ref x, ref x.a)+" o@"+Off(ref x, ref x.o)+" i@"+Off(ref x, ref x.i)); }
  { var x=default((byte,Int128,DateTime)); Console.WriteLine("(byte,Int128,DateTime) "+Unsafe.SizeOf<(byte,Int128,DateTime)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)); }
  { var x=default((byte,string,short,long,object,int,byte,double,char,string)); Console.WriteLine("10-tuple "+Unsafe.SizeOf<(byte,string,short,long,object,int,byte,double,char,string)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)+" 4@"+Off(ref x, ref x.Item4)+" 5@"+Off(ref x, ref x.Item5)+" 6@"+Off(ref x, ref x.Item6)+" 7@"+Off(ref x, ref x.Item7)+" 8@"+Off(ref x, ref x.Item8)+" 9@"+Off(ref x, ref x.Item9)+" 10@"+Off(ref x, ref x.Item10)+" rest@"+Off(ref x, ref x.Rest)); }
  { var x=default((byte,byte,byte,byte,byte,byte,byte,long)); Console.WriteLine("8-tuple "+Unsafe.SizeOf<(byte,byte,byte,byte,byte,byte,byte,long)>()+" 1@"+Off(ref x, ref x.Item1)+" 7@"+Off(ref x, ref x.Item7)+" 8@"+Off(ref x, ref x.Item8)+" rest@"+Off(ref x, ref x.Rest)); }
  { var x=default((byte,Vector128<int>,object)); Console.WriteLine("(byte,Vector128<int>,object) "+Unsafe.SizeOf<(byte,Vector128<int>,object)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)); }
  { var x=default((byte,(byte,Vector128<int>),byte)); Console.WriteLine("(byte,(byte,Vector128<int>),byte) "+Unsafe.SizeOf<(byte,(byte,Vector128<int>),byte)>()+" 1@"+Off(ref x, ref x.Item1)+" 2@"+Off(ref x, ref x.Item2)+" 3@"+Off(ref x, ref x.Item3)); }
  { (string,int)? x=default; Console.WriteLine("Nullable<(string,int)> "+Unsafe.SizeOf<(string,int)?>()); }
  { SeqRefV128? x=default; Console.WriteLine("Nullable<SeqRefV128> "+Unsafe.SizeOf<SeqRefV128?>()); }
  { WithInt128? x=default; Console.WriteLine("Nullable<WithInt128> "+Unsafe.SizeOf<WithInt128?>()); }
  { Console.WriteLine("arrays "+Unsafe.SizeOf<(object,byte)>()+" "+Unsafe.SizeOf<Auto1>()+" "+Unsafe.SizeOf<SeqRefV>()); }
  { long? x=default; Console.WriteLine("Nullable<long> "+Unsafe.SizeOf<long?>()); }
  { byte? x=default; Console.WriteLine("Nullable<byte> "+Unsafe.SizeOf<byte?>()); }
  { SeqNoRef? x=default; Console.WriteLine("Nullable<SeqNoRef> "+Unsafe.SizeOf<SeqNoRef?>()); }
  { decimal? x=default; Console.WriteLine("Nullable<decimal> "+Unsafe.SizeOf<decimal?>()); }
  { (byte,long)? x=default; Console.WriteLine("Nullable<(byte,long)> "+Unsafe.SizeOf<(byte,long)?>()); }
 }}
