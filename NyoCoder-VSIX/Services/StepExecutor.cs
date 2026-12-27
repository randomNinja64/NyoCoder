using System;
using System.Collections.Generic;
using System.Text;
using EnvDTE80;

namespace NyoCoder
{
    /// <summary>
    /// Orchestrates step-by-step plan execution using separate LLM contexts per step.
    /// </summary>
    internal class StepExecutor
    {
        private readonly StepPlanner _planner;
        private readonly LLMClient _mainClient;
        private readonly Action<string> _appendText;
        private readonly Func<bool> _stopRequested;
        private readonly Func<string> _dequeueSteerMessage;
        private readonly Action _startBlock;

        /// <summary>
        /// Fired when the main conversation token count should be synced.
        /// Parameter is the new character count.
        /// </summary>
        public event Action<int> MainTokenCountChanged;

        /// <summary>
        /// Fired when the step-level token count changes.
        /// Parameter is the new character count.
        /// </summary>
        public event Action<int> StepTokenCountChanged;

        /// <summary>
        /// Fired at the start of execution so the UI can show the step token display.
        /// Parameter is the initial pre-plan character count.
        /// </summary>
        public event Action<int> ExecutionStarted;

        /// <summary>
        /// Fired when execution finishes (whether normally or via stop) so the UI can hide step displays.
        /// Parameter is the final main conversation character count.
        /// </summary>
        public event Action<int> ExecutionFinished;

        public StepExecutor(
            StepPlanner planner,
            LLMClient mainClient,
            Action<string> appendText,
            Func<bool> stopRequested,
            Func<string> dequeueSteerMessage = null,
            Action startBlock = null)
        {
            _planner = planner;
            _mainClient = mainClient;
            _appendText = appendText;
            _stopRequested = stopRequested;
            _dequeueSteerMessage = dequeueSteerMessage;
            _startBlock = startBlock ?? delegate { };
        }

