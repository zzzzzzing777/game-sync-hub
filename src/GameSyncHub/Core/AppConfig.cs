using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace GameSyncHub.Core
{
    /// <summary>
    /// Everything the hub needs to remember between runs, stored as JSON in
    /// %LOCALAPPDATA%\GameSyncHub\config.json.
    /// </summary>
    public sealed class AppConfig
    {
        public const int MinOctet = 11;
        public const int MaxOctet = 99;

        /// <summary>Changes stay here until 数据同步 is pressed; other members may accept or decline.</summary>
        public const string ManualMode = "manual";
        /// <summary>Every change syncs by itself.</summary>
        public const string AutoMode = "auto";

        private const int MaxRememberedOffers = 300;
        private static readonly Regex PrefixRegex = new Regex(@"^\d{1,3}\.\d{1,3}\.\d{1,3}\.$", RegexOptions.CultureInvariant);

        public int SchemaVersion { get; set; } = 1;

        /// <summary>Display name of this computer, shown to the other members.</summary>
        public string DeviceName { get; set; } = Environment.MachineName;

        /// <summary>Last number of this computer's fixed addresses (10.77.0.N, 10.77.1.N, 10.77.2.N).</summary>
        public int IpOctet { get; set; } = MinOctet;

        /// <summary>Network ports and USB/Type-C network adapters plugged into a cable (first three octets, with the trailing dot).</summary>
        public string AddressPrefix { get; set; } = "10.77.0.";
        /// <summary>Bluetooth personal area network.</summary>
        public string BluetoothAddressPrefix { get; set; } = "10.77.1.";
        /// <summary>USB / Type-C direct links (Thunderbolt, USB4, bridge cables).</summary>
        public string UsbAddressPrefix { get; set; } = "10.77.2.";
        public int SyncPort { get; set; } = 22000;

        /// <summary>Local path of the shared folder; null until setup is done.</summary>
        public string SharedFolderPath { get; set; }
        public string FolderId { get; set; }
        public string FolderLabel { get; set; }

        /// <summary>True when this computer created the shared folder.</summary>
        public bool IsInitiator { get; set; }

        /// <summary><see cref="ManualMode"/> (default) or <see cref="AutoMode"/>.</summary>
        public string SyncMode { get; set; } = ManualMode;

        /// <summary>Ids of the sync offers this computer already answered, so an answered offer never asks again.</summary>
        public List<string> HandledOffers { get; set; } = new List<string>();

        /// <summary>Allow sync over other networks (Wi-Fi / internet) in addition to the three local links.</summary>
        public bool AllowOtherNetworks { get; set; }
        public bool StartWithWindows { get; set; } = true;
        public bool CloseToTray { get; set; } = true;

        public int GuiPort { get; set; } = 18384;
        public string GuiUser { get; set; } = "admin";
        public string GuiPassword { get; set; }

        /// <summary>Path of syncthing.exe the firewall rule was created for; the rule must be redone when the app moves.</summary>
        public string NetworkInitSyncthingPath { get; set; }
        public DateTime? NetworkInitTime { get; set; }

        public bool SetupDone { get; set; }
        public DateTime? FirstRunTime { get; set; }

        [JsonIgnore]
        public string OwnAddress => AddressPrefix + IpOctet.ToString(CultureInfo.InvariantCulture);
        [JsonIgnore]
        public string BluetoothAddress => BluetoothAddressPrefix + IpOctet.ToString(CultureInfo.InvariantCulture);
        [JsonIgnore]
        public string UsbAddress => UsbAddressPrefix + IpOctet.ToString(CultureInfo.InvariantCulture);
        [JsonIgnore]
        public bool ManualSync => SyncMode != AutoMode;
        [JsonIgnore]
        public string SyncthingDeviceName => DeviceName + " [" + IpOctet.ToString(CultureInfo.InvariantCulture) + "]";

        /// <summary>Every fixed address of this computer: cable, Bluetooth, USB / Type-C.</summary>
        [JsonIgnore]
        public IReadOnlyList<string> AllAddresses => new[] { OwnAddress, BluetoothAddress, UsbAddress };

        /// <summary>Address ranges the ping firewall rule accepts (one per link, so the links can be used at the same time).</summary>
        [JsonIgnore]
        public string FirewallScopes => AddressPrefix + "0/24," + BluetoothAddressPrefix + "0/24," + UsbAddressPrefix + "0/24";

        public bool IsHandledOffer(string offerId) => offerId != null && HandledOffers.Contains(offerId);

        public void MarkOfferHandled(string offerId)
        {
            if (string.IsNullOrEmpty(offerId) || HandledOffers.Contains(offerId)) return;
            HandledOffers.Add(offerId);
            while (HandledOffers.Count > MaxRememberedOffers) HandledOffers.RemoveAt(0);
        }

        public static AppConfig New()
        {
            return new AppConfig { GuiPassword = Secrets.RandomToken(16), FirstRunTime = DateTime.Now };
        }

        public static AppConfig Load(string path)
        {
            if (!File.Exists(path)) return New();
            try
            {
                AppConfig config = JsonConvert.DeserializeObject<AppConfig>(File.ReadAllText(path));
                if (config == null) return New();
                config.GuiPassword = config.GuiPassword ?? Secrets.RandomToken(16);
                if (string.IsNullOrWhiteSpace(config.DeviceName)) config.DeviceName = Environment.MachineName;
                if (config.IpOctet < MinOctet || config.IpOctet > AppConfig.MaxOctet) config.IpOctet = MinOctet;
                if (!PrefixRegex.IsMatch(config.AddressPrefix ?? "")) config.AddressPrefix = "10.77.0.";
                if (!PrefixRegex.IsMatch(config.BluetoothAddressPrefix ?? "")) config.BluetoothAddressPrefix = "10.77.1.";
                if (!PrefixRegex.IsMatch(config.UsbAddressPrefix ?? "")) config.UsbAddressPrefix = "10.77.2.";
                if (config.SyncMode != AutoMode) config.SyncMode = ManualMode;
                config.HandledOffers = config.HandledOffers ?? new List<string>();
                return config;
            }
            catch (Exception)
            {
                // A damaged config must not block the app: keep the broken file for
                // inspection and start from a fresh one.
                try { File.Copy(path, path + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")); }
                catch { /* best effort */ }
                return New();
            }
        }

        public void Save(string path)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonConvert.SerializeObject(this, Formatting.Indented), new UTF8Encoding(false));
            if (File.Exists(path))
            {
                File.Replace(temp, path, null);
            }
            else
            {
                File.Move(temp, path);
            }
        }
    }
}
