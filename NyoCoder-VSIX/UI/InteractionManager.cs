using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.VisualStudio.Shell;

namespace NyoCoder
{
    /// <summary>
    /// Result of a tool approval request.
    /// </summary>
    public enum ApprovalResult
    {
        Approved,
        Rejected,
        Stopped
    }

    /// <summary>
    /// Result of a plan review prompt.
    /// </summary>
    internal enum PlanReviewResult
    {
        Execute,
        Refine,
        Cancel
    }

    /// <summary>
    /// Manages one chat's blocking user-interaction prompts (tool approval, user questions,
    /// plan review). Only one interaction can be pending at a time. Methods block the calling
    /// (background) thread until the user responds on the UI thread. The prompt's buttons go
    /// in this chat's own <see cref="PromptPanel"/>, which the window shows while the chat is
    /// shown: a prompt in a chat in the background waits there, as left, until it is.
    /// </summary>
    internal class InteractionManager
    {
        private readonly StackPanel _buttonPanel = new StackPanel();
        private readonly Action<string> _appendText;
        private readonly Action _scrollToBottom;
        private readonly Action _promptChanged;
        private readonly Action _startBlock;
        private bool _hasPrompt;

        // The chat is shown (Attach): its prompt, and an edit's preview, are on screen.
        private bool _attached;

        // The file edit the pending approval is for, or null. In the editor while attached.
        private EditPreview _pendingEdit;

        // Shared synchronization — only one interaction pending at a time.
        private ManualResetEvent _pendingWaitHandle;
        private ApprovalResult _approvalResult;

        // User-question state
        private string _questionAnswer;
        private TextBox _questionOtherBox;

        // Plan-review state
        private PlanReviewResult _planReviewResult;
        private string _planRefineText;

        /// <summary>
        /// Raised when the user clicks the Stop button so the caller can set
        /// its own cancellation flag.
        /// </summary>
        public event Action StopRequested;

        /// <param name="promptChanged">A prompt appeared or went (<see cref="HasPrompt"/>). UI thread.</param>
        public InteractionManager(
            Action<string> appendText,
            Action scrollToBottom = null,
            Action promptChanged = null,
            Action startBlock = null)
        {
            _appendText = appendText;
            _scrollToBottom = scrollToBottom;
            _promptChanged = promptChanged ?? delegate { };
            _startBlock = startBlock ?? delegate { };
        }

        /// <summary>The prompt's buttons; empty when there is no prompt.</summary>
        public Panel PromptPanel
        {
            get { return _buttonPanel; }
        }

        /// <summary>True while a prompt waits for the user. UI thread.</summary>
        public bool HasPrompt
        {
            get { return _hasPrompt; }
        }

        private void PromptShown()
        {
            _hasPrompt = true;
            _promptChanged();
            if (_scrollToBottom != null) _scrollToBottom();
        }

        /// <summary>The chat is shown: a pending edit's preview goes in the editor. UI thread.</summary>
        public void Attach()
        {
            _attached = true;
            ShowPendingEdit();
        }

        /// <summary>Another chat is shown: a pending edit's preview comes out of the editor. UI thread.</summary>
        public void Detach()
        {
            _attached = false;
            if (_pendingEdit != null)
                _pendingEdit.Hide();
        }

        // An edit whose file changed meanwhile no longer applies: it is turned down without asking.
        private void ShowPendingEdit()
        {
            if (!_attached || _pendingEdit == null || _pendingEdit.Show())
                return;
            _appendText("[The file changed since this edit was proposed]\n");
            SetApprovalResult(ApprovalResult.Rejected);
        }

        // ── Tool approval ──────────────────────────────────────────────

        /// <summary>
        /// Blocks the calling thread until the user approves, rejects, or stops.
        /// Must be called from a background thread. <paramref name="edit"/>, when set, is a file
        /// edit whose preview is in the editor while the chat is shown.
        /// </summary>
        public ApprovalResult RequestToolApproval(string toolName, string arguments, EditPreview edit)
        {
            using (var waitHandle = new ManualResetEvent(false))
            {
                _pendingWaitHandle = waitHandle;
                _approvalResult = ApprovalResult.Rejected;

                EditorService.InvokeOnUIThread(() => ShowApprovalUI(toolName, arguments, edit));

                waitHandle.WaitOne();
                _pendingWaitHandle = null;

                return _approvalResult;
            }
        }

