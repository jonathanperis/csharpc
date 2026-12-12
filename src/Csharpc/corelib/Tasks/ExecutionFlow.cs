// The execution context: csharpc's runtime keeps one GC object per logical flow (csrt_tl_flow,
// src/runtime/threads.c), captured when a thread starts, when work is queued and at await, and restored
// when an async method returns to its caller (as AsyncMethodBuilder.Start does). The object is an
// immutable ExecutionFlow: AsyncLocal<T> values and the current cultures, copied on every change, so a
// captured flow never sees later changes (.NET's AsyncLocalValueMap is immutable the same way).
// ThreadPool queues work items with the flow (QueueUserWorkItem) or without it (UnsafeQueueUserWorkItem).
#nullable disable
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace CsharpcCoreLib
{
    internal sealed class ExecutionFlow
    {
        private readonly object[] _keys;
        private readonly object[] _values;

        private ExecutionFlow(object[] keys, object[] values)
        {
            _keys = keys;
            _values = values;
        }

        [DllImport("__Internal", EntryPoint = "csrt_flow_get")]
        private static extern IntPtr FlowGet();

        [DllImport("__Internal", EntryPoint = "csrt_flow_set")]
        private static extern void FlowSet(IntPtr flow);

        [DllImport("__Internal", EntryPoint = "csrt_flow_capture")]
        private static extern IntPtr FlowCapture();

        internal static IntPtr RawCurrent { get => FlowGet(); set => FlowSet(value); }

        internal static object CaptureObject()
        {
            IntPtr flow = FlowCapture();
            return flow == IntPtr.Zero ? null : CoreIntrinsics.PointerToObject(flow);
        }

        internal static ExecutionFlow Current
        {
            get
            {
                IntPtr flow = FlowGet();
                return flow == IntPtr.Zero ? null : (ExecutionFlow)CoreIntrinsics.PointerToObject(flow);
            }
            set => FlowSet(value == null ? IntPtr.Zero : CoreIntrinsics.ObjectToPointer(value));
        }

        internal static object Get(object key)
        {
            ExecutionFlow flow = Current;
            if (flow == null) return null;
            object[] keys = flow._keys;
            for (int i = 0; i < keys.Length; i++)
                if (ReferenceEquals(keys[i], key)) return flow._values[i];
            return null;
        }

        /// <summary>A new current flow with key → value (null removes it).</summary>
        internal static void Set(object key, object value)
        {
            ExecutionFlow flow = Current;
            object[] keys = flow?._keys ?? Array.Empty<object>();
            object[] values = flow?._values ?? Array.Empty<object>();
            int index = -1;
            for (int i = 0; i < keys.Length; i++)
                if (ReferenceEquals(keys[i], key)) { index = i; break; }
            if (index >= 0 && ReferenceEquals(values[index], value)) return;
            if (value == null)
            {
                if (index < 0) return;
                if (keys.Length == 1) { Current = null; return; }
                var k = new object[keys.Length - 1];
                var v = new object[keys.Length - 1];
                for (int i = 0, j = 0; i < keys.Length; i++)
                {
                    if (i == index) continue;
                    k[j] = keys[i];
                    v[j++] = values[i];
                }
                Current = new ExecutionFlow(k, v);
                return;
            }
            if (index >= 0)
            {
                var v = (object[])values.Clone();
                v[index] = value;
                Current = new ExecutionFlow(keys, v);
                return;
            }
            var nk = new object[keys.Length + 1];
            var nv = new object[keys.Length + 1];
            Array.Copy(keys, nk, keys.Length);
            Array.Copy(values, nv, keys.Length);
            nk[keys.Length] = key;
            nv[keys.Length] = value;
            Current = new ExecutionFlow(nk, nv);
        }
    }

    [Shadows("System.Threading.AsyncLocal`1")]
    public sealed class AsyncLocalImpl<T>
    {
        private readonly Action<AsyncLocalValueChangedArgs<T>> _valueChangedHandler;

        public AsyncLocalImpl() { }

        /// <summary>
        /// The handler is called when Value is assigned a different value (ThreadContextChanged false). .NET also calls it when
        /// an execution-context switch changes the value on a thread (ThreadContextChanged true); csharpc's flows don't track
        /// that, so code that depends on those notifications (WindowsIdentity closing an impersonation token) doesn't get them.
        /// </summary>
        public AsyncLocalImpl(Action<AsyncLocalValueChangedArgs<T>> valueChangedHandler)
        {
            _valueChangedHandler = valueChangedHandler;
        }

        public T Value
        {
            get
            {
                object value = ExecutionFlow.Get(this);
                return value == null ? default : (T)value;
            }
            set
            {
                if (_valueChangedHandler == null) { ExecutionFlow.Set(this, value); return; }
                T previous = Value;
                ExecutionFlow.Set(this, value);
                if (!System.Collections.Generic.EqualityComparer<T>.Default.Equals(previous, value))
                {
                    // The real struct's constructor is internal; the shadow has the same fields in the same order.
                    var args = new AsyncLocalValueChangedArgsImpl<T>(previous, value, false);
                    _valueChangedHandler(System.Runtime.CompilerServices.Unsafe.As<AsyncLocalValueChangedArgsImpl<T>, AsyncLocalValueChangedArgs<T>>(ref args));
                }
            }
        }
    }

    [Shadows("System.Threading.ThreadPool")]
    public static unsafe class ThreadPoolImpl
    {
        [DllImport("__Internal", EntryPoint = "csrt_pool_queue_action")]
        private static extern void QueueAction(IntPtr action, int flags);  // bit 0: flowContext, bit 1: preferLocal

        // A one-argument delegate and its (reference) argument, queued as they are: Kestrel and
        // System.IO.Pipelines queue an IThreadPoolWorkItem or an Action<object> with its state for
        // every I/O completion, and wrapping them in a closure allocated two objects each time.
        [DllImport("__Internal", EntryPoint = "csrt_pool_queue_state")]
        private static extern void QueueState(IntPtr action, IntPtr state, int flags);

        private static Action<IThreadPoolWorkItem> s_execute;

        internal static void QueueActionFlow(Action action) => QueueAction(CoreIntrinsics.ObjectToPointer(action), 1);

        internal static void QueueStateFlow(Action<object> action, object state) =>
            QueueState(CoreIntrinsics.ObjectToPointer(action), CoreIntrinsics.ObjectToPointer(state), 1);

        private static int QueueFlags(bool flowContext, bool preferLocal) => (flowContext ? 1 : 0) | (preferLocal ? 2 : 0);

        private static void Queue(Action action, bool flowContext, bool preferLocal = false) =>
            QueueAction(CoreIntrinsics.ObjectToPointer(action), QueueFlags(flowContext, preferLocal));

        private static void Queue<TState>(Action<TState> callBack, TState state, bool flowContext, bool preferLocal)
        {
            if (CoreIntrinsics.IsValueType<TState>()) QueueClosure(callBack, state, flowContext, preferLocal);
            else QueueState(CoreIntrinsics.ObjectToPointer(callBack), CoreIntrinsics.ObjectToPointer(state), QueueFlags(flowContext, preferLocal));
        }

        // A separate method: C# allocates a lambda's closure where its captured parameters come into scope,
        // so a lambda in Queue<TState> allocated one on every call, even on the reference-type path.
        private static void QueueClosure<TState>(Action<TState> callBack, TState state, bool flowContext, bool preferLocal) =>
            Queue(() => callBack(state), flowContext, preferLocal);

        // The pool's thresholds as .NET's portable thread pool reports them by default (#97; NativeAOT's and CoreCLR's pool on every
        // OS, Windows included): one worker per processor, and its legacy minimum of one I/O completion thread.
        public static void GetMinThreads(out int workerThreads, out int completionPortThreads)
        {
            workerThreads = Environment.ProcessorCount;
            completionPortThreads = 1;
        }

        public static bool QueueUserWorkItem(WaitCallback callBack) => QueueUserWorkItem(callBack, null);

        public static bool QueueUserWorkItem(WaitCallback callBack, object state)
        {
            if (callBack == null) throw new ArgumentNullException("callBack");
            QueueState(CoreIntrinsics.ObjectToPointer(callBack), CoreIntrinsics.ObjectToPointer(state), 1);
            return true;
        }

        public static bool QueueUserWorkItem<TState>(Action<TState> callBack, TState state, bool preferLocal)
        {
            if (callBack == null) throw new ArgumentNullException("callBack");
            Queue(callBack, state, true, preferLocal);
            return true;
        }

        public static bool UnsafeQueueUserWorkItem(WaitCallback callBack, object state)
        {
            if (callBack == null) throw new ArgumentNullException("callBack");
            QueueState(CoreIntrinsics.ObjectToPointer(callBack), CoreIntrinsics.ObjectToPointer(state), 0);
            return true;
        }

        public static bool UnsafeQueueUserWorkItem<TState>(Action<TState> callBack, TState state, bool preferLocal)
        {
            if (callBack == null) throw new ArgumentNullException("callBack");
            Queue(callBack, state, false, preferLocal);
            return true;
        }

        public static bool UnsafeQueueUserWorkItem(IThreadPoolWorkItem callBack, bool preferLocal)
        {
            if (callBack == null) throw new ArgumentNullException("callBack");
            if (callBack is System.Threading.Tasks.Task)
                throw new ArgumentOutOfRangeException("callBack");
            Action<IThreadPoolWorkItem> execute = s_execute ??= static item => item.Execute();
            QueueState(CoreIntrinsics.ObjectToPointer(execute), CoreIntrinsics.ObjectToPointer(callBack), preferLocal ? 2 : 0);
            return true;
        }
    }
}
