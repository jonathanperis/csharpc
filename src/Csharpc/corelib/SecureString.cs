// System.Security.SecureString and the Marshal members that copy one to native memory. On Unix .NET keeps a
// SecureString's characters in unencrypted native memory too, so the behavior (Length, mutation, read-only,
// disposal, the copies Marshal hands out) is what matters here: NetworkCredential (System.Net.Primitives, from
// IL) holds its password as a string or a SecureString.
#nullable disable
using System;
using System.Runtime.InteropServices;
using System.Security;

namespace CsharpcCoreLib
{
    [Shadows("System.Security.SecureString")]
    public sealed unsafe class SecureStringImpl : IDisposable
    {
        private const int MaxLength = 65536;

        private readonly object _lock = new object();
        private char[] _chars;
        private int _length;
        private bool _readOnly;
        private bool _disposed;

        public SecureStringImpl() { _chars = new char[8]; }

        [CLSCompliant(false)]
        public SecureStringImpl(char* value, int length)
        {
            if (value == null) throw new ArgumentNullException("value");
            if (length < 0) throw new ArgumentOutOfRangeException("length", length, "Non-negative number required.");
            if (length > MaxLength) throw new ArgumentOutOfRangeException("length", length, "The length cannot exceed 65536 characters.");
            _chars = new char[Math.Max(length, 8)];
            for (int i = 0; i < length; i++) _chars[i] = value[i];
            _length = length;
        }

        private void EnsureNotDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(null);
        }

        private void EnsureNotReadOnly()
        {
            if (_readOnly) throw new InvalidOperationException("Instance is read-only.");
        }

        public int Length
        {
            get { lock (_lock) { EnsureNotDisposed(); return _length; } }
        }

        private static void WipeChars(char[] chars, int length)
        {
            fixed (char* p = chars)
            {
                ushort* u = (ushort*)p;
                for (int i = 0; i < length; i++) System.Threading.Volatile.Write(ref u[i], (ushort)0);
            }
        }

        private void Grow()
        {
            int newLen = Math.Min(_chars.Length * 2, MaxLength);
            char[] next = new char[newLen];
            Array.Copy(_chars, 0, next, 0, _length);
            WipeChars(_chars, _chars.Length);
            _chars = next;
        }

        public void AppendChar(char c)
        {
            lock (_lock)
            {
                EnsureNotDisposed();
                EnsureNotReadOnly();
                if (_length == MaxLength) throw new ArgumentOutOfRangeException("capacity", "The length cannot exceed 65536 characters.");
                if (_length == _chars.Length) Grow();
                _chars[_length++] = c;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                EnsureNotDisposed();
                EnsureNotReadOnly();
                WipeChars(_chars, _length);
                _length = 0;
            }
        }

        public SecureString Copy()
        {
            lock (_lock)
            {
                EnsureNotDisposed();
                var copy = new SecureStringImpl();
                copy._chars = (char[])_chars.Clone();
                copy._length = _length;
                return (SecureString)(object)copy;
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                WipeChars(_chars, _chars.Length);
                _disposed = true;
            }
        }

        public void InsertAt(int index, char c)
        {
            lock (_lock)
            {
                EnsureNotDisposed();
                EnsureNotReadOnly();
                if (index < 0 || index > _length) throw new ArgumentOutOfRangeException("index", index, "Index was out of range. Must be non-negative and less than or equal to the size of the collection.");
                if (_length >= MaxLength) throw new ArgumentOutOfRangeException("index", "The length cannot exceed 65536 characters.");
                if (_length == _chars.Length) Grow();
                Array.Copy(_chars, index, _chars, index + 1, _length - index);
                _chars[index] = c;
                _length++;
            }
        }

        public bool IsReadOnly()
        {
            lock (_lock) { EnsureNotDisposed(); return _readOnly; }
        }

        public void MakeReadOnly()
        {
            lock (_lock) { EnsureNotDisposed(); _readOnly = true; }
        }

