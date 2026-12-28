using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.ComponentModel;
using System.Windows.Forms;

namespace NyoCoder
{
    public class OptionsPageHost : OptionsPageHostBase
    {
        private readonly ComboBox _list = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _type = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox _name = new TextBox(), _url = new TextBox(), _model = new TextBox();
        private readonly TextBox _key = new TextBox { UseSystemPasswordChar = true };
        private readonly List<Control> _endpoint = new List<Control>(), _account = new List<Control>();
        private readonly Button _sign;
        private readonly Label _status = new Label { AutoSize = true };
        private readonly LinkLabel _usage = new LinkLabel { Text = "Manage usage", AutoSize = true };
        private StopSignal _pending;
        private bool _signedIn;
        private readonly Button _delete;
        private readonly bool _setup;
        private List<LlmProvider> _providers;
        private static List<LlmProvider> _preview;

        internal static List<LlmProvider> AvailableProviders
        {
            get { return _preview ?? ConfigHandler.ReadProviders(); }
        }

        public OptionsPageHost() : this(false) { }

        internal OptionsPageHost(bool setup)
        {
            _setup = setup;
            SuspendLayout();
            InitLayout();
            _delete = ActionButton("Delete", DeleteProvider);
            if (setup)
                Field(null, "Provider name:", _name);
            else
            {
                AddRow(MakeSectionTitle("Providers"), new Padding(0, 0, 0, 12), false);
                Field(null, "Provider:", WithButtons(_list, ActionButton("Add", AddProvider), _delete));
            }

            _type.DisplayMember = "Value";
            _type.Items.Add(new KeyValuePair<string, string>("chat-completions", "OpenAI-compatible Chat Completions"));
            _type.Items.Add(new KeyValuePair<string, string>("responses", "OpenAI-compatible Responses"));
            _type.Items.Add(new KeyValuePair<string, string>("chatgpt", "ChatGPT Account (Plus/Pro)"));
            _type.SelectionChangeCommitted += delegate
            {
                if (Selected != null && _type.SelectedIndex >= 0)
                {
                    Selected.Type = ((KeyValuePair<string, string>)_type.SelectedItem).Key;
                    RefreshAccount();
                }
            };
            Field(null, "Type:", _type);
            Field(_endpoint, setup ? "URL:" : "LLM Server URL (http(s)://url/v1):", _url);
            Field(_endpoint, "API Key:", _key);
            _sign = ActionButton("Sign In", ChangeAccount);
            _sign.Anchor = AnchorStyles.Left;
            AddRow(_sign, new Padding(0, 0, 0, 12), false);
            _account.Add(_sign);
            Field(_account, "Status:", _status);
            _usage.LinkClicked += delegate { OpenBrowser("https://chatgpt.com/settings/usage"); };
            AddRow(_usage, new Padding(0, 0, 0, 12), false);
            if (setup)
                Field(null, "Model:", ModelRow(_model, () => Selected));

            _list.SelectedIndexChanged += delegate { ShowProvider(); };
            _url.TextChanged += delegate { if (Selected != null) Selected.ServerUrl = _url.Text.Trim(); };
            _key.TextChanged += delegate { if (Selected != null) Selected.ApiKey = _key.Text; };
            ResumeLayout(true);
            UpdateWrappingWidths();
        }

        private LlmProvider Selected { get { return _list.SelectedItem as LlmProvider; } }

        private void ShowProvider()
        {
            var provider = Selected;
            _delete.Enabled = _type.Enabled = _url.Enabled = _key.Enabled = provider != null;
            string type = provider == null ? "" : (provider.Type ?? "").Trim();
            if (type.Length == 0) type = "chat-completions";
            _type.SelectedItem = null;
            foreach (KeyValuePair<string, string> item in _type.Items)
                if (string.Equals(item.Key, type, StringComparison.OrdinalIgnoreCase))
                    _type.SelectedItem = item;
            _url.Text = provider != null ? provider.ServerUrl : "";
            _key.Text = provider != null ? provider.ApiKey : "";
            RefreshAccount();
        }

        private void RefreshAccount()
        {
            bool chat = Selected != null && Selected.IsChatGPT;
            foreach (var control in _endpoint) control.Visible = !chat;
            foreach (var control in _account) control.Visible = chat;
            _usage.Visible = false;
            if (!chat) return;
            string account = null;
            try
            {
                account = Selected.ChatGPT.Account();
                _status.Text = _pending != null ? "Please wait..." : account ?? "Signed out";
            }
            catch (Exception ex) { _status.Text = ex.Message; }
            _sign.Enabled = _pending == null;
            _signedIn = account != null;
            _sign.Text = _signedIn ? "Sign Out" : "Sign In";
            _usage.Visible = _signedIn;
        }

        private static void OpenBrowser(string url)
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }

