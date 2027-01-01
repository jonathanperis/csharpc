// WaitHandle.WaitAny / WaitAll and CancellationToken.WaitHandle, over the runtime's events (a WaitHandle is a
// csrt event: src/runtime/threads.c). The argument checks, messages and results are .NET's
// (WaitHandle.cs, release/11.0): the lowest signaled index for WaitAny, WaitTimeout (258) on timeout,
// WaitAll takes every handle or none. On threaded targets a blocking wait registers a multi-waiter node on
// each distinct EventSync so any handle signal wakes it directly; WASI and fallback paths use the slice loop
// (WaitAny over several handles is what BlockingCollection.AddToAny/TakeFromAny and a token's WaitHandle use).
#nullable disable
using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.Threading.WaitHandle")]
    internal static class WaitHandleMembers
    {
        private const int MaxWaitHandles = 64;
        private const int WaitTimeout = 0x102;

        // The runtime event behind a handle: manual 0, auto 1, semaphore 2, countdown 3, mutex 4 (threads.c). A wait takes
        // (resets, or decrements) an auto-reset event and a semaphore, and acquires a mutex, which a failed WaitAll must give back.
        private static bool IsConsumed(WaitHandle handle) => CoreIntrinsics.csrt_event_kind(handle) is 1 or 2 or 4;
        private static void Restore(WaitHandle handle)
        {
            int kind = CoreIntrinsics.csrt_event_kind(handle);
            try { CoreIntrinsics.csrt_event_set(handle, 1); }
            catch (SemaphoreFullException) when (kind == 2) { }
        }
        private static bool IsConsumedState(object state) => CoreIntrinsics.csrt_event_state_kind(state) is 1 or 2 or 4;
        private static void RestoreState(object state)
        {
            int kind = CoreIntrinsics.csrt_event_state_kind(state);
            try { CoreIntrinsics.csrt_event_state_restore(state); }
            catch (SemaphoreFullException) when (kind == 2) { }
        }

        public static int WaitAny(WaitHandle[] waitHandles) => WaitAnyCore(waitHandles, Timeout.Infinite);
        public static int WaitAny(WaitHandle[] waitHandles, int millisecondsTimeout) => WaitAnyCore(waitHandles, CheckTimeout(millisecondsTimeout));
        public static int WaitAny(WaitHandle[] waitHandles, TimeSpan timeout) => WaitAnyCore(waitHandles, ToTimeoutMilliseconds(timeout));
        public static int WaitAny(WaitHandle[] waitHandles, int millisecondsTimeout, bool exitContext) => WaitAnyCore(waitHandles, CheckTimeout(millisecondsTimeout));
        public static int WaitAny(WaitHandle[] waitHandles, TimeSpan timeout, bool exitContext) => WaitAnyCore(waitHandles, ToTimeoutMilliseconds(timeout));

        public static bool WaitAll(WaitHandle[] waitHandles) => WaitAllCore(waitHandles, Timeout.Infinite);
        public static bool WaitAll(WaitHandle[] waitHandles, int millisecondsTimeout) => WaitAllCore(waitHandles, CheckTimeout(millisecondsTimeout));
        public static bool WaitAll(WaitHandle[] waitHandles, TimeSpan timeout) => WaitAllCore(waitHandles, WaitTimeouts.TimeoutMilliseconds(timeout));
        public static bool WaitAll(WaitHandle[] waitHandles, int millisecondsTimeout, bool exitContext) => WaitAllCore(waitHandles, WaitTimeouts.Milliseconds(millisecondsTimeout));
        public static bool WaitAll(WaitHandle[] waitHandles, TimeSpan timeout, bool exitContext) => WaitAllCore(waitHandles, WaitTimeouts.TimeoutMilliseconds(timeout));

        private static int CheckTimeout(int millisecondsTimeout) => WaitTimeouts.Milliseconds(millisecondsTimeout);

        private static int ToTimeoutMilliseconds(TimeSpan timeout) => WaitTimeouts.TimeoutMilliseconds(timeout);

        private static void Validate(WaitHandle[] waitHandles, bool checkForDuplicates)
        {
            ArgumentNullException.ThrowIfNull(waitHandles);
            if (waitHandles.Length == 0) throw new ArgumentException("Waithandle array may not be empty.", "waitHandles");
            if (waitHandles.Length > MaxWaitHandles) throw new NotSupportedException("The number of WaitHandles must be less than or equal to 64.");
            for (int i = 0; i < waitHandles.Length; i++)
                if (waitHandles[i] == null) throw new ArgumentNullException("waitHandles[" + i + "]", "At least one element in the specified array was null.");
#if !CSHARPC_TARGET_WINDOWS
            // As on Unix in .NET: a named mutex can be waited on alone, not together with other handles.
            if (waitHandles.Length > 1)
                for (int i = 0; i < waitHandles.Length; i++)
                    if (CoreIntrinsics.csrt_event_named(waitHandles[i]))
                        throw new PlatformNotSupportedException("Wait operations on multiple wait handles including a named synchronization primitive are not supported on this platform.");
#endif
            if (checkForDuplicates)
                for (int i = 1; i < waitHandles.Length; i++)
                    for (int j = 0; j < i; j++)
                        if (ReferenceEquals(waitHandles[i], waitHandles[j]) || SameHandle(waitHandles[i], waitHandles[j]))
                            throw new DuplicateWaitObjectException("waitHandles[" + i + "]");
        }

        // .NET compares the handles: two objects sharing one SafeWaitHandle (#552) are the same wait object.
        private static bool SameHandle(WaitHandle a, WaitHandle b)
        {
            nint state = CoreIntrinsics.csrt_wait_handle_identity(a);
            return state != 0 && state == CoreIntrinsics.csrt_wait_handle_identity(b);
        }

        // How long one blocking slice lasts: short at first (a signal usually follows soon), then longer.
        private static int Slice(int rounds) => rounds < 100 ? 1 : 4;

        // .NET takes a reference on every handle first: a closed one throws even when another is signaled.
        private static void CheckOpen(WaitHandle[] waitHandles)
        {
            foreach (WaitHandle handle in waitHandles) CoreIntrinsics.csrt_event_kind(handle);
        }

        // A wait that blocks holds a reference on every handle, as in .NET: one disposed meanwhile can still be signaled (#570).
        private static object[] Hold(WaitHandle[] waitHandles)
        {
            var held = new object[waitHandles.Length];
            int i = 0;
            try
            {
                for (; i < held.Length; i++) held[i] = CoreIntrinsics.csrt_event_hold(waitHandles[i]);
            }
            catch
            {
                Release(held);
                throw;
            }
            return held;
        }

        private static void Release(object[] held)
        {
            foreach (object handle in held)
                if (handle != null) CoreIntrinsics.csrt_event_release(handle);
        }

        // Resolves each held handle to its captured state snapshot so waiting, re-checking, and consuming
        // stay on the handles captured under Hold even if WaitHandle.SafeWaitHandle is replaced mid-wait.
        private static object[] States(WaitHandle[] waitHandles, object[] held)
        {
            var states = new object[held.Length];
            for (int i = 0; i < held.Length; i++)
            {
                if (held[i] == null)
                {
                    CoreIntrinsics.csrt_event_kind(waitHandles[i]);
                    throw new InvalidOperationException("The handle is invalid.");
                }
                states[i] = CoreIntrinsics.csrt_event_state(held[i]);
            }
            return states;
        }

        private static int WaitAnyCore(WaitHandle[] waitHandles, int millisecondsTimeout)
        {
            Validate(waitHandles, false);
            CheckOpen(waitHandles);
            int found = FirstSignaled(waitHandles, 0);
            if (found >= 0) return found;
            if (millisecondsTimeout == 0) return WaitTimeout;
            object[] held = Hold(waitHandles);
            try
            {
                object[] states = States(waitHandles, held);
                found = FirstSignaledStates(waitHandles, states, 0);
                if (found >= 0) return found;
                long start = Environment.TickCount64;
                for (int rounds = 0; ; rounds++)
                {
                    int remaining = Timeout.Infinite;
                    if (millisecondsTimeout != Timeout.Infinite)
                    {
                        long left = millisecondsTimeout - (Environment.TickCount64 - start);
                        if (left <= 0)
                        {
                            found = FirstSignaledStates(waitHandles, states, 0);
                            return found >= 0 ? found : WaitTimeout;
                        }
                        remaining = (int)left;
                    }
                    int wait = CoreIntrinsics.csrt_event_wait_multi(states, states.Length, remaining);
                    if (wait == 1)
                    {
                        found = FirstSignaledStates(waitHandles, states, 0);
                        if (found >= 0) return found;
                        continue;
                    }
                    if (wait == 0)
                    {
                        found = FirstSignaledStates(waitHandles, states, 0);
                        return found >= 0 ? found : WaitTimeout;
                    }
                    int slice = Slice(rounds);
                    if (remaining != Timeout.Infinite && remaining < slice) slice = remaining;
                    if (WaitOneStateAt(waitHandles, states, 0, slice)) return 0;
                    found = FirstSignaledStates(waitHandles, states, 1);
                    if (found >= 0) return found;
                }
            }
            finally
            {
                Release(held);
            }
        }

        // A mutex acquired from an exited owner: WaitOne throws AbandonedMutexException, WaitAny names the handle that was.
        private static bool WaitOneAt(WaitHandle[] waitHandles, int index, int milliseconds)
        {
            try { return waitHandles[index].WaitOne(milliseconds); }
            catch (AbandonedMutexException) { throw new AbandonedMutexException(index, waitHandles[index]); }
        }

        private static bool WaitOneStateAt(WaitHandle[] waitHandles, object[] states, int index, int milliseconds)
        {
            try { return CoreIntrinsics.csrt_event_wait_state(states[index], milliseconds, null) == 1; }
            catch (AbandonedMutexException) { throw new AbandonedMutexException(index, waitHandles[index]); }
        }

        // WaitAll acquires every mutex, abandoned or not, and only then reports that one was.
        private static bool TakeOne(WaitHandle handle, int milliseconds, ref bool abandoned)
        {
            try { return handle.WaitOne(milliseconds); }
            catch (AbandonedMutexException) { abandoned = true; return true; }
        }

        private static bool TakeOneState(object state, int milliseconds, ref bool abandoned)
        {
            try { return CoreIntrinsics.csrt_event_wait_state(state, milliseconds, null) == 1; }
            catch (AbandonedMutexException) { abandoned = true; return true; }
        }

        /// <summary>The lowest index from `first` whose handle is signaled (an auto-reset one is consumed), else -1.</summary>
        private static int FirstSignaled(WaitHandle[] waitHandles, int first)
        {
            for (int i = first; i < waitHandles.Length; i++)
                if (WaitOneAt(waitHandles, i, 0)) return i;
            return -1;
        }

        private static int FirstSignaledStates(WaitHandle[] waitHandles, object[] states, int first)
        {
            for (int i = first; i < states.Length; i++)
                if (WaitOneStateAt(waitHandles, states, i, 0)) return i;
            return -1;
        }

        [ThreadStatic] private static object[] s_sleeper;

        private static bool WaitAllCore(WaitHandle[] waitHandles, int millisecondsTimeout)
        {
            Validate(waitHandles, true);
            CheckOpen(waitHandles);
            bool abandoned = false;
            if (TryTakeAll(waitHandles, ref abandoned)) return Finish(abandoned);
            if (millisecondsTimeout == 0) return false;
            object[] held = Hold(waitHandles);
            object[] sleeper = s_sleeper ??= new object[1];
            try
            {
                object[] states = States(waitHandles, held);
                if (TryTakeAllStates(states, ref abandoned, out int failed)) return Finish(abandoned);
                long start = Environment.TickCount64;
                for (int rounds = 0; ; rounds++)
                {
                    int remaining = Timeout.Infinite;
                    if (millisecondsTimeout != Timeout.Infinite)
                    {
                        long left = millisecondsTimeout - (Environment.TickCount64 - start);
                        if (left <= 0) return TryTakeAllStates(states, ref abandoned, out _) && Finish(abandoned);
                        remaining = (int)left;
                    }
                    // Block on the captured state that failed TryTakeAllStates without consuming it, then retry all states atomically.
                    sleeper[0] = states[failed];
                    int wait = CoreIntrinsics.csrt_event_wait_multi(sleeper, 1, remaining);
                    if (wait == -2)
                    {
                        int slice = Slice(rounds);
                        if (remaining != Timeout.Infinite && remaining < slice) slice = remaining;
                        object state = states[failed];
                        bool ignored = false;
                        // Roll back the fallback slice take without making abandonment sticky across retries.
                        if (TakeOneState(state, slice, ref ignored) && IsConsumedState(state)) RestoreState(state);
                    }
                    if (TryTakeAllStates(states, ref abandoned, out failed)) return Finish(abandoned);
                    if (wait == 0) return false;
                }
            }
            finally
            {
                sleeper[0] = null;
                Release(held);
            }
        }

        private static bool Finish(bool abandoned)
        {
            if (abandoned) throw new AbandonedMutexException();
            return true;
        }

        // All handles at once or none: check non-consumed handles first so an unset ManualResetEvent/CountdownEvent
        // never triggers a spurious Semaphore take/restore or Mutex acquire/release (clearing abandonment).
        // Reset abandoned on each full attempt so a rolled-back acquire cannot stick across retries.
        private static bool TryTakeAll(WaitHandle[] waitHandles, ref bool abandoned)
        {
            abandoned = false;
            for (int i = 0; i < waitHandles.Length; i++)
                if (!IsConsumed(waitHandles[i]) && !TakeOne(waitHandles[i], 0, ref abandoned)) return false;
            for (int i = 0; i < waitHandles.Length; i++)
            {
                if (!IsConsumed(waitHandles[i]) || TakeOne(waitHandles[i], 0, ref abandoned)) continue;
                for (int j = 0; j < i; j++)
                    if (IsConsumed(waitHandles[j])) Restore(waitHandles[j]);
                return false;
            }
            return true;
        }

        private static bool TryTakeAllStates(object[] states, ref bool abandoned, out int failed)
        {
            abandoned = false;
            for (int i = 0; i < states.Length; i++)
            {
                if (!IsConsumedState(states[i]) && !TakeOneState(states[i], 0, ref abandoned))
                {
                    failed = i;
                    return false;
                }
            }
            for (int i = 0; i < states.Length; i++)
            {
                if (!IsConsumedState(states[i]) || TakeOneState(states[i], 0, ref abandoned)) continue;
                for (int j = 0; j < i; j++)
                    if (IsConsumedState(states[j])) RestoreState(states[j]);
                failed = i;
                return false;
            }
            failed = -1;
            return true;
        }
    }

    /// <summary>CancellationToken.WaitHandle: one ManualResetEvent per source, set when it is canceled.</summary>
    internal static class CancellationWaitHandles
    {
        private sealed class Box { internal ManualResetEvent Event; }

        private static readonly ConditionalWeakTable<object, Box> s_handles = new ConditionalWeakTable<object, Box>();
        private static readonly object s_lock = new object();
        private static ManualResetEvent s_never;

        public static WaitHandle Get(CancellationToken token)
        {
            object source = CoreIntrinsics.TokenSource(token);
            if (source == null)
            {
                lock (s_lock) return s_never ??= new ManualResetEvent(false); // CancellationToken.None: never canceled
            }
            CoreIntrinsics.csrt_cts_token(CoreIntrinsics.ReinterpretAs<CancellationTokenSource>(source)); // ObjectDisposedException once disposed
            lock (s_lock)
            {
                if (s_handles.TryGetValue(source, out Box existing)) return existing.Event;
                var box = new Box { Event = new ManualResetEvent(token.IsCancellationRequested) };
                if (!token.IsCancellationRequested) token.UnsafeRegister(static state => ((Box)state).Event.Set(), box);
                s_handles.Add(source, box);
                return box.Event;
            }
        }
    }
}
