using System.Collections.Generic;

// Minimal IDE types for the production sources. Tests run with closed documents.
namespace EnvDTE
{
    public enum vsCMElement { vsCMElementNamespace, vsCMElementClass, vsCMElementInterface, vsCMElementProperty, vsCMElementFunction, vsCMElementStruct }
    public class CodeElement { public dynamic Collection; public string Name; public vsCMElement Kind; }
    public class Document { public string FullName; public dynamic ProjectItem, Selection; public object Object(string name) => null; }
    public class Project { public string Kind; public string Name; }
    public class TextDocument { public dynamic StartPoint, EndPoint; }
    public class TextSelection { public dynamic ActivePoint; public string Text; }
}
namespace EnvDTE80 { public class DTE2 { public EnvDTE.Document ActiveDocument, Solution; public List<EnvDTE.Document> Documents; public dynamic ToolWindows; } }

namespace NyoCoder
{
    public enum ApprovalResult { Approved, Rejected, Stopped }
    internal class EditPreview
    {
        public EditPreview(string path, SearchReplaceTool.ApplyResult preview, string restore) { }
        public static EditPreview ForNewFile(string path) => new EditPreview(path, null, null);
        public bool IsStale => false;
        public bool IsShown => false;
        public void Hide() { }
        public void Release() { }
    }
    internal static class OnboardingWizardForm { public static void ShowIfNeeded() => throw new System.NotSupportedException(); }
    internal static class EditorService
    {
        public static EnvDTE80.DTE2 Host;
        public static EnvDTE80.DTE2 GetDte() => Host;
        public static void InvokeOnUIThread(System.Action action) => action();
        public static void TryCloseFileInVisualStudio(string path) { }
        public static bool TryAddFileToProject(string path, out string detail) { detail = ""; return false; }
        public static bool TryRemoveFileFromProject(string path, out string detail) { detail = ""; return false; }
        public static string NormalizeFilePath(string path) => path;
        public static void TryReadOpenDocument(string path, out string text) => text = null;
        public static bool TrySetOpenDocumentContent(string path, string text, bool save) => false;
        public static void TryOpenFileInVisualStudio(string path) => throw new System.NotSupportedException();
        public static void TryScrollToOffset(string path, string text, int offset) => throw new System.NotSupportedException();
    }

}


namespace EnvDTE80
{
    public class ErrorList { public ErrorItems ErrorItems; }
    public class ErrorItems { public int Count; public ErrorItem Item(int i) => null; }
    public enum vsBuildErrorLevel { vsBuildErrorLevelHigh }
    public class ErrorItem { public string Description, FileName; public int Line; public vsBuildErrorLevel ErrorLevel; }
}

// Redirect product profile access to the run's private directory.
internal static class Environment
{
    public enum SpecialFolder { ApplicationData, LocalApplicationData }
    internal static string Root;
    public static string GetFolderPath(SpecialFolder folder) => Root ?? throw new System.InvalidOperationException();
    public static string CurrentDirectory => Root ?? System.Environment.CurrentDirectory;
    public static string MachineName => System.Environment.MachineName;
    public static System.OperatingSystem OSVersion => System.Environment.OSVersion;
    public static string NewLine => System.Environment.NewLine;
    public static int TickCount => System.Environment.TickCount;
    public static string ExpandEnvironmentVariables(string value) => System.Environment.ExpandEnvironmentVariables(value);
}

