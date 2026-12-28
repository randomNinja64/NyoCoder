using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using Newtonsoft.Json.Linq;
using static TestAssert;
using static TestRunner;
using Message = NyoCoder.LLMClient.ChatMessage;
using Call = NyoCoder.ToolHandler.ToolCall;

namespace NyoCoder
{
    internal static partial class Program
    {
        // A real redirected child for the production stdio transport.
        static int ServeMcp(string scenario)
        {
            string line;
            while ((line = Console.ReadLine()) != null)
            {
                var request = JObject.Parse(line);
                if (request["id"] == null) continue;
                object result;
                switch ((string)request["method"])
                {
                    case "initialize":
                        result = new { protocolVersion = scenario == "blank" ? " " : "2025-11-25" };
                        break;
                    case "tools/list":
                        string name = request["params"]["cursor"] == null ? "echo" : "second";
                        var tool = new { name, inputSchema = new { type = "object" } };
                        result = new
                        {
                            tools = scenario == "duplicate" ? new[] { tool, tool } : new[] { tool },
                            nextCursor = scenario == "loop" || (scenario == "pages" && name == "echo") ? "more" : null
                        };
                        break;
                    default:
                        result = new { content = new[] { new { type = "text", text = (string)request["params"]["arguments"]["value"] } } };
                        break;
                }
                Console.WriteLine(Newtonsoft.Json.JsonConvert.SerializeObject(new { jsonrpc = "2.0", id = request["id"], result }));
            }
            return 0;
        }

        static void Network(string root)
        {
            string dir = Directory.CreateDirectory(Path.Combine(root, "protocol")).FullName;
            Func<string, McpConfig> parse = json =>
            {
                File.WriteAllText(Path.Combine(dir, "mcp.json"), json);
                return new McpConfig(dir);
            };
            Check("mcp.missing", () => new McpConfig(Path.Combine(dir, "empty")).Servers.Count == 0);
            Check("mcp.stdio_config", () => parse("{mcpServers:{tool:{command:'fixture',args:['a b']}}}").Servers.Single().Arguments.Single() == "a b");
            Check("mcp.http_config", () => parse("{mcpServers:{tool:{url:'https://example.org'}}}").Servers.Single().Transport == "http");
            Reject<FormatException>("mcp.no_servers", () => parse("{}"));
            Reject<FormatException>("mcp.duplicate", () => parse("{mcpServers:{a:{command:'x'},A:{command:'y'}}}"));
            Reject<FormatException>("mcp.command_required", () => parse("{mcpServers:{a:{}}}"));
            Reject<FormatException>("mcp.transport", () => parse("{mcpServers:{a:{type:'unknown'}}}"));
            foreach (string name in new[] { "a__b", "bad_", "two words", new string('a', 33) })
                Reject<FormatException>("mcp.name_" + name, () => new McpServer { Name = name, Command = "x" }.Validate(dir));
            foreach (string url in new[] { "http://example.com", "https://me@example.org", "ftp://example.org", "https://example.org/#fragment", "relative" })
                Reject<FormatException>("mcp.endpoint_" + url, () => HttpTransport.Endpoint(url));
            Check("mcp.localhost", () => HttpTransport.Endpoint("http://localhost:8080/mcp").Port == 8080);
            Check("mcp.ipv6", () => HttpTransport.Endpoint("http://[::1]/mcp").IsLoopback);
            Reject<FormatException>("mcp.oauth_port", () => new McpServer
            {
                Name = "a",
                Transport = "http",
                OAuth = true,
                Url = "https://example.org",
                CallbackPort = 65536
            }.Validate(dir));
            Check("mcp.oauth_bearer", () =>
            {
                var server = new McpServer { Name = "a", Transport = "http", OAuth = true, Bearer = "token", Url = "https://example.org" };
                server.Validate(dir);
                return server.Bearer == null;
            });
            Check("mcp.tool_name", () => new McpServer { Name = "demo" }.ToolId("echo") == "demo__echo");
            Check("mcp.long_tool", () => new McpServer { Name = "demo" }.ToolId(new string('x', 99)).Length <= 64);
            Func<string, McpServer> fixture = scenario =>
            {
                var server = new McpServer
                {
                    Name = "local",
                    Command = typeof(Program).Assembly.Location,
                    Arguments = new[] { "--mcp", scenario },
                    Extra = new Dictionary<string, JToken>()
                };
                server.Validate(dir);
                return server;
            };
            Check("mcp.cache_identity", () => fixture("one").CachePath != fixture("two").CachePath);
            Check("mcp.stdio_call", () =>
            {
                var server = fixture("ok");
                using (var client = new McpClient(server))
                {
                    Equal("echo", (string)client.Discover().Single()["name"], "discovery");
                    Equal(1, server.Cached().Count, "cache");
                    return (string)client.Call("echo", "{value:'hello'}")["content"][0]["text"] == "hello";
                }
            });
            Check("mcp.pagination", () =>
            {
                using (var client = new McpClient(fixture("pages"))) return client.Discover().Count == 2;
            });
            foreach (string scenario in new[] { "blank", "duplicate", "loop" })
                Reject<IOException>("mcp.stdio_" + scenario, () =>
                {
                    using (var client = new McpClient(fixture(scenario))) client.Discover();
                });
            Check("rag.merge_empty", () => AutoRagContext.MergeIntoPrompt("question", " ") == "question");
            Check("rag.merge_context", () =>
            {
                string prompt = AutoRagContext.MergeIntoPrompt("editor\n\n---\n\nquestion", "retrieval");
                return prompt.StartsWith("editor") && prompt.Contains("retrieval") && prompt.EndsWith("question");
            });
            if (IncludesGroup("http."))
                using (var server = new FakeOpenAiServer()) Http(server, root);
        }

