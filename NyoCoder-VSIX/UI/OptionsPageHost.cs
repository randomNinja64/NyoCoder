using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;

namespace NyoCoder
{
    public class OptionsPageHost : OptionsPageHostBase
    {
        private readonly ComboBox _list = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _type = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox _name = new TextBox(), _url = new TextBox(), _model = new TextBox();
        private readonly TextBox _key = new TextBox { UseSystemPasswordChar = true };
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
            _type.SelectionChangeCommitted += delegate
            {
                if (Selected != null && _type.SelectedItem is KeyValuePair<string, string> item)
                    Selected.Type = item.Key;
            };
            Field(null, "Type:", _type);
            Field(null, setup ? "URL:" : "LLM Server URL (http(s)://url/v1):", _url);
            Field(null, "API Key:", _key);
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
            string type = (provider?.Type ?? "").Trim();
            if (type.Length == 0) type = "chat-completions";
            _type.SelectedItem = null;
            foreach (KeyValuePair<string, string> item in _type.Items)
                if (string.Equals(item.Key, type, StringComparison.OrdinalIgnoreCase))
                    _type.SelectedItem = item;
            _url.Text = provider != null ? provider.ServerUrl : "";
            _key.Text = provider != null ? provider.ApiKey : "";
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
            if (disposing) EndPreview();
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
            if (Selected.ServerUrl.Length == 0)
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
                ShowInTaskbar = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(10) })
            {
                var name = new TextBox { Width = DpiScale.Px(260) };
                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
                var panel = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown };
                panel.Controls.Add(new Label { Text = "Provider name:", AutoSize = true });
                panel.Controls.Add(name);
                var buttons = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Right };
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
