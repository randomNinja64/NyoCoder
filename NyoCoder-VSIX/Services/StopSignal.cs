using System;
using System.Collections.Generic;

namespace NyoCoder
{
    /// <summary>
    /// A chat's Stop flag, plus abort actions for whatever its run is blocked on (an HTTP
    /// request, a curl or tool process). Polling the flag alone can't end a call that is
    /// waiting, so Stop also runs these actions to end it at once. Each chat has its own
    /// (see <see cref="ChatContext"/>). Only code on that chat's conversation thread (inside
    /// <see cref="RunScope"/>) registers, so background work such as indexing is never aborted.
    /// </summary>
    internal sealed class StopSignal
    {
        [ThreadStatic] private static StopSignal _onRunThread;

        private readonly object _lock = new object();
        private readonly List<Action> _aborts = new List<Action>();
        private volatile bool _requested;

        public bool Requested
        {
            get { return _requested; }
        }

        /// <summary>Sets the flag and aborts whatever the run is blocked on.</summary>
        public void Request()
        {
            Action[] aborts;
            lock (_lock)
            {
                if (_requested)
                    return;
                _requested = true;
                aborts = _aborts.ToArray();
            }
            foreach (Action abort in aborts)
            {
                try { abort(); } catch { }
            }
        }

        public void Reset()
        {
            _requested = false;
        }

        /// <summary>Marks the current thread as this chat's conversation thread until disposed.</summary>
        public IDisposable RunScope()
        {
            StopSignal previous = _onRunThread;
            _onRunThread = this;
            return new Scope(() => _onRunThread = previous);
        }

        /// <summary>
        /// Registers <paramref name="abort"/> with the Stop of the chat whose conversation
        /// thread this is, until disposed. Runs it at once if Stop was already requested.
        /// Off a conversation thread it does nothing.
        /// </summary>
        public static IDisposable OnStop(Action abort)
        {
            StopSignal signal = _onRunThread;
            if (signal == null)
                return new Scope(null);
            return signal.Register(abort);
        }

        internal IDisposable Register(Action abort)
        {
            lock (_lock)
            {
                if (!_requested)
                {
                    _aborts.Add(abort);
                    return new Scope(() => { lock (_lock) _aborts.Remove(abort); });
                }
            }
            try { abort(); } catch { }
            return new Scope(null);
        }

        private sealed class Scope : IDisposable
        {
            private Action _onDispose;

            public Scope(Action onDispose)
            {
                _onDispose = onDispose;
            }

            public void Dispose()
            {
                Action onDispose = _onDispose;
                _onDispose = null;
                if (onDispose != null)
                    onDispose();
            }
        }
    }
}