        private void ShowApprovalUI(string toolName, string arguments, EditPreview edit)
        {
            _startBlock();
            _appendText("[Approval Required] " + toolName);
            _appendText("\n" + arguments + "\n");

            _buttonPanel.Children.Clear();

            _buttonPanel.Children.Add(CreateStandardButton("Approve", OnApprovalYes));
            _buttonPanel.Children.Add(CreateStandardButton("Reject", OnApprovalNo));
            _buttonPanel.Children.Add(CreateStandardButton("Stop", OnStopButton));

            PromptShown();
            _pendingEdit = edit;
            ShowPendingEdit();
        }

        private void OnApprovalYes(object sender, RoutedEventArgs e) { SetApprovalResult(ApprovalResult.Approved); }
        private void OnApprovalNo(object sender, RoutedEventArgs e) { SetApprovalResult(ApprovalResult.Rejected); }

        private void SetApprovalResult(ApprovalResult result)
        {
            HideInteractionUI();
            _approvalResult = result;
            if (_pendingWaitHandle != null) _pendingWaitHandle.Set();
        }

        // ── User question ──────────────────────────────────────────────

        /// <summary>
        /// Blocks the calling thread until the user picks an option, types an
        /// answer, or stops. Must be called from a background thread.
        /// </summary>
        public string RequestUserQuestion(string question, string[] options)
        {
            using (var waitHandle = new ManualResetEvent(false))
            {
                _pendingWaitHandle = waitHandle;
                _questionAnswer = null;

                EditorService.InvokeOnUIThread(() => ShowQuestionUI(question, options));

                waitHandle.WaitOne();
                _pendingWaitHandle = null;
                return _questionAnswer ?? "";
            }
        }

        private void ShowQuestionUI(string question, string[] options)
        {
            _startBlock();
            _appendText("[Question] " + (question ?? "") + "\n");

            _buttonPanel.Children.Clear();

            if (options != null)
            {
                foreach (string option in options)
                {
                    string captured = option;
                    _buttonPanel.Children.Add(CreateStandardButton(captured, (s, e) => OnQuestionAnswered(captured)));
                }
            }

            _questionOtherBox = new TextBox
            {
                MinHeight = 23,
                Margin = new Thickness(2),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            _questionOtherBox.KeyDown += QuestionOtherBox_KeyDown;
            AddTextBoxRow(_questionOtherBox, "Type your own answer...", CreateStandardButton("Submit", OnQuestionSubmitOther));
            _buttonPanel.Children.Add(CreateStandardButton("Stop", OnStopButton));

            PromptShown();
        }

        private void QuestionOtherBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                OnQuestionSubmitOther(sender, null);
            }
        }

        private void OnQuestionSubmitOther(object sender, RoutedEventArgs e)
        {
            string text = _questionOtherBox != null ? _questionOtherBox.Text.Trim() : "";
            if (string.IsNullOrEmpty(text))
                return;
            OnQuestionAnswered(text);
        }

        private void OnQuestionAnswered(string answer)
        {
            _questionOtherBox = null;
            HideInteractionUI();

            _questionAnswer = answer;
            _appendText("[Answer] " + answer + "\n");

            if (_pendingWaitHandle != null) _pendingWaitHandle.Set();
        }

        // ── Plan review ────────────────────────────────────────────

        /// <summary>
        /// Blocks the calling thread until the user chooses to execute, refine, or cancel the plan.
        /// Returns the result and optional refinement text.
        /// Must be called from a background thread.
        /// </summary>
        public PlanReviewResult RequestPlanReview(out string refineText)
        {
            using (var waitHandle = new ManualResetEvent(false))
            {
                _pendingWaitHandle = waitHandle;
                _planReviewResult = PlanReviewResult.Cancel;
                _planRefineText = null;

                bool canExecute = !TextNormalization.IsNullOrWhiteSpace(PlanFile.ReadAll());
                EditorService.InvokeOnUIThread(() => ShowPlanReviewUI(canExecute));

                waitHandle.WaitOne();
                _pendingWaitHandle = null;

                refineText = _planRefineText;
                return _planReviewResult;
            }
        }

