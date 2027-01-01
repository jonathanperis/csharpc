// Interop: Marshal, NativeMemory, NativeLibrary and the string marshallers used by
// [LibraryImport]-generated stubs — written in C# over P/Invoke to libc and the csrt runtime.
#nullable disable
using System;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    /// <summary>libc and csrt entry points the interop corelib is built on.</summary>
    internal static unsafe class Libc
    {
        [DllImport("libc")] public static extern void* malloc(nuint size);
        [DllImport("libc")] public static extern void* calloc(nuint count, nuint size);
        [DllImport("libc")] public static extern void* realloc(void* p, nuint size);
        [DllImport("libc")] public static extern void free(void* p);
        [DllImport("libc")] public static extern void* memcpy(void* dest, void* src, nuint n);
        [DllImport("libc")] public static extern void* memmove(void* dest, void* src, nuint n);
        [DllImport("libc")] public static extern void* memset(void* dest, int c, nuint n);
        [DllImport("libc")] public static extern nuint strlen(byte* s);
        [DllImport("__Internal")] public static extern int csrt_get_last_pinvoke_error();
        [DllImport("__Internal")] public static extern void csrt_set_last_pinvoke_error(int error);
        [DllImport("__Internal")] public static extern int csrt_get_last_system_error();
        [DllImport("__Internal")] public static extern void csrt_set_last_system_error(int error);
        [DllImport("__Internal")] public static extern void* csrt_pinvoke_load_library(byte* name, byte throwOnError);
        [DllImport("__Internal")] public static extern void* csrt_pinvoke_load_library_from(byte* name, byte throwOnError, byte appFirst);
        [DllImport("__Internal")] public static extern void* csrt_native_library_get_export(void* handle, byte* entry, byte throwOnError);
        [DllImport("__Internal")] public static extern void* csrt_pinvoke_resolve(byte* library, byte* entry);
        [DllImport("__Internal")] public static extern void* csrt_array_data(IntPtr array);

        public static void* Alloc(nuint size)
        {
            void* p = malloc(size == 0 ? 1 : size);
            if (p == null) throw NativeMemoryImpl.OutOfMemory();
            return p;
        }
    }

    /// <summary>UTF-8 &lt;-&gt; UTF-16 in C# (replacement character for unpaired surrogates / invalid bytes, like .NET).</summary>
    internal static unsafe class Utf8
    {
        public static int GetByteCount(string s)
        {
            int count = 0;
            checked
            {
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    if (c < 0x80) count += 1;
                    else if (c < 0x800) count += 2;
                    else if (c >= 0xD800 && c <= 0xDBFF && i + 1 < s.Length && s[i + 1] >= 0xDC00 && s[i + 1] <= 0xDFFF) { count += 4; i++; }
                    else count += 3;
                }
            }
            return count;
        }

        /// <summary>Encodes s into dest (no terminator); returns the number of bytes written.</summary>
        public static int Encode(string s, byte* dest)
        {
            int n = 0;
            for (int i = 0; i < s.Length; i++)
            {
                uint cp = s[i];
                if (cp >= 0xD800 && cp <= 0xDBFF && i + 1 < s.Length && s[i + 1] >= 0xDC00 && s[i + 1] <= 0xDFFF)
                {
                    cp = 0x10000 + ((cp - 0xD800) << 10) + ((uint)s[i + 1] - 0xDC00);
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

        /// <summary>Decodes length bytes of UTF-8; each maximal ill-formed subpart becomes U+FFFD.</summary>
        public static string Decode(byte* p, int length, string paramName = "byteLen")
        {
            ArgumentOutOfRangeException.ThrowIfNegative(length, paramName);
            if (length == 0) return "";
            if (length <= 256)
            {
                char* stackBuf = stackalloc char[256];
                int n = DecodeInto(p, length, stackBuf);
                return new string(stackBuf, 0, n);
            }
            char* buffer = (char*)Libc.Alloc(checked((nuint)length * 2));
            try
            {
                int n = DecodeInto(p, length, buffer);
                return new string(buffer, 0, n);
            }
            finally
            {
                Libc.free(buffer);
            }
        }

        /// <summary>Decodes into chars (capacity ≥ length) using Unicode maximal-subpart U+FFFD replacement; returns the char count.</summary>
        public static int DecodeInto(byte* p, int length, char* chars)
        {
            int n = 0, i = 0;
            while (i < length)
            {
                uint b0 = p[i];
                if (b0 < 0x80) { chars[n++] = (char)b0; i++; continue; }
                if (b0 >= 0xC2 && b0 <= 0xDF)
                {
                    if (i + 1 < length && (uint)(p[i + 1] - 0x80) <= 0x3F)
                    {
                        chars[n++] = (char)(((b0 & 0x1F) << 6) | (uint)(p[i + 1] & 0x3F));
                        i += 2;
                        continue;
                    }
                    chars[n++] = '\uFFFD';
                    i++;
                    continue;
                }
                if (b0 >= 0xE0 && b0 <= 0xEF)
                {
                    uint lo1 = b0 == 0xE0 ? 0xA0u : 0x80u;
                    uint hi1 = b0 == 0xED ? 0x9Fu : 0xBFu;
                    if (i + 1 < length && p[i + 1] >= lo1 && p[i + 1] <= hi1)
                    {
                        if (i + 2 < length && (uint)(p[i + 2] - 0x80) <= 0x3F)
                        {
                            chars[n++] = (char)(((b0 & 0x0F) << 12) | ((uint)(p[i + 1] & 0x3F) << 6) | (uint)(p[i + 2] & 0x3F));
                            i += 3;
                            continue;
                        }
                        chars[n++] = '\uFFFD';
                        i += 2;
                        continue;
                    }
                    chars[n++] = '\uFFFD';
                    i++;
                    continue;
                }
                if (b0 >= 0xF0 && b0 <= 0xF4)
                {
                    uint lo1 = b0 == 0xF0 ? 0x90u : 0x80u;
                    uint hi1 = b0 == 0xF4 ? 0x8Fu : 0xBFu;
                    if (i + 1 < length && p[i + 1] >= lo1 && p[i + 1] <= hi1)
                    {
                        if (i + 2 < length && (uint)(p[i + 2] - 0x80) <= 0x3F)
                        {
                            if (i + 3 < length && (uint)(p[i + 3] - 0x80) <= 0x3F)
                            {
                                uint cp = ((b0 & 0x07) << 18) | ((uint)(p[i + 1] & 0x3F) << 12) | ((uint)(p[i + 2] & 0x3F) << 6) | (uint)(p[i + 3] & 0x3F);
                                cp -= 0x10000;
                                chars[n++] = (char)(0xD800 + (cp >> 10));
                                chars[n++] = (char)(0xDC00 + (cp & 0x3FF));
                                i += 4;
                                continue;
                            }
                            chars[n++] = '\uFFFD';
                            i += 3;
                            continue;
                        }
                        chars[n++] = '\uFFFD';
                        i += 2;
                        continue;
                    }
                    chars[n++] = '\uFFFD';
                    i++;
                    continue;
                }
                chars[n++] = '\uFFFD';
                i++;
            }
            return n;
        }

        /// <summary>Malloc'd NUL-terminated UTF-8 copy (null for null).</summary>
        public static byte* ToNative(string s)
        {
            if (s == null) return null;
            byte* p = (byte*)Libc.Alloc((nuint)GetByteCount(s) + 1);
            int n = Encode(s, p);
            p[n] = 0;
            return p;
        }

        public static string FromNative(byte* p) => p == null ? null : Decode(p, (int)Libc.strlen(p));
    }

    [Shadows("System.Runtime.InteropServices.NativeMemory")]
    internal static unsafe class NativeMemoryImpl
    {
        internal static OutOfMemoryException OutOfMemory() => new OutOfMemoryException("Insufficient memory to continue the execution of the program.");

        public static void* Alloc(nuint byteCount) => Libc.Alloc(byteCount);
        public static void* Alloc(nuint elementCount, nuint elementSize)
        {
            if (elementSize != 0 && elementCount > nuint.MaxValue / elementSize) throw OutOfMemory();
            return Libc.Alloc(elementCount * elementSize);
        }
        public static void* AllocZeroed(nuint byteCount) => AllocZeroed(byteCount, 1);
        public static void* AllocZeroed(nuint elementCount, nuint elementSize)
        {
            void* p = Libc.calloc(elementCount == 0 ? 1 : elementCount, elementSize == 0 ? 1 : elementSize);
            if (p == null) throw OutOfMemory();
            return p;
        }
        public static void* Realloc(void* ptr, nuint byteCount)
        {
            void* p = Libc.realloc(ptr, byteCount == 0 ? 1 : byteCount);
            if (p == null) throw OutOfMemory();
            return p;
        }
        public static void Free(void* ptr) => Libc.free(ptr);

        // Aligned blocks over plain malloc, the same on every OS (Windows would need _aligned_free for blocks from
        // _aligned_malloc, so the portable form keeps its own header): [original pointer][size] sit just below the
        // aligned address, and AlignedFree/AlignedRealloc read them back.
        private const int AlignedHeader = 16;

        public static void* AlignedAlloc(nuint byteCount, nuint alignment)
        {
            if (alignment == 0 || (alignment & (alignment - 1)) != 0) throw new ArgumentException("The alignment must be a power of two.");
            if (alignment < 8) alignment = 8;
            if (alignment > nuint.MaxValue - AlignedHeader || byteCount > nuint.MaxValue - alignment - AlignedHeader)
                throw OutOfMemory();
            byte* raw = (byte*)Libc.Alloc(byteCount + alignment + AlignedHeader);
            nuint aligned = ((nuint)raw + AlignedHeader + alignment - 1) & ~(alignment - 1);
            ((nuint*)aligned)[-1] = (nuint)raw;
            ((nuint*)aligned)[-2] = byteCount;
            return (void*)aligned;
        }

        public static void AlignedFree(void* ptr)
        {
            if (ptr != null) Libc.free((void*)((nuint*)ptr)[-1]);
        }

        public static void* AlignedRealloc(void* ptr, nuint byteCount, nuint alignment)
        {
            if (alignment == 0 || (alignment & (alignment - 1)) != 0) throw new ArgumentException("The alignment must be a power of two.");
            void* result = AlignedAlloc(byteCount, alignment);
            if (ptr != null)
            {
                nuint old = ((nuint*)ptr)[-2];
                Libc.memmove(result, ptr, old < byteCount ? old : byteCount);
                AlignedFree(ptr);
            }
            return result;
        }

        public static void Clear(void* ptr, nuint byteCount) => Libc.memset(ptr, 0, byteCount);
        public static void Fill(void* ptr, nuint byteCount, byte value) => Libc.memset(ptr, value, byteCount);
        public static void Copy(void* source, void* destination, nuint byteCount) => Libc.memmove(destination, source, byteCount);
    }

    /// <summary>
    /// COM: a csharpc program creates no COM objects (no runtime-callable wrappers, no ComWrappers instances, as Type.IsCOMObject
    /// answers), so the questions System.ComponentModel asks of an object have their negative answers, as on any platform without COM.
    /// </summary>
    [ShadowMembers("System.Runtime.InteropServices.ComWrappers")]
    internal static class ComWrappersMembers
    {
        public static bool TryGetComInstance(object obj, out IntPtr unknown)
        {
            ArgumentNullException.ThrowIfNull(obj);
            unknown = IntPtr.Zero;
            return false;
        }

        public static bool TryGetObject(IntPtr unknown, out object obj)
        {
            if (unknown == IntPtr.Zero) throw new ArgumentNullException("unknown");
            obj = null;
            return false;
        }
    }

    [Shadows("System.Runtime.InteropServices.Marshalling.ComInterfaceMarshaller`1")]
    internal static unsafe class ComInterfaceMarshallerImpl<T>
    {
        public static void* ConvertToUnmanaged(T managed)
        {
            if (managed == null) return null;
            throw new PlatformNotSupportedException("COM interop is not supported by csharpc: no COM object exists in a csharpc program.");
        }

        public static T ConvertToManaged(void* unmanaged)
        {
            if (unmanaged == null) return default;
            throw new PlatformNotSupportedException("COM interop is not supported by csharpc: no COM object exists in a csharpc program.");
        }

        public static void Free(void* unmanaged)
        {
            if (unmanaged != null) MarshalImpl.Release((IntPtr)unmanaged);
        }
    }

    [Shadows("System.Runtime.InteropServices.Marshal")]
    internal static unsafe class MarshalImpl
    {
        public static int Release(IntPtr pUnk) =>
            throw new PlatformNotSupportedException("COM interop is not supported by csharpc: no COM object exists in a csharpc program.");

        public static int QueryInterface(IntPtr pUnk, in Guid iid, out IntPtr ppv)
        {
            if (pUnk == IntPtr.Zero)
                throw new ArgumentNullException(nameof(pUnk));
            Guid localIid = iid;
            IntPtr localPpv = IntPtr.Zero;
            int hr = ((delegate* unmanaged<IntPtr, Guid*, IntPtr*, int>)(*(void***)pUnk)[0])(pUnk, &localIid, &localPpv);
            ppv = localPpv;
            return hr;
        }

        public static bool IsComObject(object o)
        {
            ArgumentNullException.ThrowIfNull(o); // no COM objects exist (see ComWrappersMembers)
            return false;
        }

        public static int GetLastPInvokeError() => Libc.csrt_get_last_pinvoke_error();
        public static void SetLastPInvokeError(int error) => Libc.csrt_set_last_pinvoke_error(error);
        public static int GetLastWin32Error() => Libc.csrt_get_last_pinvoke_error();
        public static int GetLastSystemError() => Libc.csrt_get_last_system_error();
        public static void SetLastSystemError(int error) => Libc.csrt_set_last_system_error(error);

        // Runtime Marshal.OffsetOf support for types registered by statically lowered Marshal layout intrinsics.
        // Node layout matches FunctionCodeGen.MarshalLayout.cs: [next, mt, typeName, count, names, offsets].
        internal static IntPtr OffsetOfFromNode(void* nodePtr, string fieldName)
        {
            if (fieldName == null) ThrowHelper.MarshalArgumentNull("fieldName");
            nint* node = (nint*)nodePtr;
            nint count = node[3];
            nint* names = (nint*)node[4];
            nint* offsets = (nint*)node[5];
            for (nint i = 0; i < count; i++)
            {
                string member = CoreIntrinsics.ReinterpretAs<string>(CoreIntrinsics.PointerToObject(names[i]));
                if (string.Equals(fieldName, member, StringComparison.Ordinal))
                    return (IntPtr)offsets[i];
            }
            string typeName = CoreIntrinsics.ReinterpretAs<string>(CoreIntrinsics.PointerToObject(node[2]));
            ThrowHelper.MarshalNotMember(typeName);
            return IntPtr.Zero;
        }

        internal static IntPtr OffsetOfRuntime(Type t, string fieldName, void* head)
        {
            if (t == null) ThrowHelper.MarshalArgumentNull("t");
            if (fieldName == null) ThrowHelper.MarshalArgumentNull("fieldName");
            if (*(nint*)CoreIntrinsics.ObjectToPointer(t) != *(nint*)CoreIntrinsics.ObjectToPointer(typeof(Type)))
                ThrowHelper.MarshalArgument("Type must be a type provided by the runtime.", "t");
            if (t.ContainsGenericParameters)
                ThrowHelper.MarshalArgument("The specified Type must not be a generic type.", "t");
            nint targetMt = CoreIntrinsics.csrt_type_handle(t);
            for (nint* cur = (nint*)head; cur != null; cur = (nint*)cur[0])
            {
                if (cur[1] == targetMt)
                    return OffsetOfFromNode(cur, fieldName);
            }
            throw new NotSupportedException("'" + t + "' is missing structure marshalling data. This can happen for code that is not compatible with AOT. Inspect and fix AOT related warnings that were generated when the app was published. For more information see https://aka.ms/nativeaot-compatibility");
        }

        // Runtime Marshal.SizeOf / StructureToPtr / PtrToStructure / DestroyStructure / AsAny support.
        // Flat sentinel-terminated table entry: [0:mt, 1:nativeSize, 2:flags, 3:stringSlotCount, 4:toNative, 5:fromNative, 6:destroy, 7:alloc].
        internal const int MarshalFlagValueType = 1, MarshalFlagFixedBuffer = 4, MarshalFlagGeneric = 8, MarshalFlagAnsiChar = 16;
        private const int MarshalEntryWords = 8;

        internal static nint* FindMarshalNode(nint mt, void* head)
        {
            for (nint* cur = (nint*)head; cur != null && cur[0] != 0; cur += MarshalEntryWords)
                if (cur[0] == mt) return cur;
            return null;
        }

        private static void CheckRuntimeType(Type t, string paramName)
        {
            if (t == null) ThrowHelper.MarshalArgumentNull(paramName);
            if (*(nint*)CoreIntrinsics.ObjectToPointer(t) != *(nint*)CoreIntrinsics.ObjectToPointer(typeof(Type)))
                ThrowHelper.MarshalArgument("Type must be a type provided by the runtime.", paramName);
            if (t.ContainsGenericParameters || t.IsGenericType)
                ThrowHelper.MarshalArgument("The specified Type must not be a generic type.", paramName);
        }

        private static nint* LookupTypeMarshalNode(Type t, string paramName, void* head, bool forCopy)
        {
            CheckRuntimeType(t, paramName);
            nint mt = CoreIntrinsics.csrt_type_handle(t);
            nint* node = FindMarshalNode(mt, head);
            if (node == null)
            {
                if (t.IsEnum || t == typeof(string) || t == typeof(object) || t.IsArray || t.IsPointer || t.IsInterface || typeof(Delegate).IsAssignableFrom(t) || t == typeof(HandleRef))
                    ThrowHelper.MarshalNotMarshalable("Type '" + t + "' cannot be marshaled as an unmanaged structure; no meaningful size or offset can be computed.");
                throw new NotSupportedException("'" + t + "' is missing structure marshalling data. This can happen for code that is not compatible with AOT. Inspect and fix AOT related warnings that were generated when the app was published. For more information see https://aka.ms/nativeaot-compatibility");
            }
            if (node[1] < 0)
                ThrowHelper.MarshalNotMarshalable("Type '" + t + "' cannot be marshaled as an unmanaged structure; no meaningful size or offset can be computed.");
            if (forCopy)
            {
                if ((node[2] & MarshalFlagGeneric) != 0)
                    ThrowHelper.MarshalArgument("The specified Type must not be a generic type.", paramName);
                if ((node[2] & (MarshalFlagFixedBuffer | MarshalFlagAnsiChar)) != 0)
                    throw new NotSupportedException("Marshalling structure '" + t + "' is not supported by csharpc yet.");
            }
            return node;
        }

        private static nint* LookupObjectMarshalNode(object structure, string paramName, void* head, bool forCopy)
        {
            if (structure == null) ThrowHelper.MarshalArgumentNull(paramName);
            nint mt = *(nint*)CoreIntrinsics.ObjectToPointer(structure);
            nint* node = FindMarshalNode(mt, head);
            if (node == null || node[1] < 0)
                ThrowHelper.MarshalNotMarshalable("Type '" + structure.GetType() + "' cannot be marshaled as an unmanaged structure; no meaningful size or offset can be computed.");
            if (forCopy)
            {
                if ((node[2] & MarshalFlagGeneric) != 0)
                    ThrowHelper.MarshalArgument("The specified object must not be an instance of a generic type.", paramName);
                if ((node[2] & (MarshalFlagFixedBuffer | MarshalFlagAnsiChar)) != 0)
                    throw new NotSupportedException("Marshalling structure '" + structure.GetType() + "' is not supported by csharpc yet.");
            }
            return node;
        }

        internal static void* ManagedAddressOf(object obj, nint flags) =>
            (flags & MarshalFlagValueType) != 0
                ? (void*)((byte*)CoreIntrinsics.ObjectAddress(obj) + 8)
                : (void*)CoreIntrinsics.ObjectAddress(obj);

        internal static int SizeOfTypeRuntime(Type t, void* head) => (int)LookupTypeMarshalNode(t, "t", head, forCopy: false)[1];

        internal static int SizeOfObjectRuntime(object structure, void* head) => (int)LookupObjectMarshalNode(structure, "structure", head, forCopy: false)[1];

        internal static void StructureToPtrRuntime(object structure, IntPtr ptr, bool fDeleteOld, void* head)
        {
            nint* node = LookupObjectMarshalNode(structure, "structure", head, forCopy: true);
            if (ptr == IntPtr.Zero) ThrowHelper.MarshalArgumentNull("ptr");
            if (fDeleteOld && node[6] != 0)
            {
                var destroy = (delegate*<void*, void**, void>)node[6];
                destroy((void*)ptr, null);
            }
            var toNative = (delegate*<void*, void*, void**, byte, void>)node[4];
            toNative(ManagedAddressOf(structure, node[2]), (void*)ptr, null, 1);
        }

        internal static object PtrToStructureTypeRuntime(IntPtr ptr, Type structureType, void* head)
        {
            nint* node = LookupTypeMarshalNode(structureType, "structureType", head, forCopy: true);
            if (ptr == IntPtr.Zero) return null;
            var alloc = (delegate*<void*>)node[7];
            object instance = CoreIntrinsics.PointerToObject((IntPtr)alloc());
            var fromNative = (delegate*<void*, void*, void**, byte, void>)node[5];
            fromNative((void*)ptr, ManagedAddressOf(instance, node[2]), null, 0);
            return instance;
        }

        internal static void PtrToStructureObjectRuntime(IntPtr ptr, object structure, void* head)
        {
            nint* node = LookupObjectMarshalNode(structure, "structure", head, forCopy: true);
            if ((node[2] & MarshalFlagValueType) != 0)
                ThrowHelper.MarshalArgument("The structure must not be a value class.", "structure");
            if (ptr == IntPtr.Zero) return;
            var fromNative = (delegate*<void*, void*, void**, byte, void>)node[5];
            fromNative((void*)ptr, ManagedAddressOf(structure, node[2]), null, 0);
        }

        internal static void DestroyStructureRuntime(IntPtr ptr, Type structureType, void* head)
        {
            if (ptr == IntPtr.Zero) ThrowHelper.MarshalArgumentNull("ptr");
            nint* node = LookupTypeMarshalNode(structureType, "structuretype", head, forCopy: true);
            if (node[6] != 0)
            {
                var destroy = (delegate*<void*, void**, void>)node[6];
                destroy((void*)ptr, null);
            }
        }

        public static string GetLastPInvokeErrorMessage() => GetPInvokeErrorMessage(GetLastPInvokeError());

        /// <summary>The last P/Invoke error as an HRESULT: negative values already are one, others become FACILITY_WIN32.</summary>
        public static int GetHRForLastWin32Error()
        {
            int error = GetLastPInvokeError();
            return (error & 0x80000000) == 0x80000000 ? error : (error & 0x0000FFFF) | unchecked((int)0x80070000);
        }

        public static Exception GetExceptionForHR(int errorCode) => GetExceptionForHR(errorCode, IntPtr.Zero);

        public static Exception GetExceptionForHR(int errorCode, IntPtr errorInfo)
        {
            if (errorCode >= 0) return null;
            Exception ex = errorCode switch
            {
                unchecked((int)0x80004001) => new NotImplementedException(),
                unchecked((int)0x80004002) => new InvalidCastException(),
                unchecked((int)0x80004003) => new NullReferenceException(),
                unchecked((int)0x8007000E) => new OutOfMemoryException(),
                unchecked((int)0x80070057) or unchecked((int)0x80070006) => new ArgumentException(),
                unchecked((int)0x80070005) => new UnauthorizedAccessException(),
                unchecked((int)0x80070002) => new System.IO.FileNotFoundException(),
                unchecked((int)0x80070003) => new System.IO.DirectoryNotFoundException(),
                unchecked((int)0x80131500) => new Exception(),
                unchecked((int)0x80131600) => new ApplicationException(),
                unchecked((int)0x80131502) => new ArgumentOutOfRangeException(),
                unchecked((int)0x80131509) => new InvalidOperationException(),
                unchecked((int)0x80131515) => new NotSupportedException(),
                unchecked((int)0x80131516) => new OverflowException(),
                unchecked((int)0x80020012) or unchecked((int)0x80131532) => new DivideByZeroException(),
                unchecked((int)0x80004005) => new COMException("Unexpected HRESULT has been returned from a call to a COM component.", errorCode),
                unchecked((int)0x80131517) => new RankException(),
                unchecked((int)0x80131537) => new FormatException(),
#if CSHARPC_TARGET_WINDOWS
                _ => new COMException("0x" + Hex8(errorCode), errorCode),
#else
                _ => new COMException("Error " + (uint)errorCode + " (0x" + Hex8(errorCode) + ")", errorCode),
#endif
            };
            ex.HResult = errorCode;
            return ex;
        }

        public static void ThrowExceptionForHR(int errorCode)
        {
            if (errorCode < 0) throw GetExceptionForHR(errorCode);
        }

        public static void ThrowExceptionForHR(int errorCode, IntPtr errorInfo)
        {
            if (errorCode < 0) throw GetExceptionForHR(errorCode, errorInfo);
        }

        internal static string Hex8(int value)
        {
            Span<char> digits = stackalloc char[8];
            uint v = (uint)value;
            for (int i = 7; i >= 0; i--, v >>= 4) digits[i] = (char)((v & 0xF) < 10 ? '0' + (v & 0xF) : 'A' - 10 + (v & 0xF));
            return new string(digits);
        }

#if !CSHARPC_TARGET_WINDOWS
        // Built-in COM exists only on Windows: elsewhere .NET finds no class for a CLSID and refuses variants.
        // (Roslyn's DiaSymReader reaches these on its Windows-PDB path.)
        public static Type GetTypeFromCLSID(Guid clsid) => null;

        public static void GetNativeVariantForObject(object obj, IntPtr pDstNativeVariant) =>
            throw new PlatformNotSupportedException("COM Interop is not supported on this platform.");

        public static void GetNativeVariantForObject<T>(T obj, IntPtr pDstNativeVariant) =>
            throw new PlatformNotSupportedException("COM Interop is not supported on this platform.");
#else
        // Windows has built-in COM, which csharpc (like NativeAOT) doesn't implement: explicit, at run time.
        public static Type GetTypeFromCLSID(Guid clsid) => throw BuiltInComNotSupported();
        public static void GetNativeVariantForObject(object obj, IntPtr pDstNativeVariant) => throw BuiltInComNotSupported();
        public static void GetNativeVariantForObject<T>(T obj, IntPtr pDstNativeVariant) => throw BuiltInComNotSupported();
        private static NotSupportedException BuiltInComNotSupported() => new NotSupportedException("Built-in COM interop is not supported by csharpc yet.");
#endif

        // Delegates as native callbacks (DelegateThunks.cs): a pool of generated reverse P/Invoke thunks per delegate
        // type, so only a delegate type known at compile time can be marshalled.
        public static IntPtr GetFunctionPointerForDelegate<TDelegate>(TDelegate d) =>
            DelegateThunks.GetPointer((Delegate)(object)d, CoreIntrinsics.ReverseThunkTable<TDelegate>());
        public static IntPtr GetFunctionPointerForDelegate(Delegate d) => DelegateThunks.GetPointerUntyped(d);
        public static TDelegate GetDelegateForFunctionPointer<TDelegate>(IntPtr ptr) =>
            CoreIntrinsics.CastOrThrow<TDelegate>(DelegateThunks.FromPointer<TDelegate>(ptr));
        public static Delegate GetDelegateForFunctionPointer(IntPtr ptr, Type t)
        {
            if (ptr == IntPtr.Zero) throw new ArgumentNullException("ptr");
            if (t == null) throw new ArgumentNullException("t");
            throw new NotSupportedException("Marshal.GetDelegateForFunctionPointer(IntPtr, Type) is not supported by csharpc yet:"
                + " use the generic overload GetDelegateForFunctionPointer<TDelegate>, whose delegate type is known at compile time.");
        }

        /// <summary>Marshal.InitHandle: a SafeHandle created by marshalling code takes the native handle.</summary>
        public static void InitHandle(SafeHandle safeHandle, IntPtr handle) => ((SafeHandleImpl)(object)safeHandle).SetHandle(handle);
#if CSHARPC_TARGET_WINDOWS
        // Windows, as in .NET: HGlobal is LocalAlloc/LocalFree, CoTaskMem is CoTaskMemAlloc/Free (memory
        // native code frees with the matching allocator), "Ansi" is the system ANSI code page (CP_ACP,
        // no best-fit for these APIs) and "Auto" is UTF-16. On Unix they are all malloc/free and UTF-8.
        public static string GetPInvokeErrorMessage(int error) => WindowsMarshal.ErrorMessage(error);

        public static IntPtr AllocHGlobal(int cb) => AllocHGlobal((IntPtr)cb);
        public static IntPtr AllocHGlobal(IntPtr cb) => WindowsMarshal.Check(WindowsMarshal.LocalAlloc(0 /* LMEM_FIXED */, (nuint)(nint)cb));
        public static IntPtr ReAllocHGlobal(IntPtr pv, IntPtr cb) =>
            WindowsMarshal.Check(WindowsMarshal.LocalReAlloc((void*)pv, (nuint)(nint)cb, 2 /* LMEM_MOVEABLE */));
        public static void FreeHGlobal(IntPtr hglobal) { if (hglobal != IntPtr.Zero) WindowsMarshal.LocalFree((void*)hglobal); }
        public static IntPtr AllocCoTaskMem(int cb) => WindowsMarshal.Check(WindowsMarshal.CoTaskMemAlloc((nuint)cb));
        public static IntPtr ReAllocCoTaskMem(IntPtr pv, int cb) => WindowsMarshal.Check(WindowsMarshal.CoTaskMemRealloc((void*)pv, (nuint)cb));
        public static void FreeCoTaskMem(IntPtr ptr) => WindowsMarshal.CoTaskMemFree((void*)ptr);

        public static IntPtr StringToHGlobalAnsi(string s) => WindowsMarshal.ToAnsi(s, coTaskMem: false);
        public static IntPtr StringToCoTaskMemAnsi(string s) => WindowsMarshal.ToAnsi(s, coTaskMem: true);
        public static IntPtr StringToHGlobalAuto(string s) => StringToHGlobalUni(s);
        public static IntPtr StringToCoTaskMemAuto(string s) => StringToCoTaskMemUni(s);
        public static IntPtr StringToHGlobalUni(string s) => WindowsMarshal.ToUtf16(s, coTaskMem: false);
        public static IntPtr StringToCoTaskMemUni(string s) => WindowsMarshal.ToUtf16(s, coTaskMem: true);
        public static IntPtr StringToCoTaskMemUTF8(string s) => WindowsMarshal.ToUtf8(s);

        public static string PtrToStringUTF8(IntPtr ptr) => Utf8.FromNative((byte*)ptr);
        public static string PtrToStringUTF8(IntPtr ptr, int byteLen)
        {
            if (ptr == IntPtr.Zero) throw new ArgumentNullException("ptr");
            return Utf8.Decode((byte*)ptr, byteLen, "byteLen");
        }
        public static string PtrToStringAnsi(IntPtr ptr) => ptr == IntPtr.Zero ? null : WindowsMarshal.FromAnsi((byte*)ptr, -1);
        public static string PtrToStringAnsi(IntPtr ptr, int len)
        {
            if (ptr == IntPtr.Zero) throw new ArgumentNullException("ptr");
            ArgumentOutOfRangeException.ThrowIfNegative(len, "len");
            return WindowsMarshal.FromAnsi((byte*)ptr, len);
        }
        public static string PtrToStringAuto(IntPtr ptr) => PtrToStringUni(ptr);
#else
        // Interop.Sys.StrError: libSystem.Native's StrErrorR into a 1 KiB buffer (thread-safe strerror_r, and the PAL's texts for the
        // name-lookup and socket errors that have no errno: "Name or service not known", "Unknown socket error").
        public static string GetPInvokeErrorMessage(int error)
        {
            byte* buffer = stackalloc byte[1024];
            byte* message = CsharpcCoreLib.SystemNative.StrErrorR(error, buffer, 1024);
            return Utf8.FromNative(message == null ? buffer : message);
        }

        public static IntPtr AllocHGlobal(int cb) => (IntPtr)Libc.Alloc((nuint)cb);
        public static IntPtr AllocHGlobal(IntPtr cb) => (IntPtr)Libc.Alloc((nuint)(nint)cb);
        public static IntPtr ReAllocHGlobal(IntPtr pv, IntPtr cb)
        {
            if (cb < 0) throw NativeMemoryImpl.OutOfMemory();
            return (IntPtr)NativeMemoryImpl.Realloc((void*)pv, (nuint)(nint)cb);
        }
        public static void FreeHGlobal(IntPtr hglobal) => Libc.free((void*)hglobal);
        // Rejects negative sizes with OutOfMemoryException (safer than .NET 11 Linux, which casts -1 to (uint)-1 and allocates 4 GiB).
        public static IntPtr AllocCoTaskMem(int cb) => (IntPtr)Libc.Alloc((nuint)cb);
        public static IntPtr ReAllocCoTaskMem(IntPtr pv, int cb)
        {
            if (cb < 0) throw NativeMemoryImpl.OutOfMemory();
            return (IntPtr)NativeMemoryImpl.Realloc((void*)pv, (nuint)cb);
        }
        public static void FreeCoTaskMem(IntPtr ptr) => Libc.free((void*)ptr);

        public static IntPtr StringToHGlobalAnsi(string s) => (IntPtr)Utf8.ToNative(s);
        public static IntPtr StringToHGlobalAuto(string s) => (IntPtr)Utf8.ToNative(s);
        public static IntPtr StringToCoTaskMemAuto(string s) => (IntPtr)Utf8.ToNative(s);
        public static IntPtr StringToCoTaskMemUTF8(string s) => (IntPtr)Utf8.ToNative(s);
        public static IntPtr StringToCoTaskMemAnsi(string s) => (IntPtr)Utf8.ToNative(s);
        public static IntPtr StringToHGlobalUni(string s) => (IntPtr)Utf16.ToNative(s);
        public static IntPtr StringToCoTaskMemUni(string s) => (IntPtr)Utf16.ToNative(s);

        public static string PtrToStringUTF8(IntPtr ptr) => Utf8.FromNative((byte*)ptr);
        public static string PtrToStringUTF8(IntPtr ptr, int byteLen)
        {
            if (ptr == IntPtr.Zero) throw new ArgumentNullException("ptr");
            return Utf8.Decode((byte*)ptr, byteLen, "byteLen");
        }
        public static string PtrToStringAnsi(IntPtr ptr) => Utf8.FromNative((byte*)ptr);
        public static string PtrToStringAnsi(IntPtr ptr, int len)
        {
            if (ptr == IntPtr.Zero) throw new ArgumentNullException("ptr");
            return Utf8.Decode((byte*)ptr, len, "len");
        }
        public static string PtrToStringAuto(IntPtr ptr) => Utf8.FromNative((byte*)ptr);
#endif
        // BSTR: a 4-byte byte-length prefix, the UTF-16 text and a terminating NUL, the pointer at the text.
        // Windows allocates it with oleaut32 (native code frees it with SysFreeString); elsewhere .NET's PAL
        // does the same with malloc, so the layout is built here.
        public static IntPtr StringToBSTR(string s)
        {
            if (s == null) return IntPtr.Zero;
#if CSHARPC_TARGET_WINDOWS
            fixed (char* text = s) return (IntPtr)SysAllocStringLen(text, (uint)s.Length);
#else
            nuint byteLen = checked((nuint)s.Length * 2);
            byte* block = (byte*)Libc.Alloc(checked(4 + byteLen + 2));
            *(int*)block = checked(s.Length * 2);
            char* chars = (char*)(block + 4);
            for (int i = 0; i < s.Length; i++) chars[i] = s[i];
            chars[s.Length] = '\0';
            return (IntPtr)chars;
#endif
        }

        public static string PtrToStringBSTR(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) throw new ArgumentNullException("ptr");
            uint byteLen = *(uint*)((byte*)ptr - 4);
            uint charLen = byteLen >> 1;
            if (byteLen > (uint)int.MaxValue || charLen > (uint)int.MaxValue)
                throw NativeMemoryImpl.OutOfMemory();
            return new string((char*)ptr, 0, (int)charLen);
        }

        public static void FreeBSTR(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return;
#if CSHARPC_TARGET_WINDOWS
            SysFreeString((void*)ptr);
#else
            Libc.free((byte*)ptr - 4);
#endif
        }

#if CSHARPC_TARGET_WINDOWS
        [DllImport("oleaut32")] internal static extern void* SysAllocStringLen(char* text, uint length);
        [DllImport("oleaut32")] private static extern void SysFreeString(void* bstr);
#endif

        // The ZeroFree forms wipe the NUL-terminated text (secrets) before releasing it with the matching allocator.
        public static void ZeroFreeCoTaskMemUTF8(IntPtr s) { if (s != IntPtr.Zero) { Wipe((byte*)s, (nuint)Libc.strlen((byte*)s)); FreeCoTaskMem(s); } }
        public static void ZeroFreeCoTaskMemAnsi(IntPtr s) { if (s != IntPtr.Zero) { Wipe((byte*)s, (nuint)Libc.strlen((byte*)s)); FreeCoTaskMem(s); } }
        public static void ZeroFreeCoTaskMemUnicode(IntPtr s) { if (s != IntPtr.Zero) { Wipe((byte*)s, WideLength((char*)s) * 2); FreeCoTaskMem(s); } }
        public static void ZeroFreeGlobalAllocAnsi(IntPtr s) { if (s != IntPtr.Zero) { Wipe((byte*)s, (nuint)Libc.strlen((byte*)s)); FreeHGlobal(s); } }
        public static void ZeroFreeGlobalAllocUnicode(IntPtr s) { if (s != IntPtr.Zero) { Wipe((byte*)s, WideLength((char*)s) * 2); FreeHGlobal(s); } }
        public static void ZeroFreeBSTR(IntPtr s)
        {
            if (s == IntPtr.Zero) return;
            int bytes = *(int*)((byte*)s - 4);
            if (bytes > 0) Wipe((byte*)s, (nuint)bytes);
            FreeBSTR(s);
        }
        private static nuint WideLength(char* p) { nuint n = 0; while (p[n] != '\0') n++; return n; }
        private static void Wipe(byte* p, nuint length) { for (nuint i = 0; i < length; i++) System.Threading.Volatile.Write(ref p[i], (byte)0); }

        public static string PtrToStringUni(IntPtr ptr) => Utf16.FromNative((char*)ptr);
        public static string PtrToStringUni(IntPtr ptr, int len)
        {
            if (ptr == IntPtr.Zero) throw new ArgumentNullException("ptr");
            ArgumentOutOfRangeException.ThrowIfNegative(len, "len");
            return new string((char*)ptr, 0, len);
        }

        public static byte ReadByte(IntPtr ptr) => *(byte*)ptr;
        public static byte ReadByte(IntPtr ptr, int ofs) => *((byte*)ptr + ofs);
        public static short ReadInt16(IntPtr ptr) => *(short*)ptr;
        public static short ReadInt16(IntPtr ptr, int ofs) => *(short*)((byte*)ptr + ofs);
        public static int ReadInt32(IntPtr ptr) => *(int*)ptr;
        public static int ReadInt32(IntPtr ptr, int ofs) => *(int*)((byte*)ptr + ofs);
        public static long ReadInt64(IntPtr ptr) => *(long*)ptr;
        public static long ReadInt64(IntPtr ptr, int ofs) => *(long*)((byte*)ptr + ofs);
        public static IntPtr ReadIntPtr(IntPtr ptr) => *(IntPtr*)ptr;
        public static IntPtr ReadIntPtr(IntPtr ptr, int ofs) => *(IntPtr*)((byte*)ptr + ofs);
        public static void WriteByte(IntPtr ptr, byte val) => *(byte*)ptr = val;
        public static void WriteByte(IntPtr ptr, int ofs, byte val) => *((byte*)ptr + ofs) = val;
        public static void WriteInt16(IntPtr ptr, short val) => *(short*)ptr = val;
        public static void WriteInt16(IntPtr ptr, int ofs, short val) => *(short*)((byte*)ptr + ofs) = val;
        public static void WriteInt32(IntPtr ptr, int val) => *(int*)ptr = val;
        public static void WriteInt32(IntPtr ptr, int ofs, int val) => *(int*)((byte*)ptr + ofs) = val;
        public static void WriteInt64(IntPtr ptr, long val) => *(long*)ptr = val;
        public static void WriteInt64(IntPtr ptr, int ofs, long val) => *(long*)((byte*)ptr + ofs) = val;
        public static void WriteIntPtr(IntPtr ptr, IntPtr val) => *(IntPtr*)ptr = val;
        public static void WriteIntPtr(IntPtr ptr, int ofs, IntPtr val) => *(IntPtr*)((byte*)ptr + ofs) = val;

        /// <summary>The address of an array element, not bounds-checked as in .NET (the collector never moves arrays).</summary>
        public static IntPtr UnsafeAddrOfPinnedArrayElement<T>(T[] arr, int index)
        {
            ArgumentNullException.ThrowIfNull(arr);
            return (IntPtr)((byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(arr))
                + (nuint)(uint)index * (nuint)CoreIntrinsics.SizeOf<T>());
        }

        // Marshal.Copy between arrays of primitives and native memory: the array range is checked like the span
        // constructor does (ArgumentOutOfRangeException), a null array or pointer is an ArgumentNullException (the span constructors report the rest).
        private static void CopyToNative<T>(T[] source, int startIndex, IntPtr destination, int length) where T : unmanaged
        {
            ArgumentNullException.ThrowIfNull(source);
            if (destination == IntPtr.Zero) throw new ArgumentNullException("destination");
            new ReadOnlySpan<T>(source, startIndex, length).CopyTo(new Span<T>((void*)destination, length));
        }

        private static void CopyFromNative<T>(IntPtr source, T[] destination, int startIndex, int length) where T : unmanaged
        {
            if (source == IntPtr.Zero) throw new ArgumentNullException("source");
            ArgumentNullException.ThrowIfNull(destination);
            new ReadOnlySpan<T>((void*)source, length).CopyTo(new Span<T>(destination, startIndex, length));
        }

        public static void Copy(byte[] source, int startIndex, IntPtr destination, int length) => CopyToNative(source, startIndex, destination, length);
        public static void Copy(IntPtr source, byte[] destination, int startIndex, int length) => CopyFromNative(source, destination, startIndex, length);
        public static void Copy(short[] source, int startIndex, IntPtr destination, int length) => CopyToNative(source, startIndex, destination, length);
        public static void Copy(IntPtr source, short[] destination, int startIndex, int length) => CopyFromNative(source, destination, startIndex, length);
        public static void Copy(int[] source, int startIndex, IntPtr destination, int length) => CopyToNative(source, startIndex, destination, length);
        public static void Copy(IntPtr source, int[] destination, int startIndex, int length) => CopyFromNative(source, destination, startIndex, length);
        public static void Copy(long[] source, int startIndex, IntPtr destination, int length) => CopyToNative(source, startIndex, destination, length);
        public static void Copy(IntPtr source, long[] destination, int startIndex, int length) => CopyFromNative(source, destination, startIndex, length);
        public static void Copy(float[] source, int startIndex, IntPtr destination, int length) => CopyToNative(source, startIndex, destination, length);
        public static void Copy(IntPtr source, float[] destination, int startIndex, int length) => CopyFromNative(source, destination, startIndex, length);
        public static void Copy(double[] source, int startIndex, IntPtr destination, int length) => CopyToNative(source, startIndex, destination, length);
        public static void Copy(IntPtr source, double[] destination, int startIndex, int length) => CopyFromNative(source, destination, startIndex, length);
        public static void Copy(char[] source, int startIndex, IntPtr destination, int length) => CopyToNative(source, startIndex, destination, length);
        public static void Copy(IntPtr source, char[] destination, int startIndex, int length) => CopyFromNative(source, destination, startIndex, length);
        public static void Copy(IntPtr[] source, int startIndex, IntPtr destination, int length) => CopyToNative(source, startIndex, destination, length);
        public static void Copy(IntPtr source, IntPtr[] destination, int startIndex, int length) => CopyFromNative(source, destination, startIndex, length);
    }

    /// <summary>UTF-16 native strings (NUL-terminated copies: csharpc strings carry no terminator).</summary>
    internal static unsafe class Utf16
    {
        public static char* ToNative(string s)
        {
            if (s == null) return null;
            char* p = (char*)Libc.Alloc(checked(((nuint)s.Length + 1) * 2));
            for (int i = 0; i < s.Length; i++) p[i] = s[i];
            p[s.Length] = '\0';
            return p;
        }

        public static string FromNative(char* p)
        {
            if (p == null) return null;
            int n = 0;
            while (p[n] != '\0') n++;
            return new string(p, 0, n);
        }
    }

    [Shadows("System.Runtime.InteropServices.Marshalling.Utf8StringMarshaller")]
    internal static unsafe class Utf8StringMarshallerImpl
    {
        public static byte* ConvertToUnmanaged(string managed) => Utf8.ToNative(managed);
        public static string ConvertToManaged(byte* unmanaged) => Utf8.FromNative(unmanaged);
        public static void Free(byte* unmanaged) => Libc.free(unmanaged);

        [Shadows("System.Runtime.InteropServices.Marshalling.Utf8StringMarshaller+ManagedToUnmanagedIn")]
        internal unsafe ref struct Utf8ManagedToUnmanagedIn
        {
            private byte* _native;
            private bool _allocated;

            public static int BufferSize => 0x100;

            public void FromManaged(string managed, Span<byte> buffer)
            {
                _allocated = false;
                if (managed == null) { _native = null; return; }
                int needed = checked(Utf8.GetByteCount(managed) + 1);
                if (needed <= buffer.Length)
                {
                    fixed (byte* b = buffer)
                    {
                        int n = Utf8.Encode(managed, b);
                        b[n] = 0;
                        _native = b; // stackalloc'd by the caller: stays valid for the call
                    }
                }
                else
                {
                    _native = Utf8.ToNative(managed);
                    _allocated = true;
                }
            }

            public byte* ToUnmanaged() => _native;

            public void Free()
            {
                if (_allocated) Libc.free(_native);
            }
        }
    }

    [Shadows("System.Runtime.InteropServices.Marshalling.AnsiStringMarshaller")]
    internal static unsafe class AnsiStringMarshallerImpl
    {
#if CSHARPC_TARGET_WINDOWS
        public static byte* ConvertToUnmanaged(string managed) => (byte*)WindowsMarshal.ToAnsi(managed, coTaskMem: true);
        public static string ConvertToManaged(byte* unmanaged) => unmanaged == null ? null : WindowsMarshal.FromAnsi(unmanaged, -1);
        public static void Free(byte* unmanaged) { if (unmanaged != null) WindowsMarshal.CoTaskMemFree(unmanaged); }

        [Shadows("System.Runtime.InteropServices.Marshalling.AnsiStringMarshaller+ManagedToUnmanagedIn")]
        internal unsafe ref struct AnsiManagedToUnmanagedIn
        {
            private byte* _native;
            private bool _allocated;

            public static int BufferSize => Utf8StringMarshallerImpl.Utf8ManagedToUnmanagedIn.BufferSize;

            public void FromManaged(string managed, Span<byte> buffer)
            {
                _allocated = false;
                if (managed == null) { _native = null; return; }
                fixed (byte* b = buffer)
                {
                    if (WindowsMarshal.TryToAnsiIntoBuffer(managed, b, buffer.Length))
                    {
                        _native = b;
                        return;
                    }
                }
                _native = (byte*)WindowsMarshal.ToAnsi(managed, coTaskMem: true);
                _allocated = true;
            }

            public byte* ToUnmanaged() => _native;

            public void Free()
            {
                if (_allocated && _native != null) WindowsMarshal.CoTaskMemFree(_native);
            }
        }
#else
        public static byte* ConvertToUnmanaged(string managed) => Utf8.ToNative(managed);
        public static string ConvertToManaged(byte* unmanaged) => Utf8.FromNative(unmanaged);
        public static void Free(byte* unmanaged) => Libc.free(unmanaged);

        /// <summary>
        /// What LibraryImport's generated code uses for a string passed as ANSI (the CNG and crypt32 interop passes OID strings so).
        /// The text goes out as UTF-8, the same bytes as the system code page for the ASCII these APIs take.
        /// </summary>
        [Shadows("System.Runtime.InteropServices.Marshalling.AnsiStringMarshaller+ManagedToUnmanagedIn")]
        internal unsafe ref struct AnsiManagedToUnmanagedIn
        {
            private Utf8StringMarshallerImpl.Utf8ManagedToUnmanagedIn _inner;

            public static int BufferSize => Utf8StringMarshallerImpl.Utf8ManagedToUnmanagedIn.BufferSize;

            public void FromManaged(string managed, Span<byte> buffer) => _inner.FromManaged(managed, buffer);

            public byte* ToUnmanaged() => _inner.ToUnmanaged();

            public void Free() => _inner.Free();
        }
#endif
    }

    [Shadows("System.Runtime.InteropServices.Marshalling.Utf16StringMarshaller")]
    internal static unsafe class Utf16StringMarshallerImpl
    {
        public static ushort* ConvertToUnmanaged(string managed) => (ushort*)Utf16.ToNative(managed);
        public static string ConvertToManaged(ushort* unmanaged) => Utf16.FromNative((char*)unmanaged);
        public static void Free(ushort* unmanaged) => Libc.free(unmanaged);

        /// <summary>
        /// .NET pins the string itself (its buffer is NUL-terminated). csharpc strings aren't, so the
        /// pinned reference points into a terminated GC copy, kept alive by the reference.
        /// </summary>
        public static ref readonly char GetPinnableReference(string str)
        {
            if (str == null) return ref *(char*)null;
            char[] copy = new char[str.Length + 1];
            for (int i = 0; i < str.Length; i++) copy[i] = str[i];
            return ref copy[0];
        }
    }

    [Shadows("System.Runtime.InteropServices.NativeLibrary")]
    internal static unsafe class NativeLibraryImpl
    {
        public static IntPtr Load(string libraryPath)
        {
            if (libraryPath == null) throw new ArgumentNullException("libraryPath");
            if (libraryPath.Length <= 80)
            {
                byte* buf = stackalloc byte[256];
                bool ascii = true;
                for (int i = 0; i < libraryPath.Length; i++)
                {
                    char c = libraryPath[i];
                    if (c >= 0x80) { ascii = false; break; }
                    buf[i] = (byte)c;
                }
                if (ascii) { buf[libraryPath.Length] = 0; return (IntPtr)Libc.csrt_pinvoke_load_library(buf, 1); }
            }
            byte* name = Utf8.ToNative(libraryPath);
            try { return (IntPtr)Libc.csrt_pinvoke_load_library(name, 1); }
            finally { Libc.free(name); }
        }

        // NativeLibrary.Load(name, assembly, searchPath) (#99): the DllImport search (the program's directory, then the system's), as
        // csharpc's [DllImport]s get, unless searchPath leaves out AssemblyDirectory; every assembly is compiled in, so the assembly
        // only has to be there. DllNotFoundException if absent.
        public static IntPtr Load(string libraryName, System.Reflection.Assembly assembly, System.Runtime.InteropServices.DllImportSearchPath? searchPath)
        {
            if (libraryName == null) throw new ArgumentNullException("libraryName");
            if (assembly == null) throw new ArgumentNullException("assembly");
            bool appFirst = searchPath is not { } paths || (paths & System.Runtime.InteropServices.DllImportSearchPath.AssemblyDirectory) != 0;
            if (libraryName.Length <= 80)
            {
                byte* buf = stackalloc byte[256];
                bool ascii = true;
                for (int i = 0; i < libraryName.Length; i++)
                {
                    char c = libraryName[i];
                    if (c >= 0x80) { ascii = false; break; }
                    buf[i] = (byte)c;
                }
                if (ascii) { buf[libraryName.Length] = 0; return (IntPtr)Libc.csrt_pinvoke_load_library_from(buf, 1, appFirst ? (byte)1 : (byte)0); }
            }
            byte* name = Utf8.ToNative(libraryName);
            try { return (IntPtr)Libc.csrt_pinvoke_load_library_from(name, 1, appFirst ? (byte)1 : (byte)0); }
            finally { Libc.free(name); }
        }

        public static bool TryLoad(string libraryPath, out IntPtr handle)
        {
            if (libraryPath == null) throw new ArgumentNullException("libraryPath");
            byte* name = Utf8.ToNative(libraryPath);
            try { handle = (IntPtr)Libc.csrt_pinvoke_load_library(name, 0); }
            finally { Libc.free(name); }
            return handle != IntPtr.Zero;
        }

        public static bool TryLoad(string libraryName, System.Reflection.Assembly assembly, System.Runtime.InteropServices.DllImportSearchPath? searchPath, out IntPtr handle)
        {
            if (libraryName == null) throw new ArgumentNullException("libraryName");
            if (assembly == null) throw new ArgumentNullException("assembly");
            byte* name = Utf8.ToNative(libraryName);
            try
            {
                bool appFirst = searchPath is not { } paths || (paths & System.Runtime.InteropServices.DllImportSearchPath.AssemblyDirectory) != 0;
                handle = (IntPtr)Libc.csrt_pinvoke_load_library_from(name, 0, appFirst ? (byte)1 : (byte)0);
            }
            finally { Libc.free(name); }
            return handle != IntPtr.Zero;
        }

        public static IntPtr GetExport(IntPtr handle, string name)
        {
            if (handle == IntPtr.Zero) throw new ArgumentNullException("handle");
            if (name == null) throw new ArgumentNullException("name");
            byte* entry = Utf8.ToNative(name);
            try { return (IntPtr)Libc.csrt_native_library_get_export((void*)handle, entry, 1); }
            finally { Libc.free(entry); }
        }

        public static bool TryGetExport(IntPtr handle, string name, out IntPtr address)
        {
            if (handle == IntPtr.Zero) throw new ArgumentNullException("handle");
            if (name == null) throw new ArgumentNullException("name");
            byte* entry = Utf8.ToNative(name);
            try { address = (IntPtr)Libc.csrt_native_library_get_export((void*)handle, entry, 0); }
            finally { Libc.free(entry); }
            return address != IntPtr.Zero;
        }

        // Handles are shared with the P/Invoke library cache (src/runtime/pinvoke.c), so Free is intentionally a no-op to avoid unloading active P/Invoke targets.
        public static void Free(IntPtr handle) { }

        public static IntPtr GetMainProgramHandle() => Posix.GetMainProgramHandle();

        // ---- NativeLibrary.SetDllImportResolver (ModuleCodeGen.PInvoke.cs: csharpc.pinvoke.resolve) ----
        private static readonly object s_resolverLock = new object();
        private static (string Assembly, DllImportResolver Resolver)[] s_resolvers = [];

        /// <summary>The resolver P/Invokes declared in <paramref name="assembly"/> ask first; one per assembly, as in .NET.</summary>
        public static void SetDllImportResolver(System.Reflection.Assembly assembly, DllImportResolver resolver)
        {
            ArgumentNullException.ThrowIfNull(assembly);
            ArgumentNullException.ThrowIfNull(resolver);
            string name = AssemblyImpl.NameOf(assembly);
            lock (s_resolverLock)
            {
                var current = s_resolvers;
                for (int i = 0; i < current.Length; i++)
                    if (current[i].Assembly == name) throw new InvalidOperationException("A resolver is already set for the assembly.");
                var updated = new (string Assembly, DllImportResolver Resolver)[current.Length + 1];
                Array.Copy(current, updated, current.Length);
                updated[^1] = (name, resolver);
                System.Threading.Volatile.Write(ref s_resolvers, updated);
            }
        }

        /// <summary>
        /// A lazily bound P/Invoke's target: the declaring assembly's resolver gets the library name first; a
        /// handle it returns is searched for the entry point, otherwise the default probing runs
        /// (csrt_pinvoke_resolve). A resolver's exception propagates to the P/Invoke's caller.
        /// </summary>
        internal static void* ResolveImport(byte* library, byte* entry, byte* assembly)
        {
            if (assembly != null)
            {
                string assemblyName = Utf8.FromNative(assembly);
                DllImportResolver resolver = null;
                var resolvers = System.Threading.Volatile.Read(ref s_resolvers);
                for (int i = 0; i < resolvers.Length; i++)
                    if (resolvers[i].Assembly == assemblyName) resolver = resolvers[i].Resolver;
                if (resolver != null)
                {
                    string libraryName = Utf8.FromNative(library);
                    IntPtr handle = resolver(libraryName, AssemblyImpl.ForName(assemblyName), null);
                    if (handle != IntPtr.Zero)
                    {
                        void* symbol = Libc.csrt_native_library_get_export((void*)handle, entry, 0);
                        if (symbol == null)
                            throw new EntryPointNotFoundException("Unable to find an entry point named '" + Utf8.FromNative(entry) + "' in "
#if CSHARPC_TARGET_WINDOWS
                                + "DLL '"
#else
                                + "shared library '"
#endif
                                + libraryName + "'.");
                        return symbol;
                    }
                }
            }
            return Libc.csrt_pinvoke_resolve(library, entry);
        }
    }

#pragma warning disable CS8500 // blittable element types only (what the generator uses these for)
    [Shadows("System.Runtime.InteropServices.Marshalling.SpanMarshaller`2")]
    internal static unsafe class SpanMarshallerImpl<T, TUnmanaged> where TUnmanaged : unmanaged
    {
        [Shadows("System.Runtime.InteropServices.Marshalling.SpanMarshaller`2+ManagedToUnmanagedIn")]
        internal ref struct ManagedToUnmanagedIn
        {
            public static ref T GetPinnableReference(Span<T> managed)
            {
                if (managed.Length == 0) return ref *(T*)null;
                return ref managed[0];
            }
        }
    }

    [Shadows("System.Runtime.InteropServices.Marshalling.ReadOnlySpanMarshaller`2")]
    internal static unsafe class ReadOnlySpanMarshallerImpl<T, TUnmanaged> where TUnmanaged : unmanaged
    {
        [Shadows("System.Runtime.InteropServices.Marshalling.ReadOnlySpanMarshaller`2+ManagedToUnmanagedIn")]
        internal ref struct ManagedToUnmanagedIn
        {
            public static ref readonly T GetPinnableReference(ReadOnlySpan<T> managed)
            {
                if (managed.Length == 0) return ref *(T*)null;
                return ref managed[0];
            }
        }
    }

    [Shadows("System.Runtime.InteropServices.Marshalling.ArrayMarshaller`2")]
    internal static unsafe class ArrayMarshallerImpl<T, TUnmanaged> where TUnmanaged : unmanaged
    {
        public static TUnmanaged* AllocateContainerForUnmanagedElements(T[] managed, out int numElements)
        {
            if (managed == null) { numElements = 0; return null; }
            numElements = managed.Length;
            return (TUnmanaged*)Libc.Alloc(checked((nuint)numElements * (nuint)sizeof(TUnmanaged)));
        }

        public static ReadOnlySpan<T> GetManagedValuesSource(T[] managed) => managed;
        public static Span<TUnmanaged> GetUnmanagedValuesDestination(TUnmanaged* unmanaged, int numElements) => new Span<TUnmanaged>(unmanaged, numElements);
        public static T[] AllocateContainerForManagedElements(TUnmanaged* unmanaged, int numElements) => unmanaged == null ? null : new T[numElements];
        public static Span<T> GetManagedValuesDestination(T[] managed) => managed;
        public static ReadOnlySpan<TUnmanaged> GetUnmanagedValuesSource(TUnmanaged* unmanagedValue, int numElements) => new ReadOnlySpan<TUnmanaged>(unmanagedValue, numElements);
        public static void Free(TUnmanaged* unmanaged) => Libc.free(unmanaged);

        [Shadows("System.Runtime.InteropServices.Marshalling.ArrayMarshaller`2+ManagedToUnmanagedIn")]
        internal ref struct ManagedToUnmanagedIn
        {
            // The stack buffer the generated stub offers (a 512-byte budget), as in .NET.
            public static int BufferSize => 0x200 / sizeof(TUnmanaged);

            private T[] _managedArray;
            private TUnmanaged* _allocatedMemory;
            private Span<TUnmanaged> _span;

            public void FromManaged(T[] array, Span<TUnmanaged> buffer)
            {
                _managedArray = array;
                if (array == null) return;
                // Always at least one byte when the array is empty.
                int spaceToAllocate = Math.Max(checked(array.Length * sizeof(TUnmanaged)), 1);
                if (spaceToAllocate <= buffer.Length * sizeof(TUnmanaged))
                {
                    _span = buffer.Slice(0, array.Length);
                }
                else
                {
                    _allocatedMemory = (TUnmanaged*)Libc.Alloc((nuint)spaceToAllocate);
                    _span = new Span<TUnmanaged>(_allocatedMemory, array.Length);
                }
            }

            public ReadOnlySpan<T> GetManagedValuesSource() => _managedArray;
            public Span<TUnmanaged> GetUnmanagedValuesDestination() => _span;

            public ref TUnmanaged GetPinnableReference()
            {
                if (_span.Length == 0) return ref *(TUnmanaged*)null;
                return ref _span[0];
            }

            public TUnmanaged* ToUnmanaged() => (TUnmanaged*)CoreIntrinsics.SpanAddress<TUnmanaged>(_span);
            public void Free() => Libc.free(_allocatedMemory);

            public static ref T GetPinnableReference(T[] array)
            {
                if (array == null || array.Length == 0) return ref *(T*)null;
                return ref array[0];
            }
        }
    }

    [Shadows("System.Runtime.InteropServices.Marshalling.PointerArrayMarshaller`2")]
    internal static unsafe class PointerArrayMarshallerImpl<T, TUnmanagedElement>
        where T : unmanaged
        where TUnmanagedElement : unmanaged
    {
        public static TUnmanagedElement* AllocateContainerForUnmanagedElements(T*[] managed, out int numElements)
        {
            if (managed == null) { numElements = 0; return null; }
            numElements = managed.Length;
            int spaceToAllocate = Math.Max(checked(numElements * sizeof(TUnmanagedElement)), 1);
            return (TUnmanagedElement*)Libc.Alloc((nuint)spaceToAllocate);
        }

        public static ReadOnlySpan<IntPtr> GetManagedValuesSource(T*[] managed) =>
            managed == null
                ? default
                : MemoryMarshal.CreateReadOnlySpan(ref System.Runtime.CompilerServices.Unsafe.As<byte, IntPtr>(ref MemoryMarshal.GetArrayDataReference((Array)managed)), managed.Length);

        public static Span<TUnmanagedElement> GetUnmanagedValuesDestination(TUnmanagedElement* unmanaged, int numElements) =>
            unmanaged == null ? default : new Span<TUnmanagedElement>(unmanaged, numElements);

        public static T*[] AllocateContainerForManagedElements(TUnmanagedElement* unmanaged, int numElements) =>
            unmanaged == null ? null : new T*[numElements];

        public static Span<IntPtr> GetManagedValuesDestination(T*[] managed) =>
            managed == null
                ? default
                : MemoryMarshal.CreateSpan(ref System.Runtime.CompilerServices.Unsafe.As<byte, IntPtr>(ref MemoryMarshal.GetArrayDataReference((Array)managed)), managed.Length);

        public static ReadOnlySpan<TUnmanagedElement> GetUnmanagedValuesSource(TUnmanagedElement* unmanagedValue, int numElements) =>
            unmanagedValue == null ? default : new ReadOnlySpan<TUnmanagedElement>(unmanagedValue, numElements);

        public static void Free(TUnmanagedElement* unmanaged) => Libc.free(unmanaged);

        [Shadows("System.Runtime.InteropServices.Marshalling.PointerArrayMarshaller`2+ManagedToUnmanagedIn")]
        internal ref struct ManagedToUnmanagedIn
        {
            public static int BufferSize => 0x200 / sizeof(TUnmanagedElement);

            private T*[] _managedArray;
            private TUnmanagedElement* _allocatedMemory;
            private Span<TUnmanagedElement> _span;

            public void FromManaged(T*[] array, Span<TUnmanagedElement> buffer)
            {
                _managedArray = array;
                if (array == null) return;
                int spaceToAllocate = Math.Max(checked(array.Length * sizeof(TUnmanagedElement)), 1);
                if (spaceToAllocate <= buffer.Length * sizeof(TUnmanagedElement))
                {
                    _span = buffer.Slice(0, array.Length);
                }
                else
                {
                    _allocatedMemory = (TUnmanagedElement*)Libc.Alloc((nuint)spaceToAllocate);
                    _span = new Span<TUnmanagedElement>(_allocatedMemory, array.Length);
                }
            }

            public ReadOnlySpan<IntPtr> GetManagedValuesSource() =>
                _managedArray == null
                    ? default
                    : MemoryMarshal.CreateReadOnlySpan(ref System.Runtime.CompilerServices.Unsafe.As<byte, IntPtr>(ref MemoryMarshal.GetArrayDataReference((Array)_managedArray)), _managedArray.Length);

            public Span<TUnmanagedElement> GetUnmanagedValuesDestination() => _span;

            public ref TUnmanagedElement GetPinnableReference()
            {
                if (_span.Length == 0) return ref *(TUnmanagedElement*)null;
                return ref _span[0];
            }

            public TUnmanagedElement* ToUnmanaged() => (TUnmanagedElement*)CoreIntrinsics.SpanAddress<TUnmanagedElement>(_span);
            public void Free() => Libc.free(_allocatedMemory);

            public static ref byte GetPinnableReference(T*[] array)
            {
                if (array == null) return ref *(byte*)null;
                return ref MemoryMarshal.GetArrayDataReference((Array)array);
            }
        }
    }
#pragma warning restore CS8500

#if CSHARPC_TARGET_WINDOWS
    /// <summary>Win32 allocators, code-page conversion and error text behind Marshal on Windows.</summary>
    internal static unsafe class WindowsMarshal
    {
        [DllImport("kernel32")] public static extern void* LocalAlloc(uint flags, nuint bytes);
        [DllImport("kernel32")] public static extern void* LocalReAlloc(void* mem, nuint bytes, uint flags);
        [DllImport("kernel32")] public static extern void* LocalFree(void* mem);
        [DllImport("ole32")] public static extern void* CoTaskMemAlloc(nuint bytes);
        [DllImport("ole32")] public static extern void CoTaskMemFree(void* mem);
        [DllImport("ole32")] public static extern void* CoTaskMemRealloc(void* mem, nuint bytes);
        [DllImport("kernel32", SetLastError = true)] private static extern int WideCharToMultiByte(uint codePage, uint flags, char* wide, int wideCount,
            byte* multi, int multiCount, byte* defaultChar, int* usedDefault);
        [DllImport("kernel32")] internal static extern int MultiByteToWideChar(uint codePage, uint flags, byte* multi, int multiCount,
            char* wide, int wideCount);

        private const uint CP_ACP = 0, WC_NO_BEST_FIT_CHARS = 0x400;

        public static IntPtr Check(void* p) => p != null ? (IntPtr)p : throw NativeMemoryImpl.OutOfMemory();

        private static byte* Alloc(nuint bytes, bool coTaskMem) => (byte*)Check(coTaskMem ? CoTaskMemAlloc(bytes) : LocalAlloc(0, bytes));

        /// <summary>Attempts to encode <paramref name="s"/> as CP_ACP into <paramref name="buffer"/> including the trailing NUL.</summary>
        public static bool TryToAnsiIntoBuffer(string s, byte* buffer, int bufferLength)
        {
            if (bufferLength <= 0) return false;
            if (s.Length == 0) { buffer[0] = 0; return true; }
            fixed (char* chars = s)
            {
                int n = WideCharToMultiByte(CP_ACP, WC_NO_BEST_FIT_CHARS, chars, s.Length, null, 0, null, null);
                if (n <= 0) throw new ArgumentException("Unable to convert string to ANSI.", "s");
                if (n >= bufferLength) return false;
                if (WideCharToMultiByte(CP_ACP, WC_NO_BEST_FIT_CHARS, chars, s.Length, buffer, n, null, null) <= 0)
                    throw new ArgumentException("Unable to convert string to ANSI.", "s");
                buffer[n] = 0;
                return true;
            }
        }

        /// <summary>Marshal.StringToHGlobalAnsi/StringToCoTaskMemAnsi: CP_ACP without best-fit mapping, as .NET.</summary>
        public static IntPtr ToAnsi(string s, bool coTaskMem)
        {
            if (s == null) return IntPtr.Zero;
            fixed (char* chars = s)
            {
                int n = s.Length == 0 ? 0 : WideCharToMultiByte(CP_ACP, WC_NO_BEST_FIT_CHARS, chars, s.Length, null, 0, null, null);
                if (s.Length != 0 && n <= 0) throw new ArgumentException("Unable to convert string to ANSI.", "s");
                byte* p = Alloc(checked((nuint)n + 1), coTaskMem);
                if (n != 0 && WideCharToMultiByte(CP_ACP, WC_NO_BEST_FIT_CHARS, chars, s.Length, p, n, null, null) <= 0)
                {
                    if (coTaskMem) CoTaskMemFree(p); else LocalFree(p);
                    throw new ArgumentException("Unable to convert string to ANSI.", "s");
                }
                p[n] = 0;
                return (IntPtr)p;
            }
        }

        public static IntPtr ToUtf16(string s, bool coTaskMem)
        {
            if (s == null) return IntPtr.Zero;
            char* p = (char*)Alloc(checked(((nuint)s.Length + 1) * 2), coTaskMem);
            for (int i = 0; i < s.Length; i++) p[i] = s[i];
            p[s.Length] = '\0';
            return (IntPtr)p;
        }

        public static IntPtr ToUtf8(string s)
        {
            if (s == null) return IntPtr.Zero;
            nuint n = (nuint)Utf8.GetByteCount(s);
            byte* p = Alloc(checked(n + 1), coTaskMem: true);
            int written = Utf8.Encode(s, p);
            p[written] = 0;
            return (IntPtr)p;
        }

        /// <summary>PtrToStringAnsi: CP_ACP; <paramref name="length"/> &lt; 0 means NUL-terminated.</summary>
        public static string FromAnsi(byte* p, int length)
        {
            if (p == null) return null;
            if (length < 0) { length = 0; while (p[length] != 0) length++; }
            if (length == 0) return "";
            int n = MultiByteToWideChar(CP_ACP, 0, p, length, null, 0);
            if (n <= 0) return "";
            char[] chars = new char[n];
            fixed (char* c = chars)
            {
                int written = MultiByteToWideChar(CP_ACP, 0, p, length, c, n);
                if (written <= 0) return "";
                return new string(chars, 0, written);
            }
        }

        /// <summary>.NET's Interop.Kernel32.GetMessage: FormatMessage text with trailing whitespace and
        /// control characters trimmed, or "Unknown error (0x...)".</summary>
        public static string ErrorMessage(int error)
        {
            const uint FROM_SYSTEM = 0x1000, IGNORE_INSERTS = 0x200, ARGUMENT_ARRAY = 0x2000;
            char* buffer = stackalloc char[256];
            int length = (int)Posix.FormatMessageW(FROM_SYSTEM | IGNORE_INSERTS | ARGUMENT_ARRAY, null, (uint)error, 0, buffer, 256, null);
            if (length <= 0) return "Unknown error (0x" + ((uint)error).ToString("x") + ")";
            while (length > 0 && buffer[length - 1] <= ' ') length--;
            return new string(buffer, 0, length);
        }
    }
#endif

    internal static unsafe class StringBuilderMarshalling
    {
        public static byte* ToNative(System.Text.StringBuilder sb, int encoding, byte isIn)
        {
            if (sb == null) return null;
            string text = isIn != 0 && sb.Length > 0 ? sb.ToString() : null;
            return CoreIntrinsics.csrt_pinvoke_sb_to_native(text, sb.Capacity, encoding, isIn != 0);
        }

        public static void FromNative(System.Text.StringBuilder sb, byte* buf, int encoding)
        {
            if (buf == null) return;
            try
            {
                if (sb != null)
                {
                    string s = CoreIntrinsics.csrt_pinvoke_string_from_native(buf, encoding, false);
                    sb.Clear();
                    if (s != null) sb.Append(s);
                }
            }
            finally
            {
                CoreIntrinsics.csrt_pinvoke_free(buf);
            }
        }

        public static void Free(byte* buf)
        {
            if (buf != null) CoreIntrinsics.csrt_pinvoke_free(buf);
        }
    }

    internal static unsafe class AsAnyMarshalling
    {
        // stateBuf is 5 nint words: [0:kind, 1:node, 2:nativeBuf, 3:origStrings, 4:managedAddr].
        public static void* ToNative(object o, int encoding, byte isIn, void* head, nint* stateBuf)
        {
            stateBuf[0] = 0; stateBuf[1] = 0; stateBuf[2] = 0; stateBuf[3] = 0; stateBuf[4] = 0;
            if (o == null) return null;
            if (o is string s)
            {
                byte* buf = CoreIntrinsics.csrt_pinvoke_string_to_native(s, encoding);
                stateBuf[0] = 2;
                stateBuf[2] = (nint)buf;
                return buf;
            }
            if (o is System.Text.StringBuilder sb)
            {
                byte* buf = StringBuilderMarshalling.ToNative(sb, encoding, isIn);
                stateBuf[0] = 3;
                stateBuf[2] = (nint)buf;
                return buf;
            }
            nint mt = *(nint*)CoreIntrinsics.ObjectToPointer(o);
            nint* node = MarshalImpl.FindMarshalNode(mt, head);
            if (node == null || node[1] < 0 || (node[2] & (MarshalImpl.MarshalFlagFixedBuffer | MarshalImpl.MarshalFlagAnsiChar | MarshalImpl.MarshalFlagGeneric)) != 0 || node[4] == 0)
                throw new ArgumentException("Type '" + o.GetType() + "' cannot be marshaled as an unmanaged structure; no meaningful size or offset can be computed.");
            void* nativeBuf = Libc.Alloc((nuint)node[1]);
            nint strCount = node[3];
            void** origStrings = null;
            try
            {
                if (strCount > 0) origStrings = (void**)Libc.Alloc(checked((nuint)strCount * (nuint)sizeof(nint)));
                void* managedAddr = MarshalImpl.ManagedAddressOf(o, node[2]);
                if (isIn != 0)
                {
                    var toNative = (delegate*<void*, void*, void**, byte, void>)node[4];
                    toNative(managedAddr, nativeBuf, origStrings, 1);
                }
                else
                {
                    Libc.memset(nativeBuf, 0, (nuint)node[1]);
                    if (origStrings != null) Libc.memset(origStrings, 0, (nuint)strCount * (nuint)sizeof(nint));
                }
                stateBuf[0] = 1;
                stateBuf[1] = (nint)node;
                stateBuf[2] = (nint)nativeBuf;
                stateBuf[3] = (nint)origStrings;
                stateBuf[4] = (nint)managedAddr;
                return nativeBuf;
            }
            catch
            {
                if (origStrings != null) Libc.free(origStrings);
                Libc.free(nativeBuf);
                throw;
            }
        }

        public static void FromNative(nint* stateBuf, object o, int encoding, byte isOut)
        {
            nint kind = stateBuf[0];
            if (kind == 0) return;
            void* nativeBuf = (void*)stateBuf[2];
            if (kind == 2)
            {
                CoreIntrinsics.csrt_pinvoke_free((byte*)nativeBuf);
                return;
            }
            if (kind == 3)
            {
                if (isOut != 0) StringBuilderMarshalling.FromNative((System.Text.StringBuilder)o, (byte*)nativeBuf, encoding);
                else StringBuilderMarshalling.Free((byte*)nativeBuf);
                return;
            }
            nint* node = (nint*)stateBuf[1];
            void** origStrings = (void**)stateBuf[3];
            void* managedAddr = (void*)stateBuf[4];
            try
            {
                if (isOut != 0)
                {
                    var fromNative = (delegate*<void*, void*, void**, byte, void>)node[5];
                    fromNative(nativeBuf, managedAddr, origStrings, 1);
                }
                else if (node[6] != 0)
                {
                    var destroy = (delegate*<void*, void**, void>)node[6];
                    destroy(nativeBuf, origStrings);
                }
            }
            finally
            {
                if (origStrings != null) Libc.free(origStrings);
                Libc.free(nativeBuf);
            }
        }
    }

    internal static unsafe class StringArrayMarshalling
    {
        public static byte** ToNative(string[] arr, int encoding, byte isIn, out byte** origPtrs)
        {
            origPtrs = null;
            if (arr == null) return null;
            int len = arr.Length;
            byte** native = (byte**)Libc.Alloc((nuint)(len == 0 ? 1 : len) * (nuint)sizeof(nint));
            byte** orig = null;
            int initialized = 0;
            try
            {
                orig = (byte**)Libc.Alloc((nuint)(len == 0 ? 1 : len) * (nuint)sizeof(nint));
                for (int i = 0; i < len; i++)
                {
                    byte* ns = isIn != 0 ? CoreIntrinsics.csrt_pinvoke_string_to_cotask(arr[i], encoding) : null;
                    native[i] = ns;
                    orig[i] = ns;
                    initialized++;
                }
                origPtrs = orig;
                return native;
            }
            catch
            {
                for (int i = 0; i < initialized; i++)
                {
                    if (orig != null && orig[i] != null) CoreIntrinsics.csrt_pinvoke_free_cotask(orig[i]);
                }
                if (orig != null) Libc.free(orig);
                Libc.free(native);
                throw;
            }
        }

        public static void FromNative(string[] arr, byte** native, byte** orig, int encoding, byte isOut)
        {
            if (native == null) return;
            int len = arr.Length;
            try
            {
                for (int i = 0; i < len; i++)
                {
                    byte* cur = native[i];
                    if (isOut != 0)
                        arr[i] = CoreIntrinsics.csrt_pinvoke_string_from_native(cur, encoding, release: true);
                    else if (orig != null && cur == orig[i] && cur != null)
                        CoreIntrinsics.csrt_pinvoke_free_cotask(cur);
                }
            }
            finally
            {
                if (orig != null) Libc.free(orig);
                Libc.free(native);
            }
        }
    }
}
