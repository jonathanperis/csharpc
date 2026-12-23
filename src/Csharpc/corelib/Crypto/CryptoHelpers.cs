// Helpers of the corelib's symmetric ciphers (SymmetricCrypto.cs): byte-array cloning, IV rules and a CryptoPool that clears what it
// returns. WASI has no cipher behind them yet: Aes.Create() isn't there, a compile-time error.
// WebAssembly (WASI) only: Linux, macOS and Windows compile System.Security.Cryptography and System.Net.Security from the framework's IL
// (over the OpenSSL contract, Crypto/CryptoNative*.cs, on Linux; the NativeAOT pack's Apple crypto shim on macOS; CNG and SSPI on Windows;
// docs/il-first/System.Security.Cryptography.md, #449). WASI has no OS crypto and NativeAOT does not target it, so it keeps this copy.
#if CSHARPC_TARGET_WASI
#nullable disable

namespace CsharpcCoreLib
{
    using System;
    using System.Security.Cryptography;

    internal static class CryptoHelpers
    {
        public static byte[] CloneByteArray(this byte[] src) => src == null ? null : (byte[])src.Clone();
    }

    /// <summary>CryptoPoolLease: a rented buffer of exactly the asked length, cleared when the lease ends.</summary>
    internal ref struct CryptoPoolLease : IDisposable
    {
        private byte[] _rented;
        private bool _skipClear;

        internal Span<byte> Span { get; private set; }

        public void Dispose() => Return();

        internal void Return()
        {
            if (_rented is not null)
            {
                CryptoPool.Return(_rented, _skipClear ? 0 : Span.Length);
                _rented = null;
            }
            else if (!_skipClear) CryptographicOperations.ZeroMemory(Span);
            Span = default;
        }

        /// <summary>The caller's buffer when it is long enough, else a rented one.</summary>
        internal static CryptoPoolLease RentConditionally(int length, Span<byte> currentBuffer, out bool rented, bool skipClear = false, bool skipClearIfNotRented = false)
        {
            if (currentBuffer.Length >= length)
            {
                rented = false;
                return new CryptoPoolLease { _rented = null, _skipClear = skipClearIfNotRented || skipClear, Span = currentBuffer.Slice(0, length) };
            }
            rented = true;
            return Rent(length, skipClear);
        }

        internal static CryptoPoolLease Rent(int length, bool skipClear = false)
        {
            byte[] rented = CryptoPool.Rent(length);
            return new CryptoPoolLease { _rented = rented, _skipClear = skipClear, Span = new Span<byte>(rented, 0, length) };
        }
    }

    /// <summary>CryptoPool: single-threaded WASI bucket cache for transient sensitive data, cleared on return.</summary>
    internal static class CryptoPool
    {
        internal const int ClearAll = -1;
        private const int MinBucketSize = 16;
        private const int MaxBucketSize = 32768;
        private const int BucketCount = 12; // 16 B .. 32 KiB
        private static readonly byte[][] s_buckets = new byte[BucketCount][];

        internal static byte[] Rent(int minimumLength)
        {
            if (minimumLength < 0) throw new ArgumentOutOfRangeException(nameof(minimumLength));
            if (minimumLength == 0) return Array.Empty<byte>();
            if (minimumLength > MaxBucketSize) return new byte[minimumLength];
            int size = MinBucketSize;
            int idx = 0;
            while (size < minimumLength && idx < BucketCount - 1)
            {
                size <<= 1;
                idx++;
            }
            byte[] cached = s_buckets[idx];
            if (cached is not null)
            {
                s_buckets[idx] = null;
                return cached;
            }
            return new byte[size];
        }

        internal static void Return(byte[] array, int clearSize = ClearAll)
        {
            if (array is null) return;
            if (clearSize != 0)
                CryptographicOperations.ZeroMemory(new Span<byte>(array, 0, clearSize < 0 ? array.Length : clearSize));
            int len = array.Length;
            if (len < MinBucketSize || len > MaxBucketSize || (len & (len - 1)) != 0) return;
            int size = MinBucketSize;
            int idx = 0;
            while (size < len)
            {
                size <<= 1;
                idx++;
            }
            s_buckets[idx] = array;
        }
    }
}
#endif
