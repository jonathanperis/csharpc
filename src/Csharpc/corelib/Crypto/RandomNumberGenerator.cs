// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// Ported to csharpc from dotnet/runtime (release/11.0), src/libraries/System.Security.Cryptography/src/System/
// Security/Cryptography/RandomNumberGenerator{,Implementation}.cs and CryptographicOperations.cs; see
// THIRD-PARTY-NOTICES.md. The bytes come from the OS (WASI's random_get through getentropy).
// WebAssembly (WASI) only: Linux, macOS and Windows compile System.Security.Cryptography and System.Net.Security from the framework's IL
// (over the OpenSSL contract, Crypto/CryptoNative*.cs, on Linux; the NativeAOT pack's Apple crypto shim on macOS; CNG and SSPI on Windows;
// docs/il-first/System.Security.Cryptography.md, #449). WASI has no OS crypto and NativeAOT does not target it, so it keeps this copy.
#if CSHARPC_TARGET_WASI
#nullable disable
using System;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace CsharpcCoreLib
{
    [Shadows("System.Security.Cryptography.RandomNumberGenerator")]
    public abstract class RandomNumberGeneratorImpl : IDisposable
    {
        private static RandomNumberGenerator s_singleton;

        protected RandomNumberGeneratorImpl() { }

        public static RandomNumberGenerator Create() => s_singleton ??= (RandomNumberGenerator)(object)new SystemRandomNumberGenerator();

        public void Dispose() => Dispose(true);
        protected virtual void Dispose(bool disposing) { }

        public abstract void GetBytes(byte[] data);

        public virtual void GetBytes(byte[] data, int offset, int count)
        {
            VerifyGetBytes(data, offset, count);
            if (count > 0)
            {
                if (offset == 0 && count == data.Length) GetBytes(data);
                else
                {
                    var tempData = new byte[count];
                    try
                    {
                        GetBytes(tempData);
                        Buffer.BlockCopy(tempData, 0, data, offset, count);
                    }
                    finally
                    {
                        CryptographicOperationsMembers.ZeroMemory(tempData);
                    }
                }
            }
        }

        public virtual void GetBytes(Span<byte> data)
        {
            byte[] array = new byte[data.Length];
            try
            {
                GetBytes(array, 0, data.Length);
                new ReadOnlySpan<byte>(array, 0, data.Length).CopyTo(data);
            }
            finally
            {
                CryptographicOperationsMembers.ZeroMemory(array);
            }
        }

        public virtual void GetNonZeroBytes(byte[] data) => throw new NotImplementedException();

        public virtual void GetNonZeroBytes(Span<byte> data)
        {
            byte[] array = new byte[data.Length];
            try
            {
                GetNonZeroBytes(array);
                new ReadOnlySpan<byte>(array, 0, data.Length).CopyTo(data);
            }
            finally
            {
                CryptographicOperationsMembers.ZeroMemory(array);
            }
        }

        public static void Fill(Span<byte> data) => FillSpan(data);

        public static int GetInt32(int fromInclusive, int toExclusive)
        {
            if (fromInclusive >= toExclusive)
                throw new ArgumentException("Range of random number does not contain at least one possibility.");
            // The same masked rejection sampling as .NET (no modulo bias).
            uint range = (uint)toExclusive - (uint)fromInclusive - 1;
            if (range == 0) return fromInclusive;
            uint mask = range;
            mask |= mask >> 1;
            mask |= mask >> 2;
            mask |= mask >> 4;
            mask |= mask >> 8;
            mask |= mask >> 16;
            uint result;
            Span<byte> bytes = stackalloc byte[4];
            do
            {
                FillSpan(bytes);
                result = mask & (uint)(bytes[0] | bytes[1] << 8 | bytes[2] << 16 | bytes[3] << 24);
            }
            while (result > range);
            return (int)result + fromInclusive;
        }

        public static int GetInt32(int toExclusive)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(toExclusive);
            return GetInt32(0, toExclusive);
        }

        // GetItems / GetString / GetHexString / Shuffle (.NET 8): HttpClient's digest authentication draws
        // its client nonce with GetString.
        public static void GetItems<T>(ReadOnlySpan<T> choices, Span<T> destination)
        {
            if (choices.IsEmpty) throw new ArgumentException("Span may not be empty.", "choices");
            GetItemsCore(choices, destination);
        }

        public static T[] GetItems<T>(ReadOnlySpan<T> choices, int length)
        {
            if (choices.IsEmpty) throw new ArgumentException("Span may not be empty.", "choices");
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            var result = new T[length];
            GetItemsCore(choices, result);
            return result;
        }

        public static string GetString(ReadOnlySpan<char> choices, int length)
        {
            if (choices.IsEmpty) throw new ArgumentException("Span may not be empty.", "choices");
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            var chars = new char[length];
            GetItemsCore(choices, chars);
            return new string(chars);
        }

        public static void GetHexString(Span<char> destination, bool lowercase = false)
        {
            if (destination.IsEmpty) return;
            ReadOnlySpan<char> hex = (lowercase ? "0123456789abcdef" : "0123456789ABCDEF").AsSpan();
            Span<byte> random = stackalloc byte[128];
            try
            {
                int pos = 0;
                while (pos < destination.Length)
                {
                    int charsLeft = destination.Length - pos;
                    int byteCount = Math.Min(random.Length, (charsLeft + 1) >> 1);
                    Span<byte> chunk = random.Slice(0, byteCount);
                    FillSpan(chunk);
                    for (int i = 0; i < byteCount && pos < destination.Length; i++)
                    {
                        byte b = chunk[i];
                        destination[pos++] = hex[b >> 4];
                        if (pos < destination.Length) destination[pos++] = hex[b & 0xF];
                    }
                }
            }
            finally
            {
                CryptographicOperationsMembers.ZeroMemory(random);
            }
        }

        public static string GetHexString(int stringLength, bool lowercase = false)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(stringLength);
            if (stringLength == 0) return string.Empty;
            var chars = new char[stringLength];
            GetHexString(chars, lowercase);
            return new string(chars);
        }

        public static void Shuffle<T>(Span<T> values)
        {
            int n = values.Length;
            for (int i = 0; i < n - 1; i++)
            {
                int j = GetInt32(i, n);
                if (i != j) { T temp = values[i]; values[i] = values[j]; values[j] = temp; }
            }
        }

        private static void GetItemsCore<T>(ReadOnlySpan<T> choices, Span<T> destination)
        {
            for (int i = 0; i < destination.Length; i++) destination[i] = choices[GetInt32(choices.Length)];
        }

        public static byte[] GetBytes(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            byte[] ret = new byte[count];
            FillSpan(ret);
            return ret;
        }

        internal static unsafe void FillSpan(Span<byte> data)
        {
            if (data.Length > 0)
                fixed (byte* ptr = data) CoreDebug.RandomBytes(ptr, data.Length);
        }

        internal static void FillNonZeroBytes(Span<byte> data)
        {
            while (data.Length > 0)
            {
                FillSpan(data);
                int first0Byte = data.IndexOf((byte)0);
                if (first0Byte < 0) return;
                // Keep the bytes before the first zero; refill from there.
                data = data.Slice(first0Byte);
                int nonZero = 0;
                for (int i = 1; i < data.Length; i++)
                    if (data[i] != 0) data[nonZero++] = data[i];
                data = data.Slice(nonZero);
            }
        }

        internal static void VerifyGetBytes(byte[] data, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(data);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (count > data.Length - offset)
                throw new ArgumentException("Offset and length were out of bounds for the array or count is greater than the number of elements from index to the end of the source collection.");
        }
    }

    /// <summary>RandomNumberGeneratorImplementation: the OS generator RandomNumberGenerator.Create() hands out.</summary>
    internal sealed class SystemRandomNumberGenerator : RandomNumberGeneratorImpl
    {
        public override void GetBytes(byte[] data)
        {
            ArgumentNullException.ThrowIfNull(data);
            FillSpan(data);
        }

        public override void GetBytes(byte[] data, int offset, int count)
        {
            VerifyGetBytes(data, offset, count);
            FillSpan(new Span<byte>(data, offset, count));
        }

        public override void GetBytes(Span<byte> data) => FillSpan(data);

        public override void GetNonZeroBytes(byte[] data)
        {
            ArgumentNullException.ThrowIfNull(data);
            FillNonZeroBytes(data);
        }

        public override void GetNonZeroBytes(Span<byte> data) => FillNonZeroBytes(data);
    }

    [ShadowMembers("System.Security.Cryptography.CryptographicOperations")]
    internal static class CryptographicOperationsMembers
    {
        // Every byte is compared whatever the earlier ones were: the time doesn't depend on where they differ.
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        public static bool FixedTimeEquals(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
        {
            if (left.Length != right.Length) return false;
            int accum = 0;
            for (int i = 0; i < left.Length; i++) accum |= left[i] - right[i];
            return accum == 0;
        }

        // Volatile writes prevent LLVM -O2 dead-store elimination from removing secret wipes.
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        public static unsafe void ZeroMemory(Span<byte> buffer)
        {
            fixed (byte* ptr = buffer)
            {
                byte* p = ptr;
                int len = buffer.Length;
                while (len > 0 && (((nuint)p & 7) != 0))
                {
                    System.Threading.Volatile.Write(ref *p, (byte)0);
                    p++;
                    len--;
                }
                while (len >= 8)
                {
                    System.Threading.Volatile.Write(ref *(ulong*)p, 0UL);
                    p += 8;
                    len -= 8;
                }
                while (len > 0)
                {
                    System.Threading.Volatile.Write(ref *p, (byte)0);
                    p++;
                    len--;
                }
            }
        }
    }
}
#endif
