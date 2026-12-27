using System;
using System.Collections.Generic;

namespace NyoCoder
{
/// <summary>
/// Keeping the conversation inside the context window: clearing old tool output,
/// summarizing older messages, and carrying a summary into the next prompt.
/// </summary>
public partial class LLMClient
{
    /// <summary>
    /// Checks context usage and, if over the threshold, first clears old tool output
    /// (see ClearOldToolOutputs); if that is not enough, summarizes the conversation
    /// in place. Either way the UI is notified via <paramref name="onSummarized"/>.
    /// Safe to call before every LLM request.
    /// </summary>
    private void TrySummarizeConversation(Action<string> outputCallback, Action<int> onSummarized, Action startBlock, string modeId, Func<bool> stopRequested)
    {
        bool hasImages = LimitImages(Conversation, ConfigHandler.MaxContextImages);
        int startChars = GetConversationCharacterCount(this.Conversation);
        // The streaming token counter sees text only. Include retained images before sending.
        if (hasImages && onSummarized != null)
            onSummarized(startChars);
        if (!ShouldSummarize(startChars, modeId))
            return;

        if (ClearOldToolOutputs(this.Conversation, modeId))
        {
            if (outputCallback != null)
            {
                if (startBlock != null) startBlock();
                outputCallback("[Conversation compacted - continuing...]\n");
            }
            if (onSummarized != null)
                onSummarized(GetConversationCharacterCount(this.Conversation));
            return;
        }

        if (outputCallback != null)
        {
            if (startBlock != null) startBlock();
            outputCallback("[Context usage high - compacting conversation...]\n");
        }

        // The latest user message is never summarized away: the model gets what was
        // typed. A cut past it (one long agent turn) summarizes the turn's work too,
        // and the prompt goes back on top with the summary as its hidden context.
        int promptIndex = LatestPromptIndex(this.Conversation);
        int keepFrom = RecentKeepStart(this.Conversation, KeepRecentChars());
        // Only with work after the prompt to summarize; a new prompt alone stays as it is.
        bool keepPrompt = promptIndex >= 0 && keepFrom > promptIndex + 1;
        if (promptIndex >= 0 && !keepPrompt)
            keepFrom = Math.Min(keepFrom, promptIndex);
        string summary = keepFrom > 0
            ? SummarizeConversation(this.Conversation.GetRange(0, keepFrom), stopRequested)
            : null;

        // Stopped mid-summary: leave the conversation as it was; the turn ends next.
        if (stopRequested != null && stopRequested())
            return;

        if (string.IsNullOrEmpty(summary))
        {
            int dropped = DropOldestMessagesUntilFit(this.Conversation, modeId);

            // Last resort: this turn's own tool output, all but the newest result.
            if (ShouldSummarize(GetConversationCharacterCount(this.Conversation), modeId))
                ClearCurrentTurnToolOutputs(this.Conversation);

            if (outputCallback != null)
            {
                if (dropped > 0)
                {
                    if (startBlock != null) startBlock();
                    outputCallback("[Compaction failed - dropped older messages]\n");
                }
                if (ShouldSummarize(GetConversationCharacterCount(this.Conversation), modeId))
                {
                    if (startBlock != null) startBlock();
                    outputCallback("[Compaction failed - current turn still exceeds the context window]\n");
                }
            }
            int endChars = GetConversationCharacterCount(this.Conversation);
            if (endChars != startChars && onSummarized != null)
                onSummarized(endChars);
            return;
        }

        ResetContextInjections();   // The prefix changes anyway.
        if (keepPrompt)
            ReplaceWithSummaryKeepingPrompt(this.Conversation, promptIndex, keepFrom, summary);
        else
            ReplaceWithSummary(this.Conversation, keepFrom, summary);

        if (outputCallback != null)
        {
            if (startBlock != null) startBlock();
            outputCallback("[Conversation compacted - continuing...]\n");
        }

        // The kept messages can still be over (a huge newest tool result): clear this
        // turn's tool output too, all but the newest.
        if (ShouldSummarize(GetConversationCharacterCount(this.Conversation), modeId))
        {
            ClearCurrentTurnToolOutputs(this.Conversation);
            if (outputCallback != null && ShouldSummarize(GetConversationCharacterCount(this.Conversation), modeId))
            {
                if (startBlock != null) startBlock();
                outputCallback("[Compaction failed - current turn still exceeds the context window]\n");
            }
        }

        // Notify UI to reset character count
        if (onSummarized != null)
            onSummarized(GetConversationCharacterCount(this.Conversation));
    }

