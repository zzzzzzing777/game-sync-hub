using System;
using System.Collections.Generic;
using System.IO;

namespace GameSyncHub.Core
{
    /// <summary>
    /// Loads rules\stignore.txt. Syncthing decides by the first matching
    /// line, so the order in the template is part of its meaning.
    /// </summary>
    public static class IgnoreRules
    {
        /// <summary>Used only when the template file is missing, so the product still keeps engine caches out of the sync.</summary>
        public static readonly string[] FallbackLines =
        {
            "// GameSyncHub 默认排除规则（模板文件 rules/stignore.txt 缺失时使用）",
            "(?d)Thumbs.db",
            "(?d)desktop.ini",
            "(?d)*.tmp",
            "(?d)*.swp",
            "(?d)~$*",
            "(?d).godot",
            "(?d).import",
            "(?d)/Intermediate",
            "(?d)/Saved",
            "(?d)/DerivedDataCache",
            "(?d)/Binaries/*",
            "!Plugins/*/Binaries/ThirdParty",
            "(?d)Plugins/*/Intermediate",
            "(?d)Plugins/*/Binaries/*",
        };

        public static string[] LoadTemplate(string path)
        {
            if (!File.Exists(path)) return (string[])FallbackLines.Clone();
            try
            {
                List<string> lines = new List<string>();
                foreach (string raw in File.ReadAllLines(path, System.Text.Encoding.UTF8))
                {
                    string line = raw.TrimEnd('\r');
                    if (line.Length > 0 && line[0] == '\uFEFF') line = line.Substring(1);
                    lines.Add(line);
                }
                return lines.ToArray();
            }
            catch
            {
                return (string[])FallbackLines.Clone();
            }
        }

        /// <summary>Normalises editor text into the lines Syncthing stores.</summary>
        public static string[] FromText(string text)
        {
            if (text == null) return new string[0];
            return text.Replace("\r\n", "\n").Replace("\r", "\n").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
        }
    }
}