        static void Http(FakeOpenAiServer server, string root)
        {
            string url = server.BaseUrl + "/v1/";
            Func<LLMClient> client = () => new LLMClient(url, "fixture-key", "test-model");
            Action<string, Func<bool>> request = (name, test) => Check("http." + name, () =>
            {
                server.ClearScript();
                ConfigHandler.ReloadConfig();
                ConfigHandler.SetToolsRequiringApproval(new List<string>());
                using (new ChatContext { IsShown = false }.Enter()) return test();
            });
            request("models", () => ModelsClient.ListModels(url, "fixture-key").Contains("test-model"));
            request("chatgpt_provider", () =>
            {
                ConfigHandler.SetProviders(new[] {
                    new LlmProvider { Name = "personal", Type = "ChatGPT", ServerUrl = url, ApiKey = "old-key" },
                    new LlmProvider { Name = "ChatGPT", ServerUrl = url }
                });
                var account = ConfigHandler.GetProvider("personal");
                var other = new LlmProvider { Name = "other", Type = "chatgpt" };
                ConfigHandler.SetProviders(new[] { account, other, ConfigHandler.GetProvider("ChatGPT") });
                Equal(account.ChatGPT.Id, ConfigHandler.GetProvider("personal").ChatGPT.Id, "reuse account");
                True(account.ChatGPT.Id != ConfigHandler.GetProvider("other").ChatGPT.Id, "separate accounts");
                True(account.IsChatGPT && account.ApiKey == "", "account ignores previous credentials");
                Equal(OAuthChatGPT.Resource, ConfigHandler.GetConfigValue("provider.personal.llmserver"), "fixed endpoint");
                ConfigHandler.SetConfigValue("embeddingsProvider", "personal");
                True(ConfigHandler.GetEmbeddingsProvider() == null, "no account embeddings");
                ConfigHandler.SetConfigValue("embeddingsProvider", "ChatGPT");
                return ConfigHandler.GetEmbeddingsProvider()?.Name == "ChatGPT";
            });
            request("chatgpt_models", () =>
                OAuthChatGPT.VisibleModels(JObject.Parse(@"{models:[
                    {slug:'z',visibility:'list'}, {slug:'hidden',visibility:'hide'},
                    {slug:'a',visibility:'list'}, {slug:'z',visibility:'list'}]}")).SequenceEqual(new[] { "z", "a" }));
            request("chatgpt_identity", () =>
            {
                using (var rsa = new RSACryptoServiceProvider(2048, new CspParameters(24)))
                {
                    rsa.PersistKeyInCsp = false;
                    var key = rsa.ExportParameters(false);
                    var keys = new JArray(new JObject { ["kid"]="test", ["kty"]="RSA",
                        ["n"]=global::OAuth.Base64UrlEncode(key.Modulus), ["e"]=global::OAuth.Base64UrlEncode(key.Exponent) });
                    string data = global::OAuth.Base64UrlEncode(Encoding.UTF8.GetBytes("{'alg':'RS256','kid':'test'}")) + "." +
                        global::OAuth.Base64UrlEncode(Encoding.UTF8.GetBytes("{'iss':'https://auth.openai.com','aud':'app','sub':'user','nonce':'abc','exp':4102444800}"));
                    string jwt = data + "." + global::OAuth.Base64UrlEncode(rsa.SignData(Encoding.ASCII.GetBytes(data), "SHA256"));
                    Equal("user", (string)OAuthChatGPT.Verify(jwt, "app", "abc", keys)["sub"], "verified user");
                    try { OAuthChatGPT.Verify(jwt, "app", "wrong", keys); }
                    catch (IOException) { return true; }
                    throw new Exception("Accepted incorrect nonce");
                }
            });
            request("mode_providers", () =>
            {
                ConfigHandler.SetProviders(new[]
                {
                    new LlmProvider { Name = "first", ServerUrl = url, ApiKey = "key-a" },
                    new LlmProvider { Name = "second", ServerUrl = server.BaseUrl + "/other/v1", ApiKey = "key-b" }
                });
                ModeRegistry.GetEditableSnapshot(out var original, out var custom);
                var modes = new Dictionary<string, ModeDefinition>(original);
                var agent = modes[ModeIds.Agent] = ModeRegistry.Get(ModeIds.Agent);
                agent.Provider = "first";
                agent.Model = "agent-model";
                agent.ReasoningEffort = "";
                var plan = modes[ModeIds.Plan] = ModeRegistry.Get(ModeIds.Plan);
                plan.Provider = "Second";
                plan.Model = "plan-model";
                plan.ReasoningEffort = "high";
                try
                {
                    ModeRegistry.Save(modes, custom);
                    ModeRegistry.Reload();
                    var values = ConfigHandler.GetAllValues(ModeIds.Plan).ToDictionary(p => p.Key, p => p.Value);
                    Equal("key-b", values["apiKey"], "tool key");
                    True(!values.ContainsValue("key-a"), "other provider keys excluded");
                    var llm = new LLMClient();
                    server.EnqueueContent("plan");
                    llm.ProcessConversation("plan", null, s => { }, modeId: ModeIds.Plan);
                    Equal("/other/v1/chat/completions", server.LastPath, "plan path");
                    Equal("Bearer key-b", server.LastAuthorization, "plan key");
                    Equal("plan-model", (string)JObject.Parse(server.LastBody)["model"], "plan model");
                    Equal("high", (string)JObject.Parse(server.LastBody)["reasoning_effort"], "plan effort");
                    server.EnqueueContent("done");
                    llm.ProcessConversation("execute", null, s => { });
                    Equal("/v1/chat/completions", server.LastPath, "agent path");
                    Equal("Bearer key-a", server.LastAuthorization, "agent key");
                    Equal("agent-model", (string)JObject.Parse(server.LastBody)["model"], "agent model");
                    True(JObject.Parse(server.LastBody)["reasoning_effort"] == null, "agent uses API default");
                    ConfigHandler.SetProviders(new[] { ConfigHandler.GetProvider("second") });
                    string output = "";
                    llm.ProcessConversation("missing", null, s => output += s);
                    return output.Contains("Select a provider") && server.LastAuthorization == "Bearer key-a";
                }
                finally { ModeRegistry.Save(original, custom); }
            });
            Func<string, LLMClient> configured = type =>
            {
                string name = ModeRegistry.Get(ModeIds.Agent).Provider;
                ConfigHandler.SetProviders(new[] { new LlmProvider { Name = string.IsNullOrEmpty(name) ? "fixture" : name,
                    Type = type, ServerUrl = url, ApiKey = "fixture-key" } });
                return new LLMClient();
            };
            request("unknown_provider_type", () =>
            {
                var llm = configured("typo");
                string before = server.LastBody;
                string output = "";
                llm.ProcessConversation("unsupported type", null, s => output += s);
                Contains(output, "Unknown provider type: typo", "configuration error");
                return server.LastBody == before && !llm.Conversation.Any(m => m.Role == "assistant");
            });
            request("blank_provider_type", () =>
            {
                server.EnqueueContent("ok");
                configured("  ").ProcessConversation("default", null, s => { });
                return server.LastPath == "/v1/chat/completions";
            });
            var done = new { type = "response.completed" };
            request("responses_history", () =>
            {
                var llm = configured(" Responses ");
                var message = new { type = "message", content = new[] { new { type = "output_text", text = "first" } } };
                server.EnqueueEvents(new { type = "response.reasoning_summary_text.delta", delta = "reason" },
                    new { type = "response.output_text.delta", delta = "first" },
                    new { type = "response.completed", response = new { output = new[] { message } } });
                llm.ProcessConversation("one", null, s => { }, context: "editor context");
                server.EnqueueEvents(new { type = "response.completed", response = new { output = new[] { message } } });
                llm.ProcessConversation("two", null, s => { });
                Equal("/v1/responses", server.LastPath, "path");
                Equal("Bearer fixture-key", server.LastAuthorization, "auth");
                var body = JObject.Parse(server.LastBody);
                True(!(bool)body["store"] && (bool)body["stream"] && body["previous_response_id"] == null, "stateless");
                True(body["instructions"] != null && body["messages"] == null, "instructions");
                True(body["tools"].Any() && body["tools"].All(t => (string)t["type"] == "function"
                    && t["name"] != null && t["function"] == null && !(bool)t["strict"]), "local functions");
                var input = (JArray)body["input"];
                True(input.Count == 3 && input.All(m => (string)m["type"] == "message"), "typed history");
                Contains((string)input[0]["content"], "editor context", "context");
                Equal("first", (string)input[1]["content"], "assistant text once");
                Equal("first", llm.Conversation.Last().Content, "completed-only output");
                server.EnqueueEvents(new { type = "response.output_text.delta", delta = "A title" }, done);
                return llm.CreateTitleClient().GenerateTitle("one", "first") == "A title";
            });
            request("responses_tool_loop", () =>
            {
                string file = Path.Combine(root, "responses.txt");
                File.WriteAllText(file, "fixture text");
                string args = JObject.FromObject(new { file_path = file }).ToString();
                var reasoning = new { type = "reasoning", encrypted_content = "opaque" };
                var call = new { type = "function_call", call_id = "read1", name = "read_file", arguments = "" };
                server.EnqueueEvents(new { type = "response.output_item.done", output_index = 0, item = reasoning },
                    new { type = "response.output_item.added", output_index = 1, item = call },
                    new { type = "response.function_call_arguments.delta", output_index = 1, delta = args.Substring(0, 2) },
                    new { type = "response.function_call_arguments.done", output_index = 1, arguments = args }, done);
                server.EnqueueEvents(new { type = "response.output_text.delta", delta = "done" }, done);
                var llm = configured("responses");
                llm.ProcessConversation("read", null, s => { });
                var input = JObject.Parse(server.LastBody)["input"];
                Equal("opaque", (string)input[1]["encrypted_content"], "reasoning replay");
                Equal(args, (string)input[2]["arguments"], "arguments");
                Equal("function_call_output", (string)input.Last["type"], "tool output");
                Equal("read1", (string)input.Last["call_id"], "call ID");
                Contains((string)input.Last["output"], "fixture text", "read result");
                return llm.Conversation.Last().Content == "done";
            });
            request("responses_incomplete", () =>
            {
                server.EnqueueEvents(new { type = "response.output_item.added",
                    item = new { type = "function_call", call_id = "skip", name = "read_file", arguments = "{}" } },
                    new { type = "response.incomplete", response = new { incomplete_details = new { reason = "limit" } } });
                var llm = configured("responses");
                string output = "";
                llm.ProcessConversation("read", null, s => output += s);
                return output.Contains("limit") && !llm.Conversation.Any(m => m.Role == "tool");
            });
            request("content", () =>
            {
                server.EnqueueContent("test response");
                var llm = client();
                string output = "";
                llm.ProcessConversation("test question", null, s => output += s);
                return output.Contains("test response") && llm.Conversation.Last().Content == "test response";
            });
            request("payload", () =>
            {
                server.EnqueueContent("ok");
                client().ProcessConversation("question", null, s => { }, context: "context");
                var body = JObject.Parse(server.LastBody);
                Equal("/v1/chat/completions", server.LastPath, "path");
                Equal("Bearer fixture-key", server.LastAuthorization, "auth");
                Equal("test-model", (string)body["model"], "model");
                return (bool)body["stream"] && body["tools"].Any() && body["messages"].Last["content"].ToString().Contains("context");
            });
            request("reasoning", () =>
            {
                server.EnqueueReasoningThenContent("thinking", "final");
                var llm = client();
                llm.ProcessConversation("hi", null, s => { });
                return llm.Conversation.Last().Content == "final";
            });
            request("null_error", () =>
            {
                server.EnqueueContentWithNullError("ok");
                var llm = client();
                llm.ProcessConversation("hi", null, s => { });
                return llm.Conversation.Last().Content == "ok";
            });
            request("api_error", () =>
            {
                string output = "";
                server.EnqueueApiError("fixture failure");
                client().ProcessConversation("hi", null, s => output += s);
                return output.Contains("fixture failure");
            });
            request("recovery", () =>
            {
                var llm = client();
                server.EnqueueHttpError(500, "temporary");
                server.EnqueueContent("recovered");
                string output = "";
                llm.ProcessConversation("first", null, s => output += s);
                True(output.Contains("500") || output.Contains("temporary"), output);
                llm.ProcessConversation("second", null, s => { });
                return llm.Conversation.Last().Content == "recovered";
            });
            request("read_tool_loop", () =>
            {
                string file = Path.Combine(root, "tool.txt");
                File.WriteAllText(file, "tool payload");
                server.EnqueueToolCall("read_file", "read1", JObject.FromObject(new { file_path = file }).ToString());
                server.EnqueueContent("done");
                var llm = client();
                llm.ProcessConversation("read", null, s => { });
                var tool = llm.Conversation.Single(m => m.Role == "tool");
                return tool.ToolCallId == "read1" && tool.Content.Contains("tool payload") &&
                    server.LastBody.Contains("tool payload") && llm.Conversation.Last().Content == "done";
            });
            request("approval_denied", () =>
            {
                ConfigHandler.SetToolsRequiringApproval(new List<string> { "read_file" });
                bool asked = false;
                ChatContext.Current.ApprovalHandler = (name, args, edit) => { asked = true; return ApprovalResult.Rejected; };
                server.EnqueueToolCall("read_file", "read2", "{\"file_path\":\"missing\"}");
                server.EnqueueContent("done");
                client().ProcessConversation("read", null, s => { });
                return asked && server.LastBody.Contains("read2");
            });
            request("steering", () =>
            {
                var queue = new ConversationSteerer();
                queue.Queue("more context");
                server.EnqueueContent("first");
                server.EnqueueContent("second");
                var llm = client();
                llm.ProcessConversation("question", null, s => { }, dequeueSteerMessage: queue.TryDequeue);
                return llm.Conversation.Last().Content == "second" && server.LastBody.Contains("more context");
            });
            request("summary", () =>
            {
                server.EnqueueContent("short summary");
                return client().SummarizeConversation(new List<Message> { new Message("user", "long prompt") }).Contains("short summary");
            });
            request("compaction", () =>
            {
                ConfigHandler.SetContextWindowSize(12000);
                var llm = client();
                llm.Conversation.Add(new Message("user", new string('x', 100000)));
                llm.Conversation.Add(new Message("assistant", "earlier answer"));
                server.EnqueueContent("compressed history");
                server.EnqueueContent("final");
                llm.ProcessConversation("latest question", null, s => { });
                return server.LastBody.Contains("compressed history") && server.LastBody.Contains("latest question") &&
                    !server.LastBody.Contains(new string('x', 1000));
            });
            request("jev", () =>
            {
                ConfigHandler.SetJevBaseUrl(url + "systemone");
                server.SystemOneChoice = "allow";
                return JevDecisionClient.Decide("read_file", "{}", "read", new List<JevContextMessage>()).Choice == JevGateChoice.Allow;
            });
            server.EmbeddingFor = s => new[] { (float)s.Length, 1f };
            Func<EmbeddingsClient> embed = () => new EmbeddingsClient(url, "fixture-key", "embed");
            request("incremental_index", () =>
            {
                string folder = Directory.CreateDirectory(Path.Combine(root, "semantic")).FullName;
                string path = Path.Combine(folder, "First.cs");
                File.WriteAllText(path, "class First {}");
                File.WriteAllText(Path.Combine(folder, "Other.cs"), "class Other {}");
                EditorService.Host = new EnvDTE80.DTE2 { Solution = new EnvDTE.Document { FullName = Path.Combine(folder, "Test.sln") } };
                try
                {
                    ConfigHandler.SetIndexingMode(IndexingMode.Semantic);
                    ConfigHandler.SetProviders(new[]
                    {
                        new LlmProvider { Name = "chat", ServerUrl = server.BaseUrl + "/other/v1" },
                        new LlmProvider { Name = "vectors", ServerUrl = url, ApiKey = "fixture-key" }
                    });
                    ConfigHandler.SetConfigValue("embeddingsProvider", "vectors");
                    ConfigHandler.SetConfigValue("embeddingsModel", "embed");
                    WaitForIndex(CodebaseIndexer.RequestFullIndex);
                    var index = CodebaseIndex.GetCurrent();
                    Equal(2, index.Vectors.Count, "initial vectors");
                    int before = server.EmbeddingsInputs.Count;
                    WaitForIndex(() => CodebaseIndexer.RequestIndexFile(path));
                    WaitForIndex(CodebaseIndexer.RequestReconcile);
                    Equal(before, server.EmbeddingsInputs.Count, "unchanged inputs");
                    ConfigHandler.SetConfigValue("embeddingsProvider", "chat");
                    WaitForIndex(() => CodebaseIndexer.RequestIndexFile(path));
                    Equal(before + 2, server.EmbeddingsInputs.Count, "changed endpoint rebuilds all vectors");
                    before = server.EmbeddingsInputs.Count;
                    File.WriteAllText(path, "class Replacement {}");
                    WaitForIndex(() => CodebaseIndexer.RequestIndexFile(path));
                    CodebaseIndex.Invalidate();
                    index = CodebaseIndex.GetCurrent();
                    return server.EmbeddingsInputs.Count == before + 1 && index.Vectors.Count == 2 &&
                        Directory.GetFiles(index.RootDir, "vectors*.bin").Length == 2 &&
                        index.Symbols.Any(s => s.Name == "Replacement");
                }
                finally
                {
                    EditorService.Host = null;
                    CodebaseIndex.Invalidate();
                    ConfigHandler.ReloadConfig();
                }
            });
            request("embedding", () => embed().Embed("hello")[0] == 5);
            request("batches", () =>
            {
                int before = server.EmbeddingsRequestCount;
                var vectors = embed().EmbedBatch(Enumerable.Repeat("text", 33).ToList());
                return vectors.Count == 33 && server.EmbeddingsRequestCount - before == 2;
            });
            request("embedding_error", () =>
            {
                server.EmbeddingsStatusCode = 500;
                try { embed().Embed("test"); return false; }
                catch (EmbeddingsException) { return true; }
                finally { server.EmbeddingsStatusCode = 200; }
            });
            request("embedding_missing", () =>
            {
                server.EmbeddingsVectorCount = 0;
                try { embed().Embed("missing"); return false; }
                catch (EmbeddingsException) { return true; }
                finally { server.EmbeddingsVectorCount = 32; }
            });
            ConfigHandler.ReloadConfig();
        }
    }
}


