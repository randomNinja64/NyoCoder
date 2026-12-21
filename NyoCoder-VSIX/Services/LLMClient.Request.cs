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
            foreach (string injection in ExternalToolRegistry.GetContextInjections(enabledTools))
                sb.Append("\n\n").Append(injection);
            _contextSnapshot = sb.ToString();
            _contextSnapshotKey = key;
        }
        return _contextSnapshot;
    }

    private JObject BuildMessageObject(ChatMessage msg)
    {
        JObject msgObj = new JObject();
        msgObj["role"] = msg.Role;
        string text = SentContent(msg);

        if (!string.IsNullOrEmpty(msg.ToolCallId))
            msgObj["tool_call_id"] = msg.ToolCallId;

        if (msg.ToolCalls != null && msg.ToolCalls.Count > 0)
        {
            msgObj["content"] = text ?? "";
            JArray toolCallsArray = new JArray();

            foreach (var call in msg.ToolCalls)
            {
                JObject toolObj = new JObject();
                toolObj["id"] = call.Id ?? "";
                toolObj["type"] = "function";

                JObject functionObj = new JObject();
                functionObj["name"] = call.Name ?? "";
                functionObj["arguments"] = call.Arguments ?? "";

                toolObj["function"] = functionObj;
                toolCallsArray.Add(toolObj);
            }

            msgObj["tool_calls"] = toolCallsArray;
        }
        else if (msg.Image != null && !IsRole(msg, "tool"))
        {
            JArray contentArray = new JArray();

            if (!string.IsNullOrEmpty(text))
            {
                JObject textPart = new JObject();
                textPart["type"] = "text";
                textPart["text"] = text;
                contentArray.Add(textPart);
            }

            if (!string.IsNullOrEmpty(msg.Image))
                contentArray.Add(ImagePart(msg.Image, msg.ImageMime));

            if (contentArray.Count == 0)
            {
                JObject emptyText = new JObject();
                emptyText["type"] = "text";
                emptyText["text"] = "";
                contentArray.Add(emptyText);
            }

            msgObj["content"] = contentArray;
        }
        else
        {
            msgObj["content"] = text ?? "";
        }

        return msgObj;
    }

    private static JObject ImagePart(string base64, string mime)
    {
        JObject imageUrl = new JObject();
        imageUrl["url"] = "data:" + (string.IsNullOrEmpty(mime) ? "image/png" : mime) + ";base64," + base64;
        JObject imgPart = new JObject();
        imgPart["type"] = "image_url";
        imgPart["image_url"] = imageUrl;
        return imgPart;
    }

    /// <summary>Puts tool result images, under a label, ahead of a user message's content.</summary>
    private static JObject AddToolImages(JObject userMsg, JArray images)
    {
        JArray parts = userMsg["content"] as JArray;
        if (parts == null)
        {
            JObject textPart = new JObject();
            textPart["type"] = "text";
            textPart["text"] = (string)userMsg["content"] ?? "";
            parts = new JArray { textPart };
        }

        JObject label = new JObject();
        label["type"] = "text";
        label["text"] = "[Image(s) returned by the tool call(s) above]";
        int at = 0;
        parts.Insert(at++, label);
        foreach (JToken image in images)
            parts.Insert(at++, image);
        userMsg["content"] = parts;
        return userMsg;
    }

    private static JObject NewUserMessage()
    {
        JObject msg = new JObject();
        msg["role"] = "user";
        msg["content"] = new JArray();
        return msg;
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
        // Build payload
        JObject payload = new JObject();
        payload["model"] = model;

        // Messages
        JArray messages = new JArray();

        // System message — includes mode-specific instructions and injected tool context
        string systemPrompt = ContextEngine.GetSystemPrompt(modeId);
        if (includeContextInjections)
            systemPrompt += GetContextInjections(modeId);

        JObject systemMsg = new JObject();
        systemMsg["role"] = "system";
        systemMsg["content"] = systemPrompt;
        messages.Add(systemMsg);

        // Tool messages may only hold text (OpenAI's schema), so their images go to
        // the user message after them, or to a new one when an assistant message
        // or the end comes first.
        if (conversation != null)
        {
            JArray toolImages = new JArray();
            foreach (var msg in conversation)
            {
                JObject msgObj = BuildMessageObject(msg);
                if (IsRole(msg, "tool"))
                {
                    if (msg.Image != null)
                        toolImages.Add(ImagePart(msg.Image, msg.ImageMime));
                }
                else if (toolImages.Count > 0)
                {
                    if (IsRole(msg, "user"))
                        AddToolImages(msgObj, toolImages);
                    else
                        messages.Add(AddToolImages(NewUserMessage(), toolImages));
                    toolImages = new JArray();
                }
                messages.Add(msgObj);
            }
            if (toolImages.Count > 0)
                messages.Add(AddToolImages(NewUserMessage(), toolImages));
        }

        payload["messages"] = messages;

        if (includeTools)
        {
            // Add tools filtered by mode (Plan mode = read-only tools only)
            JArray toolsArray = ToolDefinitions.BuildToolsArray(modeId, _offerBackground);
            payload["tools"] = toolsArray;

            if (includeContextInjections)   // Not title/summary requests.
                SentOverheadChars = systemPrompt.Length + toolsArray.ToString(Formatting.None).Length;
        }

        payload["stream"] = true;

        string reasoningEffort = ConfigHandler.GetReasoningEffort();
        if (!string.IsNullOrEmpty(reasoningEffort))
            payload["reasoning_effort"] = reasoningEffort;

        if (stopRequested != null && stopRequested())
        {
            return new LLMCompletionResponse("", new List<ToolHandler.ToolCall>(), "stopped");
        }

        return SendHttpRequest(payload, outputCallback, toolCallCallback, stopRequested, startBlock);
    }
}
}
