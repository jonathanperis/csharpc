// System.Runtime.InteropServices.Java.JavaMarshal: the GC bridge hooks of the .NET for Android
// runtime (Java.Interop / Mono.Android initialize it at startup and give every peer a cross-reference
// tracking handle).
//
// Off Android every member throws PlatformNotSupportedException, matching .NET 11. On Android,
// Initialize registers the markCrossReferences callback with the collector (src/runtime/gc.c,
// "Java cross-reference tracking"). Each full or nursery collection builds the strongly connected
// component graph of unreached peer objects (Tarjan's algorithm with heavy-bridgeless-SCC contraction)
// and invokes the callback with the world stopped; FinishCrossReferenceProcessing clears weak
// references targeting unreachable handles, frees those handles, releases the bridge graph buffer,
// and wakes any WeakReference reads waiting on the active bridge round.
#nullable disable
using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Java;

namespace CsharpcCoreLib
{
#if CSHARPC_TARGET_ANDROID
    internal static unsafe class JavaTracking
    {
        [DllImport("__Internal")] public static extern byte csrt_java_initialize(IntPtr markCrossReferences);
        [DllImport("__Internal")] public static extern IntPtr csrt_java_alloc_handle(IntPtr obj, IntPtr context);
        [DllImport("__Internal")] public static extern IntPtr csrt_java_handle_target(IntPtr handle);
        [DllImport("__Internal")] public static extern void csrt_java_handle_set(IntPtr handle, IntPtr obj);
        [DllImport("__Internal")] public static extern void csrt_java_handle_free(IntPtr handle);
        [DllImport("__Internal")] public static extern byte csrt_java_get_context(IntPtr handle, IntPtr* context);
        [DllImport("__Internal")] public static extern void csrt_java_finish_cross_references(IntPtr crossReferences, nuint count, IntPtr unreachableHandles);
    }
#endif

    [Shadows("System.Runtime.InteropServices.Java.JavaMarshal")]
    public static unsafe class JavaMarshalImpl
    {
#if CSHARPC_TARGET_ANDROID
        public static void Initialize(delegate* unmanaged<MarkCrossReferencesArgs*, void> markCrossReferences)
        {
            ArgumentNullException.ThrowIfNull(markCrossReferences);
            if (JavaTracking.csrt_java_initialize((IntPtr)markCrossReferences) == 0)
                throw new InvalidOperationException("Attempt to reinitialize JavaMarshal.");
        }

        public static GCHandle CreateReferenceTrackingHandle(object obj, void* context)
        {
            ArgumentNullException.ThrowIfNull(obj);
            return GCHandleImpl.AllocJavaReferenceTracking(obj, (IntPtr)context);
        }

        public static void* GetContext(GCHandle obj)
        {
            if (!GCHandleImpl.TryGetJavaContext(obj, out IntPtr context))
                throw new InvalidOperationException("Attempt to get context from an unsupport GCHandle type.");
            return (void*)context;
        }

        public static void FinishCrossReferenceProcessing(
            MarkCrossReferencesArgs* crossReferences,
            ReadOnlySpan<GCHandle> unreachableObjectHandles)
        {
            fixed (GCHandle* handlesPtr = unreachableObjectHandles)
            {
                JavaTracking.csrt_java_finish_cross_references(
                    (IntPtr)crossReferences,
                    (nuint)unreachableObjectHandles.Length,
                    (IntPtr)handlesPtr);
            }
        }
#else
        public static void Initialize(delegate* unmanaged<MarkCrossReferencesArgs*, void> markCrossReferences) =>
            throw new PlatformNotSupportedException();

        public static GCHandle CreateReferenceTrackingHandle(object obj, void* context) =>
            throw new PlatformNotSupportedException();

        public static void* GetContext(GCHandle obj) =>
            throw new PlatformNotSupportedException();

        public static void FinishCrossReferenceProcessing(
            MarkCrossReferencesArgs* crossReferences,
            ReadOnlySpan<GCHandle> unreachableObjectHandles) =>
            throw new PlatformNotSupportedException();
#endif
    }
}
