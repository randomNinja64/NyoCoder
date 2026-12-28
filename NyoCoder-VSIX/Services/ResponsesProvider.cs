using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.IO;
using ChatMessage = NyoCoder.LLMClient.ChatMessage;
using LLMCompletionResponse = NyoCoder.LLMClient.LLMCompletionResponse;

namespace NyoCoder
{
internal sealed class ResponsesProvider : LLMProvider
{
    public override string Endpoint { get { return "/responses"; } }

    public override void BuildRequest(JObject payload, string systemPrompt, List<ChatMessage> conversation, string effort, bool showReasoning)
    {
        payload["store"] = false;
        if (!string.IsNullOrEmpty(systemPrompt))
            payload["instructions"] = systemPrompt;

        var reasoning = new JObject();
        if (!string.IsNullOrEmpty(effort))
            reasoning["effort"] = effort;
        if (showReasoning && !string.IsNullOrEmpty(effort) && effort != "none")
            reasoning["summary"] = "auto";
        if (reasoning.HasValues)
            payload["reasoning"] = reasoning;

        var tools = payload["tools"] as JArray;
        if (tools != null && tools.Count > 0)
        {
            var functions = new JArray();
            foreach (JObject tool in tools)
            {
                var function = (JObject)tool["function"].DeepClone();
                function["type"] = "function";
                function["strict"] = false;
                functions.Add(function);
            }
            payload["tools"] = functions;
            if (effort != "none")
                payload["include"] = new JArray("reasoning.encrypted_content");
        }

        var input = new JArray();
        if (conversation != null)
            foreach (ChatMessage message in conversation)
                AddMessage(input, message);
        payload["input"] = input;
    }

    private static void AddMessage(JArray input, ChatMessage message)
    {
        JToken content = LLMClient.SentContent(message) ?? "";
        if (!string.IsNullOrEmpty(message.Image))
        {
            content = new JArray(
                new JObject { { "type", "input_text" }, { "text", content } },
                new JObject { { "type", "input_image" },
                    { "image_url", "data:" + (string.IsNullOrEmpty(message.ImageMime) ? "image/png" : message.ImageMime) + ";base64," + message.Image } });
        }

        if (LLMClient.IsRole(message, "tool"))
        {
            input.Add(new JObject { { "type", "function_call_output" },
                { "call_id", message.ToolCallId }, { "output", content } });
            return;
        }

        bool calls = message.ToolCalls != null && message.ToolCalls.Count > 0;
        if (calls && message.ReasoningItems != null)
            foreach (var item in message.ReasoningItems)
                input.Add(item);
        if (!calls || !string.IsNullOrEmpty(message.Content))
            input.Add(new JObject { { "type", "message" }, { "role", message.Role }, { "content", content } });
        if (calls)
            foreach (var call in message.ToolCalls)
                input.Add(new JObject { { "type", "function_call" }, { "call_id", call.Id },
                    { "name", call.Name }, { "arguments", call.Arguments } });
    }

    protected override SseStreamParser CreateParser() { return new ResponsesStream(); }

    private sealed class ResponsesStream : SseStreamParser
    {
        private readonly SortedDictionary<int, JObject> reasoning = new SortedDictionary<int, JObject>();
        private readonly HashSet<int> streamedReasoning = new HashSet<int>();
        private readonly HashSet<int> streamedText = new HashSet<int>();

        protected override LLMCompletionResponse Read(TextReader reader)
        {
            foreach (var ev in Events(reader))
            {
                int index = (int?)ev["output_index"] ?? 0;
                var response = ev["response"] as JObject;
                if (ev["error"] != null && ev["error"].Type != JTokenType.Null)
                    return Failed(ErrorText(ev["error"]));
                switch ((string)ev["type"])
                {
                    case "response.reasoning_summary_text.delta":
                    case "response.reasoning_text.delta":
                        streamedReasoning.Add(index);
                        Reasoning((string)ev["delta"]);
                        break;
                    case "response.output_text.delta":
                    case "response.refusal.delta":
                        streamedText.Add(index);
                        Content((string)ev["delta"]);
                        break;
                    case "response.output_item.added":
                    case "response.output_item.done":
                        Item(index, ev["item"] as JObject);
                        break;
                    case "response.function_call_arguments.delta":
                        AppendArguments(index, (string)ev["delta"]);
                        break;
                    case "response.function_call_arguments.done":
                        SetArguments(index, (string)ev["arguments"]);
                        break;
                    case "error":
                    case "response.failed":
                    case "response.incomplete":
                        return Failed(ResponseError(response) ?? (string)ev["message"]);
                    case "response.completed":
                        // Some compatible servers supply complete items only in the final event.
                        var status = response == null ? null : (string)response["status"];
                        if (status == "incomplete" || status == "failed")
                            return Failed(ResponseError(response));
                        var items = response == null ? null : response["output"] as JArray;
                        if (items != null)
                            for (int i = 0; i < items.Count; i++)
                                Item(i, items[i] as JObject);
                        var completed = CompletedCalls();
                        foreach (var call in completed)
                        {
                            if (string.IsNullOrEmpty(call.Id) || string.IsNullOrEmpty(call.Name))
                                return Failed("Incomplete function call.");
                        }
                        return new LLMCompletionResponse(output.ToString(),
                            completed, completed.Count == 0 ? "stop" : "tool_calls")
                        {
                            ReasoningItems = reasoning.Count == 0 ? null : new JArray(reasoning.Values)
                        };
                }
            }
            return Stopped ? new LLMCompletionResponse(output.ToString(), null, "stopped") :
                Failed("Stream ended before response.completed.");
        }

        private static string ErrorText(JToken error)
        {
            return error is JObject ? (string)error["message"] : (string)error;
        }

        private static string ResponseError(JObject response)
        {
            if (response == null) return null;
            var details = response["incomplete_details"] as JObject;
            return ErrorText(response["error"]) ?? (details == null ? null : (string)details["reason"]);
        }

        private LLMCompletionResponse Failed(string message)
        {
            ReportApiError(message ?? "Responses request failed.");
            return new LLMCompletionResponse("", null, "request_failed");
        }

        private void Item(int index, JObject item)
        {
            if (item == null) return;
            switch ((string)item["type"])
            {
                case "reasoning":
                    var summary = item["summary"] as JArray;
                    if (!streamedReasoning.Contains(index) && summary != null && summary.Count > 0)
                    {
                        foreach (var part in summary)
                            Reasoning((string)part["text"]);
                        streamedReasoning.Add(index);
                    }
                    if (!string.IsNullOrEmpty((string)item["encrypted_content"]))
                        reasoning[index] = item;
                    break;
                case "message":
                    var parts = item["content"] as JArray;
                    if (!streamedText.Contains(index) && parts != null && parts.Count > 0)
                    {
                        foreach (var part in parts)
                            Content((string)part["text"] ?? (string)part["refusal"]);
                        streamedText.Add(index);
                    }
                    break;
                case "function_call":
                    StartCall(index, (string)item["call_id"], (string)item["name"]);
                    SetArguments(index, (string)item["arguments"]);
                    break;
            }
        }
    }
}
}
