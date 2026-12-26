using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ComponentModel;
using System.Windows.Forms;

namespace NyoCoder
{
    public class McpOptionsPageHost : OptionsPageHostBase
    {
        private readonly ComboBox McpList = Choice(), McpTransport = Choice(), McpAuth = Choice();
        private readonly TextBox McpName = new TextBox(), McpCommand = new TextBox(), McpUrl = new TextBox();
        private readonly TextBox McpArgs = Lines(), McpEnv = Lines(), McpHeaders = Lines();
        private readonly TextBox McpBearer = new TextBox { UseSystemPasswordChar = true };
        private readonly Label McpStatus = new Label { AutoSize = true };
        private readonly Label McpAuthStatus = new Label { AutoSize = true };
        private readonly List<Control> common = new List<Control>(), local = new List<Control>(),
            remote = new List<Control>(), bearer = new List<Control>(), oauth = new List<Control>();
        private readonly Button McpRemove, McpTest, McpAuthenticate, McpSignOut;
        private readonly Control McpServerRow;

        private static ComboBox Choice()
        {
            return new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        }

        private static TextBox Lines()
        {
            return new TextBox { Multiline = true, AcceptsReturn = true, WordWrap = false,
                ScrollBars = ScrollBars.Both, Height = 72 };
        }

        private static Button ActionButton(string text, EventHandler click)
        {
            var button = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(6, 0, 0, 0) };
            button.Click += click;
            return button;
        }

        // Let the editor take the remaining width after the buttons have sized to their labels.
        private static TableLayoutPanel WithButtons(Control editor, params Button[] buttons)
        {
            var row = new TableLayoutPanel { AutoSize = true, RowCount = 1, ColumnCount = buttons.Length + 1,
                Anchor = AnchorStyles.Left | AnchorStyles.Right };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            editor.Margin = Padding.Empty;
            editor.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            row.Controls.Add(editor, 0, 0);
            for (int i = 0; i < buttons.Length; i++)
            {
                row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                row.Controls.Add(buttons[i], i + 1, 0);
            }
            return row;
        }

        private void Field(List<Control> group, string caption, Control editor)
        {
            var label = new Label { Text = caption, AutoSize = true };
            editor.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            AddRow(label, new Padding(0, 0, 0, 4), true);
            AddRow(editor, new Padding(0, 0, 0, 12), false);
            if (group == null) return;
            group.Add(label);
            group.Add(editor);
        }

