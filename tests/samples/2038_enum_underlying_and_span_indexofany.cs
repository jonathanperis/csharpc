using System;

static void PrintArr<T>(string label, Array arr)
{
    var typed = (T[])arr;
    Console.WriteLine($"{label} [{arr.GetType().Name}]: {string.Join(",", typed)}");
}

static Array GetGeneric<T>() where T : struct, Enum => Enum.GetValuesAsUnderlyingType<T>();

// 1. Enum.GetValuesAsUnderlyingType across all 8 underlying types (generic, typeof, and runtime Type).
PrintArr<sbyte>("sbyte-gen", Enum.GetValuesAsUnderlyingType<ESByte>());
PrintArr<sbyte>("sbyte-tof", Enum.GetValuesAsUnderlyingType(typeof(ESByte)));
PrintArr<sbyte>("sbyte-rt", Enum.GetValuesAsUnderlyingType(GetRuntimeType(typeof(ESByte))));
PrintArr<byte>("byte-gen", Enum.GetValuesAsUnderlyingType<EByte>());
PrintArr<byte>("byte-rt", Enum.GetValuesAsUnderlyingType(GetRuntimeType(typeof(EByte))));
PrintArr<short>("short-gen", Enum.GetValuesAsUnderlyingType<EShort>());
PrintArr<short>("short-rt", Enum.GetValuesAsUnderlyingType(GetRuntimeType(typeof(EShort))));
PrintArr<ushort>("ushort-gen", Enum.GetValuesAsUnderlyingType<EUShort>());
PrintArr<ushort>("ushort-rt", Enum.GetValuesAsUnderlyingType(GetRuntimeType(typeof(EUShort))));
PrintArr<int>("int-gen", Enum.GetValuesAsUnderlyingType<EInt>());
PrintArr<int>("int-tof", Enum.GetValuesAsUnderlyingType(typeof(EInt)));
PrintArr<int>("int-rt", Enum.GetValuesAsUnderlyingType(GetRuntimeType(typeof(EInt))));
PrintArr<int>("int-wrap", GetGeneric<EInt>());
PrintArr<uint>("uint-gen", Enum.GetValuesAsUnderlyingType<EUInt>());
PrintArr<uint>("uint-rt", Enum.GetValuesAsUnderlyingType(GetRuntimeType(typeof(EUInt))));
PrintArr<long>("long-gen", Enum.GetValuesAsUnderlyingType<ELong>());
PrintArr<long>("long-rt", Enum.GetValuesAsUnderlyingType(GetRuntimeType(typeof(ELong))));
PrintArr<ulong>("ulong-gen", Enum.GetValuesAsUnderlyingType<EULong>());
PrintArr<ulong>("ulong-rt", Enum.GetValuesAsUnderlyingType(GetRuntimeType(typeof(EULong))));
PrintArr<int>("dup-gen", Enum.GetValuesAsUnderlyingType<EDup>());
PrintArr<int>("dup-rt", Enum.GetValuesAsUnderlyingType(GetRuntimeType(typeof(EDup))));
PrintArr<int>("empty-gen", Enum.GetValuesAsUnderlyingType<EEmpty>());
PrintArr<int>("empty-rt", Enum.GetValuesAsUnderlyingType(GetRuntimeType(typeof(EEmpty))));

// 2. MemoryExtensions Span<T> search overloads.
Span<byte> bytes = "a,b;c"u8.ToArray();
Console.WriteLine($"idx-b: {MemoryExtensions.IndexOfAny(bytes, ";,"u8)} {bytes.IndexOfAny(";,"u8)} {bytes.IndexOfAny((byte)';', (byte)',')} {bytes.IndexOfAny((byte)'x', (byte)'b', (byte)';')}");
Console.WriteLine($"lidx-b: {MemoryExtensions.LastIndexOfAny(bytes, ";,"u8)} {bytes.LastIndexOfAny((byte)',', (byte)'a')} {bytes.LastIndexOfAny((byte)'z', (byte)'a', (byte)'b')}");
Console.WriteLine($"ex-b: {MemoryExtensions.IndexOfAnyExcept(bytes, (byte)'a')} {bytes.IndexOfAnyExcept((byte)'a', (byte)',')} {bytes.IndexOfAnyExcept((byte)'a', (byte)',', (byte)'b')} {MemoryExtensions.IndexOfAnyExcept(bytes, "a,b"u8)}");
Console.WriteLine($"lex-b: {MemoryExtensions.LastIndexOfAnyExcept(bytes, (byte)'c')} {bytes.LastIndexOfAnyExcept((byte)'c', (byte)';')} {bytes.LastIndexOfAnyExcept((byte)'c', (byte)';', (byte)'b')} {MemoryExtensions.LastIndexOfAnyExcept(bytes, ";c"u8)}");
Console.WriteLine($"cnt-b: {MemoryExtensions.ContainsAny(bytes, (byte)'z', (byte)';')} {MemoryExtensions.ContainsAny(bytes, (byte)'z', (byte)'q', (byte)'b')} {MemoryExtensions.ContainsAnyExcept(bytes, (byte)'a')} {MemoryExtensions.ContainsAnyExcept(bytes, (byte)'a', (byte)',')} {MemoryExtensions.ContainsAnyExcept(bytes, (byte)'a', (byte)',', (byte)'b')}");
Console.WriteLine($"rng-b: {MemoryExtensions.IndexOfAnyInRange(bytes, (byte)'b', (byte)'z')} {MemoryExtensions.IndexOfAnyExceptInRange(bytes, (byte)'a', (byte)'z')} {MemoryExtensions.ContainsAnyInRange(bytes, (byte)'x', (byte)'z')} {MemoryExtensions.ContainsAnyExceptInRange(bytes, (byte)' ', (byte)'~')}");

Span<char> chars = "hello,world!".ToCharArray();
Console.WriteLine($"char: {MemoryExtensions.IndexOfAny(chars, "!,")} {MemoryExtensions.LastIndexOfAny(chars, "!,")} {MemoryExtensions.IndexOfAnyExcept(chars, "helo")} {MemoryExtensions.LastIndexOfAnyExcept(chars, "!dlrow")}");

Span<int> ints = new[] { 10, 20, 30, 40, 20 };
Console.WriteLine($"int: {MemoryExtensions.IndexOfAny(ints, new[] { 99, 30 })} {MemoryExtensions.LastIndexOfAny(ints, new[] { 20, 99 })} {MemoryExtensions.IndexOfAnyExcept(ints, new[] { 10, 20 })} {MemoryExtensions.LastIndexOfAnyExcept(ints, new[] { 20, 40 })}");

static Type GetRuntimeType(Type t) => t;

enum ESByte : sbyte { Min = -128, Neg = -1, Zero = 0, One = 1, Max = 127 }
enum EByte : byte { High = 200, Zero = 0, Mid = 5 }
enum EShort : short { Min = -32768, Neg = -2, Zero = 0, Max = 32767 }
enum EUShort : ushort { High = 65000, Zero = 0, Low = 1 }
enum EInt { Neg2 = -2, Neg1 = -1, Zero = 0, One = 1, Max = int.MaxValue, Min = int.MinValue }
enum EUInt : uint { High = uint.MaxValue, Zero = 0, Mid = 42 }
enum ELong : long { Min = long.MinValue, Neg = -1, Zero = 0, One = 1, Max = long.MaxValue }
enum EULong : ulong { High = ulong.MaxValue, Zero = 0, Mid = 99 }
enum EDup { A = 1, B = -1, C = 1, D = 0 }
enum EEmpty { }
