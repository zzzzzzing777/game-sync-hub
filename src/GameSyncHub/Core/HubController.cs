using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;

namespace GameSyncHub.Core
{
    /// <summary>
    /// Environment-specific knobs. Production uses the defaults; the self-test
    /// points every address at 127.0.0.1 so several "computers" can share one
    /// machine without touching the firewall or the real network.
    /// </summary>
    public sealed class HubSettings
    {
        /// <summary>Syncthing listenAddresses for this computer.</summary>
        public string OwnListenAddress = "default";

        /// <summary>First three octets (with the trailing dot) of each link's address range.</summary>
        public string WiredPrefix = "10.77.0.";
        public string BluetoothPrefix = "10.77.1.";
        public string UsbPrefix = "10.77.2.";
        public int SyncPort = 22000;

        /// <summary>Every address a member with the given number can be reached at: cable, Bluetooth, USB / Type-C.</summary>
        public Func<int, string[]> AddressesForOctet;
        /// <summary>True for an address and port inside our managed ranges.</summary>
        public Func<IPAddress, int, bool> IsManagedEndpoint;
        public Func<IPAddress, int, int?> OctetOfEndpoint;
        /// <summary>The link an address belongs to (None outside the managed ranges).</summary>
        public Func<IPAddress, LinkKind> KindOfAddress;

        /// <summary>True when everything runs on 127.0.0.1 (single-machine test mode): no firewall, no network setup.</summary>
        public bool LoopbackMode;
        public bool EnableLinkMonitor = true;
        public int PollIntervalMs = 2000;
        /// <summary>How long a finished answer file stays in the control folder before it is deleted.</summary>
        public TimeSpan AckGrace = TimeSpan.FromMinutes(5);

        public HubSettings()
        {
            KindOfAddress = ip => KindByPrefix(ip, WiredPrefix, BluetoothPrefix, UsbPrefix);
            AddressesForOctet = octet => new[]
            {
                "tcp://" + WiredPrefix + octet + ":" + SyncPort,
                "tcp://" + BluetoothPrefix + octet + ":" + SyncPort,
                "tcp://" + UsbPrefix + octet + ":" + SyncPort,
            };
            IsManagedEndpoint = (ip, port) => port == SyncPort && KindOfAddress(ip) != LinkKind.None;
            OctetOfEndpoint = (ip, port) => IsManagedEndpoint(ip, port) ? (int?)ip.GetAddressBytes()[3] : null;
        }

        /// <summary>Each link has its own range, so the range tells the link.</summary>
        public static LinkKind KindByPrefix(IPAddress ip, string wiredPrefix, string bluetoothPrefix, string usbPrefix)
        {
            if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork) return LinkKind.None;
            string text = ip.ToString();
            if (!string.IsNullOrEmpty(wiredPrefix) && text.StartsWith(wiredPrefix, StringComparison.Ordinal)) return LinkKind.Wired;
            if (!string.IsNullOrEmpty(bluetoothPrefix) && text.StartsWith(bluetoothPrefix, StringComparison.Ordinal)) return LinkKind.Bluetooth;
            if (!string.IsNullOrEmpty(usbPrefix) && text.StartsWith(usbPrefix, StringComparison.Ordinal)) return LinkKind.Usb;
            return LinkKind.None;
        }

        /// <summary>Port a member with the given number listens on in loopback mode.</summary>
        public static int LoopbackPort(int octet) => 22010 + octet;