    /// <summary>
    /// Clearing old tool output is enough to skip summarizing once usage is at or
    /// under this share of the context window.
    /// </summary>
    private const double ClearToolOutputTarget = 0.60;

    /// <summary>
    /// Share of the context window kept verbatim after summarizing: the most recent
    /// messages up to this size stay, and only the older ones are summarized.
    /// </summary>
    private const double KeepRecentShare = 0.10;

    /// <summary>The kept-recent budget in characters; 0 with no window size set.</summary>
    private static int KeepRecentChars()
    {
        int? contextWindowSize = ConfigHandler.ContextWindowSize;
        if (!contextWindowSize.HasValue || contextWindowSize.Value <= 0)
            return 0;
        return (int)(contextWindowSize.Value * KeepRecentShare) * ContextEngine.CharsPerToken;
    }

    private const string SummaryHeader = "[Previous conversation summary]\n";

    private const string SummaryEnd = "\n\n[End of summary. The conversation continues from here.]";

    private const string RecentFollowHint = "\n\n[Continue from this context. The most recent messages follow.]";

    private const string NextMessageHint = "\n\n[Continue from this context. The user's next message follows.]";

    /// <summary>
    /// When a stopped turn's prompt was dropped with the summary it carried
    /// (EndStoppedTurn), the conversation ends with the summary as its own user
    /// message. That message is removed and
    /// returned as hidden context for the new prompt, since some chat templates reject
    /// two user messages in a row. It stays in the conversation until then, so a chat
    /// saved in between keeps it. Null when the conversation does not end with a summary.
    /// </summary>
    private static string TakeTrailingSummary(List<ChatMessage> conversation)
    {
        if (conversation == null || conversation.Count == 0)
            return null;

        ChatMessage last = conversation[conversation.Count - 1];
        string content = last.Content ?? string.Empty;
        if (!IsRole(last, "user") || !content.StartsWith(SummaryHeader, StringComparison.Ordinal))
            return null;

        if (content.EndsWith(NextMessageHint, StringComparison.Ordinal))
            content = content.Substring(0, content.Length - NextMessageHint.Length);
        conversation.RemoveAt(conversation.Count - 1);

        string block = content + SummaryEnd;
        return string.IsNullOrEmpty(last.Context) ? block : block + "\n\n" + last.Context;
    }

    /// <summary>
    /// Where the messages kept verbatim after summarizing start: the earliest index
    /// whose messages from there to the end fit in <paramref name="budgetChars"/>, at
    /// a boundary the summary joins cleanly. A user message takes the summary as its
    /// hidden context; an assistant message after a tool result or another assistant
    /// message (mid-turn) follows a summary message. An assistant message right after
    /// a user message is not a boundary: the summary request would then follow that
    /// user message, and some chat templates reject two user messages in a row.
    /// Index 0 is never chosen, so something is always summarized. Returns
    /// conversation.Count when nothing fits, which summarizes everything.
    /// </summary>
    private static int RecentKeepStart(List<ChatMessage> conversation, int budgetChars)
    {
        int keepFrom = conversation.Count;
        int tail = 0;
        for (int i = conversation.Count - 1; i > 0; i--)
        {
            tail += GetMessageCharacterCount(conversation[i]);
            if (tail > budgetChars)
                break;
            if (IsRole(conversation[i], "user")
                || (IsRole(conversation[i], "assistant") && !IsRole(conversation[i - 1], "user")))
                keepFrom = i;
        }
        return keepFrom;
    }