        private void ChangeAccount(object sender, EventArgs e)
        {
            var account = Selected.ChatGPT;
            bool signOut = _signedIn;
            var cancel = _pending = new StopSignal();
            RefreshAccount();
            var worker = new BackgroundWorker();
            worker.DoWork += delegate
            {
                if (signOut) account.SignOut();
                else account.SignIn(OpenBrowser, cancel);
            };
            worker.RunWorkerCompleted += (s, args) =>
            {
                worker.Dispose();
                _pending = null;
                if (IsDisposed) return;
                RefreshAccount();
                if (args.Error != null) MessageBox.Show(this, args.Error.Message, "ChatGPT", MessageBoxButtons.OK, MessageBoxIcon.Error);
            };
            worker.RunWorkerAsync();
        }

        public override void LoadFromConfig()
        {
            _providers = _setup ? new List<LlmProvider> { new LlmProvider() } : ConfigHandler.ReadProviders();
            _list.Items.Clear();
            _list.Items.AddRange(_providers.ToArray());
            _list.SelectedIndex = _providers.Count > 0 ? 0 : -1;
            if (Selected == null) ShowProvider();
            if (!_setup) _preview = _providers;
        }

        internal void EndPreview()
        {
            if (_preview == _providers) _preview = null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_pending != null) _pending.Request();
                EndPreview();
            }
            base.Dispose(disposing);
        }

        public override void SaveToConfig()
        {
            ConfigHandler.SetProviders(_providers);
            if (!_setup) return;

            Dictionary<string, ModeDefinition> overrides;
            List<ModeDefinition> custom;
            ModeRegistry.GetEditableSnapshot(out overrides, out custom);
            foreach (string id in ModeIds.BuiltInOrder)
            {
                var mode = ModeRegistry.Get(id);
                mode.Provider = Selected.Name;
                mode.Model = _model.Text.Trim();
                overrides[id] = mode;
            }
            ModeRegistry.Save(overrides, custom);
        }

        private bool ValidName(string name)
        {
            string error = null;
            if (name.Length == 0) error = "Enter a provider name.";
            else if (name.Contains("=")) error = "Provider names cannot contain '='.";
            else if (!_setup && _providers.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                error = "That provider already exists.";
            if (error == null) return true;
            MessageBox.Show(this, error, "Provider", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        internal bool FinishProviderSetup()
        {
            string name = _name.Text.Trim();
            if (!ValidName(name)) return false;
            if (Selected.Endpoint.Length == 0)
            {
                MessageBox.Show(this, "Enter a server URL.", "Provider", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            Selected.Name = name;
            _preview = _providers;
            return true;
        }

        private void AddProvider(object sender, EventArgs e)
        {
            using (var dialog = new Form { Text = "Add Provider", FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false,
                ShowInTaskbar = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink })
            {
                int gap = DpiScale.Px(8);
                var panel = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = Padding.Empty,
                    Padding = new Padding(DpiScale.Px(12)) };
                var name = new TextBox { Width = DpiScale.Px(260), Margin = Padding.Empty };
                panel.Controls.Add(new Label { Text = "Provider name:", AutoSize = true, Margin = new Padding(0, 0, 0, gap / 2) });
                panel.Controls.Add(name);

                var buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    Anchor = AnchorStyles.Right, WrapContents = false, Margin = new Padding(0, gap, 0, 0) };
                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Margin = Padding.Empty,
                    Width = DpiScale.Px(75), Height = DpiScale.Px(23) };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel,
                    Size = ok.Size, Margin = new Padding(gap, 0, 0, 0) };
                buttons.Controls.AddRange(new Control[] { ok, cancel });
                panel.Controls.Add(buttons);
                dialog.Controls.Add(panel);
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;
                do
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                } while (!ValidName(name.Text.Trim()));

                var provider = new LlmProvider { Name = name.Text.Trim() };
                _providers.Add(provider);
                _list.Items.Add(provider);
                _list.SelectedItem = provider;
                _url.Focus();
            }
        }

        private void DeleteProvider(object sender, EventArgs e)
        {
            var provider = Selected;
            if (provider == null) return;
            var affected = ModesOptionsPageHost.ModesForProviderWarning()
                .Where(m => string.Equals(m.Provider, provider.Name, StringComparison.OrdinalIgnoreCase)
                    || (string.IsNullOrEmpty(m.Provider) && _providers.Count == 1))
                .Select(m => m.DisplayName).ToArray();
            string warning = "Delete provider '" + provider.Name + "'?";
            if (affected.Length > 0)
                warning += "\n\nThis provider is currently used in the following modes:\n" + string.Join(", ", affected);
            if (MessageBox.Show(this, warning, "Delete Provider", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            _providers.Remove(provider);
            _list.Items.Remove(provider);
            if (_providers.Count > 0) _list.SelectedIndex = 0;
            else ShowProvider();
        }
    }
}
