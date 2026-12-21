using System;
using System.Collections.Generic;
using System.IO;

namespace NyoCoder
{
    /// <summary>
    /// AGENTS.md (else CLAUDE.md) from the solution folder, or the active document's folder,
    /// up to the drive root. Outermost first, so the nearest file comes last.
    /// </summary>
    internal static class ProjectInstructions
    {
        private static readonly string[] FileNames = { "AGENTS.md", "CLAUDE.md" };

        public static string Load()
        {
            try
            {
                string start = GetStartFolder();
                if (start == null)
                    return string.Empty;

                // Nearest first, so the cap cuts outer files first.
                var found = new List<KeyValuePair<string, string>>();
                for (string dir = start; !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
                {
                    foreach (string name in FileNames)
                    {
                        string path = Path.Combine(dir, name);
                        if (!File.Exists(path))
                            continue;
                        string text = TryRead(path).Trim();
                        if (text.Length > 0)
                            found.Add(new KeyValuePair<string, string>(path, text));
                        break;
                    }
                }

                int? window = ConfigHandler.ContextWindowSize;
                int remaining = window > 0 ? window.Value / 2 * ContextEngine.CharsPerToken : 50000;
                var sections = new List<string>();
                foreach (KeyValuePair<string, string> file in found)
                {
                    string header = "-- " + file.Key + " --\n\n";
                    if (remaining <= header.Length)
                        break;
                    string text = Cut(file.Value, remaining - header.Length);
                    sections.Insert(0, header + text);
                    remaining -= header.Length + text.Length;
                }
                return string.Join("\n\n", sections.ToArray());
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string GetStartFolder()
        {
            string key, root;
            if (!CodebaseIndex.ResolveWorkspace(out key, out root))
                return null;

            // key == root: no solution or document, just the current directory.
            if (string.Equals(key, root, StringComparison.OrdinalIgnoreCase))
                return null;

            // Open Folder mode may give the folder itself.
            string start = Path.GetFullPath(Directory.Exists(key) ? key : root);
            return start.Length > 3 ? start.TrimEnd('\\', '/') : start;
        }

        /// <summary>At most <paramref name="max"/> characters, cut at a line break.</summary>
        private static string Cut(string text, int max)
        {
            const string Marker = "\n[truncated]";
            if (text.Length <= max)
                return text;
            int keep = Math.Max(0, max - Marker.Length);
            int lineEnd = text.LastIndexOf('\n', Math.Max(0, keep - 1));
            if (lineEnd > 0)
                keep = lineEnd;
            return text.Substring(0, keep).TrimEnd() + Marker;
        }

        private static string TryRead(string path)
        {
            try { return File.ReadAllText(path); }
            catch { return string.Empty; }   // Locked or unreadable.
        }
    }
}
