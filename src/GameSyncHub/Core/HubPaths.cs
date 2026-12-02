using System;
using System.IO;

namespace GameSyncHub.Core
{
    /// <summary>
    /// Where the app lives (read-only, next to the exe) and where it keeps
    /// its own data (writable, per user).
    /// </summary>
    public sealed class HubPaths
    {
        public HubPaths(string appDir, string dataDir)
        {
            AppDir = appDir;
            DataDir = dataDir;
        }

        /// <summary>Directory that contains GameSyncHub.exe.</summary>
        public string AppDir { get; }

        /// <summary>Per-user writable directory (%LOCALAPPDATA%\GameSyncHub).</summary>
        public string DataDir { get; }

        public string SyncthingExe => Path.Combine(AppDir, "runtime", "syncthing.exe");
        public string IgnoreTemplate => Path.Combine(AppDir, "rules", "stignore.txt");
        public string NetworkInitScript => Path.Combine(AppDir, "scripts", "network-init.ps1");
        public string SyncthingHome => Path.Combine(DataDir, "syncthing");
        public string SyncthingConfig => Path.Combine(SyncthingHome, "config.xml");
        public string ConfigFile => Path.Combine(DataDir, "config.json");
        public string HubLogFile => Path.Combine(DataDir, "hub.log");
        public string NetworkInitResultFile => Path.Combine(DataDir, "network-init-result.json");
        /// <summary>Second, tiny Syncthing folder that carries the sync announcements; it is never paused.</summary>
        public string ControlDir => Path.Combine(DataDir, "control");
        /// <summary>Control files are written here first and then moved into place, never partially visible.</summary>
        public string ControlTempDir => Path.Combine(DataDir, "control-tmp");

        public static HubPaths CreateDefault()
        {
            string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameSyncHub");
            return new HubPaths(AppDomain.CurrentDomain.BaseDirectory, data);
        }
    }
}
