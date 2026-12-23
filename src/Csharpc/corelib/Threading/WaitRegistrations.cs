// ThreadPool.RegisterWaitForSingleObject and RegisteredWaitHandle, and WaitHandle.SafeWaitHandle's OS handle.
//
// A registration holds a reference on the wait handle (taken by the registering call, so a closed handle throws there), released once:
// when a once-only wait is over, or by Unregister. A handle disposed meanwhile stays usable until then, as .NET's SafeWaitHandle (#570).
// A registration is one background thread that waits on the handle's runtime event with the timeout and queues the callback to the
// thread pool each time the wait ends; Unregister ends that wait and returns once the thread left it. .NET multiplexes registrations
// over a few wait threads (on Windows, NativeAOT's are the Windows thread pool's, whose Unregister and reference lifetime differ:
// CSHARPC_TARGET_WINDOWS below); the observable behaviour is the same: the callback runs on a pool thread with timedOut, a periodic
// registration keeps waiting after it, Unregister stops it and signals the optional wait handle once no callback is running.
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
        /// <summary>Ends the registration's wait: the runtime reads (and csrt_event_cancel_wait sets) the first field.</summary>
        private sealed class CancelWord { internal volatile int Canceled; }

        private readonly WaitOrTimerCallback _callback;
        private readonly object _state;
        private readonly int _timeout;
        private readonly bool _executeOnlyOnce;
        private readonly object _lock = new object();
        private readonly CancelWord _cancel = new CancelWord();
        private object _hold;                 // the handle a reference is held on; null: an object without a valid one, or released
        private object _event;                // the runtime event it waits on
#if !CSHARPC_TARGET_WINDOWS
        private long _deadline;               // MutexWaits: when the wait times out (Environment.TickCount64)
#endif
        private bool _ended;                  // the wait is over: nothing waits any more and the reference is released
        private bool _unregisterCalled;
        private int _running;                 // callbacks queued or running
        private object _unregisterSignal;     // held (not on Windows), and set once the wait is over and the last callback has finished after Unregister

        internal RegisteredWaitHandleImpl(WaitOrTimerCallback callback, object state, int timeout, bool executeOnlyOnce)
        {
            _callback = callback;
            _state = state;
            _timeout = timeout;
            _executeOnlyOnce = executeOnlyOnce;
        }

        /// <summary>The value of an object's invalid handle: -1, or the 0 a program's own SafeWaitHandle may have.</summary>
        private static nint InvalidHandleValue(WaitHandle waitObject)
        {
            object safe = CoreIntrinsics.csrt_wait_handle_safe(waitObject);
            return safe == null ? -1 : ((SafeWaitHandle)safe).DangerousGetHandle();
        }

        internal void Start(WaitHandle waitObject)
        {
            _hold = CoreIntrinsics.csrt_event_hold(waitObject);
            try
            {
                bool named = false;
                if (_hold != null)
                {
                    named = CoreIntrinsics.csrt_event_named(_hold);
                    _event = CoreIntrinsics.csrt_event_state(_hold);
                }
#if CSHARPC_TARGET_WINDOWS
                // NativeAOT's registered waits are the Windows thread pool's: registering a mutex there ends the process.
                if (_hold != null && (named || CoreIntrinsics.csrt_event_state_kind(_event) == 4))
                    throw new NotSupportedException("ThreadPool.RegisterWaitForSingleObject on a Mutex is not supported by csharpc on Windows: the Windows thread pool can't wait on one.");
                // An invalid handle's value, -1, is the process itself there: the wait times out, or lasts. (Zero is no wait at all.)
                bool never = _hold == null && InvalidHandleValue(waitObject) == 0;
                _event ??= CoreIntrinsics.csrt_event_new(0, 0, 1);
                var thread = new Thread(never ? WaitNever : Wait);
#else
                MutexWaits.Registered();
                if (_hold != null && !named && CoreIntrinsics.csrt_event_state_kind(_event) == 4)
                {
                    RestartTimeout();
                    MutexWaits.Add(this);
                    return;
                }
                var thread = new Thread(_hold == null ? WaitInvalid : named ? WaitNamed : Wait);
#endif
                thread.IsBackground = true;
                thread.Start();
            }
            catch
            {
#if !CSHARPC_TARGET_WINDOWS
                MutexWaits.Ended();
#endif
                ReleaseHold();
                throw;
            }
        }

        private void ReleaseHold()
        {
            object hold = _hold;
            _hold = null;
            if (hold != null) CoreIntrinsics.csrt_event_release(hold);
        }

