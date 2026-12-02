using System;
using System.IO;
using System.Security.Cryptography;

namespace GameSyncHub.Core
{
    /// <summary>
    /// Identity of the bundled Syncthing build. The release zip was verified
    /// against the Syncthing release signing key before the executable was
    /// taken from it; pinning its hash here means a replaced or damaged
    /// runtime\syncthing.exe is refused instead of run.
    /// </summary>
    public static class SyncthingBuild
    {
        public const string Version = "2.1.7";
        public const string ReleaseName = "syncthing-windows-amd64-v2.1.7.zip";
        public const string ReleaseZipSha256 = "3ce7da770f546a8d02b65b2e7ee31f2a3b8b7c3f990ede045590cca4172ecfe1";
        public const string ExeSha256 = "cd9aea20afda2b9bdba5aff2e6ac964ed5c2e741ed4ceb48ad9e1be096ca7891";

        /// <summary>Returns null when the file is the expected build, otherwise a user-facing explanation.</summary>
        public static string Verify(string exePath)
        {
            string actual;
            try
            {
                using (SHA256 sha = SHA256.Create())
                using (FileStream stream = File.OpenRead(exePath))
                {
                    actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
                }
            }
            catch (Exception ex)
            {
                return "无法读取同步内核文件 runtime\\syncthing.exe：" + ex.Message;
            }
            if (actual != ExeSha256)
            {
                return "runtime\\syncthing.exe 不是随程序提供的官方 Syncthing " + Version + "（文件被替换或损坏）。\n"
                     + "为了安全，程序不会运行它。请从原始的程序压缩包里重新复制 runtime 文件夹。";
            }
            return null;
        }
    }
}
