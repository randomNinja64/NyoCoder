using System.ComponentModel;

namespace NyoCoder
{
    /// <summary>
    /// One row in the history panel: a saved chat, an open one, or both.
    /// </summary>
    public sealed class HistoryChat : INotifyPropertyChanged
    {
        private bool _isCurrent;

        internal HistoryChat(string title, string path, ChatSession session)
        {
            Title = title;
            Path = path;
            Session = session;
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
                PropertyChangedEventHandler handler = PropertyChanged;
                if (handler != null)
                    handler(this, new PropertyChangedEventArgs("IsCurrent"));
            }
        }

        // What UI Automation (screen readers) reads for a list item.
        public override string ToString()
        {
            return Title;
        }
    }
}
