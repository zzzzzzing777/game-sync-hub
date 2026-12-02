using System;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;

namespace GameSyncHub.Core
{
    public enum NicKind { Unknown, BluetoothPan, Wired, Usb, Wifi, Virtual, Loopback }

    /// <summary>
    /// Decides what a network adapter is from the names Windows reports for it.
    /// Pure logic so it can be unit-tested without touching the system.
    /// </summary>
    public static class NicClassifier
    {
        // Substrings (lower-case) seen in descriptions of adapters that are
        // never one of our links: VPNs, tunnels, virtual switches, WAN miniports.
        private static readonly string[] VirtualMarkers =
        {
            "virtual", "vpn", "wintun", "tap-", "tap ", "tunnel", "hyper-v", "vmware", "virtualbox",
            "loopback", "wan miniport", "kernel debug", "npcap", "docker", "wsl", "vethernet", "teredo",
            "isatap", "filter", "bluetooth device (rfcomm", "6to4", "packet scheduler",
        };

        // A USB / Type-C link between two computers (Thunderbolt, USB4, a bridge cable)
        // names USB in its description but has no network port of its own.
        private static readonly string[] UsbMarkers = { "usb", "type-c", "thunderbolt", "usb4", "ncm" };
        // A USB or Type-C adapter with an RJ45 socket is an ordinary Ethernet port to us.
        private static readonly string[] EthernetMarkers = { "ethernet", "gbe", "gigabit", "10/100", "1000", "rj45", "base-t" };
        private static readonly Regex LanWord = new Regex(@"\blan\b", RegexOptions.CultureInvariant);

        public static NicKind Classify(string description, string name, NetworkInterfaceType type)
        {
            string d = (description ?? "").ToLowerInvariant();
            string n = (name ?? "").ToLowerInvariant();
            if (type == NetworkInterfaceType.Loopback) return NicKind.Loopback;

            // Checked first: Windows reports the Bluetooth PAN adapter with the
            // same hardware type as Ethernet, so the type alone is not enough.
            if (d.IndexOf("personal area network", StringComparison.Ordinal) >= 0 ||
                n.IndexOf("蓝牙网络连接", StringComparison.Ordinal) >= 0 ||
                n.IndexOf("bluetooth network connection", StringComparison.Ordinal) >= 0)
            {
                return NicKind.BluetoothPan;
            }

            foreach (string marker in VirtualMarkers)
            {
                if (d.IndexOf(marker, StringComparison.Ordinal) >= 0) return NicKind.Virtual;
            }
            if (type == NetworkInterfaceType.Tunnel || type == NetworkInterfaceType.Unknown && d.Length == 0) return NicKind.Virtual;

            if (type == NetworkInterfaceType.Wireless80211) return NicKind.Wifi;

            bool ethernet = false;
            switch (type)
            {
                case NetworkInterfaceType.Ethernet:
                case NetworkInterfaceType.Ethernet3Megabit:
                case NetworkInterfaceType.FastEthernetT:
                case NetworkInterfaceType.FastEthernetFx:
                case NetworkInterfaceType.GigabitEthernet:
                    ethernet = true;
                    break;
            }
            if (!ethernet && (d.IndexOf("ethernet", StringComparison.Ordinal) >= 0 || d.IndexOf("gbe", StringComparison.Ordinal) >= 0 ||
                d.IndexOf("baseboard", StringComparison.Ordinal) >= 0))
            {
                ethernet = true;
            }
            if (!ethernet) return NicKind.Unknown;
            return IsUsbDirect(description) ? NicKind.Usb : NicKind.Wired;
        }

        /// <summary>
        /// True for an Ethernet-like adapter that is a USB cable between two
        /// computers (Thunderbolt / USB4 networking, a USB bridge cable, a
        /// USB NCM link) rather than a network adapter with a socket.
        /// </summary>
        public static bool IsUsbDirect(string description)
        {
            string d = (description ?? "").ToLowerInvariant();
            if (!UsbMarkers.Any(d.Contains)) return false;
            if (EthernetMarkers.Any(d.Contains)) return false;
            return !LanWord.IsMatch(d);
        }
    }
}
