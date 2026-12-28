// Minimal System.Runtime.InteropServices.JavaScript implementation for browser-wasm / WASI targets.
// Matches the exact surface emitted by .NET 11's Microsoft.Interop.JavaScript.JSImportGenerator.
#if CSHARPC_TARGET_WASI
#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace CsharpcCoreLib
{
    [Shadows("System.Runtime.InteropServices.JavaScript.JSException")]
    public class JSExceptionImpl : Exception
    {
        public JSExceptionImpl(string msg) : base(msg) { }
    }

    [Shadows("System.Runtime.InteropServices.JavaScript.JSMarshalerType")]
    public sealed class JSMarshalerTypeImpl
    {
        internal const byte TagVoid = 0;
        internal const byte TagBoolean = 1;
        internal const byte TagByte = 2;
        internal const byte TagChar = 3;
        internal const byte TagInt16 = 4;
        internal const byte TagInt32 = 5;
        internal const byte TagInt52 = 6;
        internal const byte TagBigInt64 = 7;
        internal const byte TagSingle = 8;
        internal const byte TagDouble = 9;
        internal const byte TagIntPtr = 10;
        internal const byte TagString = 11;
        internal const byte TagException = 12;
        internal const byte TagDateTime = 13;
        internal const byte TagDateTimeOffset = 14;
        internal const byte TagJSObject = 15;
        internal const byte TagObject = 16;

        internal readonly byte Tag;
        internal readonly byte ElementTag;

        private JSMarshalerTypeImpl(byte tag, byte elementTag = 0)
        {
            Tag = tag;
            ElementTag = elementTag;
        }

        public static JSMarshalerTypeImpl Void { get; } = new(TagVoid);
        public static JSMarshalerTypeImpl Discard { get; } = new(TagVoid);
        public static JSMarshalerTypeImpl Boolean { get; } = new(TagBoolean);
        public static JSMarshalerTypeImpl Byte { get; } = new(TagByte);
        public static JSMarshalerTypeImpl Char { get; } = new(TagChar);
        public static JSMarshalerTypeImpl Int16 { get; } = new(TagInt16);
        public static JSMarshalerTypeImpl Int32 { get; } = new(TagInt32);
        public static JSMarshalerTypeImpl Int52 { get; } = new(TagInt52);
        public static JSMarshalerTypeImpl BigInt64 { get; } = new(TagBigInt64);
        public static JSMarshalerTypeImpl Single { get; } = new(TagSingle);
        public static JSMarshalerTypeImpl Double { get; } = new(TagDouble);
        public static JSMarshalerTypeImpl IntPtr { get; } = new(TagIntPtr);
        public static JSMarshalerTypeImpl String { get; } = new(TagString);
        public static JSMarshalerTypeImpl Exception { get; } = new(TagException);
        public static JSMarshalerTypeImpl DateTime { get; } = new(TagDateTime);
        public static JSMarshalerTypeImpl DateTimeOffset { get; } = new(TagDateTimeOffset);
        public static JSMarshalerTypeImpl JSObject { get; } = new(TagJSObject);
        public static JSMarshalerTypeImpl Object { get; } = new(TagObject);

        public static JSMarshalerTypeImpl Nullable(JSMarshalerTypeImpl primitive) => new(primitive.Tag, 1);
        public static JSMarshalerTypeImpl Task() => throw new PlatformNotSupportedException("JSInterop Task marshaling is not supported by csharpc yet");
        public static JSMarshalerTypeImpl Task(JSMarshalerTypeImpl result) => throw new PlatformNotSupportedException("JSInterop Task<T> marshaling is not supported by csharpc yet");
        public static JSMarshalerTypeImpl Array(JSMarshalerTypeImpl element) => throw new PlatformNotSupportedException("JSInterop array marshaling is not supported by csharpc yet");
        public static JSMarshalerTypeImpl ArraySegment(JSMarshalerTypeImpl element) => throw new PlatformNotSupportedException("JSInterop ArraySegment marshaling is not supported by csharpc yet");
        public static JSMarshalerTypeImpl Span(JSMarshalerTypeImpl element) => throw new PlatformNotSupportedException("JSInterop Span marshaling is not supported by csharpc yet");
    }

    /// <summary>
    /// Fixed 24-byte blittable slot shared with the generated browser-wasm ES module DataView:
    ///   offset  0: int32 type tag (JSMarshalerTypeImpl.Tag*)
    ///   offset  4: int32 flags (bit 0 = null, bit 1 = owned heap buffer to free)
    ///   offset  8: int64 payload (integer/float bits, or pointer to UTF-16LE buffer)
    ///   offset 16: int32 length (UTF-16 char count for strings/exceptions)
    ///   offset 20: int32 reserved
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    [Shadows("System.Runtime.InteropServices.JavaScript.JSMarshalerArgument")]
    public unsafe struct JSMarshalerArgumentImpl
    {
        internal const int FlagNull = 1;
        internal const int FlagOwned = 2;

        internal int _type;
        internal int _flags;
        internal long _value;
        internal int _length;
        internal int _reserved;

        public void Initialize()
        {
            _type = JSMarshalerTypeImpl.TagVoid;
            _flags = 0;
            _value = 0;
            _length = 0;
            _reserved = 0;
        }

        internal void FreeOwned()
        {
            if ((_flags & FlagOwned) != 0 && _value != 0)
            {
                Marshal.FreeHGlobal((nint)(nuint)(ulong)_value);
                _value = 0;
                _length = 0;
                _flags &= ~FlagOwned;
            }
        }

        private void WriteString(byte tag, string? value)
        {
            _type = tag;
            if (value is null)
            {
                _flags = FlagNull;
                _value = 0;
                _length = 0;
                return;
            }
            int byteCount = checked(value.Length * 2);
            nint ptr = byteCount == 0 ? 0 : Marshal.AllocHGlobal(byteCount);
            if (byteCount > 0)
            {
                fixed (char* src = value)
                    Buffer.MemoryCopy(src, (void*)ptr, byteCount, byteCount);
            }
            _flags = byteCount > 0 ? FlagOwned : 0;
            _value = (long)(nuint)ptr;
            _length = value.Length;
        }

        private string? ReadString()
        {
            try
            {
                if ((_flags & FlagNull) != 0 || _type == JSMarshalerTypeImpl.TagVoid)
                    return null;
                if (_length < 0)
                    throw new ArgumentOutOfRangeException(nameof(_length));
                if (_length == 0)
                    return string.Empty;
                if (_value == 0)
                    throw new NullReferenceException();
                return new string((char*)(nuint)(ulong)_value, 0, _length);
            }
            finally
            {
                FreeOwned();
            }
        }

        public void ToJS(bool value) { _type = JSMarshalerTypeImpl.TagBoolean; _flags = 0; _value = value ? 1 : 0; _length = 0; }
        public void ToManaged(out bool value) { value = _value != 0; }
        public void ToJS(bool? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagBoolean; _flags = FlagNull; _value = 0; _length = 0; } }
        public void ToManaged(out bool? value) { value = (_flags & FlagNull) != 0 ? null : _value != 0; }

        public void ToJS(byte value) { _type = JSMarshalerTypeImpl.TagByte; _flags = 0; _value = value; _length = 0; }
        public void ToManaged(out byte value) { value = (byte)_value; }
        public void ToJS(byte? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagByte; _flags = FlagNull; _value = 0; _length = 0; } }
        public void ToManaged(out byte? value) { value = (_flags & FlagNull) != 0 ? null : (byte)_value; }

        public void ToJS(char value) { _type = JSMarshalerTypeImpl.TagChar; _flags = 0; _value = value; _length = 0; }
        public void ToManaged(out char value) { value = (char)_value; }
        public void ToJS(char? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagChar; _flags = FlagNull; _value = 0; _length = 0; } }
        public void ToManaged(out char? value) { value = (_flags & FlagNull) != 0 ? null : (char)_value; }

        public void ToJS(short value) { _type = JSMarshalerTypeImpl.TagInt16; _flags = 0; _value = value; _length = 0; }
        public void ToManaged(out short value) { value = (short)_value; }
        public void ToJS(short? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagInt16; _flags = FlagNull; _value = 0; _length = 0; } }
        public void ToManaged(out short? value) { value = (_flags & FlagNull) != 0 ? null : (short)_value; }

        public void ToJS(int value) { _type = JSMarshalerTypeImpl.TagInt32; _flags = 0; _value = value; _length = 0; }
        public void ToManaged(out int value) { value = (int)_value; }
        public void ToJS(int? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagInt32; _flags = FlagNull; _value = 0; _length = 0; } }
        public void ToManaged(out int? value) { value = (_flags & FlagNull) != 0 ? null : (int)_value; }

        public void ToJS(long value)
        {
            if (value is < -9007199254740991L or > 9007199254740991L)
                throw new OverflowException("Value is outside the JavaScript safe integer range (Int52).");
            _type = JSMarshalerTypeImpl.TagInt52;
            _flags = 0;
            _value = value;
            _length = 0;
        }
        public void ToManaged(out long value) { value = _value; }
        public void ToJS(long? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagInt52; _flags = FlagNull; _value = 0; _length = 0; } }
        public void ToManaged(out long? value) { value = (_flags & FlagNull) != 0 ? null : _value; }

        public void ToJSBig(long value) { _type = JSMarshalerTypeImpl.TagBigInt64; _flags = 0; _value = value; _length = 0; }
        public void ToManagedBig(out long value) { value = _value; }
        public void ToJSBig(long? value) { if (value.HasValue) ToJSBig(value.Value); else { _type = JSMarshalerTypeImpl.TagBigInt64; _flags = FlagNull; _value = 0; _length = 0; } }
        public void ToManagedBig(out long? value) { value = (_flags & FlagNull) != 0 ? null : _value; }

        public void ToJS(float value) { _type = JSMarshalerTypeImpl.TagSingle; _flags = 0; _value = BitConverter.SingleToInt32Bits(value); _length = 0; }
        public void ToManaged(out float value) { value = BitConverter.Int32BitsToSingle((int)_value); }
        public void ToJS(float? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagSingle; _flags = FlagNull; _value = 0; _length = 0; } }
        public void ToManaged(out float? value) { value = (_flags & FlagNull) != 0 ? null : BitConverter.Int32BitsToSingle((int)_value); }

        public void ToJS(double value) { _type = JSMarshalerTypeImpl.TagDouble; _flags = 0; _value = BitConverter.DoubleToInt64Bits(value); _length = 0; }
        public void ToManaged(out double value) { value = BitConverter.Int64BitsToDouble(_value); }
        public void ToJS(double? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagDouble; _flags = FlagNull; _value = 0; _length = 0; } }
        public void ToManaged(out double? value) { value = (_flags & FlagNull) != 0 ? null : BitConverter.Int64BitsToDouble(_value); }

        public void ToJS(nint value) { _type = JSMarshalerTypeImpl.TagIntPtr; _flags = 0; _value = value; _length = 0; }
        public void ToManaged(out nint value) { value = (nint)_value; }
        public void ToJS(nint? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagIntPtr; _flags = FlagNull; _value = 0; _length = 0; } }
        public void ToManaged(out nint? value) { value = (_flags & FlagNull) != 0 ? null : (nint)_value; }

        public void ToJS(void* value) { _type = JSMarshalerTypeImpl.TagIntPtr; _flags = 0; _value = (long)(nuint)value; _length = 0; }
        public void ToManaged(out void* value) { value = (void*)(nint)_value; }

        public void ToJS(string? value) => WriteString(JSMarshalerTypeImpl.TagString, value);
        public void ToManaged(out string? value) { value = ReadString(); }

        public void ToJS(Exception? value) => WriteString(JSMarshalerTypeImpl.TagException, value is null ? null : (string.IsNullOrEmpty(value.Message) ? value.ToString() : value.Message));
        public void ToManaged(out Exception? value)
        {
            string? msg = ReadString();
            value = msg is null ? null : new JSExceptionImpl(msg);
        }
    }

    [Shadows("System.Runtime.InteropServices.JavaScript.JSFunctionBinding")]
    public sealed unsafe class JSFunctionBindingImpl
    {
        private readonly int _handle;

        private JSFunctionBindingImpl(int handle) => _handle = handle;

        [DllImport("env", EntryPoint = "csharpc_js_bind_import")]
        private static extern int BindImport(char* fnPtr, int fnLen, char* modPtr, int modLen, byte* sigs, int sigLen);

        [DllImport("env", EntryPoint = "csharpc_js_invoke")]
        private static extern void InvokeImport(int handle, JSMarshalerArgumentImpl* args, int count);

        [DllImport("env", EntryPoint = "csharpc_js_bind_export")]
        private static extern void BindExport(char* namePtr, int nameLen, int signatureHash, byte* sigs, int sigLen);

        private static byte[] EncodeSignatures(ReadOnlySpan<JSMarshalerTypeImpl> signatures)
        {
            var encoded = new byte[signatures.Length];
            for (int i = 0; i < signatures.Length; i++) encoded[i] = signatures[i].Tag;
            return encoded;
        }

        public static JSFunctionBindingImpl BindJSFunction(string functionName, string moduleName, ReadOnlySpan<JSMarshalerTypeImpl> signatures)
        {
            var sigBytes = EncodeSignatures(signatures);
            fixed (char* fnPtr = functionName)
            fixed (char* modPtr = moduleName)
            fixed (byte* sigPtr = sigBytes)
            {
                int id = BindImport(fnPtr, functionName.Length, modPtr, moduleName.Length, sigPtr, sigBytes.Length);
                if (id < 0)
                    throw new JSExceptionImpl($"JSImport '{moduleName}.{functionName}' could not be bound");
                return new JSFunctionBindingImpl(id);
            }
        }

        public static JSFunctionBindingImpl BindManagedFunction(string fullyQualifiedName, int signatureHash, ReadOnlySpan<JSMarshalerTypeImpl> signatures)
        {
            var sigBytes = EncodeSignatures(signatures);
            fixed (char* namePtr = fullyQualifiedName)
            fixed (byte* sigPtr = sigBytes)
                BindExport(namePtr, fullyQualifiedName.Length, signatureHash, sigPtr, sigBytes.Length);
            return new JSFunctionBindingImpl(signatureHash);
        }

        public static void InvokeJS(JSFunctionBindingImpl signature, Span<JSMarshalerArgumentImpl> arguments)
        {
            try
            {
                fixed (JSMarshalerArgumentImpl* argsPtr = arguments)
                    InvokeImport(signature._handle, argsPtr, arguments.Length);
            }
            finally
            {
                // Free managed-allocated argument buffers (indices 2..). Exception/return slots are freed on ToManaged.
                for (int i = 2; i < arguments.Length; i++)
                    arguments[i].FreeOwned();
            }
            if (arguments.Length > 0 && arguments[0]._type == JSMarshalerTypeImpl.TagException)
            {
                if (arguments.Length > 1) arguments[1].FreeOwned();
                arguments[0].ToManaged(out Exception? ex);
                throw ex ?? new JSExceptionImpl("JavaScript call failed");
            }
        }
    }

    [Shadows("System.Runtime.InteropServices.JavaScript.JSHost")]
    public static class JSHostImpl
    {
        public static Task ImportAsync(string moduleName, string moduleUrl, CancellationToken cancellationToken = default) =>
            throw new PlatformNotSupportedException("Dynamic JSHost.ImportAsync is not supported by csharpc yet; pass imported modules to instantiate(..., { imports })");
    }
}
#endif
