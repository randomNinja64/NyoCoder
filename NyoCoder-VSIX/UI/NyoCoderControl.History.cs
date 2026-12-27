using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NyoCoder
{
    /// <summary>
    /// Chat history: auto-saves each chat after every turn and lists the open chats and the
    /// workspace's saved ones in a panel over the chat, where one can be switched to, opened,
    /// exported or deleted.
    /// </summary>
    public partial class NyoCoderControl
    {
        private readonly ObservableCollection<HistoryChat> _historyEntries =
            new ObservableCollection<HistoryChat>();

        private const string NewChatTitle = "New chat";

        private const string HistoryIconResource = "NyoCoder.History.png";

        private void InitializeHistory()
        {
            HistoryList.ItemsSource = _historyEntries;
            LoadHistoryIcon();

            // Always available: it switches between open chats even with history off.
            HistoryButton.ToolTip = "History";

            // Lives as long as the tool window, like the indexing status subscription.
            ConfigHandler.Saved += () => EditorService.BeginInvokeOnUIThread(() =>
            {
                OnOptionsSaved();
                if (HistoryPanel.Visibility == Visibility.Visible)
                    RefreshHistory();
            }, Dispatcher);
        }

        /// <summary>Our history icon, drawn in the theme's text color.</summary>
        private void LoadHistoryIcon()
        {
            try
            {
                using (Stream stream = typeof(NyoCoderControl).Assembly.GetManifestResourceStream(HistoryIconResource))
                {
                    if (stream != null)
                    {
                        BitmapFrame icon = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                        HistoryIcon.OpacityMask = new ImageBrush(icon);
                        TokenStatusText.SizeChanged += (s, e) => SizeHistoryButton();
                        HistoryButton.SizeChanged += (s, e) => FitHistoryIcon();
                        return;
                    }
                }
            }
            catch (Exception)
            {
            }
            HistoryButton.Content = "History";
        }

        /// <summary>
        /// A square a little taller than the token text; equal negative margins let it overhang
        /// into the bar's padding (3px), so the bar stays one text line tall.
        /// </summary>
        private void SizeHistoryButton()
        {
            const double overhang = 2;
            double side = TokenStatusText.ActualHeight + 2 * overhang;
            HistoryButton.Width = side;
            HistoryButton.Height = side;
            HistoryButton.Margin = new Thickness(6, -overhang, 0, -overhang);
        }

        /// <summary>
        /// Scales the icon to the space inside the button: the toolbar style centers its
        /// content rather than stretching it.
        /// </summary>
        private void FitHistoryIcon()
        {
            Thickness border = HistoryButton.BorderThickness;
            Thickness padding = HistoryButton.Padding;
            double inside = Math.Floor(Math.Min(
                HistoryButton.ActualHeight - border.Top - border.Bottom - padding.Top - padding.Bottom,
                HistoryButton.ActualWidth - border.Left - border.Right - padding.Left - padding.Right));
            if (inside <= 0)
                return;
            HistoryIcon.Width = inside;
            HistoryIcon.Height = inside;
        }

        private static bool IsHistoryEnabled()
        {
            return ConfigHandler.GetChatHistoryLimit() > 0;
        }

        // ── Saving ─────────────────────────────────────────────────────

        /// <summary>
        /// The first message names the chat until the model's title replaces it.
        /// </summary>
        private static void NameChatFrom(ChatSession session, string typedMessage)
        {
            if (session.Title == null)
                session.Title = ChatHistory.MakeTitle(typedMessage);
        }

        // On the conversation thread, after every turn: finished, stopped or failed.
        private void OnTurnEnding(ChatSession session, LLMClient llmClient, string typedMessage, bool isNewSession)
        {
            if (session.DiscardTurn || !IsHistoryEnabled())
                return;

            // Titles name saved chats, so only with history on; and not if stopped.
            // The reply is read here, on the conversation thread that owns the list.
            string firstReply = null;
            if (isNewSession && !session.Context.Stop.Requested && ConfigHandler.GetChatTitlesByModel())
                firstReply = LatestAssistantReply(llmClient);

            EditorService.InvokeOnUIThread(() =>
            {
                if (session.DiscardTurn)
                    return;
                SaveSession(session, llmClient);
                if (firstReply != null)
                    StartTitleGeneration(session, llmClient, typedMessage, firstReply);
            }, Dispatcher);
        }

        private static string LatestAssistantReply(LLMClient llmClient)
        {
            List<LLMClient.ChatMessage> conversation = llmClient.Conversation;
            for (int i = conversation.Count - 1; i >= 0; i--)
            {
                if (conversation[i].Role == "assistant" && !TextNormalization.IsNullOrWhiteSpace(conversation[i].Content))
                    return conversation[i].Content;
            }
            return null;
        }

        /// <summary>
        /// Asks the model for a title in the background, so the turn ends (and the input
        /// bar returns) without waiting for it. The chat is already saved under its
        /// first-message title; the model's title replaces it when it arrives, unless the
        /// user has left the chat. Any failure keeps the first-message title. UI thread.
        /// </summary>
        private void StartTitleGeneration(ChatSession session, LLMClient llmClient, string prompt, string reply)
        {
            string path = session.ChatPath;
            if (path == null)
                return;

            Thread thread = new Thread(() =>
            {
                string title;
                try
                {
                    title = ChatHistory.CleanModelTitle(llmClient.GenerateTitle(prompt, reply));
                }
                catch (Exception)
                {
                    return;
                }
                if (title == null)
                    return;

                EditorService.BeginInvokeOnUIThread(() => ApplyModelTitle(session, path, title), Dispatcher);
            });
            thread.IsBackground = true;
            thread.Name = "NyoCoder chat title";
            thread.Start();
        }

        // UI thread. Turns start on the UI thread, so a run can't begin during the save.
        private void ApplyModelTitle(ChatSession session, string path, string title)
        {
            if (session.ChatPath != path || !_sessions.Contains(session))
                return; // closed, or not this chat's file any more

            session.Title = title;
            if (session.IsRunning)
            {
                // A turn is running: its end-of-turn save takes the title, or, if it
                // was already past that, OnRunFinished saves it.
                session.TitleSavePendingPath = path;
                return;
            }
            try
            {
                SaveSession(session, session.Client);
            }
            catch (Exception)
            {
                // Best-effort, like the end-of-turn save.
            }
        }

        /// <summary>Writes the chat to its file, creating it on the first save. UI thread.</summary>
        private void SaveSession(ChatSession session, LLMClient llmClient)
        {
            int limit = ConfigHandler.GetChatHistoryLimit();
            if (limit <= 0 || llmClient == null || llmClient.Conversation == null || llmClient.Conversation.Count == 0)
                return;

            if (session.ChatPath == null)
            {
                string workspace = ChatHistory.CurrentWorkspace();
                if (workspace == null)
                    return;
                session.Workspace = workspace;
                session.ChatPath = ChatHistory.NewSessionPath(workspace);
            }

            ChatSessionData chat = new ChatSessionData
            {
                Title = session.Title,
                Workspace = session.Workspace,
                Mode = session.Mode,
                Messages = new List<LLMClient.ChatMessage>(llmClient.Conversation)
            };

            try
            {
                ChatHistory.Save(session.ChatPath, chat);
                session.SavedMode = chat.Mode;
                ChatHistory.Prune(limit, session.ChatPath);
            }
            catch (Exception ex)
            {
                session.StartOutputBlock();
                session.AppendLine("[Error auto-saving chat: " + ex.Message + "]");
            }

            if (HistoryPanel.Visibility == Visibility.Visible)
                RefreshHistory();
        }

        /// <summary>A mode change is saved with the chat; mid-run, the end-of-turn save takes it.</summary>
        private void SaveModeChange()
        {
            // No selection: the list is being rebuilt (modes edited), and reselects next.
            ChatSession session = _session;
            if (session == null || session.ChatPath == null || session.IsRunning
                || ModeSelector.SelectedItem == null
                || string.Equals(session.Mode, session.SavedMode, StringComparison.OrdinalIgnoreCase))
                return;
            SaveSession(session, session.Client);
        }

        private string SelectedModeId()
        {
            string modeId = ModeSelector.SelectedValue as string;
            return string.IsNullOrEmpty(modeId) ? ModeIds.Agent : modeId;
        }

        // On the conversation thread, once the run is over.
        private void OnRunFinished(ChatSession session)
        {
            EditorService.BeginInvokeOnUIThread(() =>
            {
                // A model title that arrived mid-run, after its turn-end save. Not for a
                // discarded turn: saving now would keep the turn of a closed chat.
                string titlePath = session.TitleSavePendingPath;
                session.TitleSavePendingPath = null;
                if (titlePath != null && !session.DiscardTurn && titlePath == session.ChatPath)
                {
                    try { SaveSession(session, session.Client); }
                    catch (Exception) { }
                }

                // The input bar shows Send again now the run is over; in the background,
                // the reply is marked until the chat is shown.
                if (session == _session)
                    UpdateInputControls();
                else if (!session.DiscardTurn && _sessions.Contains(session))
                    session.HasUnseenReply = true;
                // Options saved mid-run reach the chat now.
                if (session.ReloadPending)
                    ReloadClient(session);
                OnSessionStateChanged(session);

                // Results that finished after the turn's last look at them.
                StartBackgroundTurnIfReady(session);
            }, Dispatcher);
        }

        // ── Loading ────────────────────────────────────────────────────

        /// <summary>Opens a saved chat into a new open chat, and shows it. UI thread.</summary>
        private void OpenSavedChat(string path)
        {
            ChatSessionData chat;
            try
            {
                chat = ChatHistory.Load(path);
            }
            catch (Exception ex)
            {
                ShowError("Failed to load chat: " + ex.Message);
                return;
            }

            LLMClient client = LLMClient.CreateFromConfig();
            if (client == null)
                return;
            client.Conversation = chat.Messages;

            ChatSession session = NewSession();
            session.Client = client;
            session.Used = true;
            session.ChatPath = path;
            session.Title = chat.Title;
            session.Workspace = chat.Workspace;
            session.Mode = HasMode(chat.Mode) ? chat.Mode : ModeIds.Agent;
            session.SavedMode = session.Mode;
            session.Tokens.CurrentModeId = session.Mode;
            session.MessageDispatcher.BeginSession();

            ReplayConversation(session, chat.Messages);
            session.Tokens.ResetCharacterCount(client.GetConversationCharacterCount(client.Conversation));
            SwitchTo(session);
            EnforceSessionLimit();
        }

        /// <summary>
        /// Redraws a loaded conversation with the text a live turn writes, so it looks as it
        /// did when it ran under the current display settings. Thinking isn't kept, and a
        /// plan step shows as the label and result the conversation keeps for it.
        /// </summary>
        private static void ReplayConversation(ChatSession session, List<LLMClient.ChatMessage> conversation)
        {
            bool hideToolArguments = ConfigHandler.GetToolCallDisplayMode() == ChatBlockDisplayMode.Hidden;
            bool hideToolOutput = ConfigHandler.GetToolOutputDisplayMode() == ChatBlockDisplayMode.Hidden;
            bool assistantLabel = false;

            foreach (LLMClient.ChatMessage message in conversation)
            {
                // Background jobs' results came in as a user message, and showed as tool output.
                if (message.Role == "user" && (message.Content ?? string.Empty).StartsWith(BackgroundJobs.ResultPrefix, StringComparison.Ordinal))
                {
                    string results = message.Content;
                    session.AddCompletedTurn(hideToolOutput
                        ? "[tool output]\nExit Code: " + ReplayedExitCode(results) + "\n"
                        : "[tool output]\n" + results.TrimEnd() + "\n[/tool output]\n");
                    session.AppendImage(message.Image);
                    assistantLabel = true;
                    continue;
                }

                if (message.Role == "user")
                {
                    session.AddCompletedTurn("User: " + message.Content);
                    session.AppendImage(message.Image);
                    assistantLabel = true;
                    continue;
                }

                if (message.Role == "tool")
                {
                    string content = message.Content ?? string.Empty;
                    session.AddCompletedTurn(hideToolOutput
                        ? "[tool output]\nExit Code: " + ReplayedExitCode(content) + "\n"
                        : "[tool output]\n" + content.TrimEnd() + "\n[/tool output]\n");
                    session.AppendImage(message.Image);
                    continue;
                }

                // An assistant reply is labelled once per user turn, as live.
                string text = assistantLabel ? "Assistant: \n" : string.Empty;
                assistantLabel = false;
                if (!TextNormalization.IsNullOrWhiteSpace(message.Content))
                    text += message.Content;
                if (text.Length > 0)
                    session.AddCompletedTurn(text);

                if (message.ToolCalls == null)
                    continue;
                foreach (ToolHandler.ToolCall call in message.ToolCalls)
                {
                    session.AddCompletedTurn("[tool call] " + call.Name + "\n"
                        + (hideToolArguments ? string.Empty : call.Arguments) + "[/tool call]\n");
                }
            }
            session.ApplyMarkdown();
        }

        // Tool results start with ToolHandler.FormatCommandResult's "Exit Code: N" line.
        private static string ReplayedExitCode(string content)
        {
            Match match = Regex.Match(content, @"^Exit Code: (-?\d+)", RegexOptions.Multiline);
            return match.Success ? match.Groups[1].Value : "0";
        }

        private bool HasMode(string modeId)
        {
            if (string.IsNullOrEmpty(modeId))
                return false;
            foreach (ModeDefinition mode in ModeSelector.Items)
            {
                if (string.Equals(mode.Id, modeId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // ── History panel ──────────────────────────────────────────────

        private void HistoryButton_Checked(object sender, RoutedEventArgs e)
        {
            RefreshHistory();
            HistoryPanel.Visibility = Visibility.Visible;
            HistoryList.Focus();
        }

        private void HistoryButton_Unchecked(object sender, RoutedEventArgs e)
        {
            HistoryPanel.Visibility = Visibility.Collapsed;
        }

        private void HistoryCloseButton_Click(object sender, RoutedEventArgs e)
        {
            CloseHistory();
        }

        private void CloseHistory()
        {
            HistoryButton.IsChecked = false;
        }

        private void HistoryPanel_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape)
                return;
            CloseHistory();
            e.Handled = true;
        }

        /// <summary>
        /// Lists the saved chats, newest first, under the open chats that have no saved file
        /// (new chats, or every chat with history off), newest first too. A blank chat (nothing
        /// sent yet) isn't listed: New Chat gets back to it.
        /// </summary>
        private void RefreshHistory()
        {
            _historyEntries.Clear();
            bool enabled = IsHistoryEnabled();
            string workspace = ChatHistory.CurrentWorkspace();
            List<ChatHistoryEntry> saved = enabled && workspace != null
                ? ChatHistory.Read(ChatHistory.DirectoryFor(workspace))
                : new List<ChatHistoryEntry>();

            HashSet<ChatSession> listed = new HashSet<ChatSession>();
            foreach (ChatHistoryEntry entry in saved)
            {
                ChatSession session = _sessions.FindByPath(entry.Path);
                if (session != null)
                    listed.Add(session);
            }

            for (int i = _sessions.All.Count - 1; i >= 0; i--)
            {
                ChatSession session = _sessions.All[i];
                if (!listed.Contains(session) && !session.IsBlank)
                    _historyEntries.Add(new HistoryChat(session.Title ?? NewChatTitle, session.ChatPath, session, false));
            }
            foreach (ChatHistoryEntry entry in saved)
            {
                ChatSession session = _sessions.FindByPath(entry.Path);
                _historyEntries.Add(new HistoryChat(entry.Title, entry.Path, session,
                    session == null && _unseenChats.Contains(entry.Path)));
            }

            if (!enabled)
                HistoryEmptyText.Text = "Chat history is off: set Chat History in the Context options.";
            else
                HistoryEmptyText.Text = workspace != null ? "(empty)" : "No workspace open.";
            HistoryEmptyText.Visibility = _historyEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SelectCurrentChat();
        }

        // Marks the open chat (its own highlight, kept while arrow keys move the
        // selection) and starts the selection there for keyboard use.
        private void SelectCurrentChat()
        {
            HistoryList.SelectedItem = null;
            foreach (HistoryChat entry in _historyEntries)
            {
                entry.IsCurrent = entry.Session != null && entry.Session == _session;
                if (entry.IsCurrent)
                {
                    HistoryList.SelectedItem = entry;
                    HistoryList.ScrollIntoView(entry);
                }
            }
        }

        private void HistoryItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            ListBoxItem item = sender as ListBoxItem;
            if (item != null)
                OpenHistoryEntry(item.DataContext as HistoryChat);
        }

        // Opening is on click or Enter, not selection change, so arrowing through the
        // list doesn't load every chat passed. Delete acts on the selected row.
        private void HistoryList_KeyDown(object sender, KeyEventArgs e)
        {
            HistoryChat entry = HistoryList.SelectedItem as HistoryChat;
            if (e.Key == Key.Enter)
                OpenHistoryEntry(entry);
            else if (e.Key == Key.Delete && entry != null)
                DeleteChat(entry);
            else
                return;
            e.Handled = true;
        }

        /// <summary>Shows the chat if it is open; otherwise opens its saved file in a new chat.</summary>
        private void OpenHistoryEntry(HistoryChat entry)
        {
            if (entry == null)
                return;

            ChatSession open = entry.Session ?? _sessions.FindByPath(entry.Path);
            if (open != null)
            {
                SwitchTo(open);
                CloseHistory();
                return;
            }

            if (!File.Exists(entry.Path))
            {
                ShowError("Chat file not found.");
                RefreshHistory();
                return;
            }

            _unseenChats.Remove(entry.Path);
            OpenSavedChat(entry.Path);
            CloseHistory();
        }

        // Built when it opens, for the chat right-clicked.
        private void HistoryList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            DependencyObject node = e.OriginalSource as DependencyObject;
            while (node != null && !(node is ListBoxItem))
                node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
            HistoryChat entry = node != null ? ((ListBoxItem)node).DataContext as HistoryChat : null;
            if (entry == null)
            {
                e.Handled = true;   // No menu over empty space.
                return;
            }

            ContextMenu menu = HistoryList.ContextMenu;
            menu.Items.Clear();
            if (entry.Path != null)   // An open chat not saved yet has no file to copy.
                menu.Items.Add(MenuItemFor("Export...", () => ExportChat(entry)));
            menu.Items.Add(MenuItemFor("Delete", () => DeleteChat(entry)));
        }

        private static MenuItem MenuItemFor(string header, Action action)
        {
            MenuItem item = new MenuItem { Header = header };
            item.Click += (s, a) => action();
            return item;
        }

        // A copy of the saved file: auto-save keeps it current after every turn.
        private void ExportChat(HistoryChat entry)
        {
            Microsoft.Win32.SaveFileDialog dialog = new Microsoft.Win32.SaveFileDialog();
            dialog.Filter = "Chat (*.json)|*.json";
            dialog.FileName = SafeFileName(entry.Title) + ".json";
            if (dialog.ShowDialog() != true)
                return;

            try
            {
                File.Copy(entry.Path, dialog.FileName, true);
            }
            catch (Exception ex)
            {
                ShowError("Failed to export chat: " + ex.Message);
            }
        }

        private void DeleteChat(HistoryChat entry)
        {
            ChatSession open = entry.Session;
            string question = open != null && open.IsRunning
                ? "\"" + entry.Title + "\" is still replying. Delete it anyway? This can't be undone."
                : "Delete \"" + entry.Title + "\"? This can't be undone.";
            MessageBoxResult answer = MessageBox.Show(
                question, "Delete Chat", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
                return;

            // Close it first, or its next auto-save would write the chat back.
            if (open != null)
                CloseSession(open);

            if (entry.Path != null)
            {
                _unseenChats.Remove(entry.Path);
                try
                {
                    File.Delete(entry.Path);
                }
                catch (Exception ex)
                {
                    ShowError("Failed to delete chat: " + ex.Message);
                }
            }
            if (HistoryPanel.Visibility == Visibility.Visible)
                RefreshHistory();
        }

        private static void ShowError(string message)
        {
            MessageBox.Show(message, "NyoCoder", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private static string SafeFileName(string title)
        {
            string name = title ?? "chat";
            foreach (char invalid in Path.GetInvalidFileNameChars())
                name = name.Replace(invalid, '_');
            return name.Trim().Length == 0 ? "chat" : name.Trim();
        }
    }
}
