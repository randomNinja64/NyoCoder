using System;
using System.Text;

namespace NyoCoder
{
    /// <summary>
    /// Shared post-preview approval flow for file-editing tools: inline diff preview,
    /// user approval, restore on reject, apply on approve. The preview is in the editor
    /// only while the chat asking is shown (see <see cref="EditPreview"/>).
    /// </summary>
    internal static class DiffApprovalHelper
    {
        private const string StaleMessage =
            "The file changed after this edit was proposed. No changes applied; read the file again before editing it.";

        internal sealed class Result
        {
            public ApprovalResult Approval;
            public bool ApprovalUiUnavailable;
            public string NotApprovedMessage;
            public bool Applied;
        }

        internal static Result RunAfterPreview(
            string toolName,
            SearchReplaceTool.ApplyResult preview,
            string filePathFallback,
            string restoreContent,
            string applyContent,
            Func<bool> applyFallback)
        {
            string filePath = ResolvePath(preview, filePathFallback);
            var result = new Result
            {
                Approval = ApprovalResult.Rejected,
                NotApprovedMessage = "Rejected by user. No changes applied."
            };

            EditPreview edit = new EditPreview(filePath, preview, restoreContent);
            result.Approval = RequestApproval(toolName, filePath, preview.PreviewDiff, edit, out result.ApprovalUiUnavailable, out result.NotApprovedMessage);

            bool previewShownInline = false;
            EditorService.InvokeOnUIThread(() =>
            {
                if (result.Approval == ApprovalResult.Approved)
                {
                    previewShownInline = edit.IsShown;
                    edit.Release();
                }
                else
                {
                    edit.Hide();
                }
            });

            if (edit.IsStale)
                result.NotApprovedMessage = StaleMessage;
            if (result.Approval != ApprovalResult.Approved)
                return result;

            result.Applied = ApplyApproved(filePath, previewShownInline, applyContent, applyFallback);
            return result;
        }

        private static string ResolvePath(SearchReplaceTool.ApplyResult preview, string filePathFallback)
        {
            if (!string.IsNullOrEmpty(preview.NormalizedFilePath))
                return preview.NormalizedFilePath;
            return EditorService.NormalizeFilePath(filePathFallback) ?? filePathFallback;
        }

        private static ApprovalResult RequestApproval(
            string toolName,
            string filePath,
            string previewDiff,
            EditPreview edit,
            out bool approvalUiUnavailable,
            out string notApprovedMessage)
        {
            approvalUiUnavailable = false;
            notApprovedMessage = "Rejected by user. No changes applied.";

            if (!ToolApprovalService.IsAvailable)
            {
                approvalUiUnavailable = true;
                notApprovedMessage = "Error: Approval UI unavailable. No changes applied.";
                return ApprovalResult.Rejected;
            }

            StringBuilder approvalArgs = new StringBuilder();
            approvalArgs.AppendLine("Apply these changes?");
            approvalArgs.AppendLine("File: " + filePath);
            approvalArgs.AppendLine();
            if (!string.IsNullOrEmpty(previewDiff))
                approvalArgs.Append(previewDiff);

            ApprovalResult approvalResult = ToolApprovalService.Request(toolName, approvalArgs.ToString(), edit);
            if (approvalResult == ApprovalResult.Stopped)
                notApprovedMessage = "Session stopped by user. No changes applied.";
            return approvalResult;
        }

        private static bool ApplyApproved(string filePath, bool previewShownInline, string applyContent, Func<bool> applyFallback)
        {
            bool appliedOk = false;
            if (previewShownInline && !string.IsNullOrEmpty(filePath))
                appliedOk = EditorService.TrySetOpenDocumentContent(filePath, applyContent ?? string.Empty, true);
            if (!appliedOk)
                appliedOk = applyFallback != null && applyFallback();
            return appliedOk;
        }
    }
}
