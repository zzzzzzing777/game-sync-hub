using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace GameSyncHub.Core
{
    /// <summary>
    /// The few "show something in Windows" actions of the app. Every method
    /// accepts exactly one kind of input and checks it before the shell is
    /// involved: an existing directory, this app's own loopback URL, or a
    /// fixed settings page. Nothing else can be launched through here.
    /// </summary>
    public static class Shell
    {
        private static readonly Regex LoopbackUrlRegex = new Regex(@"^http://127\.0\.0\.1:\d{1,5}/$", RegexOptions.CultureInvariant);
        private const string BluetoothSettingsPage = "ms-settings:bluetooth";

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHELLEXECUTEINFO
        {
            public int cbSize;
            public uint fMask;
            public IntPtr hwnd;
            public string lpVerb;
            public string lpFile;
            public string lpParameters;
            public string lpDirectory;
            public int nShow;
            public IntPtr hInstApp;
            public IntPtr lpIDList;
            public string lpClass;
            public IntPtr hkeyClass;
            public uint dwHotKey;
            public IntPtr hIconOrMonitor;
            public IntPtr hProcess;
        }

        private const uint SEE_MASK_NOASYNC = 0x00000100;
        private const uint SEE_MASK_FLAG_NO_UI = 0x00000400;
        private const int SW_SHOW = 5;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShellExecuteExW(ref SHELLEXECUTEINFO info);

        /// <summary>Opens an existing folder in File Explorer.</summary>
        public static void OpenDirectory(string path)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentNullException(nameof(path));
            string full = Path.GetFullPath(path);
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException(full);
            OpenWithShell(full);
        }

        /// <summary>Opens http://127.0.0.1:&lt;port&gt;/ (the bundled Syncthing admin page) in the default browser.</summary>
        public static void OpenLoopbackUrl(string url)
        {
            if (url == null || !LoopbackUrlRegex.IsMatch(url))
            {
                throw new FormatException("Only this app's own loopback address can be opened.");
            }
            OpenWithShell(url);
        }

        /// <summary>Opens the Windows Bluetooth settings page.</summary>
        public static void OpenBluetoothSettings()
        {
            OpenWithShell(BluetoothSettingsPage);
        }

        private static void OpenWithShell(string target)
        {
            SHELLEXECUTEINFO info = new SHELLEXECUTEINFO
            {
                cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO)),
                fMask = SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI,
                lpVerb = "open",
                lpFile = target,
                nShow = SW_SHOW,
            };
            if (!ShellExecuteExW(ref info))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
    }
}
