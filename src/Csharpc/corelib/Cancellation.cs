// CancellationToken.Register / UnsafeRegister and CancellationTokenRegistration, over the C runtime's
// CancellationTokenSource (src/runtime/async.c; a CancellationToken is its source pointer, default ==
// null). A registration is a CancellationCallbackNode the source keeps in its callback list next to
// the runtime's own entries (Task.Delay tasks, linked sources). Cancel runs them here, newest first
// as .NET does, with .NET's exception handling: Cancel() / Cancel(false) runs every callback and then
// throws an AggregateException of what they threw; Cancel(true) lets the first exception propagate
// and leaves the remaining callbacks unrun.
#nullable disable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace CsharpcCoreLib
{
    internal sealed class CancellationCallbackNode
    {
        internal object Source;
        internal Action Plain;
        internal Action<object> WithState;
        internal Action<object, CancellationToken> WithToken;
        internal object State;
        internal object Flow;
        internal bool RestoreFlow;

        internal static CancellationCallbackNode WithFlow(CancellationCallbackNode node)
        {
            if (!ExecutionContextImpl.IsFlowSuppressed())
            {
                node.Flow = ExecutionFlow.CaptureObject();
                node.RestoreFlow = true;
            }
            return node;
        }

        internal void Invoke()
        {
            if (!RestoreFlow)
            {
                InvokeCore();
                return;
            }
            IntPtr saved = ExecutionFlow.RawCurrent;
            IntPtr desired = Flow == null ? IntPtr.Zero : CoreIntrinsics.ObjectToPointer(Flow);
            if (desired != saved) ExecutionFlow.RawCurrent = desired;
            try { InvokeCore(); }
            finally { if (ExecutionFlow.RawCurrent != saved) ExecutionFlow.RawCurrent = saved; }
        }

        private void InvokeCore()
        {
            if (Plain != null) Plain();
            else if (WithState != null) WithState(State);
            else WithToken(State, CoreIntrinsics.SourceToken(Source));
        }
    }

    internal static class CancellationRuntime
    {
        /// <summary>
        /// new CancellationTokenSource(TimeSpan) / CancelAfter(TimeSpan): .NET's range check ("delay", -1 to
        /// Timer.MaxSupportedTimeout ms).
        /// </summary>
        internal static long ValidateDelayMilliseconds(TimeSpan delay)
        {
            long totalMilliseconds = (long)delay.TotalMilliseconds;
            if (totalMilliseconds < -1 || totalMilliseconds > 0xFFFFFFFE) throw new ArgumentOutOfRangeException("delay");
            return totalMilliseconds;
        }

        /// <summary>
        /// new CancellationTokenSource(TimeSpan) / CancelAfter(TimeSpan) on the system timer: delays beyond
        /// int.MaxValue ms (~24.8 days) are not supported yet.
        /// </summary>
        internal static int DelayMilliseconds(TimeSpan delay)
        {
            long totalMilliseconds = ValidateDelayMilliseconds(delay);
            if (totalMilliseconds > int.MaxValue)
                throw new NotSupportedException("Delay beyond Int32.MaxValue milliseconds is not supported by csharpc yet.");
            return (int)totalMilliseconds;
        }

        internal static void CancelAfter(object source, TimeSpan delay)
        {
            long totalMilliseconds = ValidateDelayMilliseconds(delay);
            if (CoreIntrinsics.csrt_cts_has_custom_timer(source))
            {
                CoreIntrinsics.csrt_cts_cancel_after_custom(source, totalMilliseconds);
                return;
            }
            if (totalMilliseconds > int.MaxValue)
                throw new NotSupportedException("Delay beyond Int32.MaxValue milliseconds is not supported by csharpc yet.");
            CoreIntrinsics.csrt_cts_cancel_after(source, (int)totalMilliseconds);
        }

        private sealed class CustomCtsTimerState
        {
            internal ITimer Timer;
        }

        private static class CustomTimerStore
        {
            internal static readonly ConditionalWeakTable<object, CustomCtsTimerState> Table = new ConditionalWeakTable<object, CustomCtsTimerState>();
            internal static readonly TimerCallback Callback = static state => CoreIntrinsics.csrt_cts_cancel(state);
        }

        internal static CancellationTokenSource CreateWithTimeProvider(TimeSpan delay, TimeProvider timeProvider)
        {
            if (timeProvider == null) throw new ArgumentNullException("timeProvider");
            long totalMilliseconds = ValidateDelayMilliseconds(delay);
            if (ReferenceEquals(timeProvider, TimeProvider.System))
            {
                if (totalMilliseconds > int.MaxValue)
                    throw new NotSupportedException("Delay beyond Int32.MaxValue milliseconds is not supported by csharpc yet.");
                return CoreIntrinsics.csrt_cts_new_after((int)totalMilliseconds);
            }
            CancellationTokenSource source = CoreIntrinsics.csrt_cts_new();
            if (totalMilliseconds == 0)
            {
                CoreIntrinsics.csrt_cts_init_after(source, 0);
                return source;
            }
            AttachCustomTimer(source, delay, timeProvider);
            return source;
        }

        internal static void InitWithTimeProvider(object source, TimeSpan delay, TimeProvider timeProvider)
        {
            if (timeProvider == null) throw new ArgumentNullException("timeProvider");
            long totalMilliseconds = ValidateDelayMilliseconds(delay);
            if (ReferenceEquals(timeProvider, TimeProvider.System))
            {
                if (totalMilliseconds > int.MaxValue)
                    throw new NotSupportedException("Delay beyond Int32.MaxValue milliseconds is not supported by csharpc yet.");
                CoreIntrinsics.csrt_cts_init_after(source, (int)totalMilliseconds);
                return;
            }
            if (totalMilliseconds == 0)
            {
                CoreIntrinsics.csrt_cts_init_after(source, 0);
                return;
            }
            AttachCustomTimer(source, delay, timeProvider);
        }

        private static void AttachCustomTimer(object source, TimeSpan delay, TimeProvider timeProvider)
        {
            var state = new CustomCtsTimerState();
            CustomTimerStore.Table.Add(source, state);
            CoreIntrinsics.csrt_cts_mark_custom_timer(source);
            ITimer timer;
            try
            {
                timer = timeProvider.CreateTimer(CustomTimerStore.Callback, source, delay, Timeout.InfiniteTimeSpan);
            }
            catch
            {
                CustomTimerStore.Table.Remove(source);
                CoreIntrinsics.csrt_cts_clear_custom_timer(source);
                throw;
            }
            Interlocked.CompareExchange(ref state.Timer, timer, null);
            if (CoreIntrinsics.csrt_cts_is_disposed(source))
                Interlocked.Exchange(ref state.Timer, null)?.Dispose();
        }

        /// <summary>
        /// Disposes the custom TimeProvider timer for a CancellationTokenSource once canceled or disposed.
        /// Keeps the table entry so a timer returned after a synchronous fire in CreateTimer is still
        /// disposed when CancellationTokenSource.Dispose() runs.
        /// </summary>
        [RuntimeExport("csrt_cts_custom_dispose", "csrt_cts_mark_custom_timer")]
        public static void CustomDispose(object source)
        {
            if (CustomTimerStore.Table.TryGetValue(source, out CustomCtsTimerState state))
                Interlocked.Exchange(ref state.Timer, null)?.Dispose();
        }

        [RuntimeExport("csrt_cts_custom_cancel_after", "csrt_cts_mark_custom_timer")]
        public static void CustomCancelAfter(object source, long millisecondsDelay)
        {
            if (CustomTimerStore.Table.TryGetValue(source, out CustomCtsTimerState state))
            {
                ITimer timer = Volatile.Read(ref state.Timer);
                if (timer != null)
                    timer.Change(millisecondsDelay == -1 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(millisecondsDelay), Timeout.InfiniteTimeSpan);
            }
        }

        internal static CancellationTokenRegistrationImpl Register(object source, CancellationCallbackNode node)
        {
            node.Source = source;
            switch (CoreIntrinsics.csrt_cts_register_node(source, node))
            {
                case 0: return new CancellationTokenRegistrationImpl(node);
                case 1: node.Invoke(); return default; // canceled already: runs now, on this thread
                default: return default;               // the source was disposed: .NET drops the callback
            }
        }

        /// <summary>
        /// Runs the callbacks of a source that was just canceled (the C runtime's csrt_cts_notify in
        /// programs that register callbacks; its fallback only knows the runtime's own entries).
        /// </summary>
        private struct NotifyFrame
        {
            public object Source;
            public List<Exception> Exceptions;
            public int ThrowOnFirst;
        }

        [RuntimeExport("csrt_cts_notify", "csrt_cts_register_node")]
        public static void Notify(object source, int throwOnFirstException)
        {
            // Keep per-source exception lists on an explicit heap stack so linked-CTS nesting
            // produces the same AggregateException wrapping as recursive Notify without overflowing
            // the native stack on deep chains.
            List<Exception> currentExceptions = null;
            object current = source;
            int currentThrowOnFirst = throwOnFirstException;
            Stack<NotifyFrame> stack = null;
            while (true)
            {
                bool pushedChild = false;
                try
                {
                    object entry;
                    while ((entry = CoreIntrinsics.csrt_cts_next_callback(current)) != null)
                    {
                        try
                        {
                            switch (CoreIntrinsics.csrt_cts_entry_kind(entry))
                            {
                                case 1: CoreIntrinsics.csrt_cts_cancel_delay(entry); break;
                                // A linked source: .NET's callback is NotifyCancellation(throwOnFirstException: false).
                                case 2:
                                    if (CoreIntrinsics.csrt_cts_transition(entry))
                                    {
                                        (stack ??= new Stack<NotifyFrame>()).Push(new NotifyFrame
                                        {
                                            Source = current,
                                            Exceptions = currentExceptions,
                                            ThrowOnFirst = currentThrowOnFirst,
                                        });
                                        current = entry;
                                        currentExceptions = null;
                                        currentThrowOnFirst = 0;
                                        pushedChild = true;
                                    }
                                    break;
                                default: ((CancellationCallbackNode)entry).Invoke(); break;
                            }
                        }
                        catch (Exception e) when (currentThrowOnFirst == 0)
                        {
                            (currentExceptions ??= new List<Exception>()).Add(e);
                        }
                        if (pushedChild) break;
                    }
                }
                catch
                {
                    CoreIntrinsics.csrt_cts_callbacks_done(current);
                    if (stack != null)
                    {
                        while (stack.Count > 0)
                            CoreIntrinsics.csrt_cts_callbacks_done(stack.Pop().Source);
                    }
                    throw;
                }
                if (pushedChild) continue;
                CoreIntrinsics.csrt_cts_callbacks_done(current);
                if (stack == null || stack.Count == 0) break;
                AggregateException childAgg = currentExceptions != null ? new AggregateException(currentExceptions) : null;
                NotifyFrame parent = stack.Pop();
                current = parent.Source;
                currentExceptions = parent.Exceptions;
                currentThrowOnFirst = parent.ThrowOnFirst;
                if (childAgg != null)
                {
                    if (currentThrowOnFirst == 0)
                        (currentExceptions ??= new List<Exception>()).Add(childAgg);
                    else
                    {
                        CoreIntrinsics.csrt_cts_callbacks_done(current);
                        while (stack.Count > 0)
                            CoreIntrinsics.csrt_cts_callbacks_done(stack.Pop().Source);
                        throw childAgg;
                    }
                }
            }
            if (currentExceptions != null) throw new AggregateException(currentExceptions);
        }

        internal static Exception CallbackNull() => new ArgumentNullException("callback");
    }

    [Shadows("System.Threading.CancellationTokenRegistration")]
    public readonly struct CancellationTokenRegistrationImpl : IDisposable, IAsyncDisposable
    {
        private readonly CancellationCallbackNode _node;

        internal CancellationTokenRegistrationImpl(CancellationCallbackNode node) { _node = node; }

        public CancellationToken Token => _node != null ? CoreIntrinsics.SourceToken(_node.Source) : default(CancellationToken);

        /// <summary>Unregisters; a callback already running on another thread is waited for, as in .NET.</summary>
        public void Dispose()
        {
            CancellationCallbackNode node = _node;
            if (node != null && !CoreIntrinsics.csrt_cts_unregister(node.Source, node))
                CoreIntrinsics.csrt_cts_wait_for_callback(node.Source, node);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return new ValueTask(Task.CompletedTask);
        }

        public bool Unregister() => _node != null && CoreIntrinsics.csrt_cts_unregister(_node.Source, _node);

        public bool Equals(CancellationTokenRegistrationImpl other) => _node == other._node;
        public override bool Equals(object obj) => obj is CancellationTokenRegistrationImpl other && other._node == _node;
        public override int GetHashCode() => _node != null ? _node.GetHashCode() : 0;
        public static bool operator ==(CancellationTokenRegistrationImpl left, CancellationTokenRegistrationImpl right) => left._node == right._node;
        public static bool operator !=(CancellationTokenRegistrationImpl left, CancellationTokenRegistrationImpl right) => left._node != right._node;
    }

    [ShadowMembers("System.Threading.CancellationToken")]
    internal static class CancellationTokenMembers
    {
        // Equals(object) / GetHashCode (#96; a token is its source): what a boxed token's table and token.Equals((object)other) call.
        [ShadowInstance]
        public static bool Equals(CancellationToken token, object other) => other is CancellationToken t && token == t;

        // Equals(CancellationToken): also what a boxed token's IEquatable<CancellationToken> slot calls (#96).
        [ShadowInstance]
        public static bool Equals(CancellationToken token, CancellationToken other) => token == other;

        [ShadowInstance]
        public static int GetHashCode(CancellationToken token) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(CoreIntrinsics.TokenSource(token));

        // Register captures ExecutionFlow unless flow is suppressed; UnsafeRegister never captures or clears it.
        [ShadowInstance]
        public static CancellationTokenRegistrationImpl Register(CancellationToken token, Action callback)
        {
            if (callback == null) throw CancellationRuntime.CallbackNull();
            object source = CoreIntrinsics.TokenSource(token);
            if (source == null) return default;
            return CancellationRuntime.Register(source, CancellationCallbackNode.WithFlow(new CancellationCallbackNode { Plain = callback }));
        }

        // useSynchronizationContext: the callback runs through the context current now (its Send), as in .NET.
        [ShadowInstance]
        public static CancellationTokenRegistrationImpl Register(CancellationToken token, Action callback, bool useSynchronizationContext)
        {
            if (callback == null) throw CancellationRuntime.CallbackNull();
            object source = CoreIntrinsics.TokenSource(token);
            if (source == null) return default;
            SynchronizationContext context = useSynchronizationContext ? SynchronizationContextImpl.CurrentCustom : null;
            Action target = context == null ? callback : () => context.Send(static s => ((Action)s)(), callback);
            return CancellationRuntime.Register(source, CancellationCallbackNode.WithFlow(new CancellationCallbackNode { Plain = target }));
        }

        [ShadowInstance]
        public static CancellationTokenRegistrationImpl Register(CancellationToken token, Action<object> callback, object state)
        {
            if (callback == null) throw CancellationRuntime.CallbackNull();
            object source = CoreIntrinsics.TokenSource(token);
            if (source == null) return default;
            return CancellationRuntime.Register(source, CancellationCallbackNode.WithFlow(new CancellationCallbackNode { WithState = callback, State = state }));
        }

        [ShadowInstance]
        public static CancellationTokenRegistrationImpl Register(CancellationToken token, Action<object> callback, object state, bool useSynchronizationContext)
        {
            if (callback == null) throw CancellationRuntime.CallbackNull();
            object source = CoreIntrinsics.TokenSource(token);
            if (source == null) return default;
            SynchronizationContext context = useSynchronizationContext ? SynchronizationContextImpl.CurrentCustom : null;
            if (context == null) return CancellationRuntime.Register(source, CancellationCallbackNode.WithFlow(new CancellationCallbackNode { WithState = callback, State = state }));
            return CancellationRuntime.Register(source, CancellationCallbackNode.WithFlow(new CancellationCallbackNode { Plain = () => context.Send(s => callback(s), state) }));
        }

        [ShadowInstance]
        public static CancellationTokenRegistrationImpl Register(CancellationToken token, Action<object, CancellationToken> callback, object state)
        {
            if (callback == null) throw CancellationRuntime.CallbackNull();
            object source = CoreIntrinsics.TokenSource(token);
            if (source == null) return default;
            return CancellationRuntime.Register(source, CancellationCallbackNode.WithFlow(new CancellationCallbackNode { WithToken = callback, State = state }));
        }

        [ShadowInstance]
        public static CancellationTokenRegistrationImpl UnsafeRegister(CancellationToken token, Action<object> callback, object state)
        {
            if (callback == null) throw CancellationRuntime.CallbackNull();
            object source = CoreIntrinsics.TokenSource(token);
            if (source == null) return default;
            return CancellationRuntime.Register(source, new CancellationCallbackNode { WithState = callback, State = state });
        }

        [ShadowInstance]
        public static CancellationTokenRegistrationImpl UnsafeRegister(CancellationToken token, Action<object, CancellationToken> callback, object state)
        {
            if (callback == null) throw CancellationRuntime.CallbackNull();
            object source = CoreIntrinsics.TokenSource(token);
            if (source == null) return default;
            return CancellationRuntime.Register(source, new CancellationCallbackNode { WithToken = callback, State = state });
        }
    }

    [ShadowMembers("System.Threading.CancellationTokenSource")]
    internal static class CancellationTokenSourceMembers
    {
        public static CancellationTokenSource CreateLinkedTokenSource(CancellationToken token)
        {
            CancellationTokenSource source = new CancellationTokenSource();
            CoreIntrinsics.csrt_cts_link(source, token);
            return source;
        }

        public static CancellationTokenSource CreateLinkedTokenSource(CancellationToken[] tokens)
        {
            if (tokens == null) throw new ArgumentNullException("tokens");
            return CreateLinkedTokenSource(new ReadOnlySpan<CancellationToken>(tokens));
        }

        public static CancellationTokenSource CreateLinkedTokenSource(ReadOnlySpan<CancellationToken> tokens)
        {
            if (tokens.Length == 0) throw new ArgumentException("No tokens were supplied.");
            CancellationTokenSource source = new CancellationTokenSource();
            for (int i = 0; i < tokens.Length; i++) CoreIntrinsics.csrt_cts_link(source, tokens[i]);
            return source;
        }

        /// <summary>.NET runs the callbacks on the thread pool; the returned task ends with them.</summary>
        [ShadowInstance]
        public static Task CancelAsync(CancellationTokenSource source)
        {
            object self = CoreIntrinsics.csrt_cts_token(source); // ObjectDisposedException once disposed
            if (!CoreIntrinsics.csrt_cts_transition(self)) return Task.CompletedTask;
            return Task.Run(() => CancellationRuntime.Notify(self, 0));
        }
    }
}
