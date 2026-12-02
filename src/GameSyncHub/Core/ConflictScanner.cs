using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace GameSyncHub.Core
{
    /// <summary>
    /// Counts the conflict copies Syncthing creates when two people change
    /// the same file at the same time (".sync-conflict-..." in the name).
    /// Works directly on the folder so it also sees files that are still
    /// arriving; bounded by a time budget to stay cheap on large projects.
    /// </summary>
    public static class ConflictScanner
    {
        public const string ConflictMarker = ".sync-conflict-";
        private static readonly string[] SkippedDirectories = { ".stversions", ".stfolder" };

        public static int Scan(string root, int maxSamples, TimeSpan budget, out List<string> samples)
        {
            samples = new List<string>();
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return 0;

            Stopwatch watch = Stopwatch.StartNew();
            int count = 0;
            string prefix = root.TrimEnd('\\') + "\\";
            Stack<string> pending = new Stack<string>();
            pending.Push(root);

            while (pending.Count > 0 && watch.Elapsed < budget)
            {
                string directory = pending.Pop();
                IEnumerator<string> entries;
                try { entries = Directory.EnumerateFileSystemEntries(directory).GetEnumerator(); }
                catch { continue; }
                using (entries)
                {
                    while (entries.MoveNext() && watch.Elapsed < budget)
                    {
                        string entry = entries.Current;
                        string name = Path.GetFileName(entry);
                        if (Array.IndexOf(SkippedDirectories, name) >= 0) continue;
                        bool isDirectory;
                        try { isDirectory = (File.GetAttributes(entry) & FileAttributes.Directory) != 0; }
                        catch { continue; }
                        if (isDirectory)
                        {
                            pending.Push(entry);
                        }
                        else if (name.IndexOf(ConflictMarker, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            count++;
                            if (samples.Count < maxSamples)
                            {
                                string relative = entry.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? entry.Substring(prefix.Length) : entry;
                                samples.Add(relative);
                            }
                        }
                    }
                }
            }
            return count;
        }
    }
}