#if !CSHARPC_TARGET_WINDOWS

        // What ends the process in .NET (unhandled, on the wait thread) ends it here too: an object whose handle is invalid, and a named
        // mutex, which its wait thread can't wait on together with its other handles.
        private static void WaitInvalid() => throw new InvalidOperationException("The handle is invalid.");

        private static void WaitNamed() => throw new PlatformNotSupportedException("Wait operations on multiple wait handles including a named synchronization primitive are not supported on this platform.");

#endif
#if CSHARPC_TARGET_WINDOWS
        private void WaitNever()
        {
            CoreIntrinsics.csrt_event_wait_state(_event, -1, _cancel);
            End();
        }
#endif

        private void Wait()
        {
            // A wait that was satisfied runs its callback whatever Unregister does meanwhile: its signal is never lost.
            while (_cancel.Canceled == 0)
            {
                int result = CoreIntrinsics.csrt_event_wait_state(_event, _timeout, _cancel);
                if (result == 2 || !Complete(result == 0)) break;
            }
            End();
        }

        private static readonly WaitCallback s_runSignaled = static s => ((RegisteredWaitHandleImpl)s).RunCallback(false);
        private static readonly WaitCallback s_runTimedOut = static s => ((RegisteredWaitHandleImpl)s).RunCallback(true);

        /// <summary>The wait was satisfied or timed out: queues the callback. Is there another wait to do?</summary>
        private bool Complete(bool timedOut)
        {
            lock (_lock)
            {
                if (timedOut && _cancel.Canceled != 0) return false;
                _running++;
            }
            ThreadPool.QueueUserWorkItem(timedOut ? s_runTimedOut : s_runSignaled, this);
            return !_executeOnlyOnce;
        }

#if CSHARPC_TARGET_WINDOWS
        /// <summary>The wait is over. The reference is given back by Unregister, or by the finalizer.</summary>
        private void End()
        {
            lock (_lock)
            {
                _ended = true;
                Monitor.PulseAll(_lock);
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
                lock (_lock)
                {
                    _running--;
                    Monitor.PulseAll(_lock);
                }
            }
        }

        public bool Unregister(WaitHandle waitObject)
        {
            lock (_lock)
            {
                if (_unregisterCalled) return false;
                _unregisterCalled = true;
                if (!_ended) CoreIntrinsics.csrt_event_cancel_wait(_event, _cancel);
                while (!_ended) Monitor.Wait(_lock);
                if (waitObject != null) _unregisterSignal = CoreIntrinsics.csrt_event_handle(waitObject);
                if (waitObject != null && _unregisterSignal == null && InvalidHandleValue(waitObject) != 0)
                    Finish();
                else
                    ThreadPool.QueueUserWorkItem(static registration => ((RegisteredWaitHandleImpl)registration).FinishAndSignal(), this);
            }
            return true;
        }

        /// <summary>Waits for the callbacks (the lock is held; waiting lets it go) and gives the reference back.</summary>
        private void Finish()
        {
            while (_running != 0) Monitor.Wait(_lock);
            ReleaseHold();
            GC.SuppressFinalize(this);
        }

        // The object to signal isn't referenced meanwhile: one closed by now throws here, unhandled, as in .NET. What SetEvent fails for
        // (a mutex, a semaphore) it ignores.
        private void FinishAndSignal()
        {
            lock (_lock) Finish();
            object signal = _unregisterSignal;
            if (signal == null) return;
            CoreIntrinsics.csrt_event_hold_handle(signal);
            try
            {
                object state = CoreIntrinsics.csrt_event_state(signal);
                if (CoreIntrinsics.csrt_event_state_kind(state) <= 1) CoreIntrinsics.csrt_event_state_set(state);
            }
            finally
            {
                CoreIntrinsics.csrt_event_release(signal);
            }
        }

        /// <summary>A registration whose wait is over (the wait thread keeps it alive until then) and that nobody unregistered.</summary>
        ~RegisteredWaitHandleImpl()
        {
            if (!_unregisterCalled) ReleaseHold();
        }
    }
