using System;
using System.Threading;

namespace NyoCoder
{
    /// <summary>
    /// What belongs to one chat and is reached from tools and services, which are static:
    /// its Stop flag, background jobs, plan, approval and question prompts, and whether it's
    /// running. The chat's conversation
    /// thread enters it for the length of a run (<see cref="Enter"/>); code on that thread
    /// then finds it through <see cref="Current"/>. Off a conversation thread, Current is null.
    /// </summary>
    internal sealed class ChatContext
    {
        [ThreadStatic] private static ChatContext _current;

        private readonly StopSignal _stop = new StopSignal();
        private readonly BackgroundJobs _jobs = new BackgroundJobs();
        private readonly StepPlanner _planner = new StepPlanner();

        /// <summary>The chat whose run is on this thread, or null.</summary>
        public static ChatContext Current
        {
            get { return _current; }
        }

        public StopSignal Stop
        {
            get { return _stop; }
        }

        public BackgroundJobs Jobs
        {
            get { return _jobs; }
        }

        public StepPlanner Planner
        {
            get { return _planner; }
        }

        /// <summary>Shows a tool approval prompt in this chat (see <see cref="ToolApprovalService"/>).</summary>
        public Func<string, string, ApprovalResult> ApprovalHandler { get; set; }

        /// <summary>Asks the user a question in this chat (ask_user_question); null or empty when cancelled.</summary>
        public Func<string, string[], string> QuestionHandler { get; set; }

        // 0 = idle, 1 = a run, or something that must not overlap one (a load), is in progress.
        private int _running;

        /// <summary>True while a run (or a load or reset) is in progress.</summary>
        public bool IsRunning
        {
            get { return Interlocked.CompareExchange(ref _running, 0, 0) != 0; }
        }

        /// <summary>Marks the chat running. False if it already was.</summary>
        public bool TryBeginRun()
        {
            return Interlocked.CompareExchange(ref _running, 1, 0) == 0;
        }

        public void EndRun()
        {
            Interlocked.Exchange(ref _running, 0);
        }

        /// <summary>
        /// Makes this the current thread's chat, and the thread its conversation thread for
        /// Stop, until disposed.
        /// </summary>
        public IDisposable Enter()
        {
            ChatContext previous = _current;
            _current = this;
            IDisposable stopScope = _stop.RunScope();
            return new Scope(() =>
            {
                stopScope.Dispose();
                _current = previous;
            });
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
