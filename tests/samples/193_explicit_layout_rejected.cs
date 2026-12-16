// Explicit layouts of classes (including overlapping union fields) are supported via ByteOffset field
// layout, matching structs (536_struct_explicit_layout, 720_struct_overlapping_packed_layout).
using System.Runtime.InteropServices;

var u = new U();
u.I = 0x41424344;
Console.WriteLine(u.B0);

[StructLayout(LayoutKind.Explicit)]
class U { [FieldOffset(0)] public int I; [FieldOffset(0)] public byte B0; }
