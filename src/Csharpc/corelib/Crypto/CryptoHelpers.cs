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
        public static bool UsesIv(this CipherMode cipherMode) => cipherMode != CipherMode.ECB;

        /// <summary>Stands in for MemoryMarshal.TryGetArray: csharpc's Memory&lt;T&gt; has no array to hand out.</summary>
        public static bool NoArray<T>(ReadOnlyMemory<T> memory, out ArraySegment<T> segment)
        {
            segment = default;
            return false;
        }

        public static bool NoArray<T>(Memory<T> memory, out ArraySegment<T> segment)
        {
            segment = default;
            return false;
        }
    }

    /// <summary>CryptoPoolLease: a rented buffer of exactly the asked length, cleared when the lease ends.</summary>
    internal ref struct CryptoPoolLease : IDisposable
    {
        private byte[] _rented;
        private bool _skipClear;

        internal Span<byte> Span { get; private set; }
        internal readonly bool IsRented => _rented is not null;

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
        internal static CryptoPoolLease RentConditionally(int length, Span<byte> currentBuffer, bool skipClear = false, bool skipClearIfNotRented = false) =>
            RentConditionally(length, currentBuffer, out _, skipClear, skipClearIfNotRented);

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

    /// <summary>CryptoPool: buffers for transient sensitive data, cleared on return.</summary>
    internal static class CryptoPool
    {
        internal const int ClearAll = -1;

        internal static byte[] Rent(int minimumLength) => new byte[minimumLength];

        internal static void Return(byte[] array, int clearSize = ClearAll)
        {
            CryptographicOperations.ZeroMemory(new Span<byte>(array, 0, clearSize < 0 ? array.Length : clearSize));
        }

        internal static void Return(ArraySegment<byte> arraySegment)
        {
            if (arraySegment.Array != null)
                CryptographicOperations.ZeroMemory(new Span<byte>(arraySegment.Array, arraySegment.Offset, arraySegment.Count));
        }
    }
}
#endif
