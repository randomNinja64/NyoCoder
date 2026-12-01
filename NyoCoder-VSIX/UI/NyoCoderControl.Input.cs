using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Input;

namespace NyoCoder
{
    public partial class NyoCoderControl
    {
        /// <summary>
        /// Shows the input bar in idle mode (Send) after generation completes.
        /// </summary>
        public void ShowInputBar()
        {
            SetInputBarGenerationMode(false);
        }

        /// <summary>
        /// Switches the input bar between idle (Send / New Chat) and generation (Steer / Stop) modes.
        /// </summary>
        private void SetInputBarGenerationMode(bool generating)
        {
            EditorService.InvokeOnUIThread(() =>
            {
                InputBar.Visibility = Visibility.Visible;
                InputSendButton.Content = generating ? "Steer" : "Send";
                InputSendButton.ToolTip = generating ? SteerInputTooltip : null;
                InputBox.ToolTip = generating ? SteerInputTooltip : null;
                NewChatButton.Content = generating ? "Stop" : "New Chat";
                NewChatButton.ToolTip = generating ? StopGenerationTooltip : null;
                ModeSelector.IsEnabled = !generating;
                AttachImageButton.IsEnabled = !generating;

                if (!generating)
                {
                    _session.MessageDispatcher.ClearSteerQueue();
                }

                InputBox.Focus();
            }, Dispatcher);
        }

        /// <summary>
        /// Handles the Send / Steer button click.
        /// </summary>
        private void InputSendButton_Click(object sender, RoutedEventArgs e)
        {
            SubmitInputMessage();
        }

        /// <summary>
        /// Handles the New Chat / Stop button click.
        /// While generating, requests a stop; otherwise starts a fresh session.
        /// </summary>
        private void NewChatButton_Click(object sender, RoutedEventArgs e)
        {
            ChatSession session = _session;

            // Stop button while a generation is running
            if (session.IsRunning)
            {
                session.Context.Stop.Request();
                return;
            }

            if (!session.Context.TryBeginRun())
                return;

            LLMClient newClient = LLMClient.CreateFromConfig();
            if (newClient == null)
            {
                session.Context.EndRun();
                return;
            }

            session.Client = newClient;
            ClearOutput();
            InputBox.Clear();
            session.MessageDispatcher.ClearSteerQueue();
            ShowInputBar();
            session.Context.EndRun();
        }

        /// <summary>True while the shown chat is generating a reply (or loading).</summary>
        public bool IsChatRunning
        {
            get { return _session.IsRunning; }
        }

        /// <summary>
        /// The Ask NyoCoder command: a fresh, empty chat with the input bar ready. Does nothing
        /// while a reply is generating. UI thread.
        /// </summary>
        public void StartFreshChat()
        {
            ChatSession session = _session;
            if (!session.Context.TryBeginRun())
                return;

            LLMClient newClient = LLMClient.CreateFromConfig();
            if (newClient != null)
            {
                session.Client = newClient;
                ClearOutput();
                ShowInputBar();
            }
            session.Context.EndRun();
        }

        /// <summary>
        /// Handles the Attach Image toggle button checked event.
        /// </summary>
        private void AttachImageButton_Checked(object sender, RoutedEventArgs e)
        {
            Microsoft.Win32.OpenFileDialog openFileDialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Image files (*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp)|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp|All files (*.*)|*.*",
                Title = "Select an image to attach"
            };

            if (openFileDialog.ShowDialog() == true)
            {
                try
                {
                    string imagePath = openFileDialog.FileName;
                    
                    // Read the image file and convert to base64
                    byte[] imageBytes = File.ReadAllBytes(imagePath);
                    _session.AttachedImage = Convert.ToBase64String(imageBytes);
                    
                    // Update tooltip to show image is attached
                    AttachImageButton.ToolTip = "Image attached: " + Path.GetFileName(imagePath);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(
                        "Error loading image: " + ex.Message,
                        "NyoCoder",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                    // Uncheck the button if there was an error
                    AttachImageButton.IsChecked = false;
                }
            }
            else
            {
                // User cancelled the dialog, uncheck the button
                AttachImageButton.IsChecked = false;
            }
        }

