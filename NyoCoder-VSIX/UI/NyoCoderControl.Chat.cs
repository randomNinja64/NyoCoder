using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace NyoCoder
{
    public partial class NyoCoderControl
    {
        /// <summary>
        /// Clears the shown chat: its turns, counts, saved file, background jobs and plan.
        /// </summary>
        public void ClearOutput()
        {
            EditorService.InvokeOnUIThread(() =>
            {
                _session.Clear();
                CollapseStepStatus();
            }, Dispatcher);
        }

        /// <summary>
        /// Updates the step progress indicator in the status bar from the shown chat's plan.
        /// Must be called on the UI thread.
        /// </summary>
        private void RefreshStepDisplay()
        {
            StepPlanner planner = _session.Context.Planner;
            if (!HasUnfinishedStep(planner))
            {
                CollapseStepStatus();
                return;
            }

            StepStatusText.Text = planner.GetStepIndicator();
            StepStatusText.ToolTip = planner.GetDetailedTooltip();
            StepStatusText.Visibility = Visibility.Visible;
        }

        // The counter goes once every step is done, failed or skipped.
        private static bool HasUnfinishedStep(StepPlanner planner)
        {
            foreach (PlanStep step in planner.Steps)
            {
                if (step.Status == StepStatus.Pending || step.Status == StepStatus.InProgress)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Hides the step progress indicator.
        /// </summary>
        private void HideStepDisplay()
        {
            EditorService.BeginInvokeOnUIThread(CollapseStepStatus, Dispatcher);
        }

        private void CollapseStepStatus()
        {
            StepStatusText.Visibility = Visibility.Collapsed;
            StepStatusText.ToolTip = null;
        }

        /// <summary>An empty turn sized for the chat pane. UI thread.</summary>
        private ChatTurn CreateTurn()
        {
            ChatTurn turn = new ChatTurn();
            if (ChatList.FontSize > 0)
                turn.ApplyFontSize(ChatList.FontSize);
            ApplyDocumentPageWidth(turn);
            return turn;
        }

        private void ChatList_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            foreach (ChatTurn turn in _session.Turns)
                ApplyDocumentPageWidth(turn);
        }

        private void ApplyDocumentPageWidth(ChatTurn turn)
        {
            if (turn == null || ChatList == null)
                return;

            double width = ChatList.ActualWidth
                - SystemParameters.VerticalScrollBarWidth
                - 16;
            if (width > 50)
                turn.SetPageWidth(width);
        }

        private void ScrollChatToEnd()
        {
            if (_session.Turns.Count == 0)
                return;

            ChatList.ScrollIntoView(_session.Turns[_session.Turns.Count - 1]);

            if (_chatScrollViewer == null)
                _chatScrollViewer = FindScrollViewer(ChatList);
            if (_chatScrollViewer != null)
                _chatScrollViewer.ScrollToEnd();
        }

        private static ScrollViewer FindScrollViewer(DependencyObject root)
        {
            ScrollViewer viewer = root as ScrollViewer;
            if (viewer != null)
                return viewer;

            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                ScrollViewer child = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
                if (child != null)
                    return child;
            }
            return null;
        }

        /// <summary>
        /// Scrolls the output list to the bottom.
        /// </summary>
        public void ScrollToBottom()
        {
            EditorService.BeginInvokeOnUIThread(ScrollChatToEnd, Dispatcher, DispatcherPriority.Background);
        }

    }
}
