// ThreadPool.RegisterWaitForSingleObject and RegisteredWaitHandle, and WaitHandle.SafeWaitHandle's OS handle.
//
// A registration is one background thread that waits on the wait handle (a runtime event) with the timeout and
// queues the callback to the thread pool each time the wait ends; Unregister interrupts the thread, which is
// blocked in that wait. .NET multiplexes registrations over a few wait threads; the observable behaviour is the
// same: the callback runs on a pool thread with timedOut, a periodic registration keeps waiting after it,
// Unregister stops it and signals the optional wait handle once no callback is running.
//
// A runtime event has no operating-system handle. On Windows, WaitHandle.SafeWaitHandle creates a real event
// (CreateEvent, auto-reset) and a background thread that sets the runtime event whenever the OS event is
// signaled, so that native code which signals handles (RegNotifyChangeKeyValue in System.Net.Http's
// HttpWindowsProxy) reaches the managed side. Elsewhere there is no such native consumer and the property is an
// explicit NotSupportedException.
#nullable disable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace CsharpcCoreLib
{
    [Shadows("System.Threading.RegisteredWaitHandle")]
    public sealed class RegisteredWaitHandleImpl : MarshalByRefObject
    {
        private readonly WaitHandle _waitObject;
        private readonly WaitOrTimerCallback _callback;
        private readonly object _state;
        private readonly int _timeout;
        private readonly bool _executeOnlyOnce;
        private readonly object _lock = new object();
        private Thread _thread;
        private bool _unregisterCalled;
        private int _running;                 // callbacks queued or running
        private WaitHandle _unregisterSignal; // set once the last callback has finished after Unregister

        internal RegisteredWaitHandleImpl(WaitHandle waitObject, WaitOrTimerCallback callback, object state, int timeout, bool executeOnlyOnce)
        {
            _waitObject = waitObject;
            _callback = callback;
            _state = state;
            _timeout = timeout;
            _executeOnlyOnce = executeOnlyOnce;
        }

        internal void Start()
        {
            _thread = new Thread(Wait);
            _thread.IsBackground = true;
            _thread.Start();
        }

        private void Wait()
        {
            try
            {
                while (true)
                {
                    bool signaled = _waitObject.WaitOne(_timeout);
                    lock (_lock)
                    {
                        if (_unregisterCalled) return;
                        _running++;
                    }
                    bool timedOut = !signaled;
                    ThreadPool.QueueUserWorkItem(_ => RunCallback(timedOut));
                    if (_executeOnlyOnce) return;
                }
            }
            catch (ThreadInterruptedException)
            {
                // Unregister: this registration is over.
            }
        }

        private void RunCallback(bool timedOut)
        {
            try
            {
                _callback(_state, timedOut);
            }
            finally
            {
                SignalIfDone(decrement: true);
            }
        }

        private void SignalIfDone(bool decrement)
        {
            WaitHandle signal = null;
            lock (_lock)
            {
                if (decrement) _running--;
                if (_unregisterCalled && _running == 0)
                {
                    signal = _unregisterSignal;
                    _unregisterSignal = null;
                }
            }
            if (signal != null) SignalHandle(signal);
        }

        // The runtime's events are all one kind of object: Set is a runtime call whatever the declared type.
        private static void SignalHandle(WaitHandle handle) => CoreIntrinsics.ReinterpretAs<EventWaitHandle>(handle).Set();

        public bool Unregister(WaitHandle waitObject)
        {
            Thread thread;
            lock (_lock)
            {
                if (_unregisterCalled) return false;
                _unregisterCalled = true;
                _unregisterSignal = waitObject;
                thread = _thread;
            }
            // The waiting thread is blocked in WaitOne: interrupting it ends the registration.
            if (thread != null && thread != Thread.CurrentThread) thread.Interrupt();
            SignalIfDone(decrement: false);
            return true;
        }
    }

    [ShadowMembers("System.Threading.ThreadPool")]
    internal static class ThreadPoolWaits
    {
        public static RegisteredWaitHandle RegisterWaitForSingleObject(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, int millisecondsTimeOutInterval, bool executeOnlyOnce) =>
            Register(waitObject, callBack, state, millisecondsTimeOutInterval, executeOnlyOnce, "millisecondsTimeOutInterval");

        public static RegisteredWaitHandle RegisterWaitForSingleObject(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, uint millisecondsTimeOutInterval, bool executeOnlyOnce) =>
            Register(waitObject, callBack, state, millisecondsTimeOutInterval == uint.MaxValue ? -1 : checked((int)millisecondsTimeOutInterval), executeOnlyOnce, "millisecondsTimeOutInterval");

        public static RegisteredWaitHandle RegisterWaitForSingleObject(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, long millisecondsTimeOutInterval, bool executeOnlyOnce)
        {
            if (millisecondsTimeOutInterval < -1) throw new ArgumentOutOfRangeException("millisecondsTimeOutInterval", "Number must be either non-negative and less than or equal to Int32.MaxValue or -1.");
            return Register(waitObject, callBack, state, millisecondsTimeOutInterval > int.MaxValue ? int.MaxValue : (int)millisecondsTimeOutInterval, executeOnlyOnce, "millisecondsTimeOutInterval");
        }

        public static RegisteredWaitHandle RegisterWaitForSingleObject(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, TimeSpan timeout, bool executeOnlyOnce)
        {
            long milliseconds = (long)timeout.TotalMilliseconds;
            if (milliseconds < -1) throw new ArgumentOutOfRangeException("timeout", "Number must be either non-negative and less than or equal to Int32.MaxValue or -1.");
            if (milliseconds > int.MaxValue) throw new ArgumentOutOfRangeException("timeout", "Argument must be less than or equal to 2^31 - 1 milliseconds.");
            return Register(waitObject, callBack, state, (int)milliseconds, executeOnlyOnce, "timeout");
        }

        public static RegisteredWaitHandle UnsafeRegisterWaitForSingleObject(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, int millisecondsTimeOutInterval, bool executeOnlyOnce) =>
            RegisterWaitForSingleObject(waitObject, callBack, state, millisecondsTimeOutInterval, executeOnlyOnce);

        public static RegisteredWaitHandle UnsafeRegisterWaitForSingleObject(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, uint millisecondsTimeOutInterval, bool executeOnlyOnce) =>
            RegisterWaitForSingleObject(waitObject, callBack, state, millisecondsTimeOutInterval, executeOnlyOnce);

        public static RegisteredWaitHandle UnsafeRegisterWaitForSingleObject(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, long millisecondsTimeOutInterval, bool executeOnlyOnce) =>
            RegisterWaitForSingleObject(waitObject, callBack, state, millisecondsTimeOutInterval, executeOnlyOnce);

        public static RegisteredWaitHandle UnsafeRegisterWaitForSingleObject(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, TimeSpan timeout, bool executeOnlyOnce) =>
            RegisterWaitForSingleObject(waitObject, callBack, state, timeout, executeOnlyOnce);

        private static RegisteredWaitHandle Register(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, int timeout, bool executeOnlyOnce, string timeoutName)
        {
            if (waitObject == null) throw new ArgumentNullException("waitObject");
            if (callBack == null) throw new ArgumentNullException("callBack");
            if (timeout < -1) throw new ArgumentOutOfRangeException(timeoutName, "Number must be either non-negative and less than or equal to Int32.MaxValue or -1.");
            var registration = new RegisteredWaitHandleImpl(waitObject, callBack, state, timeout, executeOnlyOnce);
            registration.Start();
            return (RegisteredWaitHandle)(object)registration;
        }
    }

    /// <summary>
    /// A handle to a wait object (WaitHandle.SafeWaitHandle, #552): it names a runtime event (`_event`, the object a wait through any
    /// WaitHandle sharing this handle uses), and closing it closes that event: later waits, sets and resets throw
    /// ObjectDisposedException, as through a closed handle in .NET. On Windows it also wraps an operating-system event (see the top).
    /// One per runtime event (WaitHandleBridge), so two objects sharing a handle share this object, as in .NET.
    /// </summary>
    [Shadows("Microsoft.Win32.SafeHandles.SafeWaitHandle")]
    public sealed class SafeWaitHandleImpl : SafeHandleZeroOrMinusOneIsInvalidImpl
    {
        internal object _event;

        public SafeWaitHandleImpl() : base(true) { }

        public SafeWaitHandleImpl(IntPtr existingHandle, bool ownsHandle) : base(ownsHandle) => SetHandle(existingHandle);

        protected override bool ReleaseHandle()
        {
            if (_event != null) CoreIntrinsics.csrt_event_dispose(_event);
            return WaitHandleBridge.Release(handle);
        }
    }

    /// <summary>WaitHandleExtensions.GetSafeWaitHandle/SetSafeWaitHandle: the property, as .NET's are.</summary>
    [ShadowMembers("System.Threading.WaitHandleExtensions")]
    internal static class WaitHandleExtensionsMembers
    {
        public static SafeWaitHandle GetSafeWaitHandle(WaitHandle waitHandle)
        {
            ArgumentNullException.ThrowIfNull(waitHandle);
            return waitHandle.SafeWaitHandle;
        }

        public static void SetSafeWaitHandle(WaitHandle waitHandle, SafeWaitHandle value)
        {
            ArgumentNullException.ThrowIfNull(waitHandle);
            waitHandle.SafeWaitHandle = value;
        }
    }

    internal static class EventHandles
    {
        /// <summary>The runtime event kind of an EventResetMode (csrt_event_new: 0 manual-reset, 1 auto-reset).</summary>
        public static int Kind(int mode)
        {
            if (mode == 0) return 1;
            if (mode == 1) return 0;
            throw new ArgumentException("Value of flags is invalid.", "mode");
        }
    }

    internal static unsafe class WaitHandleBridge
    {
        private static readonly object s_lock = new object();
        // Keyed by object: the table's enumerator tests keys against TKey, and csharpc can't test against WaitHandle.
        private static ConditionalWeakTable<object, SafeWaitHandle> s_handles;
        private static Dictionary<IntPtr, Bridge> s_bridges;

#if CSHARPC_TARGET_WINDOWS
        [DllImport("kernel32", SetLastError = true)] private static extern IntPtr CreateEventW(void* attributes, int manualReset, int initialState, void* name);
        [DllImport("kernel32", SetLastError = true)] private static extern int SetEvent(IntPtr handle);
        [DllImport("kernel32", SetLastError = true)] private static extern int CloseHandle(IntPtr handle);
        [DllImport("kernel32")] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        private sealed class Bridge
        {
            private readonly WaitHandle _handle;
            private readonly IntPtr _os;
            private volatile bool _stop;

            public Bridge(WaitHandle handle, IntPtr os) { _handle = handle; _os = os; }

            public void Run()
            {
                // The OS event is auto-reset: one wake-up per signal.
                while (WaitForSingleObject(_os, 0xFFFFFFFF) == 0 && !_stop) CoreIntrinsics.ReinterpretAs<EventWaitHandle>(_handle).Set();
                CloseHandle(_os);
            }

            public void Stop()
            {
                _stop = true;
                SetEvent(_os); // wakes Run, which closes the event
            }
        }

        /// <summary>A runtime event's SafeWaitHandle: an operating-system event bridged to it (called under s_lock).</summary>
        private static SafeWaitHandle Create(WaitHandle handle, nint state)
        {
            s_bridges ??= new Dictionary<IntPtr, Bridge>();
            IntPtr os = CreateEventW(null, 0, 0, null);
            if (os == IntPtr.Zero) throw new OutOfMemoryException("CreateEvent failed (error " + Marshal.GetLastPInvokeError() + ").");
            var bridge = new Bridge(handle, os);
            var thread = new Thread(bridge.Run);
            thread.IsBackground = true;
            thread.Start();
            s_bridges[os] = bridge;
            return new SafeWaitHandle(os, true);
        }

        public static bool Release(IntPtr handle)
        {
            Bridge bridge = null;
            lock (s_lock)
            {
                if (s_bridges != null && s_bridges.TryGetValue(handle, out bridge)) s_bridges.Remove(handle);
            }
            if (bridge != null)
            {
                bridge.Stop();
                return true;
            }
            return CloseHandle(handle) != 0;
        }
#else
        private sealed class Bridge { }

        /// <summary>A runtime event's SafeWaitHandle: its handle value is the event's address (no operating-system object behind it).</summary>
        private static SafeWaitHandle Create(WaitHandle handle, nint state) => new SafeWaitHandle(state, true);

        public static bool Release(IntPtr handle) => true;
#endif

        /// <summary>
        /// WaitHandle.SafeWaitHandle's getter. An alias (a class deriving from WaitHandle, or a handle whose SafeWaitHandle was replaced)
        /// returns the one it holds, or, holding none, an invalid handle it keeps from then on (.NET's
        /// `_waitHandle ??= new SafeWaitHandle(InvalidHandle, false)`); a runtime event gets one SafeWaitHandle for its lifetime.
        /// </summary>
        public static SafeWaitHandle Get(WaitHandle handle)
        {
            if (handle == null) throw new NullReferenceException();
            if (CoreIntrinsics.csrt_wait_handle_is_alias(handle))
            {
                var held = (SafeWaitHandle)CoreIntrinsics.csrt_wait_handle_safe(handle);
                if (held != null) return held;
                held = new SafeWaitHandle(new IntPtr(-1), false);
                CoreIntrinsics.csrt_wait_handle_set(handle, held, null, true);
                return held;
            }
            lock (s_lock)
            {
                s_handles ??= new ConditionalWeakTable<object, SafeWaitHandle>();
                if (s_handles.TryGetValue(handle, out SafeWaitHandle existing)) return existing;
                nint state = CoreIntrinsics.csrt_wait_handle_identity(handle);
                var safe = Create(handle, state != 0 ? state : new IntPtr(-1));
                ((SafeWaitHandleImpl)(object)safe)._event = handle;
                s_handles.Add(handle, safe);
                // The handle of an event that was already disposed is a closed one, as .NET keeps it.
                if (state == 0) safe.Dispose();
                return safe;
            }
        }

        /// <summary>
        /// WaitHandle.SafeWaitHandle's setter (and SetSafeWaitHandle): the object waits on the event `value` names from now on; null
        /// leaves it without a handle (a wait throws ObjectDisposedException), an invalid handle makes waits throw "The handle is
        /// invalid.". The previous handle is not closed, as in .NET.
        /// </summary>
        public static void Set(WaitHandle handle, SafeWaitHandle value)
        {
            if (handle == null) throw new NullReferenceException();
            if (value == null) { CoreIntrinsics.csrt_wait_handle_set(handle, null, null, false); return; }
            object target = ((SafeWaitHandleImpl)(object)value)._event;
            if (ReferenceEquals(target, handle)) return; // its own handle back: nothing changes
            if (target == null)
            {
                if (value.IsInvalid) { CoreIntrinsics.csrt_wait_handle_set(handle, value, null, true); return; }
                throw new NotSupportedException("A SafeWaitHandle that was not obtained from a WaitHandle (new SafeWaitHandle(handle, ownsHandle)) is not supported by csharpc yet.");
            }
            CoreIntrinsics.csrt_wait_handle_set(handle, value, target, false);
        }

        /// <summary>Called by the runtime (WaitHandle.Dispose() of a runtime event, threads.c): close its handle, through its SafeWaitHandle if it has one.</summary>
        [RuntimeExport("csrt_wait_handle_close_runtime", "csrt_wait_handle_dispose")]
        public static void CloseRuntime(object handle)
        {
            SafeWaitHandle safe = null;
            lock (s_lock) s_handles?.TryGetValue(handle, out safe);
            if (safe != null) safe.Dispose();
            else CoreIntrinsics.csrt_event_dispose(handle);
        }

        /// <summary>Called by the runtime: WaitHandle.Dispose(bool)'s `_waitHandle?.Close()` for an alias.</summary>
        [RuntimeExport("csrt_safe_wait_handle_close", "csrt_wait_handle_dispose")]
        [RuntimeExport("csrt_safe_wait_handle_close", "csrt_wait_handle_dispose_bool")]
        [RuntimeExport("csrt_safe_wait_handle_close", "csrt_wait_handle_dispose_bool_virtual")]
        public static void CloseSafe(object safe) => ((SafeWaitHandle)safe).Close();
    }
}
