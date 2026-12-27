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
        static void Workflows(string root)
        {
            string dir = Directory.CreateDirectory(Path.Combine(root, "solution")).FullName;
            string solution = Path.Combine(dir, "Example.sln");
            EditorService.Host = new EnvDTE80.DTE2 { Solution = new EnvDTE.Document { FullName = solution } };
            try
            {
                Check("workspace.resolve", () => CodebaseIndex.ResolveWorkspace(out string key, out string folder) && key == solution && folder == dir);
                Check("workspace.plan_path", () => PlanFile.IsPlanFile(Path.Combine(dir, "PLAN.md")) && !PlanFile.IsPlanFile(Path.Combine(root, "PLAN.md")));
                Check("workspace.plan_read", () =>
                {
                    File.WriteAllText(Path.Combine(dir, "PLAN.md"), "Build first");
                    return PlanFile.ReadAll().Contains("Build first");
                });
                Check("workspace.instructions", () =>
                {
                    File.WriteAllText(Path.Combine(root, "CLAUDE.md"), "outer rules");
                    File.WriteAllText(Path.Combine(dir, "AGENTS.md"), "inner rules");
                    File.WriteAllText(Path.Combine(dir, "CLAUDE.md"), "unused rules");
                    string text = ProjectInstructions.Load();
                    return text.Contains("outer rules") && text.IndexOf("inner rules") > text.IndexOf("outer rules") && !text.Contains("unused rules");
                });
                Check("workspace.search_empty", () => CodebaseSearchTool.Search("", out int code).Contains("required") && code != 0);
                ConfigHandler.SetIndexingMode(IndexingMode.Symbol);
                foreach (bool reconcile in new[] { false, true })
                    Run("indexer.callers_" + (reconcile ? "reconcile" : "save"), () =>
                    {
                        string folder = Directory.CreateDirectory(Path.Combine(dir, "callers" + reconcile)).FullName;
                        string solutionPath = Path.Combine(folder, "Test.sln");
                        EditorService.Host.Solution.FullName = solutionPath;
                        string definition = Path.Combine(folder, "Widget.cs");
                        string caller = Path.Combine(folder, "Consumer.cs");
                        File.WriteAllText(caller, "Widget first;\nReplacement second;");
                        File.WriteAllText(definition, "public class Widget {}");
                        WaitForIndex(CodebaseIndexer.RequestFullIndex);

                        void AssertCaller(string name, int line)
                        {
                            var symbol = CodebaseIndex.LoadFor(folder, solutionPath).Symbols.Single(s => s.Name == name);
                            Equal(1, symbol.Callers?.Count ?? 0, name + " caller count");
                            Equal(caller, symbol.Callers.Single().File, name + " caller file");
                            Equal(line, symbol.Callers.Single().Line, name + " caller line");
                        }
                        void Update(string source, int minutes)
                        {
                            File.WriteAllText(definition, source);
                            File.SetLastWriteTimeUtc(definition, DateTime.UtcNow.AddMinutes(minutes));
                            if (reconcile) WaitForIndex(CodebaseIndexer.RequestReconcile);
                            else WaitForIndex(() => CodebaseIndexer.RequestIndexFile(definition));
                        }

                        AssertCaller("Widget", 1);
                        Update("\npublic class Widget {}", 1);
                        AssertCaller("Widget", 1);
                        Update("public class Replacement {}", 2);
                        AssertCaller("Replacement", 2);

                        // A local definition takes precedence until its file is removed.
                        File.WriteAllText(caller, "public class Replacement {}\nReplacement second;");
                        WaitForIndex(() => CodebaseIndexer.RequestIndexFile(caller));
                        var candidates = CodebaseIndex.LoadFor(folder, solutionPath).Symbols;
                        Equal(0, candidates.Single(s => s.File == definition).Callers?.Count ?? 0, "redirected caller");
                        Equal(1, candidates.Single(s => s.File == caller).Callers.Count, "local caller");
                        File.Delete(definition);
                        if (reconcile) WaitForIndex(CodebaseIndexer.RequestReconcile);
                        else WaitForIndex(() => CodebaseIndexer.RequestRemoveFile(definition));
                        AssertCaller("Replacement", 2);
                    });
                foreach (string scenario in new[] { "first", "unchanged", "update", "remove", "restart", "clear", "search" })
                    Check("indexer." + scenario, () =>
                    {
                        string folder = Directory.CreateDirectory(Path.Combine(dir, scenario)).FullName;
                        EditorService.Host.Solution.FullName = Path.Combine(folder, "Test.sln");
                        string path = Path.Combine(folder, "Widget.cs");
                        File.WriteAllText(path, "public class Widget {}");
                        WaitForIndex(CodebaseIndexer.RequestFullIndex);
                        var index = CodebaseIndex.GetCurrent();
                        Equal("Widget", index.Symbols.Single().Name, "first pass");
                        switch (scenario)
                        {
                            case "unchanged":
                                File.SetLastWriteTimeUtc(index.SymbolsPath, DateTime.UtcNow.AddDays(-1));
                                DateTime symbols = File.GetLastWriteTimeUtc(index.SymbolsPath);
                                DateTime manifest = File.GetLastWriteTimeUtc(index.ManifestPath);
                                WaitForIndex(CodebaseIndexer.RequestReconcile);
                                WaitForIndex(() => CodebaseIndexer.RequestIndexFile(path));
                                True(File.GetLastWriteTimeUtc(index.ManifestPath) == manifest, "unchanged manifest");
                                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));
                                WaitForIndex(() => CodebaseIndexer.RequestIndexFile(path));
                                var reloaded = CodebaseIndex.LoadFor(folder, index.SolutionKey);
                                return File.GetLastWriteTimeUtc(index.SymbolsPath) == symbols &&
                                    reloaded.Manifest.Files[path].Mtime == File.GetLastWriteTimeUtc(path).Ticks;
                            case "update":
                                File.WriteAllText(path, "public class Replacement {}");
                                WaitForIndex(() => CodebaseIndexer.RequestIndexFile(path));
                                return CodebaseIndex.GetCurrent().Symbols.Single().Name == "Replacement";
                            case "remove":
                                File.Delete(path);
                                WaitForIndex(() => CodebaseIndexer.RequestRemoveFile(path));
                                return !CodebaseIndex.GetCurrent().Symbols.Any();
                            case "restart":
                                CodebaseIndex.Invalidate();
                                return CodebaseIndex.GetCurrent().Symbols.Single().Name == "Widget";
                            case "clear":
                                WaitForIndex(CodebaseIndexer.RequestClearIndex);
                                return !File.Exists(index.ManifestPath) && !CodebaseIndex.GetCurrent().Symbols.Any();
                            case "search":
                                return CodebaseSearchTool.Search("Widget", out int code).Contains("Widget.cs") && code == 0;
                            default:
                                return File.Exists(index.ManifestPath) && index.GetStatus().FileCount == 1;
                        }
                    });
            }
            finally
            {
                EditorService.Host = null;
                CodebaseIndex.Invalidate();
                ConfigHandler.ReloadConfig();
            }

            foreach (ApprovalResult decision in Enum.GetValues(typeof(ApprovalResult)))
            {
                foreach (bool existing in new[] { true, false })
                    Check("preview." + (existing ? "overwrite_" : "create_") + decision, () =>
                    {
                        string file = Path.Combine(dir, decision + (existing ? "old" : "new"));
                        if (existing) File.WriteAllText(file, "original");
                        ConfigHandler.SetToolsRequiringApproval(new List<string> { "write_file" });
                        bool asked = false;
                        using (new ChatContext
                        {
                            IsShown = false,
                            ApprovalHandler = (name, args, edit) =>
                            { asked = edit != null; return decision; }
                        }.Enter())
                            WriteFileTool.Write(file, "proposed", out _);
                        return asked && (decision == ApprovalResult.Approved ? File.ReadAllText(file) == "proposed" :
                            existing ? File.ReadAllText(file) == "original" : !File.Exists(file));
                    });
            }
            ConfigHandler.ReloadConfig();
            Registry(root);
        }

        // The indexer exposes progress before its worker releases the single-run guard.
        // Wait for the guard itself so a subsequent operation cannot be dropped.
        static void WaitForIndex(Action start)
        {
            var running = typeof(CodebaseIndexer).GetField("_running", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            start();
            True(System.Threading.SpinWait.SpinUntil(() => (int)running.GetValue(null) == 0, 5000), "indexer completion");
            var status = IndexingStatusReporter.Current;
            True(status.Phase != "error", status.Error);
        }

        static void Registry(string root)
        {
            if (!IncludesGroup("registry.")) return;
            string folder = Directory.CreateDirectory(Path.Combine(root, "registry")).FullName;
            var manifest = JObject.Parse(@"{
                name:'Fixture',options:[{name:'fixtureOption',default:'configured'}],
                tools:[
                    {name:'fixture_echo',description:'Echo input',backgroundable:true,
                        parameters:[{name:'value',required:true}]},
                    {name:'fixture_owned',backgroundable:true,parameters:[{name:'run_in_background'}]}
                ]}");
            manifest["executable"] = typeof(Program).Assembly.Location;
            File.WriteAllText(Path.Combine(folder, "broken.json"), "invalid");
            File.WriteAllText(Path.Combine(folder, "valid.json"), manifest.ToString());
            ExternalToolRegistry.LoadToolsFromDirectory(folder);
            Check("registry.discover", () => ExternalToolRegistry.HasTool("fixture_echo") && ExternalToolRegistry.GetToolDescription("fixture_echo") == "Echo input");
            Check("registry.background", () => ExternalToolRegistry.IsBackgroundable("fixture_echo") && !ExternalToolRegistry.IsBackgroundable("fixture_owned"));
            Check("registry.schema", () => ExternalToolRegistry.BuildToolsArray().Any(t => (string)t["function"]["name"] == "fixture_echo" &&
                (string)t["function"]["parameters"]["required"][0] == "value"));
            Check("registry.unknown", () =>
            {
                ExternalToolRegistry.ExecuteToolCall("absent", "{}", out string text, out int code, out _, out _);
                return code != 0 && text.Contains("unknown");
            });
            foreach (string name in new[] { "fixture_echo", "fixture_owned" })
                Check("registry.stdin_" + name, () =>
                {
                    ExternalToolRegistry.ExecuteToolCall(name, "{value:'hello',run_in_background:true}", out string text, out int code, out _, out _);
                    Equal(0, code, text);
                    return text.Contains("configured|") && text.Contains("hello") && text.Contains("run_in_background") == (name == "fixture_owned");
                });
        }
    }
}

