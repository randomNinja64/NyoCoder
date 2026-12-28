using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyoCoder
{
public partial class LLMClient
{
    // AGENTS.md, skills and injector output, taken once per chat to keep the prompt cache valid.
    private string _contextSnapshot;
    private string _contextSnapshotKey;

    internal void ResetContextInjections()
    {
        _contextSnapshot = null;
        _contextSnapshotKey = null;
    }

    private string GetContextInjections(string modeId)
    {
        List<string> enabledTools = ToolDefinitions.GetEnabledToolNames(modeId);

        // A new tool set misses the cache anyway.
        string key = string.Join("\n", enabledTools.ToArray());
        if (_contextSnapshot == null || _contextSnapshotKey != key)
        {
            var sb = new StringBuilder();
            string instructions = ProjectInstructions.Load();
            if (instructions.Length > 0)
                sb.Append("\n\n").Append(instructions);
            if (SkillHandler.AnySkillToolEnabled(enabledTools))
                sb.Append("\n\n").Append(SkillHandler.GetContext(enabledTools));
            foreach (string injection in ExternalToolRegistry.GetContextInjections(enabledTools, modeId))
                sb.Append("\n\n").Append(injection);
            _contextSnapshot = sb.ToString();
            _contextSnapshotKey = key;
        }
        return _contextSnapshot;
    }

    LLMCompletionResponse sendMessages(
        List<ChatMessage> conversation,
        Action<string> outputCallback = null,
        Action<ToolHandler.ToolCall> toolCallCallback = null,
        Func<bool> stopRequested = null,
        string modeId = ModeIds.Agent,
        Action startBlock = null,
        bool includeTools = true,
        bool includeContextInjections = true)
    {
        LLMProvider api;
        switch ((provider.Type ?? "").Trim().ToLowerInvariant())
        {
            case "":
            case "chat-completions": api = new ChatCompletionsProvider(); break;
            case "chatgpt":
            case "responses": api = new ResponsesProvider(); break;
            default:
                if (outputCallback != null) outputCallback("Unknown provider type: " + provider.Type);
                return new LLMCompletionResponse("", null, "request_failed");
        }

        // Build payload
        JObject payload = new JObject();
        payload["model"] = model;

        // System message — includes mode-specific instructions and injected tool context
        var mode = ModeRegistry.Get(modeId);
        string systemPrompt = ModeRegistry.GetSystemPrompt(mode);
        if (includeContextInjections)
            systemPrompt += GetContextInjections(modeId);

        if (includeTools)
            payload["tools"] = ToolDefinitions.BuildToolsArray(modeId, _offerBackground);

        payload["stream"] = true;
        api.BuildRequest(payload, systemPrompt, conversation, mode.ReasoningEffort,
            ConfigHandler.GetThinkingDisplayMode() != ChatBlockDisplayMode.Hidden);

        if (includeTools && includeContextInjections)
            SentOverheadChars = systemPrompt.Length + payload["tools"].ToString(Formatting.None).Length;

        if (stopRequested != null && stopRequested())
        {
            return new LLMCompletionResponse("", new List<ToolHandler.ToolCall>(), "stopped");
        }

        return SendHttpRequest(api, payload, outputCallback, toolCallCallback, stopRequested, startBlock);
    }
}
}