#else
        /// <summary>The wait is over: gives its reference back and, when Unregister waits for it, lets it go on.</summary>
        private void End()
        {
            MutexWaits.Ended();
            CoreIntrinsics.csrt_event_release(_hold);
            object signal;
            lock (_lock)
            {
                _ended = true;
                _hold = null;
                _event = null;
                signal = TakeSignal();
                Monitor.PulseAll(_lock);
            }
            if (signal != null) Signal(signal);
        }

        private void RunCallback(bool timedOut)
        {
            try
            {
                _callback(_state, timedOut);
            }
            finally
            {
                object signal;
                lock (_lock)
                {
                    _running--;
                    signal = TakeSignal();
                    Monitor.PulseAll(_lock);
                }
                if (signal != null) Signal(signal);
            }
        }

        private object TakeSignal()
        {
            if (!_ended || _running != 0) return null;
            object signal = _unregisterSignal;
            _unregisterSignal = null;
            return signal;
        }

        private static void Signal(object handle)
        {
            try
            {
                // .NET sets an event whatever the object is: a mutex or a semaphore is not one.
                object state = CoreIntrinsics.csrt_event_state(handle);
                if (CoreIntrinsics.csrt_event_state_kind(state) > 1) throw new InvalidOperationException("The handle is invalid.");
                CoreIntrinsics.csrt_event_state_set(state);
            }
            finally
            {
                CoreIntrinsics.csrt_event_release(handle);
            }
        }

        public bool Unregister(WaitHandle waitObject)
        {
            bool blocking = false;
            object signal;
            lock (_lock)
            {
                if (_unregisterCalled) return false;
                _unregisterCalled = true;
                if (waitObject != null)
                {
                    // A closed one throws, with the wait going on and later calls returning false, as in .NET.
                    _unregisterSignal = CoreIntrinsics.csrt_event_hold(waitObject);
                    blocking = _unregisterSignal == null && InvalidHandleValue(waitObject) != 0; // an invalid handle (-1): wait for the callbacks
                }
                signal = TakeSignal();
                if (!_ended)
                {
                    if (_event != null) CoreIntrinsics.csrt_event_cancel_wait(_event, _cancel);
                    while (!_ended) Monitor.Wait(_lock);
                }
                if (blocking)
                    while (_running != 0) Monitor.Wait(_lock);
            }
            if (signal == null) return true;
            try
            {
                Signal(signal);
            }
            catch
            {
                // .NET's rollback releases the reference Signal gave back already, which closes the program's handle.
                CoreIntrinsics.csrt_event_release(signal);
                throw;
            }
            return true;
        }

        private void RestartTimeout() => _deadline = Environment.TickCount64 + _timeout;

        /// <summary>
        /// Registered waits on mutexes: one thread serves them all, since the thread that waits acquires them and owns them from then on,
        /// as .NET's wait thread does (a later registration on the same mutex is satisfied at once; other threads don't get it). It
        /// polls: the runtime has no multi-object wait. Idle for 20 seconds without any registration, it exits, like .NET's, and
        /// the mutexes it owns are abandoned.
        /// </summary>
        private static class MutexWaits
        {
            private const int IdleTimeout = 20000;
            private static readonly object s_lock = new object();
            private static readonly List<RegisteredWaitHandleImpl> s_waits = new List<RegisteredWaitHandleImpl>();
            private static bool s_started;
            private static int s_registered; // registrations of every kind

            public static void Registered() => Interlocked.Increment(ref s_registered);
            public static void Ended() => Interlocked.Decrement(ref s_registered);

            public static void Add(RegisteredWaitHandleImpl wait)
            {
                lock (s_lock)
                {
                    if (!s_started)
                    {
                        var thread = new Thread(Run);
                        thread.IsBackground = true;
                        thread.Start();
                        s_started = true;
                    }
                    s_waits.Add(wait);
                    Monitor.Pulse(s_lock);
                }
            }

            private static void Run()
            {
                var ended = new List<RegisteredWaitHandleImpl>();
                for (int rounds = 0; ; rounds++)
                {
                    lock (s_lock)
                    {
                        while (s_waits.Count == 0)
                        {
                            rounds = 0;
                            if (Monitor.Wait(s_lock, IdleTimeout) || s_waits.Count != 0 || s_registered != 0) continue;
                            s_started = false;
                            return;
                        }
                        int write = 0;
                        for (int read = 0; read < s_waits.Count; read++)
                        {
                            RegisteredWaitHandleImpl wait = s_waits[read];
                            if (!Poll(wait)) ended.Add(wait);
                            else s_waits[write++] = wait;
                        }
                        if (write < s_waits.Count) s_waits.RemoveRange(write, s_waits.Count - write);
                    }
                    foreach (RegisteredWaitHandleImpl wait in ended) wait.End();
                    ended.Clear();
                    Thread.Sleep(rounds < 100 ? 1 : 4);
                }
            }

            /// <summary>One attempt: does the registration go on waiting?</summary>
            private static bool Poll(RegisteredWaitHandleImpl wait)
            {
                if (wait._cancel.Canceled != 0) return false;
                bool signaled;
                try { signaled = CoreIntrinsics.csrt_event_wait_state(wait._event, 0, null) == 1; }
                catch (AbandonedMutexException) { signaled = true; }
                if (!signaled && (wait._timeout < 0 || Environment.TickCount64 < wait._deadline)) return true;
                if (!wait.Complete(!signaled)) return false;
                wait.RestartTimeout();
                return true;
            }
        }
    }

