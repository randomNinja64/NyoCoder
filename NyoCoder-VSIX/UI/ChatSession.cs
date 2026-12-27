using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows.Threading;

namespace NyoCoder
{
    /// <summary>
    /// One chat: its client and conversation, its turns as shown, its token counts, its
    /// prompts and conversation loop, and the file it saves to. The tool window shows one
    /// chat at a time; output goes into the chat's own turns whether it's shown or not.
    /// </summary>
    internal sealed class ChatSession
    {
        private readonly Dispatcher _dispatcher;
        private readonly Func<ChatTurn> _createTurn;
        private readonly ChatContext _context = new ChatContext();
        private readonly ObservableCollection<ChatTurn> _turns = new ObservableCollection<ChatTurn>();
        private readonly TokenTracker _tokens;

        // The turn output goes into, or null between blocks.
        private ChatTurn _currentTurn;

        // Streamed chunks waiting for the next UI flush. Guarded by _pendingLock.
        private readonly object _pendingLock = new object();
        private List<string> _pendingChunks = new List<string>();
        private bool _flushScheduled;

        /// <param name="createTurn">Makes an empty turn sized for the chat pane. UI thread.</param>
        public ChatSession(Dispatcher dispatcher, Func<ChatTurn> createTurn)
        {
            _dispatcher = dispatcher;
            _createTurn = createTurn;
            _tokens = new TokenTracker(dispatcher, () => Client != null ? Client.SentOverheadChars : 0);
        }

        /// <summary>Its Stop, background jobs, plan and prompts, as tools reach them; and whether it's running.</summary>
        public ChatContext Context
        {
            get { return _context; }
        }

        public ObservableCollection<ChatTurn> Turns
        {
            get { return _turns; }
        }

        public TokenTracker Tokens
        {
            get { return _tokens; }
        }

        public InteractionManager InteractionManager { get; set; }

        public MessageDispatcher MessageDispatcher { get; set; }

        /// <summary>The chat's client, or null for a new chat before its first message.</summary>
        public LLMClient Client
        {
            get { return _client; }
            set
            {
                _client = value;
                if (value != null) value.ImageReceived = AppendImage;
            }
        }
        private LLMClient _client;

        /// <summary>True while a reply runs, or a load or reset is in progress.</summary>
        public bool IsRunning
        {
            get { return _context.IsRunning; }
        }

        /// <summary>True once a message has been sent, or a saved chat loaded.</summary>
        public bool HasConversation
        {
            get { return Client != null && Client.Conversation != null && Client.Conversation.Count > 0; }
        }

        /// <summary>A message was sent (or a saved chat loaded): the chat is no longer blank.</summary>
        public bool Used { get; set; }

        /// <summary>A new chat nothing has been sent to: not listed in the history panel, and New Chat reuses it.</summary>
        public bool IsBlank
        {
            get { return !Used && ChatPath == null; }
        }

        /// <summary>The chat's mode: shown in the mode selector while the chat is shown.</summary>
        public string Mode { get; set; }

        /// <summary>What was typed in the input while another chat was shown.</summary>
        public string Draft { get; set; }

        /// <summary>The image attached to the next message (base64), or null.</summary>
        public string AttachedImage { get; set; }
        public string AttachedImageMime { get; set; }

        /// <summary>The attach button's tooltip for <see cref="AttachedImage"/>.</summary>
        public string AttachedImageTip { get; set; }

        /// <summary>The step counter is up: a plan has unfinished steps, and the turn hasn't hidden it.</summary>
        public bool ShowSteps { get; set; }

        /// <summary>A reply finished while another chat was shown; cleared when this one is.</summary>
        public bool HasUnseenReply { get; set; }

        /// <summary>When the chat was last shown: past the open-chat limit, the least recent idle one is closed first.</summary>
        public DateTime LastShown { get; set; }

        /// <summary>Options were saved while the chat was busy: its client is remade from them once the run is over.</summary>
        public bool ReloadPending { get; set; }

        /// <summary>Waiting for the user: an approval, a question or a plan review.</summary>
        public bool IsWaiting
        {
            get { return InteractionManager != null && InteractionManager.HasPrompt; }
        }

        /// <summary>
        /// Replying, waiting for the user, or with background jobs running or results not yet
        /// taken: not closed for the open-chat limit.
        /// </summary>
        public bool IsBusy
        {
            get { return IsRunning || IsWaiting || _context.Jobs.HasRunning || _context.Jobs.HasFinished; }
        }

        // ── The saved file ────────────────────────────────────────────

        private string _chatPath;
        private IDisposable _claim;

        /// <summary>
        /// The file the chat saves to, or null for a new chat that hasn't been saved yet.
        /// Claimed while it is this open chat's, so pruning leaves it alone (see ChatHistory.Claim).
        /// </summary>
        public string ChatPath
        {
            get { return _chatPath; }
            set
            {
                if (string.Equals(_chatPath, value, StringComparison.OrdinalIgnoreCase))
                    return;
                ReleaseClaim();
                _chatPath = value;
                if (value != null)
                {
                    try { _claim = ChatHistory.Claim(value); }
                    catch (Exception) { }   // Unclaimed only risks pruning: never fatal.
                }
            }
        }

