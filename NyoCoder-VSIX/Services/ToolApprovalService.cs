using System;

namespace NyoCoder
{
    /// <summary>
    /// Single entry point for tool approval UI during an active AI session. Asks in the chat
    /// whose conversation thread this is (see <see cref="ChatContext"/>); elsewhere there is
    /// no prompt to show.
    /// </summary>
    internal static class ToolApprovalService
    {
        private static Func<string, string, EditPreview, ApprovalResult> Handler
        {
            get
            {
                ChatContext chat = ChatContext.Current;
                return chat != null ? chat.ApprovalHandler : null;
            }
        }

        public static bool IsAvailable
        {
            get { return Handler != null; }
        }

        public static ApprovalResult Request(string toolName, string arguments)
        {
            return Request(toolName, arguments, null);
        }

        /// <summary>
        /// Asks for approval of a file edit, with <paramref name="edit"/> in the editor while
        /// the chat asking is shown.
        /// </summary>
        public static ApprovalResult Request(string toolName, string arguments, EditPreview edit)
        {
            Func<string, string, EditPreview, ApprovalResult> handler = Handler;
            if (handler == null)
                return ApprovalResult.Rejected;
            return handler(toolName, JevGate.PrefixConfidence(arguments), edit);
        }
    }
}
