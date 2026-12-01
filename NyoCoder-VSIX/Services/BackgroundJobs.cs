using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace NyoCoder
{
    /// <summary>
    /// One chat's tool calls the model ran in the background (run_in_background); each chat
    /// has its own (see <see cref="ChatContext"/>). Each runs on its own thread; its result
    /// waits here until the conversation takes it at its next steering point, or, with the
    /// chat idle, starts a turn (see <see cref="ResultsReady"/>). Jobs are numbered per chat,
    /// from 1. Stop kills the running ones; a new or loaded chat, or Visual Studio closing,
    /// kills them and drops what wasn't delivered.
    /// </summary>
    internal sealed class BackgroundJobs
    {
        /// <summary>Added to backgroundable tools' schemas, and taken out of their arguments before they run.</summary>
        public const string RunInBackgroundArgument = "run_in_background";

        public sealed class Result
        {
            public int Number;
            public string Tool;
            public string Content;
            public int ExitCode;
            public string Image;
            public string ImageMime;
        }

        private sealed class Job
        {
            public int Number;
            private readonly object _lock = new object();
            private Process _process;
            private bool _killed;

            // On the job's thread, as each process starts: killed at once if the job already was.
            public void Attach(Process process)
            {
                lock (_lock)
                {
                    if (!_killed)
                    {
                        _process = process;
                        return;
                    }
                }
                try { process.Kill(); } catch { }
            }

            public void Kill()
            {
                Process process;
                lock (_lock)
                {
                    _killed = true;
                    process = _process;
                }
                if (process != null)
                {
                    try { process.Kill(); } catch { }
                }
            }
        }

        // Every chat's jobs, so Visual Studio closing can kill them all.
        private static readonly List<BackgroundJobs> AllChats = new List<BackgroundJobs>();

        private readonly object _sync = new object();
        private readonly List<Job> _running = new List<Job>();
        private readonly List<Result> _finished = new List<Result>();
        private int _lastNumber;

        /// <summary>Raised on the job's thread when its result is waiting to be delivered.</summary>
        public event Action ResultsReady;

        static BackgroundJobs()
        {
            // Background threads end with Visual Studio; the processes they started wouldn't.
            AppDomain.CurrentDomain.ProcessExit += delegate
            {
                BackgroundJobs[] chats;
                lock (AllChats)
                    chats = AllChats.ToArray();
                foreach (BackgroundJobs jobs in chats)
                    jobs.Reset();
            };
        }

        public BackgroundJobs()
        {
            lock (AllChats)
                AllChats.Add(this);
        }

        /// <summary>The tool result a call gets when it starts as job <paramref name="number"/>.</summary>
        public static string StartedText(int number)
        {
            return "Started in the background as job " + number + ". Output will be sent when it finishes.";
        }

        public const string StoppedNote = " [Job stopped.]";

        /// <summary>How a delivered result starts; a replayed chat shows such a message as tool output.</summary>
        public const string ResultPrefix = "[Background job ";

        /// <summary>A finished job as the model gets it: a header line, then the tool's result.</summary>
        public static string ResultText(Result result)
        {
            return ResultPrefix + result.Number + " (" + result.Tool + ") finished]\n" + result.Content;
        }

        /// <summary>
        /// True when the call asks to run in the background and may: its tool is backgroundable
        /// and the mode's limit is above 0.
        /// </summary>
        public static bool Requested(ToolHandler.ToolCall call, string modeId)
        {
            if (!ToolDefinitions.IsBackgroundable(call.Name) || ModeRegistry.GetMaxBackgroundJobs(modeId) <= 0)
                return false;

            JToken flag;
            try
            {
                flag = JObject.Parse(call.Arguments)[RunInBackgroundArgument];
            }
            catch (Exception)
            {
                return false;
            }
            if (flag == null)
                return false;
            // Some models send "true" as a string.
            return flag.Type == JTokenType.Boolean
                ? flag.Value<bool>()
                : string.Equals(flag.ToString(), "true", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Starts <paramref name="call"/> as a job and returns its number, or 0 when
        /// <paramref name="limit"/> jobs are already running.
        /// </summary>
        public int Start(ToolHandler.ToolCall call, string modeId, int limit)
        {
            Job job;
            lock (_sync)
            {
                if (_running.Count >= limit)
                    return 0;
                job = new Job { Number = ++_lastNumber };
                _running.Add(job);
            }

            Thread thread = new Thread(() => Run(job, call, modeId));
            thread.IsBackground = true;
            thread.Name = "NyoCoder background job " + job.Number;
            thread.Start();
            return job.Number;
        }

        private void Run(Job job, ToolHandler.ToolCall call, string modeId)
        {
            Result result = new Result { Number = job.Number, Tool = call.Name };
            ProcessRunner.Started = job.Attach;
            try
            {
                ToolHandler.ExecuteToolCall(call, modeId, out result.Content, out result.ExitCode,
                    out result.Image, out result.ImageMime);
            }
            catch (Exception ex)
            {
                result.ExitCode = -1;
                result.Content = ToolHandler.FormatCommandResult(call.Name, "error: " + ex.Message, result.ExitCode);
            }
            finally
            {
                ProcessRunner.Started = null;
            }

            lock (_sync)
            {
                // Gone from the list: it was killed, and its result is not wanted.
                if (!_running.Remove(job))
                    return;
                _finished.Add(result);
            }

            Action handler = ResultsReady;
            if (handler != null)
                handler();
        }

        /// <summary>True while a job is running.</summary>
        public bool HasRunning
        {
            get { lock (_sync) return _running.Count > 0; }
        }

        /// <summary>True when a result is waiting to be delivered.</summary>
        public bool HasFinished
        {
            get { lock (_sync) return _finished.Count > 0; }
        }

        /// <summary>
        /// Results not yet delivered, oldest first; empty when there are none. They go in one
        /// message, which holds one image, so results with a second image or more wait for
        /// the next delivery.
        /// </summary>
        public List<Result> TakeFinished()
        {
            lock (_sync)
            {
                List<Result> taken = new List<Result>();
                bool hasImage = false;
                for (int i = 0; i < _finished.Count; i++)
                {
                    Result result = _finished[i];
                    if (result.Image != null)
                    {
                        if (hasImage)
                            continue;
                        hasImage = true;
                    }
                    taken.Add(result);
                    _finished.RemoveAt(i--);
                }
                return taken;
            }
        }

        /// <summary>
        /// The turn was stopped: kills the running jobs and drops results not yet delivered,
        /// so nothing starts a turn after Stop. Returns the numbers of both.
        /// </summary>
        public List<int> Stop()
        {
            List<Job> stopped;
            List<int> numbers = new List<int>();
            lock (_sync)
            {
                stopped = new List<Job>(_running);
                _running.Clear();
                foreach (Result result in _finished)
                    numbers.Add(result.Number);
                _finished.Clear();
            }

            foreach (Job job in stopped)
            {
                job.Kill();
                numbers.Add(job.Number);
            }
            return numbers;
        }

        /// <summary>The chat was closed: kills its jobs and forgets it.</summary>
        public void Dispose()
        {
            Reset();
            lock (AllChats)
                AllChats.Remove(this);
        }

        /// <summary>A new or loaded chat, or Visual Studio closing: kills every job, drops undelivered results, and numbers from 1 again.</summary>
        public void Reset()
        {
            Stop();
            lock (_sync)
                _lastNumber = 0;
        }
    }
}
