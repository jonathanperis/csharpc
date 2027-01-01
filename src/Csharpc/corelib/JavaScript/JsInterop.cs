// Minimal System.Runtime.InteropServices.JavaScript implementation for browser-wasm / WASI targets.
// Matches the exact surface emitted by .NET 11's Microsoft.Interop.JavaScript.JSImportGenerator.
#if CSHARPC_TARGET_WASI
#nullable enable
using System;
using System.Collections.Generic;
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
        internal const byte TagArray = 17;
        internal const byte TagArraySegment = 18;
        internal const byte TagSpan = 19;
        internal const byte TagTask = 20;

        internal readonly byte Tag;
        internal readonly byte ElementTag;
        internal readonly byte SubElementTag;

        private JSMarshalerTypeImpl(byte tag, byte elementTag = 0, byte subElementTag = 0)
        {
            Tag = tag;
            ElementTag = elementTag;
            SubElementTag = subElementTag;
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

        private static bool IsPrimitiveBufferElement(byte tag) =>
            tag is TagByte or TagInt32 or TagSingle or TagDouble;

        private static bool IsSupportedArrayElement(byte tag) =>
            IsPrimitiveBufferElement(tag) || tag == TagString;

        public static JSMarshalerTypeImpl Nullable(JSMarshalerTypeImpl primitive) => new(primitive.Tag, 1);

        public static JSMarshalerTypeImpl Task() => new(TagTask, TagVoid);

        public static JSMarshalerTypeImpl Task(JSMarshalerTypeImpl result)
        {
            if (result.Tag == TagVoid
                || result.Tag is >= TagBoolean and <= TagIntPtr
                || result.Tag == TagString
                || (result.Tag == TagArray && IsSupportedArrayElement(result.ElementTag)))
                return new(TagTask, result.Tag, result.ElementTag);
            throw new PlatformNotSupportedException($"JSInterop Task<{result.Tag}> marshaling is not supported by csharpc yet");
        }

        public static JSMarshalerTypeImpl Array(JSMarshalerTypeImpl element)
        {
            if (IsSupportedArrayElement(element.Tag))
                return new(TagArray, element.Tag);
            throw new PlatformNotSupportedException($"JSInterop array element tag {element.Tag} marshaling is not supported by csharpc yet");
        }

        public static JSMarshalerTypeImpl ArraySegment(JSMarshalerTypeImpl element)
        {
            if (IsPrimitiveBufferElement(element.Tag))
                return new(TagArraySegment, element.Tag);
            throw new PlatformNotSupportedException($"JSInterop ArraySegment element tag {element.Tag} marshaling is not supported by csharpc yet");
        }

        public static JSMarshalerTypeImpl Span(JSMarshalerTypeImpl element)
        {
            if (IsPrimitiveBufferElement(element.Tag))
                return new(TagSpan, element.Tag);
            throw new PlatformNotSupportedException($"JSInterop Span element tag {element.Tag} marshaling is not supported by csharpc yet");
        }
    }

    /// <summary>
    /// Fixed 24-byte blittable slot shared with the generated browser-wasm ES module DataView:
    ///   offset  0: int32 type tag (JSMarshalerTypeImpl.Tag*)
    ///   offset  4: int32 flags (Flag*)
    ///   offset  8: int64 payload (integer/float bits, promise/task handle, or pointer to heap buffer/nested slot)
    ///   offset 16: int32 length (element/char count, or 1 for a nested owned slot)
    ///   offset 20: int32 reserved (element tag for array/span/segment, or inner tag for resolved Task&lt;T&gt;)
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    [Shadows("System.Runtime.InteropServices.JavaScript.JSMarshalerArgument")]
    public unsafe struct JSMarshalerArgumentImpl
    {
        [Shadows("System.Runtime.InteropServices.JavaScript.JSMarshalerArgument+ArgumentToManagedCallback`1")]
        public delegate void ArgumentToManagedCallback<T>(ref JSMarshalerArgumentImpl arg, out T value);

        [Shadows("System.Runtime.InteropServices.JavaScript.JSMarshalerArgument+ArgumentToJSCallback`1")]
        public delegate void ArgumentToJSCallback<T>(ref JSMarshalerArgumentImpl arg, T value);

        internal const int FlagNull = 1;
        internal const int FlagOwned = 2;
        internal const int FlagTaskResolved = 4;
        internal const int FlagTaskRejected = 8;
        internal const int FlagTaskPending = 16;
        internal const int FlagOwnedSlot = 32;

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
                nint ptr = (nint)(nuint)(ulong)_value;
                if ((_flags & FlagOwnedSlot) != 0)
                    ((JSMarshalerArgumentImpl*)ptr)->FreeOwned();
                Marshal.FreeHGlobal(ptr);
                _value = 0;
                _length = 0;
                _flags &= ~(FlagOwned | FlagOwnedSlot);
            }
        }

        private void WriteString(byte tag, string? value)
        {
            _type = tag;
            _reserved = 0;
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

        // Span<T> maps to a JS MemoryView (live TypedArray over wasm linear memory): point directly at the caller's span
        // (csharpc's GC is non-moving and the caller's span stays live across InvokeJS) so JS mutations are visible without
        // losing writes when FreeOwned runs.
        private void WriteSpan<T>(byte elemTag, Span<T> value) where T : unmanaged
        {
            _type = JSMarshalerTypeImpl.TagSpan;
            _reserved = elemTag;
            _flags = 0;
            _length = value.Length;
            _value = value.Length == 0 ? 0 : (long)(nuint)System.Runtime.CompilerServices.Unsafe.AsPointer(ref MemoryMarshal.GetReference(value));
        }

        private void WriteBuffer<T>(byte slotTag, byte elemTag, Span<T> value, int elemSize, bool isNull) where T : unmanaged
        {
            _type = slotTag;
            _reserved = elemTag;
            if (isNull)
            {
                _flags = FlagNull;
                _value = 0;
                _length = 0;
                return;
            }
            int byteCount = checked(value.Length * elemSize);
            nint ptr = byteCount == 0 ? 0 : Marshal.AllocHGlobal(byteCount);
            if (byteCount > 0)
            {
                fixed (T* src = value)
                    Buffer.MemoryCopy(src, (void*)ptr, byteCount, byteCount);
            }
            _flags = byteCount > 0 ? FlagOwned : 0;
            _value = (long)(nuint)ptr;
            _length = value.Length;
        }

        private T[]? ReadArray<T>(int elemSize) where T : unmanaged
        {
            try
            {
                if ((_flags & FlagNull) != 0 || _type == JSMarshalerTypeImpl.TagVoid)
                    return null;
                if (_length < 0)
                    throw new ArgumentOutOfRangeException(nameof(_length));
                if (_length == 0)
                    return Array.Empty<T>();
                if (_value == 0)
                    throw new NullReferenceException();
                var arr = new T[_length];
                int byteCount = checked(_length * elemSize);
                fixed (T* dst = arr)
                    Buffer.MemoryCopy((void*)(nuint)(ulong)_value, dst, byteCount, byteCount);
                return arr;
            }
            finally
            {
                FreeOwned();
            }
        }

        private Span<T> ReadSpan<T>() where T : unmanaged
        {
            // Do not free: the JS host owns the temporary buffer and copies mutations back to the caller TypedArray.
            if ((_flags & FlagNull) != 0 || _type == JSMarshalerTypeImpl.TagVoid || _length == 0)
                return Span<T>.Empty;
            if (_length < 0)
                throw new ArgumentOutOfRangeException(nameof(_length));
            if (_value == 0)
                throw new NullReferenceException();
            return new Span<T>((void*)(nuint)(ulong)_value, _length);
        }

        private ArraySegment<T> ReadArraySegment<T>(int elemSize) where T : unmanaged
        {
            T[]? arr = ReadArray<T>(elemSize);
            return arr is null ? default : new ArraySegment<T>(arr);
        }

        private void WriteStringArray(string?[]? value)
        {
            _type = JSMarshalerTypeImpl.TagArray;
            _reserved = JSMarshalerTypeImpl.TagString;
            if (value is null)
            {
                _flags = FlagNull;
                _value = 0;
                _length = 0;
                return;
            }
            int count = value.Length;
            if (count == 0)
            {
                _flags = 0;
                _value = 0;
                _length = 0;
                return;
            }
            int headerBytes = checked(count * 4);
            int totalChars = 0;
            for (int i = 0; i < count; i++)
            {
                string? s = value[i];
                if (s is not null) totalChars = checked(totalChars + s.Length);
            }
            int totalBytes = checked(headerBytes + checked(totalChars * 2));
            nint ptr = Marshal.AllocHGlobal(totalBytes);
            int* lengths = (int*)ptr;
            char* chars = (char*)((byte*)ptr + headerBytes);
            int charOff = 0;
            for (int i = 0; i < count; i++)
            {
                string? s = value[i];
                if (s is null)
                {
                    lengths[i] = -1;
                    continue;
                }
                lengths[i] = s.Length;
                if (s.Length > 0)
                {
                    fixed (char* src = s)
                        Buffer.MemoryCopy(src, chars + charOff, (long)(totalChars - charOff) * 2, checked(s.Length * 2));
                    charOff += s.Length;
                }
            }
            _flags = FlagOwned;
            _value = (long)(nuint)ptr;
            _length = count;
        }

        private string?[]? ReadStringArray()
        {
            try
            {
                if ((_flags & FlagNull) != 0 || _type == JSMarshalerTypeImpl.TagVoid)
                    return null;
                if (_length < 0)
                    throw new ArgumentOutOfRangeException(nameof(_length));
                if (_length == 0)
                    return Array.Empty<string?>();
                if (_value == 0)
                    throw new NullReferenceException();
                int count = _length;
                int headerBytes = checked(count * 4);
                byte* raw = (byte*)(nuint)(ulong)_value;
                int* lengths = (int*)raw;
                char* chars = (char*)(raw + headerBytes);
                var result = new string?[count];
                int charOff = 0;
                for (int i = 0; i < count; i++)
                {
                    int len = lengths[i];
                    if (len < -1)
                        throw new ArgumentOutOfRangeException(nameof(_length));
                    if (len == -1)
                    {
                        result[i] = null;
                    }
                    else if (len == 0)
                    {
                        result[i] = string.Empty;
                    }
                    else
                    {
                        _ = checked(charOff + len);
                        result[i] = new string(chars + charOff, 0, len);
                        charOff += len;
                    }
                }
                return result;
            }
            finally
            {
                FreeOwned();
            }
        }

        private static Exception ExtractTaskException(Task task)
        {
            if (task.IsFaulted && task.Exception is { } agg)
                return agg.InnerException ?? agg;
            if (task.IsCanceled)
                return new TaskCanceledException("A task was canceled.");
            return new JSExceptionImpl("Task failed");
        }

        private void WriteRejectedTask(Exception ex)
        {
            WriteString(JSMarshalerTypeImpl.TagTask, string.IsNullOrEmpty(ex.Message) ? ex.ToString() : ex.Message);
            _flags |= FlagTaskRejected;
        }

        public void ToJS(bool value) { _type = JSMarshalerTypeImpl.TagBoolean; _flags = 0; _value = value ? 1 : 0; _length = 0; _reserved = 0; }
        public void ToManaged(out bool value) { value = _value != 0; }
        public void ToJS(bool? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagBoolean; _flags = FlagNull; _value = 0; _length = 0; _reserved = 0; } }
        public void ToManaged(out bool? value) { value = (_flags & FlagNull) != 0 ? null : _value != 0; }

        public void ToJS(byte value) { _type = JSMarshalerTypeImpl.TagByte; _flags = 0; _value = value; _length = 0; _reserved = 0; }
        public void ToManaged(out byte value) { value = (byte)_value; }
        public void ToJS(byte? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagByte; _flags = FlagNull; _value = 0; _length = 0; _reserved = 0; } }
        public void ToManaged(out byte? value) { value = (_flags & FlagNull) != 0 ? null : (byte)_value; }

        public void ToJS(char value) { _type = JSMarshalerTypeImpl.TagChar; _flags = 0; _value = value; _length = 0; _reserved = 0; }
        public void ToManaged(out char value) { value = (char)_value; }
        public void ToJS(char? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagChar; _flags = FlagNull; _value = 0; _length = 0; _reserved = 0; } }
        public void ToManaged(out char? value) { value = (_flags & FlagNull) != 0 ? null : (char)_value; }

        public void ToJS(short value) { _type = JSMarshalerTypeImpl.TagInt16; _flags = 0; _value = value; _length = 0; _reserved = 0; }
        public void ToManaged(out short value) { value = (short)_value; }
        public void ToJS(short? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagInt16; _flags = FlagNull; _value = 0; _length = 0; _reserved = 0; } }
        public void ToManaged(out short? value) { value = (_flags & FlagNull) != 0 ? null : (short)_value; }

        public void ToJS(int value) { _type = JSMarshalerTypeImpl.TagInt32; _flags = 0; _value = value; _length = 0; _reserved = 0; }
        public void ToManaged(out int value) { value = (int)_value; }
        public void ToJS(int? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagInt32; _flags = FlagNull; _value = 0; _length = 0; _reserved = 0; } }
        public void ToManaged(out int? value) { value = (_flags & FlagNull) != 0 ? null : (int)_value; }

        public void ToJS(long value)
        {
            if (value is < -9007199254740991L or > 9007199254740991L)
                throw new OverflowException("Value is outside the JavaScript safe integer range (Int52).");
            _type = JSMarshalerTypeImpl.TagInt52;
            _flags = 0;
            _value = value;
            _length = 0;
            _reserved = 0;
        }
        public void ToManaged(out long value) { value = _value; }
        public void ToJS(long? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagInt52; _flags = FlagNull; _value = 0; _length = 0; _reserved = 0; } }
        public void ToManaged(out long? value) { value = (_flags & FlagNull) != 0 ? null : _value; }

        public void ToJSBig(long value) { _type = JSMarshalerTypeImpl.TagBigInt64; _flags = 0; _value = value; _length = 0; _reserved = 0; }
        public void ToManagedBig(out long value) { value = _value; }
        public void ToJSBig(long? value) { if (value.HasValue) ToJSBig(value.Value); else { _type = JSMarshalerTypeImpl.TagBigInt64; _flags = FlagNull; _value = 0; _length = 0; _reserved = 0; } }
        public void ToManagedBig(out long? value) { value = (_flags & FlagNull) != 0 ? null : _value; }

        public void ToJS(float value) { _type = JSMarshalerTypeImpl.TagSingle; _flags = 0; _value = BitConverter.SingleToInt32Bits(value); _length = 0; _reserved = 0; }
        public void ToManaged(out float value) { value = BitConverter.Int32BitsToSingle((int)_value); }
        public void ToJS(float? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagSingle; _flags = FlagNull; _value = 0; _length = 0; _reserved = 0; } }
        public void ToManaged(out float? value) { value = (_flags & FlagNull) != 0 ? null : BitConverter.Int32BitsToSingle((int)_value); }

        public void ToJS(double value) { _type = JSMarshalerTypeImpl.TagDouble; _flags = 0; _value = BitConverter.DoubleToInt64Bits(value); _length = 0; _reserved = 0; }
        public void ToManaged(out double value) { value = BitConverter.Int64BitsToDouble(_value); }
        public void ToJS(double? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagDouble; _flags = FlagNull; _value = 0; _length = 0; _reserved = 0; } }
        public void ToManaged(out double? value) { value = (_flags & FlagNull) != 0 ? null : BitConverter.Int64BitsToDouble(_value); }

        public void ToJS(nint value) { _type = JSMarshalerTypeImpl.TagIntPtr; _flags = 0; _value = value; _length = 0; _reserved = 0; }
        public void ToManaged(out nint value) { value = (nint)_value; }
        public void ToJS(nint? value) { if (value.HasValue) ToJS(value.Value); else { _type = JSMarshalerTypeImpl.TagIntPtr; _flags = FlagNull; _value = 0; _length = 0; _reserved = 0; } }
        public void ToManaged(out nint? value) { value = (_flags & FlagNull) != 0 ? null : (nint)_value; }

        public void ToJS(void* value) { _type = JSMarshalerTypeImpl.TagIntPtr; _flags = 0; _value = (long)(nuint)value; _length = 0; _reserved = 0; }
        public void ToManaged(out void* value) { value = (void*)(nint)_value; }

        public void ToJS(string? value) => WriteString(JSMarshalerTypeImpl.TagString, value);
        public void ToManaged(out string? value) { value = ReadString(); }

        public void ToJS(Exception? value) => WriteString(JSMarshalerTypeImpl.TagException, value is null ? null : (string.IsNullOrEmpty(value.Message) ? value.ToString() : value.Message));
        public void ToManaged(out Exception? value)
        {
            string? msg = ReadString();
            value = msg is null ? null : new JSExceptionImpl(msg);
        }

        public void ToJS(byte[]? value) => WriteBuffer<byte>(JSMarshalerTypeImpl.TagArray, JSMarshalerTypeImpl.TagByte, value is null ? Span<byte>.Empty : value.AsSpan(), 1, value is null);
        public void ToManaged(out byte[]? value) { value = ReadArray<byte>(1); }

        public void ToJS(int[]? value) => WriteBuffer<int>(JSMarshalerTypeImpl.TagArray, JSMarshalerTypeImpl.TagInt32, value is null ? Span<int>.Empty : value.AsSpan(), 4, value is null);
        public void ToManaged(out int[]? value) { value = ReadArray<int>(4); }

        public void ToJS(float[]? value) => WriteBuffer<float>(JSMarshalerTypeImpl.TagArray, JSMarshalerTypeImpl.TagSingle, value is null ? Span<float>.Empty : value.AsSpan(), 4, value is null);
        public void ToManaged(out float[]? value) { value = ReadArray<float>(4); }

        public void ToJS(double[]? value) => WriteBuffer<double>(JSMarshalerTypeImpl.TagArray, JSMarshalerTypeImpl.TagDouble, value is null ? Span<double>.Empty : value.AsSpan(), 8, value is null);
        public void ToManaged(out double[]? value) { value = ReadArray<double>(8); }

        public void ToJS(string?[]? value) => WriteStringArray(value);
        public void ToManaged(out string?[]? value) { value = ReadStringArray(); }

        public void ToJS(Span<byte> value) => WriteSpan<byte>(JSMarshalerTypeImpl.TagByte, value);
        public void ToManaged(out Span<byte> value) { value = ReadSpan<byte>(); }

        public void ToJS(Span<int> value) => WriteSpan<int>(JSMarshalerTypeImpl.TagInt32, value);
        public void ToManaged(out Span<int> value) { value = ReadSpan<int>(); }

        public void ToJS(Span<float> value) => WriteSpan<float>(JSMarshalerTypeImpl.TagSingle, value);
        public void ToManaged(out Span<float> value) { value = ReadSpan<float>(); }

        public void ToJS(Span<double> value) => WriteSpan<double>(JSMarshalerTypeImpl.TagDouble, value);
        public void ToManaged(out Span<double> value) { value = ReadSpan<double>(); }

        public void ToJS(ArraySegment<byte> value) => WriteBuffer<byte>(JSMarshalerTypeImpl.TagArraySegment, JSMarshalerTypeImpl.TagByte, value.Array is null ? Span<byte>.Empty : value.AsSpan(), 1, value.Array is null);
        public void ToManaged(out ArraySegment<byte> value) { value = ReadArraySegment<byte>(1); }

        public void ToJS(ArraySegment<int> value) => WriteBuffer<int>(JSMarshalerTypeImpl.TagArraySegment, JSMarshalerTypeImpl.TagInt32, value.Array is null ? Span<int>.Empty : value.AsSpan(), 4, value.Array is null);
        public void ToManaged(out ArraySegment<int> value) { value = ReadArraySegment<int>(4); }

        public void ToJS(ArraySegment<float> value) => WriteBuffer<float>(JSMarshalerTypeImpl.TagArraySegment, JSMarshalerTypeImpl.TagSingle, value.Array is null ? Span<float>.Empty : value.AsSpan(), 4, value.Array is null);
        public void ToManaged(out ArraySegment<float> value) { value = ReadArraySegment<float>(4); }

        public void ToJS(ArraySegment<double> value) => WriteBuffer<double>(JSMarshalerTypeImpl.TagArraySegment, JSMarshalerTypeImpl.TagDouble, value.Array is null ? Span<double>.Empty : value.AsSpan(), 8, value.Array is null);
        public void ToManaged(out ArraySegment<double> value) { value = ReadArraySegment<double>(8); }

        public void ToJS(Task? value)
        {
            if (value is null)
            {
                _type = JSMarshalerTypeImpl.TagTask;
                _flags = FlagNull;
                _value = 0;
                _length = 0;
                _reserved = JSMarshalerTypeImpl.TagVoid;
                return;
            }
            if (value.IsCompleted)
            {
                if (value.IsCompletedSuccessfully)
                {
                    _type = JSMarshalerTypeImpl.TagTask;
                    _flags = FlagTaskResolved;
                    _value = 0;
                    _length = 0;
                    _reserved = JSMarshalerTypeImpl.TagVoid;
                }
                else
                {
                    WriteRejectedTask(ExtractTaskException(value));
                }
                return;
            }
            int promiseId = JSFunctionBindingImpl.CreatePromise();
            value.GetAwaiter().UnsafeOnCompleted(() =>
            {
                if (value.IsCompletedSuccessfully)
                {
                    JSFunctionBindingImpl.ResolvePromise(promiseId, 0, null);
                }
                else
                {
                    JSMarshalerArgumentImpl exArg = default;
                    exArg.ToJS(ExtractTaskException(value));
                    try { JSFunctionBindingImpl.ResolvePromise(promiseId, 1, &exArg); }
                    finally { exArg.FreeOwned(); }
                }
            });
            _type = JSMarshalerTypeImpl.TagTask;
            _flags = FlagTaskPending;
            _value = promiseId;
            _length = 0;
            _reserved = JSMarshalerTypeImpl.TagVoid;
        }

        public void ToJS<T>(Task<T>? value, ArgumentToJSCallback<T> marshaler)
        {
            if (value is null)
            {
                _type = JSMarshalerTypeImpl.TagTask;
                _flags = FlagNull;
                _value = 0;
                _length = 0;
                _reserved = 0;
                return;
            }
            if (value.IsCompleted)
            {
                if (value.IsCompletedSuccessfully)
                {
                    JSMarshalerArgumentImpl* inner = (JSMarshalerArgumentImpl*)Marshal.AllocHGlobal(sizeof(JSMarshalerArgumentImpl));
                    inner->Initialize();
                    try
                    {
                        marshaler(ref *inner, value.Result);
                    }
                    catch
                    {
                        inner->FreeOwned();
                        Marshal.FreeHGlobal((nint)inner);
                        throw;
                    }
                    _type = JSMarshalerTypeImpl.TagTask;
                    _flags = FlagTaskResolved | FlagOwned | FlagOwnedSlot;
                    _value = (long)(nuint)inner;
                    _length = 1;
                    _reserved = inner->_type;
                }
                else
                {
                    WriteRejectedTask(ExtractTaskException(value));
                }
                return;
            }
            int promiseId = JSFunctionBindingImpl.CreatePromise();
            value.GetAwaiter().UnsafeOnCompleted(() =>
            {
                if (!value.IsCompletedSuccessfully)
                {
                    JSMarshalerArgumentImpl exArg = default;
                    exArg.ToJS(ExtractTaskException(value));
                    try { JSFunctionBindingImpl.ResolvePromise(promiseId, 1, &exArg); }
                    finally { exArg.FreeOwned(); }
                    return;
                }
                JSMarshalerArgumentImpl resArg = default;
                resArg.Initialize();
                try
                {
                    marshaler(ref resArg, value.Result);
                    JSFunctionBindingImpl.ResolvePromise(promiseId, 0, &resArg);
                }
                catch (Exception ex)
                {
                    resArg.FreeOwned();
                    JSMarshalerArgumentImpl exArg = default;
                    exArg.ToJS(ex);
                    try { JSFunctionBindingImpl.ResolvePromise(promiseId, 1, &exArg); }
                    finally { exArg.FreeOwned(); }
                }
                finally
                {
                    resArg.FreeOwned();
                }
            });
            _type = JSMarshalerTypeImpl.TagTask;
            _flags = FlagTaskPending;
            _value = promiseId;
            _length = 0;
            _reserved = 0;
        }

        public void ToManaged(out Task? value)
        {
            if ((_flags & FlagNull) != 0 || _type == JSMarshalerTypeImpl.TagVoid)
            {
                value = null;
                return;
            }
            int jsHandle = (int)_value;
            var tcs = new TaskCompletionSource();
            int managedId = JSFunctionBindingImpl.RegisterPendingTask(new JSFunctionBindingImpl.VoidTaskSettler(tcs));
            JSFunctionBindingImpl.AttachTask(jsHandle, managedId);
            value = tcs.Task;
        }

        public void ToManaged<T>(out Task<T>? value, ArgumentToManagedCallback<T> marshaler)
        {
            if ((_flags & FlagNull) != 0 || _type == JSMarshalerTypeImpl.TagVoid)
            {
                value = null;
                return;
            }
            int jsHandle = (int)_value;
            var tcs = new TaskCompletionSource<T>();
            int managedId = JSFunctionBindingImpl.RegisterPendingTask(new JSFunctionBindingImpl.GenericTaskSettler<T>(tcs, marshaler));
            JSFunctionBindingImpl.AttachTask(jsHandle, managedId);
            value = tcs.Task;
        }
    }

    [Shadows("System.Runtime.InteropServices.JavaScript.JSFunctionBinding")]
    public sealed unsafe class JSFunctionBindingImpl
    {
        internal interface ITaskSettler
        {
            void Settle(JSMarshalerArgumentImpl* slot, int isReject);
        }

        internal sealed class VoidTaskSettler : ITaskSettler
        {
            private readonly TaskCompletionSource _tcs;
            public VoidTaskSettler(TaskCompletionSource tcs) => _tcs = tcs;

            public void Settle(JSMarshalerArgumentImpl* slot, int isReject)
            {
                if (isReject != 0)
                {
                    slot->ToManaged(out Exception? ex);
                    _tcs.TrySetException(ex ?? new JSExceptionImpl("JavaScript promise rejected"));
                }
                else
                {
                    _tcs.TrySetResult();
                }
            }
        }

        internal sealed class GenericTaskSettler<T> : ITaskSettler
        {
            private readonly TaskCompletionSource<T> _tcs;
            private readonly JSMarshalerArgumentImpl.ArgumentToManagedCallback<T> _marshaler;

            public GenericTaskSettler(TaskCompletionSource<T> tcs, JSMarshalerArgumentImpl.ArgumentToManagedCallback<T> marshaler)
            {
                _tcs = tcs;
                _marshaler = marshaler;
            }

            public void Settle(JSMarshalerArgumentImpl* slot, int isReject)
            {
                if (isReject != 0)
                {
                    slot->ToManaged(out Exception? ex);
                    _tcs.TrySetException(ex ?? new JSExceptionImpl("JavaScript promise rejected"));
                    return;
                }
                try
                {
                    _marshaler(ref *slot, out T res);
                    _tcs.TrySetResult(res);
                }
                catch (Exception ex)
                {
                    _tcs.TrySetException(ex);
                }
            }
        }

        private static Dictionary<int, ITaskSettler>? s_pendingTasks;
        private static int s_nextTaskId;

        internal static int RegisterPendingTask(ITaskSettler settler)
        {
            s_pendingTasks ??= new Dictionary<int, ITaskSettler>();
            int id = ++s_nextTaskId;
            s_pendingTasks[id] = settler;
            return id;
        }

        internal static void SettleTask(int managedId, int isReject, JSMarshalerArgumentImpl* slot)
        {
            if (s_pendingTasks is null || !s_pendingTasks.Remove(managedId, out ITaskSettler? settler))
                return;
            settler.Settle(slot, isReject);
        }

        private readonly int _handle;

        private JSFunctionBindingImpl(int handle) => _handle = handle;

        [DllImport("env", EntryPoint = "csharpc_js_bind_import")]
        private static extern int BindImport(char* fnPtr, int fnLen, char* modPtr, int modLen, byte* sigs, int sigLen);

        [DllImport("env", EntryPoint = "csharpc_js_invoke")]
        private static extern void InvokeImport(int handle, JSMarshalerArgumentImpl* args, int count);

        [DllImport("env", EntryPoint = "csharpc_js_bind_export")]
        private static extern void BindExport(char* namePtr, int nameLen, int signatureHash, byte* sigs, int sigLen);

        [DllImport("env", EntryPoint = "csharpc_js_create_promise")]
        internal static extern int CreatePromise();

        [DllImport("env", EntryPoint = "csharpc_js_resolve_promise")]
        internal static extern void ResolvePromise(int id, int isReject, JSMarshalerArgumentImpl* slot);

        [DllImport("env", EntryPoint = "csharpc_js_attach_task")]
        internal static extern void AttachTask(int jsHandle, int managedId);

        private static byte[] EncodeSignatures(ReadOnlySpan<JSMarshalerTypeImpl> signatures)
        {
            var encoded = new byte[checked(signatures.Length * 3)];
            for (int i = 0; i < signatures.Length; i++)
            {
                encoded[i * 3] = signatures[i].Tag;
                encoded[i * 3 + 1] = signatures[i].ElementTag;
                encoded[i * 3 + 2] = signatures[i].SubElementTag;
            }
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
