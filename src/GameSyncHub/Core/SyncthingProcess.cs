using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace GameSyncHub.Core
{
    public sealed class SyncthingStartOptions
    {
        public string ExePath;
        public string Home;
        public string GuiAddress;
        public string ApiKey;
    }

    /// <summary>
    /// Owns the bundled syncthing.exe child process. The child is placed in a
    /// job object with "kill on close" so it can never outlive this process,
    /// and its console output is kept in a small ring for troubleshooting.
    /// </summary>
    public sealed class SyncthingProcess : IDisposable
    {
        private const int TailLines = 200;
        private readonly HubLog _log;
        private readonly object _gate = new object();
        private readonly Queue<string> _output = new Queue<string>();
        private Process _process;
        private NativeJob _job;
        private bool _disposed;

        public SyncthingProcess(HubLog log)
        {
            _log = log ?? throw new ArgumentNullException(nameof(log));
        }

        public event Action<int> Exited;

        public bool IsRunning
        {
            get { var p = _process; return p != null && !p.HasExited; }
        }

        public int? ExitCode
        {
            get { var p = _process; return p != null && p.HasExited ? p.ExitCode : (int?)null; }
        }

        public string OutputTail
        {
            get { lock (_gate) return string.Join(Environment.NewLine, _output); }
        }

        public void Start(SyncthingStartOptions options)
        {
            if (IsRunning) throw new InvalidOperationException("Syncthing is already running.");
            List<string> arguments = new List<string>
            {
                "serve",
                "--home=" + options.Home,
                "--gui-address=" + options.GuiAddress,
                "--gui-apikey=" + options.ApiKey,
                "--no-browser",
                "--no-restart",     // this app decides about restarts
                "--no-upgrade",     // the bundled build is pinned
                "--no-console",
                "--log-file=default",
            };
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = options.ExePath,
                Arguments = ProcessRunner.Join(arguments),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                WorkingDirectory = options.Home,
            };
            psi.EnvironmentVariables["STVERSIONEXTRA"] = "GameSyncHub";
            psi.EnvironmentVariables["STNOUPGRADE"] = "true";

            Process process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.OutputDataReceived += (s, e) => Capture(e.Data);
            process.ErrorDataReceived += (s, e) => Capture(e.Data);
            process.Exited += (s, e) =>
            {
                int code;
                try { code = process.ExitCode; } catch { code = -1; }
                Exited?.Invoke(code);
            };

            lock (_gate) _output.Clear();
            try
            {
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                _process = process;
                _job = NativeJob.Attach(process); // may be null if job objects are unavailable; not fatal
            }
            catch
            {
                // Never leave a half-started child behind.
                try { if (!process.HasExited) process.Kill(); } catch { /* ignore */ }
                process.Dispose();
                throw;
            }
        }

        private void Capture(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            lock (_gate)
            {
                _output.Enqueue(line);
                while (_output.Count > TailLines) _output.Dequeue();
            }
        }

        private const int GenerateTimeoutMs = 60000;

        /// <summary>Creates the keys and config for a fresh home directory (the instance must not be running).</summary>
        public static string Generate(string exePath, string home, string guiUser, string guiPassword)
        {
            if (!GuiUserRegex.IsMatch(guiUser ?? ""))
            {
                return "管理页用户名只能由字母、数字和 _ . - 组成，长度 1 到 32。";
            }
            if (ContainsUnsafeCharacters(home))
            {
                return "数据目录的路径含有不能用于命令行的字符（引号或控制字符）。";
            }
            // The password goes through stdin, never through the command line.
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = ProcessRunner.Join(new[] { "generate", "--home=" + home, "--gui-user=" + guiUser, "--gui-password=-" }),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            };
            StringBuilder output = new StringBuilder();
            using (Process process = new Process { StartInfo = psi })
            {
                process.OutputDataReceived += (s, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                process.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                try
                {
                    process.StandardInput.Write(guiPassword ?? "");
                    process.StandardInput.Close();
                }
                catch { /* the child may not read stdin */ }
                if (!process.WaitForExit(GenerateTimeoutMs))
                {
                    try { process.Kill(); } catch { /* ignore */ }
                    return "初始化同步内核配置超时。";
                }
                if (process.ExitCode != 0)
                {
                    string text;
                    lock (output) text = output.ToString().Trim();
                    return "初始化同步内核配置失败：\n" + LastLines(text, 5);
                }
            }
            return null;
        }

        private static readonly Regex GuiUserRegex = new Regex(@"^[A-Za-z0-9_.-]{1,32}$", RegexOptions.CultureInvariant);

        internal static bool ContainsUnsafeCharacters(string value)
        {
            if (value == null) return true;
            if (value.IndexOf('"') >= 0) return true;
            foreach (char c in value)
            {
                if (char.IsControl(c)) return true;
            }
            return false;
        }

        internal static string LastLines(string text, int count)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string[] lines = text.Replace("\r\n", "\n").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int start = Math.Max(0, lines.Length - count);
            return string.Join("\n", lines.Skip(start).ToArray());
        }

        /// <summary>Stops the process if it is running. Returns true when it had to be killed.</summary>
        public bool Stop(int gracefulWaitMs)
        {
            Process process = _process;
            if (process == null || process.HasExited) return false;
            try { process.StandardInput.Close(); } catch { /* ignore */ }
            if (process.WaitForExit(gracefulWaitMs)) return false;
            try { process.Kill(); } catch { /* already gone */ }
            process.WaitForExit(5000);
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop(0);
            _job?.Dispose();
            _job = null;
            Process process = _process;
            _process = null;
            try { process?.Dispose(); } catch { /* ignore */ }
        }
    }

    /// <summary>Kill-on-close job object; children die together with this process.</summary>
    internal sealed class NativeJob : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfoCounters;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr jobAttributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        private IntPtr _handle;

        private NativeJob(IntPtr handle) => _handle = handle;

        public static NativeJob Attach(Process process)
        {
            try
            {
                if (Environment.OSVersion.Platform != PlatformID.Win32NT) return null;
                IntPtr handle = CreateJobObject(IntPtr.Zero, null);
                if (handle == IntPtr.Zero) return null;
                JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                int size = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
                NativeJob job = new NativeJob(handle);
                if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ref info, size) ||
                    !AssignProcessToJobObject(handle, process.Handle))
                {
                    job.Dispose();
                    return null;
                }
                return job;
            }
            catch
            {
                // Job objects are a safety net, not a requirement: without one the
                // child is still stopped by Stop()/Dispose() and the REST shutdown.
                return null;
            }
        }

        public void Dispose()
        {
            if (_handle == IntPtr.Zero) return;
            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }
}
