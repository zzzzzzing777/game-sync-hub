using System;
using System.IO;
using Microsoft.Win32;

namespace GameSyncHub.Core
{
    /// <summary>Starts the app when the user signs in (per-user "Run" key; no administrator needed).</summary>
    public static class AutoStart
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "GameSyncHub";
        private const string ExeName = "GameSyncHub.exe";

        public static bool IsEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
                {
                    return key?.GetValue(ValueName) != null;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Registers this very executable; any other path is refused.</summary>
        public static void Set(bool enabled, string exePath)
        {
            string command = null;
            if (enabled)
            {
                string full = Path.GetFullPath(exePath);
                bool isOurExe = string.Equals(Path.GetFileName(full), ExeName, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(full, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ExeName), StringComparison.OrdinalIgnoreCase)
                                && File.Exists(full);
                if (!isOurExe)
                {
                    throw new ArgumentException("Only this app's own executable can be registered for autostart.", nameof(exePath));
                }
                command = "\"" + full + "\" --minimized";
            }

            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (key == null) return;
                if (enabled)
                {
                    key.SetValue(ValueName, command, RegistryValueKind.String);
                }
                else
                {
                    key.DeleteValue(ValueName, throwOnMissingValue: false);
                }
            }
        }
    }
}
