using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Text;
using System.Windows.Forms;

namespace NyoCoder
{
public partial class LLMClient
{
    internal Action<string> ImageReceived { get; set; }

    private const string MissingProvider = "Select a provider for this mode in NyoCoder Options.";
    private readonly bool useModeSettings;
    private LlmProvider provider;
    private string model;

    /// <summary>
    /// The conversation history for this LLM client instance.
    /// </summary>
    public List<ChatMessage> Conversation { get; set; }

    // Boolean flag that gets set when a file-modifying tool is executed
    public bool FilesModifiedThisTurn { get; private set; }

    /// <summary>System prompt + tools as last sent, in characters; 0 before the first request.</summary>
    internal int SentOverheadChars { get; set; }

    internal LLMClient()
    {
        useModeSettings = true;
        Conversation = new List<ChatMessage>();
        TlsConfig.EnsureModernProtocols();
    }

    public LLMClient(string llmEndpoint, string key, string mdl) : this()
    {
        useModeSettings = false;
        provider = new LlmProvider { ServerUrl = llmEndpoint, ApiKey = key };
        model = mdl;
    }

    // A title can still be running when the next turn switches providers.
    internal LLMClient CreateTitleClient()
    {
        var title = new LLMClient(provider.ServerUrl, provider.ApiKey, model);
        title.provider.Type = provider.Type;
        title.provider.ChatGPT = provider.ChatGPT;
        return title;
    }

