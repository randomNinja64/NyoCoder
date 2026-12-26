using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;

namespace NyoCoder
{
    internal static class McpTools
    {
        internal static readonly string Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NyoCoder");

        internal static bool Blank(string value) { return value == null || value.Trim().Length == 0; }

        internal sealed class Tool
        {
            internal McpServer Server;
            internal string Name, RemoteName, Description;
            internal JObject Schema;
        }

        private static readonly object gate = new object();
        private static Dictionary<string, Tool> tools;
        private static readonly Dictionary<ChatContext, Dictionary<McpServer, McpClient>> sessions =
            new Dictionary<ChatContext, Dictionary<McpServer, McpClient>>();

        // Publish a new snapshot on save. Never start a server to populate an options page.
        internal static Dictionary<string, Tool> Tools
        {
            get
            {
                lock (gate)
                {
                    if (tools == null) tools = Load();
                    return tools;
                }
            }
        }

        static McpTools()
        {
            AppDomain.CurrentDomain.ProcessExit += delegate { Reload(); };
            AppDomain.CurrentDomain.DomainUnload += delegate { Reload(); };
        }

        internal static bool IsDisabled(string toolName)
        {
            return Tools.ContainsKey(toolName) &&
                !ConfigHandler.GetConfigList("enabledMcpTools").Exists(name =>
                    string.Equals(name, toolName, StringComparison.OrdinalIgnoreCase));
        }

        internal static Dictionary<string, Tool> Load(IEnumerable<McpServer> servers = null)
        {
            var result = new Dictionary<string, Tool>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var server in servers ?? new McpConfig(Root).Servers)
                {
                    try
                    {
                        foreach (JObject tool in server.Cached())
                        {
                            string remote = (string)tool["name"];
                            string id = server.ToolId(remote);
                            if (result.ContainsKey(id) || ExternalToolRegistry.HasTool(id) ||
                                Blank(remote) || !(tool["inputSchema"] is JObject)) continue;
                            result.Add(id, new Tool {
                                Name = id, RemoteName = remote, Server = server,
                                Description = (string)tool["description"] ?? remote,
                                Schema = (JObject)tool["inputSchema"]
                            });
                        }
                    }
                    catch (Exception ex) { System.Diagnostics.Trace.WriteLine("MCP " + server.Name + ": " + ex.Message); }
                }
            }
            catch (Exception) { System.Diagnostics.Trace.WriteLine("Check mcp.json."); }
            return result;
        }

        internal static void Close(ChatContext chat)
        {
            lock (gate)
            {
                Dictionary<McpServer, McpClient> clients;
                if (!sessions.TryGetValue(chat, out clients)) return;
                sessions.Remove(chat);
                foreach (var client in clients.Values) client.Dispose();
            }
        }

        internal static void Reload()
        {
            lock (gate)
            {
                foreach (var chat in new List<ChatContext>(sessions.Keys)) Close(chat);
                tools = null;
            }
            ToolDefinitions.InvalidateToolDefinitionsCache();
        }

        // ChatContext permits one foreground run at a time. MCP calls never run as background jobs.
        internal static void Execute(string name, string arguments, out string content, out int exitCode,
            out string image, out string mime)
        {
            Tool def;
            McpClient client;
            bool connect;
            Dictionary<McpServer, McpClient> connections;
            var chat = ChatContext.Current;
            lock (gate)
            {
                if (chat == null || chat.Stop.Requested || !Tools.TryGetValue(name, out def) ||
                    ConfigHandler.IsToolDisabled(name)) throw new InvalidOperationException("MCP tool unavailable.");
                if (!sessions.TryGetValue(chat, out connections))
                    sessions.Add(chat, connections = new Dictionary<McpServer, McpClient>());
                connect = !connections.TryGetValue(def.Server, out client);
                if (connect) connections[def.Server] = client = new McpClient(def.Server);
            }
            JObject reply;
            try
            {
                using (StopSignal.OnStop(client.Dispose))
                {
                    if (connect) client.Discover();
                    reply = client.Call(def.RemoteName, arguments);
                }
            }
            catch
            {
                lock (gate) connections.Remove(def.Server);
                client.Dispose();
                if (chat.Stop.Requested) throw new OperationCanceledException("MCP call stopped.");
                throw;
            }
            var text = new StringBuilder();
            image = mime = null;
            foreach (JObject block in reply["content"] as JArray ?? new JArray())
            {
                if ((string)block["type"] == "text") text.AppendLine((string)block["text"]);
                else if ((string)block["type"] == "image" && image == null)
                {
                    image = (string)block["data"];
                    mime = (string)block["mimeType"];
                }
            }
            if (reply["structuredContent"] != null)
            {
                string json = reply["structuredContent"].ToString(Newtonsoft.Json.Formatting.None);
                if (text.ToString().Trim() != json) text.AppendLine(json);
            }
            content = text.ToString();
            exitCode = (bool?)reply["isError"] == true ? 1 : 0;
        }
    }
}
