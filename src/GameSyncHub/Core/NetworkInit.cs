using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace GameSyncHub.Core
{
    public sealed class AdapterState
    {
        public string Kind;         // "wired" | "usb" | "bluetooth"
        public string Name;
        public string Description;
        public string Status;
        /// <summary>The fixed address this adapter should carry for its link.</summary>
        public string Address;
        public bool HasIp;
    }

    /// <summary>The fixed addresses of one computer, one per link kind.</summary>
    public sealed class NetworkInitRequest
    {
        /// <summary>Cable: built-in Ethernet ports and USB/Type-C network adapters with a socket.</summary>
        public string WiredIp;
        /// <summary>Bluetooth personal area network (optional).</summary>
        public string BluetoothIp;
        /// <summary>USB / Type-C direct links (optional).</summary>
        public string UsbIp;
        /// <summary>Comma-separated address ranges the ping rule accepts.</summary>
        public string FirewallScopes;
    }

    public sealed class NetworkInitResult
    {
        public bool Ok;
        public string Mode;         // "check" | "init" | "undo"
        public string Ip;
        public string BluetoothIp;
        public string UsbIp;
        public bool IsAdmin;
        public bool SyncthingRule;
        public bool PingRule;
        public bool SyncthingPathMatches;
        public IReadOnlyList<AdapterState> Adapters = Array.Empty<AdapterState>();
        public bool IpConfigured;
        public IReadOnlyList<string> Errors = Array.Empty<string>();
        public IReadOnlyList<string> Steps = Array.Empty<string>();
        public bool UserCancelled;
        public DateTime TakenAt = DateTime.Now;

        public static NetworkInitResult Failed(params string[] errors)
        {
            return new NetworkInitResult { Errors = errors };
        }
    }

    /// <summary>
    /// Runs scripts\network-init.ps1: without elevation for the read-only
    /// check, elevated (UAC prompt) for the real change or the undo.
    ///
    /// Everything handed to the script goes through validation first: the
    /// values become arguments on a command line, so only shapes that cannot
    /// carry quotes, spaces or control characters are accepted.
    /// </summary>
    public static class NetworkInit
    {
        private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan ElevatedTimeout = TimeSpan.FromMinutes(5);

        private static readonly Regex Ipv4Regex = new Regex(@"^\d{1,3}(\.\d{1,3}){3}$", RegexOptions.CultureInvariant);
        private static readonly Regex SubnetRegex = new Regex(@"^\d{1,3}(\.\d{1,3}){3}/\d{1,2}$", RegexOptions.CultureInvariant);
        private static readonly Regex ScriptArgumentRegex = new Regex(@"^[A-Za-z]+$", RegexOptions.CultureInvariant);

        public static string PowerShellExe
        {
            get
            {
                string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
                return Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe");
            }
        }

        public static bool ScriptExists(HubPaths paths) => File.Exists(paths.NetworkInitScript);

        /// <summary>True for a dotted-quad IPv4 literal such as "10.77.0.13". Nothing else may reach the command line.</summary>
        public static bool IsPlainIpv4(string value)
        {
            if (string.IsNullOrEmpty(value) || !Ipv4Regex.IsMatch(value)) return false;
            IPAddress parsed;
            return IPAddress.TryParse(value, out parsed);
        }

        public static bool IsPlainSubnet(string value)
        {
            if (string.IsNullOrEmpty(value) || !SubnetRegex.IsMatch(value)) return false;
            string[] parts = value.Split('/');
            int prefix;
            IPAddress address;
            return IPAddress.TryParse(parts[0], out address) && int.TryParse(parts[1], out prefix) && prefix >= 8 && prefix <= 30;
        }

        /// <summary>Every entry of a comma-separated list of subnets must be a plain CIDR range.</summary>
        public static bool IsPlainSubnetList(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 200) return false;
            string[] parts = value.Split(',');
            if (parts.Length == 0 || parts.Length > 8) return false;
            foreach (string part in parts)
            {
                if (!IsPlainSubnet(part)) return false;
            }
            return true;
        }

        /// <summary>True when the request is well formed: a wired address, optional other addresses, a plain firewall scope list.</summary>
        public static string Validate(NetworkInitRequest request)
        {
            if (request == null) return "缺少网络设置参数。";
            if (!IsPlainIpv4(request.WiredIp)) return "地址格式不正确：" + (request.WiredIp ?? "(空)");
            if (!string.IsNullOrEmpty(request.BluetoothIp) && !IsPlainIpv4(request.BluetoothIp)) return "蓝牙地址格式不正确：" + request.BluetoothIp;
            if (!string.IsNullOrEmpty(request.UsbIp) && !IsPlainIpv4(request.UsbIp)) return "USB 地址格式不正确：" + request.UsbIp;
            if (string.IsNullOrEmpty(request.FirewallScopes)) request.FirewallScopes = request.WiredIp.Substring(0, request.WiredIp.LastIndexOf('.')) + ".0/24";
            if (!IsPlainSubnetList(request.FirewallScopes)) return "子网格式不正确：" + request.FirewallScopes;
            return null;
        }

        /// <summary>True for an absolute path that is safe to pass as one quoted argument.</summary>
        private static bool IsSafePath(string path, string expectedFileName)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (path.IndexOf('"') >= 0) return false;
            foreach (char c in path)
            {
                if (char.IsControl(c)) return false;
            }
            try
            {
                string full = Path.GetFullPath(path);
                return full == path && string.Equals(Path.GetFileName(path), expectedFileName, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static NetworkInitResult RunCheck(HubPaths paths, NetworkInitRequest request)
        {
            return Run(paths, request, elevated: false, undo: false, CheckTimeout);
        }

        /// <summary>Shows the UAC prompt and waits for the script to finish.</summary>
        public static NetworkInitResult RunElevated(HubPaths paths, NetworkInitRequest request, bool undo)
        {
            return Run(paths, request, elevated: true, undo, ElevatedTimeout);
        }

        private static NetworkInitResult Run(HubPaths paths, NetworkInitRequest request, bool elevated, bool undo, TimeSpan timeout)
        {
            string script = paths.NetworkInitScript;
            string syncthingExe = paths.SyncthingExe;
            string resultFile = paths.NetworkInitResultFile;

            string invalid = Validate(request);
            if (invalid != null) return NetworkInitResult.Failed(invalid);
            if (!File.Exists(script)) return NetworkInitResult.Failed("找不到 scripts\\network-init.ps1，程序目录不完整。");
            if (!IsSafePath(script, "network-init.ps1") || !IsSafePath(resultFile, "network-init-result.json"))
            {
                return NetworkInitResult.Failed("程序或数据目录的路径含有不能用于命令行的字符（引号或控制字符）。");
            }
            // syncthingExe is only read by the script; it may legitimately be absent at check time.
            if (syncthingExe != null && (syncthingExe.IndexOf('"') >= 0 || ContainsControl(syncthingExe)))
            {
                return NetworkInitResult.Failed("程序目录的路径含有不能用于命令行的字符（引号或控制字符）。");
            }

            try { if (File.Exists(resultFile)) File.Delete(resultFile); }
            catch { /* the script overwrites it anyway */ }

            string arguments = BuildArguments(script, request, syncthingExe, resultFile, elevated ? (undo ? "Undo" : null) : "CheckOnly");

            int exitCode;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = PowerShellExe,
                    Arguments = arguments,
                    UseShellExecute = elevated,
                    Verb = elevated ? "runas" : null,
                    CreateNoWindow = !elevated,
                    WindowStyle = elevated ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal,
                    RedirectStandardOutput = !elevated,
                    RedirectStandardError = !elevated,
                };
                using (Process process = new Process { StartInfo = psi })
                {
                    if (!elevated)
                    {
                        process.OutputDataReceived += (s, e) => { };
                        process.ErrorDataReceived += (s, e) => { };
                        process.Start();
                        process.BeginOutputReadLine();
                        process.BeginErrorReadLine();
                    }
                    else
                    {
                        process.Start();
                    }
                    if (!process.WaitForExit((int)timeout.TotalMilliseconds))
                    {
                        try { process.Kill(); } catch { /* ignore */ }
                        return NetworkInitResult.Failed(elevated
                            ? "等待管理员确认超时。如果当时没有看到弹窗，请重新点击并允许。"
                            : "网络检查超时。");
                    }
                    exitCode = process.ExitCode;
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return new NetworkInitResult { UserCancelled = true, Errors = new[] { "已取消管理员确认，网络设置没有更改。" } };
            }
            catch (Exception ex)
            {
                return NetworkInitResult.Failed("无法启动网络设置脚本：" + ex.Message);
            }

            NetworkInitResult result = ReadResult(resultFile);
            if (result == null)
            {
                result = NetworkInitResult.Failed(elevated
                    ? "脚本没有返回结果（退出码 " + exitCode + "）。"
                    : "网络检查脚本没有返回结果（退出码 " + exitCode + "）。");
            }
            result.Mode = elevated ? (undo ? "undo" : "init") : "check";
            result.Ip = result.Ip ?? request.WiredIp;
            if (string.IsNullOrEmpty(result.BluetoothIp)) result.BluetoothIp = request.BluetoothIp;
            if (string.IsNullOrEmpty(result.UsbIp)) result.UsbIp = request.UsbIp;
            if (elevated && exitCode != 0 && result.Errors.Count == 0)
            {
                result.Errors = new[] { "脚本退出码 " + exitCode };
                result.Ok = false;
            }
            return result;
        }

        private static bool ContainsControl(string value)
        {
            foreach (char c in value)
            {
                if (char.IsControl(c)) return true;
            }
            return false;
        }

        /// <summary>
        /// Builds the PowerShell command line. Fixed flags come first; the
        /// script receives every variable value as its own quoted argument
        /// after <c>-File</c>, where PowerShell treats it as literal text.
        /// Every value has passed <see cref="Validate"/>: IPv4 literals and
        /// CIDR ranges only, so quotes or shell syntax cannot appear.
        /// </summary>
        private static string BuildArguments(string script, NetworkInitRequest request, string syncthingExe, string resultFile, string modeSwitch)
        {
            List<string> arguments = new List<string>
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden",
                "-File", script,
                "-Ip", request.WiredIp,
            };
            if (!string.IsNullOrEmpty(request.BluetoothIp))
            {
                arguments.Add("-BluetoothIp");
                arguments.Add(request.BluetoothIp);
            }
            if (!string.IsNullOrEmpty(request.UsbIp))
            {
                arguments.Add("-UsbIp");
                arguments.Add(request.UsbIp);
            }
            arguments.Add("-Subnet");
            arguments.Add(request.FirewallScopes);
            arguments.Add("-SyncthingExe");
            arguments.Add(syncthingExe);
            arguments.Add("-ResultFile");
            arguments.Add(resultFile);
            if (modeSwitch != null)
            {
                if (!ScriptArgumentRegex.IsMatch(modeSwitch)) throw new InvalidOperationException("Unexpected script switch.");
                arguments.Add("-" + modeSwitch);
            }
            return ProcessRunner.Join(arguments);
        }

        private static NetworkInitResult ReadResult(string resultFile)
        {
            if (!File.Exists(resultFile)) return null;
            string text;
            try { text = File.ReadAllText(resultFile, Encoding.UTF8); }
            catch { return null; }
            try
            {
                JObject json = JObject.Parse(text);
                NetworkInitResult result = new NetworkInitResult
                {
                    Ok = (bool?)json["ok"] == true,
                    Ip = (string)json["ip"],
                    IsAdmin = (bool?)json["isAdmin"] == true,
                    IpConfigured = (bool?)json["ipConfigured"] == true,
                };
                JObject addresses = json["addresses"] as JObject;
                if (addresses != null)
                {
                    result.BluetoothIp = (string)addresses["bluetooth"];
                    result.UsbIp = (string)addresses["usb"];
                }
                JObject firewall = json["firewall"] as JObject;
                if (firewall != null)
                {
                    result.SyncthingRule = (bool?)firewall["syncthingRule"] == true;
                    result.PingRule = (bool?)firewall["pingRule"] == true;
                    result.SyncthingPathMatches = (bool?)firewall["syncthingPathMatches"] == true;
                }
                List<AdapterState> adapters = new List<AdapterState>();
                if (json["adapters"] is JArray adapterArray)
                {
                    foreach (JToken token in adapterArray)
                    {
                        adapters.Add(new AdapterState
                        {
                            Kind = (string)token["kind"],
                            Name = (string)token["name"],
                            Description = (string)token["description"],
                            Status = (string)token["status"],
                            Address = (string)token["address"],
                            HasIp = (bool?)token["hasIp"] == true,
                        });
                    }
                }
                result.Adapters = adapters;
                result.Errors = ReadStrings(json["errors"]);
                result.Steps = ReadStrings(json["steps"]);
                return result;
            }
            catch
            {
                return null;
            }
        }

        private static IReadOnlyList<string> ReadStrings(JToken array)
        {
            List<string> values = new List<string>();
            if (array is JArray items)
            {
                foreach (JToken item in items)
                {
                    string value = (string)item;
                    if (!string.IsNullOrWhiteSpace(value)) values.Add(value);
                }
            }
            return values;
        }
    }
}