    /// <summary>
    /// Replaces the messages before <paramref name="keepFrom"/> with the summary. When
    /// the kept messages start with a user message, the summary goes ahead of that
    /// message's hidden context, so what the user typed stays as it was; otherwise a
    /// summary message comes first.
    /// </summary>
    private static void ReplaceWithSummary(List<ChatMessage> conversation, int keepFrom, string summary)
    {
        List<ChatMessage> recent = conversation.GetRange(keepFrom, conversation.Count - keepFrom);
        conversation.Clear();

        if (recent.Count > 0 && IsRole(recent[0], "user"))
        {
            ChatMessage first = recent[0];
            string block = SummaryHeader + summary + SummaryEnd;
            first.Context = string.IsNullOrEmpty(first.Context) ? block : block + "\n\n" + first.Context;
        }
        else
        {
            conversation.Add(new ChatMessage("user",
                SummaryHeader + summary + RecentFollowHint));
        }
        conversation.AddRange(recent);
    }

    /// <summary>
    /// Replaces everything before <paramref name="keepFrom"/> with the summary, except
    /// the prompt at <paramref name="promptIndex"/>, which comes first again exactly as
    /// typed. The summary covers the prompt's earlier hidden context (it was sent with
    /// it), so it replaces that context. The kept messages start with an assistant
    /// message (RecentKeepStart), which follows the prompt cleanly; with none kept,
    /// the prompt alone is sent and the model carries on from the summary.
    /// </summary>
    private static void ReplaceWithSummaryKeepingPrompt(List<ChatMessage> conversation, int promptIndex, int keepFrom, string summary)
    {
        ChatMessage prompt = conversation[promptIndex];
        List<ChatMessage> recent = conversation.GetRange(keepFrom, conversation.Count - keepFrom);
        conversation.Clear();

        prompt.Context = SummaryHeader + summary + SummaryEnd;
        conversation.Add(prompt);
        conversation.AddRange(recent);
    }

    /// <summary>
    /// Index of the latest user message the user typed (a summary message doesn't
    /// count), or -1 when there is none.
    /// </summary>
    private static int LatestPromptIndex(List<ChatMessage> conversation)
    {
        for (int i = conversation.Count - 1; i >= 0; i--)
        {
            if (IsRole(conversation[i], "user"))
                return (conversation[i].Content ?? string.Empty).StartsWith(SummaryHeader, StringComparison.Ordinal) ? -1 : i;
        }
        return -1;
    }

    private const string ToolOutputHeaderEnd = "\nOutput:\n";

    private const string ClearedToolOutput = "[Output cleared to save context]";

    /// <summary>
    /// Clears tool results before the latest user message, oldest first, until usage
    /// is at or under ClearToolOutputTarget. The tool calls stay, so the model still
    /// sees what it ran; results already cleared are skipped. Returns true when usage
    /// ended under the target.
    /// </summary>
    private bool ClearOldToolOutputs(List<ChatMessage> conversation, string modeId)
    {
        int end = LatestUserIndex(conversation);
        int chars = GetConversationCharacterCount(conversation);

        for (int i = 0; i < end && !IsUnderClearTarget(chars, modeId); i++)
        {
            int saved;
            if (TryClearToolOutput(conversation, i, out saved))
                chars -= saved;
        }
        return IsUnderClearTarget(chars, modeId);
    }

    /// <summary>
    /// Clears this turn's tool results (after the latest user message), all but the
    /// newest, which the model is acting on.
    /// </summary>
    private static void ClearCurrentTurnToolOutputs(List<ChatMessage> conversation)
    {
        int newest = -1;
        for (int i = conversation.Count - 1; i >= 0 && newest < 0; i--)
        {
            if (IsRole(conversation[i], "tool"))
                newest = i;
        }

        int saved;
        for (int i = LatestUserIndex(conversation) + 1; i < newest; i++)
            TryClearToolOutput(conversation, i, out saved);
    }

    /// <summary>
    /// Replaces a tool result's output (and any image) with a short note, keeping the
    /// "Exit Code:" header. False when it is not a tool result or would not get
    /// smaller.
    /// </summary>
    private static bool TryClearToolOutput(List<ChatMessage> conversation, int index, out int savedChars)
    {
        savedChars = 0;
        ChatMessage message = conversation[index];
        if (!IsRole(message, "tool"))
            return false;

        string content = message.Content ?? string.Empty;
        int header = content.IndexOf(ToolOutputHeaderEnd, StringComparison.Ordinal);
        string replacement = header >= 0
            ? content.Substring(0, header + ToolOutputHeaderEnd.Length) + ClearedToolOutput
            : ClearedToolOutput;

        int before = GetMessageCharacterCount(message);
        if (replacement.Length >= before)
            return false;

        message.Content = replacement;
        message.Image = null;
        message.ImageMime = null;
        savedChars = before - GetMessageCharacterCount(message);
        return true;
    }