        public McpOptionsPageHost()
        {
            InitLayout(480);
            layout.SuspendLayout();
            AddRow(MakeSectionTitle("MCP"), new Padding(0, 0, 0, 12), false);
            McpRemove = ActionButton("Remove", RemoveMcp);
            McpTest = ActionButton("Test/Refresh Tools", TestMcp);
            McpServerRow = WithButtons(McpList, ActionButton("Add", AddMcp), McpRemove, McpTest);
            Field(null, "Server:", McpServerRow);
            AddRow(McpStatus, new Padding(0, 0, 0, 12), true);
            McpTransport.Items.AddRange(new[] { "Streamable HTTP", "stdio" });
            McpAuth.Items.AddRange(new[] { "None", "Bearer token", "OAuth" });
            Field(common, "Server name:", McpName);
            Field(common, "Transport:", McpTransport);
            Field(local, "Executable:", WithButtons(McpCommand, ActionButton("Browse...", BrowseMcpCommand)));
            Field(local, "Arguments (one per line):", McpArgs);
            Field(local, "Environment (NAME=value per line):", McpEnv);
            Field(remote, "Server URL:", McpUrl);
            Field(remote, "Headers (Name: value per line):", McpHeaders);
            Field(remote, "Authentication:", McpAuth);
            Field(bearer, "Bearer token:", McpBearer);
            McpAuthenticate = ActionButton("Authenticate", AuthenticateMcp);
            McpSignOut = ActionButton("Sign out", SignOutMcp);
            McpAuthenticate.Margin = new Padding(0, 0, 8, 0);
            McpSignOut.Margin = Padding.Empty;
            var buttons = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right };
            buttons.Controls.AddRange(new Control[] { McpAuthenticate, McpSignOut });
            AddRow(buttons, new Padding(0, 0, 0, 8), false);
            AddRow(McpAuthStatus, new Padding(0, 0, 0, 12), true);
            oauth.Add(buttons);
            oauth.Add(McpAuthStatus);
            McpList.SelectedIndexChanged += SelectMcp;
            McpTransport.SelectedIndexChanged += McpVisibility;
            McpAuth.SelectedIndexChanged += McpVisibility;
            foreach (var box in new[] { McpName, McpUrl, McpHeaders })
                box.TextChanged += (sender, args) => UpdateAuthStatus();
            layout.ResumeLayout(true);
            UpdateWrappingWidths();
        }

        // Only the options pages see tools discovered for servers that haven't been saved yet.
        private static Dictionary<string, McpTools.Tool> preview;
        internal static Dictionary<string, McpTools.Tool> AvailableTools
        {
            get { return preview ?? McpTools.Tools; }
        }

        internal static string DisplayName(string id)
        {
            McpTools.Tool tool;
            return AvailableTools.TryGetValue(id, out tool)
                ? "(" + tool.Server.Name + ") " + tool.RemoteName : id;
        }

        internal static event Action ToolsChanged;

        private void PreviewTools()
        {
            preview = McpTools.Load(servers);
            if (ToolsChanged != null) ToolsChanged();
        }

        internal void EndPreview()
        {
            preview = null;
            if (signIn != null) signIn.Request();
            previewActive = false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && previewActive) EndPreview();
            base.Dispose(disposing);
        }

        private bool previewActive;
        private List<McpServer> servers;
        private int selectedServer = -1;
        private bool selecting, busy, refreshed;
        private StopSignal signIn;
        private McpSettings mcpConfig;

        public override void LoadFromConfig()
        {
            if (busy) return;
            previewActive = true;
            McpServerRow.Enabled = true;
            refreshed = false;
            try
            {
                mcpConfig = new McpSettings(McpTools.Root);
                servers = mcpConfig.Servers;
            }
            catch
            {
                mcpConfig = null;
                servers = new List<McpServer>();
                ShowServers(-1);
                McpStatus.Text = "Check mcp.json and reopen Options.";
                McpStatus.Visible = true;
                McpServerRow.Enabled = false;
                return;
            }
            ShowServers(servers.Count == 0 ? -1 : 0);
        }

        public override void SaveToConfig()
        {
            if (mcpConfig == null) throw new InvalidOperationException(McpStatus.Text);
            if (busy) throw new InvalidOperationException("Wait for MCP to finish.");
            StoreServer();
            if (mcpConfig.Save() || refreshed) McpTools.Reload();
            preview = null;
            refreshed = false;
        }

        // Keep existing JSON values that cannot be represented as one line unless the user edits them.
        private static string[] ReadArguments(TextBox editor, string[] original)
        {
            if (editor.Text == string.Join(Environment.NewLine, original)) return original;
            return editor.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static string FormatPairs(Dictionary<string,string> values, char separator)
        {
            string delimiter = separator == ':' ? ": " : "=";
            return string.Join(Environment.NewLine, values.Select(pair => pair.Key + delimiter + pair.Value).ToArray());
        }

        private static Dictionary<string,string> ReadPairs(TextBox editor, Dictionary<string,string> original, char separator, string label)
        {
            if (editor.Text == FormatPairs(original, separator)) return original;
            var values = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            int number = 0;
            foreach (string line in editor.Text.Split('\n'))
            {
                number++;
                if (McpTools.Blank(line)) continue;
                int split = line.IndexOf(separator);
                string key = split < 0 ? "" : line.Substring(0, split).Trim();
                if (key.Length == 0 || values.ContainsKey(key))
                    throw new FormatException(label + " line " + number + " needs a unique name followed by '" + separator + "'.");
                string value = line.Substring(split + 1).TrimEnd('\r');
                values.Add(key, separator == ':' ? value.TrimStart() : value);
            }
            return values;
        }

        private McpServer ReadServer()
        {
            var original = servers[selectedServer];
            var s = new McpServer { Extra = original.Extra, Name = McpName.Text.Trim(), Transport = McpTransport.SelectedIndex == 1 ? "stdio" : "http" };
            if (s.Transport == "stdio")
            {
                s.Command = McpCommand.Text.Trim();
                s.Arguments = ReadArguments(McpArgs, original.Arguments);
                s.Environment = ReadPairs(McpEnv, original.Environment, '=', "Environment");
            }
            else
            {
                s.Url = McpUrl.Text.Trim();
                s.Headers = ReadPairs(McpHeaders, original.Headers, ':', "Headers");
                s.OAuth = (string)McpAuth.SelectedItem == "OAuth";
                if ((string)McpAuth.SelectedItem == "Bearer token") s.Bearer = McpBearer.Text;
                // Keep manual settings tied to the provider they were configured for.
                if (s.OAuth && s.Url == original.Url)
                {
                    s.ClientId = original.ClientId;
                    s.ClientSecret = original.ClientSecret;
                    s.Scope = original.Scope;
                    s.CallbackPort = original.CallbackPort;
                }
            }
            s.Validate(McpTools.Root);
            if (servers.Where((v, i) => i != selectedServer).Any(v => string.Equals(v.Name, s.Name, StringComparison.OrdinalIgnoreCase)))
                throw new FormatException("Choose a unique MCP server name.");
            return s;
        }

        private static string ServerLabel(McpServer server) { return server.Name + " (" + server.Transport + ")"; }

        private void StoreServer()
        {
            if (selectedServer < 0) return;
            var s = ReadServer();
            servers[selectedServer] = s;
            int index = McpList.SelectedIndex;
            selecting = true;
            McpList.Items[selectedServer] = ServerLabel(s);
            McpList.SelectedIndex = index;
            selecting = false;
        }

        private void ShowServers(int index)
        {
            selecting = true;
            McpList.Items.Clear();
            foreach (var server in servers) McpList.Items.Add(ServerLabel(server));
            bool empty = servers.Count == 0;
            if (empty) McpList.Items.Add("(none)");
            McpList.SelectedIndex = empty ? 0 : index;
            McpList.Enabled = !empty;
            McpRemove.Enabled = !empty;
            selecting = false;
            ShowServer(index);
        }

        private void ShowServer(int index)
        {
            selectedServer = index;
            McpStatus.Visible = McpTest.Visible = index >= 0;
            if (index < 0) { McpVisibility(null, null); return; }
            selecting = true;
            var s = servers[index];
            McpName.Text = s.Name;
            McpCommand.Text = s.Command;
            McpArgs.Text = string.Join(Environment.NewLine, s.Arguments);
            McpEnv.Text = FormatPairs(s.Environment, '=');
            McpUrl.Text = s.Url;
            McpHeaders.Text = FormatPairs(s.Headers, ':');
            McpAuth.SelectedItem = s.OAuth ? "OAuth" : string.IsNullOrEmpty(s.Bearer) ? "None" : "Bearer token";
            McpBearer.Text = s.Bearer ?? "";
            McpTransport.SelectedIndex = s.Transport == "stdio" ? 1 : 0;
            selecting = false;
            McpVisibility(null, null);
        }

        private void UpdateAuthStatus()
        {
            bool saved = false;
            if (selecting || selectedServer < 0 || McpTransport.SelectedIndex != 0 || (string)McpAuth.SelectedItem != "OAuth") return;
            try { saved = new McpOAuth(ReadServer()).HasCredentials(); }
            catch (FormatException) { } // The user may still be entering the URL or headers.
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException || ex is Newtonsoft.Json.JsonException)) throw;
                McpSignOut.Enabled = false;
                McpAuthStatus.Text = "Cannot read mcp-oauth-tokens.json";
                return;
            }
            McpSignOut.Enabled = saved;
            McpAuthStatus.Text = saved ? "Credentials saved" : "Not authenticated";
        }

        private void McpVisibility(object sender, EventArgs e)
        {
            if (selecting) return;
            bool active = selectedServer >= 0;
            bool http = active && McpTransport.SelectedIndex == 0;
            layout.SuspendLayout();
            foreach (var control in common) control.Visible = active;
            foreach (var control in local) control.Visible = active && !http;
            foreach (var control in remote) control.Visible = http;
            foreach (var control in oauth) control.Visible = http && (string)McpAuth.SelectedItem == "OAuth";
            foreach (var control in bearer) control.Visible = http && (string)McpAuth.SelectedItem == "Bearer token";
            layout.ResumeLayout(true);
            McpStatus.Text = "Status: Idle";
            UpdateAuthStatus();
        }

        private void SelectMcp(object sender, EventArgs e)
        {
            if (selecting) return;
            int index = McpList.SelectedIndex;
            try { StoreServer(); ShowServer(index); }
            catch (Exception ex)
            {
                selecting = true;
                McpList.SelectedIndex = selectedServer;
                selecting = false;
                McpStatus.Text = ex.Message;
            }
        }

        private void BrowseMcpCommand(object sender, EventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "Select MCP server executable",
                Filter = "Executables (*.exe)|*.exe|All files (*.*)|*.*"
            };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                McpCommand.Text = dialog.FileName;
        }

        private void AddMcp(object sender, EventArgs e)
        {
            if (servers == null) return;
            try
            {
                StoreServer();
                servers.Add(new McpServer { Name = "Server" + (servers.Count + 1), Transport = "http" });
                ShowServers(servers.Count - 1);
            }
            catch (Exception ex) { McpStatus.Text = ex.Message; }
        }

        private void RemoveMcp(object sender, EventArgs e)
        {
            if (selectedServer < 0) return;
            servers.RemoveAt(selectedServer);
            PreviewTools();
            ShowServers(servers.Count - 1);
        }

        private void AuthenticateMcp(object sender, EventArgs e)
        {
            if (signIn != null)
            {
                signIn.Request();
                return;
            }
            RunMcp(s => {
                new McpOAuth(s, signIn).Authenticate(url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }));
                BeginInvoke(new Action(() => McpStatus.Text = "Authenticated. Discovering tools..."));
                return "Authenticated. " + DiscoverTools(s, signIn);
            }, true);
        }

        private void SignOutMcp(object sender, EventArgs e)
        {
            RunMcp(s => { new McpOAuth(s).SignOut(); return "Signed out on this computer."; });
        }

        private void TestMcp(object sender, EventArgs e)
        {
            RunMcp(s => DiscoverTools(s));
        }

        private static string DiscoverTools(McpServer server, StopSignal cancel = null)
        {
            var timeout = new StopSignal();
            using (var client = new McpClient(server))
            using (timeout.Register(client.Dispose))
            using (new System.Threading.Timer(_ => timeout.Request(), null, 30000, -1))
            using (cancel == null ? null : cancel.Register(client.Dispose))
            {
                int count;
                try { count = client.Discover().Count; }
                catch
                {
                    if (timeout.Requested) throw new TimeoutException("MCP discovery timed out.");
                    throw;
                }
                return count == 1 ? "1 tool discovered." : count + " tools discovered.";
            }
        }

        private void SetSigningIn(bool active)
        {
            McpAuthenticate.Text = active ? "Cancel" : "Authenticate";
            McpServerRow.Enabled = McpName.Enabled = McpTransport.Enabled = !active;
            McpUrl.Enabled = McpHeaders.Enabled = McpAuth.Enabled = !active;
            if (active)
            {
                McpSignOut.Enabled = false;
                McpAuthStatus.Text = "";
            }
        }

        private void RunMcp(Func<McpServer,string> action, bool authenticating = false)
        {
            try { StoreServer(); }
            catch (Exception ex) { McpStatus.Text = ex.Message; return; }
            var server = servers[selectedServer];
            busy = true;
            if (authenticating)
            {
                signIn = new StopSignal();
                SetSigningIn(true);
                McpStatus.Text = "Signing in...";
            }
            else
            {
                layout.Enabled = false;
                McpStatus.Text = "Connecting...";
            }
            var worker = new BackgroundWorker();
            worker.DoWork += (sender, e) => e.Result = action(server);
            worker.RunWorkerCompleted += (sender, task) => FinishMcp(task, authenticating);
            worker.RunWorkerAsync();
        }

        private void FinishMcp(RunWorkerCompletedEventArgs task, bool authenticating)
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => FinishMcp(task, authenticating)));
                return;
            }

            busy = false;
            layout.Enabled = true;
            var error = task.Error;
            bool canceled = task.Cancelled || error is OperationCanceledException ||
                (signIn != null && signIn.Requested);
            if (authenticating)
            {
                signIn = null;
                SetSigningIn(false);
            }
            McpStatus.Text = canceled ? "Canceled." : error != null ? error.Message : (string)task.Result;
            UpdateAuthStatus();
            if (error == null && !canceled && previewActive)
            {
                refreshed = true;
                PreviewTools();
            }
        }
    }
}
