using System;
using System.Threading;

namespace DspBridge
{
    /// <summary>
    /// One-shot hand-off slot for a main-thread dispatch (D-B4).
    ///
    /// State machine, all transitions via Interlocked.CompareExchange:
    ///   0 Open      -- queued, the main thread has not started the body yet
    ///   1 Running   -- the main thread won the race and is executing the body
    ///   2 Done      -- the body finished (Value or Error is set, Done is signalled)
    ///   3 Cancelled -- the caller timed out while the work was still Open
    ///
    /// Guarantees:
    ///   * the body runs at most once (TryBeginRun only succeeds from Open);
    ///   * a timed-out request that was still queued is cancelled, so it never runs
    ///     late ("不补刀": no second enqueue, no late side effect);
    ///   * a request that already started cannot be pre-empted; its result is dropped
    ///     by the caller because the state is no longer Open/Running when it finishes;
    ///   * Wait/Timeout wake immediately on cancel and the event is disposed by the caller.
    /// </summary>
    internal sealed class ResultBox : IDisposable
    {
        public const int Open = 0;
        public const int Running = 1;
        public const int Done = 2;
        public const int Cancelled = 3;

        private int _state;
        private string _value;
        private string _error;
        private readonly ManualResetEventSlim _done = new ManualResetEventSlim(false);

        public int State => Volatile.Read(ref _state);
        public bool IsCancelled => State == Cancelled;
        public string Value => Volatile.Read(ref _value);
        public string Error => Volatile.Read(ref _error);

        /// <summary>Runs on the main thread. Executes the action only if the box is still Open.</summary>
        public bool TryBeginRun()
        {
            return Interlocked.CompareExchange(ref _state, Running, Open) == Open;
        }

        /// <summary>Runs on the main thread. Must follow a successful <see cref="TryBeginRun"/>.</summary>
        public void Complete(string value, string error)
        {
            _value = value;
            _error = error;
            Volatile.Write(ref _state, Done);
            try { _done.Set(); } catch (ObjectDisposedException) { }
        }

        /// <summary>Executes the action once; true when this call actually ran it.</summary>
        public bool TryRun(Func<string> action)
        {
            if (!TryBeginRun()) return false;
            string value = null;
            string error = null;
            try
            {
                value = action != null ? action() : "{\"error\":\"null_action\"}";
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                Complete(value, error);
            }
            return true;
        }

        /// <summary>
        /// Called by the waiting thread after a timeout. Succeeds only while the body has
        /// not started yet; a body that already started is left to finish normally.
        /// Wakes Waiters either way (cancel wakes immediately, completion wakes when done).
        /// </summary>
        public bool TryCancel()
        {
            if (Interlocked.CompareExchange(ref _state, Cancelled, Open) == Open)
            {
                try { _done.Set(); } catch (ObjectDisposedException) { }
                return true;
            }
            return false;
        }

        public bool Wait(int timeoutMs)
        {
            try { return _done.Wait(timeoutMs); }
            catch (ObjectDisposedException) { return false; }
        }

        public void Dispose()
        {
            try { _done.Dispose(); } catch { }
        }
    }
}