        private void ReleaseClaim()
        {
            if (_claim != null)
                _claim.Dispose();
            _claim = null;
        }

        public string Title { get; set; }

        public string Workspace { get; set; }

        /// <summary>The mode last saved, so a mode change saves only when it differs.</summary>
        public string SavedMode { get; set; }

        // Set when the chat is closed while a reply is generating: the stopped turn isn't saved.
        public volatile bool DiscardTurn;

        /// <summary>The chat whose model title arrived mid-run; saved once the run is over.</summary>
        public string TitleSavePendingPath { get; set; }

        public void ResetSavedFile()
        {
            ChatPath = null;
            Title = null;
            Workspace = null;
            SavedMode = null;
        }

        // ── Output ────────────────────────────────────────────────────

        /// <summary>Raised on the UI thread after output was added to the turns.</summary>
        public event Action OutputAppended;

        /// <summary>
        /// Appends text to the chat. All chat output must use this method. Chunks are
        /// coalesced and flushed at Background priority so a fast stream cannot starve
        /// input: one flush (and one layout pass) covers every chunk that arrived while
        /// the UI thread was busy.
        /// </summary>
        public void AppendText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return;

            lock (_pendingLock)
            {
                _pendingChunks.Add(text);
                if (_flushScheduled)
                    return;
                _flushScheduled = true;
            }

            EditorService.BeginInvokeOnUIThread(FlushPendingText, _dispatcher, DispatcherPriority.Background);
        }

        public void AppendLine(string text)
        {
            AppendText(text + Environment.NewLine);
        }

        /// <summary>Writes all queued chunks to the current turn. UI thread.</summary>
        public void FlushPendingText()
        {
            List<string> chunks;
            lock (_pendingLock)
            {
                _flushScheduled = false;
                if (_pendingChunks.Count == 0)
                    return;
                chunks = _pendingChunks;
                _pendingChunks = new List<string>();
            }

            // The tracker matches thinking markers by exact chunk, so feed it chunk by chunk.
            foreach (string chunk in chunks)
                _tokens.OnTextAppended(chunk);

            if (_currentTurn == null)
                _currentTurn = AddTurn();

            _currentTurn.AppendText(string.Concat(chunks.ToArray()));

            Action handler = OutputAppended;
            if (handler != null)
                handler();
        }

        /// <summary>Ends the current turn so the next write opens a fresh one.</summary>
        public void StartOutputBlock()
        {
            EditorService.InvokeOnUIThread(StartOutputBlockInternal, _dispatcher);
        }

        private void StartOutputBlockInternal()
        {
            FlushPendingText();

            if (_currentTurn == null)
                return;

            _currentTurn.Complete();
            _currentTurn = null;
        }

        /// <summary>
        /// Post-processes each turn's document to render Markdown formatting.
        /// Called after each assistant generation turn completes.
        /// </summary>
        public void ApplyMarkdown()
        {
            if (!ConfigHandler.GetMarkdownParsing() && !ConfigHandler.GetMermaidDiagrams())
                return;

            EditorService.InvokeOnUIThread(() =>
            {
                FlushPendingText();
                foreach (ChatTurn turn in _turns)
                    turn.ProcessMarkdown();
            }, _dispatcher);
        }

        /// <summary>Adds a finished turn holding <paramref name="text"/> (a replayed message, the welcome). UI thread.</summary>
        public void AddCompletedTurn(string text)
        {
            ChatTurn turn = AddTurn();
            turn.AppendText(text);
            turn.Complete();
        }

        internal void AppendImage(string base64)
        {
            if (string.IsNullOrEmpty(base64)) return;
            EditorService.InvokeOnUIThread(() =>
            {
                StartOutputBlockInternal();
                ChatTurn turn = AddTurn();
                turn.SetImage(base64);
                turn.Complete();
                Action handler = OutputAppended;
                if (handler != null) handler();
            }, _dispatcher);
        }

        private ChatTurn AddTurn()
        {
            ChatTurn turn = _createTurn();
            _turns.Add(turn);
            return turn;
        }

        /// <summary>
        /// Empties the chat: its turns, token counts, saved file, background jobs and plan.
        /// The client is the caller's. UI thread.
        /// </summary>
        public void Clear()
        {
            lock (_pendingLock)
                _pendingChunks.Clear();
            StartOutputBlockInternal();
            _turns.Clear();
            _currentTurn = null;
            _tokens.Reset();
            ResetSavedFile();
            _context.Jobs.Reset();
            _context.Planner.Reset();
            ShowSteps = false;
        }

        /// <summary>
        /// The chat is closed: a reply in progress stops and isn't saved, a prompt is
        /// answered Stop, and background jobs are killed. UI thread.
        /// </summary>
        public void Close()
        {
            DiscardTurn = true;
            _context.Stop.Request();
            if (InteractionManager != null)
                InteractionManager.CancelPending();
            _context.Jobs.Dispose();
            McpTools.Close(_context);
            ReleaseClaim();
        }
    }
}
