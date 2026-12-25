using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

int[] lengths = [0, 1, 2, 5, 9, 25, 127, 255, 2048, 4096, 8192, 16384, 32768];
long acc = 0;
foreach (int len in lengths)
{
    char fill = (char)('A' + (len % 26));
    string s = new string(fill, len);
    char nul = Unsafe.Add(ref MemoryMarshal.GetReference(s.AsSpan()), len);
    if (nul != '\0') Console.WriteLine($"NUL-ERR len={len}");
    if (len > 0 && (s[0] != fill || s[len - 1] != fill)) Console.WriteLine($"CHAR-ERR len={len}");
    acc = acc * 31 + s.Length + nul;
}

var raw = new byte[1024];
for (int i = 0; i < raw.Length; i++) raw[i] = (byte)(i * 37 + 11);
string hex = Convert.ToHexString(raw);
if (Unsafe.Add(ref MemoryMarshal.GetReference(hex.AsSpan()), hex.Length) != '\0') Console.WriteLine("HEX-NUL-ERR");
acc += hex.Length + hex[0] + hex[^1];

var utf8 = new byte[2048];
for (int i = 0; i < utf8.Length; i++) utf8[i] = (byte)('a' + (i % 26));
string dec = Encoding.UTF8.GetString(utf8);
if (Unsafe.Add(ref MemoryMarshal.GetReference(dec.AsSpan()), dec.Length) != '\0') Console.WriteLine("UTF8-NUL-ERR");
acc += dec.Length + dec[0] + dec[^1];

Console.WriteLine($"acc={acc}");
Console.WriteLine($"enumX={(MyFlags.A | MyFlags.C).ToString("X")}");
Console.WriteLine($"enumF={(MyFlags.A | MyFlags.C).ToString("F")}");

[Flags]
enum MyFlags { None = 0, A = 1, B = 2, C = 4 }
