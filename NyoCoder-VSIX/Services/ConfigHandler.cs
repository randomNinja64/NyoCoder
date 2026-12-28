using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace NyoCoder
{
	public class LlmProvider
	{
		public string Name { get; set; }
		internal OAuthChatGPT ChatGPT { get; set; }
		public string Type { get; set; }
		public bool IsChatGPT { get { return string.Equals((Type ?? "").Trim(), "chatgpt", StringComparison.OrdinalIgnoreCase); } }
		public string ServerUrl { get; set; }
		public string Endpoint { get { return IsChatGPT ? OAuthChatGPT.Resource : ServerUrl; } }
		public string ApiKey { get; set; }

		public LlmProvider()
		{
			Name = ServerUrl = ApiKey = "";
			ChatGPT = new OAuthChatGPT();
			Type = "chat-completions";
		}

		public override string ToString() { return Name; }
	}

	public class ConfigHandler
	{
		private static Dictionary<string, string> configMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		private static string configFilePath;

		/// <summary>
		/// True when NyoCoder.ini was missing at init; cleared after the onboarding wizard saves.
		/// </summary>
		public static bool NeedsOnboarding { get; private set; }

		// -------------------------------------------------------------------------
		// Init / Load / Save
		// -------------------------------------------------------------------------

		public static void Initialize()
		{
			if (configFilePath != null)
				return;

			string configFolder = Path.Combine(
				Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
				"NyoCoder");

			if (!Directory.Exists(configFolder))
				Directory.CreateDirectory(configFolder);

			configFilePath = Path.Combine(configFolder, "NyoCoder.ini");
			NeedsOnboarding = !File.Exists(configFilePath);
			LoadFromDisk();
			ModeRegistry.Initialize();
		}

		/// <summary>
		/// Reloads config from disk. Call after an external change to the INI file.
		/// </summary>
		public static void ReloadConfig()
		{
			LoadFromDisk();
			ModeRegistry.Reload();
		}

		private static void LoadFromDisk()
		{
			configMap = LoadIni(configFilePath);
			_providers = ReadProviders();
		}

		/// <summary>Raised after the options are saved, so open UI can follow them.</summary>
		public static event Action Saved;

		public static void SaveConfig()
		{
			SaveIni(configFilePath, configMap);
			Action handler = Saved;
			if (handler != null)
				handler();
		}

		/// <summary>Marks onboarding complete after the setup wizard has written the INI.</summary>
		public static void CompleteOnboarding()
		{
			NeedsOnboarding = false;
		}

		// -------------------------------------------------------------------------
		// Generic accessors (public — used by ExternalToolRegistry and tools)
		// -------------------------------------------------------------------------

		public static string GetConfigValue(string key, string defaultValue = "")
		{
			string value;
			return configMap.TryGetValue(key, out value) ? value : defaultValue;
		}

		public static void SetConfigValue(string key, string value)
		{
			if (string.IsNullOrEmpty(value))
				configMap.Remove(key);
			else
				configMap[key] = value;
		}

		public static int GetConfigInt(string key, int defaultValue)
		{
			string raw = GetConfigValue(key);
			int result;
			return (!string.IsNullOrEmpty(raw) && int.TryParse(raw, out result)) ? result : defaultValue;
		}

		public static List<string> GetConfigList(string key)
		{
			var list = new List<string>();
			string raw = GetConfigValue(key);
			if (string.IsNullOrEmpty(raw))
				return list;
			foreach (string token in raw.Split(','))
			{
				string trimmed = token.Trim();
				if (!string.IsNullOrEmpty(trimmed))
					list.Add(trimmed);
			}
			return list;
		}

		// External tools receive only the requesting mode's connection, never the provider list.
		public static IEnumerable<KeyValuePair<string, string>> GetAllValues(string modeId = null)
		{
			var values = configMap.Where(pair => !IsProviderKey(pair.Key))
				.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
			if (modeId != null)
			{
				var mode = ModeRegistry.Get(modeId);
				var provider = GetProvider(mode.Provider) ?? new LlmProvider();
				values["llmserver"] = provider.Endpoint;
				values["apiKey"] = provider.ApiKey;
				values["model"] = mode.Model ?? "";
				values["reasoningeffort"] = mode.ReasoningEffort ?? "";
			}
			return values;
		}

		// -------------------------------------------------------------------------
		// Typed property getters/setters
		// -------------------------------------------------------------------------

		private static bool IsProviderKey(string key)
		{
			return key.StartsWith("provider.", StringComparison.OrdinalIgnoreCase);
		}

		public static List<LlmProvider> ReadProviders()
		{
			var providers = new List<LlmProvider>();
			foreach (string key in configMap.Keys.Where(IsProviderKey))
			{
				int dot = key.LastIndexOf('.');
				if (dot <= "provider.".Length || !key.EndsWith(".llmserver", StringComparison.OrdinalIgnoreCase))
					continue;
				string prefix = key.Substring(0, dot + 1);
				var provider = new LlmProvider { Name = key.Substring("provider.".Length, dot - "provider.".Length) };
				provider.Type = GetConfigValue(prefix + "type", provider.Type);
				if (provider.IsChatGPT)
					provider.ChatGPT = new OAuthChatGPT(GetConfigValue(prefix + "accountid"));
				else
				{
					provider.ServerUrl = configMap[key];
					provider.ApiKey = GetConfigValue(prefix + "apikey");
				}
				providers.Add(provider);
			}
			return providers;
		}

		public static void SetProviders(IEnumerable<LlmProvider> providers)
		{
			foreach (string key in configMap.Keys.Where(IsProviderKey).ToArray())
				configMap.Remove(key);
			foreach (var provider in providers)
			{
				string prefix = "provider." + provider.Name + ".";
				SetConfigValue(prefix + "type", provider.Type);
				configMap[prefix + "llmserver"] = provider.Endpoint;
				if (provider.IsChatGPT) SetConfigValue(prefix + "accountid", provider.ChatGPT.Id);
				else SetConfigValue(prefix + "apikey", provider.ApiKey);
			}
			_providers = ReadProviders();
		}

		private static List<LlmProvider> _providers = new List<LlmProvider>();

		public static LlmProvider GetProvider(string name)
		{
			if (string.IsNullOrEmpty(name) && _providers.Count == 1)
				return _providers[0];
			return _providers.Find(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
		}

		public static int MaxReadLines
		{
			get { return GetConfigInt("maxReadLines", 500); }
		}

		public static int MaxFileContentLength
		{
			get
			{
				int value = GetConfigInt("maxFileContentLength", 10000);
				return value > 0 ? value : 10000;
			}
		}

		public static int MaxOpenFilesInContext
		{
			get { return GetConfigInt("maxOpenFilesInContext", 20); }
		}

		public static int? ContextWindowSize
		{
			get
			{
				int value = GetConfigInt("contextWindowSize", 0);
				return value > 0 ? (int?)value : null;
			}
		}

		public static bool GetAutoRagEnabled()
		{
			return GetConfigValue("autoRag", "1") == "1";
		}

		public static void SetAutoRagEnabled(bool value)
		{
			SetConfigValue("autoRag", value ? "1" : "0");
		}

		public static int MaxContextImages
		{
			get
			{
				int value = GetConfigInt("maxContextImages", 4);
				return value < 0 ? 4 : value;
			}
			set { SetConfigValue("maxContextImages", value.ToString()); }
		}

		/// <summary>Chats kept per workspace, oldest deleted first; 0 turns history off.</summary>
		public static int GetChatHistoryLimit()
		{
			int value = GetConfigInt("chatHistoryLimit", 50);
			return value < 0 ? 0 : value;
		}

		public static void SetChatHistoryLimit(int value)
		{
			SetConfigValue("chatHistoryLimit", (value < 0 ? 0 : value).ToString());
		}

		public static bool GetChatTitlesByModel()
		{
			return GetConfigValue("chatTitlesByModel", "1") == "1";
		}

		public static void SetChatTitlesByModel(bool value)
		{
			SetConfigValue("chatTitlesByModel", value ? "1" : "0");
		}

		public static bool GetSelfImprovementEnabled()
		{
			return GetConfigValue("selfImprovement", "1") != "0";
		}

		public static void SetSelfImprovementEnabled(bool value)
		{
			SetConfigValue("selfImprovement", value ? "1" : "0");
		}

		public static void SetMaxReadLines(int value)
		{
			if (value <= 0) return;
			SetConfigValue("maxReadLines", value.ToString());
		}

		public static void SetMaxFileContentLength(int value)
		{
			if (value <= 0) return;
			SetConfigValue("maxFileContentLength", value.ToString());
		}

		public static void SetMaxOpenFilesInContext(int value)
		{
			if (value <= 0) return;
			SetConfigValue("maxOpenFilesInContext", value.ToString());
		}

		public static void SetContextWindowSize(int? value)
		{
			int? stored = (value.HasValue && value.Value > 0) ? value : (int?)null;
			SetConfigValue("contextWindowSize", stored.HasValue ? stored.Value.ToString() : null);
		}

	// -------------------------------------------------------------------------
	// Tool approval
	// -------------------------------------------------------------------------

	private static readonly List<string> _defaultToolsRequiringApproval = new List<string>
	{
		"run_shell_command",
		"move_file",
		"delete_file",
		"copy_file",
		"download_file",
		"write_file",
		"search_replace",
		"create_skill",
		"edit_skill",
		"edit_skill_file",
		"remove_skill"
	};

	/// <summary>
	/// Returns true when the named tool should prompt for approval according to config.
	/// </summary>
	public static bool ToolRequiresApproval(string toolName)
	{
		if (string.IsNullOrEmpty(toolName)) return false;
		foreach (string t in GetToolsRequiringApproval())
		{
			if (string.Equals(t, toolName, StringComparison.OrdinalIgnoreCase))
				return true;
		}
		return false;
	}

	/// <summary>
	/// Returns true when the tool should show the generic pre-execution approval prompt.
	/// When the tool is set to automatic, Jev allow skips the prompt and Jev confirm asks
	/// even if the tool is not on the manual approval list. File-edit tools still approve after preview.
	/// </summary>
	public static bool RequiresApprovalBeforeExecute(string toolName)
	{
		if (ToolDefinitions.UsesAfterPreviewApproval(toolName))
			return false;
		if (JevGate.IsActive)
			return !JevGate.Allowed;
		return ToolRequiresApproval(toolName);
	}

	/// <summary>
	/// Returns true when the tool should prompt after building a diff preview.
	/// When the tool is set to automatic, Jev allow applies the edit and Jev confirm still shows the diff.
	/// </summary>
	public static bool RequiresApprovalAfterPreview(string toolName)
	{
		if (!ToolDefinitions.UsesAfterPreviewApproval(toolName))
			return false;
		if (JevGate.IsActive)
			return !JevGate.Allowed;
		return ToolRequiresApproval(toolName);
	}

	/// <summary>
	/// True when this tool is gated by a Jev-compatible endpoint instead of the manual list.
	/// A missing per-tool list with <c>toolapprovalmode=auto</c> still means every tool.
	/// </summary>
	public static bool IsAutoToolApproval(string toolName)
	{
		if (string.IsNullOrEmpty(toolName))
			return false;

		string raw = GetConfigValue("autoApprovalTools");
		if (!string.IsNullOrEmpty(raw))
		{
			if (string.Equals(raw, "null", StringComparison.OrdinalIgnoreCase))
				return false;
			foreach (string t in GetConfigList("autoApprovalTools"))
			{
				if (string.Equals(t, toolName, StringComparison.OrdinalIgnoreCase))
					return true;
			}
			return false;
		}

		return string.Equals(
			GetConfigValue("toolapprovalmode"),
			"auto",
			StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Persists which tools use Jev. Writes "null" when none are automatic so defaults stay manual.
	/// Clears the old global <c>toolapprovalmode</c> key.
	/// </summary>
	public static void SetAutoApprovalTools(List<string> tools)
	{
		string value = (tools != null && tools.Count > 0)
			? string.Join(",", tools.ToArray())
			: "null";
		SetConfigValue("autoApprovalTools", value);
		SetConfigValue("toolapprovalmode", null);
	}

	public static string GetJevBaseUrl()
	{
		return GetConfigValue("jevbaseurl");
	}

	public static void SetJevBaseUrl(string value)
	{
		SetConfigValue("jevbaseurl", TextNormalization.IsNullOrWhiteSpace(value) ? null : value.Trim());
	}

	public static string GetJevApiKey()
	{
		return GetConfigValue("jevapikey");
	}

	public static void SetJevApiKey(string value)
	{
		SetConfigValue("jevapikey", string.IsNullOrEmpty(value) ? null : value);
	}

	public static string GetJevModel()
	{
		return GetConfigValue("jevmodel");
	}

	public static void SetJevModel(string value)
	{
		SetConfigValue("jevmodel", TextNormalization.IsNullOrWhiteSpace(value) ? null : value.Trim());
	}

	/// <summary>
	/// Whether automatic approvals include the endpoint's confidence in chat. Defaults to on.
	/// </summary>
	public static bool GetShowJevConfidence()
	{
		string raw = GetConfigValue("showjevconfidence");
		if (string.IsNullOrEmpty(raw))
			return true;
		return raw == "1";
	}

	public static void SetShowJevConfidence(bool value)
	{
		SetConfigValue("showjevconfidence", value ? "1" : "0");
	}

	/// <summary>
	/// Returns the list of tool names that require user approval.
	/// Falls back to the built-in defaults when the key is absent from config.
	/// Approval timing (before execute vs after preview) is defined for built-in tools in <see cref="ToolDefinitions"/>.
	/// Returns an empty list when the key is explicitly set to "null" (user turned off all approvals).
	/// </summary>
	public static List<string> GetToolsRequiringApproval()
	{
		string raw = GetConfigValue("toolsRequiringApproval");
		if (string.IsNullOrEmpty(raw))
			return new List<string>(_defaultToolsRequiringApproval);
		if (string.Equals(raw, "null", StringComparison.OrdinalIgnoreCase))
			return new List<string>();
		return GetConfigList("toolsRequiringApproval");
	}

	/// <summary>
	/// Persists the approval list to the INI file.
	/// Writes "null" when the list is empty so the key is preserved and defaults are not restored on reload.
	/// </summary>
	public static void SetToolsRequiringApproval(List<string> tools)
	{
		string value = (tools != null && tools.Count > 0)
			? string.Join(",", tools.ToArray())
			: "null";
		SetConfigValue("toolsRequiringApproval", value);
	}

		public static bool IsToolDisabled(string toolName)
		{
			if (string.IsNullOrEmpty(toolName)) return false;
			if (McpTools.IsDisabled(toolName))
				return true;
			foreach (string t in GetConfigList("disabledTools"))
				if (string.Equals(t, toolName, StringComparison.OrdinalIgnoreCase))
					return true;
			return false;
		}

		public static void SetDisabledTools(List<string> tools)
		{
			SetConfigValue("disabledTools",
				tools != null && tools.Count > 0 ? string.Join(",", tools.ToArray()) : null);
			ToolDefinitions.InvalidateToolDefinitionsCache();
		}

		// -------------------------------------------------------------------------
		// Codebase indexing
		// -------------------------------------------------------------------------

		/// <summary>
		/// Returns the configured indexing backend. Defaults to <see cref="IndexingMode.Symbol"/>
		/// (offline, dependency-free) so useful retrieval is available out of the box.
		/// </summary>
		public static IndexingMode GetIndexingMode()
		{
			return ParseIndexingMode(GetConfigValue("indexingMode"));
		}

		/// <summary>
		/// Parses an indexing-mode string. Unknown/empty values fall back to Symbol.
		/// </summary>
		public static IndexingMode ParseIndexingMode(string raw)
		{
			if (!string.IsNullOrEmpty(raw))
			{
				switch (raw.Trim().ToLowerInvariant())
				{
					case "off": return IndexingMode.Off;
					case "semantic": return IndexingMode.Semantic;
					case "symbol": return IndexingMode.Symbol;
				}
			}
			return IndexingMode.Symbol;
		}

		public static void SetIndexingMode(IndexingMode mode)
		{
			SetConfigValue("indexingMode", mode.ToString().ToLowerInvariant());
		}

		public static LlmProvider GetEmbeddingsProvider()
		{
			var provider = GetProvider(GetConfigValue("embeddingsProvider"));
			return provider != null && provider.IsChatGPT ? null : provider;
		}

		public static string GetEmbeddingsModel()
		{
			return GetConfigValue("embeddingsModel");
		}

		public static bool GetIndexOnSolutionOpen()
		{
			return GetConfigValue("indexOnSolutionOpen", "1") == "1";
		}

		public static bool GetIndexOnSave()
		{
			return GetConfigValue("indexOnSave", "1") == "1";
		}

		public static int GetIndexChunkLines()
		{
			int value = GetConfigInt("indexChunkLines", 60);
			return value > 0 ? value : 60;
		}

		public static void SetIndexChunkLines(int value)
		{
			if (value <= 0) value = 60;
			SetConfigValue("indexChunkLines", value.ToString());
		}

		public static int GetIndexChunkOverlap()
		{
			int value = GetConfigInt("indexChunkOverlap", 10);
			return value >= 0 ? value : 10;
		}

		public static int GetIndexMaxChunksTotal()
		{
			int value = GetConfigInt("indexMaxChunksTotal", 20000);
			return value > 0 ? value : 20000;
		}

		public static void SetIndexMaxChunksTotal(int value)
		{
			if (value <= 0) value = 20000;
			SetConfigValue("indexMaxChunksTotal", value.ToString());
		}

		/// <summary>
		/// Max characters per embeddings input. Longer text is truncated before the request.
		/// Keeps llama.cpp / embeddinggemma servers with a limited physical batch size from
		/// returning HTTP 500. Default 2048; raise only if the server batch/ctx can hold it.
		/// </summary>
		public static int GetEmbeddingsMaxChars()
		{
			int value = GetConfigInt("embeddingsMaxChars", 2048);
			return value > 0 ? value : 2048;
		}

		public static void SetEmbeddingsMaxChars(int value)
		{
			if (value <= 0) value = 2048;
			SetConfigValue("embeddingsMaxChars", value.ToString());
		}

		// -------------------------------------------------------------------------
		// Chat appearance
		// -------------------------------------------------------------------------

		public static bool GetMarkdownParsing()
		{
			return GetConfigValue("markdownparsing", "1") == "1";
		}

		public static void SetMarkdownParsing(bool value)
		{
			SetConfigValue("markdownparsing", value ? "1" : "0");
		}

		public static bool GetMermaidDiagrams()
		{
			return GetConfigValue("mermaiddiagrams", "1") == "1";
		}

		public static void SetMermaidDiagrams(bool value)
		{
			SetConfigValue("mermaiddiagrams", value ? "1" : "0");
		}

		public static ChatBlockDisplayMode GetThinkingDisplayMode()
		{
			return ParseChatBlockDisplayMode(GetConfigValue("thinkingdisplay"), ChatBlockDisplayMode.Collapsed);
		}

		public static void SetThinkingDisplayMode(ChatBlockDisplayMode value)
		{
			SetConfigValue("thinkingdisplay", FormatChatBlockDisplayMode(value));
		}

		public static ChatBlockDisplayMode GetToolCallDisplayMode()
		{
			return ParseChatBlockDisplayMode(GetConfigValue("toolcalldisplay"), ChatBlockDisplayMode.Collapsed);
		}

		public static void SetToolCallDisplayMode(ChatBlockDisplayMode value)
		{
			SetConfigValue("toolcalldisplay", FormatChatBlockDisplayMode(value));
		}

		public static ChatBlockDisplayMode GetToolOutputDisplayMode()
		{
			return ParseChatBlockDisplayMode(GetConfigValue("tooloutputdisplay"), ChatBlockDisplayMode.Shown);
		}

		public static void SetToolOutputDisplayMode(ChatBlockDisplayMode value)
		{
			SetConfigValue("tooloutputdisplay", FormatChatBlockDisplayMode(value));
		}

		private static ChatBlockDisplayMode ParseChatBlockDisplayMode(string raw, ChatBlockDisplayMode fallback)
		{
			if (!string.IsNullOrEmpty(raw))
			{
				switch (raw.Trim().ToLowerInvariant())
				{
					case "shown": return ChatBlockDisplayMode.Shown;
					case "collapsed": return ChatBlockDisplayMode.Collapsed;
					case "hidden": return ChatBlockDisplayMode.Hidden;
				}
			}
			return fallback;
		}

		private static string FormatChatBlockDisplayMode(ChatBlockDisplayMode value)
		{
			switch (value)
			{
				case ChatBlockDisplayMode.Shown: return "shown";
				case ChatBlockDisplayMode.Hidden: return "hidden";
				default: return "collapsed";
			}
		}

		// -------------------------------------------------------------------------
		// Build error handling
		// -------------------------------------------------------------------------

		/// <summary>
		/// Returns how build errors are detected after agent file edits.
		/// Unknown/empty values fall back to <see cref="BuildErrorCheckMode.IntelliSense"/>.
		/// </summary>
		public static BuildErrorCheckMode GetBuildErrorCheckMode()
		{
			string raw = GetConfigValue("buildErrorCheckMode");
			if (!string.IsNullOrEmpty(raw))
			{
				switch (raw.Trim().ToLowerInvariant())
				{
					case "off": return BuildErrorCheckMode.Off;
					case "buildsolution": return BuildErrorCheckMode.BuildSolution;
					case "intellisense": return BuildErrorCheckMode.IntelliSense;
				}
			}
			return BuildErrorCheckMode.IntelliSense;
		}

		public static void SetBuildErrorCheckMode(BuildErrorCheckMode mode)
		{
			string value;
			switch (mode)
			{
				case BuildErrorCheckMode.Off:
					value = "off";
					break;
				case BuildErrorCheckMode.BuildSolution:
					value = "buildsolution";
					break;
				default:
					value = "intellisense";
					break;
			}
			SetConfigValue("buildErrorCheckMode", value);
		}

		public static int GetBuildErrorCheckWaitSeconds()
		{
			int value = GetConfigInt("buildErrorCheckWaitSeconds", 5);
			return value > 0 ? value : 5;
		}

		public static void SetBuildErrorCheckWaitSeconds(int value)
		{
			if (value <= 0) value = 5;
			SetConfigValue("buildErrorCheckWaitSeconds", value.ToString());
		}

		public static int GetBuildErrorFixMaxAttempts()
		{
			int value = GetConfigInt("buildErrorFixMaxAttempts", 3);
			return value > 0 ? value : 3;
		}

		public static void SetBuildErrorFixMaxAttempts(int value)
		{
			if (value <= 0) value = 3;
			SetConfigValue("buildErrorFixMaxAttempts", value.ToString());
		}

		public static int GetMaxConsecutiveFailedToolCalls()
		{
			int value = GetConfigInt("maxConsecutiveFailedToolCalls", 10);
			return value < 0 ? 0 : value;
		}

		public static void SetMaxConsecutiveFailedToolCalls(int value)
		{
			if (value < 0) value = 0;
			SetConfigValue("maxConsecutiveFailedToolCalls", value.ToString());
		}

		// -------------------------------------------------------------------------
		// INI read/write
		// -------------------------------------------------------------------------

		private static Dictionary<string, string> LoadIni(string filename)
		{
			var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

			if (!File.Exists(filename))
				return result;

			try
			{
				using (StreamReader reader = new StreamReader(filename, Encoding.UTF8))
				{
					string line;
					while ((line = reader.ReadLine()) != null)
					{
						string trimmed = line.Trim();
						if (trimmed.Length == 0 || trimmed[0] == ';' || trimmed[0] == '#')
							continue;
						if (trimmed[0] == '[' && trimmed[trimmed.Length - 1] == ']')
							continue;

						int eq = trimmed.IndexOf('=');
						if (eq <= 0)
							continue;

						string key = trimmed.Substring(0, eq).Trim();
						if (!string.IsNullOrEmpty(key))
							result[key] = trimmed.Substring(eq + 1).Trim();
					}
				}
			}
			catch { }

			return result;
		}

		private static void AppendSection(List<string> lines, ref bool firstSection, string name,
			Dictionary<string, string> config, HashSet<string> written, params string[] keys)
		{
			var sectionLines = new List<string>();
			foreach (string key in keys)
			{
				string value;
				if (config.TryGetValue(key, out value))
				{
					sectionLines.Add(key + "=" + value);
					written.Add(key);
				}
			}
			if (sectionLines.Count == 0)
				return;

			sectionLines.Sort(StringComparer.OrdinalIgnoreCase);
			if (!firstSection)
				lines.Add(string.Empty);
			firstSection = false;
			lines.Add("[" + name + "]");
			lines.AddRange(sectionLines);
		}

		private static void SaveIni(string filename, Dictionary<string, string> config)
		{
			try
			{
				var lines = new List<string>();
				var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				bool firstSection = true;

				AppendSection(lines, ref firstSection, "Providers", config, written, config.Keys.Where(IsProviderKey).ToArray());
				AppendSection(lines, ref firstSection, "Context", config, written,
					"autoRag", "chatHistoryLimit", "chatTitlesByModel", "contextWindowSize", "maxFileContentLength",
					"maxContextImages", "maxOpenFilesInContext", "maxReadLines");
				AppendSection(lines, ref firstSection, "Appearance", config, written,
					"markdownparsing", "mermaiddiagrams", "thinkingdisplay", "toolcalldisplay", "tooloutputdisplay");
				AppendSection(lines, ref firstSection, "Indexing", config, written,
					"indexingMode", "embeddingsProvider", "embeddingsModel",
					"embeddingsMaxChars",
					"indexOnSolutionOpen", "indexOnSave", "indexChunkLines", "indexChunkOverlap",
					"indexMaxChunksTotal");
				AppendSection(lines, ref firstSection, "Web Search", config, written,
					"maxLinks", "maxSearchResults", "maxWebContentLength", "searxngInstance",
					"firecrawlEndpoint", "firecrawlApiKey", "webUserAgent");
				AppendSection(lines, ref firstSection, "Build Error Handling", config, written,
					"buildErrorCheckMode", "buildErrorCheckWaitSeconds", "buildErrorFixMaxAttempts");

				var toolKeys = new List<string>
				{
					"disabledTools", "maxConsecutiveFailedToolCalls", "selfImprovement", "toolsRequiringApproval",
					"toolapprovalmode", "autoApprovalTools", "jevbaseurl", "jevapikey", "jevmodel", "showjevconfidence"
				};
				written.UnionWith(toolKeys);
				foreach (string key in config.Keys)
				{
					if (!written.Contains(key))
						toolKeys.Add(key);
				}
				AppendSection(lines, ref firstSection, "Tools", config, written, toolKeys.ToArray());

				File.WriteAllLines(filename, lines.ToArray(), new UTF8Encoding(false));
			}
			catch { }
		}
	}
}