        /// <summary>Addresses for the loopback self-test: member N lives at 127.0.0.1:(22010+N).</summary>
        public static HubSettings ForLoopbackTest(int ownOctet, bool enableLinkMonitor = false)
        {
            return new HubSettings
            {
                OwnListenAddress = "tcp://127.0.0.1:" + (22010 + ownOctet),
                AddressesForOctet = octet => new[] { "tcp://127.0.0.1:" + (22010 + octet) },
                IsManagedEndpoint = (ip, port) => IPAddress.IsLoopback(ip) && port > 22010 && port < 22110,
                OctetOfEndpoint = (ip, port) => IPAddress.IsLoopback(ip) && port > 22010 && port < 22110 ? (int?)(port - 22010) : null,
                KindOfAddress = ip => IPAddress.IsLoopback(ip) ? LinkKind.Test : LinkKind.None,
                LoopbackMode = true,
                EnableLinkMonitor = enableLinkMonitor,
                PollIntervalMs = 1000,
                AckGrace = TimeSpan.FromSeconds(20),
            };
        }
    }

    /// <summary>
    /// The orchestration layer between the UI and Syncthing: owns the child
    /// process, keeps the device/folder configuration in the shape the product
    /// promises, polls the state the UI needs and reacts to link changes.
    /// Everything here is UI-free and safe to call from any thread; events are
    /// raised on background threads.
    /// </summary>
    public sealed class HubController : IDisposable
    {
        private static readonly Regex TcpAddressRegex = new Regex(@"^tcp://(?<host>\[[^\]]+\]|[^:/]+):(?<port>\d+)", RegexOptions.CultureInvariant);
        private static readonly Regex OctetInNameRegex = new Regex(@"\[(\d{1,3})\]", RegexOptions.CultureInvariant);
        private static readonly string[] EventTypes = { "ItemFinished", "DeviceConnected", "DeviceDisconnected" };
        private const int MaxChanges = 50;

        private readonly HubPaths _paths;
        private readonly HubSettings _settings;
        private readonly HubLog _log;
        private readonly SyncCoordinator _sync;
        private readonly object _gate = new object();
        private readonly SemaphoreSlim _coreGate = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly List<ChangeRecord> _changes = new List<ChangeRecord>();
        private readonly Dictionary<string, string> _deviceNames = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly HashSet<string> _dismissedPending = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _seenPending = new HashSet<string>(StringComparer.Ordinal);

        private Task _pollTask;
        private Task _conflictTask;
        private LinkMonitor _linkMonitor;
        private SyncthingApi _api;
        private SyncthingProcess _process;
        private volatile string _ownDeviceId;
        private volatile HubSnapshot _snapshot = new HubSnapshot();
        private volatile bool _stopping;
        private int _restartDelayMs = 5000;
        private volatile bool _restartScheduled;
        private long _lastEventId;
        private int _conflictCount;
        private IReadOnlyList<string> _conflictSamples = Array.Empty<string>();
        private int _conflictScanBusy;
        private NetworkInitResult _networkInit;
        private DateTime _networkInitCheckedAtUtc = DateTime.MinValue;
        private int _networkInitRunning;
        private int _lastNudgeTickCount = int.MinValue;

        public HubController(HubPaths paths, HubSettings settings = null)
        {
            _paths = paths ?? throw new ArgumentNullException(nameof(paths));
            _settings = settings ?? new HubSettings();
            _log = new HubLog(paths.HubLogFile);
            Config = AppConfig.Load(paths.ConfigFile);
            _sync = new SyncCoordinator(this);
        }

        public AppConfig Config { get; private set; }
        public HubPaths Paths => _paths;
        public HubSettings Settings => _settings;
        public HubLog Log => _log;
        public HubSnapshot Snapshot => _snapshot;
        public string OwnDeviceId => _ownDeviceId;
        public bool IsCoreRunning => _process != null && _process.IsRunning;
        /// <summary>REST client of the running core (null while it is not running).</summary>
        internal SyncthingApi Api => _api;
        /// <summary>Id of the control folder that belongs to the shared folder, or null without one.</summary>
        internal string ControlFolderId => Config.FolderId != null ? ControlChannel.FolderIdFor(Config.FolderId) : null;
        internal void RaiseNotice(string kind, string message) => OnRaiseNotice(kind, message);
        private void OnRaiseNotice(string kind, string message) => NoticeRaised?.Invoke(new Notice { Kind = kind, Message = message });

        /// <summary>Rescans the shared folder on a worker thread (used right after the folder was unpaused).</summary>
        internal void ScanSharedFolderInBackground()
        {
            SyncthingApi api = _api;
            string folderId = Config.FolderId;
            if (api == null || folderId == null) return;
            Task.Run(() =>
            {
                try { api.Scan(folderId); }
                catch (Exception ex) { _log.Warn("重新扫描共享文件夹失败：" + ex.Message); }
            });
        }

        // ------------------------------------------------------------------
        // Sync on demand (手动同步): see SyncCoordinator
        // ------------------------------------------------------------------

        /// <summary>
        /// The 数据同步 button: hands this computer's changes to the other
        /// members, each of which may accept or decline. Returns an error text, or null.
        /// </summary>
        public string PressSync() => _sync.PressSync();

        /// <summary>Stops waiting for answers to this computer's announcement.</summary>
        public void EndSync() => _sync.EndSync();

        public string AcceptOffer(string offerId) => _sync.AcceptOffer(offerId);

        public string DeclineOffer(string offerId) => _sync.DeclineOffer(offerId);

        /// <summary>Switches between <see cref="AppConfig.ManualMode"/> and <see cref="AppConfig.AutoMode"/>.</summary>
        public string SetSyncMode(string mode)
        {
            Config.SyncMode = mode == AppConfig.AutoMode ? AppConfig.AutoMode : AppConfig.ManualMode;
            SaveConfig();
            _log.Info(Config.ManualSync ? "同步方式：手动（改动留在本机，点「数据同步」才发出）。" : "同步方式：自动（改动会自动同步）。");
            RaiseStateChanged();
            return null;
        }

        /// <summary>Raised after every poll (and after notable actions) on a background thread.</summary>
        public event Action StateChanged;
        /// <summary>Raised for things worth telling the user without looking at the window.</summary>
        public event Action<Notice> NoticeRaised;

        // ------------------------------------------------------------------
        // Identity / config
        // ------------------------------------------------------------------

        public static string ValidateIdentity(string name, int octet)
        {
            if (string.IsNullOrWhiteSpace(name)) return "请给这台电脑起一个名字。";
            if (name.Trim().Length > 24) return "名字太长了，请控制在 24 个字符以内。";
            if (name.IndexOf('[') >= 0 || name.IndexOf(']') >= 0) return "名字里不能有方括号。";
            if (octet < AppConfig.MinOctet || octet > AppConfig.MaxOctet)
                return "编号必须在 " + AppConfig.MinOctet + " 到 " + AppConfig.MaxOctet + " 之间。";
            return null;
        }

        public void ConfigureIdentity(string name, int octet)
        {
            string problem = ValidateIdentity(name, octet);
            if (problem != null) throw new ArgumentException(problem);
            Config.DeviceName = name.Trim();
            Config.IpOctet = octet;
            SaveConfig();
        }

        public void SaveConfig()
        {
            lock (_gate) Config.Save(_paths.ConfigFile);
        }

        /// <summary>Live Syncthing options (read-only, for diagnostics and tests); null while the core is not running.</summary>
        public JObject ReadOptions() => _api?.GetOptions();

        /// <summary>Live folder configuration as Syncthing stores it (read-only, for diagnostics and tests); null when there is none.</summary>
        public JObject ReadFolder(string folderId) => _api?.GetFolder(folderId);

        /// <summary>Live device configuration as Syncthing stores it (read-only, for diagnostics and tests).</summary>
        public JObject ReadDevice(string deviceId) => _api?.GetDevice(deviceId);

        /// <summary>Live folder state as Syncthing reports it (read-only, for diagnostics and tests).</summary>
        public JObject ReadFolderStatus(string folderId) => _api?.GetFolderStatusSafe(folderId);

        /// <summary>First number that no known member uses.</summary>
        public int SuggestOctet()
        {
            HashSet<int> used = new HashSet<int>();
            foreach (MemberState member in _snapshot.Members)
            {
                if (member.Octet.HasValue) used.Add(member.Octet.Value);
            }
            for (int octet = AppConfig.MinOctet; octet <= AppConfig.MaxOctet; octet++)
            {
                if (!used.Contains(octet)) return octet;
            }
            return AppConfig.MaxOctet;
        }

        public void FinishSetup()
        {
            Config.SetupDone = true;
            SaveConfig();
        }

        /// <summary>
        /// The invite text members need to join this computer's shared folder.
        /// Null when this is not the initiator or the core is not ready yet.
        /// </summary>
        public string BuildInviteText()
        {
            if (!Config.IsInitiator || Config.FolderId == null || string.IsNullOrEmpty(_ownDeviceId)) return null;
            return Invite.Encode(new InvitePayload
            {
                Folder = new InviteFolder { Id = Config.FolderId, Label = Config.FolderLabel ?? "" },
                Initiator = new InvitePeer { DeviceId = _ownDeviceId, Name = Config.DeviceName, Octet = Config.IpOctet },
            });
        }

        // ------------------------------------------------------------------
        // Syncthing child process
        // ------------------------------------------------------------------

        /// <summary>Starts (or adopts) the bundled Syncthing. Returns an error text for the user, or null.</summary>
        public string StartCore()
        {
            // Settings applied right after the first start may need one restart.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                bool restartNeeded;
                string error = StartCoreOnce(out restartNeeded);
                if (error != null) return error;
                if (!restartNeeded) return null;
                _log.Info("同步内核需要重启才能应用设置。");
                StopCore();
            }
            return null;
        }

        private string StartCoreOnce(out bool restartNeeded)
        {
            restartNeeded = false;
            SyncthingApi api = null;
            SyncthingProcess process = null;
            _coreGate.Wait();
            try
            {
                if (IsCoreRunning) return null;
                _stopping = false;
                if (!File.Exists(_paths.SyncthingExe))
                {
                    return "找不到同步内核 runtime\\syncthing.exe，程序目录不完整。请重新解压程序压缩包。";
                }
                string problem = SyncthingBuild.Verify(_paths.SyncthingExe);
                if (problem != null)
                {
                    _log.Error(problem);
                    return problem;
                }

                Directory.CreateDirectory(_paths.SyncthingHome);
                if (!File.Exists(_paths.SyncthingConfig))
                {
                    problem = SyncthingProcess.Generate(_paths.SyncthingExe, _paths.SyncthingHome, Config.GuiUser, Config.GuiPassword);
                    if (problem != null)
                    {
                        _log.Error(problem);
                        return problem;
                    }
                }
                string apiKey = ReadApiKey();
                if (string.IsNullOrEmpty(apiKey))
                {
                    return "无法读取同步内核配置里的 API key。请退出程序，删除文件夹 " + _paths.SyncthingHome + " 后重试。";
                }
                EnsureGuiPort(apiKey);

                api = new SyncthingApi("http://127.0.0.1:" + Config.GuiPort, apiKey);
                process = new SyncthingProcess(_log);
                process.Exited += OnCoreExited;
                if (!api.TryPing())
                {
                    _log.Info("启动同步内核（GUI 端口 " + Config.GuiPort + "）…");
                    process.Start(new SyncthingStartOptions
                    {
                        ExePath = _paths.SyncthingExe,
                        Home = _paths.SyncthingHome,
                        GuiAddress = "127.0.0.1:" + Config.GuiPort,
                        ApiKey = apiKey,
                    });
                    if (!WaitUntilReady(api, process, TimeSpan.FromSeconds(45)))
                    {
                        string detail = process.IsRunning
                            ? "端口被占用或接口没有响应"
                            : "进程已退出（退出码 " + process.ExitCode + "）";
                        string tail = SyncthingProcess.LastLines(process.OutputTail, 6);
                        process.Dispose();
                        api.Dispose();
                        string message = "同步内核启动失败：" + detail + "。";
                        if (tail.Length > 0) message += "\n最近的输出：\n" + tail;
                        _log.Error(message);
                        return message;
                    }
                    restartNeeded = true; // settings are applied below; check whether they stuck
                }
                else
                {
                    _log.Info("发现已经在运行的同步内核，直接接管。");
                }

                _api = api;
                _process = process;
                _lastEventId = 0;
                _ownDeviceId = api.GetOwnDeviceId();
                ApplyStartupSettings(_settings.LoopbackMode ? "tcp://127.0.0.1:" + HubSettings.LoopbackPort(Config.IpOctet) : _settings.OwnListenAddress);
                restartNeeded = restartNeeded && api.RequiresRestart();
                _restartDelayMs = 5000;
                _restartScheduled = false;
                UpdateSnapshot(snapshot =>
                {
                    snapshot.CoreRunning = true;
                    snapshot.CoreError = null;
                    snapshot.OwnDeviceId = _ownDeviceId;
                });
                _log.Info("同步内核已就绪（本机设备 ID " + _ownDeviceId + "）");
                return null;
            }
            catch (Exception ex)
            {
                // Never report failure while leaving a half-configured instance behind.
                if (ReferenceEquals(_api, api) && ReferenceEquals(_process, process))
                {
                    _api = null;
                    _process = null;
                    _ownDeviceId = null;
                    try { api.Shutdown(); } catch { /* ignore */ }
                    try { process.Dispose(); } catch { /* ignore */ }
                    api.Dispose();
                }
                _log.Error("启动同步内核失败：" + ex.Message);
                return "启动同步内核失败：" + ex.Message;
            }
            finally
            {
                _coreGate.Release();
            }
        }

        public void StopCore()
        {
            _stopping = true;
            _coreGate.Wait();
            try
            {
                SyncthingApi api = _api;
                SyncthingProcess process = _process;
                _api = null;
                _process = null;
                _ownDeviceId = null;
                if (api != null)
                {
                    try { api.Shutdown(); } catch { /* ignore */ }
                }
                if (process != null)
                {
                    try { process.Dispose(); } catch { /* ignore */ }
                }
                if (api != null) api.Dispose();
                _sync.CoreStopped();
                UpdateSnapshot(snapshot =>
                {
                    snapshot.CoreRunning = false;
                    snapshot.Members = Array.Empty<MemberState>();
                    snapshot.Pending = Array.Empty<PendingRequest>();
                    snapshot.Offers = Array.Empty<SyncOffer>();
                    snapshot.OwnOffer = null;
                    snapshot.ReceivingFrom = Array.Empty<string>();
                    snapshot.GateOpen = false;
                });
                _log.Info("同步内核已停止。");
            }
            finally
            {
                _coreGate.Release();
            }
        }

        public void RestartCore()
        {
            StopCore();
            string error = StartCore();
            if (error != null) throw new InvalidOperationException(error);
        }

        private string ReadApiKey()
        {
            try
            {
                XDocument document = XDocument.Load(_paths.SyncthingConfig);
                return (string)document.Root?.Element("gui")?.Element("apikey");
            }
            catch (Exception ex)
            {
                _log.Error("读取 config.xml 失败：" + ex.Message);
                return null;
            }
        }

        private void EnsureGuiPort(string apiKey)
        {
            int port = Config.GuiPort;
            for (int attempt = 0; attempt < 50; attempt++, port++)
            {
                if (IsPortFree(port)) break;
                // Something is listening: use it only if it answers with our API key.
                using (SyncthingApi probe = new SyncthingApi("http://127.0.0.1:" + port, apiKey))
                {
                    if (probe.TryPing()) break;
                }
            }
            if (port != Config.GuiPort)
            {
                _log.Warn("GUI 端口 " + Config.GuiPort + " 被占用，改用 " + port + "。");
                Config.GuiPort = port;
                SaveConfig();
            }
        }

        private static bool IsPortFree(int port)
        {
            TcpListener listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, port);
                listener.ExclusiveAddressUse = true;
                listener.Start();
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                try { listener?.Stop(); } catch { /* ignore */ }
            }
        }

        private static bool WaitUntilReady(SyncthingApi api, SyncthingProcess process, TimeSpan timeout)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (watch.Elapsed < timeout)
            {
                if (!process.IsRunning) return false;
                if (api.TryPing()) return true;
                Thread.Sleep(400);
            }
            return false;
        }

        private void OnCoreExited(int exitCode)
        {
            _log.Warn("同步内核进程已退出，退出码 " + exitCode + "。");
            if (_stopping) return;
            RaiseNotice("warn", "同步内核意外退出，正在自动重新启动。");
        }

        private void ScheduleRestart()
        {
            if (_restartScheduled || _stopping) return;
            _restartScheduled = true;
            int delay = _restartDelayMs;
            _restartDelayMs = Math.Min(delay * 2, 60000);
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                    if (_stopping) return;
                    _restartScheduled = false;
                    string error = StartCore();
                    if (error != null)
                    {
                        _log.Error("自动重启同步内核失败：" + error);
                        ScheduleRestart();
                    }
                    else
                    {
                        RaiseNotice("info", "同步内核已重新启动。");
                        RaiseStateChanged();
                    }
                }
                catch (Exception ex)
                {
                    _log.Error("自动重启同步内核出错：" + ex.Message);
                }
            });
        }

        /// <summary>Options every start must guarantee: local links only (unless allowed), no telemetry, no upgrades.</summary>
        private void ApplyStartupSettings(string ownListenAddress)
        {
            bool wide = Config.AllowOtherNetworks;
            JObject options = new JObject
            {
                ["listenAddresses"] = new JArray(ownListenAddress),
                ["globalAnnounceEnabled"] = wide,
                ["relaysEnabled"] = wide,
                ["natEnabled"] = wide,
                ["stunServer"] = wide ? "default" : "",
                ["localAnnounceEnabled"] = true,
                ["urAccepted"] = -1,                 // no usage reporting
                ["crashReportingEnabled"] = false,
                ["autoUpgradeIntervalH"] = 0,
                ["startBrowser"] = false,
                ["reconnectionIntervalS"] = 10,
            };
            _api.PatchOptions(options);
            EnsureOwnDeviceName();
        }

        private void EnsureOwnDeviceName()
        {
            JObject own = _api.GetDevice(_ownDeviceId);
            if (own == null) return;
            string expected = Config.SyncthingDeviceName;
            if ((string)own["name"] == expected) return;
            own["name"] = expected;
            _api.SaveDevice(own);
            _log.Info("本机在同步网络里的名称：" + expected);
        }

        // ------------------------------------------------------------------
        // Monitoring loop
        // ------------------------------------------------------------------

        public void StartMonitoring()
        {
            if (_pollTask != null) return;
            if (_settings.EnableLinkMonitor)
            {
                _linkMonitor = new LinkMonitor(_log.Info);
                _linkMonitor.LinkChanged += (snapshot, change) =>
                {
                    bool up = change.EndsWith("-up", StringComparison.Ordinal);
                    string name = change.StartsWith("wired", StringComparison.Ordinal) ? "有线连接"
                        : change.StartsWith("usb", StringComparison.Ordinal) ? "USB / Type-C 连接"
                        : "蓝牙连接";
                    RaiseNotice(up ? "info" : "warn", up ? name + "已接通。" : name + "已断开。");
                    if (up) NudgeReconnect();
                    RaiseStateChanged();
                };
                _linkMonitor.Start();
            }
            _pollTask = Task.Run(() => PollLoopAsync(_cts.Token));
            _conflictTask = Task.Run(() => ConflictLoopAsync(_cts.Token));
        }

        private async Task PollLoopAsync(CancellationToken ct)
        {
            int failures = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    PollOnce();
                    failures = 0;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    failures++;
                    _log.Warn("读取同步状态失败（第 " + failures + " 次）：" + ex.Message);
                    UpdateSnapshot(snapshot => snapshot.CoreError = "读取同步状态失败：" + ex.Message);
                    if (failures >= 10) ScheduleRestart();
                }
                RaiseStateChanged();
                try { await Task.Delay(_settings.PollIntervalMs, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }

        private void PollOnce()
        {
            SyncthingApi api = _api;
            SyncthingProcess process = _process;
            HubSnapshot snapshot = NewSnapshot();
            if (api == null || process == null || !process.IsRunning)
            {
                snapshot.CoreRunning = false;
                if (!_stopping && api != null) ScheduleRestart();
                _snapshot = snapshot;
                return;
            }

            string ownId = (string)api.GetSystemStatus()["myID"];
            if (string.IsNullOrEmpty(ownId)) throw new InvalidOperationException("同步内核没有返回本机设备 ID。");
            _ownDeviceId = ownId;
            snapshot.OwnDeviceId = ownId;
            snapshot.CoreRunning = true;

            JArray devices = api.GetDevices();
            JObject connections = api.GetConnections();
            JObject folder = Config.FolderId != null ? api.GetFolder(Config.FolderId) : null;
            if (Config.FolderId != null && folder == null)
            {
                snapshot.CoreError = "共享文件夹从同步内核的配置里消失了。请在「设置」页打开管理页面检查。";
            }

            List<MemberState> members = new List<MemberState>();
            List<PeerEndpoint> endpoints = new List<PeerEndpoint>();
            foreach (JObject device in devices.OfType<JObject>())
            {
                string id = (string)device["deviceID"];
                if (string.IsNullOrEmpty(id) || id == ownId) continue;
                JObject connection = connections[id] as JObject;
                bool connected = connection != null && (bool?)connection["connected"] == true;
                MemberState member = new MemberState
                {
                    DeviceId = id,
                    Name = (string)device["name"] ?? id.Substring(0, 7),
                    Introducer = (bool?)device["introducer"] == true,
                    Connected = connected,
                    Paused = (bool?)device["paused"] == true || (connection != null && (bool?)connection["paused"] == true),
                    RemoteAddress = connected ? (string)connection["address"] : null,
                };
                List<PeerEndpoint> memberEndpoints = ExtractEndpoints(device);
                if (memberEndpoints.Count > 0)
                {
                    endpoints.AddRange(memberEndpoints);
                    member.Octet = memberEndpoints[0].Octet;
                    member.PlannedAddress = "tcp://" + memberEndpoints[0].Ip + ":" + memberEndpoints[0].Port;
                }
                if (folder != null)
                {
                    // While the folder is paused the core may not know the member's state; that reads as 0.
                    JObject completion = api.GetCompletionSafe(Config.FolderId, id);
                    member.Completion = (double?)completion["completion"] ?? 0;
                    member.NeedBytes = (long?)completion["needBytes"] ?? 0;
                    member.NeedItems = (long?)completion["needItems"] ?? 0;
                }
                members.Add(member);
            }
            _linkMonitor?.SetPeers(endpoints);

            snapshot.Members = members;
            snapshot.Links = _linkMonitor?.Current ?? _snapshot.Links;
            ApplyLinkStates(snapshot);

            if (folder != null)
            {
                JObject status = api.GetFolderStatusSafe(Config.FolderId);
                // A paused folder answers with an empty state; name it so the UI can tell "waiting" from "unknown".
                string folderState = (string)status["state"];
                if (string.IsNullOrEmpty(folderState)) folderState = (bool?)folder["paused"] == true ? "paused" : "unknown";
                snapshot.FolderState = folderState;
                snapshot.NeedBytes = (long?)status["needBytes"] ?? 0;
                snapshot.NeedItems = (long?)status["needItems"] ?? 0;
                snapshot.GlobalBytes = (long?)status["globalBytes"] ?? 0;
                snapshot.GlobalFiles = (int?)status["globalFiles"] ?? 0;
            }

            snapshot.Pending = ReadPendingDevices(api, members);
            snapshot.IsWaitingForApproval = !Config.IsInitiator && members.Count > 0 && members.All(m => !m.Connected);
            ReadRecentChanges(api);
            lock (_changes) snapshot.RecentChanges = _changes.ToArray();

            if (folder != null)
            {
                ShareFolderWithAllMembers(api, folder, devices, ownId);
                _sync.Tick(api, snapshot, members, folder, ownId);
            }
            _snapshot = snapshot;
        }

        private HubSnapshot NewSnapshot()
        {
            return new HubSnapshot
            {
                OwnName = Config.DeviceName,
                OwnAddress = Config.OwnAddress,
                HasSharedFolder = Config.FolderId != null,
                SharedFolderPath = Config.SharedFolderPath,
                FolderLabel = Config.FolderLabel,
                IsInitiator = Config.IsInitiator,
                NetworkInit = _networkInit,
                ConflictCount = _conflictCount,
                ConflictSamples = _conflictSamples,
                UpdatedAt = DateTime.Now,
            };
        }

        private void UpdateSnapshot(Action<HubSnapshot> update)
        {
            HubSnapshot previous = _snapshot;
            HubSnapshot next = NewSnapshot();
            next.CoreRunning = previous.CoreRunning;
            next.CoreError = previous.CoreError;
            next.OwnDeviceId = previous.OwnDeviceId;
            next.Members = previous.Members;
            next.Pending = previous.Pending;
            next.Links = previous.Links;
            next.FolderState = previous.FolderState;
            next.NeedBytes = previous.NeedBytes;
            next.NeedItems = previous.NeedItems;
            next.GlobalBytes = previous.GlobalBytes;
            next.GlobalFiles = previous.GlobalFiles;
            next.RecentChanges = previous.RecentChanges;
            next.IsWaitingForApproval = previous.IsWaitingForApproval;
            next.SyncMode = previous.SyncMode;
            next.GateOpen = previous.GateOpen;
            next.Offers = previous.Offers;
            next.OwnOffer = previous.OwnOffer;
            next.ReceivingFrom = previous.ReceivingFrom;
            update(next);
            _snapshot = next;
        }

        private void ApplyLinkStates(HubSnapshot snapshot)
        {
            if (snapshot.Links == null) return;
            foreach (MemberState member in snapshot.Members)
            {
                foreach (PeerLinkState state in snapshot.Links.Peers)
                {
                    if (state.DeviceId != member.DeviceId) continue;
                    member.IsReachableOnLink = state.Reachable;
                    member.Links = state.Links;
                    if (!member.Connected && state.Reachable) member.ViaLink = state.ViaLink;
                }
                if (member.Connected)
                {
                    IPAddress remote = ParseRemoteHost(member.RemoteAddress);
                    if (remote != null) member.ViaLink = LinkKindOf(remote);
                }
            }
        }

        private IReadOnlyList<PendingRequest> ReadPendingDevices(SyncthingApi api, List<MemberState> members)
        {
            JObject pending = api.GetPendingDevices();
            List<PendingRequest> result = new List<PendingRequest>();
            foreach (JProperty property in pending.Properties())
            {
                string id = property.Name;
                JObject info = property.Value as JObject;
                if (info == null) continue;
                if (members.Any(m => m.DeviceId == id)) continue;
                lock (_dismissedPending)
                {
                    if (_dismissedPending.Contains(id)) continue;
                }
                string name = (string)info["name"];
                string address = (string)info["address"];
                result.Add(new PendingRequest
                {
                    DeviceId = id,
                    Name = string.IsNullOrWhiteSpace(name) ? "未命名设备" : name,
                    Address = address,
                    SuggestedOctet = OctetFromName(name) ?? OctetFromAddress(address),
                });
                lock (_seenPending)
                {
                    if (_seenPending.Add(id))
                    {
                        RaiseNotice("info", (string.IsNullOrWhiteSpace(name) ? "一台新设备" : name) + " 请求加入共享文件夹，请到「成员」页处理。");
                    }
                }
            }
            return result;
        }

        private void ReadRecentChanges(SyncthingApi api)
        {
            JArray events = api.GetEvents(_lastEventId, string.Join(",", EventTypes));
            List<ChangeRecord> fresh = new List<ChangeRecord>();
            foreach (JObject evt in events.OfType<JObject>())
            {
                long id = (long?)evt["id"] ?? _lastEventId;
                if (id > _lastEventId) _lastEventId = id;
                string type = (string)evt["type"];
                JObject data = evt["data"] as JObject;
                if (data == null) continue;
                if (type == "ItemFinished")
                {
                    // The control folder is internal bookkeeping; its files are not user changes.
                    string changedFolder = (string)data["folder"];
                    if (changedFolder != null && changedFolder == ControlFolderId) continue;
                    string error = (string)data["error"];
                    fresh.Add(new ChangeRecord
                    {
                        Time = EventTime(evt["time"]),
                        Item = (string)data["item"],
                        Action = (string)data["action"],
                        IsError = !string.IsNullOrEmpty(error),
                        Error = error,
                    });
                }
                else if (type == "DeviceConnected")
                {
                    _log.Info("成员已连接：" + DescribeDevice(api, (string)data["id"]) + "（" + (string)data["addr"] + "，" + (string)data["type"] + "）");
                }
                else if (type == "DeviceDisconnected")
                {
                    _log.Info("成员断开：" + DescribeDevice(api, (string)data["id"]) + "（" + (string)data["reason"] + "）");
                }
            }
            if (fresh.Count == 0) return;
            lock (_changes)
            {
                _changes.InsertRange(0, fresh.OrderByDescending(c => c.Time));
                while (_changes.Count > MaxChanges) _changes.RemoveAt(_changes.Count - 1);
            }
        }

        /// <summary>
        /// Syncthing sends RFC 3339 timestamps. Reading the token as a string first would
        /// drop the time zone and shift the time on parse, so take it as a DateTime directly.
        /// </summary>
        private static DateTime EventTime(JToken token)
        {
            DateTime value;
            if (token == null || token.Type != JTokenType.Date) return DateTime.Now;
            value = (DateTime)token;
            return value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : DateTime.SpecifyKind(value, DateTimeKind.Local);
        }

        private string DescribeDevice(SyncthingApi api, string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId)) return "未知设备";
            string name;
            lock (_deviceNames)
            {
                if (!_deviceNames.TryGetValue(deviceId, out name))
                {
                    name = (string)api.GetDevice(deviceId)?["name"] ?? deviceId.Substring(0, 7);
                    _deviceNames[deviceId] = name;
                }
            }
            return name;
        }

        /// <summary>The shared folder and the control folder must both list every configured member, including ones added later.</summary>
        private void ShareFolderWithAllMembers(SyncthingApi api, JObject folder, JArray devices, string ownId)
        {
            string controlId = ControlFolderId;
            JObject control = controlId != null ? api.GetFolder(controlId) : null;
            if (controlId != null && control == null)
            {
                control = BuildControlFolderJson(controlId, _paths.ControlDir, devices.OfType<JObject>().Select(d => (string)d["deviceID"]).ToArray());
                api.SaveFolder(control);
                _log.Info("已创建同步通知用的内部文件夹。");
            }
            else if (control != null)
            {
                ShareOneFolderWithAllMembers(api, control, devices, ownId);
            }
            ShareOneFolderWithAllMembers(api, folder, devices, ownId);
        }

        private void ShareOneFolderWithAllMembers(SyncthingApi api, JObject folder, JArray devices, string ownId)
        {
            JArray sharedWith = folder["devices"] as JArray ?? new JArray();
            HashSet<string> present = new HashSet<string>(sharedWith.Select(d => (string)d["deviceID"]), StringComparer.Ordinal);
            bool changed = false;
            foreach (JObject device in devices.OfType<JObject>())
            {
                string id = (string)device["deviceID"];
                if (string.IsNullOrEmpty(id) || id == ownId || present.Contains(id)) continue;
                sharedWith.Add(new JObject { ["deviceID"] = id, ["introducedBy"] = "", ["encryptionPassword"] = "" });
                changed = true;
            }
            if (!changed) return;
            folder["devices"] = sharedWith;
            api.SaveFolder(folder);
            _log.Info("共享文件夹已向新成员开放。");
        }

        private async Task ConflictLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                ScanConflicts();
            }
        }

        /// <summary>Counts ".sync-conflict-..." files in the shared folder. Skips the call while a scan runs.</summary>
        public void ScanConflicts()
        {
            if (Config.FolderId == null || string.IsNullOrEmpty(Config.SharedFolderPath)) return;
            if (Interlocked.Exchange(ref _conflictScanBusy, 1) == 1) return;
            Task.Run(() =>
            {
                try
                {
                    List<string> samples;
                    int count = ConflictScanner.Scan(Config.SharedFolderPath, 8, TimeSpan.FromSeconds(15), out samples);
                    bool grew = count > _conflictCount;
                    _conflictCount = count;
                    _conflictSamples = samples;
                    if (grew)
                    {
                        RaiseNotice("warn", "发现 " + count + " 个冲突文件（两个人同时改了同一个文件）。两个版本都保留着，请到「同步」页处理。");
                        RaiseStateChanged();
                    }
                }
                catch (Exception ex)
                {
                    _log.Warn("扫描冲突文件失败：" + ex.Message);
                }
                finally
                {
                    Interlocked.Exchange(ref _conflictScanBusy, 0);
                }
            });
        }

        // ------------------------------------------------------------------
        // Setup actions
        // ------------------------------------------------------------------

        /// <summary>Creates the shared folder on this computer and returns the invite text for the others.</summary>
        public string CreateSharedFolder(string folderPath, string label, out string inviteText)
        {
            inviteText = null;
            if (_api == null || !IsCoreRunning) return "同步内核尚未启动。";
            try
            {
                string problem = PrepareFolderDirectory(ref folderPath);
                if (problem != null) return problem;
                if (Config.FolderId != null) return "这台电脑已经有共享文件夹了。";

                string id = "gamesync-" + Secrets.RandomToken(6, "abcdefghijklmnopqrstuvwxyz0123456789");
                string safeLabel = string.IsNullOrWhiteSpace(label) ? new DirectoryInfo(folderPath).Name : label.Trim();
                _api.SaveFolder(BuildFolderJson(id, safeLabel, folderPath, new[] { _ownDeviceId }));
                SaveControlFolder(id, new[] { _ownDeviceId });
                _api.SetIgnores(id, IgnoreRules.LoadTemplate(_paths.IgnoreTemplate));
                _api.Scan(id);

                Config.SharedFolderPath = folderPath;
                Config.FolderId = id;
                Config.FolderLabel = safeLabel;
                Config.IsInitiator = true;
                SaveConfig();

                inviteText = Invite.Encode(new InvitePayload
                {
                    Folder = new InviteFolder { Id = id, Label = safeLabel },
                    Initiator = new InvitePeer { DeviceId = _ownDeviceId, Name = Config.DeviceName, Octet = Config.IpOctet },
                });
                _log.Info("已创建共享文件夹 " + safeLabel + "（" + folderPath + "）");
                RaiseStateChanged();
                return null;
            }
            catch (Exception ex)
            {
                _log.Error("创建共享文件夹失败：" + ex.Message);
                return "创建共享文件夹失败：" + ex.Message;
            }
        }

        /// <summary>Joins the shared folder described by an invite; the initiator then has to approve this computer.</summary>
        public string JoinByInvite(string inviteText, string folderPath)
        {
            InvitePayload invite;
            try { invite = Invite.Decode(inviteText); }
            catch (FormatException ex) { return ex.Message; }
            if (_api == null || !IsCoreRunning) return "同步内核尚未启动。";
            if (invite.Initiator.DeviceId == _ownDeviceId) return "这是这台电脑自己生成的邀请码，要发给别的电脑使用。";
            if (Config.FolderId != null) return "这台电脑已经加入了一个共享文件夹。";
            try
            {
                string problem = PrepareFolderDirectory(ref folderPath);
                if (problem != null) return problem;

                _api.SaveDevice(BuildDeviceJson(
                    invite.Initiator.DeviceId,
                    invite.Initiator.Name + " [" + invite.Initiator.Octet + "]",
                    invite.Initiator.Octet,
                    introducer: true));
                _api.SaveFolder(BuildFolderJson(invite.Folder.Id, invite.Folder.Label, folderPath, new[] { _ownDeviceId, invite.Initiator.DeviceId }));
                SaveControlFolder(invite.Folder.Id, new[] { _ownDeviceId, invite.Initiator.DeviceId });
                _api.SetIgnores(invite.Folder.Id, IgnoreRules.LoadTemplate(_paths.IgnoreTemplate));

                Config.SharedFolderPath = folderPath;
                Config.FolderId = invite.Folder.Id;
                Config.FolderLabel = invite.Folder.Label;
                Config.IsInitiator = false;
                SaveConfig();
                _log.Info("已申请加入共享文件夹 " + invite.Folder.Label + "，等待发起人同意。");
                RaiseStateChanged();
                return null;
            }
            catch (Exception ex)
            {
                _log.Error("加入共享文件夹失败：" + ex.Message);
                return "加入共享文件夹失败：" + ex.Message;
            }
        }

        private JObject BuildDeviceJson(string deviceId, string name, int octet, bool introducer)
        {
            // Every link has its own address; the core tries them all and uses whichever connects.
            JArray addresses = new JArray();
            foreach (string address in _settings.AddressesForOctet(octet)) addresses.Add(address);
            addresses.Add("dynamic");
            return new JObject
            {
                ["deviceID"] = deviceId,
                ["name"] = name,
                ["addresses"] = addresses,
                ["compression"] = "metadata",
                ["introducer"] = introducer,
                ["skipIntroductionRemovals"] = false,
                ["introducedBy"] = "",
                ["paused"] = false,
                ["autoAcceptFolders"] = false,
                ["maxSendKbps"] = 0,
                ["maxRecvKbps"] = 0,
                ["maxRequestKiB"] = 0,
                ["untrusted"] = false,
                ["remoteGUIPort"] = 0,
                ["numConnections"] = 0,
            };
        }

        private static JObject BuildFolderJson(string id, string label, string path, string[] deviceIds)
        {
            JArray devices = new JArray();
            foreach (string deviceId in deviceIds)
            {
                devices.Add(new JObject { ["deviceID"] = deviceId, ["introducedBy"] = "", ["encryptionPassword"] = "" });
            }
            return new JObject
            {
                ["id"] = id,
                ["label"] = label,
                ["path"] = path,
                ["type"] = "sendreceive",
                ["rescanIntervalS"] = 60,
                ["fsWatcherEnabled"] = true,
                ["fsWatcherDelayS"] = 10,
                ["ignorePerms"] = false,
                ["autoNormalize"] = true,
                ["minDiskFree"] = new JObject { ["value"] = 1, ["type"] = "%" },
                ["versioning"] = new JObject
                {
                    ["type"] = "simple",
                    ["params"] = new JObject { ["keep"] = "5", ["cleanoutDays"] = "0" },
                },
                ["copiers"] = 0,
                ["hashers"] = 0,
                ["order"] = "random",
                ["ignoreDelete"] = false,
                ["maxConflicts"] = 10,
                ["paused"] = false,
                ["markerName"] = ".stfolder",
                ["devices"] = devices,
            };
        }

        /// <summary>
        /// The control folder carries the sync announcements, so it is never
        /// paused, notices new files at once and keeps no old versions.
        /// </summary>
        private JObject BuildControlFolderJson(string dataFolderId, string path, string[] deviceIds)
        {
            JObject folder = BuildFolderJson(ControlChannel.FolderIdFor(dataFolderId), "GameSyncHub 同步通知", path, deviceIds);
            folder["rescanIntervalS"] = 15;
            folder["fsWatcherDelayS"] = 1;
            folder["versioning"] = new JObject { ["type"] = "" };
            return folder;
        }

        private void SaveControlFolder(string dataFolderId, string[] deviceIds)
        {
            Directory.CreateDirectory(_paths.ControlDir);
            _api.SaveFolder(BuildControlFolderJson(dataFolderId, _paths.ControlDir, deviceIds));
        }

        private static string PrepareFolderDirectory(ref string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath)) return "请选择共享文件夹的位置。";
            try
            {
                folderPath = Path.GetFullPath(folderPath.Trim().TrimEnd('\\'));
                if (File.Exists(folderPath)) return "这个位置是一个文件，请选择文件夹。";
                Directory.CreateDirectory(folderPath);
                return null;
            }
            catch (Exception ex)
            {
                return "无法使用这个文件夹位置：" + ex.Message;
            }
        }

        // ------------------------------------------------------------------
        // Members
        // ------------------------------------------------------------------

        /// <summary>Initiator only: lets a pending computer into the shared folder.</summary>
        public string ApproveDevice(string deviceId)
        {
            if (_api == null || !IsCoreRunning) return "同步内核尚未启动。";
            if (Config.FolderId == null) return "这台电脑还没有共享文件夹。";
            try
            {
                JObject pending = _api.GetPendingDevices()[deviceId] as JObject;
                JObject existing = _api.GetDevice(deviceId);
                if (pending == null && existing == null) return "没有找到这台电脑的加入申请，它可能已经断开了。";

                string name = pending != null ? (string)pending["name"] : (string)existing?["name"];
                string address = pending != null ? (string)pending["address"] : null;
                int? octet = OctetFromName(name) ?? OctetFromAddress(address);
                if (octet.HasValue)
                {
                    string clash = _snapshot.Members.FirstOrDefault(m => m.Octet == octet.Value)?.Name;
                    if (clash != null) return "编号 " + octet.Value + " 已经被「" + clash + "」使用，请让对方的电脑换一个编号后重新申请。";
                }
                string finalName = octet.HasValue && !OctetInNameRegex.IsMatch(name ?? "") ? (name ?? "新成员") + " [" + octet.Value + "]" : name;
                JObject device;
                if (existing != null)
                {
                    existing["paused"] = false;
                    device = existing;
                }
                else
                {
                    device = BuildDeviceJson(deviceId, finalName ?? "新成员", octet ?? 0, introducer: false);
                    if (!octet.HasValue) device["addresses"] = new JArray("dynamic");
                }
                _api.SaveDevice(device);

                foreach (JObject shared in new[] { _api.GetFolder(Config.FolderId), _api.GetFolder(ControlFolderId) })
                {
                    if (shared == null) continue;
                    JArray sharedWith = shared["devices"] as JArray ?? new JArray();
                    if (sharedWith.Any(d => (string)d["deviceID"] == deviceId)) continue;
                    sharedWith.Add(new JObject { ["deviceID"] = deviceId, ["introducedBy"] = "", ["encryptionPassword"] = "" });
                    shared["devices"] = sharedWith;
                    _api.SaveFolder(shared);
                }
                lock (_dismissedPending) _dismissedPending.Remove(deviceId);
                // Agreeing to a new member includes handing over the folder as it is now.
                _sync.StartInitialDelivery(deviceId);
                _log.Info("已同意「" + (finalName ?? deviceId) + "」加入共享文件夹。");
                RaiseStateChanged();
                return null;
            }
            catch (Exception ex)
            {
                _log.Error("同意成员加入失败：" + ex.Message);
                return "同意成员加入失败：" + ex.Message;
            }
        }

        public void DismissPending(string deviceId)
        {
            lock (_dismissedPending) _dismissedPending.Add(deviceId);
            RaiseStateChanged();
        }

        public string RemoveMember(string deviceId)
        {
            if (_api == null || !IsCoreRunning) return "同步内核尚未启动。";
            if (deviceId == _ownDeviceId) return "不能移除本机。";
            try
            {
                _api.DeleteDevice(deviceId);
                _sync.ForgetDevice(deviceId);
                _log.Info("已移除成员 " + DescribeDevice(_api, deviceId) + "。");
                RaiseStateChanged();
                return null;
            }
            catch (Exception ex)
            {
                return "移除成员失败：" + ex.Message;
            }
        }

        public void SetDevicePaused(string deviceId, bool paused)
        {
            if (_api == null) return;
            if (paused) _api.PauseDevice(deviceId);
            else _api.ResumeDevice(deviceId);
            RaiseStateChanged();
        }

        /// <summary>
        /// Makes Syncthing dial every disconnected member right away instead
        /// of waiting for its own retry timer. Used when a link comes up.
        /// </summary>
        public void NudgeReconnect(bool force = false)
        {
            SyncthingApi api = _api;
            if (api == null) return;
            int now = Environment.TickCount;
            if (!force && unchecked(now - _lastNudgeTickCount) < 10000) return;
            _lastNudgeTickCount = now;
            Task.Run(() =>
            {
                List<string> targets = _snapshot.Members.Where(m => !m.Connected && !m.Paused).Select(m => m.DeviceId).ToList();
                foreach (string id in targets)
                {
                    try { api.PauseDevice(id); } catch { /* ignore */ }
                }
                Thread.Sleep(300);
                foreach (string id in targets)
                {
                    try { api.ResumeDevice(id); } catch { /* ignore */ }
                }
            });
        }

        // ------------------------------------------------------------------
        // Settings
        // ------------------------------------------------------------------

        public string GetIgnoresText()
        {
            string template = string.Join("\n", IgnoreRules.LoadTemplate(_paths.IgnoreTemplate));
            if (_api == null || Config.FolderId == null) return template;
            try { return string.Join("\n", _api.GetIgnores(Config.FolderId)); }
            catch (Exception ex)
            {
                return template + "\n// 读取当前规则失败：" + ex.Message;
            }
        }

        public string SetIgnoresText(string text)
        {
            if (_api == null || Config.FolderId == null) return "还没有共享文件夹。";
            try
            {
                _api.SetIgnores(Config.FolderId, IgnoreRules.FromText(text));
                _log.Info("排除规则已更新。");
                return null;
            }
            catch (Exception ex)
            {
                return "规则没有被接受：" + ex.Message;
            }
        }

        public string ResetIgnoresToTemplate() => SetIgnoresText(string.Join("\n", IgnoreRules.LoadTemplate(_paths.IgnoreTemplate)));

        public string SetAllowOtherNetworks(bool allow)
        {
            Config.AllowOtherNetworks = allow;
            SaveConfig();
            if (_api == null || !IsCoreRunning) return null;
            try
            {
                _api.PatchOptions(new JObject
                {
                    ["globalAnnounceEnabled"] = allow,
                    ["relaysEnabled"] = allow,
                    ["natEnabled"] = allow,
                    ["stunServer"] = allow ? "default" : "",
                });
                if (_api.RequiresRestart()) RestartCore();
                return null;
            }
            catch (Exception ex)
            {
                return "应用设置失败：" + ex.Message;
            }
        }

        public string SetStartWithWindows(bool enabled)
        {
            Config.StartWithWindows = enabled;
            SaveConfig();
            try
            {
                AutoStart.Set(enabled, Path.Combine(_paths.AppDir, "GameSyncHub.exe"));
                return null;
            }
            catch (Exception ex)
            {
                _log.Warn("设置开机自启失败：" + ex.Message);
                return "设置开机自启失败：" + ex.Message;
            }
        }

        public string OpenSharedFolder()
        {
            try
            {
                Shell.OpenDirectory(Config.SharedFolderPath);
                return null;
            }
            catch (Exception ex)
            {
                return "无法打开共享文件夹：" + ex.Message;
            }
        }

        public string OpenSyncthingGui()
        {
            if (_api == null) return "同步内核尚未启动。";
            try
            {
                Shell.OpenLoopbackUrl(_api.GuiUrl);
                return null;
            }
            catch (Exception ex)
            {
                _log.Warn("打开管理页面失败：" + ex.Message);
                return "无法打开管理页面：" + ex.Message;
            }
        }

        public static void OpenBluetoothSettings() => Shell.OpenBluetoothSettings();

        // ------------------------------------------------------------------
        // Network initialization
        // ------------------------------------------------------------------

        public Task<NetworkInitResult> RunNetworkInitAsync(bool undo)
        {
            return Task.Run(() =>
            {
                if (Interlocked.Exchange(ref _networkInitRunning, 1) == 1) return _networkInit ?? NetworkInitResult.Failed("网络设置正在进行中。");
                try
                {
                    NetworkInitResult result = _settings.LoopbackMode
                        ? NetworkInitResult.Failed("单机测试模式不需要网络初始化。")
                        : NetworkInit.RunElevated(_paths, BuildNetworkPlan(), undo);
                    result.TakenAt = DateTime.Now;
                    if (!result.UserCancelled) _networkInit = result;
                    if (result.Ok)
                    {
                        if (undo)
                        {
                            Config.NetworkInitSyncthingPath = null;
                            Config.NetworkInitTime = null;
                        }
                        else
                        {
                            Config.NetworkInitSyncthingPath = _paths.SyncthingExe;
                            Config.NetworkInitTime = result.TakenAt;
                        }
                        SaveConfig();
                    }
                    _log.Info("网络初始化（" + result.Mode + "）" + (result.Ok ? "完成。" : "没有完成：" + string.Join("；", result.Errors)));
                    RaiseNotice(result.Ok ? "info" : "error",
                        result.Ok
                            ? (undo ? "已撤销网络设置。" : "网络初始化完成，防火墙和固定地址都已就绪。")
                            : "网络初始化没有完成：" + string.Join("；", result.Errors));
                    RaiseStateChanged();
                    return result;
                }
                finally
                {
                    _networkInitCheckedAtUtc = DateTime.UtcNow;
                    Interlocked.Exchange(ref _networkInitRunning, 0);
                }
            });
        }

        /// <summary>Read-only status (no UAC), cached for a minute.</summary>
        public Task<NetworkInitResult> QueryNetworkStateAsync()
        {
            return Task.Run(() =>
            {
                if (_networkInit != null && DateTime.UtcNow - _networkInitCheckedAtUtc < TimeSpan.FromSeconds(60)) return _networkInit;
                if (Interlocked.Exchange(ref _networkInitRunning, 1) == 1) return _networkInit ?? NetworkInitResult.Failed("网络检查正在进行中。");
                try
                {
                    NetworkInitResult result = _settings.LoopbackMode
                        ? NetworkInitResult.Failed("单机测试模式不需要网络初始化。")
                        : NetworkInit.RunCheck(_paths, BuildNetworkPlan());
                    result.TakenAt = DateTime.Now;
                    _networkInit = result;
                    _networkInitCheckedAtUtc = DateTime.UtcNow;
                    RaiseStateChanged();
                    return result;
                }
                finally
                {
                    Interlocked.Exchange(ref _networkInitRunning, 0);
                }
            });
        }

        /// <summary>One fixed address per link kind, plus the ranges the ping rule accepts.</summary>
        private NetworkInitRequest BuildNetworkPlan() => new NetworkInitRequest
        {
            WiredIp = Config.OwnAddress,
            BluetoothIp = Config.BluetoothAddress,
            UsbIp = Config.UsbAddress,
            FirewallScopes = Config.FirewallScopes,
        };

        /// <summary>The firewall rule is tied to a file path; moving or renaming the app folder invalidates it.</summary>
        public bool NetworkInitNeedsRedo => Config.NetworkInitTime != null &&
            !string.Equals(Config.NetworkInitSyncthingPath, _paths.SyncthingExe, StringComparison.OrdinalIgnoreCase);

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        /// <summary>
        /// The member's addresses inside our ranges (cable, Bluetooth, USB / Type-C), or the
        /// first other static address when there is none.
        /// </summary>
        private List<PeerEndpoint> ExtractEndpoints(JObject device)
        {
            List<PeerEndpoint> managed = new List<PeerEndpoint>();
            PeerEndpoint fallback = null;
            JArray addresses = device["addresses"] as JArray;
            if (addresses == null) return managed;
            string id = (string)device["deviceID"];
            string name = (string)device["name"];
            foreach (JToken token in addresses)
            {
                Match match = TcpAddressRegex.Match((string)token ?? "");
                if (!match.Success) continue;
                IPAddress ip;
                int port;
                if (!IPAddress.TryParse(match.Groups["host"].Value.Trim('[', ']'), out ip)) continue;
                if (!int.TryParse(match.Groups["port"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out port)) continue;
                PeerEndpoint endpoint = new PeerEndpoint
                {
                    DeviceId = id,
                    Name = name,
                    Ip = ip,
                    Port = port,
                    Kind = _settings.KindOfAddress(ip),
                };
                if (_settings.IsManagedEndpoint(ip, port))
                {
                    endpoint.Octet = _settings.OctetOfEndpoint(ip, port);
                    managed.Add(endpoint);
                }
                else if (fallback == null)
                {
                    fallback = endpoint;
                }
            }
            if (managed.Count == 0 && fallback != null) managed.Add(fallback);
            return managed;
        }

        private int? OctetFromName(string name)
        {
            Match match = OctetInNameRegex.Match(name ?? "");
            int octet;
            return match.Success && int.TryParse(match.Groups[1].Value, out octet) ? (int?)octet : null;
        }

        private int? OctetFromAddress(string address)
        {
            IPAddress ip = ParseRemoteHost(address);
            if (ip == null) return null;
            int port = 0;
            int colon = (address ?? "").LastIndexOf(':');
            if (colon >= 0) int.TryParse(address.Substring(colon + 1), out port);
            return _settings.OctetOfEndpoint(ip, port);
        }

        private static IPAddress ParseRemoteHost(string remoteAddress)
        {
            if (string.IsNullOrWhiteSpace(remoteAddress)) return null;
            string text = remoteAddress.Trim();
            int cut = text.LastIndexOf(':');
            string host = cut >= 0 ? text.Substring(0, cut) : text;
            IPAddress ip;
            return IPAddress.TryParse(host.Trim('[', ']'), out ip) ? ip : null;
        }

        /// <summary>The link of a live connection: by address range for our own addresses, by Windows route otherwise.</summary>
        private LinkKind LinkKindOf(IPAddress remote)
        {
            LinkKind byRange = _settings.KindOfAddress(remote);
            if (byRange != LinkKind.None) return byRange;
            return _linkMonitor != null ? _linkMonitor.GetLinkKind(remote) : LinkKind.Other;
        }

        internal void RaiseStateChanged() => StateChanged?.Invoke();

        public void Dispose()
        {
            _stopping = true;
            _cts.Cancel();
            try { _pollTask?.Wait(TimeSpan.FromSeconds(3)); } catch { /* ignore */ }
            try { _conflictTask?.Wait(TimeSpan.FromSeconds(3)); } catch { /* ignore */ }
            _linkMonitor?.Dispose();
            try { StopCore(); } catch (Exception ex) { _log.Error("停止同步内核失败：" + ex.Message); }
            _cts.Dispose();
            _log.Dispose();
        }
    }
}