    /// <summary>True when usage is at or under the tool-clearing target (false with no window size).</summary>
    private bool IsUnderClearTarget(int characterCount, string modeId)
    {
        int? contextWindowSize = ConfigHandler.ContextWindowSize;
        if (!contextWindowSize.HasValue || contextWindowSize.Value <= 0)
            return false;

        return ContextEngine.ApproximateTokens(characterCount, modeId, SentOverheadChars) <= contextWindowSize.Value * ClearToolOutputTarget;
    }

    /// <summary>Index of the latest user message, or 0 when there is none.</summary>
    private static int LatestUserIndex(List<ChatMessage> conversation)
    {
        for (int i = conversation.Count - 1; i >= 0; i--)
        {
            if (IsRole(conversation[i], "user"))
                return i;
        }
        return 0;
    }

    /// <summary>
    /// Drops messages older than the latest user turn until usage is under the
    /// summarize threshold. The latest user message and everything after it stay.
    /// The result always starts with a user message.
    /// </summary>
    private int DropOldestMessagesUntilFit(List<ChatMessage> conversation, string modeId)
    {
        int keepFrom = LatestUserIndex(conversation);

        // Keep dropping until a user message is at the front: an orphaned tool result
        // or a leading assistant message is rejected by strict servers and chat
        // templates. The latest user message (at keepFrom) always stops this.
        int dropped = 0;
        while (keepFrom > 0
            && (ShouldSummarize(GetConversationCharacterCount(conversation), modeId)
                || !IsRole(conversation[0], "user")))
        {
            conversation.RemoveAt(0);
            keepFrom--;
            dropped++;
        }
        return dropped;
    }

    /// <summary>
    /// Checks if summarization is needed based on total character count and context window size.
    /// Returns true if usage exceeds 90% and context window is configured.
    /// </summary>
    /// <param name="characterCount">Conversation character count; the mode's system prompt and tools are added.</param>
    /// <param name="modeId">The chat mode whose system prompt and tools are sent with the request.</param>
    /// <returns>True if summarization is needed, false otherwise.</returns>
    private bool ShouldSummarize(int characterCount, string modeId)
    {
        int? contextWindowSize = ConfigHandler.ContextWindowSize;
        if (!contextWindowSize.HasValue || contextWindowSize.Value <= 0)
            return false;

        int approximateTokens = ContextEngine.ApproximateTokens(characterCount, modeId, SentOverheadChars);
        double usage = (double)approximateTokens / contextWindowSize.Value;
        
        return usage >= 0.90; // 90% threshold
    }

    /// <summary>
    /// Summarizes the current conversation to reduce context usage.
    /// Appends a summary request to the conversation, gets the summary, and returns it.
    /// The summary LLM call is silent (no chat streaming), tool-free, and omits skill/external-tool prompt injections.
    /// </summary>
    public string SummarizeConversation(List<ChatMessage> conversation, Func<bool> stopRequested = null)
    {
        if (conversation == null || conversation.Count == 0)
            return string.Empty;

        // Add a request for summary to the existing conversation
        List<ChatMessage> summaryConversation = new List<ChatMessage>(conversation);
        summaryConversation.Add(new ChatMessage("user", 
            "Please provide a concise summary of our conversation so far. " +
            "Focus on: what was requested, what actions were taken (files, commands), " +
            "current state, and any pending tasks. Include key details like file paths."));

        LLMCompletionResponse response = sendMessages(
            summaryConversation,
            outputCallback: null,
            toolCallCallback: null,
            stopRequested: stopRequested,
            modeId: ModeIds.Agent,
            startBlock: null,
            includeTools: false,
            includeContextInjections: false);

        return response.Content ?? string.Empty;
    }
}
}
