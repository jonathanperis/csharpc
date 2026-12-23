// System.Threading.Timer and System.TimeProvider: Kestrel's heartbeat and connection timeouts, the
// file watchers and Microsoft.Extensions.Hosting's shutdown timeout run on them. Timers arm the
// runtime's min-heap timer thread via a reusable CancellationTokenSource (so repeated Change calls
// reschedule in place with zero allocations or exceptions); callbacks run on the thread pool with
// the captured ExecutionContext flow, as in .NET.
#nullable disable
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace CsharpcCoreLib
{
    [Shadows("System.Threading.Timer")]
    public sealed class TimerImpl : IDisposable, IAsyncDisposable, ITimer
    {
        // .NET's limit: Timer.MaxSupportedTimeout (0xfffffffe ms). Runtime timer takes an int here.
        private const long MaxDelay = int.MaxValue;

        [DllImport("__Internal", EntryPoint = "csrt_cts_try_cancel_after")]
        private static extern int TryCancelAfter(IntPtr cts, int ms);

        private static readonly Action<object> s_scheduledFire = static s => ((TimerFire)s).Fire();
        private static readonly Action<object> s_immediateFire = static s => ((ImmediateFire)s).Fire();

        private sealed class TimerFire
        {
            private readonly TimerImpl _timer;
            private readonly CancellationTokenSource _source;
            internal TimerFire(TimerImpl timer, CancellationTokenSource source) { _timer = timer; _source = source; }
            internal void Fire() => _timer.OnScheduledFire(_source);
        }

        private sealed class ImmediateFire
        {
            private readonly TimerImpl _timer;
            private readonly int _gen;
            internal ImmediateFire(TimerImpl timer, int gen) { _timer = timer; _gen = gen; }
            internal void Fire() => _timer.OnImmediateFire(_gen);
        }

        private readonly TimerCallback _callback;
        private readonly object _state;
        private readonly object _lock = new object();
        private CancellationTokenSource _schedule;
        private object _flow;
        private int _period;
        private int _generation;
        private int _scheduleGen;
        private bool _disposed;
        private static long s_active;

        /// <summary>Timer.ActiveCount: the timers created and not disposed.</summary>
        public static long ActiveCount => Interlocked.Read(ref s_active);

        public TimerImpl(TimerCallback callback) : this(callback, null, -1L, -1L, false) => _state = this; // .NET passes the timer itself

        public TimerImpl(TimerCallback callback, object state, int dueTime, int period) : this(callback, state, (long)dueTime, period, true) { }

        public TimerImpl(TimerCallback callback, object state, uint dueTime, uint period)
            : this(callback, state, dueTime == uint.MaxValue ? -1L : dueTime, period == uint.MaxValue ? -1L : period, true) { }

        public TimerImpl(TimerCallback callback, object state, long dueTime, long period) : this(callback, state, dueTime, period, true) { }

        public TimerImpl(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
            : this(callback, state, Milliseconds(dueTime, "dueTime"), Milliseconds(period, "period"), true) { }

        private TimerImpl(TimerCallback callback, object state, long dueTime, long period, bool check)
        {
            if (callback == null) throw new ArgumentNullException("callback");
            _callback = callback;
            _state = state;
            if (check) Check(dueTime, period);
            if (dueTime != -1) Schedule(dueTime, period);
            else _period = (int)period;
            Interlocked.Increment(ref s_active);
        }

        private static long Milliseconds(TimeSpan time, string paramName)
        {
            long ms = (long)time.TotalMilliseconds;
            ArgumentOutOfRangeException.ThrowIfLessThan(ms, -1L, paramName); // .NET 11's checks and messages
            ArgumentOutOfRangeException.ThrowIfGreaterThan(ms, 0xfffffffeL, paramName);
            return ms;
        }

        private static void Check(long dueTime, long period)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(dueTime, -1L, "dueTime");
            ArgumentOutOfRangeException.ThrowIfLessThan(period, -1L, "period");
            ArgumentOutOfRangeException.ThrowIfGreaterThan(dueTime, 0xfffffffeL, "dueTime");
            ArgumentOutOfRangeException.ThrowIfGreaterThan(period, 0xfffffffeL, "period");
            if (dueTime > MaxDelay || period > MaxDelay)
                throw new NotSupportedException("Timer intervals longer than Int32.MaxValue milliseconds are not supported by csharpc yet.");
        }

        public bool Change(int dueTime, int period) => Change((long)dueTime, period);

        public bool Change(uint dueTime, uint period) =>
            Change(dueTime == uint.MaxValue ? -1L : dueTime, period == uint.MaxValue ? -1L : period);

        public bool Change(TimeSpan dueTime, TimeSpan period) => Change(Milliseconds(dueTime, "dueTime"), Milliseconds(period, "period"));

        public bool Change(long dueTime, long period)
        {
            Check(dueTime, period);
            return Schedule(dueTime, period);
        }

        private bool Schedule(long dueTime, long period)
        {
            lock (_lock)
            {
                if (_disposed) return false; // as .NET: changing a disposed timer does nothing
                int gen = ++_generation;
                _period = (int)period;
                _flow = ExecutionFlow.CaptureObject();
                if (dueTime == -1)
                {
                    if (_schedule != null && !_schedule.IsCancellationRequested) _schedule.CancelAfter(Timeout.Infinite);
                    return true;
                }
                if (dueTime == 0)
                {
                    if (_schedule != null && !_schedule.IsCancellationRequested) _schedule.CancelAfter(Timeout.Infinite);
                    ThreadPoolImpl.QueueStateFlow(s_immediateFire, new ImmediateFire(this, gen));
                    return true;
                }
                ArmLocked((int)dueTime, gen);
                return true;
            }
        }

        private void ArmLocked(int delayMs, int gen)
        {
            CancellationTokenSource schedule = _schedule;
            if (schedule != null && TryCancelAfter(CoreIntrinsics.ObjectToPointer(schedule), delayMs) != 0)
            {
                _scheduleGen = gen;
                return;
            }
            schedule = new CancellationTokenSource();
            _schedule = schedule;
            _scheduleGen = gen;
            schedule.Token.Register(s_scheduledFire, new TimerFire(this, schedule));
            schedule.CancelAfter(delayMs);
        }

        private void OnScheduledFire(CancellationTokenSource source)
        {
            int gen, period;
            object flow;
            lock (_lock)
            {
                if (_disposed || !ReferenceEquals(_schedule, source) || _scheduleGen != _generation) return;
                gen = _generation;
                period = _period;
                flow = _flow;
                _schedule = null;
            }
            source.Dispose();
            InvokeAndRearm(gen, period, flow);
        }

        private void OnImmediateFire(int gen)
        {
            int period;
            object flow;
            lock (_lock)
            {
                if (_disposed || _generation != gen) return;
                period = _period;
                flow = _flow;
            }
            InvokeAndRearm(gen, period, flow);
        }

        // An exception escaping a callback is unhandled on the pool thread, as in .NET.
        // Report directly here so a delayed callback fired through a CancellationTokenSource is not
        // caught and wrapped in AggregateException by CancellationRuntime.Notify.
        private void InvokeAndRearm(int gen, int period, object flow)
        {
            IntPtr saved = ExecutionFlow.RawCurrent;
            IntPtr target = flow == null ? IntPtr.Zero : CoreIntrinsics.ObjectToPointer(flow);
            if (target != saved) ExecutionFlow.RawCurrent = target;
            try
            {
                _callback(_state);
            }
            catch (Exception e)
            {
                CoreIntrinsics.UnhandledException(e);
            }
            finally
            {
                if (ExecutionFlow.RawCurrent != saved) ExecutionFlow.RawCurrent = saved;
            }
            if (period <= 0) return; // Infinite or zero: one call only
            lock (_lock)
            {
                if (!_disposed && _generation == gen) ArmLocked(period, gen);
            }
        }

        public void Dispose()
        {
            CancellationTokenSource toDispose;
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                _generation++;
                Interlocked.Decrement(ref s_active);
                toDispose = _schedule;
                _schedule = null;
                _flow = null;
            }
            toDispose?.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }
    }

    [Shadows("System.TimeProvider")]
    public abstract class TimeProviderImpl
    {
        private static TimeProviderImpl s_system;

        protected TimeProviderImpl() { }

        public static TimeProvider System => (TimeProvider)(object)(s_system ??= new SystemTimeProvider());

        public virtual DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow;

        public DateTimeOffset GetLocalNow()
        {
            DateTimeOffset utc = GetUtcNow();
            TimeZoneInfo zone = LocalTimeZone;
            if (zone == null) throw new InvalidOperationException("The operation cannot be performed when TimeProvider.LocalTimeZone is null.");
            TimeSpan offset = zone.GetUtcOffset(utc);
            if (offset.Ticks == 0) return utc;
            long localTicks = utc.Ticks + offset.Ticks;
            if ((ulong)localTicks > (ulong)DateTime.MaxValue.Ticks) localTicks = localTicks < DateTime.MinValue.Ticks ? DateTime.MinValue.Ticks : DateTime.MaxValue.Ticks;
            return new DateTimeOffset(localTicks, offset);
        }

        public virtual TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;

        public virtual long TimestampFrequency => Stopwatch.Frequency;

        public virtual long GetTimestamp() => Stopwatch.GetTimestamp();

        public TimeSpan GetElapsedTime(long startingTimestamp, long endingTimestamp)
        {
            long frequency = TimestampFrequency;
            if (frequency <= 0) throw new InvalidOperationException("The operation cannot be performed when TimeProvider.TimestampFrequency is zero or negative.");
            return new TimeSpan((long)((endingTimestamp - startingTimestamp) * ((double)TimeSpan.TicksPerSecond / frequency)));
        }

        public TimeSpan GetElapsedTime(long startingTimestamp) => GetElapsedTime(startingTimestamp, GetTimestamp());

        public virtual ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            if (callback == null) throw new ArgumentNullException("callback");
            return new Timer(callback, state, dueTime, period);
        }

        private sealed class SystemTimeProvider : TimeProviderImpl
        {
        }
    }
}
