using System;
using System.Windows.Controls;

namespace NyoCoder
{
    public partial class NyoCoderControl
    {
        private void OnModesChanged()
        {
            EditorService.BeginInvokeOnUIThread(RefreshModeSelector, Dispatcher);
        }

        private void ModeSelector_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            // No selection: the list is being rebuilt (modes edited), and reselects next.
            if (ModeSelector.SelectedItem != null)
                _session.Mode = SelectedModeId();
            SyncTokenTrackerMode();
            SaveModeChange();
        }

        private void RefreshModeSelector()
        {
            string preserveId = _session.Mode ?? ModeIds.Agent;

            ModeSelector.ItemsSource = ModeRegistry.GetOrderedForDisplay();
            SelectModeById(preserveId);
            SyncTokenTrackerMode();
        }

        private void SelectModeById(string modeId)
        {
            if (string.IsNullOrEmpty(modeId))
                modeId = ModeIds.Agent;

            foreach (ModeDefinition mode in ModeSelector.Items)
            {
                if (string.Equals(mode.Id, modeId, StringComparison.OrdinalIgnoreCase))
                {
                    ModeSelector.SelectedItem = mode;
                    return;
                }
            }

            if (ModeSelector.Items.Count > 0)
                ModeSelector.SelectedIndex = 0;
        }

        private void SyncTokenTrackerMode()
        {
            string modeId = ModeSelector.SelectedValue as string;
            if (string.IsNullOrEmpty(modeId) && ModeSelector.SelectedItem is ModeDefinition)
                modeId = ((ModeDefinition)ModeSelector.SelectedItem).Id;

            if (string.IsNullOrEmpty(modeId))
                modeId = ModeIds.Agent;

            _session.Tokens.CurrentModeId = modeId;
            _session.Tokens.ResetCharacterCount(_session.Tokens.TotalCharacterCount);
        }
    }
}
