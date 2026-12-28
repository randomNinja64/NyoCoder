using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace NyoCoder
{
    public partial class ModesOptionsPageHost : OptionsPageHostBase
    {
        private sealed class PromptTextBox : TextBox
        {
            private const int WM_GETDLGCODE = 0x0087;
            private const int WM_KEYDOWN = 0x0100;
            private const int WM_CHAR = 0x0102;
            private const int DLGC_WANTALLKEYS = 0x0004;

            private bool _swallowReturnChar;

            // The VS Options dialog runs an IsDialogMessage-style loop: it treats Enter as OK
            // unless the control claims the key, and it dispatches the keystroke without
            // translating it into the WM_CHAR an edit control needs to insert the newline.
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_KEYDOWN && m.WParam.ToInt64() == (int)Keys.Enter)
                {
                    int caret = SelectionStart;
                    SelectedText = Environment.NewLine;
                    SelectionStart = caret + Environment.NewLine.Length;
                    ScrollToCaret();
                    _swallowReturnChar = true;
                    return;
                }

                if (m.Msg == WM_CHAR && m.WParam.ToInt64() == '\r' && _swallowReturnChar)
                {
                    _swallowReturnChar = false;
                    return;
                }

                base.WndProc(ref m);

                if (m.Msg == WM_GETDLGCODE && m.WParam.ToInt64() == (int)Keys.Enter)
                    m.Result = new IntPtr(m.Result.ToInt64() | DLGC_WANTALLKEYS);
            }
        }

        private sealed class ModeListItem
        {
            public readonly string Id;
            public readonly string DisplayName;

            public ModeListItem(string id, string displayName)
            {
                Id = id;
                DisplayName = displayName;
            }

            public override string ToString()
            {
                return DisplayName;
            }
        }

        private ListBox _modeList;
        private TextBox _displayNameBox;
        private readonly ComboBox _provider = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox _model = new TextBox();
        private readonly ComboBox _effort = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private TextBox _promptBox;
        private RadioButton _allToolsRadio;
        private RadioButton _allowListRadio;
        private CheckedListBox _toolList;
        private NumericUpDown _maxBackgroundJobsBox;
        private TableLayoutPanel _editorLayout;
        private Button _addButton;
        private Button _deleteButton;
        private Button _resetButton;

        private Dictionary<string, ModeDefinition> _builtInOverrides =
            new Dictionary<string, ModeDefinition>(StringComparer.OrdinalIgnoreCase);

        private List<ModeDefinition> _customModes = new List<ModeDefinition>();
        private List<string> _allToolNames = new List<string>();
        private string _selectedModeId;
        private bool _loadingEditor;

        public ModesOptionsPageHost()
        {
            InitializeComponent();
        }

        private void InitializeComponent()
        {
            this.SuspendLayout();
            InitLayout(310);
            layout.Padding = new Padding(8);
            BuildContent();
            this.ResumeLayout(false);
            this.PerformLayout();
            UpdateWrappingWidths();
        }

        private static readonly int ToolListHeight = DpiScale.Px(60);

        private void BuildContent()
        {
            AddRow(MakeSectionTitle("Modes"), new Padding(0, 0, 0, 12), false);

            TableLayoutPanel mainPanel = new TableLayoutPanel();
            mainPanel.ColumnCount = 2;
            mainPanel.RowCount = 1;
            mainPanel.AutoSize = true;
            mainPanel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            mainPanel.Dock = DockStyle.Top;
            mainPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88F));
            mainPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            mainPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

            _modeList = new ListBox();
            _modeList.Dock = DockStyle.Fill;
            _modeList.HorizontalScrollbar = true;
            _modeList.IntegralHeight = false;
            _modeList.SelectedIndexChanged += ModeList_SelectedIndexChanged;
            mainPanel.Controls.Add(_modeList, 0, 0);

            _editorLayout = new TableLayoutPanel();
            _editorLayout.AutoSize = true;
            _editorLayout.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _editorLayout.ColumnCount = 1;
            _editorLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            _editorLayout.Dock = DockStyle.Fill;
            _editorLayout.RowCount = 8;
            _editorLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _editorLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _editorLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _editorLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _editorLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, DpiScale.Px(84)));
            _editorLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _editorLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));
            _editorLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            Label displayLabel = new Label { AutoSize = true, Text = "Display name:", Margin = new Padding(0, 0, 0, 4) };
            _editorLayout.Controls.Add(displayLabel, 0, 0);

            _displayNameBox = new TextBox
            {
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Margin = new Padding(0, 0, 0, 4)
            };
            _editorLayout.Controls.Add(_displayNameBox, 0, 1);

            var connection = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, RowCount = 3,
                Dock = DockStyle.Top, Margin = Padding.Empty };
            connection.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            connection.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            connection.Controls.Add(new Label { Text = "Provider:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
            _provider.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            connection.Controls.Add(_provider, 1, 0);
            connection.Controls.Add(new Label { Text = "Model:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
            connection.Controls.Add(ModelRow(_model, () => _provider.SelectedItem as LlmProvider), 1, 1);
            connection.Controls.Add(new Label { Text = "Reasoning Effort:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 2);
            _effort.Items.AddRange(new[] { "", "none", "minimal", "low", "medium", "high", "xhigh" });
            _effort.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            connection.Controls.Add(_effort, 1, 2);
            foreach (Control control in connection.Controls)
                control.Margin = new Padding(0, 3, 0, 3);
            _editorLayout.Controls.Add(connection, 0, 2);
            VisibleChanged += delegate { if (Visible) RefreshProviders(_provider.Text); };

            Label promptLabel = new Label { AutoSize = true, Text = "System prompt:", Margin = new Padding(0, 0, 0, 4) };
            _editorLayout.Controls.Add(promptLabel, 0, 3);

            _promptBox = new PromptTextBox
            {
                Multiline = true,
                AcceptsReturn = true,
                WordWrap = true,
                ScrollBars = ScrollBars.Vertical,
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, 4)
            };
            _editorLayout.Controls.Add(_promptBox, 0, 4);

            FlowLayoutPanel policyPanel = new FlowLayoutPanel();
            policyPanel.AutoSize = true;
            policyPanel.FlowDirection = FlowDirection.LeftToRight;
            policyPanel.WrapContents = false;
            policyPanel.Margin = new Padding(0, 0, 0, 2);

            Label toolsLabel = new Label { AutoSize = true, Text = "Tools:", Margin = new Padding(0, 4, 8, 0) };
            _allToolsRadio = new RadioButton { AutoSize = true, Text = "All", Checked = true, Margin = new Padding(0, 2, 12, 0) };
            _allToolsRadio.CheckedChanged += ToolPolicy_Changed;
            _allowListRadio = new RadioButton { AutoSize = true, Text = "Allow list", Margin = new Padding(0, 2, 0, 0) };
            _allowListRadio.CheckedChanged += ToolPolicy_Changed;
            policyPanel.Controls.Add(toolsLabel);
            policyPanel.Controls.Add(_allToolsRadio);
            policyPanel.Controls.Add(_allowListRadio);
            _editorLayout.Controls.Add(policyPanel, 0, 5);

            _toolList = new CheckedListBox();
            HandleCreated += delegate { _editor = this; McpOptionsPageHost.ToolsChanged += PopulateToolList; PopulateToolList(); };
            HandleDestroyed += delegate { if (_editor == this) _editor = null; McpOptionsPageHost.ToolsChanged -= PopulateToolList; };
            _toolList.CheckOnClick = true;
            _toolList.BorderStyle = BorderStyle.FixedSingle;
            _toolList.Dock = DockStyle.Fill;
            _toolList.IntegralHeight = false;
            _toolList.Enabled = false;
            _toolList.Visible = false;
            _editorLayout.Controls.Add(_toolList, 0, 6);

            FlowLayoutPanel jobsPanel = new FlowLayoutPanel();
            jobsPanel.AutoSize = true;
            jobsPanel.FlowDirection = FlowDirection.LeftToRight;
            jobsPanel.WrapContents = false;
            jobsPanel.Margin = new Padding(0, 4, 0, 0);
            Label jobsLabel = new Label { AutoSize = true, Text = "Max concurrent background jobs:", Margin = new Padding(0, 4, 8, 0) };
            _maxBackgroundJobsBox = new NumericUpDown { Minimum = 0, Maximum = 99, Width = DpiScale.Px(50), Margin = new Padding(0) };
            jobsPanel.Controls.Add(jobsLabel);
            jobsPanel.Controls.Add(_maxBackgroundJobsBox);
            _editorLayout.Controls.Add(jobsPanel, 0, 7);

            mainPanel.Controls.Add(_editorLayout, 1, 0);
            AddRow(mainPanel, new Padding(0, 0, 0, 8), false);

            FlowLayoutPanel buttons = new FlowLayoutPanel();
            buttons.AutoSize = true;
            buttons.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            buttons.FlowDirection = FlowDirection.LeftToRight;
            buttons.Margin = new Padding(0);

            _addButton = new Button { Text = "Add Custom Mode", AutoSize = true, Margin = new Padding(0, 0, 8, 0) };
            _addButton.Click += AddButton_Click;
            _deleteButton = new Button { Text = "Delete", AutoSize = true, Margin = new Padding(0, 0, 8, 0) };
            _deleteButton.Click += DeleteButton_Click;
            _resetButton = new Button { Text = "Reset to Default", AutoSize = true, Margin = new Padding(0) };
            _resetButton.Click += ResetButton_Click;

            buttons.Controls.Add(_addButton);
            buttons.Controls.Add(_deleteButton);
            buttons.Controls.Add(_resetButton);
            AddRow(buttons, new Padding(0, 0, 0, 0), true);
        }
    }
}
