using System.ComponentModel;

namespace NyoCoder
{
    /// <summary>
    /// One row in the history panel: a saved chat, an open one, or both. An open chat's row
    /// shows its state: a blinking dot while it replies, [!] and bold while it waits for the
    /// user (an approval, a question, a plan review), and bold when a reply came in unseen.
    /// </summary>
    public sealed class HistoryChat : INotifyPropertyChanged
    {
        private bool _isCurrent;
        private readonly bool _unseenSaved;

        /// <param name="unseenSaved">
        /// Not open, but a reply came in unseen before the chat was closed.
        /// </param>
        internal HistoryChat(string title, string path, ChatSession session, bool unseenSaved)
        {
            Title = title;
            Path = path;
            Session = session;
            _unseenSaved = unseenSaved;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public string Title { get; private set; }

        /// <summary>The saved file, or null for an open chat not saved yet.</summary>
        public string Path { get; private set; }

        /// <summary>The open chat, or null when it is only saved.</summary>
        internal ChatSession Session { get; private set; }

        /// <summary>The chat the window shows; highlighted whatever is selected or focused.</summary>
        public bool IsCurrent
        {
            get { return _isCurrent; }
            set
            {
                if (_isCurrent == value)
                    return;
                _isCurrent = value;
                Changed("IsCurrent");
            }
        }

        /// <summary>The chat waits for the user (approval, question, plan review): [!] before the title.</summary>
        public bool NeedsApproval
        {
            get { return Session != null && Session.InteractionManager.HasPrompt; }
        }

        /// <summary>Replying (and not waiting for the user): a blinking dot before the title.</summary>
        public bool IsReplying
        {
            get { return Session != null && Session.IsRunning && !NeedsApproval; }
        }

        /// <summary>A reply came in while another chat was shown.</summary>
        private bool HasUnseenReply
        {
            get { return Session != null ? Session.HasUnseenReply : _unseenSaved; }
        }

        /// <summary>Waiting for the user, or a reply came in unseen.</summary>
        public bool IsBold
        {
            get { return NeedsApproval || HasUnseenReply; }
        }

        /// <summary>The row's state in words, for screen readers: "" when idle.</summary>
        public string Status
        {
            get
            {
                if (NeedsApproval)
                    return "Waiting for you";
                if (IsReplying)
                    return "Replying";
                return HasUnseenReply ? "New reply" : "";
            }
        }

        /// <summary>The open chat's state changed: the row reads it again.</summary>
        public void Refresh()
        {
            Changed("NeedsApproval");
            Changed("IsReplying");
            Changed("IsBold");
            Changed("Status");
        }

        private void Changed(string name)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null)
                handler(this, new PropertyChangedEventArgs(name));
        }

        // What UI Automation (screen readers) reads for a list item.
        public override string ToString()
        {
            return Title;
        }
    }
}
