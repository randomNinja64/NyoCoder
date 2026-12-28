using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using static TestAssert;
using static TestRunner;
using Message = NyoCoder.LLMClient.ChatMessage;
using Call = NyoCoder.ToolHandler.ToolCall;

namespace NyoCoder
{
    internal static partial class Program
    {
        static void Session(string root)
        {
            Check("config.first_run", () => ConfigHandler.NeedsOnboarding);
            Check("config.case", () => { ConfigHandler.SetConfigValue("MyKey", "a=b"); return ConfigHandler.GetConfigValue("mykey") == "a=b"; });
            Check("config.integer_fallback", () => { ConfigHandler.SetConfigValue("bad", "abc"); return ConfigHandler.GetConfigInt("bad", 4) == 4; });
            Check("config.persistence", () =>
            {
                ConfigHandler.SetProviders(new[] { new LlmProvider { Name = "local.dev", ServerUrl = "http://localhost/v1", ApiKey = "abc=123" } });
                ConfigHandler.SaveConfig();
                ConfigHandler.SetProviders(new LlmProvider[0]);
                ConfigHandler.ReloadConfig();
                var provider = ConfigHandler.GetProvider("");
                return provider.Name == "local.dev" && provider.Type == "chat-completions"
                    && ConfigHandler.GetProvider("LOCAL.DEV").ApiKey == "abc=123"
                    && ConfigHandler.GetProvider("missing") == null
                    && !ConfigHandler.GetAllValues().Any(p => p.Value == "abc=123");
            });
            Check("config.index_fallback", () => ConfigHandler.ParseIndexingMode("bogus") == IndexingMode.Symbol);
            foreach (IndexingMode mode in Enum.GetValues(typeof(IndexingMode)))
                Check("config.index_" + mode, () => { ConfigHandler.SetIndexingMode(mode); return ConfigHandler.GetIndexingMode() == mode; });
            foreach (BuildErrorCheckMode mode in Enum.GetValues(typeof(BuildErrorCheckMode)))
                Check("config.build_" + mode, () => { ConfigHandler.SetBuildErrorCheckMode(mode); return ConfigHandler.GetBuildErrorCheckMode() == mode; });
            foreach (ChatBlockDisplayMode mode in Enum.GetValues(typeof(ChatBlockDisplayMode)))
            {
                Check("config.reasoning_" + mode, () => { ConfigHandler.SetThinkingDisplayMode(mode); return ConfigHandler.GetThinkingDisplayMode() == mode; });
                Check("config.calls_" + mode, () => { ConfigHandler.SetToolCallDisplayMode(mode); return ConfigHandler.GetToolCallDisplayMode() == mode; });
                Check("config.outputs_" + mode, () => { ConfigHandler.SetToolOutputDisplayMode(mode); return ConfigHandler.GetToolOutputDisplayMode() == mode; });
            }
            Check("config.manual", () =>
            {
                ConfigHandler.SetToolsRequiringApproval(new List<string> { "read_file", "write_file" });
                return ConfigHandler.RequiresApprovalBeforeExecute("READ_FILE") && !ConfigHandler.RequiresApprovalBeforeExecute("write_file")
                    && ConfigHandler.RequiresApprovalAfterPreview("write_file");
            });
            Check("config.auto", () =>
            {
                ConfigHandler.SetAutoApprovalTools(new List<string> { "read_file" });
                return ConfigHandler.IsAutoToolApproval("read_file") && !ConfigHandler.IsAutoToolApproval("write_file");
            });
            Check("config.disabled", () =>
            {
                ConfigHandler.SetDisabledTools(new List<string> { "read_file" });
                return ConfigHandler.IsToolDisabled("READ_FILE");
            });
            ConfigHandler.ReloadConfig();
            foreach (string id in ModeIds.BuiltInOrder)
            {
                Check("modes.prompt_" + id, () => !string.IsNullOrWhiteSpace(ModeRegistry.GetSystemPrompt(id)));
                Check("modes.reserved_" + id, () => !ModeRegistry.IsValidCustomModeId(id));
                Check("modes.schema_" + id, () =>
                {
                    var tools = ToolDefinitions.BuildToolsArray(id);
                    return tools.Count > 0 && tools.All(t => (string)t["type"] == "function" &&
                        t["function"]["parameters"]["properties"] is JObject) &&
                        tools.Select(t => (string)t["function"]["name"]).Distinct().Count() == tools.Count;
                });
            }
            Check("modes.custom", () => ModeRegistry.IsValidCustomModeId("review_2-dev"));
            Check("modes.invalid", () => !ModeRegistry.IsValidCustomModeId("1bad") && !ModeRegistry.IsValidCustomModeId("A B"));
            Check("modes.plan_shell", () => !ModeRegistry.IsToolEnabled("plan", "run_shell_command"));
            Check("tools.background_schema", () => ToolDefinitions.BuildToolsArray("agent", true).ToString().Contains("run_in_background"));
            Check("tools.foreground_schema", () => !ToolDefinitions.BuildToolsArray("agent", false).ToString().Contains("run_in_background"));
            Check("tools.background_invalid", () => !BackgroundJobs.Requested(new Call("run_shell_command", "bad"), "agent"));
            Check("tools.background_ineligible", () => !BackgroundJobs.Requested(new Call("read_file", "{run_in_background:true}"), "agent"));
            Check("tools.background_delivery", () =>
            {
                var jobs = new BackgroundJobs();
                try
                {
                    string path = Path.Combine(root, "job.txt");
                    File.WriteAllText(path, "job content");
                    int number = jobs.Start(new Call("read_file", JObject.FromObject(new { file_path = path }).ToString()), "agent", 1);
                    True(System.Threading.SpinWait.SpinUntil(() => jobs.HasFinished, 5000), "job completed");
                    var result = jobs.TakeFinished().Single();
                    return result.Number == number && result.Content.Contains("job content") && !jobs.HasFinished;
                }
                finally { jobs.Dispose(); }
            });
            Check("tools.parse_plain", () => { ToolHandler.ParseToolStdout("plain", out string text, out _, out _); return text == "plain"; });
            Check("tools.parse_malformed", () => { ToolHandler.ParseToolStdout("{bad", out string text, out _, out _); return text == "{bad"; });
            Check("tools.parse_image", () =>
            {
                ToolHandler.ParseToolStdout("{text:'ok',image:{data:'abc',mime:'image/png'}}", out string text, out string image, out _);
                return text == "ok" && image == "abc";
            });
            foreach (string tool in new[] { "read_file", "copy_file", "move_file", "write_file", "delete_file", "grep_search", "run_shell_command" })
                Check("tools.missing_args_" + tool, () =>
                {
                    ToolHandler.ExecuteToolCall(new Call(tool, "{}"), "agent", out string output, out int code, out _, out _);
                    return code != 0 && output.Length > 0;
                });
            foreach (string tool in new[] { "write_file", "search_replace" })
                Check("tools.plan_blocks_" + tool, () =>
                {
                    string file = Path.Combine(root, "blocked.txt");
                    var call = new Call(tool, JObject.FromObject(new { file_path = file, content = "bad" }).ToString());
                    ToolHandler.ExecuteToolCall(call, "plan", out string text, out int code, out _, out _);
                    return code != 0 && !File.Exists(file) && text.Contains("PLAN.md");
                });
            Check("tools.dispatch_write", () =>
            {
                ConfigHandler.SetToolsRequiringApproval(new List<string>());
                ConfigHandler.SetIndexingMode(IndexingMode.Off);
                string path = Path.Combine(root, "dispatch.txt");
                var call = new Call("write_file", JObject.FromObject(new { file_path = path, content = "sample" }).ToString());
                using (new ChatContext { IsShown = false }.Enter())
                {
                    ToolHandler.ExecuteToolCall(call, "agent", out string output, out int code, out _, out _);
                    Equal(0, code, output);
                    return File.ReadAllText(path) == "sample";
                }
            });
            ConfigHandler.ReloadConfig();
            ChatCases();
            PlanCases();
            Images(root);
        }