        public void RemoveAt(int index)
        {
            lock (_lock)
            {
                EnsureNotDisposed();
                EnsureNotReadOnly();
                if (index < 0 || index >= _length) throw new ArgumentOutOfRangeException("index", index, "Index was out of range. Must be non-negative and less than or equal to the size of the collection.");
                Array.Copy(_chars, index + 1, _chars, index, _length - index - 1);
                int last = --_length;
                fixed (char* p = _chars) System.Threading.Volatile.Write(ref ((ushort*)p)[last], (ushort)0);
            }
        }

        public void SetAt(int index, char c)
        {
            lock (_lock)
            {
                EnsureNotDisposed();
                EnsureNotReadOnly();
                if (index < 0 || index >= _length) throw new ArgumentOutOfRangeException("index", index, "Index was out of range. Must be non-negative and less than or equal to the size of the collection.");
                _chars[index] = c;
            }
        }

        internal IntPtr ToUnicode(bool coTaskMem)
        {
            lock (_lock)
            {
                EnsureNotDisposed();
                int byteLen = (_length + 1) * 2;
                char* dest = (char*)(coTaskMem ? Marshal.AllocCoTaskMem(byteLen) : Marshal.AllocHGlobal(byteLen));
                for (int i = 0; i < _length; i++) dest[i] = _chars[i];
                dest[_length] = '\0';
                return (IntPtr)dest;
            }
        }

        internal IntPtr ToBSTR()
        {
            lock (_lock)
            {
                EnsureNotDisposed();
#if CSHARPC_TARGET_WINDOWS
                fixed (char* ptr = _chars)
                {
                    void* bstr = SysAllocStringLen(ptr, (uint)_length);
                    if (bstr == null) throw new OutOfMemoryException();
                    return (IntPtr)bstr;
                }
#else
                byte* block = (byte*)Libc.Alloc((nuint)(4 + (_length + 1) * 2));
                *(int*)block = _length * 2;
                char* chars = (char*)(block + 4);
                for (int i = 0; i < _length; i++) chars[i] = _chars[i];
                chars[_length] = '\0';
                return (IntPtr)chars;
#endif
            }
        }

        internal IntPtr ToAnsi(bool coTaskMem)
        {
            lock (_lock)
            {
                EnsureNotDisposed();
#if CSHARPC_TARGET_WINDOWS
                fixed (char* ptr = _chars)
                {
                    const uint CP_ACP = 0, WC_NO_BEST_FIT_CHARS = 0x400;
                    uint flags = WC_NO_BEST_FIT_CHARS;
                    int n = 0;
                    if (_length > 0)
                    {
                        n = WideCharToMultiByte(CP_ACP, flags, ptr, _length, null, 0, null, null);
                        if (n == 0)
                        {
                            // Retry without WC_NO_BEST_FIT_CHARS (required when CP_ACP is UTF-8 / 65001).
                            flags = 0;
                            n = WideCharToMultiByte(CP_ACP, 0, ptr, _length, null, 0, null, null);
                            if (n == 0) throw new InvalidOperationException("WideCharToMultiByte failed.");
                        }
                    }
                    byte* dest = (byte*)(coTaskMem ? Marshal.AllocCoTaskMem(n + 1) : Marshal.AllocHGlobal(n + 1));
                    if (n > 0 && WideCharToMultiByte(CP_ACP, flags, ptr, _length, dest, n, null, null) == 0)
                    {
                        if (coTaskMem) Marshal.FreeCoTaskMem((IntPtr)dest);
                        else Marshal.FreeHGlobal((IntPtr)dest);
                        throw new InvalidOperationException("WideCharToMultiByte failed.");
                    }
                    dest[n] = 0;
                    return (IntPtr)dest;
                }
#else
                int byteCount = Utf8ByteCount(_chars, _length);
                byte* dest = (byte*)(coTaskMem ? Marshal.AllocCoTaskMem(byteCount + 1) : Marshal.AllocHGlobal(byteCount + 1));
                int written = EncodeUtf8(_chars, _length, dest);
                dest[written] = 0;
                return (IntPtr)dest;
#endif
            }
        }

#if CSHARPC_TARGET_WINDOWS
        [DllImport("oleaut32")] private static extern void* SysAllocStringLen(char* text, uint length);
        [DllImport("kernel32")] private static extern int WideCharToMultiByte(uint codePage, uint flags, char* wide, int wideCount,
            byte* multi, int multiCount, byte* defaultChar, int* usedDefault);
#else
        private static int Utf8ByteCount(char[] chars, int length)
        {
            int count = 0;
            for (int i = 0; i < length; i++)
            {
                char c = chars[i];
                if (c < 0x80) count += 1;
                else if (c < 0x800) count += 2;
                else if (c >= 0xD800 && c <= 0xDBFF && i + 1 < length && chars[i + 1] >= 0xDC00 && chars[i + 1] <= 0xDFFF) { count += 4; i++; }
                else count += 3;
            }
            return count;
        }

