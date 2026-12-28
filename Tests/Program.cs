using Newtonsoft.Json.Linq;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using static TestAssert;
using static TestRunner;

namespace NyoCoder
{
    internal static partial class Program
    {
        static int Main(string[] args)
        {
            if (args.FirstOrDefault() == "fixture_echo" || args.FirstOrDefault() == "fixture_owned")
            {
                var payload = JObject.Parse(Console.In.ReadToEnd());
                Console.Write(payload["config"]["fixtureOption"] + "|" + payload["arguments"].ToString(Newtonsoft.Json.Formatting.None));
                return 0;
            }
            if (args.FirstOrDefault() == "--mcp") return ServeMcp(args[1]);
            // Use this executable as a deterministic child with no shell dependencies.
            if (args.FirstOrDefault() == "--child")
            {
                if (args[1] == "wait") System.Threading.Thread.Sleep(10000);
                Console.Write(args[1] + "|" + Console.In.ReadToEnd());
                Console.Error.Write("diagnostic");
                return 7;
            }
            return SuiteMain.Run("NyoCoder", args, () =>
            {
                string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),
                    "NyoCoder-" + Guid.NewGuid().ToString("N"))).FullName;
                try
                {
                    Environment.Root = root;
                    ConfigHandler.Initialize();
                    Files(root);
                    Streaming();
                    Processes();
                    Storage(root);
                    Session(root);
                    Workflows(root);
                    Network(root);
                }
                finally { Directory.Delete(root, true); }
            });
        }

        static JObject Edit(string before, string after) =>
            new JObject { ["old_string"] = before, ["new_string"] = after };

        static void Files(string root)
        {
            string path = Path.Combine(root, "sample file.txt");
            Run("write_file.preserves_whitespace", () =>
            {
                string text = "\n  hello  \n";
                AtomicFile.WriteAllBytes(path, Encoding.UTF8.GetBytes(text));
                Equal(text, File.ReadAllText(path), "disk");
            });
            Run("write_file.rollback", () =>
            {
                File.WriteAllText(path, "original");
                try
                {
                    AtomicFile.Write(path, stream =>
                    {
                        stream.WriteByte(42);
                        throw new IOException("fixture");
                    });
                    throw new TestFailureException("expected write failure");
                }
                catch (IOException ex) { Equal("fixture", ex.Message, "failure"); }
                Equal("original", File.ReadAllText(path), "original preserved");
                // A failed callback may leave a staging file. The next save must recover.
                AtomicFile.WriteAllBytes(path, Encoding.UTF8.GetBytes("retry"));
                Equal("retry", File.ReadAllText(path), "retry replaces original");
                True(!File.Exists(path + ".tmp"), "staging file consumed on retry");
            });
            foreach (var encoding in new Encoding[] { new UTF8Encoding(false), Encoding.UTF8,
                Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32 })
            {
                Run("edit_file.replace." + encoding.WebName + ".bom" + encoding.GetPreamble().Length, () =>
                {
                    File.WriteAllText(path, "one two three", encoding);
                    var edits = new JArray(Edit("two", "2"), Edit("three", "三"));
                    var preview = SearchReplaceTool.Preview(path, SearchReplaceTool.ParseEdits(edits));
                    Equal(0, preview.Errors.Count, string.Join(", ", preview.Errors));
                    Equal("one two three", File.ReadAllText(path), "preview left disk unchanged");
                    Equal(2, preview.Changes.Count, "changes");
                    True(SearchReplaceTool.ApplyPreview(preview), "apply");
                    True(encoding.GetPreamble().Concat(encoding.GetBytes("one 2 三"))
                        .SequenceEqual(File.ReadAllBytes(path)), "content and encoding");
                });
            }
            foreach (string search in new[] { "absent", "duplicate" })
                Run("edit_file.reject_" + search, () =>
                {
                    string original = "first duplicate duplicate";
                    File.WriteAllText(path, original);
                    var edits = new JArray(Edit("first", "changed"), Edit(search, "last"));
                    var preview = SearchReplaceTool.Preview(path, SearchReplaceTool.ParseEdits(edits));
                    True(preview.Errors.Any(), "expected invalid edit");
                    Equal(original, File.ReadAllText(path), "disk");
                });
            Run("scan.exclusions", () =>
            {
                string dir = Directory.CreateDirectory(Path.Combine(root, "src")).FullName;
                string bin = Directory.CreateDirectory(Path.Combine(dir, "BIN")).FullName;
                File.WriteAllText(Path.Combine(bin, "hidden.cs"), "ignored");
                File.WriteAllText(Path.Combine(dir, "image.PNG"), "ignored");
                File.WriteAllBytes(Path.Combine(dir, "large.txt"), new byte[FileScanFilter.MaxFileBytes + 1]);
                string source = Path.Combine(dir, "code.cs");
                File.WriteAllText(source, "class Example {}");
                Equal(source, FileScanFilter.EnumerateFiles(dir).Single(), "source only");
            });
            Run("scan.binary", () =>
            {
                True(FileScanFilter.LooksBinary(new byte[] { 65, 0, 66 }, 3), "NUL");
                True(!FileScanFilter.LooksBinary(Encoding.ASCII.GetBytes("abc"), 3), "text");
            });
            Run("scan.symbols", () =>
            {
                var symbols = SymbolExtractor.Extract("example.cs", "// class Ghost {}\npublic class Example {}");
                Equal(2, symbols.Single(s => s.Name == "Example").Line, "line");
                True(!symbols.Any(s => s.Name == "Ghost"), "ignore comments");
            });
        }

        static string Chunk(object delta, string finish = null) =>
            "data: " + Newtonsoft.Json.JsonConvert.SerializeObject(new
            {
                choices = new[] { new { delta, finish_reason = finish } }
            }) + "\n\n";

        static void Streaming()
        {
            Run("chat.content", () =>
            {
                string output = "";
                var input = ": heartbeat\n" + Chunk(new { content = "hel" }) +
                    Chunk(new { content = "lo" }, "stop") + "data: [DONE]\n" + Chunk(new { content = "ignored" });
                var result = new ChatCompletionsProvider.ChatStream().Parse(new StringReader(input), s => output += s, null, () => false);
                Equal("hello", output, "chunks");
                Equal(output, result.Content, "response");
                Equal("stop", result.FinishReason, "finish");
            });
            Run("chat.tool_arguments", () =>
            {
                string input = Chunk(new
                {
                    tool_calls = new[] { new { index = 0, id = "abc",
                    function = new { name = "read_file", arguments = "{\"path\":" } } }
                }) +
                    Chunk(new
                    {
                        tool_calls = new[] { new { index = 0,
                    function = new { arguments = "\"a\"}" } } }
                    }, "tool_calls");
                string streamed = "";
                var result = new ChatCompletionsProvider.ChatStream().Parse(new StringReader(input), null,
                    call => streamed += call.Arguments, () => false);
                var tool = result.ToolCalls.Single();
                Equal("abc", tool.Id, "id");
                Equal("read_file", tool.Name, "name");
                Equal("{\"path\":\"a\"}", tool.Arguments, "assembled");
                Equal(tool.Arguments, streamed, "streamed once");
            });
            Run("chat.reasoning", () =>
            {
                string thinking = "";
                var input = Chunk(new { reasoning_content = "step" }) + Chunk(new { content = "answer" });
                var result = new ChatCompletionsProvider.ChatStream().Parse(new StringReader(input), s => { }, null,
                    () => false, onReasoningChunk: s => thinking += s);
                Contains(thinking, "step", "thinking");
                Contains(thinking, "[/thinking]", "closed");
                Equal("answer", result.Content, "answer only");
            });
            Run("chat.api_error", () =>
            {
                string output = "";
                new ChatCompletionsProvider.ChatStream().Parse(new StringReader("data: {\"error\":{\"message\":\"quota\"}}\n"),
                    s => output += s, null, () => false);
                Contains(output, "quota", "error visible");
            });
            Run("chat.responses_reasoning_and_images", () =>
            {
                var api = new ResponsesProvider();
                var messages = new System.Collections.Generic.List<LLMClient.ChatMessage>
                {
                    new LLMClient.ChatMessage("user", "look") { Image = "abc" },
                    new LLMClient.ChatMessage("tool", "image") { Image = "def", ImageMime = "image/jpeg", ToolCallId = "id" }
                };
                var body = new JObject();
                api.BuildRequest(body, "prompt", messages, "high", true);
                Equal("auto", (string)body["reasoning"]["summary"], "summary");
                Equal("high", (string)body["reasoning"]["effort"], "effort");
                Equal("data:image/png;base64,abc", (string)body["input"][0]["content"][1]["image_url"], "user image");
                Equal("data:image/jpeg;base64,def", (string)body["input"][1]["output"][1]["image_url"], "tool image");
                body = new JObject();
                api.BuildRequest(body, "prompt", messages, "high", false);
                True(body["reasoning"]["summary"] == null, "hidden");
                body = new JObject();
                api.BuildRequest(body, "prompt", messages, "none", true);
                True(body["reasoning"]["summary"] == null, "disabled");
            });
            Run("chat.stop", () =>
            {
                bool stopped = false;
                var result = new ChatCompletionsProvider.ChatStream().Parse(new StringReader(Chunk(new { content = "late" })),
                    null, null, () => true, () => stopped = true);
                True(stopped, "abort callback");
                Equal("stopped", result.FinishReason, "finish");
                Equal("", result.Content, "late content suppressed");
            });
        }

        static void Processes()
        {
            Run("tools.failure_streak", () =>
            {
                int count = 0;
                ConsecutiveToolFailures.Record(ref count, 3, true, 1);
                ConsecutiveToolFailures.Record(ref count, 3, false, 0);
                ConsecutiveToolFailures.Record(ref count, 0, true, 1);
                Equal(1, count, "skipped and disabled");
                ConsecutiveToolFailures.Record(ref count, 3, true, 0);
                Equal(0, count, "success resets");
            });
            Run("tools.stop_scope", () =>
            {
                var signal = new StopSignal();
                int calls = 0;
                using (signal.RunScope())
                using (StopSignal.OnStop(() => calls++))
                    signal.Request();
                Equal(1, calls, "abort");
                signal.Reset();
                signal.Request();
                Equal(1, calls, "unregistered");
            });
            string exe = typeof(Program).Assembly.Location;
            Run("shell.streams_and_quoting", () =>
            {
                string arg = "a \"quoted\" path\\";
                bool started = false;
                ProcessRunner.Started = p => started = true;
                var watch = Stopwatch.StartNew();
                try
                {
                    var result = ProcessRunner.Run(exe, "--child " + WindowsCommandLine.QuoteArg(arg),
                        new ProcessRunOptions { StdinData = "input", TimeoutMilliseconds = 5000 });
                    True(started, "process started");
                    Equal(7, result.ExitCode, "exit");
                    Equal(arg + "|input", result.StdOut, "stdout");
                    Equal("diagnostic", result.StdErr, "stderr");
                }
                finally
                {
                    ProcessRunner.Started = null;
                    AddProcessMs(watch.ElapsedMilliseconds);
                }
            });
            Run("shell.timeout", () =>
            {
                try { ProcessRunner.Run(exe, "--child wait", new ProcessRunOptions { TimeoutMilliseconds = 150 }); }
                catch (TimeoutException) { return; }
                throw new TestFailureException("expected timeout");
            });
        }
    }
}