        static void ChatCases()
        {
            Check("session.exclusive", () => { var c = new ChatContext(); return c.TryBeginRun() && !c.TryBeginRun() && c.IsRunning; });
            Check("session.restart", () => { var c = new ChatContext(); c.TryBeginRun(); c.EndRun(); return !c.IsRunning && c.TryBeginRun(); });
            Check("session.nested", () =>
            {
                var outer = new ChatContext();
                using (outer.Enter())
                {
                    using (new ChatContext().Enter()) True(ChatContext.Current != outer, "inner");
                    True(ChatContext.Current == outer, "restored");
                }
                return ChatContext.Current == null;
            });
            Check("session.separate_stop", () => { var a = new ChatContext(); a.Stop.Request(); return !new ChatContext().Stop.Requested; });
            Check("steer.empty", () => { var s = new ConversationSteerer(); s.Queue(" "); return s.TryDequeue() == null; });
            Check("steer.fifo", () => { var s = new ConversationSteerer(); s.Queue(" a "); s.Queue("b"); return s.TryDequeue() == "a" && s.TryDequeue() == "b"; });
            Check("steer.clear", () => { var s = new ConversationSteerer(); s.Queue("a"); s.Clear(); return s.TryDequeue() == null; });
            Check("approval.no_ui", () => ToolApprovalService.Request("test", "{}") == ApprovalResult.Rejected);
            foreach (ApprovalResult result in Enum.GetValues(typeof(ApprovalResult)))
                Check("approval." + result, () =>
                {
                    using (new ChatContext { ApprovalHandler = (t, a, e) => result }.Enter())
                        return ToolApprovalService.Request("read_file", "{}") == result;
                });
            Check("approval.jev_allow", () => JevDecisionClient.ParseResponse("{answers:{gate:{choice:'allow',confidence:0.9}}}").Choice == JevGateChoice.Allow);
            Check("approval.jev_invalid", () => JevDecisionClient.ParseResponse("bad").Choice != JevGateChoice.Allow);
            Check("approval.jev_unknown", () => JevDecisionClient.ParseResponse("{answers:{gate:{choice:'maybe'}}}").Choice != JevGateChoice.Allow);
            Check("approval.jev_override", () =>
            {
                try
                {
                    JevGate.Begin(new JevGateDecision { Choice = JevGateChoice.Allow }, true);
                    return !ConfigHandler.RequiresApprovalAfterPreview("write_file");
                }
                finally { JevGate.Clear(); }
            });
            Check("question.unavailable", () => AskUserQuestionTool.Ask("q", null, out int code).Contains("unavailable") && code != 0);
            Check("question.options", () =>
            {
                using (new ChatContext { QuestionHandler = (q, o) => string.Join(",", o) }.Enter())
                    return AskUserQuestionTool.Ask("q", new JArray("a", " ", "b"), out _) == "a,b";
            });
            Check("question.cancel", () =>
            {
                using (new ChatContext { QuestionHandler = (q, o) => null }.Enter())
                    return AskUserQuestionTool.Ask("q", null, out int code).Contains("cancel") && code != 0;
            });
            Check("chat.context_separator", () => LLMClient.SentContent(new Message("user", "q") { Context = "c" }) == "c\n\n---\n\nq");
            Check("chat.clone", () =>
            {
                var m = new Message("assistant", "ok") { ToolCalls = new List<Call> { new Call("read_file", "{}") } };
                var clone = m.Clone();
                clone.Content = "changed";
                return m.Content == "ok" && clone.ToolCalls.Single().Name == "read_file";
            });
            Check("chat.parallel_tools", () =>
            {
                string input = Chunk(new
                {
                    tool_calls = new[]{
                    new {index=0,id="a",function=new {name="first",arguments="A"}},
                    new {index=1,id="b",function=new {name="second",arguments="B"}} }
                }) +
                    Chunk(new { tool_calls = new[] { new { index = 1, function = new { arguments = "2" } }, new { index = 0, function = new { arguments = "1" } } } });
                var calls = new ChatCompletionsProvider.ChatStream().Parse(new StringReader(input), null, null, () => false).ToolCalls;
                return calls.Single(c => c.Id == "a").Arguments == "A1" && calls.Single(c => c.Id == "b").Arguments == "B2";
            });
            Check("chat.malformed_frame", () => new ChatCompletionsProvider.ChatStream().Parse(new StringReader("data: xxx\n" + Chunk(new { content = "ok" })), s => { }, null, () => false).Content == "ok");
            Check("chat.hidden_reasoning", () =>
            {
                int secs = 0;
                var result = new ChatCompletionsProvider.ChatStream().Parse(new StringReader(Chunk(new { reasoning = "secret" })), null, null, () => false, onReasoningSummary: s => secs = s);
                return secs >= 1 && result.Content == "";
            });
        }

