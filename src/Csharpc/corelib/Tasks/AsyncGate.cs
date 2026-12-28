// What .NET's streams wait on with SemaphoreSlim(1, 1).WaitAsync to run one async operation at a time,
// in order (Stream's async semaphore in BufferedStream, CryptoStream's): csharpc's SemaphoreSlim has no
// WaitAsync yet.
#nullable disable
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CsharpcCoreLib
{
    internal sealed class AsyncGate
    {
        private sealed class Waiter
        {
            public readonly TaskCompletionSource Source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly CancellationToken Token;
            public CancellationTokenRegistration Registration;

            public Waiter(CancellationToken token) => Token = token;
        }

        private readonly object _lock = new object();
        private readonly Queue<Waiter> _waiters = new Queue<Waiter>();
        private bool _held;

        public Task WaitAsync(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
            Waiter waiter;
            lock (_lock)
            {
                if (!_held)
                {
                    _held = true;
                    return Task.CompletedTask;
                }
                waiter = new Waiter(cancellationToken);
                _waiters.Enqueue(waiter);
            }
            if (cancellationToken.CanBeCanceled)
            {
                var reg = cancellationToken.Register(
                    static state =>
                    {
                        var w = (Waiter)state;
                        w.Source.TrySetCanceled(w.Token);
                    },
                    waiter);
                waiter.Registration = reg;
                if (waiter.Source.Task.IsCompleted)
                    reg.Dispose();
            }
            return waiter.Source.Task;
        }

        public void Release()
        {
            while (true)
            {
                Waiter next = null;
                lock (_lock)
                {
                    if (_waiters.Count > 0) next = _waiters.Dequeue();
                    else { _held = false; return; }
                }
                next.Registration.Dispose();
                if (next.Source.TrySetResult()) return;
            }
        }
    }
}
