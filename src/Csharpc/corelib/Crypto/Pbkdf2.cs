// HMAC (RFC 2104) and PBKDF2 (RFC 8018) over the corelib's SHA-1 / SHA-256 (Hashing.cs): the derived
// bytes are fixed by the standards, so they equal what .NET's OS-backed Rfc2898DeriveBytes.Pbkdf2
// returns. System.IO.Compression derives its WinZip AES keys with it.
// WebAssembly (WASI) only: Linux, macOS and Windows compile System.Security.Cryptography and System.Net.Security from the framework's IL
// (over the OpenSSL contract, Crypto/CryptoNative*.cs, on Linux; the NativeAOT pack's Apple crypto shim on macOS; CNG and SSPI on Windows;
// docs/il-first/System.Security.Cryptography.md, #449). WASI has no OS crypto and NativeAOT does not target it, so it keeps this copy.
#if CSHARPC_TARGET_WASI
#nullable disable
using System;
using System.Security.Cryptography;
using System.Text;

namespace CsharpcCoreLib
{
    internal sealed class HmacEngine : IDisposable
    {
        private readonly HashEngine _inner, _outer, _innerBase, _outerBase;

        public HmacEngine(HashAlgorithmName name, ReadOnlySpan<byte> key)
        {
            _inner = HashEngine.For(name);
            _outer = HashEngine.For(name);
            int blockSize = _inner.BlockSizeInBytes;
            Span<byte> k = stackalloc byte[blockSize];
            Span<byte> innerPad = stackalloc byte[blockSize];
            Span<byte> outerPad = stackalloc byte[blockSize];
            try
            {
                if (key.Length > blockSize)
                {
                    _inner.Append(key);
                    Span<byte> hashedKey = stackalloc byte[_inner.HashSizeInBytes];
                    try
                    {
                        _inner.Finish(hashedKey);
                        hashedKey.CopyTo(k);
                    }
                    finally { CryptographicOperationsMembers.ZeroMemory(hashedKey); }
                }
                else key.CopyTo(k);
                for (int i = 0; i < blockSize; i++)
                {
                    innerPad[i] = (byte)(k[i] ^ 0x36);
                    outerPad[i] = (byte)(k[i] ^ 0x5C);
                }
                // Precompute post-pad midstates once so Finish/PBKDF2 skips 2 compressions per call.
                _inner.Append(innerPad);
                _outer.Append(outerPad);
                _innerBase = _inner.Clone();
                _outerBase = _outer.Clone();
            }
            finally
            {
                CryptographicOperationsMembers.ZeroMemory(k);
                CryptographicOperationsMembers.ZeroMemory(innerPad);
                CryptographicOperationsMembers.ZeroMemory(outerPad);
            }
        }

        public int HashSizeInBytes => _inner.HashSizeInBytes;

        public void Append(ReadOnlySpan<byte> data) => _inner.Append(data);

        /// <summary>The MAC of everything appended; the engine is ready for the next message with the same key.</summary>
        public byte[] Finish()
        {
            byte[] mac = new byte[HashSizeInBytes];
            Finish(mac);
            return mac;
        }

        /// <summary>Writes the MAC directly into destination (no heap allocation); restores precomputed pad midstates.</summary>
        public void Finish(Span<byte> destination)
        {
            Span<byte> innerHash = stackalloc byte[HashSizeInBytes];
            try
            {
                Finish(destination, innerHash);
            }
            finally
            {
                CryptographicOperationsMembers.ZeroMemory(innerHash);
            }
        }

        /// <summary>Writes the MAC into destination using caller-owned innerHash scratch (caller wipes innerHash in finally).</summary>
        internal void Finish(Span<byte> destination, Span<byte> innerHash)
        {
            _inner.FinishNoReset(innerHash);
            _outer.Append(innerHash);
            _outer.FinishNoReset(destination);
            _inner.CopyStateFrom(_innerBase);
            _outer.CopyStateFrom(_outerBase);
        }

        public void Dispose()
        {
            _inner.Reset();
            _outer.Reset();
            _innerBase?.Reset();
            _outerBase?.Reset();
        }
    }

    [ShadowMembers("System.Security.Cryptography.Rfc2898DeriveBytes")]
    internal static class Rfc2898DeriveBytesMembers
    {
        public static byte[] Pbkdf2(byte[] password, byte[] salt, int iterations, HashAlgorithmName hashAlgorithm, int outputLength)
        {
            ArgumentNullException.ThrowIfNull(password);
            ArgumentNullException.ThrowIfNull(salt);
            return Pbkdf2(new ReadOnlySpan<byte>(password), new ReadOnlySpan<byte>(salt), iterations, hashAlgorithm, outputLength);
        }

        public static byte[] Pbkdf2(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, int iterations, HashAlgorithmName hashAlgorithm, int outputLength)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(iterations);
            ArgumentOutOfRangeException.ThrowIfNegative(outputLength);
            HashEngine.Validate(hashAlgorithm);
            byte[] result = new byte[outputLength];
            Pbkdf2Core(password, salt, result, iterations, hashAlgorithm);
            return result;
        }