        /// <summary>
        /// Handles the Attach Image toggle button unchecked event.
        /// </summary>
        private void AttachImageButton_Unchecked(object sender, RoutedEventArgs e)
        {
            // Clear the attached image
            _session.AttachedImage = null;
            AttachImageButton.ToolTip = null;
        }

        /// <summary>
        /// Handles the Enter key press in the input box.
        /// </summary>
        private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                    return;

                e.Handled = true;
                SubmitInputMessage();
            }
        }

        /// <summary>
        /// Submits the input box — starts a conversation when idle, queues steer when generating.
        /// </summary>
        private void SubmitInputMessage()
        {
            string message = InputBox.Text.Trim();
            if (TextNormalization.IsNullOrWhiteSpace(message))
                return;

            if (_session.IsRunning)
            {
                _session.MessageDispatcher.QueueSteer(message);
                InputBox.Clear();
                return;
            }

            StartConversation(message);
        }

        /// <summary>
        /// Gives the model background jobs' results that finished while the chat was idle, in
        /// a turn of its own. While a turn runs it takes them itself; results that arrive as it
        /// ends start one here once it's over (OnRunFinished). UI thread.
        /// </summary>
        private void StartBackgroundTurnIfReady(ChatSession session)
        {
            if (!session.Context.Jobs.HasFinished || session.AfterRun != null || !session.HasConversation)
                return;
            if (!session.Context.TryBeginRun())
                return;

            SetInputBarGenerationMode(true);
            session.Context.Stop.Reset();
            session.MessageDispatcher.RunBackgroundResults(session.Client, SelectedModeId());
        }

        /// <summary>
        /// Starts a new conversation turn.
        /// </summary>
        private void StartConversation(string message)
        {
            // Read selected mode from the ComboBox — driven by ModeRegistry.
            string modeId = ModeSelector.SelectedValue as string;
            if (string.IsNullOrEmpty(modeId))
                modeId = ModeIds.Agent;

            ChatSession session = _session;
            NyoCoder_VSIXPackage package = NyoCoder_VSIXPackage.Instance;
            LLMClient llmClient = session.Client;

            // Determine if this is a new session (no client or empty conversation)
            bool isNewSession = !session.HasConversation;

            // Check if an AI request is already running
            if (!session.Context.TryBeginRun())
                return;

            // Get attached image before clearing
            string attachedImage = session.AttachedImage;

            // Clear attached image and reset button (setting IsChecked=false fires AttachImageButton_Unchecked)
            AttachImageButton.IsChecked = false;
            InputBox.Clear();
            SetInputBarGenerationMode(true);

            // For new sessions, validate config, create LLM client, and clear output
            if (isNewSession)
            {
                LLMClient newClient = LLMClient.CreateFromConfig();
                if (newClient == null)
                {
                    session.Context.EndRun();
                    ShowInputBar();
                    return;
                }

                llmClient = newClient;
                session.Client = llmClient;
                ClearOutput();
            }
            NameChatFrom(session, message);

            string userMessageDisplay = message;
            if (!string.IsNullOrEmpty(attachedImage))
                userMessageDisplay += " [Image attached]";

            session.StartOutputBlock();
            session.AppendLine("User: " + userMessageDisplay);

            session.Context.Stop.Reset();

            // Save all open files
            try { if (package != null) package.SaveAllOpenFiles(); } catch { }

            var builtMessage = session.MessageDispatcher.BuildUserMessage(message, isNewSession);
            session.MessageDispatcher.RunConversation(builtMessage, attachedImage, llmClient, modeId, isNewSession);
        }

    }
}
