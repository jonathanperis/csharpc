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
    internal abstract class ExecutionFlow
    {
        [DllImport("__Internal", EntryPoint = "csrt_flow_get")]
        internal static extern IntPtr FlowGet();

        [DllImport("__Internal", EntryPoint = "csrt_flow_set")]
        internal static extern void FlowSet(IntPtr flow);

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
                return flow == IntPtr.Zero ? null : CoreIntrinsics.ReinterpretAs<ExecutionFlow>(CoreIntrinsics.PointerToObject(flow));
            }
            set => FlowSet(value == null ? IntPtr.Zero : CoreIntrinsics.ObjectToPointer(value));
        }

        internal abstract object GetValue(object key);
        internal abstract ExecutionFlow SetValue(object key, object value);

        internal static object Get(object key)
        {
            ExecutionFlow flow = Current;
            return flow == null ? null : flow.GetValue(key);
        }

        /// <summary>A new current flow with key → value (null removes it).</summary>
        internal static void Set(object key, object value)
        {
            ExecutionFlow flow = Current;
            ExecutionFlow next = flow == null
                ? (value == null ? null : new OneEntry(key, value))
                : flow.SetValue(key, value);
            if (!ReferenceEquals(next, flow)) Current = next;
        }

        // Specialized 1-, 2-, and 3-entry maps eliminate all heap array allocations on the common
        // AsyncLocal paths (matching .NET's IAsyncLocalValueMap specialization).
        private sealed class OneEntry : ExecutionFlow
        {
            private readonly object _k0, _v0;

            internal OneEntry(object k0, object v0) { _k0 = k0; _v0 = v0; }

            internal override object GetValue(object key) => ReferenceEquals(_k0, key) ? _v0 : null;

            internal override ExecutionFlow SetValue(object key, object value)
            {
                if (ReferenceEquals(_k0, key))
                {
                    if (ReferenceEquals(_v0, value)) return this;
                    return value == null ? null : new OneEntry(_k0, value);
                }
                return value == null ? this : new TwoEntry(_k0, _v0, key, value);
            }
        }

        private sealed class TwoEntry : ExecutionFlow
        {
            private readonly object _k0, _v0, _k1, _v1;

            internal TwoEntry(object k0, object v0, object k1, object v1)
            {
                _k0 = k0; _v0 = v0;
                _k1 = k1; _v1 = v1;
            }

            internal override object GetValue(object key)
            {
                if (ReferenceEquals(_k0, key)) return _v0;
                if (ReferenceEquals(_k1, key)) return _v1;
                return null;
            }

            internal override ExecutionFlow SetValue(object key, object value)
            {
                if (ReferenceEquals(_k0, key))
                {
                    if (ReferenceEquals(_v0, value)) return this;
                    return value == null ? new OneEntry(_k1, _v1) : new TwoEntry(_k0, value, _k1, _v1);
                }
                if (ReferenceEquals(_k1, key))
                {
                    if (ReferenceEquals(_v1, value)) return this;
                    return value == null ? new OneEntry(_k0, _v0) : new TwoEntry(_k0, _v0, _k1, value);
                }
                return value == null ? this : new ThreeEntry(_k0, _v0, _k1, _v1, key, value);
            }
        }

        private sealed class ThreeEntry : ExecutionFlow
        {
            private readonly object _k0, _v0, _k1, _v1, _k2, _v2;

            internal ThreeEntry(object k0, object v0, object k1, object v1, object k2, object v2)
            {
                _k0 = k0; _v0 = v0;
                _k1 = k1; _v1 = v1;
                _k2 = k2; _v2 = v2;
            }

            internal override object GetValue(object key)
            {
                if (ReferenceEquals(_k0, key)) return _v0;
                if (ReferenceEquals(_k1, key)) return _v1;
                if (ReferenceEquals(_k2, key)) return _v2;
                return null;
            }

            internal override ExecutionFlow SetValue(object key, object value)
            {
                if (ReferenceEquals(_k0, key))
                {
                    if (ReferenceEquals(_v0, value)) return this;
                    return value == null ? new TwoEntry(_k1, _v1, _k2, _v2) : new ThreeEntry(_k0, value, _k1, _v1, _k2, _v2);
                }
                if (ReferenceEquals(_k1, key))
                {
                    if (ReferenceEquals(_v1, value)) return this;
                    return value == null ? new TwoEntry(_k0, _v0, _k2, _v2) : new ThreeEntry(_k0, _v0, _k1, value, _k2, _v2);
                }
                if (ReferenceEquals(_k2, key))
                {
                    if (ReferenceEquals(_v2, value)) return this;
                    return value == null ? new TwoEntry(_k0, _v0, _k1, _v1) : new ThreeEntry(_k0, _v0, _k1, _v1, _k2, value);
                }
                if (value == null) return this;
                return new ManyEntry(new object[] { _k0, _k1, _k2, key }, new object[] { _v0, _v1, _v2, value });
            }
        }

        private sealed class ManyEntry : ExecutionFlow
        {
            private readonly object[] _keys;
            private readonly object[] _values;

            internal ManyEntry(object[] keys, object[] values)
            {
                _keys = keys;
                _values = values;
            }

            internal override object GetValue(object key)
            {
                object[] keys = _keys;
                for (int i = 0; i < keys.Length; i++)
                    if (ReferenceEquals(keys[i], key)) return _values[i];
                return null;
            }

            internal override ExecutionFlow SetValue(object key, object value)
            {
                object[] keys = _keys;
                object[] values = _values;
                int index = -1;
                for (int i = 0; i < keys.Length; i++)
                    if (ReferenceEquals(keys[i], key)) { index = i; break; }
                if (index >= 0 && ReferenceEquals(values[index], value)) return this;
                if (value == null)
                {
                    if (index < 0) return this;
                    if (keys.Length == 4)
                    {
                        return index switch
                        {
                            0 => new ThreeEntry(keys[1], values[1], keys[2], values[2], keys[3], values[3]),
                            1 => new ThreeEntry(keys[0], values[0], keys[2], values[2], keys[3], values[3]),
                            2 => new ThreeEntry(keys[0], values[0], keys[1], values[1], keys[3], values[3]),
                            _ => new ThreeEntry(keys[0], values[0], keys[1], values[1], keys[2], values[2]),
                        };
                    }
                    var k = new object[keys.Length - 1];
                    var v = new object[keys.Length - 1];
                    for (int i = 0, j = 0; i < keys.Length; i++)
                    {
                        if (i == index) continue;
                        k[j] = keys[i];
                        v[j++] = values[i];
                    }
                    return new ManyEntry(k, v);
                }
                if (index >= 0)
                {
                    var v = (object[])values.Clone();
                    v[index] = value;
                    return new ManyEntry(keys, v);
                }
                if (keys.Length >= 12)
                {
                    var dict = new System.Collections.Generic.Dictionary<object, object>(keys.Length + 4, ReferenceEqualityComparerImpl.Instance);
                    for (int i = 0; i < keys.Length; i++) dict[keys[i]] = values[i];
                    dict[key] = value;
                    return new DictionaryEntry(dict);
                }
                var nk = new object[keys.Length + 1];
                var nv = new object[keys.Length + 1];
                Array.Copy(keys, nk, keys.Length);
                Array.Copy(values, nv, keys.Length);
                nk[keys.Length] = key;
                nv[keys.Length] = value;
                return new ManyEntry(nk, nv);
            }
        }

        private sealed class DictionaryEntry : ExecutionFlow
        {
            private readonly System.Collections.Generic.Dictionary<object, object> _map;

            internal DictionaryEntry(System.Collections.Generic.Dictionary<object, object> map) { _map = map; }

            internal override object GetValue(object key) => _map.TryGetValue(key, out object value) ? value : null;

            internal override ExecutionFlow SetValue(object key, object value)
            {
                if (_map.TryGetValue(key, out object existing))
                {
                    if (ReferenceEquals(existing, value)) return this;
                    var copy = new System.Collections.Generic.Dictionary<object, object>(_map, ReferenceEqualityComparerImpl.Instance);
                    if (value == null) copy.Remove(key);
                    else copy[key] = value;
                    return new DictionaryEntry(copy);
                }
                if (value == null) return this;
                var grown = new System.Collections.Generic.Dictionary<object, object>(_map, ReferenceEqualityComparerImpl.Instance);
                grown[key] = value;
                return new DictionaryEntry(grown);
            }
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
