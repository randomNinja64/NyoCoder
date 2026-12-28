using Newtonsoft.Json.Linq;
using System;
using System.Text;
using System.Collections.Generic;
using System.IO;

namespace NyoCoder
{
public static class ToolHandler
{
    public struct ToolCall
    {
        public string Id;
        public string Name;
        public string Arguments;

        public ToolCall(string name, string arguments, string id = "")
        {
            Id = id;
            Name = name;
            Arguments = arguments;
        }
    }

    public static bool ExecuteToolCall(ToolCall call, string modeId, out string toolContent, out int exitCode,
        out string imageBase64, out string imageMime)
    {
        toolContent = "";
        exitCode = 0;
        imageBase64 = null;
        imageMime = null;

        try
        {
            // Parse arguments once; all cases reuse this object.
            JObject args = ParseArguments(call.Arguments);

            // In Plan mode the only writable target is PLAN.md. write_file and
            // search_replace are the only file-modifying tools exposed in Plan mode
            // (both take "file_path"), so block any that target a different file.
            if (string.Equals(modeId, ModeIds.Plan, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(call.Name, "write_file", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(call.Name, "search_replace", StringComparison.OrdinalIgnoreCase))
                && !PlanFile.IsPlanFile(JsonExtractString(args, "file_path")))
            {
                exitCode = 1;
                toolContent = FormatCommandResult(
                    call.Name,
                    "Plan mode only allows modifying " + PlanFile.FileName + ". Other file changes are not permitted while planning.",
                    exitCode);
                return true;
            }

            switch (call.Name)
            {
                case "run_shell_command":
                    {
                        string command = GetRequiredArg(args, "command");
                        string output = RunShellCommand(command, out exitCode);
                        toolContent = FormatCommandResult(command, output, exitCode);
                        return true;
                    }

                case "read_file":
                    {
                        string filePath = GetRequiredArg(args, "file_path");
                        string offsetStr = JsonExtractString(args, "offset");
                        int lineOffset = 0;
                        if (!string.IsNullOrEmpty(offsetStr))
                            int.TryParse(offsetStr.Trim(), out lineOffset);
                        string output = FileHandler.ReadFile(filePath, out exitCode, lineOffset);
                        toolContent = FormatCommandResult("read file: " + filePath, output, exitCode);
                        return true;
                    }

                case "write_file":
                    {
                        string filePath = GetRequiredArg(args, "file_path");
                        string content = JsonExtractString(args, "content") ?? "";
                        string output = WriteFileTool.Write(filePath, content, out exitCode);
                        if (exitCode == 0)
                            CodebaseIndexer.RequestIndexFile(filePath);
                        toolContent = FormatCommandResult("write file: " + filePath, output, exitCode);
                        return true;
                    }

                case "move_file":
                    {
                        string sourcePath = GetRequiredArg(args, "source_path");
                        string destinationPath = GetRequiredArg(args, "destination_path");
                        string output = FileHandler.MoveFile(sourcePath, destinationPath, out exitCode);
                        if (exitCode == 0)
                            CodebaseIndexer.RequestRenameFile(sourcePath, destinationPath);
                        toolContent = FormatCommandResult("move file: " + sourcePath, output, exitCode);
                        return true;
                    }

                case "copy_file":
                    {
                        string sourcePath = GetRequiredArg(args, "source_path");
                        string destinationPath = GetRequiredArg(args, "destination_path");
                        string output = FileHandler.CopyFile(sourcePath, destinationPath, out exitCode);
                        if (exitCode == 0)
                            CodebaseIndexer.RequestIndexFile(destinationPath);
                        toolContent = FormatCommandResult("copy file: " + sourcePath, output, exitCode);
                        return true;
                    }

                case "delete_file":
                    {
                        string filePath = GetRequiredArg(args, "file_path");
                        string output = FileHandler.DeleteFile(filePath, out exitCode);
                        if (exitCode == 0)
                            CodebaseIndexer.RequestRemoveFile(filePath);
                        toolContent = FormatCommandResult("delete file: " + filePath, output, exitCode);
                        return true;
                    }

                case "list_directory":
                    {
                        string directoryPath = GetRequiredArg(args, "directory_path");
                        string output = FileHandler.ListDirectory(directoryPath, out exitCode);
                        toolContent = FormatCommandResult("list directory: " + directoryPath, output, exitCode);
                        return true;
                    }

                case "grep_search":
                    {
                        string pattern = GetRequiredArg(args, "pattern");
                        string directoryPath = JsonExtractString(args, "directory_path");
                        string filePattern = JsonExtractString(args, "file_pattern");
                        string caseInsensitive = JsonExtractString(args, "case_insensitive");
                        string output = GrepSearchTool.Search(pattern, directoryPath, filePattern, caseInsensitive, out exitCode);
                        string searchDesc = "grep '" + pattern + "'" + (string.IsNullOrEmpty(directoryPath) ? "" : " in " + directoryPath);
                        toolContent = FormatCommandResult(searchDesc, output, exitCode);
                        return true;
                    }

                case "codebase_search":
                    {
                        string query = GetRequiredArg(args, "query");
                        string output = CodebaseSearchTool.Search(query, out exitCode);
                        toolContent = FormatCommandResult("codebase_search: " + query, output, exitCode);
                        return true;
                    }

                case "search_replace":
                    {
                        string filePath = GetRequiredArg(args, "file_path");
                        JArray edits = args != null ? args["edits"] as JArray : null;
                        if (edits == null || edits.Count == 0)
                            throw new ArgumentException("missing 'edits' argument.");
                        string output = SearchReplaceHandler.Apply(filePath, edits, out exitCode);
                        if (exitCode == 0)
                            CodebaseIndexer.RequestIndexFile(filePath);
                        toolContent = FormatCommandResult("search_replace: " + filePath, output, exitCode);
                        return true;
                    }

                case "run_web_search":
                    {
                        string query = GetRequiredArg(args, "query");
                        string searxngInstance = ConfigHandler.GetConfigValue("searxngInstance");
                        string firecrawlEndpoint = ConfigHandler.GetConfigValue("firecrawlEndpoint");
                        string firecrawlApiKey = ConfigHandler.GetConfigValue("firecrawlApiKey");
                        int maxSearchResults = ConfigHandler.GetConfigInt("maxSearchResults", 20);
                        string output = WebSearchTool.RunWebSearch(
                            query, searxngInstance, firecrawlEndpoint, firecrawlApiKey,
                            maxSearchResults, out exitCode);
                        toolContent = FormatCommandResult("web search: " + query, output, exitCode);
                        return true;
                    }

                case "read_website":
                    {
                        string url = GetRequiredArg(args, "url");
                        int maxContentLength = ConfigHandler.GetConfigInt("maxWebContentLength", 10000);
                        int maxLinks = ConfigHandler.GetConfigInt("maxLinks", 40);
                        string firecrawlEndpoint = ConfigHandler.GetConfigValue("firecrawlEndpoint");
                        string firecrawlApiKey = ConfigHandler.GetConfigValue("firecrawlApiKey");
                        string output = WebSearchTool.ReadWebsite(
                            url, maxContentLength, maxLinks, firecrawlEndpoint, firecrawlApiKey, out exitCode);
                        toolContent = FormatCommandResult("read website: " + url, output, exitCode);
                        return true;
                    }

                case "get_image":
                    {
                        string url = GetRequiredArg(args, "URL");
                        string output = DownloadFileTool.GetImage(url, out imageBase64, out imageMime);
                        exitCode = 0;
                        toolContent = FormatCommandResult("get image: " + url, output, exitCode);
                        return true;
                    }

                case "download_file":
                    {
                        string filename = GetRequiredArg(args, "filename");
                        string url = GetRequiredArg(args, "url");
                        string output = DownloadFileTool.Download(filename, url, out exitCode);
                        if (exitCode == 0)
                            CodebaseIndexer.RequestIndexFile(filename);
                        toolContent = FormatCommandResult("download file: " + url, output, exitCode);
                        return true;
                    }

                case "view_skill":
                    {
                        string name = GetRequiredArg(args, "name");
                        string relativePath = JsonExtractString(args, "relative_path");
                        string output = SkillHandler.ViewSkill(name, relativePath);
                        toolContent = FormatCommandResult("view_skill: " + name, output, exitCode);
                        return true;
                    }

                case "create_skill":
                    {
                        string name = GetRequiredArg(args, "name");
                        string description = GetRequiredArg(args, "description");
                        string instructions = GetRequiredArg(args, "instructions");
                        string output = SkillHandler.CreateSkill(name, description, instructions);
                        toolContent = FormatCommandResult("create_skill: " + name, output, exitCode);
                        return true;
                    }

                case "edit_skill":
                    {
                        string name = GetRequiredArg(args, "name");
                        string description = JsonExtractString(args, "description");
                        string instructions = JsonExtractString(args, "instructions");
                        string output = SkillHandler.EditSkill(name, description, instructions);
                        toolContent = FormatCommandResult("edit_skill: " + name, output, exitCode);
                        return true;
                    }

                case "edit_skill_file":
                    {
                        string name = GetRequiredArg(args, "name");
                        string relativePath = GetRequiredArg(args, "relative_path");
                        string content = JsonExtractString(args, "content");
                        string output = SkillHandler.EditSkillFile(name, relativePath, content);
                        toolContent = FormatCommandResult("edit_skill_file: " + name, output, exitCode);
                        return true;
                    }

                case "remove_skill":
                    {
                        string name = GetRequiredArg(args, "name");
                        string output = SkillHandler.RemoveSkill(name);
                        toolContent = FormatCommandResult("remove_skill: " + name, output, exitCode);
                        return true;
                    }

                case "ask_user_question":
                    {
                        string question = GetRequiredArg(args, "question");
                        JArray optionsArray = args != null ? args["options"] as JArray : null;
                        string output = AskUserQuestionTool.Ask(question, optionsArray, out exitCode);
                        toolContent = FormatCommandResult("ask user: " + question, output, exitCode);
                        return true;
                    }

                case "manage_plan":
                    {
                        string action = GetRequiredArg(args, "action");
                        JArray stepsArray = args != null ? args["steps"] as JArray : null;
                        string output = ManagePlanTool.Execute(action, stepsArray, out exitCode);
                        toolContent = FormatCommandResult("manage_plan (" + action + ")", output, exitCode);
                        return true;
                    }

                default:
                    if (McpTools.Tools.ContainsKey(call.Name) && ModeRegistry.IsToolEnabled(modeId, call.Name))
                    {
                        McpTools.Execute(call.Name, call.Arguments, out toolContent, out exitCode, out imageBase64, out imageMime);
                        return true;
                    }
                    // Fall through to external tool registry (SimpleLLMChat-compatible packages)
                    if (ExternalToolRegistry.HasTool(call.Name))
                    {
                        ExternalToolRegistry.ExecuteToolCall(call.Name, call.Arguments,
                            out toolContent, out exitCode, out imageBase64, out imageMime, modeId);
                        return true;
                    }
                    toolContent = "error: unknown tool '" + call.Name + "'.";
                    return false;
            }
        }
        catch (Exception e)
        {
            exitCode = -1;
            toolContent = "error: " + e.Message;
            return true;
        }
    }

    /// <summary>
    /// JSON-first parse of external tool stdout. Stderr is appended to the parsed text
    /// so a JSON image result is kept when the tool also writes to stderr.
    /// </summary>
    public static void ParseToolStdout(string stdout, string stderr, out string text, out string imageBase64, out string imageMime)
    {
        ParseToolStdout(stdout, out text, out imageBase64, out imageMime);
        if (string.IsNullOrEmpty(stderr))
            return;
        if (string.IsNullOrEmpty(text))
            text = stderr;
        else if (text.EndsWith("\n"))
            text += stderr;
        else
            text += "\n" + stderr;
    }

    /// <summary>
    /// JSON-first parse of external tool stdout. On failure, entire stdout is plain text.
    /// </summary>
    public static void ParseToolStdout(string stdout, out string text, out string imageBase64, out string imageMime)
    {
        text = stdout ?? "";
        imageBase64 = null;
        imageMime = null;

        if (TextNormalization.IsNullOrWhiteSpace(stdout))
            return;

        string trimmed = stdout.Trim();
        if (trimmed.Length == 0 || trimmed[0] != '{')
            return;

        try
        {
            JToken root = JToken.Parse(trimmed);
            if (root.Type != JTokenType.Object)
                return;

            JObject obj = (JObject)root;

            JToken textToken = obj["text"];
            if (textToken != null && textToken.Type != JTokenType.Null)
                text = textToken.Type == JTokenType.String ? (textToken.Value<string>() ?? "") : textToken.ToString();
            else
                text = "";

            JObject image = obj["image"] as JObject;
            if (image != null)
            {
                JToken dataToken = image["data"];
                JToken mimeToken = image["mime"];
                string data = dataToken != null && dataToken.Type == JTokenType.String
                    ? dataToken.Value<string>()
                    : null;
                if (!string.IsNullOrEmpty(data))
                {
                    imageBase64 = data;
                    imageMime = mimeToken != null && mimeToken.Type == JTokenType.String
                        ? mimeToken.Value<string>()
                        : "image/png";
                    if (string.IsNullOrEmpty(imageMime))
                        imageMime = "image/png";
                }
            }

            if (string.IsNullOrEmpty(text) && !string.IsNullOrEmpty(imageBase64))
                text = "(no text)";
        }
        catch
        {
            text = stdout ?? "";
            imageBase64 = null;
            imageMime = null;
        }
    }

    // Parses a raw JSON string into a JObject once. Returns null on empty/invalid input.
    private static JObject ParseArguments(string arguments)
    {
        if (TextNormalization.IsNullOrWhiteSpace(arguments))
            return null;
        try
        {
            JToken root = JToken.Parse(arguments.Trim());
            return root as JObject;
        }
        catch { return null; }
    }

    private static string GetRequiredArg(JObject args, string argName)
    {
        string value = JsonExtractString(args, argName);
        if (string.IsNullOrEmpty(value))
            throw new ArgumentException("missing '" + argName + "' argument.");
        return value;
    }

    // Runs shell commands on the OS
    private static string RunShellCommand(string command, out int exitCode)
    {
        return ProcessRunner.RunCommand("cmd.exe", "/s /c \"" + command + "\"", out exitCode);
    }

    private static string JsonExtractString(JObject obj, string key)
    {
        if (obj == null || string.IsNullOrEmpty(key))
            return "";

        JToken token;
        if (!obj.TryGetValue(key, out token))
        {
            foreach (JProperty property in obj.Properties())
            {
                if (string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase))
                {
                    token = property.Value;
                    break;
                }
            }
        }

        if (token != null && token.Type != JTokenType.Null)
            return token.Type == JTokenType.String ? token.Value<string>() ?? "" : token.ToString();

        return "";
    }

    public static string FormatCommandResult(string command, string output, int exitCode)
    {
        return "Exit Code: " + exitCode + "\nOutput:\n" + output;
    }

    // Preview events — raised by SearchReplaceHandler and WriteFileTool via the helpers below.
    public static event Action<string, List<SearchReplaceTool.InlineSpan>> OnDiffChangesPreview;
    public static event Action<string> OnDiffPreviewCleared;

    internal static void RaiseDiffChangesPreview(string filePath, List<SearchReplaceTool.InlineSpan> spans)
    {
        if (OnDiffChangesPreview != null)
            OnDiffChangesPreview(filePath, spans);
    }

    internal static void RaiseDiffPreviewCleared(string filePath)
    {
        if (OnDiffPreviewCleared != null)
            OnDiffPreviewCleared(filePath);
    }
}
}
