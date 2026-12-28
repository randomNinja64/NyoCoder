using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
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

        // The input bar's mode as last set: the shown chat is generating a reply.
        private bool _inputBarGenerating;

        /// <summary>
        /// Switches the input bar between idle and generation modes. A prompt waiting in
        /// the shown chat takes the input bar's place.
        /// </summary>
        private void SetInputBarGenerationMode(bool generating)
        {
            EditorService.InvokeOnUIThread(() =>
            {
                _inputBarGenerating = generating;
                InputBar.Visibility = _session.InteractionManager.HasPrompt ? Visibility.Collapsed : Visibility.Visible;
                InputBox.ToolTip = generating ? SteerInputTooltip : null;
                ModeSelector.IsEnabled = !generating;
                AttachImageButton.IsEnabled = !generating;
                UpdateSendButton();

                InputBox.Focus();
            }, Dispatcher);
        }

        /// <summary>
        /// Send when idle; while generating, Steer with text typed and Stop without. UI thread.
        /// </summary>
        private void UpdateSendButton()
        {
            if (!_inputBarGenerating)
            {
                InputSendButton.Content = "Send";
                InputSendButton.ToolTip = null;
            }
            else if (HasInputText())
            {
                InputSendButton.Content = "Steer";
                InputSendButton.ToolTip = SteerInputTooltip;
            }
            else
            {
                InputSendButton.Content = "Stop";
                InputSendButton.ToolTip = StopGenerationTooltip;
            }
        }

        private bool HasInputText()
        {
            return !TextNormalization.IsNullOrWhiteSpace(InputBox.Text);
        }

        // Steer and Stop swap as text comes and goes.
        private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_session != null)
                UpdateSendButton();
        }

        /// <summary>
        /// Handles the Send / Steer / Stop button click.
        /// </summary>
        private void InputSendButton_Click(object sender, RoutedEventArgs e)
        {
            // Stop while generating with nothing typed. Enter never stops: only the button does.
            if (_session.IsRunning && !HasInputText())
            {
                _session.Context.Stop.Request();
                return;
            }

            SubmitInputMessage();
        }

        /// <summary>
        /// Handles the New Chat button click: shows a new chat; the others, including one
        /// generating, keep running.
        /// </summary>
        private void NewChatButton_Click(object sender, RoutedEventArgs e)
        {
            NewChat();
        }

        /// <summary>
        /// The Ask NyoCoder command: a new chat (the others keep running), ready to type in. UI thread.
        /// </summary>
        public void StartFreshChat()
        {
            NewChat();
            InputBox.Focus();
        }

        /// <summary>
        /// Handles the Attach Image toggle button checked event.
        /// </summary>
        private void AttachImageButton_Checked(object sender, RoutedEventArgs e)
        {
            if (_showingSession)
                return;   // The chat shown already has its image.

            Microsoft.Win32.OpenFileDialog openFileDialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Image Files|*.png;*.jpg;*.jpeg;*.gif",
                Title = "Select an image to attach"
            };

            if (openFileDialog.ShowDialog() == true)
            {
                try
                {
                    string imagePath = openFileDialog.FileName;
                    
                    string mime;
                    string error = null;
                    string image = ImageEncoder.ReadFile(imagePath, out mime, ref error);
                    if (image == null) throw new InvalidDataException(error);
                    _session.AttachedImage = image;
                    _session.AttachedImageMime = mime;

                    // Update tooltip to show image is attached
                    _session.AttachedImageTip = "Image attached: " + Path.GetFileName(imagePath);
                    AttachImageButton.ToolTip = _session.AttachedImageTip;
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
            if (_showingSession)
                return;   // Another chat shown: this one's image stays with it.

            // Clear the attached image
            _session.AttachedImage = null;
            _session.AttachedImageMime = null;
            _session.AttachedImageTip = null;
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
            if (TextNormalization.IsNullOrWhiteSpace(message)
                && (_session.IsRunning || string.IsNullOrEmpty(_session.AttachedImage)))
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
            if (!_sessions.Contains(session) || !session.Context.Jobs.HasFinished || !session.HasConversation)
                return;
            if (!session.Context.TryBeginRun())
                return;
            OnSessionStateChanged(session);

            if (session == _session)
                SetInputBarGenerationMode(true);
            session.Context.Stop.Reset();
            session.MessageDispatcher.RunBackgroundResults(session.Client, session.Mode);
        }

        /// <summary>
        /// Starts a new conversation turn.
        /// </summary>
        private void StartConversation(string message)
        {
            ChatSession session = _session;
            string modeId = session.Mode ?? ModeIds.Agent;
            NyoCoder_VSIXPackage package = NyoCoder_VSIXPackage.Instance;
            LLMClient llmClient = session.Client;

            // Determine if this is a new session (no client or empty conversation)
            bool isNewSession = !session.HasConversation;

            // Check if an AI request is already running
            if (!session.Context.TryBeginRun())
                return;
            OnSessionStateChanged(session);

            // Get attached image before clearing
            string attachedImage = session.AttachedImage;
            string imageMime = session.AttachedImageMime;

            // Clear attached image and reset button (setting IsChecked=false fires AttachImageButton_Unchecked)
            AttachImageButton.IsChecked = false;
            InputBox.Clear();
            SetInputBarGenerationMode(true);

            // For new sessions, validate config, create LLM client, and clear output
            if (isNewSession)
            {
                LLMClient newClient = LLMClient.CreateFromConfig(modeId);
                if (newClient == null)
                {
                    session.Context.EndRun();
                    OnSessionStateChanged(session);
                    ShowInputBar();
                    return;
                }

                llmClient = newClient;
                session.Client = llmClient;
                ClearOutput();
            }
            session.Used = true;
            NameChatFrom(session, message);

            session.StartOutputBlock();
            session.AppendLine("User: " + message);
            session.AppendImage(attachedImage);

            session.Context.Stop.Reset();

            // Save all open files
            try { if (package != null) package.SaveAllOpenFiles(); } catch { }

            var builtMessage = session.MessageDispatcher.BuildUserMessage(message, isNewSession);
            session.MessageDispatcher.RunConversation(builtMessage, attachedImage, imageMime, llmClient, modeId, isNewSession);
        }

    }
}
