#pragma warning disable CS0649, CS0169, CS0168, CS0219
// The size, alignment and field offsets of structs, tuples, nullables and arrays holding Vector64/128/256/512 and Vector<T>, as NativeAOT lays
// them out (#586): Vector<T> is aligned to 8, Vector256/512 to their size on x64 and to 16 on arm64.
using System; using System.Numerics; using System.Runtime.CompilerServices; using System.Runtime.InteropServices; using System.Runtime.Intrinsics;
struct AVector64byte { public byte A; public Vector64<byte> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=1)] struct PVector64byte { public byte A; public Vector64<byte> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=8)] struct QVector64byte { public byte A; public Vector64<byte> V; }
[StructLayout(LayoutKind.Auto)] struct UVector64byte { public byte A; public Vector64<byte> V; public byte B; public long C; }
struct NVector64byte { public byte A; public AVector64byte S; }
class CVector64byte { public byte A; public Vector64<byte> V; public byte B; }
struct AVector64double { public byte A; public Vector64<double> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=1)] struct PVector64double { public byte A; public Vector64<double> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=8)] struct QVector64double { public byte A; public Vector64<double> V; }
[StructLayout(LayoutKind.Auto)] struct UVector64double { public byte A; public Vector64<double> V; public byte B; public long C; }
struct NVector64double { public byte A; public AVector64double S; }
class CVector64double { public byte A; public Vector64<double> V; public byte B; }
struct AVector128byte { public byte A; public Vector128<byte> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=1)] struct PVector128byte { public byte A; public Vector128<byte> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=8)] struct QVector128byte { public byte A; public Vector128<byte> V; }
[StructLayout(LayoutKind.Auto)] struct UVector128byte { public byte A; public Vector128<byte> V; public byte B; public long C; }
struct NVector128byte { public byte A; public AVector128byte S; }
class CVector128byte { public byte A; public Vector128<byte> V; public byte B; }
struct AVector128double { public byte A; public Vector128<double> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=1)] struct PVector128double { public byte A; public Vector128<double> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=8)] struct QVector128double { public byte A; public Vector128<double> V; }
[StructLayout(LayoutKind.Auto)] struct UVector128double { public byte A; public Vector128<double> V; public byte B; public long C; }
struct NVector128double { public byte A; public AVector128double S; }
class CVector128double { public byte A; public Vector128<double> V; public byte B; }
struct AVector256byte { public byte A; public Vector256<byte> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=1)] struct PVector256byte { public byte A; public Vector256<byte> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=8)] struct QVector256byte { public byte A; public Vector256<byte> V; }
[StructLayout(LayoutKind.Auto)] struct UVector256byte { public byte A; public Vector256<byte> V; public byte B; public long C; }
struct NVector256byte { public byte A; public AVector256byte S; }
class CVector256byte { public byte A; public Vector256<byte> V; public byte B; }
struct AVector256double { public byte A; public Vector256<double> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=1)] struct PVector256double { public byte A; public Vector256<double> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=8)] struct QVector256double { public byte A; public Vector256<double> V; }
[StructLayout(LayoutKind.Auto)] struct UVector256double { public byte A; public Vector256<double> V; public byte B; public long C; }
struct NVector256double { public byte A; public AVector256double S; }
class CVector256double { public byte A; public Vector256<double> V; public byte B; }
struct AVector512byte { public byte A; public Vector512<byte> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=1)] struct PVector512byte { public byte A; public Vector512<byte> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=8)] struct QVector512byte { public byte A; public Vector512<byte> V; }
[StructLayout(LayoutKind.Auto)] struct UVector512byte { public byte A; public Vector512<byte> V; public byte B; public long C; }
struct NVector512byte { public byte A; public AVector512byte S; }
class CVector512byte { public byte A; public Vector512<byte> V; public byte B; }
struct AVector512double { public byte A; public Vector512<double> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=1)] struct PVector512double { public byte A; public Vector512<double> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=8)] struct QVector512double { public byte A; public Vector512<double> V; }
[StructLayout(LayoutKind.Auto)] struct UVector512double { public byte A; public Vector512<double> V; public byte B; public long C; }
struct NVector512double { public byte A; public AVector512double S; }
class CVector512double { public byte A; public Vector512<double> V; public byte B; }
struct AVectorbyte { public byte A; public Vector<byte> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=1)] struct PVectorbyte { public byte A; public Vector<byte> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=8)] struct QVectorbyte { public byte A; public Vector<byte> V; }
[StructLayout(LayoutKind.Auto)] struct UVectorbyte { public byte A; public Vector<byte> V; public byte B; public long C; }
struct NVectorbyte { public byte A; public AVectorbyte S; }
class CVectorbyte { public byte A; public Vector<byte> V; public byte B; }
struct AVectordouble { public byte A; public Vector<double> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=1)] struct PVectordouble { public byte A; public Vector<double> V; public byte B; }
[StructLayout(LayoutKind.Sequential, Pack=8)] struct QVectordouble { public byte A; public Vector<double> V; }
[StructLayout(LayoutKind.Auto)] struct UVectordouble { public byte A; public Vector<double> V; public byte B; public long C; }
struct NVectordouble { public byte A; public AVectordouble S; }
class CVectordouble { public byte A; public Vector<double> V; public byte B; }
unsafe static class P { static long Off<T,F>(ref T t, ref F f) => (long)Unsafe.ByteOffset(ref Unsafe.As<T,byte>(ref t), ref Unsafe.As<F,byte>(ref f));
 static void Main(){
 { AVector64byte a=default; PVector64byte p=default; QVector64byte q=default; UVector64byte u=default; NVector64byte m=default; (Vector64<byte>,byte) t=default; (byte,Vector64<byte>) t2=default; Vector64<byte>? nu=default; var arr=new AVector64byte[2];
  Console.WriteLine("Vector64byte: size "+Unsafe.SizeOf<Vector64<byte>>()+" A "+Unsafe.SizeOf<AVector64byte>()+"@"+Off(ref a,ref a.V)+","+Off(ref a,ref a.B)+" P "+Unsafe.SizeOf<PVector64byte>()+"@"+Off(ref p,ref p.V)+" Q "+Unsafe.SizeOf<QVector64byte>()+"@"+Off(ref q,ref q.V)+" U "+Unsafe.SizeOf<UVector64byte>()+" N "+Unsafe.SizeOf<NVector64byte>()+"@"+Off(ref m,ref m.S)+" t "+Unsafe.SizeOf<(Vector64<byte>,byte)>()+" t2 "+Unsafe.SizeOf<(byte,Vector64<byte>)>()+" nu "+Unsafe.SizeOf<Vector64<byte>?>()+" stride "+(long)Unsafe.ByteOffset(ref Unsafe.As<AVector64byte,byte>(ref arr[0]),ref Unsafe.As<AVector64byte,byte>(ref arr[1]))); }
 { AVector64double a=default; PVector64double p=default; QVector64double q=default; UVector64double u=default; NVector64double m=default; (Vector64<double>,byte) t=default; (byte,Vector64<double>) t2=default; Vector64<double>? nu=default; var arr=new AVector64double[2];
  Console.WriteLine("Vector64double: size "+Unsafe.SizeOf<Vector64<double>>()+" A "+Unsafe.SizeOf<AVector64double>()+"@"+Off(ref a,ref a.V)+","+Off(ref a,ref a.B)+" P "+Unsafe.SizeOf<PVector64double>()+"@"+Off(ref p,ref p.V)+" Q "+Unsafe.SizeOf<QVector64double>()+"@"+Off(ref q,ref q.V)+" U "+Unsafe.SizeOf<UVector64double>()+" N "+Unsafe.SizeOf<NVector64double>()+"@"+Off(ref m,ref m.S)+" t "+Unsafe.SizeOf<(Vector64<double>,byte)>()+" t2 "+Unsafe.SizeOf<(byte,Vector64<double>)>()+" nu "+Unsafe.SizeOf<Vector64<double>?>()+" stride "+(long)Unsafe.ByteOffset(ref Unsafe.As<AVector64double,byte>(ref arr[0]),ref Unsafe.As<AVector64double,byte>(ref arr[1]))); }
 { AVector128byte a=default; PVector128byte p=default; QVector128byte q=default; UVector128byte u=default; NVector128byte m=default; (Vector128<byte>,byte) t=default; (byte,Vector128<byte>) t2=default; Vector128<byte>? nu=default; var arr=new AVector128byte[2];
  Console.WriteLine("Vector128byte: size "+Unsafe.SizeOf<Vector128<byte>>()+" A "+Unsafe.SizeOf<AVector128byte>()+"@"+Off(ref a,ref a.V)+","+Off(ref a,ref a.B)+" P "+Unsafe.SizeOf<PVector128byte>()+"@"+Off(ref p,ref p.V)+" Q "+Unsafe.SizeOf<QVector128byte>()+"@"+Off(ref q,ref q.V)+" U "+Unsafe.SizeOf<UVector128byte>()+" N "+Unsafe.SizeOf<NVector128byte>()+"@"+Off(ref m,ref m.S)+" t "+Unsafe.SizeOf<(Vector128<byte>,byte)>()+" t2 "+Unsafe.SizeOf<(byte,Vector128<byte>)>()+" nu "+Unsafe.SizeOf<Vector128<byte>?>()+" stride "+(long)Unsafe.ByteOffset(ref Unsafe.As<AVector128byte,byte>(ref arr[0]),ref Unsafe.As<AVector128byte,byte>(ref arr[1]))); }
 { AVector128double a=default; PVector128double p=default; QVector128double q=default; UVector128double u=default; NVector128double m=default; (Vector128<double>,byte) t=default; (byte,Vector128<double>) t2=default; Vector128<double>? nu=default; var arr=new AVector128double[2];
  Console.WriteLine("Vector128double: size "+Unsafe.SizeOf<Vector128<double>>()+" A "+Unsafe.SizeOf<AVector128double>()+"@"+Off(ref a,ref a.V)+","+Off(ref a,ref a.B)+" P "+Unsafe.SizeOf<PVector128double>()+"@"+Off(ref p,ref p.V)+" Q "+Unsafe.SizeOf<QVector128double>()+"@"+Off(ref q,ref q.V)+" U "+Unsafe.SizeOf<UVector128double>()+" N "+Unsafe.SizeOf<NVector128double>()+"@"+Off(ref m,ref m.S)+" t "+Unsafe.SizeOf<(Vector128<double>,byte)>()+" t2 "+Unsafe.SizeOf<(byte,Vector128<double>)>()+" nu "+Unsafe.SizeOf<Vector128<double>?>()+" stride "+(long)Unsafe.ByteOffset(ref Unsafe.As<AVector128double,byte>(ref arr[0]),ref Unsafe.As<AVector128double,byte>(ref arr[1]))); }
 { AVector256byte a=default; PVector256byte p=default; QVector256byte q=default; UVector256byte u=default; NVector256byte m=default; (Vector256<byte>,byte) t=default; (byte,Vector256<byte>) t2=default; Vector256<byte>? nu=default; var arr=new AVector256byte[2];
  Console.WriteLine("Vector256byte: size "+Unsafe.SizeOf<Vector256<byte>>()+" A "+Unsafe.SizeOf<AVector256byte>()+"@"+Off(ref a,ref a.V)+","+Off(ref a,ref a.B)+" P "+Unsafe.SizeOf<PVector256byte>()+"@"+Off(ref p,ref p.V)+" Q "+Unsafe.SizeOf<QVector256byte>()+"@"+Off(ref q,ref q.V)+" U "+Unsafe.SizeOf<UVector256byte>()+" N "+Unsafe.SizeOf<NVector256byte>()+"@"+Off(ref m,ref m.S)+" t "+Unsafe.SizeOf<(Vector256<byte>,byte)>()+" t2 "+Unsafe.SizeOf<(byte,Vector256<byte>)>()+" nu "+Unsafe.SizeOf<Vector256<byte>?>()+" stride "+(long)Unsafe.ByteOffset(ref Unsafe.As<AVector256byte,byte>(ref arr[0]),ref Unsafe.As<AVector256byte,byte>(ref arr[1]))); }
 { AVector256double a=default; PVector256double p=default; QVector256double q=default; UVector256double u=default; NVector256double m=default; (Vector256<double>,byte) t=default; (byte,Vector256<double>) t2=default; Vector256<double>? nu=default; var arr=new AVector256double[2];
  Console.WriteLine("Vector256double: size "+Unsafe.SizeOf<Vector256<double>>()+" A "+Unsafe.SizeOf<AVector256double>()+"@"+Off(ref a,ref a.V)+","+Off(ref a,ref a.B)+" P "+Unsafe.SizeOf<PVector256double>()+"@"+Off(ref p,ref p.V)+" Q "+Unsafe.SizeOf<QVector256double>()+"@"+Off(ref q,ref q.V)+" U "+Unsafe.SizeOf<UVector256double>()+" N "+Unsafe.SizeOf<NVector256double>()+"@"+Off(ref m,ref m.S)+" t "+Unsafe.SizeOf<(Vector256<double>,byte)>()+" t2 "+Unsafe.SizeOf<(byte,Vector256<double>)>()+" nu "+Unsafe.SizeOf<Vector256<double>?>()+" stride "+(long)Unsafe.ByteOffset(ref Unsafe.As<AVector256double,byte>(ref arr[0]),ref Unsafe.As<AVector256double,byte>(ref arr[1]))); }
 { AVector512byte a=default; PVector512byte p=default; QVector512byte q=default; UVector512byte u=default; NVector512byte m=default; (Vector512<byte>,byte) t=default; (byte,Vector512<byte>) t2=default; Vector512<byte>? nu=default; var arr=new AVector512byte[2];
  Console.WriteLine("Vector512byte: size "+Unsafe.SizeOf<Vector512<byte>>()+" A "+Unsafe.SizeOf<AVector512byte>()+"@"+Off(ref a,ref a.V)+","+Off(ref a,ref a.B)+" P "+Unsafe.SizeOf<PVector512byte>()+"@"+Off(ref p,ref p.V)+" Q "+Unsafe.SizeOf<QVector512byte>()+"@"+Off(ref q,ref q.V)+" U "+Unsafe.SizeOf<UVector512byte>()+" N "+Unsafe.SizeOf<NVector512byte>()+"@"+Off(ref m,ref m.S)+" t "+Unsafe.SizeOf<(Vector512<byte>,byte)>()+" t2 "+Unsafe.SizeOf<(byte,Vector512<byte>)>()+" nu "+Unsafe.SizeOf<Vector512<byte>?>()+" stride "+(long)Unsafe.ByteOffset(ref Unsafe.As<AVector512byte,byte>(ref arr[0]),ref Unsafe.As<AVector512byte,byte>(ref arr[1]))); }
 { AVector512double a=default; PVector512double p=default; QVector512double q=default; UVector512double u=default; NVector512double m=default; (Vector512<double>,byte) t=default; (byte,Vector512<double>) t2=default; Vector512<double>? nu=default; var arr=new AVector512double[2];
  Console.WriteLine("Vector512double: size "+Unsafe.SizeOf<Vector512<double>>()+" A "+Unsafe.SizeOf<AVector512double>()+"@"+Off(ref a,ref a.V)+","+Off(ref a,ref a.B)+" P "+Unsafe.SizeOf<PVector512double>()+"@"+Off(ref p,ref p.V)+" Q "+Unsafe.SizeOf<QVector512double>()+"@"+Off(ref q,ref q.V)+" U "+Unsafe.SizeOf<UVector512double>()+" N "+Unsafe.SizeOf<NVector512double>()+"@"+Off(ref m,ref m.S)+" t "+Unsafe.SizeOf<(Vector512<double>,byte)>()+" t2 "+Unsafe.SizeOf<(byte,Vector512<double>)>()+" nu "+Unsafe.SizeOf<Vector512<double>?>()+" stride "+(long)Unsafe.ByteOffset(ref Unsafe.As<AVector512double,byte>(ref arr[0]),ref Unsafe.As<AVector512double,byte>(ref arr[1]))); }
 { AVectorbyte a=default; PVectorbyte p=default; QVectorbyte q=default; UVectorbyte u=default; NVectorbyte m=default; (Vector<byte>,byte) t=default; (byte,Vector<byte>) t2=default; Vector<byte>? nu=default; var arr=new AVectorbyte[2];
  Console.WriteLine("Vectorbyte: size "+Unsafe.SizeOf<Vector<byte>>()+" A "+Unsafe.SizeOf<AVectorbyte>()+"@"+Off(ref a,ref a.V)+","+Off(ref a,ref a.B)+" P "+Unsafe.SizeOf<PVectorbyte>()+"@"+Off(ref p,ref p.V)+" Q "+Unsafe.SizeOf<QVectorbyte>()+"@"+Off(ref q,ref q.V)+" U "+Unsafe.SizeOf<UVectorbyte>()+" N "+Unsafe.SizeOf<NVectorbyte>()+"@"+Off(ref m,ref m.S)+" t "+Unsafe.SizeOf<(Vector<byte>,byte)>()+" t2 "+Unsafe.SizeOf<(byte,Vector<byte>)>()+" nu "+Unsafe.SizeOf<Vector<byte>?>()+" stride "+(long)Unsafe.ByteOffset(ref Unsafe.As<AVectorbyte,byte>(ref arr[0]),ref Unsafe.As<AVectorbyte,byte>(ref arr[1]))); }
 { AVectordouble a=default; PVectordouble p=default; QVectordouble q=default; UVectordouble u=default; NVectordouble m=default; (Vector<double>,byte) t=default; (byte,Vector<double>) t2=default; Vector<double>? nu=default; var arr=new AVectordouble[2];
  Console.WriteLine("Vectordouble: size "+Unsafe.SizeOf<Vector<double>>()+" A "+Unsafe.SizeOf<AVectordouble>()+"@"+Off(ref a,ref a.V)+","+Off(ref a,ref a.B)+" P "+Unsafe.SizeOf<PVectordouble>()+"@"+Off(ref p,ref p.V)+" Q "+Unsafe.SizeOf<QVectordouble>()+"@"+Off(ref q,ref q.V)+" U "+Unsafe.SizeOf<UVectordouble>()+" N "+Unsafe.SizeOf<NVectordouble>()+"@"+Off(ref m,ref m.S)+" t "+Unsafe.SizeOf<(Vector<double>,byte)>()+" t2 "+Unsafe.SizeOf<(byte,Vector<double>)>()+" nu "+Unsafe.SizeOf<Vector<double>?>()+" stride "+(long)Unsafe.ByteOffset(ref Unsafe.As<AVectordouble,byte>(ref arr[0]),ref Unsafe.As<AVectordouble,byte>(ref arr[1]))); }
 }}
