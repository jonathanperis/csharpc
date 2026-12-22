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
        private readonly HashEngine _inner, _outer;
        private readonly byte[] _innerPad, _outerPad;

        public HmacEngine(HashAlgorithmName name, ReadOnlySpan<byte> key)
        {
            _inner = HashEngine.For(name);
            _outer = HashEngine.For(name);
            int BlockSize = _inner.BlockSizeInBytes;
            byte[] k = new byte[BlockSize];
            try
            {
                if (key.Length > BlockSize)
                {
                    _inner.Append(key);
                    byte[] hashedKey = _inner.Finish();
                    try { hashedKey.CopyTo(k, 0); }
                    finally { CryptographicOperationsMembers.ZeroMemory(hashedKey); }
                }
                else key.CopyTo(k);
                _innerPad = new byte[BlockSize];
                _outerPad = new byte[BlockSize];
                for (int i = 0; i < BlockSize; i++)
                {
                    _innerPad[i] = (byte)(k[i] ^ 0x36);
                    _outerPad[i] = (byte)(k[i] ^ 0x5C);
                }
            }
            finally
            {
                CryptographicOperationsMembers.ZeroMemory(k);
            }
            _inner.Append(_innerPad);
        }

        public int HashSizeInBytes => _inner.HashSizeInBytes;

        public void Append(ReadOnlySpan<byte> data) => _inner.Append(data);

        /// <summary>The MAC of everything appended; the engine is ready for the next message with the same key.</summary>
        public byte[] Finish()
        {
            byte[] innerHash = _inner.Finish();
            try
            {
                _outer.Append(_outerPad);
                _outer.Append(innerHash);
                byte[] mac = _outer.Finish();
                _inner.Append(_innerPad);
                return mac;
            }
            finally
            {
                CryptographicOperationsMembers.ZeroMemory(innerHash);
            }
        }

        public void Dispose()
        {
            _inner.Reset();
            _outer.Reset();
            CryptographicOperationsMembers.ZeroMemory(_innerPad);
            CryptographicOperationsMembers.ZeroMemory(_outerPad);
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
            byte[] counter = new byte[4];
            uint block = 1;
            for (int offset = 0; offset < destination.Length; block++)
            {
                counter[0] = (byte)(block >> 24); counter[1] = (byte)(block >> 16); counter[2] = (byte)(block >> 8); counter[3] = (byte)block;
                // T_i = U_1 xor ... xor U_c, U_1 = PRF(P, S || INT(i)), U_j = PRF(P, U_{j-1})
                hmac.Append(salt);
                hmac.Append(counter);
                byte[] u = hmac.Finish();
                byte[] t = null;
                try
                {
                    t = (byte[])u.Clone();
                    for (int j = 1; j < iterations; j++)
                    {
                        hmac.Append(u);
                        byte[] next = hmac.Finish();
                        CryptographicOperationsMembers.ZeroMemory(u);
                        u = next;
                        for (int k = 0; k < t.Length; k++) t[k] ^= u[k];
                    }
                    int remaining = destination.Length - offset;
                    int n = Math.Min(hashLength, remaining);
                    new ReadOnlySpan<byte>(t, 0, n).CopyTo(destination.Slice(offset));
                    if (remaining <= hashLength) break;
                    offset += hashLength;
                }
                finally
                {
                    CryptographicOperationsMembers.ZeroMemory(u);
                    if (t != null) CryptographicOperationsMembers.ZeroMemory(t);
                }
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
            byte[] mac = hmac.Finish();
            try
            {
                mac.CopyTo(destination);
                return mac.Length;
            }
            finally
            {
                CryptographicOperationsMembers.ZeroMemory(mac);
            }
        }

        internal static bool TryHash(HashAlgorithmName name, ReadOnlySpan<byte> key, ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten)
        {
            using var hmac = new HmacEngine(name, key);
            if (destination.Length < hmac.HashSizeInBytes) { bytesWritten = 0; return false; }
            hmac.Append(source);
            byte[] mac = hmac.Finish();
            try
            {
                mac.CopyTo(destination);
                bytesWritten = mac.Length;
                return true;
            }
            finally
            {
                CryptographicOperationsMembers.ZeroMemory(mac);
            }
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
