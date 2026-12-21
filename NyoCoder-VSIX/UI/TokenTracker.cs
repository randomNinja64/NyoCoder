using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace NyoCoder
{
    /// <summary>
    /// Owns one chat's main and step-level character counts, and keeps the status bar's
    /// labels in sync while attached to them (<see cref="Attach"/>: the chat is shown).
    /// All public methods are safe to call from any thread; UI updates are dispatched internally.
    /// </summary>
    internal class TokenTracker
    {
        private readonly Dispatcher _dispatcher;

        // The status bar's labels while this chat is shown; null otherwise.
        private TextBlock _tokenStatusText;
        private TextBlock _stepTokenStatusText;
        private UIElement _subagentStatusRow;

        private int _totalCharacterCount;
        private int _stepCharacterCount;
        private bool _isTrackingStepTokens;
        private bool _isStreamingThinking;

        public int TotalCharacterCount { get { return _totalCharacterCount; } }
        public string CurrentModeId { get; set; }

        private readonly Func<int> _sentOverheadChars;   // LLMClient.SentOverheadChars

        public TokenTracker(Dispatcher dispatcher, Func<int> sentOverheadChars)
        {
            _dispatcher = dispatcher;
            _sentOverheadChars = sentOverheadChars;
        }

        /// <summary>Shows this chat's counts in the status bar from now on. UI thread.</summary>
        public void Attach(TextBlock tokenStatusText, TextBlock stepTokenStatusText, UIElement subagentStatusRow)
        {
            _tokenStatusText = tokenStatusText;
            _stepTokenStatusText = stepTokenStatusText;
            _subagentStatusRow = subagentStatusRow;
            RefreshTokenDisplay(_totalCharacterCount, "Tokens", _tokenStatusText);
            if (_isTrackingStepTokens)
                RefreshTokenDisplay(_stepCharacterCount, "Step Tokens", _stepTokenStatusText);
            ShowStepRow(_isTrackingStepTokens);
        }

        /// <summary>Stops updating the status bar: another chat is shown. UI thread.</summary>
        public void Detach()
        {
            _tokenStatusText = null;
            _stepTokenStatusText = null;
            _subagentStatusRow = null;
        }

        // ── Main counter ───────────────────────────────────────────────

        /// <summary>
        /// Resets the main character count (e.g. after summarization).
        /// </summary>
        public void ResetCharacterCount(int newCount = 0)
        {
            EditorService.InvokeOnUIThread(() =>
            {
                _totalCharacterCount = newCount;
                RefreshTokenDisplay(_totalCharacterCount, "Tokens", _tokenStatusText);
            }, _dispatcher);
        }

        /// <summary>
        /// Adds a delta to the main character count without printing text.
        /// </summary>
        public void AddToCharacterCount(int delta)
        {
            if (delta == 0)
                return;

            EditorService.BeginInvokeOnUIThread(() =>
            {
                _totalCharacterCount = Math.Max(0, _totalCharacterCount + delta);
                RefreshTokenDisplay(_totalCharacterCount, "Tokens", _tokenStatusText);
            }, _dispatcher);
        }

        /// <summary>
        /// Called when text is appended to the output pane. Increments the
        /// appropriate counter (step or main) depending on the current mode.
        /// Must be called on the UI thread.
        /// </summary>
        public void OnTextAppended(string text)
        {
            if (string.IsNullOrEmpty(text))
                return;

            // Reasoning is displayed but is not retained in the conversation sent
            // on later requests, so it must not inflate the context estimate.
            if (text == "[thinking]\n")
            {
                _isStreamingThinking = true;
                return;
            }

            if (_isStreamingThinking)
            {
                if (text == "[/thinking]\n" || text == "\n[/thinking]\n")
                    _isStreamingThinking = false;
                return;
            }

            int charCount = text.Length;
            if (_isTrackingStepTokens)
            {
                _stepCharacterCount += charCount;
                RefreshTokenDisplay(_stepCharacterCount, "Step Tokens", _stepTokenStatusText);
            }
            else
            {
                _totalCharacterCount += charCount;
                RefreshTokenDisplay(_totalCharacterCount, "Tokens", _tokenStatusText);
            }
        }

        /// <summary>
        /// Resets both counters and hides the step display. Must be called on
        /// the UI thread.
        /// </summary>
        public void Reset()
        {
            _totalCharacterCount = 0;
            _isTrackingStepTokens = false;
            _stepCharacterCount = 0;
            _isStreamingThinking = false;
            RefreshTokenDisplay(_totalCharacterCount, "Tokens", _tokenStatusText);
            ShowStepRow(false);
        }

        // ── Step execution lifecycle ───────────────────────────────────

        /// <summary>
        /// Begins step-level tracking. Sets the main counter to
        /// <paramref name="prePlanCharCount"/> and shows the step token display.
        /// </summary>
        public void BeginStepTracking(int prePlanCharCount)
        {
            EditorService.InvokeOnUIThread(() =>
            {
                _isTrackingStepTokens = true;
                _totalCharacterCount = prePlanCharCount;
                RefreshTokenDisplay(_totalCharacterCount, "Tokens", _tokenStatusText);
                ShowStepRow(true);
            }, _dispatcher);
        }

        /// <summary>
        /// Updates the main counter from an external source (e.g. after a step
        /// injects messages into the main conversation).
        /// </summary>
        public void SyncMainCount(int count)
        {
            EditorService.BeginInvokeOnUIThread(() =>
            {
                _totalCharacterCount = count;
                RefreshTokenDisplay(_totalCharacterCount, "Tokens", _tokenStatusText);
            }, _dispatcher);
        }

        /// <summary>
        /// Updates the step counter from an external source (e.g. StepExecutor
        /// resetting to pre-plan size or receiving an onSummarized callback).
        /// </summary>
        public void SyncStepCount(int count)
        {
            EditorService.InvokeOnUIThread(() =>
            {
                _stepCharacterCount = count;
                RefreshTokenDisplay(_stepCharacterCount, "Step Tokens", _stepTokenStatusText);
            }, _dispatcher);
        }

        /// <summary>
        /// Ends step-level tracking, syncs the main counter, and hides the step
        /// token display.
        /// </summary>
        public void EndStepTracking(int finalMainCharCount)
        {
            EditorService.InvokeOnUIThread(() =>
            {
                _isTrackingStepTokens = false;
                _stepCharacterCount = 0;
                _totalCharacterCount = finalMainCharCount;
                RefreshTokenDisplay(_totalCharacterCount, "Tokens", _tokenStatusText);
                ShowStepRow(false);
            }, _dispatcher);
        }

        // ── Display helpers (must be called on UI thread) ──────────────

        private void ShowStepRow(bool visible)
        {
            if (_subagentStatusRow != null)
                _subagentStatusRow.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RefreshTokenDisplay(int characterCount, string label, TextBlock target)
        {
            if (target == null)
                return;

            int approximateTokens = ContextEngine.ApproximateTokens(characterCount, CurrentModeId ?? ModeIds.Agent, _sentOverheadChars());
            int? contextWindowSize = ConfigHandler.ContextWindowSize;

            string statusText;
            if (contextWindowSize.HasValue && contextWindowSize.Value > 0)
            {
                double percentage = (double)approximateTokens / contextWindowSize.Value * 100;
                statusText = string.Format("{0}: ~{1:N0} / {2:N0} ({3:F1}%)",
                    label, approximateTokens, contextWindowSize.Value, percentage);
            }
            else
            {
                statusText = string.Format("{0}: ~{1:N0}", label, approximateTokens);
            }

            target.Text = statusText;
        }
    }
}
