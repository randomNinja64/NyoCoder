using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NyoCoder
{
    internal abstract class LLMProvider
    {
        public abstract string Endpoint { get; }
        public abstract void BuildRequest(JObject payload, string systemPrompt, List<LLMClient.ChatMessage> conversation,
            string effort, bool showReasoning);
        protected abstract SseStreamParser CreateParser();

        public LLMClient.LLMCompletionResponse ReadResponse(TextReader reader, Action<string> outputCallback,
            Action<ToolHandler.ToolCall> toolCallCallback, Func<bool> stopRequested, Action startBlock, Action onStop = null)
        {
            Action<string> chunk;
            Action<int> summary;
            CreateReasoningCallbacks(outputCallback, startBlock, out chunk, out summary);
            return CreateParser().Parse(reader, outputCallback, toolCallCallback, stopRequested, onStop, chunk, summary, startBlock);
        }

        /// <summary>
        /// Builds reasoning UI callbacks from the thinking display mode:
        /// Shown/Collapsed stream full markers; Hidden emits a <c>[thought for N seconds]</c> stub.
        /// </summary>
        private static void CreateReasoningCallbacks(
            Action<string> outputCallback,
            Action startBlock,
            out Action<string> onReasoningChunk,
            out Action<int> onReasoningSummary)
        {
            bool showThinking = ConfigHandler.GetThinkingDisplayMode() != ChatBlockDisplayMode.Hidden;
            onReasoningChunk = showThinking ? outputCallback : null;
            onReasoningSummary = null;
            if (outputCallback != null && !showThinking)
            {
                onReasoningSummary = s =>
                {
                    if (startBlock != null) startBlock();
                    outputCallback("[thought for " + s + " second" + (s == 1 ? "" : "s") + "]\n");
                };
            }
        }
    }

    internal abstract class SseStreamParser
    {
        protected readonly StringBuilder output = new StringBuilder();
        private Action<ToolHandler.ToolCall> toolCallCallback;
        private Action<string> outputCallback;
        private Action startBlock;
        private Action<string> onReasoningChunk;
        private Action<int> onReasoningSummary;
        private Func<bool> stopRequested;
        private Action onStop;
        private bool inReasoning;
        private bool reasoningEndedWithNewline = true;
        private DateTime reasoningStart;
        protected bool Stopped { get { return stopRequested != null && stopRequested(); } }

        protected abstract LLMClient.LLMCompletionResponse Read(TextReader reader);

        /// <summary>
        /// Parses an SSE stream into an LLMCompletionResponse.
        /// Handles content streaming, tool call accumulation, error events, and stop requests.
        /// </summary>
        /// <param name="reader">The stream to read SSE data from.</param>
        /// <param name="outputCallback">Called with each content chunk as it arrives.</param>
        /// <param name="toolCallCallback">Called when a tool call name or argument chunk is seen.</param>
        /// <param name="stopRequested">Returns true when the caller wants to abort early.</param>
        /// <param name="onStop">Optional action invoked when a stop is detected mid-stream (e.g. abort the HTTP request).</param>
        /// <param name="onReasoningChunk">Streams full thinking markers/content when thinking is Shown/Collapsed.</param>
        /// <param name="onReasoningSummary">Emits elapsed seconds when thinking is Hidden (stub only).</param>
        /// <param name="startBlock">Optional action that pads the chat output to a blank line before a new block starts.</param>
        public LLMClient.LLMCompletionResponse Parse(
            TextReader reader,
            Action<string> outputCallback,
            Action<ToolHandler.ToolCall> toolCallCallback,
            Func<bool> stopRequested,
            Action onStop = null,
            Action<string> onReasoningChunk = null,
            Action<int> onReasoningSummary = null,
            Action startBlock = null)
        {
            this.outputCallback = outputCallback;
            this.toolCallCallback = toolCallCallback;
            this.stopRequested = stopRequested;
            this.onStop = onStop;
            this.onReasoningChunk = onReasoningChunk;
            this.onReasoningSummary = onReasoningSummary;
            this.startBlock = startBlock;
            try { return Read(reader); }
            finally { CloseReasoningIfOpen(); }
        }

        protected void Reasoning(string reasoningChunk)
        {
            if (!string.IsNullOrEmpty(reasoningChunk))
            {
                if (onReasoningChunk != null)
                {
                    if (!inReasoning)
                    {
                        if (startBlock != null) startBlock();
                        onReasoningChunk("[thinking]\n");
                        inReasoning = true;
                    }
                    onReasoningChunk(reasoningChunk);
                    reasoningEndedWithNewline = reasoningChunk.EndsWith("\n");
                }
                else if (!inReasoning)
                {
                    // Hidden: track duration only; emit stub on close.
                    reasoningStart = DateTime.UtcNow;
                    inReasoning = true;
                }
            }
        }

        protected void Content(string content)
        {
            if (string.IsNullOrEmpty(content)) return;
            CloseReasoningIfOpen(true);
            if (outputCallback != null) outputCallback(content);
            else Console.Write(content);
            output.Append(content);
        }

        private sealed class PendingCall
        {
            public string Id;
            public string Name;
            public string Arguments = "";
        }

        private readonly SortedDictionary<int, PendingCall> calls = new SortedDictionary<int, PendingCall>();
        private PendingCall Call(int index)
        {
            PendingCall call;
            if (!calls.TryGetValue(index, out call))
                calls[index] = call = new PendingCall();
            return call;
        }

        protected void StartCall(int index, string id, string name)
        {
            CloseReasoningIfOpen(true);
            var call = Call(index);
            if (!string.IsNullOrEmpty(id)) call.Id = id;
            if (string.IsNullOrEmpty(call.Name) && !string.IsNullOrEmpty(name))
            {
                call.Name = name;
                if (toolCallCallback == null) return;
                toolCallCallback(new ToolHandler.ToolCall(name, ""));
                if (call.Arguments.Length > 0)
                    toolCallCallback(new ToolHandler.ToolCall(name, call.Arguments, call.Id));
            }
        }

        protected void SetArguments(int index, string arguments)
        {
            var call = Call(index);
            if (string.IsNullOrEmpty(arguments)) return;
            if (arguments.StartsWith(call.Arguments, System.StringComparison.Ordinal))
                AppendArguments(index, arguments.Substring(call.Arguments.Length));
            else
                call.Arguments = arguments;
        }

        protected void AppendArguments(int index, string delta)
        {
            var call = Call(index);
            if (string.IsNullOrEmpty(delta)) return;
            call.Arguments += delta;
            if (toolCallCallback != null && !string.IsNullOrEmpty(call.Name))
                toolCallCallback(new ToolHandler.ToolCall(call.Name, delta, call.Id));
        }

        protected List<ToolHandler.ToolCall> CompletedCalls()
        {
            var completed = new List<ToolHandler.ToolCall>();
            foreach (var call in calls.Values)
                completed.Add(new ToolHandler.ToolCall(call.Name, call.Arguments, call.Id));
            return completed;
        }

        protected IEnumerable<JObject> Events(TextReader reader)
        {
            string lastEvent = null;
            string line;

            while ((line = ReadLineUnlessStopped(reader, stopRequested)) != null)
            {
                if (Stopped)
                {
                    if (onStop != null) onStop();
                    yield break;
                }

                if (line.StartsWith("event:"))
                {
                    lastEvent = line.Substring(6).Trim();
                    continue;
                }
                if (!line.StartsWith("data:")) continue;

                string jsonPart = line.Substring(5).TrimStart();
                if (jsonPart == "[DONE]") yield break;

                string eventName = lastEvent;
                lastEvent = null;
                JObject obj;
                try { obj = JObject.Parse(jsonPart); }
                catch (Newtonsoft.Json.JsonException)
                {
                    if (eventName != "error") continue;
                    obj = new JObject { { "message", jsonPart } };
                }
                if (obj["type"] == null && !string.IsNullOrEmpty(eventName))
                    obj["type"] = eventName;
                yield return obj;
            }
        }

        /// <summary>
        /// Reads the next line. When Stop aborted the request or killed curl, the read fails
        /// or the stream ends; either way that is the end of the stream, so the text received
        /// so far is kept.
        /// </summary>
        private static string ReadLineUnlessStopped(TextReader reader, Func<bool> stopRequested)
        {
            try
            {
                return reader.ReadLine();
            }
            catch
            {
                if (stopRequested != null && stopRequested())
                    return null;
                throw;
            }
        }

        protected void ReportApiError(string jsonPart)
        {
            CloseReasoningIfOpen();
            string message = "[API Error] " + jsonPart.Trim() + "\n";
            if (outputCallback != null)
            {
                if (startBlock != null) startBlock();
                outputCallback(message);
            }
            else
                Console.Write("\n" + message);
        }

        protected void CloseReasoningIfOpen(bool nextBlock = false)
        {
            if (!inReasoning)
                return;

            if (onReasoningChunk != null)
            {
                onReasoningChunk(reasoningEndedWithNewline ? "[/thinking]\n" : "\n[/thinking]\n");
            }
            else if (onReasoningSummary != null)
            {
                int secs = Math.Max(1, (int)(DateTime.UtcNow - reasoningStart).TotalSeconds);
                onReasoningSummary(secs);
            }

            inReasoning = false;
            if (nextBlock && onReasoningChunk != null && startBlock != null) startBlock();
        }
    }
}