        public static void Pbkdf2(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, Span<byte> destination, int iterations, HashAlgorithmName hashAlgorithm)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(iterations);
            HashEngine.Validate(hashAlgorithm);
            Pbkdf2Core(password, salt, destination, iterations, hashAlgorithm);
        }

        public static byte[] Pbkdf2(string password, byte[] salt, int iterations, HashAlgorithmName hashAlgorithm, int outputLength)
        {
            ArgumentNullException.ThrowIfNull(password);
            ArgumentNullException.ThrowIfNull(salt);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(iterations);
            ArgumentOutOfRangeException.ThrowIfNegative(outputLength);
            HashEngine.Validate(hashAlgorithm);
            byte[] passwordBytes = Encoding.UTF8.GetBytes(password);
            try
            {
                return Pbkdf2(new ReadOnlySpan<byte>(passwordBytes), new ReadOnlySpan<byte>(salt), iterations, hashAlgorithm, outputLength);
            }
            finally
            {
                CryptographicOperationsMembers.ZeroMemory(passwordBytes);
            }
        }

        private static unsafe void WipeChars(char[] chars)
        {
            fixed (char* p = chars)
            {
                ushort* u = (ushort*)p;
                for (int i = 0; i < chars.Length; i++) System.Threading.Volatile.Write(ref u[i], (ushort)0);
            }
        }

        public static byte[] Pbkdf2(ReadOnlySpan<char> password, ReadOnlySpan<byte> salt, int iterations, HashAlgorithmName hashAlgorithm, int outputLength)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(iterations);
            ArgumentOutOfRangeException.ThrowIfNegative(outputLength);
            HashEngine.Validate(hashAlgorithm);
            char[] chars = password.ToArray();
            byte[] passwordBytes = null;
            try
            {
                passwordBytes = Encoding.UTF8.GetBytes(chars);
                return Pbkdf2(new ReadOnlySpan<byte>(passwordBytes), salt, iterations, hashAlgorithm, outputLength);
            }
            finally
            {
                if (passwordBytes != null) CryptographicOperationsMembers.ZeroMemory(passwordBytes);
                WipeChars(chars);
            }
        }

        public static void Pbkdf2(ReadOnlySpan<char> password, ReadOnlySpan<byte> salt, Span<byte> destination, int iterations, HashAlgorithmName hashAlgorithm)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(iterations);
            HashEngine.Validate(hashAlgorithm);
            char[] chars = password.ToArray();
            byte[] passwordBytes = null;
            try
            {
                passwordBytes = Encoding.UTF8.GetBytes(chars);
                Pbkdf2(new ReadOnlySpan<byte>(passwordBytes), salt, destination, iterations, hashAlgorithm);
            }
            finally
            {
                if (passwordBytes != null) CryptographicOperationsMembers.ZeroMemory(passwordBytes);
                WipeChars(chars);
            }
        }

        private static void Pbkdf2Core(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, Span<byte> destination, int iterations, HashAlgorithmName hashAlgorithm)
        {
            HashEngine.Validate(hashAlgorithm);
            if (destination.IsEmpty) return;
            using var hmac = new HmacEngine(hashAlgorithm, password);
            int hashLength = hmac.HashSizeInBytes;
            Span<byte> counter = stackalloc byte[4];
            Span<byte> u = stackalloc byte[hashLength];
            Span<byte> t = stackalloc byte[hashLength];
            Span<byte> innerHash = stackalloc byte[hashLength];
            try
            {
                uint block = 1;
                for (int offset = 0; offset < destination.Length; block++)
                {
                    counter[0] = (byte)(block >> 24); counter[1] = (byte)(block >> 16); counter[2] = (byte)(block >> 8); counter[3] = (byte)block;
                    // T_i = U_1 xor ... xor U_c, U_1 = PRF(P, S || INT(i)), U_j = PRF(P, U_{j-1})
                    hmac.Append(salt);
                    hmac.Append(counter);
                    hmac.Finish(u, innerHash);
                    u.CopyTo(t);
                    for (int j = 1; j < iterations; j++)
                    {
                        hmac.Append(u);
                        hmac.Finish(u, innerHash);
                        for (int k = 0; k < t.Length; k++) t[k] ^= u[k];
                    }
                    int remaining = destination.Length - offset;
                    int n = Math.Min(hashLength, remaining);
                    t.Slice(0, n).CopyTo(destination.Slice(offset));
                    if (remaining <= hashLength) break;
                    offset += hashLength;
                }
            }
            finally
            {
                CryptographicOperationsMembers.ZeroMemory(innerHash);
                CryptographicOperationsMembers.ZeroMemory(u);
                CryptographicOperationsMembers.ZeroMemory(t);
            }
        }
    }

    /// <summary>The one-shot HMACSHA*.HashData of .NET 6+ (Npgsql's SCRAM-SHA-256 authentication), over HmacEngine.</summary>
    internal static class HmacOneShot
    {
        internal static byte[] Hash(HashAlgorithmName name, byte[] key, byte[] source)
        {
            ArgumentNullException.ThrowIfNull(key);
            ArgumentNullException.ThrowIfNull(source);
            return Hash(name, new ReadOnlySpan<byte>(key), new ReadOnlySpan<byte>(source));
        }

        internal static byte[] Hash(HashAlgorithmName name, ReadOnlySpan<byte> key, ReadOnlySpan<byte> source)
        {
            using var hmac = new HmacEngine(name, key);
            hmac.Append(source);
            return hmac.Finish();
        }

        internal static int Hash(HashAlgorithmName name, ReadOnlySpan<byte> key, ReadOnlySpan<byte> source, Span<byte> destination)
        {
            using var hmac = new HmacEngine(name, key);
            if (destination.Length < hmac.HashSizeInBytes) throw new ArgumentException("Destination is too short.", "destination");
            hmac.Append(source);
            hmac.Finish(destination);
            return hmac.HashSizeInBytes;
        }

        internal static bool TryHash(HashAlgorithmName name, ReadOnlySpan<byte> key, ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
        {
            using var hmac = new HmacEngine(name, key);
            if (destination.Length < hmac.HashSizeInBytes) { bytesWritten = 0; return false; }
            hmac.Append(source);
            hmac.Finish(destination);
            bytesWritten = hmac.HashSizeInBytes;
            return true;
        }
    }

    [ShadowMembers("System.Security.Cryptography.HMACSHA256")]
    internal static class HMACSHA256Members
    {
        public static byte[] HashData(byte[] key, byte[] source) => HmacOneShot.Hash(HashAlgorithmName.SHA256, key, source);
        public static byte[] HashData(ReadOnlySpan<byte> key, ReadOnlySpan<byte> source) => HmacOneShot.Hash(HashAlgorithmName.SHA256, key, source);
        public static int HashData(ReadOnlySpan<byte> key, ReadOnlySpan<byte> source, Span<byte> destination) => HmacOneShot.Hash(HashAlgorithmName.SHA256, key, source, destination);
        public static bool TryHashData(ReadOnlySpan<byte> key, ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten) =>
            HmacOneShot.TryHash(HashAlgorithmName.SHA256, key, source, destination, out bytesWritten);
    }

    [ShadowMembers("System.Security.Cryptography.HMACSHA1")]
    internal static class HMACSHA1Members
    {
        public static byte[] HashData(byte[] key, byte[] source) => HmacOneShot.Hash(HashAlgorithmName.SHA1, key, source);
        public static byte[] HashData(ReadOnlySpan<byte> key, ReadOnlySpan<byte> source) => HmacOneShot.Hash(HashAlgorithmName.SHA1, key, source);
        public static int HashData(ReadOnlySpan<byte> key, ReadOnlySpan<byte> source, Span<byte> destination) => HmacOneShot.Hash(HashAlgorithmName.SHA1, key, source, destination);
        public static bool TryHashData(ReadOnlySpan<byte> key, ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten) =>
            HmacOneShot.TryHash(HashAlgorithmName.SHA1, key, source, destination, out bytesWritten);
    }

    [ShadowMembers("System.Security.Cryptography.HMACSHA384")]
    internal static class HMACSHA384Members
    {
        public static byte[] HashData(byte[] key, byte[] source) => HmacOneShot.Hash(HashAlgorithmName.SHA384, key, source);
        public static byte[] HashData(ReadOnlySpan<byte> key, ReadOnlySpan<byte> source) => HmacOneShot.Hash(HashAlgorithmName.SHA384, key, source);
        public static int HashData(ReadOnlySpan<byte> key, ReadOnlySpan<byte> source, Span<byte> destination) => HmacOneShot.Hash(HashAlgorithmName.SHA384, key, source, destination);
        public static bool TryHashData(ReadOnlySpan<byte> key, ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten) =>
            HmacOneShot.TryHash(HashAlgorithmName.SHA384, key, source, destination, out bytesWritten);
    }

    [ShadowMembers("System.Security.Cryptography.HMACSHA512")]
    internal static class HMACSHA512Members
    {
        public static byte[] HashData(byte[] key, byte[] source) => HmacOneShot.Hash(HashAlgorithmName.SHA512, key, source);
        public static byte[] HashData(ReadOnlySpan<byte> key, ReadOnlySpan<byte> source) => HmacOneShot.Hash(HashAlgorithmName.SHA512, key, source);
        public static int HashData(ReadOnlySpan<byte> key, ReadOnlySpan<byte> source, Span<byte> destination) => HmacOneShot.Hash(HashAlgorithmName.SHA512, key, source, destination);
        public static bool TryHashData(ReadOnlySpan<byte> key, ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten) =>
            HmacOneShot.TryHash(HashAlgorithmName.SHA512, key, source, destination, out bytesWritten);
    }
}
#endif
