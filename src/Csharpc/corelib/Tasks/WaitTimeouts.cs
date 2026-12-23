// Wait(TimeSpan) of the runtime's wait handles (ManualResetEventSlim, events: FunctionCodeGen.Threading.cs):
// the timeout in milliseconds, checked as .NET checks it.
#nullable disable
using System;

namespace CsharpcCoreLib
{
    internal static class WaitTimeouts
    {
        internal const long MaxTimerMilliseconds = 0xFFFFFFFEL;

        /// <summary>WaitHandle.WaitOne(int) and CountdownEvent.Wait(int): below -1 is an error, not an infinite wait.</summary>
        public static int Milliseconds(int millisecondsTimeout)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(millisecondsTimeout, -1);
            return millisecondsTimeout;
        }

        /// <summary>Monitor.Wait(object, int[, bool]): .NET checks obj before millisecondsTimeout.</summary>
        public static int MonitorWaitMilliseconds(object obj, int millisecondsTimeout)
        {
            ArgumentNullException.ThrowIfNull(obj);
            ArgumentOutOfRangeException.ThrowIfLessThan(millisecondsTimeout, -1);
            return millisecondsTimeout;
        }

        /// <summary>Monitor.Enter/TryEnter(..., ref bool lockTaken): lockTaken must start false.</summary>
        public static void CheckLockTaken(bool lockTaken)
        {
            if (lockTaken) throw new ArgumentException("Argument must be initialized to false", "lockTaken");
        }

        public static long TimerMilliseconds(TimeSpan time, string paramName)
        {
            long ms = (long)time.TotalMilliseconds;
            ArgumentOutOfRangeException.ThrowIfLessThan(ms, -1L, paramName);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(ms, MaxTimerMilliseconds, paramName);
            return ms;
        }

        /// <summary>Task.Wait/WaitAll/WaitAny(TimeSpan): .NET throws the default ArgumentOutOfRangeException("timeout") message.</summary>
        public static int TaskTimeoutMilliseconds(TimeSpan timeout)
        {
            long totalMilliseconds = (long)timeout.TotalMilliseconds;
            if (totalMilliseconds < -1 || totalMilliseconds > int.MaxValue) throw new ArgumentOutOfRangeException("timeout");
            return (int)totalMilliseconds;
        }

        public static int TimeoutMilliseconds(TimeSpan timeout)
        {
            long totalMilliseconds = (long)timeout.TotalMilliseconds;
            ArgumentOutOfRangeException.ThrowIfLessThan(totalMilliseconds, -1, "timeout");
            ArgumentOutOfRangeException.ThrowIfGreaterThan(totalMilliseconds, int.MaxValue, "timeout");
            return (int)totalMilliseconds;
        }
    }
}
