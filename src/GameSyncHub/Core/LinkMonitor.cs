using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace GameSyncHub.Core
{
    public enum LinkKind { None, Wired, Bluetooth, Usb, Wifi, Other, Test }

    public sealed class LinkInfo
    {
        public bool AdapterPresent;
        public bool IsUp;
        public string AdapterName;
        public string Address;      // first IPv4 address, or null
        public string Speed;        // human readable, or null
        public string Detail;       // adapter description
    }

    /// <summary>One address a member can be reached at. A member has one per link kind in real mode.</summary>
    public sealed class PeerEndpoint
    {
        public string DeviceId;
        public string Name;
        public IPAddress Ip;
        public int Port;
        public int? Octet;
        /// <summary>Link the address belongs to (None when the address is outside the managed ranges).</summary>
        public LinkKind Kind;
    }

    public sealed class PeerLinkState
    {
        public string DeviceId;
        public bool Reachable;
        /// <summary>Best link the member answers on; None when it does not answer.</summary>
        public LinkKind ViaLink;
        /// <summary>Every link the member answered on.</summary>
        public IReadOnlyList<LinkKind> Links = Array.Empty<LinkKind>();
    }

    public sealed class LinkSnapshot
    {
        public LinkInfo Bluetooth = new LinkInfo();
        public LinkInfo Wired = new LinkInfo();
        public LinkInfo Usb = new LinkInfo();
        public IReadOnlyList<LinkInfo> WiredAdapters = Array.Empty<LinkInfo>();
        public IReadOnlyList<LinkInfo> UsbAdapters = Array.Empty<LinkInfo>();
        public IReadOnlyList<PeerLinkState> Peers = Array.Empty<PeerLinkState>();
        public DateTime TakenAt;

        public static readonly LinkSnapshot Empty = new LinkSnapshot();

        /// <summary>The quickest link that is up right now.</summary>
        public LinkKind ActiveLink
        {
            get
            {
                if (Wired.IsUp) return LinkKind.Wired;
                if (Usb.IsUp) return LinkKind.Usb;
                if (Bluetooth.IsUp) return LinkKind.Bluetooth;
                return LinkKind.None;
            }
        }
    }

    /// <summary>
    /// Watches the Ethernet, USB and Bluetooth PAN adapters and probes the
    /// other members' sync ports on each of their addresses. Runs its own
    /// loop on a thread pool thread; callers read <see cref="Current"/> and
    /// subscribe to <see cref="LinkChanged"/>.
    /// </summary>
    public sealed class LinkMonitor : IDisposable
    {
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
        private static readonly int ProbeTimeoutMs = 500;
        private static readonly TimeSpan KeepAliveEvery = TimeSpan.FromSeconds(20);

        private readonly Action<string> _log;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly object _peerGate = new object();
        private Task _loop;
        private PeerEndpoint[] _peers = new PeerEndpoint[0];
        private volatile LinkSnapshot _current = LinkSnapshot.Empty;
        private DateTime _lastKeepAliveUtc = DateTime.MinValue;

        public LinkMonitor(Action<string> log)
        {
            _log = log ?? (message => { });
        }

        public event Action<LinkSnapshot, string> LinkChanged;

        public LinkSnapshot Current => _current;

        public void SetPeers(IEnumerable<PeerEndpoint> peers)
        {
            lock (_peerGate) _peers = (peers ?? Enumerable.Empty<PeerEndpoint>()).Where(p => p != null && p.Ip != null).ToArray();
        }

        public void Start()
        {
            if (_loop != null) return;
            _loop = Task.Run(() => LoopAsync(_cts.Token));
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await TickAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _log("链路监测出错：" + ex.Message);
                }
                try { await Task.Delay(Interval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>Reads the adapters once, probes the peers and publishes a new snapshot.</summary>
        public async Task<LinkSnapshot> TickAsync(CancellationToken ct)
        {
            PeerEndpoint[] peers;
            lock (_peerGate) peers = _peers;

            List<LinkInfo> wiredAdapters = new List<LinkInfo>();
            List<LinkInfo> usbAdapters = new List<LinkInfo>();
            LinkInfo bluetooth = new LinkInfo();
            List<NetworkInterface> all = new List<NetworkInterface>();
            try
            {
                all.AddRange(NetworkInterface.GetAllNetworkInterfaces());
            }
            catch (Exception ex)
            {
                _log("读取网卡列表失败：" + ex.Message);
            }

            foreach (NetworkInterface nic in all)
            {
                NicKind kind = NicClassifier.Classify(nic.Description, nic.Name, nic.NetworkInterfaceType);
                if (kind != NicKind.Wired && kind != NicKind.Usb && kind != NicKind.BluetoothPan) continue;
                LinkInfo info = Describe(nic);
                if (kind == NicKind.Wired) wiredAdapters.Add(info);
                else if (kind == NicKind.Usb) usbAdapters.Add(info);
                else bluetooth = info;
            }

            LinkSnapshot snapshot = new LinkSnapshot
            {
                Bluetooth = bluetooth,
                Wired = wiredAdapters.FirstOrDefault(w => w.IsUp) ?? wiredAdapters.FirstOrDefault() ?? new LinkInfo(),
                Usb = usbAdapters.FirstOrDefault(w => w.IsUp) ?? usbAdapters.FirstOrDefault() ?? new LinkInfo(),
                WiredAdapters = wiredAdapters,
                UsbAdapters = usbAdapters,
                TakenAt = DateTime.Now,
            };

            // Probe every address in parallel: a short TCP connect to the member's sync port.
            Task<bool>[] probes = new Task<bool>[peers.Length];
            for (int i = 0; i < peers.Length; i++)
            {
                PeerEndpoint peer = peers[i];
                probes[i] = ProbeAsync(peer.Ip, peer.Port, ProbeTimeoutMs, ct);
            }
            try { await Task.WhenAll(probes).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch { /* individual probe failures surface as "not reachable" below */ }

            Dictionary<string, PeerLinkState> states = new Dictionary<string, PeerLinkState>(StringComparer.Ordinal);
            for (int i = 0; i < peers.Length; i++)
            {
                PeerEndpoint peer = peers[i];
                PeerLinkState state;
                if (!states.TryGetValue(peer.DeviceId, out state))
                {
                    state = new PeerLinkState { DeviceId = peer.DeviceId };
                    states[peer.DeviceId] = state;
                }
                bool reachable = probes[i].Status == TaskStatus.RanToCompletion && probes[i].Result;
                if (!reachable) continue;
                LinkKind kind = peer.Kind != LinkKind.None ? peer.Kind : GetLinkKind(peer.Ip);
                if (!state.Links.Contains(kind)) state.Links = state.Links.Concat(new[] { kind }).ToArray();
                state.Reachable = true;
            }
            foreach (PeerLinkState state in states.Values)
            {
                state.ViaLink = state.Links.Count == 0 ? LinkKind.None : state.Links.OrderBy(Rank).Last();
            }
            snapshot.Peers = states.Values.ToList();

            LinkSnapshot previous = _current;
            _current = snapshot;

            // Keep a Bluetooth PAN busy so Windows does not drop it for being idle.
            if (snapshot.Bluetooth.IsUp && DateTime.UtcNow - _lastKeepAliveUtc > KeepAliveEvery)
            {
                _lastKeepAliveUtc = DateTime.UtcNow;
                HashSet<string> onBluetooth = new HashSet<string>(
                    snapshot.Peers.Where(p => p.Links.Contains(LinkKind.Bluetooth)).Select(p => p.DeviceId), StringComparer.Ordinal);
                foreach (PeerEndpoint peer in peers)
                {
                    if (onBluetooth.Contains(peer.DeviceId) && peer.Kind == LinkKind.Bluetooth) KeepAlive(peer.Ip);
                }
            }

            string change = DescribeChange(previous, snapshot);
            if (change != null)
            {
                _log("链路变化：" + change);
                LinkChanged?.Invoke(snapshot, change);
            }
            return snapshot;
        }

        private static int Rank(LinkKind kind)
        {
            switch (kind)
            {
                case LinkKind.Wired: return 5;
                case LinkKind.Usb: return 4;
                case LinkKind.Wifi: return 3;
                case LinkKind.Bluetooth: return 2;
                default: return 1;
            }
        }

        private static string DescribeChange(LinkSnapshot before, LinkSnapshot after)
        {
            if (before == LinkSnapshot.Empty) return null;
            if (before.Wired.IsUp != after.Wired.IsUp) return after.Wired.IsUp ? "wired-up" : "wired-down";
            if (before.Usb.IsUp != after.Usb.IsUp) return after.Usb.IsUp ? "usb-up" : "usb-down";
            if (before.Bluetooth.IsUp != after.Bluetooth.IsUp) return after.Bluetooth.IsUp ? "bluetooth-up" : "bluetooth-down";
            return null;
        }

        private static LinkInfo Describe(NetworkInterface nic)
        {
            LinkInfo info = new LinkInfo { AdapterPresent = true, AdapterName = nic.Name, Detail = nic.Description };
            try { info.IsUp = nic.OperationalStatus == OperationalStatus.Up; }
            catch { info.IsUp = false; }
            try
            {
                info.Address = nic.GetIPProperties().UnicastAddresses
                    .Where(u => u.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    .Select(u => u.Address.ToString())
                    .FirstOrDefault();
            }
            catch { /* no address readable */ }
            if (info.IsUp)
            {
                try { info.Speed = FormatSpeed(nic.Speed); }
                catch { info.Speed = null; }
            }
            return info;
        }

        public static string FormatSpeed(long bitsPerSecond)
        {
            if (bitsPerSecond <= 0) return null;
            if (bitsPerSecond >= 1_000_000_000) return (bitsPerSecond / 1_000_000_000.0).ToString("0.##") + " Gbps";
            if (bitsPerSecond >= 1_000_000) return (bitsPerSecond / 1_000_000.0).ToString("0.##") + " Mbps";
            if (bitsPerSecond >= 1_000) return (bitsPerSecond / 1_000.0).ToString("0.##") + " Kbps";
            return bitsPerSecond + " bps";
        }

        private static async Task<bool> ProbeAsync(IPAddress ip, int port, int timeoutMs, CancellationToken ct)
        {
            TcpClient client = new TcpClient();
            Task connect = null;
            try
            {
                using (ct.Register(() => { try { client.Close(); } catch { } }))
                {
                    connect = client.ConnectAsync(ip, port);
                    Task finished = await Task.WhenAny(connect, Task.Delay(timeoutMs, ct)).ConfigureAwait(false);
                    return finished == connect && client.Connected;
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                try { client.Close(); } catch { }
            }
        }

        private static void KeepAlive(IPAddress target)
        {
            try
            {
                using (Ping ping = new Ping())
                {
                    ping.Send(target, 1500);
                }
            }
            catch
            {
                // A lost keep-alive is not an error; the next probe reports the state.
            }
        }

        /// <summary>Which local link Windows would use to reach <paramref name="target"/> (for addresses outside our ranges).</summary>
        public LinkKind GetLinkKind(IPAddress target)
        {
            if (target == null) return LinkKind.None;
            if (IPAddress.IsLoopback(target)) return LinkKind.Test;
            if (target.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return LinkKind.Other;
            try
            {
                int index = GetBestInterfaceIndex(target);
                if (index < 0) return LinkKind.None;
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    IPv4InterfaceProperties props;
                    try { props = nic.GetIPProperties().GetIPv4Properties(); }
                    catch { continue; }
                    if (props == null || props.Index != index) continue;
                    switch (NicClassifier.Classify(nic.Description, nic.Name, nic.NetworkInterfaceType))
                    {
                        case NicKind.BluetoothPan: return LinkKind.Bluetooth;
                        case NicKind.Wired: return LinkKind.Wired;
                        case NicKind.Usb: return LinkKind.Usb;
                        case NicKind.Wifi: return LinkKind.Wifi;
                        default: return LinkKind.Other;
                    }
                }
            }
            catch
            {
                // fall through
            }
            return LinkKind.Other;
        }

        private static int GetBestInterfaceIndex(IPAddress target)
        {
            SOCKADDR_IN destination = new SOCKADDR_IN { Family = 2 }; // AF_INET
            byte[] bytes = target.GetAddressBytes();
            destination.A0 = bytes[0];
            destination.A1 = bytes[1];
            destination.A2 = bytes[2];
            destination.A3 = bytes[3];
            int index;
            int result = GetBestInterfaceEx(ref destination, out index);
            return result == 0 ? index : -1;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SOCKADDR_IN
        {
            public ushort Family;
            public ushort Port;
            public byte A0, A1, A2, A3;
            public ulong Padding;
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern int GetBestInterfaceEx(ref SOCKADDR_IN destination, out int bestIfIndex);

        public void Dispose()
        {
            _cts.Cancel();
            try { _loop?.Wait(TimeSpan.FromSeconds(3)); } catch { /* ignore */ }
            _cts.Dispose();
        }
    }
}