        static void PlanCases()
        {
            Func<string, JArray> step = status => new JArray(new JObject { ["title"] = "Build", ["status"] = status });
            Check("plan.no_session", () => ManagePlanTool.Execute("read", null, out int code).Contains("No active") && code != 0);
            Check("plan.empty", () => new StepPlanner().ReadPlan().Contains("No plan"));
            foreach (StepStatus status in Enum.GetValues(typeof(StepStatus)))
                Check("plan.status_" + status, () =>
                {
                    var planner = new StepPlanner();
                    planner.WritePlan(step(status.ToString()));
                    return planner.Steps.Single().Status == status && planner.ReadPlan().Contains("Build");
                });
            Check("plan.invalid_preserves", () =>
            {
                var planner = new StepPlanner();
                planner.WritePlan(step("pending"));
                return planner.WritePlan(step("bad")).Contains("Error") && planner.Steps.Single().Status == StepStatus.Pending;
            });
            Check("plan.title_required", () => new StepPlanner().WritePlan(new JArray(new JObject())).Contains("Error"));
            Check("plan.object_required", () => new StepPlanner().WritePlan(new JArray("bad")).Contains("Error"));
            Check("plan.limit", () => new StepPlanner().WritePlan(new JArray(Enumerable.Range(0, 51).Select(i => new JObject { ["title"] = "task" }))).Contains("Error"));
            Check("plan.execution", () =>
            {
                var p = new StepPlanner();
                p.WritePlan(step("in_progress"));
                p.IsExecutingSteps = true;
                p.WritePlan(step("completed"));
                return p.StepTurnEnded;
            });
            Check("plan.reset", () =>
            {
                var p = new StepPlanner();
                p.WritePlan(step("pending"));
                p.Reset();
                return !p.PlanRequiresExecution && !p.Steps.Any();
            });
        }

