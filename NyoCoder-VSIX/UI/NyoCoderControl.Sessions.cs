using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace NyoCoder
{
    /// <summary>
    /// The open chats (see SessionManager): each keeps running while another is shown. The
    /// history panel switches between them and saved chats alike; a saved one is opened into
    /// a new chat.
    /// </summary>
    public partial class NyoCoderControl
    {
        private readonly SessionManager _sessions = new SessionManager();

        // The chat shown: its turns fill the list, its counts the status bar. Never null
        // once the control is built.
        private ChatSession _session;

        // The chat list is invisible until the shown chat is rendered (ShowChatWhenRendered).
        private bool _chatHidden;

        // Set while ShowSession fills the input from the chat, so the controls' handlers
        // don't treat it as the user's doing (the attach button would open its dialog).
        private bool _showingSession;

        // Saved chats closed with a reply unseen: still bold in the history panel until opened.
        private readonly HashSet<string> _unseenChats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // The History button blinks while a chat in the background waits for the user.
        private bool _historyBlinking;

        /// <summary>
        /// A new open chat, in the mode of the chat shown, its prompts and conversation loop
        /// wired to this window. Its output and prompts reach the window only while it's shown.
        /// </summary>
        private ChatSession NewSession()
        {
            ChatSession session = new ChatSession(Dispatcher, CreateTurn);
            session.Mode = _session != null ? _session.Mode : ModeIds.Agent;
            session.Tokens.CurrentModeId = session.Mode;

            Action scrollIfShown = () => EditorService.BeginInvokeOnUIThread(() =>
            {
                if (session == _session)
                    ScrollChatToEnd();
            }, Dispatcher, DispatcherPriority.Background);

            InteractionManager interaction = new InteractionManager(
                session.AppendText,
                scrollIfShown,
                promptChanged: () =>
                {
                    if (session == _session)
                        UpdateInputControls();
                    OnSessionStateChanged(session);
                },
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
                () => OnSessionIdle(session),
                () => EditorService.BeginInvokeOnUIThread(() => HideSteps(session), Dispatcher),
                modeId => EditorService.InvokeOnUIThread(() => SetSessionMode(session, modeId), Dispatcher),
                () => EditorService.BeginInvokeOnUIThread(() => RefreshSteps(session), Dispatcher),
                scrollIfShown,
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

            _sessions.Add(session);
            return session;
        }

        /// <summary>Shows <paramref name="session"/> in place of the chat shown, which keeps running. UI thread.</summary>
        private void SwitchTo(ChatSession session)
        {
            if (session == _session)
                return;

            // What was typed stays with its chat; so does an attached image (AttachedImage).
            if (_session != null)
                _session.Draft = InputBox.Text;
            ShowSession(session);
        }

        /// <summary>
        /// Shows <paramref name="session"/>: its turns (at the end), counts, step counter,
        /// draft, attached image, mode, Send/Stop, and any prompt waiting for the user. UI thread.
        /// </summary>
        private void ShowSession(ChatSession session)
        {
            ChatSession previous = _session;
            if (previous != null)
            {
                previous.Context.IsShown = false;       // Its tools leave the editor alone now.
                previous.Tokens.Detach();
                previous.InteractionManager.Detach();   // Its edit preview leaves the editor.
            }
            _session = session;
            session.Context.IsShown = true;
            session.HasUnseenReply = false;
            session.LastShown = DateTime.UtcNow;

            // The pane may have been resized while another chat was shown.
            foreach (ChatTurn turn in session.Turns)
                ApplyDocumentPageWidth(turn);
            ChatList.ItemsSource = session.Turns;
            session.Tokens.Attach(TokenStatusText, StepTokenStatusText, SubagentStatusRow);
            if (session.ShowSteps)
                RefreshStepDisplay();
            else
                CollapseStepStatus();

            _showingSession = true;
            try
            {
                InputBox.Text = session.Draft ?? string.Empty;
                InputBox.CaretIndex = InputBox.Text.Length;
                AttachImageButton.IsChecked = session.AttachedImage != null;
                AttachImageButton.ToolTip = session.AttachedImageTip;
            }
            finally
            {
                _showingSession = false;
            }
            session.Draft = null;

            SelectModeById(session.Mode);
            UpdateInputControls();

            if (HistoryPanel.Visibility == Visibility.Visible)
                SelectCurrentChat();
            ShowChatWhenRendered();

            // An edit waiting for approval in this chat goes in the editor now.
            session.InteractionManager.Attach();
            if (previous != null)
                OnSessionStateChanged(previous);
            OnSessionStateChanged(session);
        }

        /// <summary>
        /// Render, then show: the chat list stays invisible until the shown chat has been laid
        /// out at its end, so it isn't seen scrolling there. UI thread.
        /// </summary>
        private void ShowChatWhenRendered()
        {
            _chatHidden = true;
            ChatList.Opacity = 0;
            EditorService.BeginInvokeOnUIThread(() =>
            {
                if (!_chatHidden)
                    return;
                ScrollViewer scroll = FindScrollViewer(ChatList);
                if (scroll != null)
                {
                    // Turns drawing at the end can differ from their placeholders (ChatTurnView).
                    int passes = 0;
                    do
                    {
                        scroll.ScrollToEnd();
                        ChatList.UpdateLayout();
                    }
                    while (++passes < 3 && scroll.VerticalOffset < scroll.ScrollableHeight - 1);
                }
                _chatHidden = false;
                ChatList.Opacity = 1;
            }, Dispatcher, DispatcherPriority.Background);   // After layout and Loaded, but not held off by a chat streaming (as idle is).
        }

        /// <summary>
        /// The chat's prompt (if any) in place of the input bar, and the input bar's
        /// Send/Steer and New Chat/Stop for whether the chat is generating. UI thread.
        /// </summary>
        private void UpdateInputControls()
        {
            InteractionManager interaction = _session.InteractionManager;
            if (ButtonPanel.Children.Count != 1 || ButtonPanel.Children[0] != interaction.PromptPanel)
            {
                ButtonPanel.Children.Clear();
                ButtonPanel.Children.Add(interaction.PromptPanel);
            }
            ButtonPanel.Visibility = interaction.HasPrompt ? Visibility.Visible : Visibility.Collapsed;
            SetInputBarGenerationMode(_session.IsRunning);
        }

        // On the conversation thread, as a turn ends and before its run is over.
        private void OnSessionIdle(ChatSession session)
        {
            EditorService.InvokeOnUIThread(() =>
            {
                session.MessageDispatcher.ClearSteerQueue();
                if (session == _session)
                    SetInputBarGenerationMode(false);
            }, Dispatcher);
        }

        /// <summary>New Chat: the blank chat if there is one, else a new one. UI thread.</summary>
        private void NewChat()
        {
            if (_session.IsBlank)
                return;   // Already a new chat.

            ChatSession blank = _sessions.FindBlank();
            SwitchTo(blank ?? NewSession());
            EnforceSessionLimit();
        }

        /// <summary>
        /// Closes <paramref name="session"/>: a reply in progress stops and isn't saved. If it
        /// was shown, the blank new chat is shown instead (a new one if there is none). UI thread.
        /// </summary>
        private void CloseSession(ChatSession session)
        {
            if (session.HasUnseenReply && session.ChatPath != null)
                _unseenChats.Add(session.ChatPath);
            _sessions.Remove(session);
            session.Close();
            if (session == _session)
            {
                ChatSession blank = _sessions.FindBlank();
                SwitchTo(blank ?? NewSession());
            }
            if (HistoryPanel.Visibility == Visibility.Visible)
                RefreshHistory();
            UpdateHistoryButton();
        }

        /// <summary>
        /// The solution opened or closed: its chats are another workspace's, so every open chat
        /// is closed, as if Visual Studio had restarted, and a new one shown. Without asking:
        /// Visual Studio has already switched.
        /// </summary>
        public void OnSolutionChanged()
        {
            EditorService.InvokeOnUIThread(() =>
            {
                foreach (ChatSession session in new List<ChatSession>(_sessions.All))
                {
                    if (session != _session)
                        CloseSession(session);
                }
                if (!_session.IsBlank)
                    CloseSession(_session);

                if (HistoryPanel.Visibility == Visibility.Visible)
                    RefreshHistory();
            }, Dispatcher);
        }

        // ── State markers ──────────────────────────────────────────────

        /// <summary>
        /// <paramref name="session"/> started or finished replying, or began or stopped waiting
        /// for the user: its history row and the History button show it. UI thread.
        /// </summary>
        private void OnSessionStateChanged(ChatSession session)
        {
            foreach (HistoryChat row in _historyEntries)
            {
                if (row.Session == session)
                    row.Refresh();
            }
            UpdateHistoryButton();

            // A reply ending or a prompt answered can leave a chat to close for the limit.
            EnforceSessionLimit();
        }

        // ── Open-chat limit ────────────────────────────────────────────

        // Open chats kept at once. Not a setting: an idle chat costs only memory (its rendered
        // turns), and this bounds it when browsing history opens one chat after another.
        private const int MaxOpenChats = 8;

        /// <summary>
        /// Closes chats beyond <see cref="MaxOpenChats"/> while any can go: never the one shown, a busy one (replying, waiting for the user, or with
        /// background jobs), or one with no saved file (it would be lost), except a blank one.
        /// Blank chats go first, then the least recently shown. Chats busy when over the limit
        /// are closed once idle (state changes call this). UI thread.
        /// </summary>
        private void EnforceSessionLimit()
        {
            while (_sessions.All.Count > MaxOpenChats)
            {
                ChatSession next = NextToClose();
                if (next == null)
                    break;
                CloseSession(next);
            }
        }

        private ChatSession NextToClose()
        {
            ChatSession pick = null;
            foreach (ChatSession session in _sessions.All)
            {
                bool closable = session != _session && !session.IsBusy
                    && (session.IsBlank || session.ChatPath != null);
                if (!closable)
                    continue;
                if (session.IsBlank)
                    return session;
                if (pick == null || session.LastShown < pick.LastShown)
                    pick = session;
            }
            return pick;
        }

        /// <summary>
        /// True while a chat in <paramref name="modeId"/> is replying or waiting for the user:
        /// the Modes options don't delete the mode from under it. UI thread.
        /// </summary>
        public bool IsModeBusy(string modeId)
        {
            foreach (ChatSession session in _sessions.All)
            {
                if ((session.IsRunning || session.IsWaiting)
                    && string.Equals(session.Mode, modeId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Visual Studio is closing: if a chat is replying or waiting for the user, asks
        /// whether to close anyway. False to keep Visual Studio open. UI thread.
        /// </summary>
        public bool ConfirmClose()
        {
            foreach (ChatSession session in _sessions.All)
            {
                if (session.IsRunning || session.IsWaiting)
                {
                    MessageBoxResult answer = MessageBox.Show(
                        "Generation is still in progress; closing will lose any unfinished replies. Close anyway?",
                        "Generation in Progress", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                    return answer == MessageBoxResult.Yes;
                }
            }
            return true;
        }

        // ── Options and modes, for every chat ──────────────────────────

        /// <summary>
        /// Options were saved: every chat's client is remade from them (server, key, model),
        /// keeping its conversation; a busy chat's once its run is over. UI thread.
        /// </summary>
        private void OnOptionsSaved()
        {
            foreach (ChatSession session in _sessions.All)
            {
                if (session.IsRunning)
                    session.ReloadPending = true;
                else
                    ReloadClient(session);
            }
        }

        private static void ReloadClient(ChatSession session)
        {
            session.ReloadPending = false;
            LLMClient old = session.Client;
            string server = ConfigHandler.GetLlmServer();
            if (old == null || TextNormalization.IsNullOrWhiteSpace(server))
                return;   // A new chat makes its client on its first message.

            LLMClient client = new LLMClient(server, ConfigHandler.GetApiKey() ?? string.Empty, ConfigHandler.GetModel() ?? string.Empty);
            client.Conversation = old.Conversation;
            client.SentOverheadChars = old.SentOverheadChars;
            session.Client = client;
        }

        /// <summary>
        /// Modes were edited: a chat whose mode was deleted goes to Agent, and a saved idle one
        /// saves the change at once (a busy one with its turn). UI thread.
        /// </summary>
        private void OnModesEdited()
        {
            HashSet<string> modes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ModeDefinition mode in ModeRegistry.GetOrderedForDisplay())
                modes.Add(mode.Id);

            foreach (ChatSession session in _sessions.All)
            {
                if (session.Mode == null || modes.Contains(session.Mode))
                    continue;
                session.Mode = ModeIds.Agent;
                session.Tokens.CurrentModeId = ModeIds.Agent;
                if (session != _session && !session.IsRunning && session.ChatPath != null)
                    SaveSession(session, session.Client);
            }
            RefreshModeSelector();   // The shown chat's selector, and its save if changed.
        }

        /// <summary>The History button blinks while a chat in the background waits for the user. UI thread.</summary>
        private void UpdateHistoryButton()
        {
            int waiting = 0;
            foreach (ChatSession session in _sessions.All)
            {
                if (session != _session && session.InteractionManager.HasPrompt)
                    waiting++;
            }

            HistoryButton.ToolTip = waiting == 0 ? "History" : waiting + " chat(s) require your action";

            bool blink = waiting > 0;
            if (blink == _historyBlinking)
                return;
            _historyBlinking = blink;
            if (!blink)
            {
                HistoryButton.BeginAnimation(UIElement.OpacityProperty, null);
                return;
            }

            // On half a second, dim half a second. A few frames a second is plenty for a
            // blink; WPF otherwise redraws at the display's refresh rate.
            DoubleAnimationUsingKeyFrames animation = new DoubleAnimationUsingKeyFrames();
            animation.Duration = TimeSpan.FromSeconds(1);
            animation.RepeatBehavior = RepeatBehavior.Forever;
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(0.2, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.5))));
            Timeline.SetDesiredFrameRate(animation, 4);
            HistoryButton.BeginAnimation(UIElement.OpacityProperty, animation);
        }

        // ── Mode and steps, per chat ───────────────────────────────────

        /// <summary>The run switched the chat's mode (plan handed to the agent). UI thread.</summary>
        private void SetSessionMode(ChatSession session, string modeId)
        {
            session.Mode = modeId;
            session.Tokens.CurrentModeId = modeId;
            if (session == _session)
                SelectModeById(modeId);
        }

        private void RefreshSteps(ChatSession session)
        {
            session.ShowSteps = HasUnfinishedStep(session.Context.Planner);
            if (session == _session)
                RefreshStepDisplay();
        }

        private void HideSteps(ChatSession session)
        {
            session.ShowSteps = false;
            if (session == _session)
                CollapseStepStatus();
        }
    }
}
