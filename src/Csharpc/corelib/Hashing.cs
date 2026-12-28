// SHA-1 and SHA-256 (FIPS 180-4) behind .NET's HashAlgorithm / SHA1 / SHA256 / IncrementalHash API.
// .NET delegates to the OS's crypto library; the digests are defined bit for bit by the standard, so a
// managed implementation gives the same bytes. Roslyn hashes source text, file identities and PE
// content with them; HMAC over them is Crypto/Pbkdf2.cs. SHA-384/512 share one 64-bit engine; MD5 is RFC 1321.
// SHA-3 is Crypto/Sha3.cs.
// WebAssembly (WASI) only: Linux, macOS and Windows compile System.Security.Cryptography and System.Net.Security from the framework's IL
// (over the OpenSSL contract, Crypto/CryptoNative*.cs, on Linux; the NativeAOT pack's Apple crypto shim on macOS; CNG and SSPI on Windows;
// docs/il-first/System.Security.Cryptography.md, #449). WASI has no OS crypto and NativeAOT does not target it, so it keeps this copy.
#if CSHARPC_TARGET_WASI
#nullable disable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CsharpcCoreLib
{
    /// <summary>The block-hash core shared by HashAlgorithm and IncrementalHash.</summary>
    internal abstract class HashEngine
    {
        public abstract int HashSizeInBytes { get; }
        /// <summary>The input block (what HMAC pads its key to): 64 bytes for SHA-1/256 and MD5, 128 for SHA-384/512, the rate for SHA-3.</summary>
        public virtual int BlockSizeInBytes => 64;
        public abstract void Reset();
        public abstract void Append(ReadOnlySpan<byte> data);
        public abstract byte[] Finish(); // the digest; leaves the engine reset
        public abstract void Finish(Span<byte> destination); // writes HashSizeInBytes; leaves the engine reset
        public virtual void FinishNoReset(Span<byte> destination) => Finish(destination); // caller immediately overwrites state via CopyStateFrom or calls Reset
        public abstract HashEngine Clone();
        public abstract void CopyStateFrom(HashEngine source);

        public static void Validate(HashAlgorithmName name)
        {
            if (name.Name == null) throw new ArgumentNullException("hashAlgorithm");
            if (name.Name.Length == 0) throw new ArgumentException("The value cannot be an empty string.", "hashAlgorithm");
            switch (name.Name)
            {
                case "SHA1": case "SHA256": case "SHA384": case "SHA512":
                case "MD5": case "SHA3-256": case "SHA3-384": case "SHA3-512":
                    return;
                default:
                    throw new CryptographicException("'" + name.Name + "' is not a known hash algorithm.");
            }
        }

        public static HashEngine For(HashAlgorithmName name)
        {
            if (name.Name == null) throw new ArgumentNullException("hashAlgorithm");
            if (name.Name.Length == 0) throw new ArgumentException("The value cannot be an empty string.", "hashAlgorithm");
            if (name.Name == "SHA1") return new Sha1Engine();
            if (name.Name == "SHA256") return new Sha256Engine();
            if (name.Name == "SHA384") return new Sha512Engine(is384: true);
            if (name.Name == "SHA512") return new Sha512Engine(is384: false);
            if (name.Name == "MD5") return new Md5Engine();
            if (name.Name == "SHA3-256") return new Sha3Engine(32);
            if (name.Name == "SHA3-384") return new Sha3Engine(48);
            if (name.Name == "SHA3-512") return new Sha3Engine(64);
            throw new CryptographicException("'" + name.Name + "' is not a known hash algorithm.");
        }
    }

    /// <summary>Merkle–Damgård framing (64-byte blocks, big-endian bit length) for SHA-1 and SHA-256.</summary>
    internal abstract class BlockHashEngine : HashEngine
    {
        private readonly byte[] _block = new byte[64];
        private int _filled;
        private long _length;

        protected abstract void Compress(ReadOnlySpan<byte> block);
        protected abstract void InitState();
        protected abstract void WriteState(Span<byte> destination);

        protected void CopyBaseFrom(BlockHashEngine source)
        {
            source._block.AsSpan().CopyTo(_block);
            _filled = source._filled;
            _length = source._length;
        }

        public override void Reset() { _filled = 0; _length = 0; CryptographicOperations.ZeroMemory(_block); InitState(); }

        public override void Append(ReadOnlySpan<byte> data)
        {
            _length += data.Length;
            int i = 0;
            if (_filled > 0)
            {
                int n = Math.Min(64 - _filled, data.Length);
                data.Slice(0, n).CopyTo(new Span<byte>(_block, _filled, n));
                _filled += n;
                i = n;
                if (_filled == 64) { Compress(_block); _filled = 0; }
            }
            while (data.Length - i >= 64)
            {
                Compress(data.Slice(i, 64));
                i += 64;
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
            byte[] digest = new byte[HashSizeInBytes];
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
            long bits = _length * 8;
            _block[_filled++] = 0x80;
            if (_filled > 56)
            {
                Array.Clear(_block, _filled, 64 - _filled);
                Compress(_block);
                _filled = 0;
            }
            Array.Clear(_block, _filled, 56 - _filled);
            BinaryPrimitives.WriteInt64BigEndian(_block.AsSpan(56, 8), bits);
            Compress(_block);
            WriteState(destination);
        }

        protected static uint Rotl(uint x, int n) => (x << n) | (x >> (32 - n));
        protected static uint Rotr(uint x, int n) => (x >> n) | (x << (32 - n));

        protected static void WriteWordsBigEndian(Span<uint> words, int count, Span<byte> destination)
        {
            for (int i = 0; i < count; i++) BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(4 * i, 4), words[i]);
        }
    }

    internal sealed class Sha1Engine : BlockHashEngine
    {
        private readonly uint[] _h = new uint[5];
        private readonly uint[] _w = new uint[80];

        public Sha1Engine() { InitState(); }
        public override int HashSizeInBytes => 20;

        public override void Reset()
        {
            Array.Clear(_w, 0, _w.Length);
            base.Reset();
        }

        public override HashEngine Clone()
        {
            var copy = new Sha1Engine();
            copy.CopyStateFrom(this);
            return copy;
        }

        public override void CopyStateFrom(HashEngine source)
        {
            var s = (Sha1Engine)source;
            CopyBaseFrom(s);
            s._h.AsSpan().CopyTo(_h);
        }

        protected override void InitState() => InitState(_h);

        private static void InitState(Span<uint> h)
        {
            h[0] = 0x67452301; h[1] = 0xEFCDAB89; h[2] = 0x98BADCFE; h[3] = 0x10325476; h[4] = 0xC3D2E1F0;
        }

        protected override void Compress(ReadOnlySpan<byte> block) => Compress(block, _h, _w);

        private static void Compress(ReadOnlySpan<byte> block, Span<uint> h, Span<uint> w)
        {
            if (block.Length < 64 || h.Length < 5 || w.Length < 80) throw new ArgumentException();
            ref uint wr = ref MemoryMarshal.GetReference(w);
            ref uint hr = ref MemoryMarshal.GetReference(h);
            for (int i = 0; i < 16; i++) Unsafe.Add(ref wr, i) = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(4 * i, 4));
            for (int i = 16; i < 80; i++) Unsafe.Add(ref wr, i) = Rotl(Unsafe.Add(ref wr, i - 3) ^ Unsafe.Add(ref wr, i - 8) ^ Unsafe.Add(ref wr, i - 14) ^ Unsafe.Add(ref wr, i - 16), 1);
            uint a = hr, b = Unsafe.Add(ref hr, 1), c = Unsafe.Add(ref hr, 2), d = Unsafe.Add(ref hr, 3), e = Unsafe.Add(ref hr, 4);
            for (int i = 0; i < 80; i++)
            {
                uint f, k;
                if (i < 20) { f = (b & c) | (~b & d); k = 0x5A827999; }
                else if (i < 40) { f = b ^ c ^ d; k = 0x6ED9EBA1; }
                else if (i < 60) { f = (b & c) | (b & d) | (c & d); k = 0x8F1BBCDC; }
                else { f = b ^ c ^ d; k = 0xCA62C1D6; }
                uint t = Rotl(a, 5) + f + e + k + Unsafe.Add(ref wr, i);
                e = d; d = c; c = Rotl(b, 30); b = a; a = t;
            }
            hr += a; Unsafe.Add(ref hr, 1) += b; Unsafe.Add(ref hr, 2) += c; Unsafe.Add(ref hr, 3) += d; Unsafe.Add(ref hr, 4) += e;
        }

        protected override void WriteState(Span<byte> destination) => WriteWordsBigEndian(_h, 5, destination);

        internal static void HashTo(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            Span<uint> h = stackalloc uint[5];
            Span<uint> w = stackalloc uint[80];
            Span<byte> block = stackalloc byte[64];
            InitState(h);
            int i = 0;
            while (source.Length - i >= 64) { Compress(source.Slice(i, 64), h, w); i += 64; }
            int rem = source.Length - i;
            if (rem > 0) source.Slice(i, rem).CopyTo(block);
            block[rem++] = 0x80;
            if (rem > 56) { block.Slice(rem, 64 - rem).Clear(); Compress(block, h, w); rem = 0; }
            block.Slice(rem, 56 - rem).Clear();
            BinaryPrimitives.WriteInt64BigEndian(block.Slice(56, 8), (long)source.Length * 8);
            Compress(block, h, w);
            WriteWordsBigEndian(h, 5, destination);
            CryptographicOperationsMembers.ZeroMemory(block);
            CryptographicOperationsMembers.ZeroMemory(MemoryMarshal.AsBytes(w));
            CryptographicOperationsMembers.ZeroMemory(MemoryMarshal.AsBytes(h));
        }
    }

    internal sealed class Sha256Engine : BlockHashEngine
    {
        private static readonly uint[] K =
        {
            0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
            0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
            0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
            0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
            0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
            0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
            0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
            0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
        };

        private readonly uint[] _h = new uint[8];
        private readonly uint[] _w = new uint[64];

        public Sha256Engine() { InitState(); }
        public override int HashSizeInBytes => 32;

        public override void Reset()
        {
            Array.Clear(_w, 0, _w.Length);
            base.Reset();
        }

        public override HashEngine Clone()
        {
            var copy = new Sha256Engine();
            copy.CopyStateFrom(this);
            return copy;
        }

        public override void CopyStateFrom(HashEngine source)
        {
            var s = (Sha256Engine)source;
            CopyBaseFrom(s);
            s._h.AsSpan().CopyTo(_h);
        }

        protected override void InitState() => InitState(_h);

        private static void InitState(Span<uint> h)
        {
            h[0] = 0x6a09e667; h[1] = 0xbb67ae85; h[2] = 0x3c6ef372; h[3] = 0xa54ff53a;
            h[4] = 0x510e527f; h[5] = 0x9b05688c; h[6] = 0x1f83d9ab; h[7] = 0x5be0cd19;
        }

        protected override void Compress(ReadOnlySpan<byte> block) => Compress(block, _h, _w);

        private static void Compress(ReadOnlySpan<byte> block, Span<uint> state, Span<uint> w)
        {
            if (block.Length < 64 || state.Length < 8 || w.Length < 64) throw new ArgumentException();
            uint[] k = K;
            ref uint wr = ref MemoryMarshal.GetReference(w);
            ref uint sr = ref MemoryMarshal.GetReference(state);
            ref uint kr = ref MemoryMarshal.GetArrayDataReference(k);
            for (int i = 0; i < 16; i++) Unsafe.Add(ref wr, i) = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(4 * i, 4));
            for (int i = 16; i < 64; i++)
            {
                uint w15 = Unsafe.Add(ref wr, i - 15);
                uint w2 = Unsafe.Add(ref wr, i - 2);
                uint s0 = Rotr(w15, 7) ^ Rotr(w15, 18) ^ (w15 >> 3);
                uint s1 = Rotr(w2, 17) ^ Rotr(w2, 19) ^ (w2 >> 10);
                Unsafe.Add(ref wr, i) = Unsafe.Add(ref wr, i - 16) + s0 + Unsafe.Add(ref wr, i - 7) + s1;
            }
            uint a = sr, b = Unsafe.Add(ref sr, 1), c = Unsafe.Add(ref sr, 2), d = Unsafe.Add(ref sr, 3);
            uint e = Unsafe.Add(ref sr, 4), f = Unsafe.Add(ref sr, 5), g = Unsafe.Add(ref sr, 6), h = Unsafe.Add(ref sr, 7);
            for (int i = 0; i < 64; i++)
            {
                uint t1 = h + (Rotr(e, 6) ^ Rotr(e, 11) ^ Rotr(e, 25)) + ((e & f) ^ (~e & g)) + Unsafe.Add(ref kr, i) + Unsafe.Add(ref wr, i);
                uint t2 = (Rotr(a, 2) ^ Rotr(a, 13) ^ Rotr(a, 22)) + ((a & b) ^ (a & c) ^ (b & c));
                h = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
            }
            sr += a; Unsafe.Add(ref sr, 1) += b; Unsafe.Add(ref sr, 2) += c; Unsafe.Add(ref sr, 3) += d;
            Unsafe.Add(ref sr, 4) += e; Unsafe.Add(ref sr, 5) += f; Unsafe.Add(ref sr, 6) += g; Unsafe.Add(ref sr, 7) += h;
        }

        protected override void WriteState(Span<byte> destination) => WriteWordsBigEndian(_h, 8, destination);

        internal static void HashTo(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            Span<uint> h = stackalloc uint[8];
            Span<uint> w = stackalloc uint[64];
            Span<byte> block = stackalloc byte[64];
            InitState(h);
            int i = 0;
            while (source.Length - i >= 64) { Compress(source.Slice(i, 64), h, w); i += 64; }
            int rem = source.Length - i;
            if (rem > 0) source.Slice(i, rem).CopyTo(block);
            block[rem++] = 0x80;
            if (rem > 56) { block.Slice(rem, 64 - rem).Clear(); Compress(block, h, w); rem = 0; }
            block.Slice(rem, 56 - rem).Clear();
            BinaryPrimitives.WriteInt64BigEndian(block.Slice(56, 8), (long)source.Length * 8);
            Compress(block, h, w);
            WriteWordsBigEndian(h, 8, destination);
            CryptographicOperationsMembers.ZeroMemory(block);
            CryptographicOperationsMembers.ZeroMemory(MemoryMarshal.AsBytes(w));
            CryptographicOperationsMembers.ZeroMemory(MemoryMarshal.AsBytes(h));
        }
    }

    /// <summary>MD5 (RFC 1321): SHA-1's framing, but little-endian words and bit length.</summary>
    internal sealed class Md5Engine : HashEngine
    {
        private static readonly int[] s_shift =
        {
            7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20,
            4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21,
        };
        private static readonly uint[] K =
        {
            0xd76aa478, 0xe8c7b756, 0x242070db, 0xc1bdceee, 0xf57c0faf, 0x4787c62a, 0xa8304613, 0xfd469501,
            0x698098d8, 0x8b44f7af, 0xffff5bb1, 0x895cd7be, 0x6b901122, 0xfd987193, 0xa679438e, 0x49b40821,
            0xf61e2562, 0xc040b340, 0x265e5a51, 0xe9b6c7aa, 0xd62f105d, 0x02441453, 0xd8a1e681, 0xe7d3fbc8,
            0x21e1cde6, 0xc33707d6, 0xf4d50d87, 0x455a14ed, 0xa9e3e905, 0xfcefa3f8, 0x676f02d9, 0x8d2a4c8a,
            0xfffa3942, 0x8771f681, 0x6d9d6122, 0xfde5380c, 0xa4beea44, 0x4bdecfa9, 0xf6bb4b60, 0xbebfbc70,
            0x289b7ec6, 0xeaa127fa, 0xd4ef3085, 0x04881d05, 0xd9d4d039, 0xe6db99e5, 0x1fa27cf8, 0xc4ac5665,
            0xf4292244, 0x432aff97, 0xab9423a7, 0xfc93a039, 0x655b59c3, 0x8f0ccc92, 0xffeff47d, 0x85845dd1,
            0x6fa87e4f, 0xfe2ce6e0, 0xa3014314, 0x4e0811a1, 0xf7537e82, 0xbd3af235, 0x2ad7d2bb, 0xeb86d391,
        };

        private readonly uint[] _h = new uint[4];
        private readonly byte[] _block = new byte[64];
        private int _filled;
        private long _length;

        public Md5Engine() { Reset(); }
        public override int HashSizeInBytes => 16;

        public override void Reset()
        {
            _filled = 0; _length = 0; CryptographicOperations.ZeroMemory(_block);
            InitState(_h);
        }

        private static void InitState(Span<uint> h)
        {
            h[0] = 0x67452301; h[1] = 0xefcdab89; h[2] = 0x98badcfe; h[3] = 0x10325476;
        }

        public override HashEngine Clone()
        {
            var copy = new Md5Engine();
            copy.CopyStateFrom(this);
            return copy;
        }

        public override void CopyStateFrom(HashEngine source)
        {
            var s = (Md5Engine)source;
            s._h.AsSpan().CopyTo(_h);
            s._block.AsSpan().CopyTo(_block);
            _filled = s._filled;
            _length = s._length;
        }

        public override void Append(ReadOnlySpan<byte> data)
        {
            _length += data.Length;
            int i = 0;
            if (_filled > 0)
            {
                int n = Math.Min(64 - _filled, data.Length);
                data.Slice(0, n).CopyTo(new Span<byte>(_block, _filled, n));
                _filled += n;
                i = n;
                if (_filled == 64) { Compress(_block, _h); _filled = 0; }
            }
            while (data.Length - i >= 64) { Compress(data.Slice(i, 64), _h); i += 64; }
            int rem = data.Length - i;
            if (rem > 0)
            {
                data.Slice(i, rem).CopyTo(new Span<byte>(_block, 0, rem));
                _filled = rem;
            }
        }

        public override byte[] Finish()
        {
            byte[] digest = new byte[16];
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
            long bits = _length * 8;
            _block[_filled++] = 0x80;
            if (_filled > 56)
            {
                Array.Clear(_block, _filled, 64 - _filled);
                Compress(_block, _h);
                _filled = 0;
            }
            Array.Clear(_block, _filled, 56 - _filled);
            BinaryPrimitives.WriteInt64LittleEndian(_block.AsSpan(56, 8), bits);
            Compress(_block, _h);
            for (int w = 0; w < 4; w++) BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(4 * w, 4), _h[w]);
        }

        internal static void HashTo(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            Span<uint> h = stackalloc uint[4];
            Span<byte> block = stackalloc byte[64];
            InitState(h);
            int i = 0;
            while (source.Length - i >= 64) { Compress(source.Slice(i, 64), h); i += 64; }
            int rem = source.Length - i;
            if (rem > 0) source.Slice(i, rem).CopyTo(block);
            block[rem++] = 0x80;
            if (rem > 56) { block.Slice(rem, 64 - rem).Clear(); Compress(block, h); rem = 0; }
            block.Slice(rem, 56 - rem).Clear();
            BinaryPrimitives.WriteInt64LittleEndian(block.Slice(56, 8), (long)source.Length * 8);
            Compress(block, h);
            for (int w = 0; w < 4; w++) BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(4 * w, 4), h[w]);
            CryptographicOperationsMembers.ZeroMemory(block);
            CryptographicOperationsMembers.ZeroMemory(MemoryMarshal.AsBytes(h));
        }

        private static void Compress(ReadOnlySpan<byte> block, Span<uint> h)
        {
            uint[] k = K;
            uint a = h[0], b = h[1], c = h[2], d = h[3];
            for (int i = 0; i < 64; i++)
            {
                uint f;
                int g;
                if (i < 16) { f = (b & c) | (~b & d); g = i; }
                else if (i < 32) { f = (d & b) | (~d & c); g = (5 * i + 1) & 15; }
                else if (i < 48) { f = b ^ c ^ d; g = (3 * i + 5) & 15; }
                else { f = c ^ (b | ~d); g = (7 * i) & 15; }
                uint m = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(4 * g, 4));
                uint sum = a + f + k[i] + m;
                a = d; d = c; c = b;
                b += (sum << s_shift[i]) | (sum >> (32 - s_shift[i]));
            }
            h[0] += a; h[1] += b; h[2] += c; h[3] += d;
        }
    }

    /// <summary>SHA-384 and SHA-512: 64-bit words, 128-byte blocks, a 128-bit big-endian bit length.</summary>
    internal sealed class Sha512Engine : HashEngine
    {
        private static readonly ulong[] K =
        {
            0x428a2f98d728ae22, 0x7137449123ef65cd, 0xb5c0fbcfec4d3b2f, 0xe9b5dba58189dbbc, 0x3956c25bf348b538, 0x59f111f1b605d019,
            0x923f82a4af194f9b, 0xab1c5ed5da6d8118, 0xd807aa98a3030242, 0x12835b0145706fbe, 0x243185be4ee4b28c, 0x550c7dc3d5ffb4e2,
            0x72be5d74f27b896f, 0x80deb1fe3b1696b1, 0x9bdc06a725c71235, 0xc19bf174cf692694, 0xe49b69c19ef14ad2, 0xefbe4786384f25e3,
            0x0fc19dc68b8cd5b5, 0x240ca1cc77ac9c65, 0x2de92c6f592b0275, 0x4a7484aa6ea6e483, 0x5cb0a9dcbd41fbd4, 0x76f988da831153b5,
            0x983e5152ee66dfab, 0xa831c66d2db43210, 0xb00327c898fb213f, 0xbf597fc7beef0ee4, 0xc6e00bf33da88fc2, 0xd5a79147930aa725,
            0x06ca6351e003826f, 0x142929670a0e6e70, 0x27b70a8546d22ffc, 0x2e1b21385c26c926, 0x4d2c6dfc5ac42aed, 0x53380d139d95b3df,
            0x650a73548baf63de, 0x766a0abb3c77b2a8, 0x81c2c92e47edaee6, 0x92722c851482353b, 0xa2bfe8a14cf10364, 0xa81a664bbc423001,
            0xc24b8b70d0f89791, 0xc76c51a30654be30, 0xd192e819d6ef5218, 0xd69906245565a910, 0xf40e35855771202a, 0x106aa07032bbd1b8,
            0x19a4c116b8d2d0c8, 0x1e376c085141ab53, 0x2748774cdf8eeb99, 0x34b0bcb5e19b48a8, 0x391c0cb3c5c95a63, 0x4ed8aa4ae3418acb,
            0x5b9cca4f7763e373, 0x682e6ff3d6b2b8a3, 0x748f82ee5defb2fc, 0x78a5636f43172f60, 0x84c87814a1f0ab72, 0x8cc702081a6439ec,
            0x90befffa23631e28, 0xa4506cebde82bde9, 0xbef9a3f7b2c67915, 0xc67178f2e372532b, 0xca273eceea26619c, 0xd186b8c721c0c207,
            0xeada7dd6cde0eb1e, 0xf57d4f7fee6ed178, 0x06f067aa72176fba, 0x0a637dc5a2c898a6, 0x113f9804bef90dae, 0x1b710b35131c471b,
            0x28db77f523047d84, 0x32caab7b40c72493, 0x3c9ebe0a15c9bebc, 0x431d67c49c100d4c, 0x4cc5d4becb3e42b6, 0x597f299cfc657e2a,
            0x5fcb6fab3ad6faec, 0x6c44198c4a475817,
        };

        private readonly bool _is384;
        private readonly ulong[] _h = new ulong[8];
        private readonly ulong[] _w = new ulong[80];
        private readonly byte[] _block = new byte[128];
        private int _filled;
        private long _length;

        public Sha512Engine(bool is384) { _is384 = is384; Reset(); }
        public override int HashSizeInBytes => _is384 ? 48 : 64;
        public override int BlockSizeInBytes => 128;

        public override void Reset()
        {
            _filled = 0; _length = 0; CryptographicOperations.ZeroMemory(_block); Array.Clear(_w, 0, _w.Length);
            InitState(_is384, _h);
        }

        private static void InitState(bool is384, Span<ulong> h)
        {
            if (is384)
            {
                h[0] = 0xcbbb9d5dc1059ed8; h[1] = 0x629a292a367cd507; h[2] = 0x9159015a3070dd17; h[3] = 0x152fecd8f70e5939;
                h[4] = 0x67332667ffc00b31; h[5] = 0x8eb44a8768581511; h[6] = 0xdb0c2e0d64f98fa7; h[7] = 0x47b5481dbefa4fa4;
            }
            else
            {
                h[0] = 0x6a09e667f3bcc908; h[1] = 0xbb67ae8584caa73b; h[2] = 0x3c6ef372fe94f82b; h[3] = 0xa54ff53a5f1d36f1;
                h[4] = 0x510e527fade682d1; h[5] = 0x9b05688c2b3e6c1f; h[6] = 0x1f83d9abfb41bd6b; h[7] = 0x5be0cd19137e2179;
            }
        }

        public override HashEngine Clone()
        {
            var copy = new Sha512Engine(_is384);
            copy.CopyStateFrom(this);
            return copy;
        }

        public override void CopyStateFrom(HashEngine source)
        {
            var s = (Sha512Engine)source;
            s._h.AsSpan().CopyTo(_h);
            s._block.AsSpan().CopyTo(_block);
            _filled = s._filled;
            _length = s._length;
        }

        public override void Append(ReadOnlySpan<byte> data)
        {
            _length += data.Length;
            int i = 0;
            if (_filled > 0)
            {
                int n = Math.Min(128 - _filled, data.Length);
                data.Slice(0, n).CopyTo(new Span<byte>(_block, _filled, n));
                _filled += n;
                i = n;
                if (_filled == 128) { Compress(_block, _h, _w); _filled = 0; }
            }
            while (data.Length - i >= 128) { Compress(data.Slice(i, 128), _h, _w); i += 128; }
            int rem = data.Length - i;
            if (rem > 0)
            {
                data.Slice(i, rem).CopyTo(new Span<byte>(_block, 0, rem));
                _filled = rem;
            }
        }

        public override byte[] Finish()
        {
            byte[] digest = new byte[HashSizeInBytes];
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
            long bits = _length * 8; // the high 64 bits of the 128-bit length stay 0 below 2^61 bytes
            _block[_filled++] = 0x80;
            if (_filled > 112)
            {
                Array.Clear(_block, _filled, 128 - _filled);
                Compress(_block, _h, _w);
                _filled = 0;
            }
            Array.Clear(_block, _filled, 120 - _filled);
            BinaryPrimitives.WriteInt64BigEndian(_block.AsSpan(120, 8), bits);
            Compress(_block, _h, _w);
            int words = _is384 ? 6 : 8;
            for (int w = 0; w < words; w++) BinaryPrimitives.WriteUInt64BigEndian(destination.Slice(8 * w, 8), _h[w]);
        }

        internal static void HashTo(bool is384, ReadOnlySpan<byte> source, Span<byte> destination)
        {
            Span<ulong> h = stackalloc ulong[8];
            Span<ulong> w = stackalloc ulong[80];
            Span<byte> block = stackalloc byte[128];
            InitState(is384, h);
            int i = 0;
            while (source.Length - i >= 128) { Compress(source.Slice(i, 128), h, w); i += 128; }
            int rem = source.Length - i;
            if (rem > 0) source.Slice(i, rem).CopyTo(block);
            block[rem++] = 0x80;
            if (rem > 112) { block.Slice(rem, 128 - rem).Clear(); Compress(block, h, w); rem = 0; }
            block.Slice(rem, 120 - rem).Clear();
            BinaryPrimitives.WriteInt64BigEndian(block.Slice(120, 8), (long)source.Length * 8);
            Compress(block, h, w);
            int words = is384 ? 6 : 8;
            for (int idx = 0; idx < words; idx++) BinaryPrimitives.WriteUInt64BigEndian(destination.Slice(8 * idx, 8), h[idx]);
            CryptographicOperationsMembers.ZeroMemory(block);
            CryptographicOperationsMembers.ZeroMemory(MemoryMarshal.AsBytes(w));
            CryptographicOperationsMembers.ZeroMemory(MemoryMarshal.AsBytes(h));
        }

        private static ulong Rotr(ulong x, int n) => (x >> n) | (x << (64 - n));

        private static void Compress(ReadOnlySpan<byte> block, Span<ulong> state, Span<ulong> w)
        {
            if (block.Length < 128 || state.Length < 8 || w.Length < 80) throw new ArgumentException();
            ulong[] k = K;
            ref ulong wr = ref MemoryMarshal.GetReference(w);
            ref ulong sr = ref MemoryMarshal.GetReference(state);
            ref ulong kr = ref MemoryMarshal.GetArrayDataReference(k);
            for (int i = 0; i < 16; i++) Unsafe.Add(ref wr, i) = BinaryPrimitives.ReadUInt64BigEndian(block.Slice(8 * i, 8));
            for (int i = 16; i < 80; i++)
            {
                ulong w15 = Unsafe.Add(ref wr, i - 15);
                ulong w2 = Unsafe.Add(ref wr, i - 2);
                ulong s0 = Rotr(w15, 1) ^ Rotr(w15, 8) ^ (w15 >> 7);
                ulong s1 = Rotr(w2, 19) ^ Rotr(w2, 61) ^ (w2 >> 6);
                Unsafe.Add(ref wr, i) = Unsafe.Add(ref wr, i - 16) + s0 + Unsafe.Add(ref wr, i - 7) + s1;
            }
            ulong a = sr, bb = Unsafe.Add(ref sr, 1), c = Unsafe.Add(ref sr, 2), d = Unsafe.Add(ref sr, 3);
            ulong e = Unsafe.Add(ref sr, 4), f = Unsafe.Add(ref sr, 5), g = Unsafe.Add(ref sr, 6), h = Unsafe.Add(ref sr, 7);
            for (int i = 0; i < 80; i++)
            {
                ulong t1 = h + (Rotr(e, 14) ^ Rotr(e, 18) ^ Rotr(e, 41)) + ((e & f) ^ (~e & g)) + Unsafe.Add(ref kr, i) + Unsafe.Add(ref wr, i);
                ulong t2 = (Rotr(a, 28) ^ Rotr(a, 34) ^ Rotr(a, 39)) + ((a & bb) ^ (a & c) ^ (bb & c));
                h = g; g = f; f = e; e = d + t1; d = c; c = bb; bb = a; a = t1 + t2;
            }
            sr += a; Unsafe.Add(ref sr, 1) += bb; Unsafe.Add(ref sr, 2) += c; Unsafe.Add(ref sr, 3) += d;
            Unsafe.Add(ref sr, 4) += e; Unsafe.Add(ref sr, 5) += f; Unsafe.Add(ref sr, 6) += g; Unsafe.Add(ref sr, 7) += h;
        }
    }

    [Shadows("System.Security.Cryptography.HashAlgorithm")]
    public abstract class HashAlgorithmImpl : IDisposable
    {
        protected int HashSizeValue;
        protected internal byte[] HashValue;
        protected int State;
        private bool _disposed;

        protected HashAlgorithmImpl() { }

        public virtual int HashSize => HashSizeValue;

        public virtual byte[] Hash
        {
            get
            {
                if (_disposed) throw new ObjectDisposedException(null);
                if (State != 0) throw new CryptographicUnexpectedOperationException("Hash must be finalized before the hash value is retrieved.");
                return (byte[])HashValue?.Clone();
            }
        }

        public byte[] ComputeHash(byte[] buffer)
        {
            if (_disposed) throw new ObjectDisposedException(null);
            if (buffer == null) throw new ArgumentNullException("buffer");
            HashCore(buffer, 0, buffer.Length);
            return CaptureHashCodeAndReinitialize();
        }

        public byte[] ComputeHash(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException("buffer");
            if (offset < 0) throw new ArgumentOutOfRangeException("offset", "Non-negative number required.");
            if (count < 0 || count > buffer.Length) throw new ArgumentException("Value was invalid.");
            if (buffer.Length - count < offset) throw new ArgumentException("Offset and length were out of bounds for the array or count is greater than the number of elements from index to the end of the source collection.");
            if (_disposed) throw new ObjectDisposedException(null);
            HashCore(buffer, offset, count);
            return CaptureHashCodeAndReinitialize();
        }

        public byte[] ComputeHash(Stream inputStream)
        {
            if (_disposed) throw new ObjectDisposedException(null);
            if (inputStream == null) throw new ArgumentNullException("inputStream");
            byte[] buffer = new byte[4096];
            try
            {
                int read;
                while ((read = inputStream.Read(buffer, 0, buffer.Length)) > 0) HashCore(buffer, 0, read);
                return CaptureHashCodeAndReinitialize();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(buffer);
            }
        }

        private byte[] CaptureHashCodeAndReinitialize()
        {
            HashValue = HashFinal();
            byte[] result = (byte[])HashValue.Clone();
            Initialize();
            return result;
        }

        public int TransformBlock(byte[] inputBuffer, int inputOffset, int inputCount, byte[] outputBuffer, int outputOffset)
        {
            if (inputBuffer == null) throw new ArgumentNullException("inputBuffer");
            if (inputOffset < 0) throw new ArgumentOutOfRangeException("inputOffset", "Non-negative number required.");
            if (inputCount < 0 || inputCount > inputBuffer.Length) throw new ArgumentException("Value was invalid.");
            if (inputBuffer.Length - inputCount < inputOffset) throw new ArgumentException("Offset and length were out of bounds for the array or count is greater than the number of elements from index to the end of the source collection.");
            if (outputBuffer != null && (outputOffset < 0 || outputOffset > outputBuffer.Length - inputCount))
                throw new ArgumentException("Offset and length were out of bounds for the array or count is greater than the number of elements from index to the end of the source collection.");
            if (_disposed) throw new ObjectDisposedException(null);
            State = 1;
            HashCore(inputBuffer, inputOffset, inputCount);
            if (outputBuffer != null && (inputBuffer != outputBuffer || inputOffset != outputOffset))
                Array.Copy(inputBuffer, inputOffset, outputBuffer, outputOffset, inputCount);
            return inputCount;
        }

        public byte[] TransformFinalBlock(byte[] inputBuffer, int inputOffset, int inputCount)
        {
            if (inputBuffer == null) throw new ArgumentNullException("inputBuffer");
            if (inputOffset < 0) throw new ArgumentOutOfRangeException("inputOffset", "Non-negative number required.");
            if (inputCount < 0 || inputCount > inputBuffer.Length) throw new ArgumentException("Value was invalid.");
            if (inputBuffer.Length - inputCount < inputOffset) throw new ArgumentException("Offset and length were out of bounds for the array or count is greater than the number of elements from index to the end of the source collection.");
            if (_disposed) throw new ObjectDisposedException(null);
            HashCore(inputBuffer, inputOffset, inputCount);
            HashValue = CaptureHashCodeAndReinitialize();
            byte[] outputBytes = new byte[inputCount];
            Array.Copy(inputBuffer, inputOffset, outputBytes, 0, inputCount);
            State = 0;
            return outputBytes;
        }

        public void Dispose() { Dispose(true); GC.SuppressFinalize(this); }
        public void Clear() => Dispose();
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (HashValue != null)
                {
                    CryptographicOperations.ZeroMemory(HashValue);
                    HashValue = null;
                }
                _disposed = true;
            }
        }

        public abstract void Initialize();
        protected abstract void HashCore(byte[] array, int ibStart, int cbSize);
        protected abstract byte[] HashFinal();
    }

    [Shadows("System.Security.Cryptography.SHA1")]
    public abstract class SHA1Impl : HashAlgorithm
    {
        public const int HashSizeInBits = 160;
        public const int HashSizeInBytes = 20;

        protected SHA1Impl() { HashSizeValue = HashSizeInBits; }

        public static SHA1 Create() => (SHA1)(object)new Sha1Algorithm();

        public static byte[] HashData(byte[] source)
        {
            if (source == null) throw new ArgumentNullException("source");
            return HashData(new ReadOnlySpan<byte>(source));
        }

        public static byte[] HashData(ReadOnlySpan<byte> source)
        {
            byte[] digest = new byte[HashSizeInBytes];
            Sha1Engine.HashTo(source, digest);
            return digest;
        }

        public static int HashData(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            if (destination.Length < HashSizeInBytes) throw new ArgumentException("Destination is too short.", "destination");
            Sha1Engine.HashTo(source, destination);
            return HashSizeInBytes;
        }

        public static bool TryHashData(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
        {
            if (destination.Length < HashSizeInBytes) { bytesWritten = 0; return false; }
            Sha1Engine.HashTo(source, destination);
            bytesWritten = HashSizeInBytes;
            return true;
        }
    }

    [Shadows("System.Security.Cryptography.SHA256")]
    public abstract class SHA256Impl : HashAlgorithm
    {
        public const int HashSizeInBits = 256;
        public const int HashSizeInBytes = 32;

        protected SHA256Impl() { HashSizeValue = HashSizeInBits; }

        public static SHA256 Create() => (SHA256)(object)new Sha256Algorithm();

        public static byte[] HashData(byte[] source)
        {
            if (source == null) throw new ArgumentNullException("source");
            return HashData(new ReadOnlySpan<byte>(source));
        }

        public static byte[] HashData(ReadOnlySpan<byte> source)
        {
            byte[] digest = new byte[HashSizeInBytes];
            Sha256Engine.HashTo(source, digest);
            return digest;
        }

        public static int HashData(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            if (destination.Length < HashSizeInBytes) throw new ArgumentException("Destination is too short.", "destination");
            Sha256Engine.HashTo(source, destination);
            return HashSizeInBytes;
        }

        public static bool TryHashData(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
        {
            if (destination.Length < HashSizeInBytes) { bytesWritten = 0; return false; }
            Sha256Engine.HashTo(source, destination);
            bytesWritten = HashSizeInBytes;
            return true;
        }
    }

    [Shadows("System.Security.Cryptography.SHA384")]
    public abstract class SHA384Impl : HashAlgorithm
    {
        public const int HashSizeInBits = 384;
        public const int HashSizeInBytes = 48;

        protected SHA384Impl() { HashSizeValue = HashSizeInBits; }

        public static SHA384 Create() => (SHA384)(object)new Sha384Algorithm();

        public static byte[] HashData(byte[] source)
        {
            if (source == null) throw new ArgumentNullException("source");
            return HashData(new ReadOnlySpan<byte>(source));
        }

        public static byte[] HashData(ReadOnlySpan<byte> source)
        {
            byte[] digest = new byte[HashSizeInBytes];
            Sha512Engine.HashTo(is384: true, source, digest);
            return digest;
        }

        public static int HashData(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            if (destination.Length < HashSizeInBytes) throw new ArgumentException("Destination is too short.", "destination");
            Sha512Engine.HashTo(is384: true, source, destination);
            return HashSizeInBytes;
        }

        public static bool TryHashData(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
        {
            if (destination.Length < HashSizeInBytes) { bytesWritten = 0; return false; }
            Sha512Engine.HashTo(is384: true, source, destination);
            bytesWritten = HashSizeInBytes;
            return true;
        }
    }

    [Shadows("System.Security.Cryptography.SHA512")]
    public abstract class SHA512Impl : HashAlgorithm
    {
        public const int HashSizeInBits = 512;
        public const int HashSizeInBytes = 64;

        protected SHA512Impl() { HashSizeValue = HashSizeInBits; }

        public static SHA512 Create() => (SHA512)(object)new Sha512Algorithm();

        public static byte[] HashData(byte[] source)
        {
            if (source == null) throw new ArgumentNullException("source");
            return HashData(new ReadOnlySpan<byte>(source));
        }

        public static byte[] HashData(ReadOnlySpan<byte> source)
        {
            byte[] digest = new byte[HashSizeInBytes];
            Sha512Engine.HashTo(is384: false, source, digest);
            return digest;
        }

        public static int HashData(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            if (destination.Length < HashSizeInBytes) throw new ArgumentException("Destination is too short.", "destination");
            Sha512Engine.HashTo(is384: false, source, destination);
            return HashSizeInBytes;
        }

        public static bool TryHashData(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
        {
            if (destination.Length < HashSizeInBytes) { bytesWritten = 0; return false; }
            Sha512Engine.HashTo(is384: false, source, destination);
            bytesWritten = HashSizeInBytes;
            return true;
        }
    }

    [Shadows("System.Security.Cryptography.MD5")]
    public abstract class MD5Impl : HashAlgorithm
    {
        public const int HashSizeInBits = 128;
        public const int HashSizeInBytes = 16;

        protected MD5Impl() { HashSizeValue = HashSizeInBits; }

        public static MD5 Create() => (MD5)(object)new Md5Algorithm();

        public static byte[] HashData(byte[] source)
        {
            if (source == null) throw new ArgumentNullException("source");
            return HashData(new ReadOnlySpan<byte>(source));
        }

        public static byte[] HashData(ReadOnlySpan<byte> source)
        {
            byte[] digest = new byte[HashSizeInBytes];
            Md5Engine.HashTo(source, digest);
            return digest;
        }

        public static int HashData(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            if (destination.Length < HashSizeInBytes) throw new ArgumentException("Destination is too short.", "destination");
            Md5Engine.HashTo(source, destination);
            return HashSizeInBytes;
        }

        public static bool TryHashData(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
        {
            if (destination.Length < HashSizeInBytes) { bytesWritten = 0; return false; }
            Md5Engine.HashTo(source, destination);
            bytesWritten = HashSizeInBytes;
            return true;
        }
    }

    internal sealed class Md5Algorithm : MD5
    {
        private readonly Md5Engine _engine = new Md5Engine();
        public override void Initialize() => _engine.Reset();
        protected override void HashCore(byte[] array, int ibStart, int cbSize) => _engine.Append(new ReadOnlySpan<byte>(array, ibStart, cbSize));
        protected override byte[] HashFinal() => _engine.Finish();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _engine.Reset();
            base.Dispose(disposing);
        }
    }

    internal sealed class Sha384Algorithm : SHA384
    {
        private readonly Sha512Engine _engine = new Sha512Engine(is384: true);
        public override void Initialize() => _engine.Reset();
        protected override void HashCore(byte[] array, int ibStart, int cbSize) => _engine.Append(new ReadOnlySpan<byte>(array, ibStart, cbSize));
        protected override byte[] HashFinal() => _engine.Finish();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _engine.Reset();
            base.Dispose(disposing);
        }
    }

    internal sealed class Sha512Algorithm : SHA512
    {
        private readonly Sha512Engine _engine = new Sha512Engine(is384: false);
        public override void Initialize() => _engine.Reset();
        protected override void HashCore(byte[] array, int ibStart, int cbSize) => _engine.Append(new ReadOnlySpan<byte>(array, ibStart, cbSize));
        protected override byte[] HashFinal() => _engine.Finish();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _engine.Reset();
            base.Dispose(disposing);
        }
    }

    internal sealed class Sha1Algorithm : SHA1
    {
        private readonly Sha1Engine _engine = new Sha1Engine();
        public override void Initialize() => _engine.Reset();
        protected override void HashCore(byte[] array, int ibStart, int cbSize) => _engine.Append(new ReadOnlySpan<byte>(array, ibStart, cbSize));
        protected override byte[] HashFinal() => _engine.Finish();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _engine.Reset();
            base.Dispose(disposing);
        }
    }

    internal sealed class Sha256Algorithm : SHA256
    {
        private readonly Sha256Engine _engine = new Sha256Engine();
        public override void Initialize() => _engine.Reset();
        protected override void HashCore(byte[] array, int ibStart, int cbSize) => _engine.Append(new ReadOnlySpan<byte>(array, ibStart, cbSize));
        protected override byte[] HashFinal() => _engine.Finish();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _engine.Reset();
            base.Dispose(disposing);
        }
    }

    [Shadows("System.Security.Cryptography.IncrementalHash")]
    public sealed class IncrementalHashImpl : IDisposable
    {
        private readonly HashAlgorithmName _name;
        private readonly HashEngine _engine;
        private bool _disposed;

        private IncrementalHashImpl(HashAlgorithmName name, HashEngine engine) { _name = name; _engine = engine; }

        public HashAlgorithmName AlgorithmName => _name;
        public int HashLengthInBytes => _engine.HashSizeInBytes;

        public static IncrementalHashImpl CreateHash(HashAlgorithmName hashAlgorithm) =>
            new IncrementalHashImpl(hashAlgorithm, HashEngine.For(hashAlgorithm));

        public static IncrementalHashImpl CreateHMAC(HashAlgorithmName hashAlgorithm, byte[] key)
        {
            if (key == null) throw new ArgumentNullException("key");
            return CreateHMAC(hashAlgorithm, new ReadOnlySpan<byte>(key));
        }

        public static IncrementalHashImpl CreateHMAC(HashAlgorithmName hashAlgorithm, ReadOnlySpan<byte> key) =>
            new IncrementalHashImpl(hashAlgorithm, new HmacHashEngine(new HmacEngine(hashAlgorithm, key)));

        /// <summary>HMAC (Crypto/Pbkdf2.cs) behind the HashEngine interface.</summary>
        private sealed class HmacHashEngine : HashEngine
        {
            private readonly HmacEngine _hmac;
            public HmacHashEngine(HmacEngine hmac) { _hmac = hmac; }
            public override int HashSizeInBytes => _hmac.HashSizeInBytes;
            public override void Reset() => _hmac.Finish();
            public void Clear() => _hmac.Dispose();
            public override void Append(ReadOnlySpan<byte> data) => _hmac.Append(data);
            public override byte[] Finish() => _hmac.Finish();
            public override void Finish(Span<byte> destination) => _hmac.Finish(destination);
            public override HashEngine Clone() => throw new NotSupportedException();
            public override void CopyStateFrom(HashEngine source) => throw new NotSupportedException();
        }

        public void AppendData(byte[] data)
        {
            if (data == null) throw new ArgumentNullException("data");
            AppendData(new ReadOnlySpan<byte>(data));
        }

        public void AppendData(byte[] data, int offset, int count)
        {
            if (data == null) throw new ArgumentNullException("data");
            if (offset < 0) throw new ArgumentOutOfRangeException("offset", "Non-negative number required.");
            if (count < 0 || count > data.Length) throw new ArgumentOutOfRangeException("count", "Specified argument was out of the range of valid values.");
            if (data.Length - count < offset) throw new ArgumentException("Offset and length were out of bounds for the array or count is greater than the number of elements from index to the end of the source collection.");
            AppendData(new ReadOnlySpan<byte>(data, offset, count));
        }

        public void AppendData(ReadOnlySpan<byte> data)
        {
            if (_disposed) throw new ObjectDisposedException("IncrementalHash");
            _engine.Append(data);
        }

        public byte[] GetHashAndReset()
        {
            if (_disposed) throw new ObjectDisposedException("IncrementalHash");
            return _engine.Finish();
        }

        public int GetHashAndReset(Span<byte> destination)
        {
            if (_disposed) throw new ObjectDisposedException("IncrementalHash");
            if (destination.Length < _engine.HashSizeInBytes) throw new ArgumentException("Destination is too short.", "destination");
            _engine.Finish(destination);
            return _engine.HashSizeInBytes;
        }

        public bool TryGetHashAndReset(Span<byte> destination, out int bytesWritten)
        {
            if (_disposed) throw new ObjectDisposedException("IncrementalHash");
            if (destination.Length < _engine.HashSizeInBytes) { bytesWritten = 0; return false; }
            bytesWritten = GetHashAndReset(destination);
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_engine is HmacHashEngine hmac) hmac.Clear();
            else _engine.Reset();
        }
    }
}
#endif