        /// <summary>
        /// Executes all pending steps in the plan. Blocks the calling thread until complete.
        /// </summary>
        public void Execute()
        {
            _planner.PlanRequiresExecution = false;
            _planner.IsExecutingSteps = true;
            _planner.StepTurnEnded = false;

            // Snapshot pre-plan conversation (user message + assistant plan call + tool result)
            // Copies: a step's compaction edits messages in place, and must not reach the main chat or the next step.
            List<LLMClient.ChatMessage> prePlanConversation = _mainClient.Conversation.ConvertAll(m => m.Clone());
            int prePlanCharCount = _mainClient.GetConversationCharacterCount(prePlanConversation);

            var handler = ExecutionStarted;
            if (handler != null) handler(prePlanCharCount);

            // Track step-level characters starting from the pre-plan context
            int stepCharacterCount = prePlanCharCount;

            try
            {
                for (int stepIdx = 0; stepIdx < _planner.Steps.Count; stepIdx++)
                {
                    if (_stopRequested())
                    {
                        // Mark remaining steps as skipped
                        for (int j = stepIdx; j < _planner.Steps.Count; j++)
                        {
                            if (_planner.Steps[j].Status != StepStatus.Completed)
                                _planner.SetStepStatus(j, StepStatus.Skipped);
                        }
                        break;
                    }

                    PlanStep step = _planner.Steps[stepIdx];
                    if (step.Status == StepStatus.Completed || step.Status == StepStatus.Skipped)
                        continue;

                    string stepTitle = step.Title;
                    _planner.StepTurnEnded = false;
                    _planner.SetStepStatus(stepIdx, StepStatus.InProgress);

                    try
                    {
                        // Fresh LLM client for this step
                        LLMClient stepClient = LLMClient.CreateFromConfig();
                        if (stepClient == null)
                        {
                            _planner.SetStepStatus(stepIdx, StepStatus.Failed);
                            _startBlock();
                            _appendText("[Step failed: could not create LLM client]\n");
                            continue;
                        }

                        // Seed with pre-plan conversation
                        stepClient.ImageReceived = _mainClient.ImageReceived;
                        stepClient.Conversation = prePlanConversation.ConvertAll(m => m.Clone());

                        // Reset step token tracking to pre-plan context size BEFORE printing step header
                        stepCharacterCount = prePlanCharCount;
                        RaiseStepTokenCountChanged(stepCharacterCount);

                        _startBlock();
                        _appendText("\u2501\u2501\u2501 Step " + (stepIdx + 1) + "/" + _planner.Steps.Count + ": " + stepTitle + " \u2501\u2501\u2501\n");

                        // Build fresh editor context
                        string freshContext = string.Empty;
                        DTE2 dte = EditorService.GetDte();
                        if (dte != null)
                        {
                            ContextEngine contextEngine = new ContextEngine(dte);
                            freshContext = contextEngine.BuildUserPromptContext();
                        }

                        // Build step body (plan state + step identity)
                        StringBuilder stepBody = new StringBuilder();
                        stepBody.Append(_planner.ReadPlan());
                        stepBody.Append("\n\nYou are now working on Step " + (stepIdx + 1) + ": \"" + stepTitle + "\"\n");
                        stepBody.Append("Focus on completing this step only.");

                        string stepPrompt = !TextNormalization.IsNullOrWhiteSpace(freshContext)
                            ? freshContext + "\n\n---\n\n" + stepBody
                            : stepBody.ToString();

                        AutoRagContext.Result rag = AutoRagContext.TryRetrieve(stepTitle);
                        if (rag != null && !string.IsNullOrEmpty(rag.UserStatusLine)
                            && (rag.Outcome == AutoRagContext.Status.NoIndex
                                || rag.Outcome == AutoRagContext.Status.Success))
                        {
                            _startBlock();
                            _appendText(rag.UserStatusLine + "\n");
                            // Close the status turn so assistant stream starts on a fresh block.
                            _startBlock();
                        }
                        if (rag != null && rag.Outcome == AutoRagContext.Status.Success
                            && !TextNormalization.IsNullOrWhiteSpace(rag.PromptBlock))
                        {
                            stepPrompt = AutoRagContext.MergeIntoPrompt(stepPrompt, rag.PromptBlock);
                        }

                        // Add step prompt chars to step tracking
                        stepCharacterCount += stepPrompt.Length;
                        RaiseStepTokenCountChanged(stepCharacterCount);

                        // Capture stepCharacterCount by value for the closure
                        int localStepCharCount = stepCharacterCount;

                        // Execute step with its own context (auto-summarize enabled)
                        stepClient.ProcessConversation(
                            stepPrompt,
                            null, // no image for steps
                            delegate(string text)
                            {
                                _appendText(text);
                            },
                            stopRequested: _stopRequested,
                            onSummarized: delegate(int newCharCount)
                            {
                                localStepCharCount = newCharCount;
                                RaiseStepTokenCountChanged(newCharCount);
                            },
                            dequeueSteerMessage: _dequeueSteerMessage,
                            startBlock: _startBlock
                        );

                        stepCharacterCount = localStepCharCount;
                        _planner.StepTurnEnded = false;

                        // Auto-mark completed if this index is still open. manage_plan may
                        // have completed it already, or moved in_progress elsewhere and left
                        // this step pending — either way the turn is done for this index.
                        if (stepIdx < _planner.Steps.Count)
                        {
                            StepStatus liveStatus = _planner.Steps[stepIdx].Status;
                            if (liveStatus == StepStatus.InProgress || liveStatus == StepStatus.Pending)
                                _planner.SetStepStatus(stepIdx, StepStatus.Completed);
                        }

                        // Extract the step's final assistant response and carry it into subsequent steps
                        string stepResult = null;
                        for (int i = stepClient.Conversation.Count - 1; i >= 0; i--)
                        {
                            LLMClient.ChatMessage msg = stepClient.Conversation[i];
                            if (msg.Role == "assistant" && !TextNormalization.IsNullOrWhiteSpace(msg.Content))
                            {
                                stepResult = msg.Content;
                                break;
                            }
                        }

                        // Build a summary of what the step accomplished (use title from step start)
                        string stepLabel = "[Step " + (stepIdx + 1) + " completed: " + stepTitle + "]";
                        string stepSummary = stepLabel;

                        if (stepResult != null)
                        {
                            stepSummary = stepLabel + "\n" + stepResult;
                        }

                        // Inject into prePlanConversation so subsequent steps see prior results
                        prePlanConversation.Add(new LLMClient.ChatMessage("user", stepLabel));
                        prePlanConversation.Add(new LLMClient.ChatMessage("assistant", stepSummary));
                        prePlanCharCount += stepLabel.Length + stepSummary.Length;

                        // Also record in the main session conversation
                        _mainClient.Conversation.Add(new LLMClient.ChatMessage("user", stepLabel));
                        _mainClient.Conversation.Add(new LLMClient.ChatMessage("assistant", stepSummary));

                        // Sync main token counter to actual main conversation content
                        int mainCharCount = _mainClient.GetConversationCharacterCount(_mainClient.Conversation);
                        RaiseMainTokenCountChanged(mainCharCount);
                    }
                    catch (Exception stepEx)
                    {
                        _planner.SetStepStatus(stepIdx, StepStatus.Failed);
                        _startBlock();
                        _appendText("[Step failed: " + stepEx.Message + "]\n");
                    }
                }

                _startBlock();
                _appendText("\u2501\u2501\u2501 All steps completed \u2501\u2501\u2501\n");
            }
            finally
            {
                _planner.IsExecutingSteps = false;
                _planner.StepTurnEnded = false;

                // Sync main counter from actual conversation now that steps are done
                int finalMainCharCount = _mainClient.GetConversationCharacterCount(_mainClient.Conversation);

                var finished = ExecutionFinished;
                if (finished != null) finished(finalMainCharCount);
            }
        }

        private void RaiseMainTokenCountChanged(int count)
        {
            var handler = MainTokenCountChanged;
            if (handler != null) handler(count);
        }

        private void RaiseStepTokenCountChanged(int count)
        {
            var handler = StepTokenCountChanged;
            if (handler != null) handler(count);
        }
    }
}