    public static LLMClient CreateFromConfig(string modeId = ModeIds.Agent)
    {
        OnboardingWizardForm.ShowIfNeeded();
        var client = new LLMClient();
        if (client.SelectMode(modeId))
            return client;

        MessageBox.Show(MissingProvider,
            "NyoCoder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return null;
    }

    private bool SelectMode(string modeId)
    {
        if (useModeSettings)
        {
            var mode = ModeRegistry.Get(modeId);
            var selected = ConfigHandler.GetProvider(mode.Provider);
            if (selected == null || TextNormalization.IsNullOrWhiteSpace(selected.Endpoint))
                return false;
            if (provider != selected || model != mode.Model)
                ResetContextInjections();
            provider = selected;
            model = mode.Model ?? "";
        }
        return true;
    }

    /// <summary>Between a user message's hidden context and the text the user typed.</summary>
    internal const string ContextSeparator = "\n\n---\n\n";

    public sealed class ChatMessage
    {
        public string Role;
        public string Content;

        // Hidden context sent ahead of a user message (editor state, Auto-RAG snippets),
        // kept apart so a saved chat shows only what was typed. Null when there is none.
        public string Context;
        public string Image;
        public string ImageMime;
        public List<ToolHandler.ToolCall> ToolCalls;
        internal JArray ReasoningItems;
        public string ToolCallId;

        public ChatMessage()
        {
        }

        public ChatMessage(string role, string content)
        {
            Role = role;
            Content = content;
            ToolCalls = new List<ToolHandler.ToolCall>();
        }

        /// <summary>A copy to change without changing this one (ToolCalls is shared, as before).</summary>
        public ChatMessage Clone()
        {
            return (ChatMessage)MemberwiseClone();
        }
    }

    public struct LLMCompletionResponse
    {
        public string Content;
        public List<ToolHandler.ToolCall> ToolCalls;
        internal JArray ReasoningItems;
        public string FinishReason;

        public LLMCompletionResponse(string content, List<ToolHandler.ToolCall> toolCalls, string finishReason)
        {
            Content = content;
            ToolCalls = toolCalls ?? new List<ToolHandler.ToolCall>();
            FinishReason = finishReason;
            ReasoningItems = null;
        }
    }

    /// <summary>The text a message is sent with: its hidden context, if any, ahead of its content.</summary>
    internal static string SentContent(ChatMessage message)
    {
        if (string.IsNullOrEmpty(message.Context))
            return message.Content;
        return message.Context + ContextSeparator + message.Content;
    }

    public void ProcessConversation(
        string userMessage,
        string image,
        Action<string> outputCallback = null,
        Func<bool> stopRequested = null,
        Action<int> onSummarized = null,
        string modeId = ModeIds.Agent,
        Func<string> dequeueSteerMessage = null,
        Action startBlock = null,
        string context = null,
        bool offerBackground = false,
        string imageMime = null)
    {
        FilesModifiedThisTurn = false;
        _offerBackground = offerBackground;

        // A summary left as the last message (a stopped turn's prompt was dropped with
        // the summary it carried) rides on this prompt, so two user messages never follow.
        string summary = TakeTrailingSummary(this.Conversation);
        if (summary != null)
            context = string.IsNullOrEmpty(context) ? summary : summary + "\n\n" + context;

        // Add user message
        ChatMessage userMsg = new ChatMessage
        {
            Role = "user",
            Content = userMessage,
            Context = context,
            Image = image,
            ImageMime = imageMime
        };
        this.Conversation.Add(userMsg);

        RunTurn(outputCallback, stopRequested, onSummarized, modeId, dequeueSteerMessage, startBlock);
    }

    // The main chat offers run_in_background; plan steps, build fixes and summaries don't.
    private bool _offerBackground;

    /// <summary>
    /// The background jobs of the chat whose conversation thread this is, when this turn
    /// offers run_in_background; otherwise null.
    /// </summary>
    private BackgroundJobs OfferedJobs
    {
        get
        {
            ChatContext chat = ChatContext.Current;
            return _offerBackground && chat != null ? chat.Jobs : null;
        }
    }

    /// <summary>The plan of the chat whose conversation thread this is, or null.</summary>
    private static StepPlanner CurrentPlanner
    {
        get
        {
            ChatContext chat = ChatContext.Current;
            return chat != null ? chat.Planner : null;
        }
    }

    /// <summary>
    /// A turn the chat starts itself, with nothing typed: it gives the model the results of
    /// background jobs that finished while the chat was idle, and runs until the reply is
    /// done. False when none were waiting.
    /// </summary>
    public bool ProcessBackgroundResults(
        Action<string> outputCallback,
        Func<bool> stopRequested,
        Action<int> onSummarized,
        string modeId,
        Func<string> dequeueSteerMessage,
        Action startBlock)
    {
        FilesModifiedThisTurn = false;
        _offerBackground = true;

        if (!InjectPendingSteerMessages(dequeueSteerMessage, outputCallback, startBlock))
            return false;

        // A summary left as the last message rides on the results, as on a prompt.
        int last = this.Conversation.Count - 1;
        ChatMessage results = this.Conversation[last];
        this.Conversation.RemoveAt(last);
        string summary = TakeTrailingSummary(this.Conversation);
        if (summary != null)
            results.Context = summary;
        this.Conversation.Add(results);

        if (outputCallback != null)
        {
            if (startBlock != null) startBlock();
            outputCallback("Assistant: \n");
        }
        RunTurn(outputCallback, stopRequested, onSummarized, modeId, dequeueSteerMessage, startBlock);
        return true;
    }

    /// <summary>The requests of a turn whose user message is in place, until the reply (and any steering after it) is done.</summary>
    private void RunTurn(
        Action<string> outputCallback,
        Func<bool> stopRequested,
        Action<int> onSummarized,
        string modeId,
        Func<string> dequeueSteerMessage,
        Action startBlock)
    {
        // Resolve once per turn, including background results and Plan handing off to Agent.
        if (!SelectMode(modeId))
        {
            if (outputCallback != null) outputCallback(MissingProvider);
            return;
        }

        ChatBlockDisplayMode toolCallDisplay = ConfigHandler.GetToolCallDisplayMode();
        ChatBlockDisplayMode toolOutputDisplay = ConfigHandler.GetToolOutputDisplayMode();
        int maxConsecutiveFailedToolCalls = ConfigHandler.GetMaxConsecutiveFailedToolCalls();
        int consecutiveFailedToolCalls = 0;

        while (true)
        {
            if (stopRequested != null && stopRequested())
            {
                EndStoppedTurn(null, outputCallback, startBlock);
                return;
            }

            // Check context usage before every LLM call — not just after tool batches.
            // This covers text-only turns, the first call of a turn, and subagent
            // step conversations whose prompts may already exceed the threshold.
            TrySummarizeConversation(outputCallback, onSummarized, startBlock, modeId, stopRequested);

            // Stream tool calls with explicit open/close markers for the chat UI.
            // Hidden: announce name only (no argument body); Expander starts expanded in ChatTurn.
            Action<ToolHandler.ToolCall> toolCallStreamCallback = null;
            bool toolCallUiOpen = false;
            if (outputCallback != null)
            {
                toolCallStreamCallback = (toolCall) =>
                {
                    if (!string.IsNullOrEmpty(toolCall.Name) && string.IsNullOrEmpty(toolCall.Arguments))
                    {
                        if (toolCallUiOpen)
                            outputCallback("[/tool call]\n");

                        if (startBlock != null) startBlock();
                        outputCallback("[tool call] " + toolCall.Name + "\n");
                        toolCallUiOpen = true;
                    }
                    else if (!string.IsNullOrEmpty(toolCall.Arguments)
                        && toolCallDisplay != ChatBlockDisplayMode.Hidden)
                    {
                        outputCallback(toolCall.Arguments);
                    }
                };
            }

            LLMCompletionResponse response = sendMessages(this.Conversation, outputCallback, toolCallStreamCallback, stopRequested, modeId, startBlock);

            if (toolCallUiOpen)
                outputCallback("[/tool call]\n");

            if ((stopRequested != null && stopRequested()) || response.FinishReason == "stopped")
            {
                // Keep the text streamed so far; half-streamed tool calls are dropped.
                EndStoppedTurn(response.Content, outputCallback, startBlock);
                return;
            }

            if (response.FinishReason == "request_failed") return;

            if (response.ToolCalls != null && response.ToolCalls.Count > 0)
            {
                // Add assistant tool call message
                ChatMessage assistantCall = new ChatMessage
                {
                    Role = "assistant",
                    // Keep any text the model sent alongside the calls so it stays in history.
                    Content = response.Content ?? string.Empty,
                    ToolCalls = response.ToolCalls,
                    ReasoningItems = response.ReasoningItems
                };
                this.Conversation.Add(assistantCall);

                for (int i = 0; i < response.ToolCalls.Count; i++)
                {
                    ToolHandler.ToolCall call = response.ToolCalls[i];

                    int exitCode = 0;
                    string toolContent;
                    string toolImage = null;
                    string toolImageMime = null;
                    bool ran = false;
                    ApprovalResult approvalResult = ApprovalResult.Approved;

                    if (stopRequested != null && stopRequested())
                    {
                        EndStoppedTurn(null, outputCallback, startBlock);
                        return;
                    }

                    // Only tools offered to the model may run: one turned Off, or left out of
                    // this mode (e.g. Plan), is refused before Jev or the approval prompt.
                    bool enabled = ModeRegistry.IsToolEnabled(modeId, call.Name);
                    bool autoApproval = enabled && ConfigHandler.IsAutoToolApproval(call.Name);
                    try
                    {
                        if (autoApproval)
                        {
                            JevGateDecision decision = JevDecisionClient.Decide(
                                call.Name,
                                call.Arguments,
                                ToolDefinitions.GetToolDescription(call.Name),
                                RecentMessagesForDecision(this.Conversation));
                            JevGate.Begin(decision, ConfigHandler.GetShowJevConfidence());
                            if (JevGate.Allowed && outputCallback != null)
                            {
                                if (startBlock != null) startBlock();
                                outputCallback(JevGate.AutoAllowedLine(call.Name) + "\n");
                            }
                        }

                        // Pre-execution approval (file-edit tools approve after diff preview instead).
                        // Automatic tools ask Jev first; confirm falls through to this prompt.
                        if (!enabled)
                        {
                            // Never ran: neither counts nor resets consecutive failures.
                            exitCode = -1;
                            toolContent = ToolHandler.FormatCommandResult(
                                call.Name,
                                "error: tool '" + call.Name + "' is not enabled in this mode.",
                                exitCode);
                        }
                        else if (ConfigHandler.RequiresApprovalBeforeExecute(call.Name))
                        {
                            // Escaped backslashes out of the way first, so a path like C:\new
                            // isn't shown with \n as a line break.
                            string formattedArguments = call.Arguments
                                .Replace("\\\\", "\u0000")
                                .Replace("\\n", "\n")
                                .Replace("\\r", "\r")
                                .Replace("\\t", "\t")
                                .Replace("\\\"", "\"")
                                .Replace("\\'", "'")
                                .Replace("\u0000", "\\");

                            approvalResult = ToolApprovalService.Request(call.Name, formattedArguments);

                            if (approvalResult == ApprovalResult.Stopped)
                            {
                                EndStoppedTurn(null, outputCallback, startBlock);
                                return;
                            }
                            else if (approvalResult == ApprovalResult.Rejected)
                            {
                                // User declined - return cancellation message
                                exitCode = -1;
                                toolContent = ToolHandler.FormatCommandResult(
                                    call.Name,
                                    "Tool execution was cancelled by the user.",
                                    exitCode
                                );
                            }
                            else
                            {
                                // User approved - execute the tool
                                ran = RunTool(call, modeId, out toolContent, out exitCode, out toolImage, out toolImageMime);
                            }
                        }
                        else
                        {
                            // Execute the requested tool and capture its output
                            ran = RunTool(call, modeId, out toolContent, out exitCode, out toolImage, out toolImageMime);
                        }

                        if (exitCode != 0 && stopRequested != null && stopRequested())
                        {
                            EndStoppedTurn(null, outputCallback, startBlock);
                            return;
                        }

                        ConsecutiveToolFailures.Record(
                            ref consecutiveFailedToolCalls, maxConsecutiveFailedToolCalls, ran, exitCode);

                        toolImage = ImageEncoder.Prepare(toolImage, ref toolImageMime, ref toolContent);
                        ChatMessage toolMsg = new ChatMessage
                        {
                            Role = "tool",
                            Content = toolContent,
                            ToolCallId = call.Id,
                            Image = toolImage,
                            ImageMime = toolImageMime
                        };
                        this.Conversation.Add(toolMsg);

                        if (exitCode == 0 && ToolDefinitions.IsFileModifyingTool(call.Name))
                            FilesModifiedThisTurn = true;

                        // Output tool result (Hidden = exit-code stub; Shown/Collapsed = full Expander markers)
                        if (outputCallback != null)
                        {
                            if (startBlock != null) startBlock();
                            if (toolOutputDisplay == ChatBlockDisplayMode.Hidden)
                            {
                                outputCallback("[tool output]\nExit Code: " + exitCode + "\n");
                            }
                            else
                            {
                                outputCallback("[tool output]\n" + (toolContent ?? "").TrimEnd() + "\n[/tool output]\n");
                            }
                        }
                        if (toolImage != null && ImageReceived != null)
                            ImageReceived(toolImage);
                    }
                    finally
                    {
                        if (autoApproval)
                            JevGate.Clear();
                    }

                }

                if (maxConsecutiveFailedToolCalls > 0
                    && consecutiveFailedToolCalls >= maxConsecutiveFailedToolCalls)
                {
                    if (outputCallback != null)
                    {
                        if (startBlock != null) startBlock();
                        outputCallback("[Stopped: " + consecutiveFailedToolCalls + " consecutive tool calls failed]\n");
                    }
                    break;
                }

                if (InjectPendingSteerMessages(dequeueSteerMessage, outputCallback, startBlock))
                {
                    if (outputCallback != null)
                    {
                        if (startBlock != null) startBlock();
                        outputCallback("Assistant: \n");
                    }
                    continue;
                }

                // Check if we need to summarize before the next LLM call
                TrySummarizeConversation(outputCallback, onSummarized, startBlock, modeId, stopRequested);

                // Check if a plan was just created — break so the caller can orchestrate step execution
                StepPlanner planner = CurrentPlanner;
                if (planner != null && planner.PlanRequiresExecution)
                {
                    if (outputCallback != null)
                    {
                        if (startBlock != null) startBlock();
                        outputCallback("[Plan created — executing steps...]\n");
                    }
                    break;
                }

                // Mid-turn manage_plan advanced/completed the current step — break so
                // StepExecutor can keep the last message and move to the next step.
                if (planner != null && planner.StepTurnEnded)
                    break;

                // Pad now so the next stream's first output (text or otherwise) starts on a
                // fresh block after the tool output; a following StartBlock becomes a no-op.
                if (outputCallback != null && startBlock != null)
                    startBlock();

                // Run loop again so assistant can ingest tool output
                continue;
            }

            // Add assistant message
            ChatMessage assistantMsg = new ChatMessage
            {
                Role = "assistant",
                Content = response.Content
            };
            this.Conversation.Add(assistantMsg);

            if (InjectPendingSteerMessages(dequeueSteerMessage, outputCallback, startBlock))
            {
                if (outputCallback != null)
                {
                    if (startBlock != null) startBlock();
                    outputCallback("Assistant: \n");
                }
                continue;
            }

            break;
        }
    }

    /// <summary>
    /// Leaves a stopped turn in a state every server accepts, so the saved chat can be
    /// reopened and continued: each tool call that got no result gets a "cancelled"
    /// result (strict servers reject a tool call without one), and then the text streamed
    /// so far is kept as the reply. With no text, a trailing user message (this turn's
    /// prompt or a steer) is dropped, since a following prompt would make two user
    /// messages in a row. A summary message is kept: it holds the earlier conversation.
    /// So is a summary riding on the dropped prompt's hidden context: it goes back as a
    /// summary message, which the next prompt takes (TakeTrailingSummary).
    /// </summary>
    private void EndStoppedTurn(string partialReply, Action<string> outputCallback, Action startBlock)
    {
        if (outputCallback != null)
        {
            if (startBlock != null) startBlock();
            outputCallback("[Session stopped by user]\n");
        }

        List<ChatMessage> conversation = this.Conversation;

        int callIndex = -1;
        for (int i = conversation.Count - 1; i >= 0 && callIndex < 0; i--)
        {
            if (IsRole(conversation[i], "user"))
                break;
            if (IsRole(conversation[i], "assistant") && conversation[i].ToolCalls != null
                && conversation[i].ToolCalls.Count > 0)
                callIndex = i;
        }
        if (callIndex >= 0)
        {
            Dictionary<string, bool> answered = new Dictionary<string, bool>();
            for (int i = callIndex + 1; i < conversation.Count; i++)
            {
                if (IsRole(conversation[i], "tool") && conversation[i].ToolCallId != null)
                    answered[conversation[i].ToolCallId] = true;
            }
            foreach (ToolHandler.ToolCall call in conversation[callIndex].ToolCalls)
            {
                if (call.Id != null && answered.ContainsKey(call.Id))
                    continue;
                conversation.Add(new ChatMessage
                {
                    Role = "tool",
                    Content = ToolHandler.FormatCommandResult(call.Name, "Tool execution was cancelled by the user.", -1),
                    ToolCallId = call.Id
                });
            }
        }

        if (!string.IsNullOrEmpty(partialReply))
        {
            conversation.Add(new ChatMessage("assistant", partialReply));
            return;
        }

        int last = conversation.Count - 1;
        if (last >= 0 && IsRole(conversation[last], "user")
            && !(conversation[last].Content ?? string.Empty).StartsWith(SummaryHeader, StringComparison.Ordinal))
        {
            string context = conversation[last].Context ?? string.Empty;
            conversation.RemoveAt(last);

            int end = context.StartsWith(SummaryHeader, StringComparison.Ordinal)
                ? context.IndexOf(SummaryEnd, StringComparison.Ordinal) : -1;
            if (end > 0)
                conversation.Add(new ChatMessage("user", context.Substring(0, end) + NextMessageHint));
        }
    }

    /// <summary>
    /// Runs the call, or, when it asks to and may, starts it as a background job: its result
    /// then says so, and the real one comes later (see InjectPendingSteerMessages). Over the
    /// mode's limit the call fails instead.
    /// </summary>
    private bool RunTool(ToolHandler.ToolCall call, string modeId, out string toolContent, out int exitCode,
        out string toolImage, out string toolImageMime)
    {
        BackgroundJobs jobs = OfferedJobs;
        if (jobs == null || !BackgroundJobs.Requested(call, modeId))
            return ToolHandler.ExecuteToolCall(call, modeId, out toolContent, out exitCode, out toolImage, out toolImageMime);

        toolImage = null;
        toolImageMime = null;
        int limit = ModeRegistry.GetMaxBackgroundJobs(modeId);
        int number = jobs.Start(call, modeId, limit);
        if (number == 0)
        {
            exitCode = -1;
            toolContent = ToolHandler.FormatCommandResult(call.Name, "error: background job limit (" + limit + ") reached.", exitCode);
        }
        else
        {
            exitCode = 0;
            toolContent = ToolHandler.FormatCommandResult(call.Name, BackgroundJobs.StartedText(number), exitCode);
        }
        return true;
    }

    /// <summary>
    /// Stop killed these jobs: their "started" results say so, in case the chat goes on.
    /// On the conversation thread.
    /// </summary>
    internal void MarkStoppedJobs(List<int> numbers)
    {
        foreach (int number in numbers)
        {
            string started = BackgroundJobs.StartedText(number);
            for (int i = this.Conversation.Count - 1; i >= 0; i--)
            {
                ChatMessage message = this.Conversation[i];
                if (IsRole(message, "tool") && (message.Content ?? string.Empty).EndsWith(started, StringComparison.Ordinal))
                {
                    message.Content += BackgroundJobs.StoppedNote;
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Adds finished background jobs' results (main chat only) and queued steering messages
    /// as one user turn: results first, then several queued messages joined, since some chat
    /// templates reject two user messages in a row. Returns true if anything was added.
    /// Must only be called when the conversation is in a valid state (after a full tool
    /// batch or after an assistant text message — never between tool_call and tool results).
    /// A result doesn't count toward consecutive tool failures.
    /// </summary>
    private bool InjectPendingSteerMessages(Func<string> dequeueSteer, Action<string> outputCallback, Action startBlock = null)
    {
        ChatMessage message = new ChatMessage("user", null);
        StringBuilder joined = new StringBuilder();

        BackgroundJobs jobs = OfferedJobs;
        List<BackgroundJobs.Result> results = jobs != null ? jobs.TakeFinished() : new List<BackgroundJobs.Result>();
        bool hideToolOutput = ConfigHandler.GetToolOutputDisplayMode() == ChatBlockDisplayMode.Hidden;
        foreach (BackgroundJobs.Result result in results)
        {
            string block = BackgroundJobs.ResultText(result);
            result.Image = ImageEncoder.Prepare(result.Image, ref result.ImageMime, ref block);
            if (joined.Length > 0)
                joined.Append("\n\n");
            joined.Append(block);
            if (result.Image != null) // at most one (see TakeFinished)
            {
                message.Image = result.Image;
                message.ImageMime = result.ImageMime;
            }
            if (outputCallback != null)
            {
                if (startBlock != null) startBlock();
                outputCallback(hideToolOutput
                    ? "[tool output]\nExit Code: " + result.ExitCode + "\n"
                    : "[tool output]\n" + block.TrimEnd() + "\n[/tool output]\n");
            }
            if (result.Image != null && ImageReceived != null)
                ImageReceived(result.Image);
        }

        string msg;
        while (dequeueSteer != null && !string.IsNullOrEmpty(msg = dequeueSteer()))
        {
            if (joined.Length > 0)
                joined.Append("\n\n");
            joined.Append(msg);
            if (outputCallback != null)
            {
                if (startBlock != null) startBlock();
                outputCallback("[steer] User: " + msg + "\n");
            }
        }

        if (joined.Length == 0)
            return false;

        message.Content = joined.ToString();
        this.Conversation.Add(message);
        return true;
    }

    // Returns whether the context contains images. Live previews retain their own references.
    internal static bool LimitImages(List<ChatMessage> messages, int limit)
    {
        int images = 0;
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            ChatMessage message = messages[i];
            if (string.IsNullOrEmpty(message.Image)) continue;
            images++;
            if (limit <= 0 || images <= limit) continue;

            message.Image = null;
            message.ImageMime = null;
            const string note = "[Image removed]";
            message.Content = string.IsNullOrEmpty(message.Content) ? note : message.Content + "\n" + note;
        }
        return images > 0;
    }

    internal static bool IsRole(ChatMessage message, string role)
    {
        return string.Equals(message.Role, role, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Sum of message content, a flat estimate per image, and tool-call name/arguments.
    /// </summary>
    internal int GetConversationCharacterCount(List<ChatMessage> conversation)
    {
        int count = 0;
        foreach (var msg in conversation)
            count += GetMessageCharacterCount(msg);
        return count;
    }

    private static int GetMessageCharacterCount(ChatMessage msg)
    {
        int count = 0;
        string content = SentContent(msg);
        if (!string.IsNullOrEmpty(content))
            count += content.Length;

        if (!string.IsNullOrEmpty(msg.Image))
            count += ContextEngine.ImageCharEstimate;

        if (msg.ToolCalls != null)
        {
            foreach (var toolCall in msg.ToolCalls)
            {
                if (!string.IsNullOrEmpty(toolCall.Name))
                    count += toolCall.Name.Length;
                if (!string.IsNullOrEmpty(toolCall.Arguments))
                    count += toolCall.Arguments.Length;
            }
        }
        return count;
    }

    /// <summary>
    /// Asks the model for a short chat title from the first exchange. Null when the
    /// request fails. Silent and tool-free, like the summary.
    /// </summary>
    public string GenerateTitle(string prompt, string reply)
    {
        const int excerpt = 1000;
        Func<string, string> cut = text =>
            text == null ? string.Empty : text.Length <= excerpt ? text : text.Substring(0, excerpt);

        List<ChatMessage> request = new List<ChatMessage>
        {
            new ChatMessage("user",
                "Write a short title (3 to 6 words) for a chat that begins with the exchange below. " +
                "Reply with the title only, no quotes or punctuation at the end.\n\n" +
                "User: " + cut(prompt) + "\n\nAssistant: " + cut(reply))
        };

        LLMCompletionResponse response = sendMessages(
            request,
            outputCallback: null,
            toolCallCallback: null,
            stopRequested: null,
            modeId: ModeIds.Agent,
            startBlock: null,
            includeTools: false,
            includeContextInjections: false);
        if (response.FinishReason == "request_failed")
            return null;
        return response.Content;
    }

    private static List<JevContextMessage> RecentMessagesForDecision(List<ChatMessage> conversation)
    {
        var selected = new List<JevContextMessage>();
        if (conversation == null || conversation.Count == 0)
            return selected;

        int start = conversation.Count - JevDecisionClient.RecentMessageCount;
        if (start < 0)
            start = 0;
        for (int i = start; i < conversation.Count; i++)
            selected.Add(ToJevContextMessage(conversation[i]));
        return selected;
    }

    private static JevContextMessage ToJevContextMessage(ChatMessage message)
    {
        string text = message.Content ?? string.Empty;
        if (message.ToolCalls != null)
        {
            for (int i = 0; i < message.ToolCalls.Count; i++)
            {
                if (text.Length > 0)
                    text += "\n";
                text += (message.ToolCalls[i].Name ?? string.Empty)
                    + " "
                    + (message.ToolCalls[i].Arguments ?? string.Empty);
            }
        }

        return new JevContextMessage
        {
            Role = message.Role ?? string.Empty,
            Text = text
        };
    }
}
}
