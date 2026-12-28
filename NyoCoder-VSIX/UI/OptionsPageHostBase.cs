using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace NyoCoder
{
    /// <summary>
    /// Shared base for options page host controls.
    /// Provides the TableLayoutPanel, AddRow helper, and auto-wrapping control infrastructure.
    /// </summary>
    public abstract class OptionsPageHostBase : UserControl
    {
        protected TableLayoutPanel layout;
        private readonly List<Control> _wrappingControls = new List<Control>();

        /// <summary>Loads current config values into the page controls.</summary>
        public abstract void LoadFromConfig();

        /// <summary>Writes page control values to ConfigHandler.</summary>
        public abstract void SaveToConfig();

        /// <summary>
        /// Initialises the shared TableLayoutPanel and sets default control sizing.
        /// Call this from the subclass constructor inside a SuspendLayout/ResumeLayout pair.
        /// </summary>
        protected void InitLayout(int initialHeight = 320)
        {
            this.AutoScaleMode = AutoScaleMode.Font;
            this.AutoScroll = true;
            this.BackColor = SystemColors.Control;

            this.layout = new TableLayoutPanel();
            this.layout.AutoSize = true;
            this.layout.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            this.layout.ColumnCount = 1;
            this.layout.Dock = DockStyle.Top;
            this.layout.GrowStyle = TableLayoutPanelGrowStyle.AddRows;
            this.layout.Padding = new Padding(20, 10, 20, 10);
            this.layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

            this.Controls.Add(this.layout);
            this.MinimumSize = new Size(420, 0);
            this.Size = new Size(420, initialHeight);
        }

        protected static void PopulateProviders(ComboBox list, List<LlmProvider> providers, string name)
        {
            list.Items.Clear();
            list.Items.AddRange(providers.ToArray());
            list.SelectedItem = providers.Find(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        protected static Button ActionButton(string text, EventHandler click)
        {
            var button = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(6, 0, 0, 0) };
            button.Click += click;
            return button;
        }

        // Let the editor take the remaining width after the buttons have sized to their labels.
        protected static TableLayoutPanel WithButtons(Control editor, params Button[] buttons)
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

        protected void Field(List<Control> group, string caption, Control editor)
        {
            var label = new Label { Text = caption, AutoSize = true };
            editor.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            AddRow(label, new Padding(0, 0, 0, 4), true);
            AddRow(editor, new Padding(0, 0, 0, 12), false);
            if (group == null) return;
            group.Add(label);
            group.Add(editor);
        }

        protected Control ModelRow(TextBox model, Func<LlmProvider> selected)
        {
            return WithButtons(model, ActionButton("Model List", delegate
            {
                var provider = selected();
                if (provider == null || TextNormalization.IsNullOrWhiteSpace(provider.Endpoint))
                {
                    MessageBox.Show(this, "Select a provider before listing models.",
                        "Model List", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                using (var dialog = new ModelChooserDialog(provider.Endpoint.Trim(), provider.ApiKey, model.Text, provider.IsChatGPT ? provider.ChatGPT : null))
                {
                    if (dialog.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dialog.SelectedModel))
                        model.Text = dialog.SelectedModel;
                }
            }));
        }

        /// <summary>Creates a bold section-title Label.</summary>
        protected Label MakeSectionTitle(string text)
        {
            return new Label
            {
                AutoSize = true,
                Font = new Font(this.Font, FontStyle.Bold),
                Text = text
            };
        }

        /// <summary>
        /// Appends a control as a new row in the layout.
        /// When <paramref name="wrap"/> is <c>true</c> the control's MaximumSize width is kept
        /// in sync with the available panel width on resize.
        /// </summary>
        protected void AddRow(Control control, Padding margin, bool wrap)
        {
            control.Margin = margin;
            this.layout.RowStyles.Add(new RowStyle());
            this.layout.Controls.Add(control, 0, this.layout.RowCount);
            this.layout.RowCount++;

            if (wrap)
                _wrappingControls.Add(control);
        }

        /// <summary>Updates the MaximumSize of all wrapping controls to fit the current panel width.</summary>
        protected void UpdateWrappingWidths()
        {
            if (layout == null) return;
            int availableWidth = Math.Max(120, this.ClientSize.Width - this.layout.Padding.Left - this.layout.Padding.Right - 8);
            foreach (Control control in _wrappingControls)
                control.MaximumSize = new Size(availableWidth, 0);
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            UpdateWrappingWidths();
        }
    }
}
