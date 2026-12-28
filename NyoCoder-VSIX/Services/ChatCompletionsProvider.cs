using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.IO;
using ChatMessage = NyoCoder.LLMClient.ChatMessage;
using LLMCompletionResponse = NyoCoder.LLMClient.LLMCompletionResponse;

namespace NyoCoder
{
internal sealed class ChatCompletionsProvider : LLMProvider
{
    public override string Endpoint { get { return "/chat/completions"; } }

    public override void BuildRequest(JObject payload, string systemPrompt, List<ChatMessage> conversation, string effort, bool showReasoning)
    {
        if (!string.IsNullOrEmpty(effort))
            payload["reasoning_effort"] = effort;

        JArray messages = new JArray();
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
                if (LLMClient.IsRole(msg, "tool"))
                {
                    if (!string.IsNullOrEmpty(msg.Image))
                        toolImages.Add(ImagePart(msg.Image, msg.ImageMime));
                }
                else if (toolImages.Count > 0)
                {
                    if (LLMClient.IsRole(msg, "user"))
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
    }

    private JObject BuildMessageObject(ChatMessage msg)
    {
        JObject msgObj = new JObject();
        msgObj["role"] = msg.Role;
        string text = LLMClient.SentContent(msg);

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
        else if (!string.IsNullOrEmpty(msg.Image) && !LLMClient.IsRole(msg, "tool"))
        {
            JArray contentArray = new JArray();

            if (!string.IsNullOrEmpty(text))
            {
                JObject textPart = new JObject();
                textPart["type"] = "text";
                textPart["text"] = text;
                contentArray.Add(textPart);
            }

            contentArray.Add(ImagePart(msg.Image, msg.ImageMime));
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

    protected override SseStreamParser CreateParser() { return new ChatStream(); }

    internal sealed class ChatStream : SseStreamParser
    {
        protected override LLMCompletionResponse Read(TextReader reader)
        {
            string finish = "";
            foreach (JObject obj in Events(reader))
            {
                if ((string)obj["type"] == "error" || (obj["error"] != null && obj["error"].Type != JTokenType.Null))
                {
                    ReportApiError(obj.ToString(Newtonsoft.Json.Formatting.None));
                    continue;
                }

                try
                {
                    JArray choices = (JArray)obj["choices"];
                    if (choices == null) continue;

                    foreach (JObject choice in choices)
                    {
                        JObject delta = (JObject)choice["delta"];

                        // Stream reasoning content (e.g. from DeepSeek-R1 or compatible models)
                        string reasoningChunk = delta != null
                            ? ((string)delta["reasoning_content"] ?? (string)delta["reasoning"])
                            : null;
                        Reasoning(reasoningChunk);
                        Content(delta == null ? null : (string)delta["content"]);

                        string finishReason = (string)choice["finish_reason"];
                        if (!string.IsNullOrEmpty(finishReason))
                            finish = finishReason;

                        var toolCalls = delta == null ? null : delta["tool_calls"] as JArray;
                        if (toolCalls == null) continue;
                        foreach (JObject call in toolCalls)
                        {
                            int index = (int?)call["index"] ?? 0;
                            var function = call["function"] as JObject;
                            StartCall(index, (string)call["id"], function == null ? null : (string)function["name"]);
                            AppendArguments(index, function == null ? null : (string)function["arguments"]);
                        }
                    }
                }
                catch (System.InvalidCastException)
                {
                    // Ignore malformed fragments from compatible servers.
                }
            }

            return new LLMCompletionResponse(output.ToString(), CompletedCalls(), Stopped ? "stopped" : finish);
        }
    }
}
}