        private static int EncodeUtf8(char[] chars, int length, byte* dest)
        {
            int n = 0;
            for (int i = 0; i < length; i++)
            {
                uint cp = chars[i];
                if (cp >= 0xD800 && cp <= 0xDBFF && i + 1 < length && chars[i + 1] >= 0xDC00 && chars[i + 1] <= 0xDFFF)
                {
                    cp = 0x10000 + ((cp - 0xD800) << 10) + ((uint)chars[i + 1] - 0xDC00);
                    i++;
                }
                else if (cp >= 0xD800 && cp <= 0xDFFF) cp = 0xFFFD;
                if (cp < 0x80) dest[n++] = (byte)cp;
                else if (cp < 0x800) { dest[n++] = (byte)(0xC0 | (cp >> 6)); dest[n++] = (byte)(0x80 | (cp & 0x3F)); }
                else if (cp < 0x10000)
                {
                    dest[n++] = (byte)(0xE0 | (cp >> 12)); dest[n++] = (byte)(0x80 | ((cp >> 6) & 0x3F)); dest[n++] = (byte)(0x80 | (cp & 0x3F));
                }
                else
                {
                    dest[n++] = (byte)(0xF0 | (cp >> 18)); dest[n++] = (byte)(0x80 | ((cp >> 12) & 0x3F));
                    dest[n++] = (byte)(0x80 | ((cp >> 6) & 0x3F)); dest[n++] = (byte)(0x80 | (cp & 0x3F));
                }
            }
            return n;
        }
#endif
    }

    /// <summary>Marshal's SecureString conversions: a NUL-terminated copy in native memory the caller frees (and zeroes) with the matching ZeroFree in Interop.cs.</summary>
    [ShadowMembers("System.Runtime.InteropServices.Marshal")]
    internal static unsafe class MarshalSecureStringMembers
    {
        // GetHRForException (#99): the exception's HResult (0 for null), as .NET on Unix; WriteInt16's char overloads write the char's code.
        public static int GetHRForException(Exception e) => e?.HResult ?? 0;
        public static void WriteInt16(IntPtr ptr, char val) => Marshal.WriteInt16(ptr, (short)val);
        public static void WriteInt16(IntPtr ptr, int ofs, char val) => Marshal.WriteInt16(ptr, ofs, (short)val);

        private static SecureStringImpl Unwrap(SecureString s)
        {
            if (s == null) throw new ArgumentNullException("s");
            return (SecureStringImpl)(object)s;
        }

        public static IntPtr SecureStringToGlobalAllocUnicode(SecureString s) => Unwrap(s).ToUnicode(coTaskMem: false);
        public static IntPtr SecureStringToCoTaskMemUnicode(SecureString s) => Unwrap(s).ToUnicode(coTaskMem: true);
        public static IntPtr SecureStringToBSTR(SecureString s) => Unwrap(s).ToBSTR();
        public static IntPtr SecureStringToGlobalAllocAnsi(SecureString s) => Unwrap(s).ToAnsi(coTaskMem: false);
        public static IntPtr SecureStringToCoTaskMemAnsi(SecureString s) => Unwrap(s).ToAnsi(coTaskMem: true);
    }
}
