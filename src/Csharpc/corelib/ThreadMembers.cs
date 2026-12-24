// Thread.GetCurrentProcessorId(): the CPU the calling thread runs on right now (sched_getcpu on Linux). Striped
// counters and per-processor caches (DiagnosticSource, pools) take it modulo their size. Other platforms answer 0, a
// valid index for any size: the value is advisory there too (the thread can move the next instant).
#nullable disable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    [Shadows("System.LocalDataStoreSlot")]
    internal sealed class LocalDataStoreSlotImpl
    {
        internal readonly int Index;
        internal LocalDataStoreSlotImpl(int index) => Index = index;
    }

    [ShadowMembers("System.Threading.Thread")]
    internal static class ThreadMembers
    {
        private static readonly object s_dataSlotLock = new object();
        private static int s_nextDataSlot;
        private static readonly Dictionary<string, LocalDataStoreSlot> s_namedDataSlots = new Dictionary<string, LocalDataStoreSlot>(StringComparer.Ordinal);
        [ThreadStatic] private static object[] t_dataSlots;

        public static LocalDataStoreSlot AllocateDataSlot()
        {
            lock (s_dataSlotLock)
                return (LocalDataStoreSlot)(object)new LocalDataStoreSlotImpl(s_nextDataSlot++);
        }

        public static LocalDataStoreSlot AllocateNamedDataSlot(string name)
        {
            ArgumentNullException.ThrowIfNull(name);
            lock (s_dataSlotLock)
            {
                if (s_namedDataSlots.ContainsKey(name))
                    throw new ArgumentException("An item with the same key has already been added. Key: " + name);
                LocalDataStoreSlot slot = (LocalDataStoreSlot)(object)new LocalDataStoreSlotImpl(s_nextDataSlot++);
                s_namedDataSlots.Add(name, slot);
                return slot;
            }
        }

        public static LocalDataStoreSlot GetNamedDataSlot(string name)
        {
            ArgumentNullException.ThrowIfNull(name);
            lock (s_dataSlotLock)
            {
                if (s_namedDataSlots.TryGetValue(name, out LocalDataStoreSlot slot)) return slot;
                slot = (LocalDataStoreSlot)(object)new LocalDataStoreSlotImpl(s_nextDataSlot++);
                s_namedDataSlots.Add(name, slot);
                return slot;
            }
        }

        public static void FreeNamedDataSlot(string name)
        {
            ArgumentNullException.ThrowIfNull(name);
            lock (s_dataSlotLock)
                s_namedDataSlots.Remove(name);
        }

        public static object GetData(LocalDataStoreSlot slot)
        {
            ArgumentNullException.ThrowIfNull(slot);
            int index = ((LocalDataStoreSlotImpl)(object)slot).Index;
            object[] slots = t_dataSlots;
            return slots != null && (uint)index < (uint)slots.Length ? slots[index] : null;
        }

        public static void SetData(LocalDataStoreSlot slot, object data)
        {
            ArgumentNullException.ThrowIfNull(slot);
            int index = ((LocalDataStoreSlotImpl)(object)slot).Index;
            object[] slots = t_dataSlots;
            if (slots == null)
            {
                slots = new object[Math.Max(index + 1, 8)];
                t_dataSlots = slots;
            }
            else if ((uint)index >= (uint)slots.Length)
            {
                int newLength = Math.Max(index + 1, slots.Length * 2);
                Array.Resize(ref slots, newLength);
                t_dataSlots = slots;
            }
            slots[index] = data;
        }

        private static readonly System.Threading.AsyncLocal<System.Security.Principal.IPrincipal> s_currentPrincipal = new System.Threading.AsyncLocal<System.Security.Principal.IPrincipal>();

        public static System.Security.Principal.IPrincipal CurrentPrincipal
        {
            get => s_currentPrincipal.Value ?? AppDomainImpl.CurrentDomain.GetThreadPrincipal();
            set => s_currentPrincipal.Value = value;
        }
        /// <summary>
        /// Thread.OptimalMaxSpinWaitsPerSpinIteration (internal upstream; the framework's SpinWait reads it): the most iterations
        /// of Thread.SpinWait one SpinOnce spins. 8, NativeAOT's constant (Thread.NativeAot.cs); an iteration is a normalized yield
        /// of about 37 ns, measured on the machine (csrt_thread_spin_wait), so a spin step stays near .NET's 272 ns.
        /// </summary>
        internal static int OptimalMaxSpinWaitsPerSpinIteration => 8;

        /// <summary>
        /// Thread.CurrentOSThreadId (internal upstream; EventWrittenEventArgs.OSThreadId reads it): the kernel's id of the calling thread, as the
        /// runtime's PAL gives it: gettid on Linux, pthread_threadid_np on macOS, GetCurrentThreadId on Windows. WASI has one thread: 1.
        /// </summary>
        internal static unsafe ulong CurrentOSThreadId
        {
            get
            {
#if CSHARPC_TARGET_LINUX
                return (ulong)gettid();
#elif CSHARPC_TARGET_MACOS
                ulong id = 0;
                pthread_threadid_np(0, &id);
                return id;
#elif CSHARPC_TARGET_WINDOWS
                return GetCurrentThreadId();
#else
                return 1;
#endif
            }
        }

#if CSHARPC_TARGET_LINUX
        [DllImport("libc")] private static extern int gettid();
#elif CSHARPC_TARGET_MACOS
        [DllImport("libc")] private static extern unsafe int pthread_threadid_np(nint thread, ulong* id);
#elif CSHARPC_TARGET_WINDOWS
        [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
#endif

#if CSHARPC_TARGET_LINUX
        [DllImport("libc")] private static extern int sched_getcpu();

        public static int GetCurrentProcessorId()
        {
            int cpu = sched_getcpu();
            return cpu >= 0 ? cpu : 0;
        }
#else
        public static int GetCurrentProcessorId() => 0;
#endif
    }
}
