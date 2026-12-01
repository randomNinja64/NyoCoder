using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace NyoCoder
{
    /// <summary>
    /// UserControl that hosts the NyoCoder output pane content.
    /// </summary>
    public partial class NyoCoderControl : UserControl
    {
        // The chat shown: its turns fill the list, its counts the status bar.
        private ChatSession _session;

        private ScrollViewer _chatScrollViewer;

        private const string SteerInputTooltip =
            "Queue a message to steer the conversation after the current tool call or response";

        private const string StopGenerationTooltip =
            "Stop the current generation";

        private const string WelcomeMessage =
            "NyoCoder is ready. Type a message below, or press Ctrl+Alt+N from anywhere in Visual Studio.";

        public NyoCoderControl()
        {
            InitializeComponent();

            ChatTurn.ThinkingExpanderStyle = TryFindResource("ThinkingExpanderStyle") as Style;

            ShowSession(CreateSession());
            _session.AddCompletedTurn(WelcomeMessage);

            ModeSelector.DisplayMemberPath = "DisplayName";
            ModeSelector.SelectedValuePath = "Id";
            RefreshModeSelector();
            ModeRegistry.ModesChanged += OnModesChanged;
            ModeSelector.SelectionChanged += ModeSelector_SelectionChanged;
            InitializeHistory();

            // Keep the persistent indexing status bar in sync with the shared reporter. This
            // control is created once for the life of the tool window, so we subscribe once and
            // never unsubscribe — VS toggles WPF Loaded/Unloaded on tab switches and docking
            // changes far more often than the control is actually destroyed, and unsubscribing
            // on Unloaded (without a matching re-subscribe on the next Loaded) silently stops
            // the status bar from ever updating again.
            IndexingStatusReporter.StatusChanged += OnIndexingStatusChanged;
            this.Loaded += NyoCoderControl_Loaded;
            RefreshIndexingStatus();
        }

        private void NyoCoderControl_Loaded(object sender, RoutedEventArgs e)
        {
            // Populate the bar with the current on-disk index status without blocking the UI.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { CodebaseIndex.PublishStatus(); }
                catch { }
            });

            // VS re-fires Loaded (rebuilding the visual tree, including the ScrollViewer) far
            // more often than the control is actually destroyed — e.g. tab switches, docking
            // changes, and reattaching after a debug session. A freshly generated ScrollViewer
            // always starts at VerticalOffset 0, so re-sync to the bottom of the existing chat
            // history whenever the control (re)loads.
            _chatScrollViewer = null;
            ScrollToBottom();
        }

        private void OnIndexingStatusChanged()
        {
            EditorService.BeginInvokeOnUIThread(RefreshIndexingStatus, Dispatcher);
        }

        /// <summary>
        /// Updates the persistent indexing status bar from the shared reporter. The bar is only
        /// shown when indexing is enabled (mode != Off).
        /// </summary>
        private void RefreshIndexingStatus()
        {
            IndexingStatusSnapshot snapshot = IndexingStatusReporter.Current;
            bool visible = ConfigHandler.GetIndexingMode() != IndexingMode.Off;
            IndexingStatusBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (!visible)
                return;

            IndexingStatusText.Text = string.IsNullOrEmpty(snapshot.BriefText) ? "Index: idle" : snapshot.BriefText;
            IndexingStatusText.ToolTip = string.IsNullOrEmpty(snapshot.DetailText) ? null : snapshot.DetailText;
        }


        /// <summary>
        /// A new chat, its prompts and conversation loop wired to this window. Its output
        /// and prompts reach the window only while it's the chat shown.
        /// </summary>
        private ChatSession CreateSession()
        {
            ChatSession session = new ChatSession(Dispatcher, CreateTurn);

            InteractionManager interaction = new InteractionManager(
                ButtonPanel,
                session.AppendText,
                ScrollToBottom,
                hideInputBar: () => InputBar.Visibility = Visibility.Collapsed,
                showInputBar: () => InputBar.Visibility = Visibility.Visible,
                startBlock: session.StartOutputBlock);
            // Setting Stop also aborts whatever the run is blocked on (see StopSignal).
            interaction.StopRequested += session.Context.Stop.Request;

            MessageDispatcher dispatcher = new MessageDispatcher(
                session.AppendText,
                session.StartOutputBlock,
                session.AppendLine,
                session.ApplyMarkdown,
                () => session.Context.Stop.Requested,
                count => session.Tokens.ResetCharacterCount(count),
                session.Tokens.AddToCharacterCount,
                () => SetInputBarGenerationMode(false),
                HideStepDisplay,
                modeId => EditorService.InvokeOnUIThread(() => SelectModeById(modeId), Dispatcher),
                () => EditorService.BeginInvokeOnUIThread(RefreshStepDisplay, Dispatcher),
                ScrollToBottom,
                session.Tokens,
                interaction,
                Dispatcher,
                session.Context);
            dispatcher.TurnEnding = (client, typed, isNew) => OnTurnEnding(session, client, typed, isNew);
            dispatcher.RunFinished = () => OnRunFinished(session);

            session.InteractionManager = interaction;
            session.MessageDispatcher = dispatcher;
            session.Context.Jobs.ResultsReady += () =>
                EditorService.BeginInvokeOnUIThread(() => StartBackgroundTurnIfReady(session), Dispatcher);
            session.OutputAppended += () =>
            {
                if (session == _session)
                    ScrollChatToEnd();
            };
            return session;
        }

        /// <summary>Shows <paramref name="session"/>: its turns in the list, its counts in the status bar. UI thread.</summary>
        private void ShowSession(ChatSession session)
        {
            if (_session != null)
                _session.Tokens.Detach();
            _session = session;
            ChatList.ItemsSource = session.Turns;
            session.Tokens.Attach(TokenStatusText, StepTokenStatusText, SubagentStatusRow);
        }

    }
}
