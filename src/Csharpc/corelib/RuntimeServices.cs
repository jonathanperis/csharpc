// Runtime-facing BCL types that framework libraries compiled from IL use (System.Reflection.Metadata pins
// its byte arrays, rents decoding buffers and derives its disposables from CriticalFinalizerObject).
// csharpc's GC is conservative and non-moving (ADR 0004); finalizers run for classes that declare one
// (ADR 0021), and the corelib's own types declare none.
#nullable disable
using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace CsharpcCoreLib
{
    /// <summary>A base class whose only runtime meaning is "finalize reliably": the corelib has no finalizers of its own.</summary>
    [Shadows("System.Runtime.ConstrainedExecution.CriticalFinalizerObject")]
    public abstract class CriticalFinalizerObjectImpl
    {
        protected CriticalFinalizerObjectImpl() { }
    }

    /// <summary>
    /// GCHandle as an index into a process-wide table of strong references. Pinning is free (objects never
    /// move), so a pinned handle only remembers that AddrOfPinnedObject is allowed. Weak and
    /// WeakTrackResurrection handles are slots of the collector's weak table (gc.c), cleared when the target dies
    /// (the second after its finalizer ran); the reference-tracking handle of ObjectiveCMarshal is one of those too.
    /// The handle value is gen &lt;&lt; GenShift | (index + 1) &lt;&lt; 3 | kind &lt;&lt; 1 | pinned (kind 0 strong/pinned)
    /// or slot &lt;&lt; 3 | kind &lt;&lt; 1 (kind 1 weak, 2 weak tracking resurrection, 3 reference tracking).
    /// </summary>
    [Shadows("System.Runtime.InteropServices.GCHandle")]
    public unsafe struct GCHandleImpl : IEquatable<GCHandle>
    {
        private IntPtr _handle;

#if CSHARPC_TARGET_WASI
        private const int IndexBits = 20;
        private const uint IndexMask = 0xFFFFFu;
        private const uint GenMask = 0x1FFu;
#else
        private const int IndexBits = 32;
        private const ulong IndexMask = 0xFFFFFFFFUL;
        private const uint GenMask = 0x1FFFFFFFu;
#endif
        private const int GenShift = 3 + IndexBits;

        private static object s_lock;
        private static object[] s_targets;
        private static int[] s_free;
#if CSHARPC_TARGET_WASI
        private static int[] s_retired;
        private static int s_retiredHead, s_retiredCount;
#endif
        // Per-slot state: (generation << 1) | liveBit. Generation advances on every Alloc so stale handle copies cannot touch reused slots.
        private static uint[] s_generations;
        private static int s_freeCount, s_used;

        private GCHandleImpl(IntPtr handle) { _handle = handle; }

        private static GCHandle To(GCHandleImpl h) => *(GCHandle*)&h;
        private static GCHandleImpl Of(GCHandle h) => *(GCHandleImpl*)&h;

        private static object Lock
        {
            get
            {
                object l = s_lock;
                if (l == null) { l = new object(); l = Interlocked.CompareExchange(ref s_lock, l, null) ?? l; }
                return l;
            }
        }

        public static GCHandle Alloc(object value) => Alloc(value, GCHandleType.Normal);

        public static GCHandle Alloc(object value, GCHandleType type)
        {
            if ((uint)type > (uint)GCHandleType.Pinned) throw new ArgumentOutOfRangeException("type", "Specified argument was out of the range of valid values.");
            if (type == GCHandleType.Weak || type == GCHandleType.WeakTrackResurrection)
                return AllocWeak(value, type == GCHandleType.Weak ? 1 : 2);
            int index;
            uint gen;
            lock (Lock)
            {
                if (s_freeCount > 0) index = s_free[--s_freeCount];
                else
                {
#if CSHARPC_TARGET_WASI
                    if ((uint)s_used >= IndexMask)
                    {
                        if (s_retiredCount == 0) throw new OutOfMemoryException();
                        index = s_retired[s_retiredHead];
                        s_retiredHead = (s_retiredHead + 1) % s_retired.Length;
                        s_retiredCount--;
                    }
                    else
                    {
#endif
                    if (s_targets == null) { s_targets = new object[16]; s_free = new int[16]; s_generations = new uint[16]; }
                    else if (s_used == s_targets.Length)
                    {
                        object[] grown = new object[s_used * 2];
                        Array.Copy(s_targets, grown, s_used);
                        s_targets = grown;
                        int[] free = new int[s_used * 2];
                        Array.Copy(s_free, free, s_freeCount);
                        s_free = free;
                        uint[] generations = new uint[s_used * 2];
                        Array.Copy(s_generations, generations, s_used);
                        s_generations = generations;
                    }
                    index = s_used++;
#if CSHARPC_TARGET_WASI
                    }
#endif
                }
                gen = ((s_generations[index] >> 1) + 1u) & GenMask;
#if CSHARPC_TARGET_WASI
                if (gen == 0) gen = 1;
#endif
                s_generations[index] = (gen << 1) | 1u;
                s_targets[index] = value;
            }
            ulong encoded = ((ulong)gen << GenShift) | (((ulong)(uint)index + 1UL) << 3) | (type == GCHandleType.Pinned ? 1UL : 0UL);
            return To(new GCHandleImpl((IntPtr)(nuint)encoded));
        }

        // A weak slot of the collector: the slot number replaces the table index (kind 1 weak, 2 tracks resurrection, 3 tracking).
        private static GCHandle AllocWeak(object value, int kind)
        {
            // Slot owner: none (a handle lives until Free, as in .NET); trackResurrection selects the second pass.
            IntPtr slot = WeakSlots.csrt_weak_alloc(CoreIntrinsics.ObjectToPointer(value), IntPtr.Zero, IntPtr.Zero, kind == 1 ? 0 : 2);
            return To(new GCHandleImpl((IntPtr)(((nuint)slot << 3) | ((nuint)kind << 1))));
        }

        /// <summary>ObjectiveCMarshal.CreateReferenceTrackingHandle's handle: a weak slot that tracks resurrection with an immutable ObjC target.</summary>
        internal static GCHandle AllocReferenceTracking(object value)
        {
            IntPtr slot = WeakSlots.csrt_weak_alloc(CoreIntrinsics.ObjectToPointer(value), IntPtr.Zero, IntPtr.Zero, 3);
            return To(new GCHandleImpl((IntPtr)(((nuint)slot << 3) | (3u << 1))));
        }

#if CSHARPC_TARGET_ANDROID
        // Java cross-reference handles use bottom 3 bits == 7 (Kind == 3, bit 0 == 1), distinct from ObjC's 6.
        private bool IsJava => ((nuint)_handle & 7u) == 7u;

        internal static GCHandle AllocJavaReferenceTracking(object value, IntPtr context) =>
            To(new GCHandleImpl(JavaTracking.csrt_java_alloc_handle(CoreIntrinsics.ObjectToPointer(value), context)));

        internal static bool TryGetJavaContext(GCHandle handle, out IntPtr context)
        {
            IntPtr raw = Of(handle)._handle;
            if (raw == IntPtr.Zero || ((nuint)raw & 7u) != 7u)
            {
                context = IntPtr.Zero;
                return false;
            }
            IntPtr ctx = IntPtr.Zero;
            if (JavaTracking.csrt_java_get_context(raw, &ctx) == 0)
            {
                context = IntPtr.Zero;
                return false;
            }
            context = ctx;
            return true;
        }
#endif

        private static int KindOf(IntPtr raw) => (int)(((nuint)raw >> 1) & 3u);

        private static void DecodeStrong(IntPtr rawHandle, out int index, out uint liveTag)
        {
            if (rawHandle == IntPtr.Zero) throw new InvalidOperationException("Handle is not initialized.");
            ulong raw = (ulong)(nuint)rawHandle;
            ulong oneBased = (raw >> 3) & IndexMask;
            if (oneBased == 0 || oneBased > (ulong)int.MaxValue) throw new InvalidOperationException("Handle is not initialized.");
            index = (int)(oneBased - 1);
            uint gen = (uint)(raw >> GenShift) & GenMask;
            liveTag = (gen << 1) | 1u;
        }

        public bool IsAllocated => Volatile.Read(ref _handle) != IntPtr.Zero;

        public object Target
        {
            get
            {
                IntPtr raw = Volatile.Read(ref _handle);
                if (raw == IntPtr.Zero) throw new InvalidOperationException("Handle is not initialized.");
#if CSHARPC_TARGET_ANDROID
                // Must not wait for bridge processing (matches .NET GCHandle.GetTarget so HandleContext.GetTargetUnsafe under BridgeLock cannot deadlock).
                if (((nuint)raw & 7u) == 7u) return CoreIntrinsics.PointerToObject(JavaTracking.csrt_java_handle_target(raw));
#endif
                if (KindOf(raw) != 0) return CoreIntrinsics.PointerToObject(WeakSlots.csrt_weak_target((IntPtr)((nuint)raw >> 3)));
                DecodeStrong(raw, out int i, out uint liveTag);
                lock (Lock)
                {
                    if (s_targets == null || (uint)i >= (uint)s_used || s_generations[i] != liveTag)
                        throw new InvalidOperationException("Handle is not initialized.");
                    return s_targets[i];
                }
            }
            set
            {
                IntPtr raw = Volatile.Read(ref _handle);
                if (raw == IntPtr.Zero) throw new InvalidOperationException("Handle is not initialized.");
#if CSHARPC_TARGET_ANDROID
                if (((nuint)raw & 7u) == 7u) { JavaTracking.csrt_java_handle_set(raw, CoreIntrinsics.ObjectToPointer(value)); return; }
#endif
                if (KindOf(raw) != 0) { WeakSlots.csrt_weak_set((IntPtr)((nuint)raw >> 3), CoreIntrinsics.ObjectToPointer(value), IntPtr.Zero); return; }
                DecodeStrong(raw, out int i, out uint liveTag);
                lock (Lock)
                {
                    if (s_targets == null || (uint)i >= (uint)s_used || s_generations[i] != liveTag)
                        throw new InvalidOperationException("Handle is not initialized.");
                    s_targets[i] = value;
                }
            }
        }

        public void Free()
        {
            IntPtr raw = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (raw == IntPtr.Zero) throw new InvalidOperationException("Handle is not initialized.");
#if CSHARPC_TARGET_ANDROID
            if (((nuint)raw & 7u) == 7u) { JavaTracking.csrt_java_handle_free(raw); return; }
#endif
            if (KindOf(raw) != 0)
            {
                // csrt_weak_free validates generation + liveness and atomically releases ObjC tracking
                // using the immutable original target recorded at creation.
                WeakSlots.csrt_weak_free((IntPtr)((nuint)raw >> 3));
                return;
            }
            DecodeStrong(raw, out int i, out uint liveTag);
            lock (Lock)
            {
                // Match the slot's live generation so neither double-free nor a stale copy after slot reuse can free another owner's slot.
                if (s_targets != null && (uint)i < (uint)s_used && s_generations[i] == liveTag)
                {
                    s_generations[i] = liveTag & ~1u;
                    s_targets[i] = null;
#if CSHARPC_TARGET_WASI
                    if ((liveTag >> 1) == GenMask)
                    {
                        // Retire exhausted slots until IndexMask is full so 511 reuses never wrap back to an old live generation.
                        if (s_retired == null) s_retired = new int[16];
                        else if (s_retiredCount == s_retired.Length)
                        {
                            int[] grownRetired = new int[s_retired.Length * 2];
                            int first = s_retired.Length - s_retiredHead;
                            Array.Copy(s_retired, s_retiredHead, grownRetired, 0, first);
                            if (s_retiredHead > 0) Array.Copy(s_retired, 0, grownRetired, first, s_retiredHead);
                            s_retired = grownRetired;
                            s_retiredHead = 0;
                        }
                        s_retired[(s_retiredHead + s_retiredCount) % s_retired.Length] = i;
                        s_retiredCount++;
                    }
                    else
#endif
                    s_free[s_freeCount++] = i;
                }
            }
        }

        public IntPtr AddrOfPinnedObject()
        {
            IntPtr raw = Volatile.Read(ref _handle);
            if (raw == IntPtr.Zero) throw new InvalidOperationException("Handle is not initialized.");
            if (((nuint)raw & 1u) == 0 || KindOf(raw) != 0) throw new InvalidOperationException("Handle is not pinned.");
            DecodeStrong(raw, out int i, out uint liveTag);
            object target;
            lock (Lock)
            {
                if (s_targets == null || (uint)i >= (uint)s_used || s_generations[i] != liveTag)
                    throw new InvalidOperationException("Handle is not initialized.");
                target = s_targets[i];
            }
            if (target == null) return IntPtr.Zero;
            if (target is string s)
            {
                fixed (char* chars = s) return (IntPtr)chars;
            }
            if (target is Array)
                return (IntPtr)Libc.csrt_array_data(CoreIntrinsics.ObjectToPointer(target));
            return (IntPtr)(CoreIntrinsics.ObjectAddress(target) + (target is ValueType ? 8 : sizeof(IntPtr)));
        }

        public static IntPtr ToIntPtr(GCHandle value) => Of(value)._handle;

        public static GCHandle FromIntPtr(IntPtr value)
        {
            if (value == IntPtr.Zero) throw new InvalidOperationException("Handle is not initialized.");
            return To(new GCHandleImpl(value));
        }

        // Operators must be declared on the shadow's own type; they map to GCHandle's like every member.
        public static explicit operator GCHandleImpl(IntPtr value) => Of(FromIntPtr(value));
        public static explicit operator IntPtr(GCHandleImpl value) => value._handle;
        public static bool operator ==(GCHandleImpl a, GCHandleImpl b) => a._handle == b._handle;
        public static bool operator !=(GCHandleImpl a, GCHandleImpl b) => a._handle != b._handle;

        public override bool Equals(object o) => o is GCHandle other && _handle == Of(other)._handle;
        public bool Equals(GCHandle other) => _handle == Of(other)._handle;
        public override int GetHashCode() => _handle.GetHashCode();
    }

    /// <summary>
    /// ArrayPool&lt;T&gt;: the shared pool's sizing and validation are .NET's (power-of-two buckets from 16
    /// elements to 2^30, exact sizes above, Array.Empty for 0). Returned arrays are kept for the next
    /// Rent of their bucket, as .NET's TlsOverPerCoreLockedStacksArrayPool does: one per bucket per
    /// thread, then a small shared stack per bucket. A rented array may hold what its last user left in
    /// it, as in .NET.
    /// </summary>
    [Shadows("System.Buffers.ArrayPool`1")]
    public abstract class ArrayPoolImpl<T>
    {
        private static ArrayPool<T> s_shared;

        public static ArrayPool<T> Shared
        {
            get
            {
                ArrayPool<T> pool = s_shared;
                if (pool == null) { pool = new SharedArrayPoolImpl<T>(); pool = Interlocked.CompareExchange(ref s_shared, pool, null) ?? pool; }
                return pool;
            }
        }

        public static ArrayPool<T> Create() => new ConfigurableArrayPoolImpl<T>(1024 * 1024, 50);
        public static ArrayPool<T> Create(int maxArrayLength, int maxArraysPerBucket) => new ConfigurableArrayPoolImpl<T>(maxArrayLength, maxArraysPerBucket);

        public abstract T[] Rent(int minimumLength);
        public abstract void Return(T[] array, bool clearArray = false);

        /// <summary>CoreLib's internal overload (ValueListBuilder, ValueStringBuilder): clears only the first <paramref name="clearLength"/> elements.</summary>
        public void Return(T[] array, int clearLength)
        {
            if (array != null && clearLength > 0) Array.Clear(array, 0, Math.Min(clearLength, array.Length));
            Return(array, false);
        }
    }

    /// <summary>
    /// GC-cleared cache for byte[] buffers above SharedArrayPoolImpl's 1 Mi-element pooled ceiling
    /// (buckets 17..26, 2 MiB..1 GiB, e.g. CryptoPool's 1 MiB + 16 B PKCS7 scratch buffer).
    /// Stored in gc.c so full collections drop idle buffers without pulling WeakSlots or growing csrt_GcThread.
    /// </summary>
    internal static class LargeBytePoolSlots
    {
        [DllImport("__Internal")] public static extern IntPtr csrt_byte_pool_take(int bucket);
        [DllImport("__Internal")] public static extern void csrt_byte_pool_put(int bucket, IntPtr array);
    }

    /// <summary>
    /// Non-generic bucket storage and locking shared by every SharedArrayPoolImpl&lt;T&gt;, using Array[]/Array[][]
    /// instead of T[][]/T[][][] so pooled types do not emit jagged array method tables or duplicate Rent/Return bodies.
    /// </summary>
    internal sealed class SharedArrayPoolCore
    {
        internal const int NumBuckets = 27;
        /// <summary>Buckets above this one (arrays over 1 Mi elements) cache byte[] so collections reclaim them.</summary>
        private const int MaxPooledBucket = 16;
        private const int ArraysPerSharedBucket = 32;

        private readonly Array[][] _shared = new Array[MaxPooledBucket + 1][];
        private readonly int[] _sharedCounts = new int[MaxPooledBucket + 1];

        // .NET's Utilities.SelectBucketIndex: Log2((uint)size - 1 | 15) - 3.
        internal static int SelectBucketIndex(int size) => BitOperations.Log2((uint)size - 1 | 15) - 3;

        internal Array TryRent(Array[] cache, int bucket, bool isByte)
        {
            if (bucket <= MaxPooledBucket)
            {
                if (cache != null && cache[bucket] is { } cached)
                {
                    cache[bucket] = null;
                    return cached;
                }
                Array[] stack = _shared[bucket];
                if (stack != null)
                    lock (stack)
                    {
                        int count = _sharedCounts[bucket];
                        if (count > 0)
                        {
                            Array array = stack[--count];
                            stack[count] = null;
                            _sharedCounts[bucket] = count;
                            return array;
                        }
                    }
            }
            else if (isByte)
            {
                IntPtr cached = LargeBytePoolSlots.csrt_byte_pool_take(bucket);
                if (cached != IntPtr.Zero) return CoreIntrinsics.ReinterpretAs<Array>(CoreIntrinsics.PointerToObject(cached));
            }
            return null;
        }

        internal Array[] Return(Array[] cache, Array array, int bucket, bool isByte)
        {
            if (array.Length != 16 << bucket)
                throw new ArgumentException("The buffer is not associated with this pool and may not be returned to it.", "array");
            if (bucket > MaxPooledBucket)
            {
                if (isByte) LargeBytePoolSlots.csrt_byte_pool_put(bucket, CoreIntrinsics.ObjectToPointer(array));
                return cache;
            }
            if (cache == null) cache = new Array[MaxPooledBucket + 1];
            if (cache[bucket] == null)
            {
                cache[bucket] = array;
                return cache;
            }
            Array[] stack = _shared[bucket];
            if (stack == null)
            {
                Interlocked.CompareExchange(ref _shared[bucket], new Array[ArraysPerSharedBucket], null);
                stack = _shared[bucket];
            }
            lock (stack)
            {
                int count = _sharedCounts[bucket];
                if (count < ArraysPerSharedBucket)
                {
                    stack[count] = array;
                    _sharedCounts[bucket] = count + 1;
                }
            }
            return cache;
        }
    }

    internal sealed class SharedArrayPoolImpl<T> : ArrayPool<T>
    {
        // One array per bucket per thread, the first place Rent looks and Return fills (no lock); then the shared stacks.
        [ThreadStatic] private static Array[] t_cache;
        private readonly SharedArrayPoolCore _core = new SharedArrayPoolCore();

        public override T[] Rent(int minimumLength)
        {
            int bucket = SharedArrayPoolCore.SelectBucketIndex(minimumLength);
            if ((uint)bucket < SharedArrayPoolCore.NumBuckets)
            {
                Array cached = _core.TryRent(t_cache, bucket, typeof(T) == typeof(byte));
                if (cached != null) return CoreIntrinsics.ReinterpretAs<T[]>(cached);
                return new T[16 << bucket];
            }
            if (minimumLength == 0) return Array.Empty<T>();
            ArgumentOutOfRangeException.ThrowIfNegative(minimumLength);
            return new T[minimumLength];
        }

        public override void Return(T[] array, bool clearArray = false)
        {
            if (array == null) throw new ArgumentNullException("array");
            int bucket = SharedArrayPoolCore.SelectBucketIndex(array.Length);
            if ((uint)bucket < SharedArrayPoolCore.NumBuckets)
            {
                if (clearArray) Array.Clear(array);
                Array[] cache = t_cache;
                Array[] updated = _core.Return(cache, array, bucket, typeof(T) == typeof(byte));
                if (updated != cache) t_cache = updated;
            }
        }
    }

    /// <summary>Non-generic bucket storage shared by every ConfigurableArrayPoolImpl&lt;T&gt;.</summary>
    internal sealed class ConfigurableArrayPoolCore
    {
        private const int MinimumArrayLength = 16, MaximumArrayLength = 1 << 30, BucketsToTry = 2;
        private readonly Array[][] _buckets;
        private readonly int[] _next; // per bucket, the first slot not handed out

        internal ConfigurableArrayPoolCore(int maxArrayLength, int maxArraysPerBucket)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxArrayLength);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxArraysPerBucket);
            int max = Math.Clamp(maxArrayLength, MinimumArrayLength, MaximumArrayLength);
            _buckets = new Array[SharedArrayPoolCore.SelectBucketIndex(max) + 1][];
            _next = new int[_buckets.Length];
            for (int i = 0; i < _buckets.Length; i++) _buckets[i] = new Array[maxArraysPerBucket];
        }

        internal Array TryRent(int minimumLength, out int allocLength)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(minimumLength);
            if (minimumLength == 0) { allocLength = 0; return null; }
            int bucket = SharedArrayPoolCore.SelectBucketIndex(minimumLength);
            if (bucket >= _buckets.Length) { allocLength = minimumLength; return null; }
            for (int i = bucket; i < _buckets.Length && i < bucket + BucketsToTry; i++)
            {
                Array[] slots = _buckets[i];
                Array array;
                lock (slots)
                {
                    int next = _next[i];
                    if (next == slots.Length) continue;
                    array = slots[next];
                    slots[next] = null;
                    _next[i] = next + 1;
                }
                if (array != null) { allocLength = 0; return array; }
                allocLength = 16 << i;
                return null;
            }
            allocLength = 16 << bucket;
            return null;
        }

        internal int BucketCount => _buckets.Length;

        internal void Return(Array array, int bucket)
        {
            if (array.Length != 16 << bucket)
                throw new ArgumentException("The buffer is not associated with this pool and may not be returned to it.", "array");
            Array[] slots = _buckets[bucket];
            lock (slots)
            {
                if (_next[bucket] != 0) slots[--_next[bucket]] = array;
            }
        }
    }

    /// <summary>
    /// ArrayPool&lt;T&gt;.Create()'s pools, .NET's ConfigurableArrayPool: a fixed number of slots per bucket up to the maximum
    /// length. Rent takes a slot (allocating its array the first time), from the next bucket when its own is used up, else
    /// allocates an array the pool does not keep; above the maximum it has exactly the length asked. Return fills the slot
    /// emptied last, or drops the array.
    /// </summary>
    internal sealed class ConfigurableArrayPoolImpl<T> : ArrayPool<T>
    {
        private readonly ConfigurableArrayPoolCore _core;

        internal ConfigurableArrayPoolImpl(int maxArrayLength, int maxArraysPerBucket) =>
            _core = new ConfigurableArrayPoolCore(maxArrayLength, maxArraysPerBucket);

        public override T[] Rent(int minimumLength)
        {
            Array array = _core.TryRent(minimumLength, out int allocLength);
            if (array != null) return CoreIntrinsics.ReinterpretAs<T[]>(array);
            return allocLength == 0 ? Array.Empty<T>() : new T[allocLength];
        }

        public override void Return(T[] array, bool clearArray = false)
        {
            ArgumentNullException.ThrowIfNull(array);
            if (array.Length == 0) return;
            int bucket = SharedArrayPoolCore.SelectBucketIndex(array.Length);
            if (bucket >= _core.BucketCount) return;
            if (clearArray) Array.Clear(array);
            _core.Return(array, bucket);
        }
    }

    /// <summary>ReferenceEqualityComparer: identity equality and RuntimeHelpers.GetHashCode (one shared instance).</summary>
    [Shadows("System.Collections.Generic.ReferenceEqualityComparer")]
    public sealed class ReferenceEqualityComparerImpl : System.Collections.Generic.IEqualityComparer<object>, System.Collections.IEqualityComparer
    {
        private static ReferenceEqualityComparerImpl s_instance;

        private ReferenceEqualityComparerImpl() { }

        public static ReferenceEqualityComparerImpl Instance
        {
            get
            {
                ReferenceEqualityComparerImpl instance = s_instance;
                if (instance == null) { instance = new ReferenceEqualityComparerImpl(); instance = Interlocked.CompareExchange(ref s_instance, instance, null) ?? instance; }
                return instance;
            }
        }

        public new bool Equals(object x, object y) => ReferenceEquals(x, y);

        public int GetHashCode(object obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }

    /// <summary>StrongBox&lt;T&gt;: a heap cell holding one value (Roslyn shares mutable state through it).</summary>
    [Shadows("System.Runtime.CompilerServices.StrongBox`1")]
    public class StrongBoxImpl<T> : System.Runtime.CompilerServices.IStrongBox
    {
        public T Value;

        public StrongBoxImpl() { }

        public StrongBoxImpl(T value) { Value = value; }

        object System.Runtime.CompilerServices.IStrongBox.Value
        {
            get => Value;
            set => Value = (T)value;
        }
    }

    // What NativeAOT answers: no code is generated at run time, so Microsoft.Extensions.DependencyInjection,
    // System.Linq.Expressions and ASP.NET Core take their reflection-free paths.
    [ShadowMembers("System.Runtime.CompilerServices.RuntimeFeature")]
    internal static class RuntimeFeatureMembers
    {
        public static bool IsDynamicCodeSupported => false;
        public static bool IsDynamicCodeCompiled => false;
#if CSHARPC_TARGET_WASM32
        public static bool IsMultithreadingSupported => false; // WASI preview 1: one thread (docs/adr/0011-wasm32.md)
#else
        public static bool IsMultithreadingSupported => true;
#endif
    }

    /// <summary>
    /// CoreLib-internal members of Unsafe that the reference pack leaves out but the framework's own IL calls.
    /// OpportunisticMisalignment (SpanHelpers.Memmove, which Buffer.Memmove and every span copy in the sliced IL reach) is CoreLib's
    /// own body: the low bits of the address below the given power-of-two alignment.
    /// </summary>
    [ShadowMembers("System.Runtime.CompilerServices.Unsafe")]
    internal static unsafe class UnsafeMembers
    {
        public static nuint OpportunisticMisalignment<T>(ref T address, nuint alignment) =>
            (nuint)System.Runtime.CompilerServices.Unsafe.AsPointer(ref address) & (alignment - 1);
    }

    [ShadowMembers("System.Runtime.CompilerServices.RuntimeHelpers")]
    internal static unsafe class RuntimeHelpersMembers
    {
        [DllImport("__Internal")] private static extern nuint csrt_stack_remaining();

        // .NET's minimum for "sufficient": 128 KiB on 64-bit targets, 64 KiB on 32-bit ones.
        private static nuint MinimumStack => (nuint)(IntPtr.Size == 8 ? 128 * 1024 : 64 * 1024);

        public static bool TryEnsureSufficientExecutionStack() => csrt_stack_remaining() >= MinimumStack;

        /// <summary>CoreLib-internal: whether T's equality is its bits (the framework's span helpers pick their vector path on it).</summary>
        public static bool IsBitwiseEquatable<T>() => CoreIntrinsics.IsBitwiseEquatable<T>();

        // CoreLib-internal JIT hints ("is the argument a constant at this call site?"): false is always a correct answer, the general path
        // follows. The framework's span helpers ask on their SSE2 paths (SpanHelpers.IndexOfAnyValueType's packed search, #434).
        public static bool IsKnownConstant<T>(T t) where T : struct => false;
        public static bool IsKnownConstant(char t) => false;
        public static bool IsKnownConstant(string t) => false;
        public static bool IsKnownConstant(Type t) => false;

        /// <summary>array[range] (the compiler's RuntimeHelpers.GetSubArray): a copy of the slice.</summary>
        public static T[] GetSubArray<T>(T[] array, Range range)
        {
            if (array == null) throw new ArgumentNullException("array");
            // Range.GetOffsetAndLength
            int offset = range.Start.GetOffset(array.Length), end = range.End.GetOffset(array.Length);
            if ((uint)end > (uint)array.Length || (uint)offset > (uint)end) throw new ArgumentOutOfRangeException("length");
            int length = end - offset;
            if (length == 0) return Array.Empty<T>();
            var dest = new T[length];
            Array.Copy(array, offset, dest, 0, length);
            return dest;
        }

        public static void EnsureSufficientExecutionStack()
        {
            if (csrt_stack_remaining() < MinimumStack)
                throw new InsufficientExecutionStackException("Insufficient stack to continue executing the program safely. This can happen from having too many functions on the call stack or function on the stack using too much stack space.");
        }

        public static IntPtr AllocateTypeAssociatedMemory(Type type, int size)
        {
            ValidateTypeAssociatedMemoryType(type);
            if (size < 0)
                throw new ArgumentOutOfRangeException("size", size, "size ('" + size + "') must be a non-negative value.");
            return (IntPtr)NativeMemory.AllocZeroed(size == 0 ? 1u : (nuint)size);
        }

        public static IntPtr AllocateTypeAssociatedMemory(Type type, int size, int alignment)
        {
            ValidateTypeAssociatedMemoryType(type);
            if (size < 0)
                throw new ArgumentOutOfRangeException("size", size, "size ('" + size + "') must be a non-negative value.");
            if (alignment <= 0 || (alignment & (alignment - 1)) != 0)
                throw new ArgumentException("The alignment must be a power of two.");
            nuint bytes = size == 0 ? 1u : (nuint)size;
            void* ptr = NativeMemory.AlignedAlloc(bytes, (nuint)alignment);
            NativeMemory.Clear(ptr, bytes);
            return (IntPtr)ptr;
        }

        private static void ValidateTypeAssociatedMemoryType(Type type)
        {
            if (type == null || *(nint*)CoreIntrinsics.ObjectToPointer(type) != *(nint*)CoreIntrinsics.ObjectToPointer(typeof(Type)))
                throw new ArgumentException("Type must be a type provided by the runtime.", "type");
        }
    }

    [ShadowMembers("System.Nullable")]
    internal static class NullableMembers
    {
        public static bool Equals<T>(T? n1, T? n2) where T : struct
        {
            if (n1.HasValue)
            {
                if (n2.HasValue) return System.Collections.Generic.EqualityComparer<T>.Default.Equals(n1.Value, n2.Value);
                return false;
            }
            return !n2.HasValue;
        }

        public static int Compare<T>(T? n1, T? n2) where T : struct
        {
            if (n1.HasValue)
            {
                if (n2.HasValue) return System.Collections.Generic.Comparer<T>.Default.Compare(n1.Value, n2.Value);
                return 1;
            }
            return n2.HasValue ? -1 : 0;
        }
    }

    /// <summary>Without a managed debugger (gdb and lldb aren't one), as .NET reports it.</summary>
    [ShadowMembers("System.Diagnostics.Debugger")]
    internal static class DebuggerMembers
    {
        public static bool IsAttached => false;
        public static bool IsLogging() => false;
        // Break() is a no-op when no managed debugger is attached (Unix: there is no just-in-time debugger to launch).
        public static void Break() { }
        public static void Log(int level, string category, string message) { }
        public static void BreakForUserUnhandledException(Exception exception) { }
        public static void NotifyOfCrossThreadDependency() { }
    }

    [Shadows("System.Threading.Timeout")]
    public static class TimeoutImpl
    {
        public const int Infinite = -1;
        public static readonly TimeSpan InfiniteTimeSpan = new TimeSpan(0, 0, 0, 0, Infinite);
    }
}