        static void Images(string root)
        {
            foreach (int limit in new[] { 0, 1, 2 })
                Check("image.limit_" + limit, () =>
                {
                    var list = new List<Message> { new Message("user", "old") { Image = "a", ImageMime = "image/png" }, new Message("user", "new") { Image = "b" } };
                    LLMClient.LimitImages(list, limit);
                    return list[1].Image == "b" && (limit == 1 ? list[0].Image == null && list[0].ImageMime == null && list[0].Content.Contains("removed") : list[0].Image == "a");
                });
            Reject<InvalidDataException>("image.invalid", () => ImageEncoder.DetectMime(new byte[12]));
            foreach (var format in new[] { System.Drawing.Imaging.ImageFormat.Png, System.Drawing.Imaging.ImageFormat.Jpeg, System.Drawing.Imaging.ImageFormat.Gif })
                Check("image.mime_" + format, () =>
                {
                    using (var bmp = new System.Drawing.Bitmap(10, 10))
                    using (var stream = new MemoryStream())
                    {
                        bmp.Save(stream, format);
                        return ImageEncoder.DetectMime(stream.ToArray()) == "image/" + format.ToString().ToLowerInvariant();
                    }
                });
            Check("image.resize", () =>
            {
                string file = Path.Combine(root, "large.png");
                using (var bmp = new System.Drawing.Bitmap(4096, 100)) bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
                string text = "";
                string encoded = ImageEncoder.ReadFile(file, out string mime, ref text);
                using (var stream = new MemoryStream(Convert.FromBase64String(encoded)))
                using (var image = System.Drawing.Image.FromStream(stream))
                    return image.Width == 2048 && image.Height == 50 && mime == "image/png";
            });
        }
    }
}


