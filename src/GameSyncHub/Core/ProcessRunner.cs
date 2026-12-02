using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;

namespace GameSyncHub.Core
{
    public sealed class ProcessResult
    {
        public int ExitCode;
        public string StdOut;
        public string StdErr;
        public bool TimedOut;
    }

    public static class ProcessRunner
    {
        /// <summary>
        /// Quotes one argument by the CommandLineToArgvW rules, which is what
        /// both the .NET and Go runtimes use to split a Windows command line.
        /// </summary>
        public static string Quote(string argument)
        {
            if (argument == null) return "\"\"";
            if (argument.Length > 0 && argument.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return argument;

            StringBuilder sb = new StringBuilder();
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in argument)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                    sb.Append(c);
                }
            }
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        public static string Join(IEnumerable<string> arguments)
        {
            return string.Join(" ", (arguments ?? Enumerable.Empty<string>()).Select(Quote));
        }

        /// <summary>
        /// Runs a program to completion and captures its output. Never throws
        /// for non-zero exit codes; <see cref="TimeoutException"/> and
        /// <see cref="System.ComponentModel.Win32Exception"/> propagate.
        /// </summary>
        public static ProcessResult Run(string fileName, IEnumerable<string> arguments, string stdin, TimeSpan timeout)
        {
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = Join(arguments),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = stdin != null,
            };
            using (Process process = new Process { StartInfo = psi })
            {
                StringBuilder stdout = new StringBuilder();
                StringBuilder stderr = new StringBuilder();
                process.OutputDataReceived += (s, e) => { if (e.Data != null) lock (stdout) stdout.AppendLine(e.Data); };
                process.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (stdin != null)
                {
                    try
                    {
                        process.StandardInput.Write(stdin);
                        process.StandardInput.Close();
                    }
                    catch { /* The child may not read stdin at all. */ }
                }
                if (!process.WaitForExit((int)timeout.TotalMilliseconds))
                {
                    try { process.Kill(); } catch { /* already gone */ }
                    process.WaitForExit(3000);
                    return new ProcessResult { ExitCode = -1, StdOut = stdout.ToString(), StdErr = stderr.ToString(), TimedOut = true };
                }
                process.WaitForExit(2000); // let the async readers drain
                return new ProcessResult { ExitCode = process.ExitCode, StdOut = stdout.ToString(), StdErr = stderr.ToString() };
            }
        }
    }
}
