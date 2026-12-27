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
        static void Check(string name, Func<bool> test) => Run(name, () => True(test(), name));

        static void Reject<T>(string name, Action action) where T : Exception
        {
            Run(name, () =>
            {
                try { action(); }
                catch (T) { return; }
                throw new TestFailureException("Expected " + typeof(T).Name);
            });
        }

        static void Storage(string root)
        {
            string dir = Directory.CreateDirectory(Path.Combine(root, "files")).FullName;
            string src = Path.Combine(dir, "hello world.txt");
            string missing = Path.Combine(dir, "absent");
            File.WriteAllText(src, "first\r\n第二\nlast");
            Check("read.basic", () => FileHandler.ReadFile(src, out int code).Contains("第二") && code == 0);
            Check("read.offset", () => !FileHandler.ReadFile(src, out _, 2).Contains("first"));
            Check("read.end", () => FileHandler.ReadFile(src, out _, 3).Contains("last"));
            Check("read.beyond", () => FileHandler.ReadFile(src, out _, 4).Contains("exceeds"));
            Check("read.missing", () => FileHandler.ReadFile(missing, out int code).Contains("not found") && code != 0);
            Check("read.empty", () =>
            {
                File.WriteAllText(src + ".empty", "");
                return FileHandler.ReadFile(src + ".empty", out _).Contains("empty");
            });
            Check("directory.list", () => FileHandler.ListDirectory(dir, out int code).Contains("hello world.txt") && code == 0);
            Check("directory.absent", () => FileHandler.ListDirectory(missing, out int code).Contains("not found") && code != 0);
            Check("directory.create", () => FileHandler.EnsureDirectoryExists(Path.Combine(dir, "sub", "child"), out _, out _) &&
                Directory.Exists(Path.Combine(dir, "sub", "child")));
            foreach (bool move in new[] { true, false })
            {
                string verb = move ? "move" : "copy";
                Check(verb + ".success", () =>
                {
                    string from = src + verb;
                    File.Copy(src, from);
                    string to = from + ".dst";
                    int code;
                    if (move) FileHandler.MoveFile(from, to, out code);
                    else FileHandler.CopyFile(from, to, out code);
                    return code == 0 && File.Exists(from) != move && File.ReadAllText(to) == File.ReadAllText(src);
                });
                Check(verb + ".missing", () =>
                {
                    int code;
                    if (move) FileHandler.MoveFile(missing, src, out code);
                    else FileHandler.CopyFile(missing, src, out code);
                    return code != 0 && File.Exists(src);
                });
            }
            Check("delete.success", () =>
            {
                File.WriteAllText(src + "del", "x");
                FileHandler.DeleteFile(src + "del", out int code);
                return code == 0 && !File.Exists(src + "del");
            });
            Check("delete.absent", () => FileHandler.DeleteFile(missing, out int code).Contains("not found") && code != 0);
            Check("edit_file.missing", () => SearchReplaceTool.Preview(missing, new List<SearchReplaceTool.Block>()).Errors.Any());
            Check("edit_file.normalize", () => SearchReplaceTool.ParseEdits(new JArray(Edit("a\r\nb", "c\rd"))).Single().Search == "a\nb");
            Check("edit_file.diff", () =>
            {
                string diff = SearchReplaceTool.BuildUnifiedDiff("before", "after", 10);
                return diff.Contains("before") && diff.Contains("after");
            });
            Check("edit_file.inline", () => SearchReplaceTool.BuildInlinePreview(SearchReplaceTool.Preview(src,
                SearchReplaceTool.ParseEdits(new JArray(Edit("last", "end"))))).Spans.Any());
            foreach (string folder in new[] { ".git", "OBJ", "node_modules", "vendor", ".vs", "__pycache__", "packages" })
                Check("scan.exclude_" + folder, () => FileScanFilter.ShouldSkipDir(folder));
            foreach (string file in new[] { "program.exe", "photo.JPG", "archive.zip", "cache.pdb", "data.lock" })
                Check("scan.ignore_" + file, () => FileScanFilter.ShouldSkipFile(file));
            Check("scan.include_source", () => !FileScanFilter.ShouldSkipFile("main.cs") && !FileScanFilter.ShouldSkipDir("src"));

            foreach (var sample in new Dictionary<string, string> {
                {"cs","public class Sample {}"}, {"py","def Sample(x):"}, {"js","function Sample() {}"},
                {"cpp","class Sample {"}, {"java","public class Sample {"}, {"ts","interface Sample {"} })
                Check("symbols." + sample.Key, () => SymbolExtractor.Extract("example." + sample.Key, sample.Value)
                    .Any(s => s.Name == "Sample" && s.Line == 1));

            SkillCases();
            History(root);
            IndexCases(root);
        }

        static void SkillCases()
        {
            Check("skills.enabled", () => SkillHandler.AnySkillToolEnabled(new[] { "view_skill" }));
            Check("skills.disabled", () => !SkillHandler.AnySkillToolEnabled(new[] { "read_file" }));
            Check("skills.author", () => SkillHandler.CanAuthorSkills(new[] { "create_skill" }));
            Check("skills.read_only", () => !SkillHandler.CanAuthorSkills(new[] { "view_skill" }));
            foreach (string name in new[] { "Bad", "two words", "a/b", "", new string('x', 65) })
                Reject<ArgumentException>("skills.invalid_" + name.Replace("/", "_"), () => SkillHandler.CreateSkill(name, "d", "body"));
            Reject<ArgumentException>("skills.no_description", () => SkillHandler.CreateSkill("a", "", "body"));
            Reject<ArgumentException>("skills.no_body", () => SkillHandler.CreateSkill("b", "desc", ""));
            Reject<InvalidOperationException>("skills.view_absent", () => SkillHandler.ViewSkill("absent", null));
            Reject<InvalidOperationException>("skills.edit_absent", () => SkillHandler.EditSkill("absent", "d", "body"));
            Reject<InvalidOperationException>("skills.remove_absent", () => SkillHandler.RemoveSkill("absent"));
            Check("skills.create", () =>
            {
                SkillHandler.CreateSkill("create-test", "description", "instructions");
                return SkillHandler.ViewSkill("create-test", null).Contains("instructions");
            });
            Check("skills.update", () =>
            {
                SkillHandler.CreateSkill("update", "description", "old");
                SkillHandler.EditSkill("update", null, "new body");
                return SkillHandler.ViewSkill("update", null).Contains("new body");
            });
            Check("skills.linked_file", () =>
            {
                SkillHandler.CreateSkill("linked", "description", "body");
                SkillHandler.EditSkillFile("linked", "docs/note.txt", "sample text");
                return SkillHandler.ViewSkill("linked", "docs/note.txt").Contains("sample text");
            });
            Check("skills.context", () =>
            {
                SkillHandler.CreateSkill("listed", "test description", "body");
                return SkillHandler.GetContext(new[] { "view_skill" }).Contains("test description");
            });
            Check("skills.remove", () =>
            {
                SkillHandler.CreateSkill("erase", "description", "body");
                SkillHandler.RemoveSkill("erase");
                return !Directory.Exists(Path.Combine(SkillHandler.GetSkillsDirectory(), "erase"));
            });
            Reject<InvalidOperationException>("skills.duplicate", () =>
            {
                SkillHandler.CreateSkill("dup", "desc", "body");
                SkillHandler.CreateSkill("dup", "desc", "second");
            });
            foreach (string path in new[] { "../escape", "SKILL.md", "", "docs/../../escape" })
                Reject<ArgumentException>("skills.guard_" + path, () =>
                {
                    string name = "guard-" + Guid.NewGuid().ToString("N");
                    SkillHandler.CreateSkill(name, "desc", "body");
                    SkillHandler.EditSkillFile(name, path, "text");
                });
        }

        static void History(string root)
        {
            Check("history.empty_title", () => ChatHistory.MakeTitle(" \t") == null);
            Check("history.whitespace", () => ChatHistory.MakeTitle(" a \n b ") == "a b");
            Check("history.truncate", () => ChatHistory.MakeTitle(new string('a', 90)) == new string('a', 60) + "...");
            Check("history.thinking", () => ChatHistory.CleanModelTitle("<think>hide\nme</think>Title: Test.") == "Test");
            Check("history.markdown", () => ChatHistory.CleanModelTitle("**Hello**\nignore") == "Hello");
            Check("history.no_answer", () => ChatHistory.CleanModelTitle("<think>x</think>") == null);
            Check("history.workspaces", () => ChatHistory.DirectoryFor(root) != ChatHistory.DirectoryFor(root + "2"));
            Check("history.unique", () => ChatHistory.NewSessionPath(root) != ChatHistory.NewSessionPath(root));
            Check("history.notifications", () =>
            {
                int count = 0;
                var item = new ChatHistoryEntry();
                item.PropertyChanged += (s, e) => { if (e.PropertyName == "IsCurrent") count++; };
                item.IsCurrent = item.IsCurrent = true;
                return count == 1;
            });
            Check("history.roundtrip", () =>
            {
                string path = ChatHistory.NewSessionPath(root);
                var chat = new ChatSessionData { Workspace = root, Title = "日本語", Mode = "debug" };
                chat.Messages.Add(new Message("user", "question") { Context = "context" });
                chat.Messages.Add(new Message("assistant", "") { ToolCalls = new List<Call> { new Call("read_file", "{}", "call") } });
                chat.Messages.Add(new Message("tool", "reply") { ToolCallId = "call" });
                ChatHistory.Save(path, chat);
                var saved = ChatHistory.Load(path);
                return saved.Title == chat.Title && saved.Workspace == root && saved.Mode == "debug" &&
                    saved.Messages[0].Context == "context" && saved.Messages[1].ToolCalls.Single().Name == "read_file" &&
                    saved.Messages[2].ToolCallId == "call" && saved.Messages[2].Content == "reply";
            });
            Check("history.incremental", () =>
            {
                string path = ChatHistory.NewSessionPath(root);
                var chat = new ChatSessionData { Title = "saved" };
                chat.Messages.Add(new Message("user", new string('x', 9000)));
                ChatHistory.Save(path, chat);
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
                var time = File.GetLastWriteTimeUtc(path);
                ChatHistory.Save(path, chat);
                True(File.GetLastWriteTimeUtc(path) == time, "identical save skipped");
                using (var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long length = reader.Length;
                    chat.Messages.Add(new Message("assistant", "reply"));
                    ChatHistory.Save(path, chat);
                    True(reader.Length > length, "same file grew");
                }
                True(JObject.Parse(File.ReadAllText(path))["messages"].Count() == 2, "complete JSON");
                File.AppendAllText(path, "partial next turn");
                True(ChatHistory.Load(path).Messages.Count == 2, "recover staged append");
                chat.Messages[0].Content = "edited";
                ChatHistory.Save(path, chat);
                return ChatHistory.Load(path).Messages[0].Content == "edited";
            });
            Check("history.list_and_overwrite", () =>
            {
                string path = ChatHistory.NewSessionPath(root + "list");
                ChatHistory.Save(path, new ChatSessionData { Title = "old" });
                ChatHistory.Save(path, new ChatSessionData { Title = "new" });
                return ChatHistory.Read(Path.GetDirectoryName(path)).Single().Title == "new";
            });
            Check("history.prune_claimed", () =>
            {
                string workspace = root + "prune";
                string first = ChatHistory.NewSessionPath(workspace);
                ChatHistory.Save(first, new ChatSessionData { Title = "first" });
                File.SetLastWriteTimeUtc(first, DateTime.UtcNow.AddDays(-1));
                string current = ChatHistory.NewSessionPath(workspace);
                ChatHistory.Save(current, new ChatSessionData { Title = "current" });
                using (ChatHistory.Claim(first)) ChatHistory.Prune(1, current);
                True(File.Exists(first), "protected");
                ChatHistory.Prune(1, current);
                return !File.Exists(first) && File.Exists(current);
            });
        }

        static ChunkVector Vector(string file, float x, float y) =>
            new ChunkVector { File = file, Hash = file, StartLine = 1, EndLine = 2, Embedding = new[] { x, y } };

        static void IndexCases(string root)
        {
            Func<VectorStore> store = () =>
            {
                var data = new VectorStore();
                data.Add(Vector("a", 3, 4));
                data.Add(Vector("b", 1, 0));
                data.Add(Vector("c", -1, 0));
                return data;
            };
            float[] q = { 1, 0 };
            Check("rag.norm", () => store().GetByFile("a").Single().Norm == 5);
            Check("rag.ranking", () => string.Join("", store().Search(q, 0).Select(h => h.Chunk.File)) == "bac");
            Check("rag.top_k", () => store().Search(q, 1).Single().Chunk.File == "b");
            Check("rag.cosine", () => Math.Abs(store().Search(q, 2)[1].Score - .6) < .0001);
            Check("rag.zero_query", () => !store().Search(new float[2], 3).Any());
            Check("rag.dimension", () => Math.Abs(store().Search(new[] { 1f }, 3)[1].Score - .6) < .0001);
            Check("rag.empty", () => !new VectorStore().Search(q, 1).Any());
            Check("rag.remove", () => { var s = store(); return s.RemoveByFile("A") == 1 && s.Count == 2; });
            Check("rag.clear", () => { var s = store(); s.Clear(); return s.Count == 0 && s.Dimension == 0; });
            Check("rag.persist", () =>
            {
                string path = Path.Combine(root, "vectors.bin");
                store().Save(path);
                var data = VectorStore.Load(path);
                return data.Dimension == 2 && data.Count == 3 && data.Search(q, 1).Single().Chunk.Hash == "b";
            });
            Check("rag.damaged", () =>
            {
                string path = Path.Combine(root, "bad.bin");
                File.WriteAllText(path, "bad");
                return VectorStore.Load(path).Count == 0;
            });
            Check("rag.missing", () => VectorStore.Load(Path.Combine(root, "missing.bin")).Count == 0);
            Func<CodebaseIndex> index = () =>
            {
                var data = CodebaseIndex.LoadFor(root, Guid.NewGuid().ToString());
                data.AddSymbols(SymbolExtractor.Extract("a.cs", "class Widget {}"));
                data.AddChunk(Vector("a.cs", 1, 0));
                data.Manifest.Files["a.cs"] = new IndexFileEntry { SymbolCount = 1, ChunkCount = 1, Pending = true };
                return data;
            };
            Check("index.symbol", () => index().SearchSymbols("widget", 1).Single().Name == "Widget");
            Check("index.semantic", () => index().SearchSemantic(q, 1).Single().Chunk.File == "a.cs");
            Check("index.reuse", () => index().GetFileEmbeddingsByHash("a.cs")["a.cs"][0] == 1);
            Check("index.remove", () => { var i = index(); i.RemoveFileData("a.cs"); return !i.Symbols.Any() && !i.SearchSemantic(q, 1).Any(); });
            Check("index.incremental", () =>
            {
                var i = CodebaseIndex.LoadFor(root, Guid.NewGuid().ToString());
                Action<string, int> put = (file, x) =>
                {
                    i.RemoveFileData(file);
                    i.AddChunk(Vector(file, x, 1));
                    i.Manifest.Files[file] = new IndexFileEntry { ChunkCount = 1, Pending = true };
                };
                put("a.cs", 1);
                put("b.cs", 2);
                True(i.Save(), "base");
                File.SetLastWriteTimeUtc(i.VectorsPath, DateTime.UtcNow.AddDays(-1));
                DateTime time = File.GetLastWriteTimeUtc(i.VectorsPath);
                var stale = CodebaseIndex.LoadFor(root, i.SolutionKey);
                put("a.cs", 3);
                True(i.Save(), "delta");
                True(!stale.Save(), "stale writer rejected");
                True(File.GetLastWriteTimeUtc(i.VectorsPath) == time, "base unchanged");
                i = CodebaseIndex.LoadFor(root, i.SolutionKey);
                True(i.Vectors.Count == 2 && i.Vectors.GetByFile("a.cs").Single().Embedding[0] == 3, "replaced");
                i.RemoveFileData("a.cs");
                True(i.Save(), "delete");
                i = CodebaseIndex.LoadFor(root, i.SolutionKey);
                True(i.Vectors.Count == 1 && !i.Vectors.GetByFile("a.cs").Any(), "no resurrection");
                True(Directory.GetFiles(i.RootDir, "vectors*.bin").Length == 1, "collected obsolete batch");
                File.WriteAllText(i.VectorsPath, "bad");
                return !CodebaseIndex.LoadFor(root, i.SolutionKey).HasIndex;
            });
            Check("index.batch_limit", () =>
            {
                var i = CodebaseIndex.LoadFor(root, Guid.NewGuid().ToString());
                for (int n = 0; n < 33; n++)
                {
                    string file = n + ".cs";
                    i.AddChunk(Vector(file, n, 1));
                    i.Manifest.Files[file] = new IndexFileEntry { ChunkCount = 1, Pending = true };
                    True(i.Save(), "commit");
                }
                return Directory.GetFiles(i.RootDir, "vectors*.bin").Length == 1 &&
                    CodebaseIndex.LoadFor(root, i.SolutionKey).Vectors.Count == 33;
            });
            Check("index.restart", () =>
            {
                var i = index();
                i.Save();
                return CodebaseIndex.LoadFor(root, i.SolutionKey).Symbols.Single().Name == "Widget";
            });
            Check("index.clear", () => { var i = index(); i.Save(); i.Clear(); return !File.Exists(i.ManifestPath) && !i.Symbols.Any(); });
        }
    }
}

