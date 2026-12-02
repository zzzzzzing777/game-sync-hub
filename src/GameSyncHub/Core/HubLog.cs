using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GameSyncHub.Core
{
    /// <summary>
    /// Minimal thread-safe logger. Appends to a file and keeps the newest
    /// lines in memory so the UI can show a tail without touching the disk.
    /// </summary>
    public sealed class HubLog : IDisposable
    {
        private const long RotateAboveBytes = 1024 * 1024;
        private readonly object _gate = new object();
        private readonly Queue<string> _tail = new Queue<string>();
        private readonly int _tailCapacity;
        private readonly StreamWriter _writer;

        public HubLog(string path, int tailCapacity = 400)
        {
            _tailCapacity = tailCapacity;
            LogPath = path;
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            RotateIfLarge(path);
            _writer = new StreamWriter(path, true, new UTF8Encoding(false)) { AutoFlush = true };
        }

        public string LogPath { get; }

        public event Action<string> LineAppended;

        public void Info(string message) => Write("INF", message);
        public void Warn(string message) => Write("WRN", message);
        public void Error(string message) => Write("ERR", message);

        public IReadOnlyList<string> Tail
        {
            get { lock (_gate) return _tail.ToArray(); }
        }

        private void Write(string level, string message)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + level + " " + message;
            lock (_gate)
            {
                _tail.Enqueue(line);
                while (_tail.Count > _tailCapacity) _tail.Dequeue();
                try { _writer.WriteLine(line); }
                catch { /* Logging must never take the app down. */ }
            }
            Action<string> handler = LineAppended;
            if (handler == null) return;
            try { handler(line); }
            catch { /* Subscribers must not break logging either. */ }
        }

        private static void RotateIfLarge(string path)
        {
            try
            {
                FileInfo info = new FileInfo(path);
                if (!info.Exists || info.Length < RotateAboveBytes) return;
                string old = path + ".old";
                if (File.Exists(old)) File.Delete(old);
                info.MoveTo(old);
            }
            catch { /* Not critical. */ }
        }

        public void Dispose()
        {
            lock (_gate) _writer.Dispose();
        }
    }
}