        private void ShowPlanReviewUI(bool canExecute)
        {
            _startBlock();
            _appendText(canExecute
                ? "[Review " + PlanFile.FileName + ". Execute, refine, or cancel?]\n"
                : "[No readable, non-empty " + PlanFile.FileName + " found. Refine or cancel?]\n");

            _buttonPanel.Children.Clear();

            if (canExecute)
                _buttonPanel.Children.Add(CreateStandardButton("Execute Plan", OnPlanExecute));

            _questionOtherBox = new TextBox
            {
                MinHeight = 23,
                Margin = new Thickness(2),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            _questionOtherBox.KeyDown += PlanRefineBox_KeyDown;
            AddTextBoxRow(_questionOtherBox, "Suggest plan changes...", CreateStandardButton("Refine", OnPlanRefine));
            _buttonPanel.Children.Add(CreateStandardButton("Cancel", OnPlanCancel));

            PromptShown();
        }

        private void PlanRefineBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                OnPlanRefine(sender, null);
            }
        }

        private void OnPlanExecute(object sender, RoutedEventArgs e)
        {
            _questionOtherBox = null;
            HideInteractionUI();
            _planReviewResult = PlanReviewResult.Execute;
            if (_pendingWaitHandle != null) _pendingWaitHandle.Set();
        }

        private void OnPlanRefine(object sender, RoutedEventArgs e)
        {
            string text = _questionOtherBox != null ? _questionOtherBox.Text.Trim() : "";
            if (string.IsNullOrEmpty(text))
                return;
            _questionOtherBox = null;
            HideInteractionUI();
            _planRefineText = text;
            _planReviewResult = PlanReviewResult.Refine;
            _appendText("[Refine] " + text + "\n");
            if (_pendingWaitHandle != null) _pendingWaitHandle.Set();
        }

        private void OnPlanCancel(object sender, RoutedEventArgs e)
        {
            _questionOtherBox = null;
            HideInteractionUI();
            _planReviewResult = PlanReviewResult.Cancel;
            if (_pendingWaitHandle != null) _pendingWaitHandle.Set();
        }

        // ── Stop / shared helpers ──────────────────────────────────────

        private void OnStopButton(object sender, RoutedEventArgs e)
        {
            _questionOtherBox = null;
            _approvalResult = ApprovalResult.Stopped;
            HideInteractionUI();

            var handler = StopRequested;
            if (handler != null) handler();

            if (_pendingWaitHandle != null) _pendingWaitHandle.Set();
        }

        /// <summary>
        /// Answers a pending approval, question or plan review as Stop, so a run
        /// waiting on the user can end. Must be called on the UI thread.
        /// </summary>
        internal void CancelPending()
        {
            if (_pendingWaitHandle != null)
                OnStopButton(null, null);
        }

        private void HideInteractionUI()
        {
            // Answered: the edit's caller takes its preview back, or applies over it.
            _pendingEdit = null;
            _buttonPanel.Children.Clear();
            _hasPrompt = false;
            _promptChanged();
        }

        private void AddTextBoxRow(TextBox textBox, string hint, Button button)
        {
            textBox.SetResourceReference(Control.BackgroundProperty, VsBrushes.WindowKey);
            textBox.SetResourceReference(Control.ForegroundProperty, VsBrushes.WindowTextKey);
#if !NET35 // CaretBrush is WPF 4+; NyoCoder-Legacy keeps the default caret
            textBox.SetResourceReference(TextBox.CaretBrushProperty, VsBrushes.WindowTextKey);
#endif

            // Grey hint text overlaid on the textbox, hidden once the user types.
            var hintLabel = new TextBlock
            {
                Text = hint,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            hintLabel.SetResourceReference(TextBlock.ForegroundProperty, VsBrushes.GrayTextKey);
            textBox.TextChanged += (s, e) =>
                hintLabel.Visibility = textBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

            var textHost = new Grid();
            textHost.Children.Add(textBox);
            textHost.Children.Add(hintLabel);

            var row = new DockPanel();
            DockPanel.SetDock(button, Dock.Right);
            row.Children.Add(button);
            row.Children.Add(textHost);
            _buttonPanel.Children.Add(row);
        }

        private static Button CreateStandardButton(string content, RoutedEventHandler clickHandler = null)
        {
            var label = new TextBlock { Text = content, TextTrimming = TextTrimming.CharacterEllipsis };
            var button = new Button
            {
                Content = label,
                Margin = new Thickness(2),
                Padding = new Thickness(8, 2, 8, 2),
                MinHeight = 23,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                ToolTip = content
            };

            // Only show the tooltip when the label is cut off: measure an unconstrained copy.
            button.ToolTipOpening += (s, e) =>
            {
                var probe = new TextBlock { Text = content, FontFamily = label.FontFamily, FontSize = label.FontSize };
                probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                if (probe.DesiredSize.Width <= label.ActualWidth)
                    e.Handled = true;
            };

            if (clickHandler != null)
            {
                button.Click += clickHandler;
            }

            return button;
        }
    }
}
