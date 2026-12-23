// System.Buffers.Binary.BinaryPrimitives: endianness-aware reads and writes over byte spans. Every
// csharpc target is little-endian. Too-short spans throw ArgumentOutOfRangeException("length"), as
// .NET's MemoryMarshal.Read/Write do; the Try* forms return false instead.
#nullable disable
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    [Shadows("System.Buffers.Binary.BinaryPrimitives")]
    public static class BinaryPrimitivesImpl
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static sbyte ReverseEndianness(sbyte value) => value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static byte ReverseEndianness(byte value) => value;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static short ReverseEndianness(short value) => (short)ReverseEndianness((ushort)value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort ReverseEndianness(ushort value) => (ushort)((value >> 8) | (value << 8));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static char ReverseEndianness(char value) => (char)ReverseEndianness((ushort)value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReverseEndianness(int value) => (int)ReverseEndianness((uint)value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint ReverseEndianness(uint value) =>
            (value >> 24) | ((value >> 8) & 0x0000FF00u) | ((value << 8) & 0x00FF0000u) | (value << 24);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long ReverseEndianness(long value) => (long)ReverseEndianness((ulong)value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong ReverseEndianness(ulong value) =>
            ((ulong)ReverseEndianness((uint)value) << 32) | ReverseEndianness((uint)(value >> 32));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nint ReverseEndianness(nint value) => IntPtr.Size == 8 ? (nint)ReverseEndianness((long)value) : (nint)ReverseEndianness((int)value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nuint ReverseEndianness(nuint value) => UIntPtr.Size == 8 ? (nuint)ReverseEndianness((ulong)value) : (nuint)ReverseEndianness((uint)value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static UInt128 ReverseEndianness(UInt128 value) => new UInt128(ReverseEndianness((ulong)value), ReverseEndianness((ulong)(value >> 64)));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Int128 ReverseEndianness(Int128 value) => (Int128)ReverseEndianness((UInt128)value);

        private static bool ReverseBackward<T>(ReadOnlySpan<T> source, Span<T> destination)
        {
            ref T src = ref MemoryMarshal.GetReference(source);
            ref T dst = ref MemoryMarshal.GetReference(destination);
            return Unsafe.IsAddressGreaterThan(ref dst, ref src)
                && (ulong)Unsafe.ByteOffset(ref src, ref dst) < (ulong)source.Length * (uint)Unsafe.SizeOf<T>();
        }

        // The span forms: element by element; overlapping source and destination are handled like Buffer.Memmove,
        // and a too-short destination is .NET's ArgumentException for "destination".
        public static void ReverseEndianness(ReadOnlySpan<short> source, Span<short> destination)
        {
            if (destination.Length < source.Length) DestinationTooShort();
            ref short src = ref MemoryMarshal.GetReference(source);
            ref short dst = ref MemoryMarshal.GetReference(destination);
            if (ReverseBackward(source, destination))
                for (int i = source.Length - 1; i >= 0; i--) Unsafe.Add(ref dst, i) = ReverseEndianness(Unsafe.Add(ref src, i));
            else
                for (int i = 0; i < source.Length; i++) Unsafe.Add(ref dst, i) = ReverseEndianness(Unsafe.Add(ref src, i));
        }
        public static void ReverseEndianness(ReadOnlySpan<ushort> source, Span<ushort> destination)
        {
            if (destination.Length < source.Length) DestinationTooShort();
            ref ushort src = ref MemoryMarshal.GetReference(source);
            ref ushort dst = ref MemoryMarshal.GetReference(destination);
            if (ReverseBackward(source, destination))
                for (int i = source.Length - 1; i >= 0; i--) Unsafe.Add(ref dst, i) = ReverseEndianness(Unsafe.Add(ref src, i));
            else
                for (int i = 0; i < source.Length; i++) Unsafe.Add(ref dst, i) = ReverseEndianness(Unsafe.Add(ref src, i));
        }
        public static void ReverseEndianness(ReadOnlySpan<int> source, Span<int> destination)
        {
            if (destination.Length < source.Length) DestinationTooShort();
            ref int src = ref MemoryMarshal.GetReference(source);
            ref int dst = ref MemoryMarshal.GetReference(destination);
            if (ReverseBackward(source, destination))
                for (int i = source.Length - 1; i >= 0; i--) Unsafe.Add(ref dst, i) = ReverseEndianness(Unsafe.Add(ref src, i));
            else
                for (int i = 0; i < source.Length; i++) Unsafe.Add(ref dst, i) = ReverseEndianness(Unsafe.Add(ref src, i));
        }
        public static void ReverseEndianness(ReadOnlySpan<uint> source, Span<uint> destination)
        {
            if (destination.Length < source.Length) DestinationTooShort();
            ref uint src = ref MemoryMarshal.GetReference(source);
            ref uint dst = ref MemoryMarshal.GetReference(destination);
            if (ReverseBackward(source, destination))
                for (int i = source.Length - 1; i >= 0; i--) Unsafe.Add(ref dst, i) = ReverseEndianness(Unsafe.Add(ref src, i));
            else
                for (int i = 0; i < source.Length; i++) Unsafe.Add(ref dst, i) = ReverseEndianness(Unsafe.Add(ref src, i));
        }
        public static void ReverseEndianness(ReadOnlySpan<long> source, Span<long> destination)
        {
            if (destination.Length < source.Length) DestinationTooShort();
            ref long src = ref MemoryMarshal.GetReference(source);
            ref long dst = ref MemoryMarshal.GetReference(destination);
            if (ReverseBackward(source, destination))
                for (int i = source.Length - 1; i >= 0; i--) Unsafe.Add(ref dst, i) = ReverseEndianness(Unsafe.Add(ref src, i));
            else
                for (int i = 0; i < source.Length; i++) Unsafe.Add(ref dst, i) = ReverseEndianness(Unsafe.Add(ref src, i));
        }
        public static void ReverseEndianness(ReadOnlySpan<ulong> source, Span<ulong> destination)
        {
            if (destination.Length < source.Length) DestinationTooShort();
            ref ulong src = ref MemoryMarshal.GetReference(source);
            ref ulong dst = ref MemoryMarshal.GetReference(destination);
            if (ReverseBackward(source, destination))
                for (int i = source.Length - 1; i >= 0; i--) Unsafe.Add(ref dst, i) = ReverseEndianness(Unsafe.Add(ref src, i));
            else
                for (int i = 0; i < source.Length; i++) Unsafe.Add(ref dst, i) = ReverseEndianness(Unsafe.Add(ref src, i));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DestinationTooShort() => throw new ArgumentException("Not enough space available in the buffer.", "destination");

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TooShort() => throw new ArgumentOutOfRangeException("length");

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ushort LoadU16(ReadOnlySpan<byte> source)
        {
            if ((uint)source.Length < 2u) TooShort();
            return Unsafe.ReadUnaligned<ushort>(ref MemoryMarshal.GetReference(source));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint LoadU32(ReadOnlySpan<byte> source)
        {
            if ((uint)source.Length < 4u) TooShort();
            return Unsafe.ReadUnaligned<uint>(ref MemoryMarshal.GetReference(source));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong LoadU64(ReadOnlySpan<byte> source)
        {
            if ((uint)source.Length < 8u) TooShort();
            return Unsafe.ReadUnaligned<ulong>(ref MemoryMarshal.GetReference(source));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nuint LoadUPtr(ReadOnlySpan<byte> source)
        {
            if ((uint)source.Length < (uint)IntPtr.Size) TooShort();
            return Unsafe.ReadUnaligned<nuint>(ref MemoryMarshal.GetReference(source));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StoreU16(Span<byte> destination, ushort value)
        {
            if ((uint)destination.Length < 2u) TooShort();
            Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(destination), value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StoreU32(Span<byte> destination, uint value)
        {
            if ((uint)destination.Length < 4u) TooShort();
            Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(destination), value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StoreU64(Span<byte> destination, ulong value)
        {
            if ((uint)destination.Length < 8u) TooShort();
            Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(destination), value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StoreUPtr(Span<byte> destination, nuint value)
        {
            if ((uint)destination.Length < (uint)IntPtr.Size) TooShort();
            Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(destination), value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryLoadU16(ReadOnlySpan<byte> source, out ushort value)
        {
            if ((uint)source.Length < 2u) { value = 0; return false; }
            value = Unsafe.ReadUnaligned<ushort>(ref MemoryMarshal.GetReference(source));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryLoadU32(ReadOnlySpan<byte> source, out uint value)
        {
            if ((uint)source.Length < 4u) { value = 0; return false; }
            value = Unsafe.ReadUnaligned<uint>(ref MemoryMarshal.GetReference(source));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryLoadU64(ReadOnlySpan<byte> source, out ulong value)
        {
            if ((uint)source.Length < 8u) { value = 0; return false; }
            value = Unsafe.ReadUnaligned<ulong>(ref MemoryMarshal.GetReference(source));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryLoadUPtr(ReadOnlySpan<byte> source, out nuint value)
        {
            if ((uint)source.Length < (uint)IntPtr.Size) { value = 0; return false; }
            value = Unsafe.ReadUnaligned<nuint>(ref MemoryMarshal.GetReference(source));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryStoreU16(Span<byte> destination, ushort value)
        {
            if ((uint)destination.Length < 2u) return false;
            Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(destination), value);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryStoreU32(Span<byte> destination, uint value)
        {
            if ((uint)destination.Length < 4u) return false;
            Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(destination), value);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryStoreU64(Span<byte> destination, ulong value)
        {
            if ((uint)destination.Length < 8u) return false;
            Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(destination), value);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryStoreUPtr(Span<byte> destination, nuint value)
        {
            if ((uint)destination.Length < (uint)IntPtr.Size) return false;
            Unsafe.WriteUnaligned(ref MemoryMarshal.GetReference(destination), value);
            return true;
        }

        // ---- little endian ----
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static short ReadInt16LittleEndian(ReadOnlySpan<byte> source) => (short)LoadU16(source);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort ReadUInt16LittleEndian(ReadOnlySpan<byte> source) => LoadU16(source);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReadInt32LittleEndian(ReadOnlySpan<byte> source) => (int)LoadU32(source);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint ReadUInt32LittleEndian(ReadOnlySpan<byte> source) => LoadU32(source);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long ReadInt64LittleEndian(ReadOnlySpan<byte> source) => (long)LoadU64(source);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong ReadUInt64LittleEndian(ReadOnlySpan<byte> source) => LoadU64(source);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float ReadSingleLittleEndian(ReadOnlySpan<byte> source) => CoreIntrinsics.BitsToSingle((int)LoadU32(source));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double ReadDoubleLittleEndian(ReadOnlySpan<byte> source) => CoreIntrinsics.BitsToDouble((long)LoadU64(source));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteInt16LittleEndian(Span<byte> destination, short value) => StoreU16(destination, (ushort)value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteUInt16LittleEndian(Span<byte> destination, ushort value) => StoreU16(destination, value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteInt32LittleEndian(Span<byte> destination, int value) => StoreU32(destination, (uint)value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteUInt32LittleEndian(Span<byte> destination, uint value) => StoreU32(destination, value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteInt64LittleEndian(Span<byte> destination, long value) => StoreU64(destination, (ulong)value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteUInt64LittleEndian(Span<byte> destination, ulong value) => StoreU64(destination, value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteSingleLittleEndian(Span<byte> destination, float value) => StoreU32(destination, (uint)CoreIntrinsics.SingleToBits(value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteDoubleLittleEndian(Span<byte> destination, double value) => StoreU64(destination, (ulong)CoreIntrinsics.DoubleToBits(value));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadInt16LittleEndian(ReadOnlySpan<byte> source, out short value) { bool ok = TryLoadU16(source, out ushort v); value = (short)v; return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadUInt16LittleEndian(ReadOnlySpan<byte> source, out ushort value) => TryLoadU16(source, out value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadInt32LittleEndian(ReadOnlySpan<byte> source, out int value) { bool ok = TryLoadU32(source, out uint v); value = (int)v; return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadUInt32LittleEndian(ReadOnlySpan<byte> source, out uint value) => TryLoadU32(source, out value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadInt64LittleEndian(ReadOnlySpan<byte> source, out long value) { bool ok = TryLoadU64(source, out ulong v); value = (long)v; return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadUInt64LittleEndian(ReadOnlySpan<byte> source, out ulong value) => TryLoadU64(source, out value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteInt16LittleEndian(Span<byte> destination, short value) => TryStoreU16(destination, (ushort)value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteUInt16LittleEndian(Span<byte> destination, ushort value) => TryStoreU16(destination, value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteInt32LittleEndian(Span<byte> destination, int value) => TryStoreU32(destination, (uint)value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteUInt32LittleEndian(Span<byte> destination, uint value) => TryStoreU32(destination, value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteInt64LittleEndian(Span<byte> destination, long value) => TryStoreU64(destination, (ulong)value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteUInt64LittleEndian(Span<byte> destination, ulong value) => TryStoreU64(destination, value);

        // ---- big endian ----
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static short ReadInt16BigEndian(ReadOnlySpan<byte> source) => ReverseEndianness((short)LoadU16(source));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort ReadUInt16BigEndian(ReadOnlySpan<byte> source) => ReverseEndianness(LoadU16(source));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ReadInt32BigEndian(ReadOnlySpan<byte> source) => ReverseEndianness((int)LoadU32(source));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint ReadUInt32BigEndian(ReadOnlySpan<byte> source) => ReverseEndianness(LoadU32(source));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long ReadInt64BigEndian(ReadOnlySpan<byte> source) => ReverseEndianness((long)LoadU64(source));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong ReadUInt64BigEndian(ReadOnlySpan<byte> source) => ReverseEndianness(LoadU64(source));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float ReadSingleBigEndian(ReadOnlySpan<byte> source) => CoreIntrinsics.BitsToSingle(ReverseEndianness((int)LoadU32(source)));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double ReadDoubleBigEndian(ReadOnlySpan<byte> source) => CoreIntrinsics.BitsToDouble(ReverseEndianness((long)LoadU64(source)));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteInt16BigEndian(Span<byte> destination, short value) => StoreU16(destination, ReverseEndianness((ushort)value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteUInt16BigEndian(Span<byte> destination, ushort value) => StoreU16(destination, ReverseEndianness(value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteInt32BigEndian(Span<byte> destination, int value) => StoreU32(destination, ReverseEndianness((uint)value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteUInt32BigEndian(Span<byte> destination, uint value) => StoreU32(destination, ReverseEndianness(value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteInt64BigEndian(Span<byte> destination, long value) => StoreU64(destination, ReverseEndianness((ulong)value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteUInt64BigEndian(Span<byte> destination, ulong value) => StoreU64(destination, ReverseEndianness(value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteSingleBigEndian(Span<byte> destination, float value) => StoreU32(destination, ReverseEndianness((uint)CoreIntrinsics.SingleToBits(value)));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteDoubleBigEndian(Span<byte> destination, double value) => StoreU64(destination, ReverseEndianness((ulong)CoreIntrinsics.DoubleToBits(value)));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadInt16BigEndian(ReadOnlySpan<byte> source, out short value) { bool ok = TryLoadU16(source, out ushort v); value = ReverseEndianness((short)v); return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadUInt16BigEndian(ReadOnlySpan<byte> source, out ushort value) { bool ok = TryLoadU16(source, out ushort v); value = ReverseEndianness(v); return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadInt32BigEndian(ReadOnlySpan<byte> source, out int value) { bool ok = TryLoadU32(source, out uint v); value = ReverseEndianness((int)v); return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadUInt32BigEndian(ReadOnlySpan<byte> source, out uint value) { bool ok = TryLoadU32(source, out uint v); value = ReverseEndianness(v); return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadInt64BigEndian(ReadOnlySpan<byte> source, out long value) { bool ok = TryLoadU64(source, out ulong v); value = ReverseEndianness((long)v); return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadUInt64BigEndian(ReadOnlySpan<byte> source, out ulong value) { bool ok = TryLoadU64(source, out ulong v); value = ReverseEndianness(v); return ok; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteInt16BigEndian(Span<byte> destination, short value) => TryStoreU16(destination, ReverseEndianness((ushort)value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteUInt16BigEndian(Span<byte> destination, ushort value) => TryStoreU16(destination, ReverseEndianness(value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteInt32BigEndian(Span<byte> destination, int value) => TryStoreU32(destination, ReverseEndianness((uint)value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteUInt32BigEndian(Span<byte> destination, uint value) => TryStoreU32(destination, ReverseEndianness(value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteInt64BigEndian(Span<byte> destination, long value) => TryStoreU64(destination, ReverseEndianness((ulong)value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteUInt64BigEndian(Span<byte> destination, ulong value) => TryStoreU64(destination, ReverseEndianness(value));

        public static void ReverseEndianness(ReadOnlySpan<nint> source, Span<nint> destination)
        {
            if (destination.Length < source.Length) DestinationTooShort();
            ref nint src = ref MemoryMarshal.GetReference(source);
            ref nint dst = ref MemoryMarshal.GetReference(destination);
            if (ReverseBackward(source, destination))
                for (int i = source.Length - 1; i >= 0; i--) Unsafe.Add(ref dst, i) = ReverseEndianness(Unsafe.Add(ref src, i));
            else
                for (int i = 0; i < source.Length; i++) Unsafe.Add(ref dst, i) = ReverseEndianness(Unsafe.Add(ref src, i));
        }
        public static void ReverseEndianness(ReadOnlySpan<nuint> source, Span<nuint> destination)
        {
            if (destination.Length < source.Length) DestinationTooShort();
            ref nuint src = ref MemoryMarshal.GetReference(source);
            ref nuint dst = ref MemoryMarshal.GetReference(destination);
            if (ReverseBackward(source, destination))
                for (int i = source.Length - 1; i >= 0; i--) Unsafe.Add(ref dst, i) = ReverseEndianness(Unsafe.Add(ref src, i));
            else
                for (int i = 0; i < source.Length; i++) Unsafe.Add(ref dst, i) = ReverseEndianness(Unsafe.Add(ref src, i));
        }
        public static void ReverseEndianness(ReadOnlySpan<Int128> source, Span<Int128> destination)
        {
            if (destination.Length < source.Length) DestinationTooShort();
            if (ReverseBackward(source, destination))
                for (int i = source.Length - 1; i >= 0; i--) destination[i] = ReverseEndianness(source[i]);
            else
                for (int i = 0; i < source.Length; i++) destination[i] = ReverseEndianness(source[i]);
        }
        public static void ReverseEndianness(ReadOnlySpan<UInt128> source, Span<UInt128> destination)
        {
            if (destination.Length < source.Length) DestinationTooShort();
            if (ReverseBackward(source, destination))
                for (int i = source.Length - 1; i >= 0; i--) destination[i] = ReverseEndianness(source[i]);
            else
                for (int i = 0; i < source.Length; i++) destination[i] = ReverseEndianness(source[i]);
        }

        // ---- 128-bit, native-sized and Half values, and the floating-point Try forms ----
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static UInt128 LoadWide(ReadOnlySpan<byte> source)
        {
            if ((uint)source.Length < 16u) TooShort();
            ref byte r = ref MemoryMarshal.GetReference(source);
            ulong lo = Unsafe.ReadUnaligned<ulong>(ref r);
            ulong hi = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, 8));
            return new UInt128(hi, lo);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryLoadWide(ReadOnlySpan<byte> source, out UInt128 value)
        {
            if ((uint)source.Length < 16u) { value = default; return false; }
            ref byte r = ref MemoryMarshal.GetReference(source);
            ulong lo = Unsafe.ReadUnaligned<ulong>(ref r);
            ulong hi = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, 8));
            value = new UInt128(hi, lo);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StoreWide(Span<byte> destination, UInt128 value)
        {
            if ((uint)destination.Length < 16u) TooShort();
            ref byte r = ref MemoryMarshal.GetReference(destination);
            Unsafe.WriteUnaligned(ref r, (ulong)value);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref r, 8), (ulong)(value >> 64));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryStoreWide(Span<byte> destination, UInt128 value)
        {
            if ((uint)destination.Length < 16u) return false;
            ref byte r = ref MemoryMarshal.GetReference(destination);
            Unsafe.WriteUnaligned(ref r, (ulong)value);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref r, 8), (ulong)(value >> 64));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static UInt128 ReadUInt128LittleEndian(ReadOnlySpan<byte> source) => LoadWide(source);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Int128 ReadInt128LittleEndian(ReadOnlySpan<byte> source) => (Int128)LoadWide(source);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static UInt128 ReadUInt128BigEndian(ReadOnlySpan<byte> source) => ReverseEndianness(LoadWide(source));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Int128 ReadInt128BigEndian(ReadOnlySpan<byte> source) => (Int128)ReverseEndianness(LoadWide(source));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteUInt128LittleEndian(Span<byte> destination, UInt128 value) => StoreWide(destination, value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteInt128LittleEndian(Span<byte> destination, Int128 value) => StoreWide(destination, (UInt128)value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteUInt128BigEndian(Span<byte> destination, UInt128 value) => StoreWide(destination, ReverseEndianness(value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteInt128BigEndian(Span<byte> destination, Int128 value) => StoreWide(destination, ReverseEndianness((UInt128)value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadUInt128LittleEndian(ReadOnlySpan<byte> source, out UInt128 value) => TryLoadWide(source, out value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadInt128LittleEndian(ReadOnlySpan<byte> source, out Int128 value) { bool ok = TryLoadWide(source, out UInt128 v); value = (Int128)v; return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadUInt128BigEndian(ReadOnlySpan<byte> source, out UInt128 value) { bool ok = TryLoadWide(source, out UInt128 v); value = ReverseEndianness(v); return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadInt128BigEndian(ReadOnlySpan<byte> source, out Int128 value) { bool ok = TryLoadWide(source, out UInt128 v); value = (Int128)ReverseEndianness(v); return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteUInt128LittleEndian(Span<byte> destination, UInt128 value) => TryStoreWide(destination, value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteInt128LittleEndian(Span<byte> destination, Int128 value) => TryStoreWide(destination, (UInt128)value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteUInt128BigEndian(Span<byte> destination, UInt128 value) => TryStoreWide(destination, ReverseEndianness(value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteInt128BigEndian(Span<byte> destination, Int128 value) => TryStoreWide(destination, ReverseEndianness((UInt128)value));

        // IntPtr and UIntPtr are as wide as the target's pointers.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nint ReadIntPtrLittleEndian(ReadOnlySpan<byte> source) => (nint)LoadUPtr(source);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nuint ReadUIntPtrLittleEndian(ReadOnlySpan<byte> source) => LoadUPtr(source);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nint ReadIntPtrBigEndian(ReadOnlySpan<byte> source) => ReverseEndianness((nint)LoadUPtr(source));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nuint ReadUIntPtrBigEndian(ReadOnlySpan<byte> source) => ReverseEndianness(LoadUPtr(source));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteIntPtrLittleEndian(Span<byte> destination, nint value) => StoreUPtr(destination, (nuint)value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteUIntPtrLittleEndian(Span<byte> destination, nuint value) => StoreUPtr(destination, value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteIntPtrBigEndian(Span<byte> destination, nint value) => StoreUPtr(destination, (nuint)ReverseEndianness(value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteUIntPtrBigEndian(Span<byte> destination, nuint value) => StoreUPtr(destination, ReverseEndianness(value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadIntPtrLittleEndian(ReadOnlySpan<byte> source, out nint value) { bool ok = TryLoadUPtr(source, out nuint v); value = (nint)v; return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadUIntPtrLittleEndian(ReadOnlySpan<byte> source, out nuint value) => TryLoadUPtr(source, out value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadIntPtrBigEndian(ReadOnlySpan<byte> source, out nint value) { bool ok = TryLoadUPtr(source, out nuint v); value = ReverseEndianness((nint)v); return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadUIntPtrBigEndian(ReadOnlySpan<byte> source, out nuint value) { bool ok = TryLoadUPtr(source, out nuint v); value = ReverseEndianness(v); return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteIntPtrLittleEndian(Span<byte> destination, nint value) => TryStoreUPtr(destination, (nuint)value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteUIntPtrLittleEndian(Span<byte> destination, nuint value) => TryStoreUPtr(destination, value);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteIntPtrBigEndian(Span<byte> destination, nint value) => TryStoreUPtr(destination, (nuint)ReverseEndianness(value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteUIntPtrBigEndian(Span<byte> destination, nuint value) => TryStoreUPtr(destination, ReverseEndianness(value));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Half ReadHalfLittleEndian(ReadOnlySpan<byte> source) => BitConverter.UInt16BitsToHalf(LoadU16(source));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Half ReadHalfBigEndian(ReadOnlySpan<byte> source) => BitConverter.UInt16BitsToHalf(ReverseEndianness(LoadU16(source)));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteHalfLittleEndian(Span<byte> destination, Half value) => StoreU16(destination, BitConverter.HalfToUInt16Bits(value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteHalfBigEndian(Span<byte> destination, Half value) => StoreU16(destination, ReverseEndianness(BitConverter.HalfToUInt16Bits(value)));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadHalfLittleEndian(ReadOnlySpan<byte> source, out Half value) { bool ok = TryLoadU16(source, out ushort v); value = BitConverter.UInt16BitsToHalf(v); return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadHalfBigEndian(ReadOnlySpan<byte> source, out Half value) { bool ok = TryLoadU16(source, out ushort v); value = BitConverter.UInt16BitsToHalf(ReverseEndianness(v)); return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteHalfLittleEndian(Span<byte> destination, Half value) => TryStoreU16(destination, BitConverter.HalfToUInt16Bits(value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteHalfBigEndian(Span<byte> destination, Half value) => TryStoreU16(destination, ReverseEndianness(BitConverter.HalfToUInt16Bits(value)));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadSingleLittleEndian(ReadOnlySpan<byte> source, out float value) { bool ok = TryLoadU32(source, out uint v); value = CoreIntrinsics.BitsToSingle((int)v); return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadSingleBigEndian(ReadOnlySpan<byte> source, out float value) { bool ok = TryLoadU32(source, out uint v); value = CoreIntrinsics.BitsToSingle(ReverseEndianness((int)v)); return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadDoubleLittleEndian(ReadOnlySpan<byte> source, out double value) { bool ok = TryLoadU64(source, out ulong v); value = CoreIntrinsics.BitsToDouble((long)v); return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryReadDoubleBigEndian(ReadOnlySpan<byte> source, out double value) { bool ok = TryLoadU64(source, out ulong v); value = CoreIntrinsics.BitsToDouble(ReverseEndianness((long)v)); return ok; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteSingleLittleEndian(Span<byte> destination, float value) => TryStoreU32(destination, (uint)CoreIntrinsics.SingleToBits(value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteSingleBigEndian(Span<byte> destination, float value) => TryStoreU32(destination, ReverseEndianness((uint)CoreIntrinsics.SingleToBits(value)));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteDoubleLittleEndian(Span<byte> destination, double value) => TryStoreU64(destination, (ulong)CoreIntrinsics.DoubleToBits(value));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryWriteDoubleBigEndian(Span<byte> destination, double value) => TryStoreU64(destination, ReverseEndianness((ulong)CoreIntrinsics.DoubleToBits(value)));
    }
}
