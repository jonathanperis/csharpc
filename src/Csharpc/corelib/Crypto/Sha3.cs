// SHA-3 (FIPS 202): SHA3-256, SHA3-384 and SHA3-512 over the Keccak-f[1600] permutation, behind the same
// HashEngine as the SHA-1/2 family (so IncrementalHash, HMAC and the RSA padding schemes get them too) and
// .NET's SHA3_256/SHA3_384/SHA3_512 classes. .NET asks the OS (OpenSSL 1.1.1+, CNG on Windows 11) and
// reports IsSupported = false where that has no SHA-3; the digests are fixed by the standard, so a
// managed implementation gives the same bytes everywhere and IsSupported is always true.
// WebAssembly (WASI) only: Linux, macOS and Windows compile System.Security.Cryptography and System.Net.Security from the framework's IL
// (over the OpenSSL contract, Crypto/CryptoNative*.cs, on Linux; the NativeAOT pack's Apple crypto shim on macOS; CNG and SSPI on Windows;
// docs/il-first/System.Security.Cryptography.md, #449). WASI has no OS crypto and NativeAOT does not target it, so it keeps this copy.
#if CSHARPC_TARGET_WASI
#nullable disable
using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CsharpcCoreLib
{
    internal sealed class Sha3Engine : HashEngine
    {
        private static readonly ulong[] RoundConstants =
        {
            0x0000000000000001, 0x0000000000008082, 0x800000000000808A, 0x8000000080008000, 0x000000000000808B, 0x0000000080000001,
            0x8000000080008081, 0x8000000000008009, 0x000000000000008A, 0x0000000000000088, 0x0000000080008009, 0x000000008000000A,
            0x000000008000808B, 0x800000000000008B, 0x8000000000008089, 0x8000000000008003, 0x8000000000008002, 0x8000000000000080,
            0x000000000000800A, 0x800000008000000A, 0x8000000080008081, 0x8000000000008080, 0x0000000080000001, 0x8000000080008008,
        };

        private readonly int _digestBytes;
        private readonly int _rate;
        private readonly ulong[] _state = new ulong[25];
        private readonly byte[] _block;
        private int _filled;

        public Sha3Engine(int digestBytes)
        {
            _digestBytes = digestBytes;
            _rate = 200 - 2 * digestBytes; // the capacity is twice the digest: 136, 104 and 72 bytes absorbed per permutation
            _block = new byte[_rate];
        }

        public override int HashSizeInBytes => _digestBytes;
        public override int BlockSizeInBytes => _rate;

        public override HashEngine Clone()
        {
            var copy = new Sha3Engine(_digestBytes);
            copy.CopyStateFrom(this);
            return copy;
        }

        public override void CopyStateFrom(HashEngine source)
        {
            var s = (Sha3Engine)source;
            Buffer.BlockCopy(s._state, 0, _state, 0, 200);
            Buffer.BlockCopy(s._block, 0, _block, 0, _rate);
            _filled = s._filled;
        }

        public override void Reset()
        {
            Array.Clear(_state, 0, 25);
            CryptographicOperations.ZeroMemory(_block);
            _filled = 0;
        }

        public override void Append(ReadOnlySpan<byte> data)
        {
            int i = 0;
            int rate = _rate;
            if (_filled > 0)
            {
                int n = Math.Min(rate - _filled, data.Length);
                data.Slice(0, n).CopyTo(new Span<byte>(_block, _filled, n));
                _filled += n;
                i = n;
                if (_filled == rate) { Absorb(_block, rate >> 3, _state); _filled = 0; }
            }
            while (data.Length - i >= rate)
            {
                Absorb(data.Slice(i, rate), rate >> 3, _state);
                i += rate;
            }
            int rem = data.Length - i;
            if (rem > 0)
            {
                data.Slice(i, rem).CopyTo(new Span<byte>(_block, 0, rem));
                _filled = rem;
            }
        }

        public override byte[] Finish()
        {
            var digest = new byte[_digestBytes];
            Finish(digest);
            return digest;
        }

        public override void Finish(Span<byte> destination)
        {
            FinishNoReset(destination);
            Reset();
        }

        public override void FinishNoReset(Span<byte> destination)
        {
            // pad10*1 with the SHA-3 domain separation bits 01: 0x06 after the message, 0x80 in the block's last byte.
            Array.Clear(_block, _filled, _rate - _filled);
            _block[_filled] ^= 0x06;
            _block[_rate - 1] ^= 0x80;
            Absorb(_block, _rate >> 3, _state);
            WriteDigest(_state, _digestBytes, destination);
        }

        internal static void HashTo(int digestBytes, ReadOnlySpan<byte> source, Span<byte> destination)
        {
            int rate = 200 - 2 * digestBytes;
            int rateWords = rate >> 3;
            Span<ulong> state = stackalloc ulong[25];
            Span<byte> block = stackalloc byte[rate];
            int i = 0;
            while (source.Length - i >= rate)
            {
                Absorb(source.Slice(i, rate), rateWords, state);
                i += rate;
            }
            int rem = source.Length - i;
            if (rem > 0) source.Slice(i, rem).CopyTo(block);
            block.Slice(rem).Clear();
            block[rem] ^= 0x06;
            block[rate - 1] ^= 0x80;
            Absorb(block, rateWords, state);
            WriteDigest(state, digestBytes, destination);
            CryptographicOperationsMembers.ZeroMemory(block);
            CryptographicOperationsMembers.ZeroMemory(MemoryMarshal.AsBytes(state));
        }

        private static void WriteDigest(ReadOnlySpan<ulong> state, int digestBytes, Span<byte> destination)
        {
            int fullWords = digestBytes >> 3;
            for (int w = 0; w < fullWords; w++) BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(w * 8, 8), state[w]);
            for (int i = fullWords * 8; i < digestBytes; i++) destination[i] = (byte)(state[i >> 3] >> ((i & 7) << 3));
        }

        private static void Absorb(ReadOnlySpan<byte> block, int rateWords, Span<ulong> state)
        {
            for (int lane = 0; lane < rateWords; lane++)
                state[lane] ^= BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(lane * 8, 8));
            Permute(state);
        }

        private static ulong Rotl(ulong x, int n) => (x << n) | (x >> (64 - n));

        private static void Permute(Span<ulong> state)
        {
            ulong a0 = state[0], a1 = state[1], a2 = state[2], a3 = state[3], a4 = state[4];
            ulong a5 = state[5], a6 = state[6], a7 = state[7], a8 = state[8], a9 = state[9];
            ulong a10 = state[10], a11 = state[11], a12 = state[12], a13 = state[13], a14 = state[14];
            ulong a15 = state[15], a16 = state[16], a17 = state[17], a18 = state[18], a19 = state[19];
            ulong a20 = state[20], a21 = state[21], a22 = state[22], a23 = state[23], a24 = state[24];
            ulong[] rc = RoundConstants;
            for (int round = 0; round < 24; round++)
            {
                // theta
                ulong c0 = a0 ^ a5 ^ a10 ^ a15 ^ a20;
                ulong c1 = a1 ^ a6 ^ a11 ^ a16 ^ a21;
                ulong c2 = a2 ^ a7 ^ a12 ^ a17 ^ a22;
                ulong c3 = a3 ^ a8 ^ a13 ^ a18 ^ a23;
                ulong c4 = a4 ^ a9 ^ a14 ^ a19 ^ a24;
                ulong d0 = c4 ^ Rotl(c1, 1);
                ulong d1 = c0 ^ Rotl(c2, 1);
                ulong d2 = c1 ^ Rotl(c3, 1);
                ulong d3 = c2 ^ Rotl(c4, 1);
                ulong d4 = c3 ^ Rotl(c0, 1);
                a0 ^= d0; a5 ^= d0; a10 ^= d0; a15 ^= d0; a20 ^= d0;
                a1 ^= d1; a6 ^= d1; a11 ^= d1; a16 ^= d1; a21 ^= d1;
                a2 ^= d2; a7 ^= d2; a12 ^= d2; a17 ^= d2; a22 ^= d2;
                a3 ^= d3; a8 ^= d3; a13 ^= d3; a18 ^= d3; a23 ^= d3;
                a4 ^= d4; a9 ^= d4; a14 ^= d4; a19 ^= d4; a24 ^= d4;

                // rho and pi
                ulong t, u;
                t = a10; a10 = Rotl(a1, 1);
                u = a7; a7 = Rotl(t, 3); t = u;
                u = a11; a11 = Rotl(t, 6); t = u;
                u = a17; a17 = Rotl(t, 10); t = u;
                u = a18; a18 = Rotl(t, 15); t = u;
                u = a3; a3 = Rotl(t, 21); t = u;
                u = a5; a5 = Rotl(t, 28); t = u;
                u = a16; a16 = Rotl(t, 36); t = u;
                u = a8; a8 = Rotl(t, 45); t = u;
                u = a21; a21 = Rotl(t, 55); t = u;
                u = a24; a24 = Rotl(t, 2); t = u;
                u = a4; a4 = Rotl(t, 14); t = u;
                u = a15; a15 = Rotl(t, 27); t = u;
                u = a23; a23 = Rotl(t, 41); t = u;
                u = a19; a19 = Rotl(t, 56); t = u;
                u = a13; a13 = Rotl(t, 8); t = u;
                u = a12; a12 = Rotl(t, 25); t = u;
                u = a2; a2 = Rotl(t, 43); t = u;
                u = a20; a20 = Rotl(t, 62); t = u;
                u = a14; a14 = Rotl(t, 18); t = u;
                u = a22; a22 = Rotl(t, 39); t = u;
                u = a9; a9 = Rotl(t, 61); t = u;
                u = a6; a6 = Rotl(t, 20); t = u;
                a1 = Rotl(t, 44);

                // chi
                c0 = a0; c1 = a1; c2 = a2; c3 = a3; c4 = a4;
                a0 = c0 ^ (~c1 & c2); a1 = c1 ^ (~c2 & c3); a2 = c2 ^ (~c3 & c4); a3 = c3 ^ (~c4 & c0); a4 = c4 ^ (~c0 & c1);
                c0 = a5; c1 = a6; c2 = a7; c3 = a8; c4 = a9;
                a5 = c0 ^ (~c1 & c2); a6 = c1 ^ (~c2 & c3); a7 = c2 ^ (~c3 & c4); a8 = c3 ^ (~c4 & c0); a9 = c4 ^ (~c0 & c1);
                c0 = a10; c1 = a11; c2 = a12; c3 = a13; c4 = a14;
                a10 = c0 ^ (~c1 & c2); a11 = c1 ^ (~c2 & c3); a12 = c2 ^ (~c3 & c4); a13 = c3 ^ (~c4 & c0); a14 = c4 ^ (~c0 & c1);
                c0 = a15; c1 = a16; c2 = a17; c3 = a18; c4 = a19;
                a15 = c0 ^ (~c1 & c2); a16 = c1 ^ (~c2 & c3); a17 = c2 ^ (~c3 & c4); a18 = c3 ^ (~c4 & c0); a19 = c4 ^ (~c0 & c1);
                c0 = a20; c1 = a21; c2 = a22; c3 = a23; c4 = a24;
                a20 = c0 ^ (~c1 & c2); a21 = c1 ^ (~c2 & c3); a22 = c2 ^ (~c3 & c4); a23 = c3 ^ (~c4 & c0); a24 = c4 ^ (~c0 & c1);

                // iota
                a0 ^= rc[round];
            }
            state[0] = a0; state[1] = a1; state[2] = a2; state[3] = a3; state[4] = a4;
            state[5] = a5; state[6] = a6; state[7] = a7; state[8] = a8; state[9] = a9;
            state[10] = a10; state[11] = a11; state[12] = a12; state[13] = a13; state[14] = a14;
            state[15] = a15; state[16] = a16; state[17] = a17; state[18] = a18; state[19] = a19;
            state[20] = a20; state[21] = a21; state[22] = a22; state[23] = a23; state[24] = a24;
        }
    }

    [Shadows("System.Security.Cryptography.SHA3_256")]
    public abstract class SHA3_256Impl : HashAlgorithm
    {
        public const int HashSizeInBits = 256;
        public const int HashSizeInBytes = 32;

        protected SHA3_256Impl() { HashSizeValue = HashSizeInBits; }

        public static bool IsSupported => true;
        public static SHA3_256 Create() => (SHA3_256)(object)new Sha3_256Algorithm();

        public static byte[] HashData(byte[] source)
        {
            if (source == null) throw new ArgumentNullException("source");
            return HashData(new ReadOnlySpan<byte>(source));
        }

        public static byte[] HashData(ReadOnlySpan<byte> source)
        {
            byte[] digest = new byte[HashSizeInBytes];
            Sha3Engine.HashTo(HashSizeInBytes, source, digest);
            return digest;
        }

        public static int HashData(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            if (destination.Length < HashSizeInBytes) throw new ArgumentException("Destination is too short.", "destination");
            Sha3Engine.HashTo(HashSizeInBytes, source, destination);
            return HashSizeInBytes;
        }

        public static bool TryHashData(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
        {
            if (destination.Length < HashSizeInBytes) { bytesWritten = 0; return false; }
            Sha3Engine.HashTo(HashSizeInBytes, source, destination);
            bytesWritten = HashSizeInBytes;
            return true;
        }
    }

    [Shadows("System.Security.Cryptography.SHA3_384")]
    public abstract class SHA3_384Impl : HashAlgorithm
    {
        public const int HashSizeInBits = 384;
        public const int HashSizeInBytes = 48;

        protected SHA3_384Impl() { HashSizeValue = HashSizeInBits; }

        public static bool IsSupported => true;
        public static SHA3_384 Create() => (SHA3_384)(object)new Sha3_384Algorithm();

        public static byte[] HashData(byte[] source)
        {
            if (source == null) throw new ArgumentNullException("source");
            return HashData(new ReadOnlySpan<byte>(source));
        }

        public static byte[] HashData(ReadOnlySpan<byte> source)
        {
            byte[] digest = new byte[HashSizeInBytes];
            Sha3Engine.HashTo(HashSizeInBytes, source, digest);
            return digest;
        }

        public static int HashData(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            if (destination.Length < HashSizeInBytes) throw new ArgumentException("Destination is too short.", "destination");
            Sha3Engine.HashTo(HashSizeInBytes, source, destination);
            return HashSizeInBytes;
        }

        public static bool TryHashData(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
        {
            if (destination.Length < HashSizeInBytes) { bytesWritten = 0; return false; }
            Sha3Engine.HashTo(HashSizeInBytes, source, destination);
            bytesWritten = HashSizeInBytes;
            return true;
        }
    }

    [Shadows("System.Security.Cryptography.SHA3_512")]
    public abstract class SHA3_512Impl : HashAlgorithm
    {
        public const int HashSizeInBits = 512;
        public const int HashSizeInBytes = 64;

        protected SHA3_512Impl() { HashSizeValue = HashSizeInBits; }

        public static bool IsSupported => true;
        public static SHA3_512 Create() => (SHA3_512)(object)new Sha3_512Algorithm();

        public static byte[] HashData(byte[] source)
        {
            if (source == null) throw new ArgumentNullException("source");
            return HashData(new ReadOnlySpan<byte>(source));
        }

        public static byte[] HashData(ReadOnlySpan<byte> source)
        {
            byte[] digest = new byte[HashSizeInBytes];
            Sha3Engine.HashTo(HashSizeInBytes, source, digest);
            return digest;
        }

        public static int HashData(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            if (destination.Length < HashSizeInBytes) throw new ArgumentException("Destination is too short.", "destination");
            Sha3Engine.HashTo(HashSizeInBytes, source, destination);
            return HashSizeInBytes;
        }

        public static bool TryHashData(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
        {
            if (destination.Length < HashSizeInBytes) { bytesWritten = 0; return false; }
            Sha3Engine.HashTo(HashSizeInBytes, source, destination);
            bytesWritten = HashSizeInBytes;
            return true;
        }
    }

    internal sealed class Sha3_256Algorithm : SHA3_256
    {
        private readonly Sha3Engine _engine = new Sha3Engine(32);
        public override void Initialize() => _engine.Reset();
        protected override void HashCore(byte[] array, int ibStart, int cbSize) => _engine.Append(new ReadOnlySpan<byte>(array, ibStart, cbSize));
        protected override byte[] HashFinal() => _engine.Finish();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _engine.Reset();
            base.Dispose(disposing);
        }
    }

    internal sealed class Sha3_384Algorithm : SHA3_384
    {
        private readonly Sha3Engine _engine = new Sha3Engine(48);
        public override void Initialize() => _engine.Reset();
        protected override void HashCore(byte[] array, int ibStart, int cbSize) => _engine.Append(new ReadOnlySpan<byte>(array, ibStart, cbSize));
        protected override byte[] HashFinal() => _engine.Finish();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _engine.Reset();
            base.Dispose(disposing);
        }
    }

    internal sealed class Sha3_512Algorithm : SHA3_512
    {
        private readonly Sha3Engine _engine = new Sha3Engine(64);
        public override void Initialize() => _engine.Reset();
        protected override void HashCore(byte[] array, int ibStart, int cbSize) => _engine.Append(new ReadOnlySpan<byte>(array, ibStart, cbSize));
        protected override byte[] HashFinal() => _engine.Finish();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _engine.Reset();
            base.Dispose(disposing);
        }
    }
}
#endif