#endif

    [ShadowMembers("System.Threading.ThreadPool")]
    internal static class ThreadPoolWaits
    {
        public static RegisteredWaitHandle RegisterWaitForSingleObject(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, int millisecondsTimeOutInterval, bool executeOnlyOnce)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(millisecondsTimeOutInterval, -1);
            return Register(waitObject, callBack, state, millisecondsTimeOutInterval, executeOnlyOnce);
        }

        public static RegisteredWaitHandle RegisterWaitForSingleObject(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, uint millisecondsTimeOutInterval, bool executeOnlyOnce)
        {
            if (millisecondsTimeOutInterval > int.MaxValue && millisecondsTimeOutInterval != uint.MaxValue)
                throw new ArgumentOutOfRangeException("millisecondsTimeOutInterval", "Argument must be less than or equal to 2^31 - 1 milliseconds.");
            return Register(waitObject, callBack, state, (int)millisecondsTimeOutInterval, executeOnlyOnce);
        }

        public static RegisteredWaitHandle RegisterWaitForSingleObject(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, long millisecondsTimeOutInterval, bool executeOnlyOnce)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(millisecondsTimeOutInterval, -1L);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(millisecondsTimeOutInterval, (long)int.MaxValue);
            return Register(waitObject, callBack, state, (int)millisecondsTimeOutInterval, executeOnlyOnce);
        }

        public static RegisteredWaitHandle RegisterWaitForSingleObject(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, TimeSpan timeout, bool executeOnlyOnce)
        {
            long milliseconds = (long)timeout.TotalMilliseconds;
            ArgumentOutOfRangeException.ThrowIfLessThan(milliseconds, -1L, "timeout");
            ArgumentOutOfRangeException.ThrowIfGreaterThan(milliseconds, (long)int.MaxValue, "timeout");
            return Register(waitObject, callBack, state, (int)milliseconds, executeOnlyOnce);
        }

        public static RegisteredWaitHandle UnsafeRegisterWaitForSingleObject(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, int millisecondsTimeOutInterval, bool executeOnlyOnce) =>
            RegisterWaitForSingleObject(waitObject, callBack, state, millisecondsTimeOutInterval, executeOnlyOnce);

        public static RegisteredWaitHandle UnsafeRegisterWaitForSingleObject(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, uint millisecondsTimeOutInterval, bool executeOnlyOnce) =>
            RegisterWaitForSingleObject(waitObject, callBack, state, millisecondsTimeOutInterval, executeOnlyOnce);

        public static RegisteredWaitHandle UnsafeRegisterWaitForSingleObject(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, long millisecondsTimeOutInterval, bool executeOnlyOnce) =>
            RegisterWaitForSingleObject(waitObject, callBack, state, millisecondsTimeOutInterval, executeOnlyOnce);

        public static RegisteredWaitHandle UnsafeRegisterWaitForSingleObject(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, TimeSpan timeout, bool executeOnlyOnce) =>
            RegisterWaitForSingleObject(waitObject, callBack, state, timeout, executeOnlyOnce);

        private static RegisteredWaitHandle Register(WaitHandle waitObject, WaitOrTimerCallback callBack, object state, int timeout, bool executeOnlyOnce)
        {
            if (waitObject == null) throw new ArgumentNullException("waitObject");
            if (callBack == null) throw new ArgumentNullException("callBack");
            var registration = new RegisteredWaitHandleImpl(callBack, state, timeout, executeOnlyOnce);
            registration.Start(waitObject);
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
#if CSHARPC_TARGET_WINDOWS
        internal WaitHandleBridge.OsWaitBridge _osBridge;
#endif

        public SafeWaitHandleImpl() : base(true) { }

        public SafeWaitHandleImpl(IntPtr existingHandle, bool ownsHandle) : base(ownsHandle) => SetHandle(existingHandle);

#if CSHARPC_TARGET_WINDOWS
        // Stops the OS wait bridge only once the handle is disposed and no wait/P/Invoke reference remains besides the bridge's own.
        internal void OnSingleRefDisposed() => _osBridge?.Stop(wait: true);
#endif

        protected override bool ReleaseHandle()
        {
            if (_event != null) CoreIntrinsics.csrt_event_close(_event);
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
        [DllImport("kernel32")] private static extern uint WaitForMultipleObjects(uint count, IntPtr* handles, int waitAll, uint milliseconds);

        /// <summary>
        /// Bridges a Win32 OS waitable handle (e.g. ProcessWaitHandle wrapping a child process handle) into a runtime
        /// ManualResetEvent so WaitOne, WaitAny/WaitAll, and ThreadPool.RegisterWaitForSingleObject work on it.
        /// Holds a SafeHandle reference until WaitForMultipleObjects returns so CloseHandle cannot race with the wait.
        /// </summary>
        internal sealed class OsWaitBridge
        {
            private readonly object _lock = new object();
            private readonly SafeWaitHandle _safe;
            private readonly ManualResetEvent _mre;
            private readonly IntPtr _os;
            private readonly IntPtr _stop;
            private Thread _thread;
            private bool _closed;
            private bool _finished;
            private volatile bool _hasRef = true;
            private volatile bool _signaled;

            public OsWaitBridge(SafeWaitHandle safe, ManualResetEvent mre, IntPtr os, IntPtr stop)
            {
                _safe = safe;
                _mre = mre;
                _os = os;
                _stop = stop;
            }

            public bool HasRef => _hasRef;

            public void SetThread(Thread thread) => _thread = thread;

            public void Run()
            {
                try
                {
                    IntPtr* handles = stackalloc IntPtr[2];
                    handles[0] = _os;
                    handles[1] = _stop;
                    uint wait = WaitForMultipleObjects(2, handles, 0, 0xFFFFFFFF);
                    if (wait == 0 || wait == 0x80)
                    {
                        _signaled = true;
                        try { _mre.Set(); }
                        catch (ObjectDisposedException) { }
                    }
                    else
                    {
                        uint poll = WaitForSingleObject(_os, 0);
                        if (poll == 0 || poll == 0x80)
                        {
                            _signaled = true;
                            try { _mre.Set(); }
                            catch (ObjectDisposedException) { }
                        }
                    }
                }
                finally
                {
                    lock (_lock)
                    {
                        _closed = true;
                        CloseHandle(_stop);
                    }
                    // Release before clearing _hasRef so TryAddRefIfActive cannot resurrect a handle whose sole ref was the bridge.
                    _safe.DangerousRelease();
                    _hasRef = false;
                    lock (_lock)
                    {
                        _finished = true;
                        Monitor.PulseAll(_lock);
                    }
                }
            }

            public bool Poll()
            {
                if (_signaled) return true;
                var impl = (SafeWaitHandleImpl)(object)_safe;
                if (!impl.TryAddRefIfActive(_hasRef)) return _signaled;
                try
                {
                    uint poll = WaitForSingleObject(_os, 0);
                    if (poll != 0 && poll != 0x80) return _signaled;
                    _signaled = true;
                    try { _mre.Set(); }
                    catch (ObjectDisposedException) { }
                    return true;
                }
                finally
                {
                    _safe.DangerousRelease();
                }
            }

            public void Stop(bool wait)
            {
                lock (_lock)
                {
                    if (!_closed) SetEvent(_stop);
                    if (!wait || ReferenceEquals(Thread.CurrentThread, _thread)) return;
                    while (!_finished) Monitor.Wait(_lock);
                }
            }
        }

        /// <summary>
        /// Attaches a runtime ManualResetEvent to a foreign Win32 SafeWaitHandle (new SafeWaitHandle(osHandle, ownsHandle)).
        /// Returns null when the OS handle is closed (invalid=false) or invalid (invalid=true).
        /// </summary>
        private static object AttachOsHandle(SafeWaitHandle value, out bool invalid)
        {
            invalid = false;
            var impl = (SafeWaitHandleImpl)(object)value;
            lock (s_lock)
            {
                if (impl._event != null) return impl._event;
                if (value.IsClosed) return null;
                bool added = false;
                try { value.DangerousAddRef(ref added); }
                catch (ObjectDisposedException) { return null; }

                s_handles ??= new ConditionalWeakTable<object, SafeWaitHandle>();
                IntPtr os = value.DangerousGetHandle();
                uint poll = WaitForSingleObject(os, 0);
                if (poll == 0 || poll == 0x80)
                {
                    var signaled = new ManualResetEvent(true);
                    impl._event = signaled;
                    s_handles.Add(signaled, value);
                    CoreIntrinsics.csrt_event_migrate(signaled, 0);
                    value.DangerousRelease();
                    return signaled;
                }
                if (poll == 0xFFFFFFFF)
                {
                    value.DangerousRelease();
                    invalid = true;
                    return null;
                }

                IntPtr stop = CreateEventW(null, 1, 0, null);
                if (stop == IntPtr.Zero)
                {
                    value.DangerousRelease();
                    throw new OutOfMemoryException("CreateEvent failed (error " + Marshal.GetLastPInvokeError() + ").");
                }
                ManualResetEvent mre = null;
                OsWaitBridge bridge;
                try
                {
                    mre = new ManualResetEvent(false);
                    bridge = new OsWaitBridge(value, mre, os, stop);
                    var thread = new Thread(bridge.Run);
                    thread.IsBackground = true;
                    bridge.SetThread(thread);
                    impl._event = mre;
                    impl._osBridge = bridge;
                    s_handles.Add(mre, value);
                    CoreIntrinsics.csrt_event_migrate(mre, 0);
                    thread.Start();
                }
                catch
                {
                    impl._event = null;
                    impl._osBridge = null;
                    if (mre != null) s_handles.Remove(mre);
                    CloseHandle(stop);
                    value.DangerousRelease();
                    throw;
                }
                // If Dispose raced between DangerousAddRef and publishing _osBridge, wake the bridge without waiting under s_lock.
                if (impl.IsSingleRefDisposed) bridge.Stop(wait: false);
                return mre;
            }
        }

        private sealed class Bridge
        {
            // Store the raw weak slot rather than WeakReference<WaitHandle>: WaitHandle is an opaque runtime handle,
            // so WeakReference<T>.TryGetTarget's (T) cast triggers CSLLVM0001 on Windows.
            private readonly IntPtr _handleSlot;
            private readonly IntPtr _os;
            private volatile bool _stop;
            // Both Run() and Stop() hold a reference so _os is closed only after Run exits and Stop finishes SetEvent(_os).
            private int _refs = 2;

            public Bridge(WaitHandle handle, IntPtr os) { _handleSlot = WeakSlots.Alloc(handle, this); _os = os; }

            public void Run()
            {
                try
                {
                    // The OS event is auto-reset: one wake-up per signal. Keep waiting until Stop() even if the WaitHandle was collected.
                    while (!_stop)
                    {
                        uint r = WaitForSingleObject(_os, 0xFFFFFFFF);
                        if (_stop || r != 0) break;
                        object target = WeakSlots.Target(_handleSlot);
                        if (target != null)
                        {
                            try { CoreIntrinsics.ReinterpretAs<EventWaitHandle>(target).Set(); }
                            catch (ObjectDisposedException) { }
                        }
                    }
                }
                finally
                {
                    if (Interlocked.Decrement(ref _refs) == 0) CloseHandle(_os);
                }
            }

            public void Stop()
            {
                _stop = true;
                SetEvent(_os);
                if (Interlocked.Decrement(ref _refs) == 0) CloseHandle(_os);
            }
        }

        /// <summary>A runtime event's SafeWaitHandle: an operating-system event bridged to it (called under s_lock).</summary>
        private static SafeWaitHandle Create(WaitHandle handle, nint state, out IntPtr directOsEvent)
        {
            directOsEvent = IntPtr.Zero;
            if (state != 0 && !CoreIntrinsics.csrt_event_named(handle))
            {
                int kind = CoreIntrinsics.csrt_event_state_kind(CoreIntrinsics.csrt_event_state(handle));
                if (kind == 0 || kind == 1)
                {
                    // ManualResetEvent (0) and AutoResetEvent (1) back directly onto a matching Win32 event so
                    // kernel resets/signals (e.g. OVERLAPPED.hEvent in ReadFile) stay authoritative without a bridge thread.
                    IntPtr direct = CreateEventW(null, kind == 0 ? 1 : 0, 0, null);
                    if (direct == IntPtr.Zero) throw new OutOfMemoryException("CreateEvent failed (error " + Marshal.GetLastPInvokeError() + ").");
                    directOsEvent = direct;
                    return new SafeWaitHandle(direct, true);
                }
            }
            s_bridges ??= new Dictionary<IntPtr, Bridge>();
            IntPtr os = CreateEventW(null, 0, 0, null);
            if (os == IntPtr.Zero) throw new OutOfMemoryException("CreateEvent failed (error " + Marshal.GetLastPInvokeError() + ").");
            var bridge = new Bridge(handle, os);
            try
            {
                var thread = new Thread(bridge.Run);
                thread.IsBackground = true;
                thread.Start();
            }
            catch
            {
                CloseHandle(os);
                throw;
            }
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
        private static SafeWaitHandle Create(WaitHandle handle, nint state, out IntPtr directOsEvent)
        {
            directOsEvent = IntPtr.Zero;
            return new SafeWaitHandle(state != 0 ? state : new IntPtr(-1), true);
        }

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
                var safe = Create(handle, state, out IntPtr directOsEvent);
                ((SafeWaitHandleImpl)(object)safe)._event = handle;
                // It takes over the references waits and registrations hold on the event ("Handle references", threads.c).
                int holds = 0;
                for (int off; (off = CoreIntrinsics.csrt_event_migrate(handle, holds)) != 0; holds += off)
                {
                    bool added = false;
                    for (int i = 0; i < off; i++) safe.DangerousAddRef(ref added);
                    for (int i = off; i < 0; i++) safe.DangerousRelease();
                }
                s_handles.Add(handle, safe);
                if (directOsEvent != IntPtr.Zero) CoreIntrinsics.csrt_event_attach_os(handle, directOsEvent);
                // The handle of an event that was already disposed is a disposed one, as .NET keeps it: closed unless something holds it.
                if (state == 0 || CoreIntrinsics.csrt_event_disposing(handle)) safe.Dispose();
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
            if (CoreIntrinsics.csrt_event_named(handle) && !CoreIntrinsics.csrt_wait_handle_is_alias(handle))
                throw new NotSupportedException("Replacing the SafeWaitHandle of a named mutex is not supported by csharpc yet.");
            if (value == null) { CoreIntrinsics.csrt_wait_handle_set(handle, null, null, false); return; }
            object target = ((SafeWaitHandleImpl)(object)value)._event;
            if (ReferenceEquals(target, handle) && !CoreIntrinsics.csrt_wait_handle_is_alias(handle)) return; // its own handle: nothing changes
            if (target == null)
            {
                if (value.IsInvalid) { CoreIntrinsics.csrt_wait_handle_set(handle, value, null, true); return; }
#if CSHARPC_TARGET_WINDOWS
                target = AttachOsHandle(value, out bool invalid);
                if (target == null) { CoreIntrinsics.csrt_wait_handle_set(handle, value, null, invalid); return; }
#else
                throw new NotSupportedException("A SafeWaitHandle that was not obtained from a WaitHandle (new SafeWaitHandle(handle, ownsHandle)) is not supported by csharpc yet.");
#endif
            }
            CoreIntrinsics.csrt_wait_handle_set(handle, value, target, false);
        }

        private static SafeWaitHandle Existing(object handle)
        {
            lock (s_lock)
            {
                return s_handles != null && s_handles.TryGetValue(handle, out SafeWaitHandle safe) ? safe : null;
            }
        }

        // Called by the runtime for an event whose SafeWaitHandle was made (HANDLE_SAFE, threads.c): its references are that object's.
        [RuntimeExport("csrt_wait_handle_dispose_safe", "csrt_event_migrate")]
        public static void DisposeRuntime(object handle) => Existing(handle)?.Dispose();

        [RuntimeExport("csrt_wait_handle_release_safe", "csrt_event_migrate")]
        public static void ReleaseRuntime(object handle) => Existing(handle)?.DangerousRelease(); // (none: a finalizer's, the handle gone with it)

        [RuntimeExport("csrt_wait_handle_hold_safe", "csrt_event_migrate")]
        public static bool HoldRuntime(object handle)
        {
            SafeWaitHandle safe = Existing(handle);
            if (safe == null || safe.IsClosed) return false;
#if CSHARPC_TARGET_WINDOWS
            var impl = (SafeWaitHandleImpl)(object)safe;
            return impl.TryAddRefIfActive(impl._osBridge?.HasRef == true);
#else
            bool added = false;
            try { safe.DangerousAddRef(ref added); }
            catch (ObjectDisposedException) { } // closed meanwhile
            return added;
#endif
        }

#if CSHARPC_TARGET_WINDOWS
        /// <summary>
        /// Non-blocking fallback check for an OS-bridged handle (e.g. ProcessWaitHandle) before a wait returns timed-out,
        /// so WaitForExit(0) / WaitOne(0) sees a process exit even before the background bridge thread calls _mre.Set().
        /// </summary>
        [RuntimeExport("csrt_wait_handle_poll_safe", "csrt_event_migrate")]
        public static bool PollOsHandle(object handle)
        {
            SafeWaitHandle safe = Existing(handle);
            return safe != null && ((SafeWaitHandleImpl)(object)safe)._osBridge is OsWaitBridge bridge && bridge.Poll();
        }
#endif

        /// <summary>Called by the runtime: WaitHandle.Dispose(bool)'s `_waitHandle?.Close()` for an alias.</summary>
        [RuntimeExport("csrt_safe_wait_handle_close", "csrt_wait_handle_dispose")]
        [RuntimeExport("csrt_safe_wait_handle_close", "csrt_wait_handle_dispose_bool")]
        [RuntimeExport("csrt_safe_wait_handle_close", "csrt_wait_handle_dispose_bool_virtual")]
        public static void CloseSafe(object safe) => ((SafeWaitHandle)safe).Close();
    }
}
