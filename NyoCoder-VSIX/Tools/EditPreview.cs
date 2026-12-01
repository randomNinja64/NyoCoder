using System;
using System.IO;
using System.Text;

namespace NyoCoder
{
    /// <summary>
    /// A proposed file edit waiting for approval, as shown in the editor: the file opened at
    /// the change, its text with the change marked (removed lines kept, highlighted). It is in
    /// the editor only while its chat is shown: the chat's prompt shows it (<see cref="Show"/>)
    /// and puts the file back when another chat is shown (<see cref="Hide"/>). A new file's
    /// is only the file, opened. All members run on the UI thread.
    /// </summary>
    internal sealed class EditPreview
    {
        private const int InlinePreviewMaxChars = 4000000;

        private readonly string _filePath;
        private readonly SearchReplaceTool.ApplyResult _preview;
        private readonly string _restoreContent;

        // The editor's text the preview replaced, put back exactly by Hide; null if unknown.
        private string _replaced;

        public EditPreview(string filePath, SearchReplaceTool.ApplyResult preview, string restoreContent)
        {
            _filePath = filePath;
            _preview = preview;
            _restoreContent = restoreContent ?? string.Empty;
        }

        /// <summary>A new file written ahead of approval: shown by opening it.</summary>
        public static EditPreview ForNewFile(string filePath)
        {
            return new EditPreview(filePath, null, null);
        }

        /// <summary>The preview is in the editor now.</summary>
        public bool IsShown { get; private set; }

        /// <summary>The file changed after the edit was proposed: the edit no longer applies.</summary>
        public bool IsStale { get; private set; }

        /// <summary>
        /// Puts the preview in the editor, if the file is open there and not too large. False
        /// when the file changed since the edit was proposed (<see cref="IsStale"/>).
        /// </summary>
        public bool Show()
        {
            if (IsShown)
                return true;
            if (string.IsNullOrEmpty(_filePath))
                return true;

            EditorService.TryOpenFileInVisualStudio(_filePath);
            if (_preview == null)
                return true;   // A new file: opening it is all there is to show.

            string current;
            if (Changed(out current))
            {
                IsStale = true;
                return false;
            }

            string original = _preview.OriginalContent ?? string.Empty;
            string updated = _preview.NewContent ?? string.Empty;
            if (original.Length + updated.Length >= InlinePreviewMaxChars)
            {
                ScrollToChange();
                return true;   // Approved by the diff in the chat alone.
            }

            SearchReplaceTool.InlinePreview inline = SearchReplaceTool.BuildInlinePreview(_preview);
            if (!EditorService.TrySetOpenDocumentContent(_filePath, inline.Content, false))
                return true;
            _replaced = current;

            if (inline.Spans.Count > 0)
                ToolHandler.RaiseDiffChangesPreview(_filePath, inline.Spans);
            IsShown = true;
            ScrollToChange();
            return true;
        }

        /// <summary>Takes the preview out of the editor, putting the file's text back.</summary>
        public void Hide()
        {
            if (!IsShown)
                return;
            ToolHandler.RaiseDiffPreviewCleared(_filePath);
            EditorService.TrySetOpenDocumentContent(_filePath, _replaced ?? _restoreContent, false);
            IsShown = false;
        }

        /// <summary>
        /// Approved: the highlights go, and the preview is no longer this object's to take back
        /// (the caller applies the edit over it).
        /// </summary>
        public void Release()
        {
            if (IsShown)
                ToolHandler.RaiseDiffPreviewCleared(_filePath);
        }

        // Nothing ahead of the first change differs in the preview, so its offset holds there too.
        private void ScrollToChange()
        {
            if (_preview.Changes.Count > 0)
                EditorService.TryScrollToOffset(_filePath, _preview.OriginalContent, _preview.Changes[0].OriginalIndex);
        }

        // The file's text (open document, else disk) is no longer what the edit was made from.
        // <paramref name="openText"/> is the open document's text, or null when it isn't open.
        private bool Changed(out string openText)
        {
            string current;
            if (EditorService.TryReadOpenDocument(_filePath, out current) && current != null)
                openText = current;
            else
            {
                openText = null;
                if (!File.Exists(_filePath))
                    return false;   // A file still to be created has nothing to compare.
                try
                {
                    Encoding ignored;
                    current = TextNormalization.ReadDetectingEncoding(_filePath, out ignored);
                }
                catch (Exception)
                {
                    return false;   // Can't tell: let the edit's own apply decide.
                }
            }

            string original = TextNormalization.NormalizeLineEndings(_preview.OriginalContent ?? string.Empty);
            return !string.Equals(TextNormalization.NormalizeLineEndings(current), original, StringComparison.Ordinal);
        }
    }
}
