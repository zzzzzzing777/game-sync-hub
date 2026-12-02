using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using GameSyncHub.Core;
using Newtonsoft.Json.Linq;

namespace GameSyncHub.SelfTest
{
    /// <summary>
    /// End-to-end check of GameSyncHub.Core on one machine. Three real
    /// Syncthing instances stand in for three computers; every address points
    /// at 127.0.0.1 so nothing touches the firewall or the real network.
    ///
    ///   GameSyncHub.SelfTest.exe [--keep]     (--keep: leave the work folder behind)
    ///
    /// The app folder is dist\GameSyncHub next to the project, the work folder
    /// is artifacts\selftest-work below the current directory; neither can be
    /// changed from the outside.
    /// </summary>
    internal static class Program
    {
        private const int OctetA = 11;
        private const int OctetB = 12;
        private const int OctetC = 13;

        private static int _passed;
        private static int _failed;
        private static string _logFile;
        private static readonly object _consoleGate = new object();

        private static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            bool keep = Array.IndexOf(args, "--keep") >= 0;
            string appDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "dist", "GameSyncHub"));
            string workDir = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "artifacts", "selftest-work"));
            Directory.CreateDirectory(workDir);
            _logFile = Path.Combine(workDir, "selftest.log");
            File.WriteAllText(_logFile, "");

            Say("GameSyncHub self-test");
            Say("app folder : " + appDir);
            Say("work folder: " + workDir);
            Say("");

            int syncthingBefore = Process.GetProcessesByName("syncthing").Length;
            var controllers = new List<HubController>();
            Stopwatch total = Stopwatch.StartNew();
            try
            {
                Run(appDir, workDir, controllers);
            }
            catch (Exception ex)
            {
                Check("test ran without an unexpected exception", false, ex.ToString());
            }
            finally
            {
                foreach (HubController controller in Enumerable.Reverse(controllers))
                {
                    try { controller.Dispose(); } catch { /* ignore */ }
                }
                Thread.Sleep(1500);
                int syncthingAfter = Process.GetProcessesByName("syncthing").Length;
                Check("no Syncthing process is left behind", syncthingAfter == syncthingBefore,
                    "before: " + syncthingBefore + ", after: " + syncthingAfter);
            }

            Say("");
            Say(string.Format("RESULT: {0} passed, {1} failed  ({2:0} s)", _passed, _failed, total.Elapsed.TotalSeconds));
            Say("log: " + _logFile);
            if (!keep && _failed == 0) TryDelete(workDir);
            return _failed == 0 ? 0 : 1;
        }

        private static void Run(string appDir, string workDir, List<HubController> controllers)
        {
            // ------------------------------------------------------------------
            Say("== 1. Pure logic ==");
            // ------------------------------------------------------------------
            Check("quote: plain argument is left alone", ProcessRunner.Quote("abc") == "abc");
            Check("quote: spaces get quotes", ProcessRunner.Quote(@"C:\a b\c") == "\"C:\\a b\\c\"");
            Check("quote: trailing backslash before the closing quote is doubled",
                ProcessRunner.Quote(@"C:\dir with space\") == "\"C:\\dir with space\\\\\"");
            Check("quote: embedded quotes are escaped", ProcessRunner.Quote("a\"b") == "\"a\\\"b\"");

            Check("nic: Bluetooth PAN adapter recognised",
                NicClassifier.Classify("Bluetooth Device (Personal Area Network)", "蓝牙网络连接", NetworkInterfaceType.Ethernet) == NicKind.BluetoothPan);
            Check("nic: built-in Ethernet port is wired",
                NicClassifier.Classify("Realtek PCIe GbE Family Controller", "以太网", NetworkInterfaceType.Ethernet) == NicKind.Wired);
            Check("nic: USB Ethernet adapter (has a socket) is a cable port",
                NicClassifier.Classify("USB 10/100/1000 LAN", "以太网 2", NetworkInterfaceType.Ethernet) == NicKind.Wired &&
                NicClassifier.Classify("Realtek USB GbE Family Controller", "以太网 3", NetworkInterfaceType.Ethernet) == NicKind.Wired &&
                NicClassifier.Classify("USB-C to Gigabit Ethernet", "以太网 4", NetworkInterfaceType.Ethernet) == NicKind.Wired);
            Check("nic: Thunderbolt / USB4 / NCM link between two computers is a USB direct link",
                NicClassifier.Classify("Thunderbolt(TM) Networking", "以太网 5", NetworkInterfaceType.Ethernet) == NicKind.Usb &&
                NicClassifier.Classify("USB NCM Device", "以太网 6", NetworkInterfaceType.Ethernet) == NicKind.Usb &&
                NicClassifier.Classify("USB 3.0 Link Cable", "以太网 7", NetworkInterfaceType.Ethernet) == NicKind.Usb);
            Check("nic: Wi-Fi is neither wired nor Bluetooth nor USB",
                NicClassifier.Classify("Intel(R) Wi-Fi 6E AX210 160MHz", "WLAN", NetworkInterfaceType.Wireless80211) == NicKind.Wifi);
            Check("nic: VPN tunnel adapter is virtual",
                NicClassifier.Classify("Rust Wintun Tunnel Tunnel", "vgate0", NetworkInterfaceType.Ethernet) == NicKind.Virtual);
            Check("nic: WAN miniport is virtual",
                NicClassifier.Classify("WAN Miniport (IP)", "本地连接* 6", NetworkInterfaceType.Ethernet) == NicKind.Virtual);
            Check("nic: Wi-Fi Direct virtual adapter is virtual",
                NicClassifier.Classify("Microsoft Wi-Fi Direct Virtual Adapter", "本地连接* 1", NetworkInterfaceType.Wireless80211) == NicKind.Virtual);

            HubSettings real = new HubSettings();
            string[] planned = real.AddressesForOctet(13);
            Check("addresses: a member is reachable on three links (cable, Bluetooth, USB / Type-C)",
                planned.Length == 3 && planned[0] == "tcp://10.77.0.13:22000" && planned[1] == "tcp://10.77.1.13:22000" && planned[2] == "tcp://10.77.2.13:22000",
                string.Join(",", planned));
            Check("addresses: the range tells the link",
                real.KindOfAddress(IPAddress.Parse("10.77.0.13")) == LinkKind.Wired &&
                real.KindOfAddress(IPAddress.Parse("10.77.1.13")) == LinkKind.Bluetooth &&
                real.KindOfAddress(IPAddress.Parse("10.77.2.13")) == LinkKind.Usb &&
                real.KindOfAddress(IPAddress.Parse("192.168.1.13")) == LinkKind.None);
            Check("addresses: all three ranges count as managed endpoints with the right number",
                real.IsManagedEndpoint(IPAddress.Parse("10.77.2.13"), 22000) && real.OctetOfEndpoint(IPAddress.Parse("10.77.1.13"), 22000) == 13 &&
                !real.IsManagedEndpoint(IPAddress.Parse("10.77.2.13"), 22001) && !real.IsManagedEndpoint(IPAddress.Parse("10.78.2.13"), 22000));
            AppConfig sample = AppConfig.New();
            sample.IpOctet = 13;
            Check("addresses: the network plan has one address per link and matching firewall scopes",
                sample.OwnAddress == "10.77.0.13" && sample.BluetoothAddress == "10.77.1.13" && sample.UsbAddress == "10.77.2.13" &&
                sample.FirewallScopes == "10.77.0.0/24,10.77.1.0/24,10.77.2.0/24",
                sample.OwnAddress + " " + sample.BluetoothAddress + " " + sample.UsbAddress + " " + sample.FirewallScopes);
            Check("config: manual sync is the default",
                AppConfig.New().ManualSync && AppConfig.New().SyncMode == AppConfig.ManualMode);
            AppConfig roundTrip = AppConfig.New();
            roundTrip.SyncMode = AppConfig.AutoMode;
            roundTrip.MarkOfferHandled("abc123-ABCDEFG");
            string configPath = Path.Combine(workDir, "config-roundtrip.json");
            roundTrip.Save(configPath);
            AppConfig loaded = AppConfig.Load(configPath);
            Check("config: sync mode and answered offers survive a save/load cycle",
                !loaded.ManualSync && loaded.SyncMode == AppConfig.AutoMode && loaded.IsHandledOffer("abc123-ABCDEFG") && !loaded.IsHandledOffer("other-ABCDEFG"));

            string deviceId = "P56IOI7-MZJNU2Y-IQGDREY-DM2MGTI-MGL3BXN-PQ6W5BM-TBBZ4TJ-XZWICQ2";
            InvitePayload invite = new InvitePayload
            {
                Folder = new InviteFolder { Id = "gamesync-abc123", Label = "我们的游戏" },
                Initiator = new InvitePeer { DeviceId = deviceId, Name = "小明的电脑", Octet = 11 },
            };
            string inviteText = Invite.Encode(invite);
            InvitePayload decoded = Invite.Decode(inviteText);
            Check("invite: round trip keeps folder and initiator",
                decoded.Folder.Id == "gamesync-abc123" && decoded.Folder.Label == "我们的游戏" && decoded.Initiator.Octet == 11 && decoded.Initiator.DeviceId == deviceId);
            Check("invite: survives line breaks and surrounding text",
                Invite.Decode("给你：\r\n" + inviteText.Substring(0, 40) + "\n" + inviteText.Substring(40) + "\r\n复制这整段").Initiator.Name == "小明的电脑");
            Check("invite: garbage is rejected with a readable error", ExpectFormat("hello world"));
            Check("invite: damaged payload is rejected", ExpectFormat("GSINVITE1.bm90IGpzb24")); // base64url of "not json"

            string ownId = deviceId;
            string peerId = "ABCDEFG-ABCDEFG-ABCDEFG-ABCDEFG-ABCDEFG-ABCDEFG-ABCDEFG-ABCDEFG";
            string offerId = ControlChannel.NewOfferId(ownId);
            string offerJson = ControlChannel.SerializeOffer(offerId, ownId, "小明的电脑\n[11]", false, new string[0]);
            string offerFile = ControlChannel.OfferFileName(offerId);
            ControlMessage parsedOffer = ControlChannel.Parse(offerFile, offerJson);
            Check("control: an offer round-trips through its file name and JSON",
                parsedOffer != null && parsedOffer.Type == "offer" && parsedOffer.Id == offerId && parsedOffer.From == ownId &&
                parsedOffer.FromName == "小明的电脑 [11]" && !parsedOffer.Initial && parsedOffer.TimeUtc.Kind == DateTimeKind.Utc, offerJson);
            string ackJson = ControlChannel.SerializeAck(offerId, peerId, "小红的电脑", true);
            ControlMessage parsedAck = ControlChannel.Parse(ControlChannel.AckFileName(offerId, peerId), ackJson);
            Check("control: an ack round-trips and carries the answer",
                parsedAck != null && parsedAck.Type == "ack" && parsedAck.Offer == offerId && parsedAck.From == peerId && parsedAck.Result == ControlChannel.Accepted);
            string separator = Path.DirectorySeparatorChar.ToString();
            string traversalName = "offer-" + offerId + ".json" + separator + ".." + separator + "x.json";
            string renamed = ControlChannel.OfferFileName("abcdef-ZZZZZZZ");
            Check("control: a file name that does not match its content is rejected",
                ControlChannel.Parse(renamed, offerJson) == null &&
                ControlChannel.Parse(traversalName, offerJson) == null &&
                ControlChannel.Parse("offer-" + offerId + ".json", "{\"type\":\"ack\",\"v\":1}") == null &&
                ControlChannel.Parse("offer-" + offerId + ".json", "not json") == null &&
                ControlChannel.Parse(ControlChannel.AckFileName(offerId, peerId), ackJson.Replace("accepted", "maybe")) == null);
            Check("control: the control folder id derives from the data folder id",
                ControlChannel.FolderIdFor("gamesync-abc123") == "gamesync-abc123-hub");

            Check("network: plain IPv4 literal accepted", NetworkInit.IsPlainIpv4("10.77.0.13"));
            Check("network: an address with trailing text is rejected", !NetworkInit.IsPlainIpv4("10.77.0.13 x") && !NetworkInit.IsPlainIpv4("10.77.0.13\"x"));
            Check("network: subnet list validated",
                NetworkInit.IsPlainSubnet("10.77.0.0/24") && NetworkInit.IsPlainSubnetList("10.77.0.0/24,10.77.1.0/24,10.77.2.0/24") &&
                !NetworkInit.IsPlainSubnetList("10.77.0.0/33,10.77.1.0/24") && !NetworkInit.IsPlainSubnetList("10.77.0.0/24,,10.77.1.0/24"));
            NetworkInitRequest bad = new NetworkInitRequest { WiredIp = "10.77.0.13", BluetoothIp = "10.77.1.13 x", UsbIp = "10.77.2.13", FirewallScopes = "10.77.0.0/24" };
            Check("network: a malformed Bluetooth address is refused before anything reaches a command line", NetworkInit.Validate(bad) != null);
            NetworkInitRequest good = new NetworkInitRequest { WiredIp = "10.77.0.13", BluetoothIp = "10.77.1.13", UsbIp = "10.77.2.13", FirewallScopes = "" };
            string goodProblem = NetworkInit.Validate(good);
            Check("network: a missing firewall scope is derived from the wired address", goodProblem == null && good.FirewallScopes == "10.77.0.0/24", goodProblem + " " + good.FirewallScopes);
            Check("identity: brackets in the name are refused", HubController.ValidateIdentity("a[b]", 11) != null);
            Check("identity: octet range enforced",
                HubController.ValidateIdentity("pc", 5) != null && HubController.ValidateIdentity("pc", 100) != null && HubController.ValidateIdentity("pc", 11) == null);

            string conflictDir = Path.Combine(workDir, "conflict-fixture");
            Put(conflictDir, "a.tscn", "a");
            Put(conflictDir, "sub/main.sync-conflict-20261201-101010-AAAAAAA-PCB.tscn", "c");
            Put(conflictDir, ".stversions/old.sync-conflict-x.tscn", "old");
            List<string> samples;
            int conflicts = ConflictScanner.Scan(conflictDir, 8, TimeSpan.FromSeconds(5), out samples);
            Check("conflict scanner: counts conflicts outside .stversions only", conflicts == 1 && samples.Count == 1 && samples[0].EndsWith(".tscn"));

            string[] template = IgnoreRules.LoadTemplate(Path.Combine(appDir, "rules", "stignore.txt"));
            Check("ignore template: loaded from the product folder", template.Length >= 20);
            Check("ignore template: negation is listed before the rule it overrides",
                Array.IndexOf(template, "!Plugins/*/Binaries/ThirdParty") >= 0 &&
                Array.IndexOf(template, "!Plugins/*/Binaries/ThirdParty") < Array.IndexOf(template, "(?d)Plugins/*/Binaries/*"));
            Check("bundled Syncthing matches the pinned official build", SyncthingBuild.Verify(Path.Combine(appDir, "runtime", "syncthing.exe")) == null);
            Check("network-init script ships with the product", File.Exists(Path.Combine(appDir, "scripts", "network-init.ps1")));

            // ------------------------------------------------------------------
            Say("");
            Say("== 2. Two 'computers' on loopback: create, invite, approve, first delivery ==");
            // ------------------------------------------------------------------
            HubController a = CreateComputer(appDir, workDir, "A", OctetA, 18391, controllers);
            HubController b = CreateComputer(appDir, workDir, "B", OctetB, 18392, controllers);
            HubController c = CreateComputer(appDir, workDir, "C", OctetC, 18393, controllers);
            a.Log.LineAppended += line => Say("    [A] " + StripPrefix(line));
            b.Log.LineAppended += line => Say("    [B] " + StripPrefix(line));
            c.Log.LineAppended += line => Say("    [C] " + StripPrefix(line));

            string folderA = Path.Combine(workDir, "pc-A", "我们的游戏");
            string folderB = Path.Combine(workDir, "pc-B", "游戏副本");
            string folderC = Path.Combine(workDir, "pc-C", "Game");
            CreateFixture(folderA);

            string error = Boot(a);
            Check("A: core starts", error == null, error);
            if (error != null) return;
            string aId = a.OwnDeviceId;
            Check("A: own device id looks like a Syncthing device id", Invite.IsValidDeviceId(aId), aId);

            JObject options = a.ReadOptions();
            Check("A: internet discovery, relays, NAT, usage reporting and crash reporting are off",
                IsFalse(options, "globalAnnounceEnabled") && IsFalse(options, "relaysEnabled") && IsFalse(options, "natEnabled") &&
                IsFalse(options, "crashReportingEnabled") && options != null && (int?)options["urAccepted"] == -1, options?.ToString());
            Check("A: listens on the loopback address given by the test", ListensOnly(options, "tcp://127.0.0.1:" + (22010 + OctetA)), options?["listenAddresses"]?.ToString(Newtonsoft.Json.Formatting.None));
            Check("A: own device is named with its number", (string)a.ReadDevice(a.OwnDeviceId)?["name"] == "电脑A [11]", (string)a.ReadDevice(a.OwnDeviceId)?["name"]);
            Check("A: 数据同步 before there is a shared folder is refused with a reason",
                (a.PressSync() ?? "").Contains("还没有共享文件夹"), a.PressSync());

            string inviteFromA;
            error = a.CreateSharedFolder(folderA, "我们的游戏", out inviteFromA);
            Check("A: shared folder created", error == null, error);
            Check("A: invite text produced", !string.IsNullOrEmpty(inviteFromA) && inviteFromA.StartsWith(Invite.Prefix, StringComparison.Ordinal));
            string controlId = ControlChannel.FolderIdFor(a.Config.FolderId);
            JObject controlOnA = a.ReadFolder(controlId);
            Check("A: a control folder for the announcements was created next to it, never paused and with no versioning",
                controlOnA != null && (bool?)controlOnA["paused"] == false && (string)controlOnA["versioning"]?["type"] == "" && (int?)controlOnA["fsWatcherDelayS"] == 1,
                controlOnA?.ToString());
            Check("A: .stignore written next to the project files", File.Exists(Path.Combine(folderA, ".stignore")));
            string stIgnore = File.Exists(Path.Combine(folderA, ".stignore")) ? File.ReadAllText(Path.Combine(folderA, ".stignore")) : "";
            Check("A: .stignore keeps the comments of the template", stIgnore.Contains("第一个命中的规则说了算") && stIgnore.Contains("(?d)Plugins/*/Binaries/*"));
            bool aWaiting = WaitUntil(() => GateClosed(a), TimeSpan.FromSeconds(20));
            Check("A: in manual mode the shared folder waits (paused) until 数据同步 is pressed", aWaiting, Describe(a));
            Check("A: 数据同步 with nobody else in the folder is refused with a reason",
                (a.PressSync() ?? "").Contains("还没有其他成员"), a.PressSync());

            error = Boot(b);
            string bId = b.OwnDeviceId;
            Check("B: core starts", error == null, error);
            if (error != null) return;
            error = b.JoinByInvite(inviteFromA, folderB);
            Check("B: joined with A's invite", error == null, error);
            JObject initiatorOnB = b.ReadDevice(aId);
            Check("B: A is configured as introducer with A's planned address",
                initiatorOnB != null && (bool?)initiatorOnB["introducer"] == true && HasAddress(initiatorOnB, "tcp://127.0.0.1:" + (22010 + OctetA)),
                initiatorOnB?.ToString());
            Check("B: control folder created with the same id and the initiator as a member",
                (string)b.ReadFolder(controlId)?["id"] == controlId && HasDevice(b.ReadFolder(controlId), aId) && HasDevice(b.ReadFolder(controlId), bId),
                b.ReadFolder(controlId)?.ToString());

            bool pendingSeen = WaitUntil(() => a.Snapshot.Pending.Count == 1, TimeSpan.FromSeconds(40));
            Check("A: B's request shows up as pending", pendingSeen);
            if (pendingSeen)
            {
                PendingRequest request = a.Snapshot.Pending[0];
                Check("A: pending request carries B's device id, name and number",
                    request.DeviceId == bId && request.Name == "电脑B [12]" && request.SuggestedOctet == OctetB,
                    request.DeviceId + " / " + request.Name + " / " + request.SuggestedOctet);
            }
            error = a.ApproveDevice(bId);
            Check("A: B approved", error == null, error);
            JObject bOnA = a.ReadDevice(bId);
            Check("A: B now has B's planned address", bOnA != null && HasAddress(bOnA, "tcp://127.0.0.1:" + (22010 + OctetB)), bOnA?.ToString());

            bool linked = WaitUntil(() => Member(a, bId)?.Connected == true && Member(b, aId)?.Connected == true, TimeSpan.FromSeconds(60));
            Check("A<->B: connected", linked);
            bool firstDelivery = WaitUntil(() => ProjectFilesArrived(folderB) && ThirdPartyArrived(folderB) && Quiet(b) && a.Snapshot.OwnOffer == null && Quiet(a), TimeSpan.FromSeconds(90));
            Check("A->B: approving a new member hands over the existing files without anyone pressing anything, then both sides wait again",
                firstDelivery, "A " + Describe(a) + " B " + Describe(b));
            Check("B: was never asked to accept the first copy", b.Snapshot.Offers.Count == 0);
            Check("A->B: project files arrived", ProjectFilesArrived(folderB));
            Check("A->B: plugin third-party libraries arrived", ThirdPartyArrived(folderB));
            Check("A->B: engine caches did not arrive",
                !Exists(folderB, ".godot/editor/cache.dat") && !Exists(folderB, "Intermediate/x.txt") &&
                !Exists(folderB, "Plugins/P/Binaries/Win64/mod.dll") && !Exists(folderB, "Plugins/P/Intermediate/build.obj") && !Exists(folderB, "Saved/Logs/test.log"));
            Check("B: same ignore rules as A", a.GetIgnoresText() == b.GetIgnoresText() && b.GetIgnoresText().Contains("Plugins/*/Binaries/ThirdParty"));
            bool controlSettled = WaitUntil(() => NoOffers(a) && NoOffers(b), TimeSpan.FromSeconds(30));
            Check("control: the first-copy announcement is removed from every control folder once it is done",
                controlSettled, ControlListing(a) + " / " + ControlListing(b));
            bool acksCleaned = WaitUntil(() => NoAcks(a) && NoAcks(b), TimeSpan.FromSeconds(60));
            Check("control: finished answers are cleaned up after their grace period", acksCleaned, ControlListing(a) + " / " + ControlListing(b));

            // ------------------------------------------------------------------
            Say("");
            Say("== 3. 数据同步: changes stay put, then the other side accepts or declines ==");
            // ------------------------------------------------------------------
            Put(folderA, "from-a-1.txt", "one");
            Thread.Sleep(5000);
            Check("manual: a change on A does not reach B by itself", !Exists(folderB, "from-a-1.txt") && GateClosed(a) && GateClosed(b), Describe(a) + " / " + Describe(b));

            error = a.PressSync();
            bool prompted = WaitUntil(() => b.Snapshot.Offers.Count == 1, TimeSpan.FromSeconds(30));
            Check("A presses 数据同步: B gets a request it has not answered", error == null && prompted, error ?? Describe(b));
            string firstOffer = prompted ? b.Snapshot.Offers[0].Id : null;
            if (prompted)
            {
                SyncOffer offer = b.Snapshot.Offers[0];
                Check("B: the request names A", offer.FromDeviceId == aId && offer.FromName.StartsWith("电脑A"), offer.FromDeviceId + " " + offer.FromName);
            }
            Check("A: the round is open and waiting for B", a.Snapshot.OwnOffer != null && !a.Snapshot.OwnOffer.IsInitial && !GateClosed(a), Describe(a));
            Thread.Sleep(4000);
            Check("B: nothing arrives while the request is unanswered", !Exists(folderB, "from-a-1.txt") && GateClosed(b), Describe(b));

            error = firstOffer != null ? b.DeclineOffer(firstOffer) : "no offer";
            bool declinedRound = WaitUntil(() => a.Snapshot.OwnOffer == null && GateClosed(a), TimeSpan.FromSeconds(30));
            Check("B declines: A ends the round and waits again; the file never leaves A", error == null && declinedRound && !Exists(folderB, "from-a-1.txt"), Describe(a));
            Check("B: the request is gone from B's list", b.Snapshot.Offers.Count == 0 && GateClosed(b), Describe(b));

            error = a.PressSync();
            bool promptedAgain = WaitUntil(() => b.Snapshot.Offers.Count == 1, TimeSpan.FromSeconds(30));
            string secondOffer = promptedAgain ? b.Snapshot.Offers[0].Id : null;
            Check("A presses again: B is asked again with a new request", error == null && promptedAgain && secondOffer != firstOffer, secondOffer ?? Describe(b));
            error = secondOffer != null ? b.AcceptOffer(secondOffer) : "no offer";
            bool accepted = WaitUntil(() => Exists(folderB, "from-a-1.txt") && Quiet(b) && a.Snapshot.OwnOffer == null && GateClosed(a) && GateClosed(b), TimeSpan.FromSeconds(60));
            Check("B accepts: the file arrives, A closes the round, both sides wait again", error == null && accepted,
                "A " + Describe(a) + " B " + Describe(b));
            Check("B: receiving is over (no session left open)", b.Snapshot.ReceivingFrom.Count == 0, string.Join(",", b.Snapshot.ReceivingFrom));

            Put(folderB, "from-b-1.txt", "b-one");
            error = b.PressSync();
            bool aPrompted = WaitUntil(() => a.Snapshot.Offers.Count == 1, TimeSpan.FromSeconds(30));
            Check("B presses 数据同步: A gets the request", error == null && aPrompted, Describe(a));
            string offerForA = aPrompted ? a.Snapshot.Offers[0].Id : null;
            error = offerForA != null ? a.DeclineOffer(offerForA) : "no offer";
            bool bRoundClosed = WaitUntil(() => b.Snapshot.OwnOffer == null && GateClosed(b), TimeSpan.FromSeconds(30));
            Check("A declines: B's round ends and the file stays on B", error == null && bRoundClosed && !Exists(folderA, "from-b-1.txt"), Describe(b));
            error = b.PressSync();
            bool aPromptedAgain = WaitUntil(() => a.Snapshot.Offers.Count == 1, TimeSpan.FromSeconds(30));
            string offerForA2 = aPromptedAgain ? a.Snapshot.Offers[0].Id : null;
            error = offerForA2 != null ? a.AcceptOffer(offerForA2) : "no offer";
            bool acceptedAtA = WaitUntil(() => Exists(folderA, "from-b-1.txt") && Quiet(a) && b.Snapshot.OwnOffer == null && GateClosed(a) && GateClosed(b), TimeSpan.FromSeconds(60));
            Check("A accepts: the file arrives, both sides wait again", error == null && acceptedAtA, "A " + Describe(a) + " B " + Describe(b));

            // ------------------------------------------------------------------
            Say("");
            Say("== 4. A third member, and member-to-member sync while the initiator is offline ==");
            // ------------------------------------------------------------------
            error = Boot(c);
            string cId = c.OwnDeviceId;
            Check("C: core starts", error == null, error);
            if (error != null) return;
            error = c.JoinByInvite(inviteFromA, folderC);
            Check("C: joined with A's invite", error == null, error);
            bool pendingC = WaitUntil(() => a.Snapshot.Pending.Any(p => p.DeviceId == cId), TimeSpan.FromSeconds(40));
            Check("A: C's request shows up as pending", pendingC);
            error = a.ApproveDevice(cId);
            Check("A: C approved", error == null, error);
            bool cServed = WaitUntil(() => ProjectFilesArrived(folderC) && ThirdPartyArrived(folderC) && Quiet(c) && a.Snapshot.OwnOffer == null && Quiet(a), TimeSpan.FromSeconds(90));
            Check("C: receives the existing files automatically after approval", cServed, "A " + Describe(a) + " C " + Describe(c));
            Check("B: is not asked anything while C is being served (the first copy was meant for C only)", b.Snapshot.Offers.Count == 0 && GateClosed(b), Describe(b));
            bool introduced = WaitUntil(() => Member(b, cId) != null && Member(c, bId) != null, TimeSpan.FromSeconds(60));
            Check("introducer: B and C learned about each other through A", introduced);
            bool bcLinked = WaitUntil(() => Member(b, cId)?.Connected == true && Member(c, bId)?.Connected == true, TimeSpan.FromSeconds(60));
            Check("B<->C: directly connected although both folders are waiting (A not involved)", bcLinked);

            a.StopCore();
            Say("    A's core stopped; B writes a new file and presses 数据同步");
            Put(folderB, "from-b-2.txt", "written on B while A is offline");
            error = b.PressSync();
            bool cPrompted = WaitUntil(() => c.Snapshot.Offers.Count == 1, TimeSpan.FromSeconds(30));
            string offerForC = cPrompted ? c.Snapshot.Offers[0].Id : null;
            Check("B to C: C gets B's request although the initiator is offline", error == null && cPrompted, Describe(c));
            error = offerForC != null ? c.AcceptOffer(offerForC) : "no offer";
            bool bToC = WaitUntil(() => Exists(folderC, "from-b-2.txt") && Quiet(c), TimeSpan.FromSeconds(60));
            Check("C accepts: the file arrives on C", error == null && bToC, Describe(c));
            Check("B: the round stays open because A is offline and has not answered", b.Snapshot.OwnOffer != null && !GateClosed(b), Describe(b));
            b.EndSync();
            bool bEnded = WaitUntil(() => b.Snapshot.OwnOffer == null && GateClosed(b) && NoOffers(b) && NoOffers(c), TimeSpan.FromSeconds(30));
            Check("B: ending the round closes it, and the announcement disappears from both control folders", bEnded, ControlListing(b) + " / " + ControlListing(c));

            error = Boot(a);
            Check("A: core restarted", error == null, error);
            bool aBack = WaitUntil(() => a.Snapshot.ConnectedCount == 2 && GateClosed(a), TimeSpan.FromSeconds(60));
            Check("A: reconnected to both members; back in waiting mode", aBack, Describe(a));
            Check("A: did not silently receive the file it missed while offline", !Exists(folderA, "from-b-2.txt"));
            error = c.PressSync();
            bool bothPrompted = WaitUntil(() => a.Snapshot.Offers.Count == 1 && b.Snapshot.Offers.Count == 1, TimeSpan.FromSeconds(30));
            Check("C presses 数据同步: A and B are both asked", error == null && bothPrompted, Describe(a) + " / " + Describe(b));
            if (bothPrompted)
            {
                b.DeclineOffer(b.Snapshot.Offers[0].Id);
                a.AcceptOffer(a.Snapshot.Offers[0].Id);
            }
            bool aCaughtUp = WaitUntil(() => Exists(folderA, "from-b-2.txt") && Quiet(a) && c.Snapshot.OwnOffer == null && Quiet(c), TimeSpan.FromSeconds(90));
            Check("A accepts and B declines: A gets the missed file; C's round ends when both answered", aCaughtUp, "A " + Describe(a) + " C " + Describe(c));

            // ------------------------------------------------------------------
            Say("");
            Say("== 5. A round survives a restart of the sender ==");
            // ------------------------------------------------------------------
            Put(folderA, "from-a-2.txt", "restart");
            error = a.PressSync();
            bool roundOpen = WaitUntil(() => !GateClosed(a) && a.Snapshot.OwnOffer != null, TimeSpan.FromSeconds(20));
            a.StopCore();
            error = Boot(a);
            bool roundRestored = WaitUntil(() => a.Snapshot.OwnOffer != null && !GateClosed(a), TimeSpan.FromSeconds(40));
            Check("A: a pending round is picked up again after a restart (no new press needed)", error == null && roundOpen && roundRestored, Describe(a));
            bool bGotRound = WaitUntil(() => b.Snapshot.Offers.Count == 1, TimeSpan.FromSeconds(30));
            if (bGotRound) b.AcceptOffer(b.Snapshot.Offers[0].Id);
            bool afterRestart = WaitUntil(() => Exists(folderB, "from-a-2.txt") && Quiet(b), TimeSpan.FromSeconds(90));
            Check("B: accepts the restored round and gets the file", afterRestart, Describe(a) + " / " + Describe(b));
            if (WaitUntil(() => c.Snapshot.Offers.Count == 1, TimeSpan.FromSeconds(30)))
            {
                c.AcceptOffer(c.Snapshot.Offers[0].Id);
            }
            bool roundDone = WaitUntil(() => Exists(folderC, "from-a-2.txt") && a.Snapshot.OwnOffer == null && GateClosed(a) && Quiet(c), TimeSpan.FromSeconds(90));
            Check("C accepts: the round closes by itself once every member is served", roundDone, "A " + Describe(a) + " C " + Describe(c));

            // ------------------------------------------------------------------
            Say("");
            Say("== 6. Auto sync (the optional mode): everything flows by itself ==");
            // ------------------------------------------------------------------
            a.SetSyncMode(AppConfig.AutoMode);
            b.SetSyncMode(AppConfig.AutoMode);
            c.SetSyncMode(AppConfig.AutoMode);
            bool allOpen = WaitUntil(() => !GateClosed(a) && !GateClosed(b) && !GateClosed(c), TimeSpan.FromSeconds(30));
            Check("auto mode: all three folders run continuously", allOpen, Describe(a) + " / " + Describe(b) + " / " + Describe(c));
            Put(folderA, "auto-1.txt", "no button");
            bool flows = WaitUntil(() => Exists(folderB, "auto-1.txt") && Exists(folderC, "auto-1.txt") && InSync(b) && InSync(c), TimeSpan.FromSeconds(60));
            Check("auto mode: a change reaches everyone without a button press", flows);
            Check("auto mode: nobody is asked to accept anything", a.Snapshot.Offers.Count == 0 && b.Snapshot.Offers.Count == 0 && c.Snapshot.Offers.Count == 0);

            c.Dispose();
            controllers.Remove(c);
            a.SetDevicePaused(bId, true);
            b.SetDevicePaused(aId, true);
            WaitUntil(() => Member(a, bId)?.Connected != true && Member(b, aId)?.Connected != true, TimeSpan.FromSeconds(20));
            Put(folderA, "shared.txt", "changed on A");
            Put(folderB, "shared.txt", "changed on B");
            Thread.Sleep(1500);
            a.SetDevicePaused(bId, false);
            b.SetDevicePaused(aId, false);
            bool conflictCreated = WaitUntil(() => Conflicts(folderA) == 1 && Conflicts(folderB) == 1 && InSync(a) && InSync(b), TimeSpan.FromSeconds(60));
            Check("conflict: one .sync-conflict copy on each side (the copy itself syncs)", conflictCreated, Listing(folderA, "shared*") + " / " + Listing(folderB, "shared*"));
            string[] copies = Directory.GetFiles(folderA, "*shared*").Select(File.ReadAllText).ToArray();
            Check("conflict: both versions survived on A", copies.Count(t => t == "changed on A") == 1 && copies.Count(t => t == "changed on B") == 1);
            bool reported = WaitUntil(() =>
            {
                a.ScanConflicts();
                b.ScanConflicts();
                return a.Snapshot.ConflictCount == 1 && b.Snapshot.ConflictCount == 1;
            }, TimeSpan.FromSeconds(30));
            Check("conflict: the hub reports the conflict on both sides", reported, "A=" + a.Snapshot.ConflictCount + " B=" + b.Snapshot.ConflictCount);

            Put(folderA, "versioned.txt", "version 1");
            WaitUntil(() => Exists(folderB, "versioned.txt") && InSync(b), TimeSpan.FromSeconds(60));
            Put(folderA, "versioned.txt", "version 2");
            bool versionKept = WaitUntil(() =>
            {
                string dir = Path.Combine(folderB, ".stversions");
                return Directory.Exists(dir) && Directory.GetFiles(dir, "versioned~*.txt").Any(f => File.ReadAllText(f) == "version 1") &&
                       File.ReadAllText(Path.Combine(folderB, "versioned.txt")) == "version 2" && InSync(b);
            }, TimeSpan.FromSeconds(60));
            Check("versioning: B keeps the previous version and gets the new one", versionKept);

            Say("    B switches back to manual while A stays automatic");
            b.SetSyncMode(AppConfig.ManualMode);
            bool bClosed = WaitUntil(() => GateClosed(b), TimeSpan.FromSeconds(30));
            Put(folderA, "auto-2.txt", "only on A");
            Thread.Sleep(5000);
            Check("mixed modes: the manual side does not take changes by itself", bClosed && !Exists(folderB, "auto-2.txt"), Describe(b));
            error = b.PressSync();
            bool mixed = WaitUntil(() => Exists(folderB, "auto-2.txt") && b.Snapshot.OwnOffer == null && GateClosed(b), TimeSpan.FromSeconds(120));
            Check("mixed modes: the manual side presses 数据同步, the automatic side takes it without being asked, the round closes by itself",
                error == null && mixed && a.Snapshot.Offers.Count == 0, Describe(b) + " / " + Describe(a));

            // ------------------------------------------------------------------
            Say("");
            Say("== 7. Member removal propagates ==");
            // ------------------------------------------------------------------
            error = a.RemoveMember(cId);
            bool removedOnA = WaitUntil(() => a.Snapshot.Members.All(m => m.DeviceId != cId), TimeSpan.FromSeconds(30));
            Check("A: C removed", error == null && removedOnA, error);
            bool removedOnB = WaitUntil(() => b.Snapshot.Members.All(m => m.DeviceId != cId), TimeSpan.FromSeconds(60));
            Check("introducer: B removed C as well", removedOnB);
        }

        // --------------------------------------------------------------------
        // helpers
        // --------------------------------------------------------------------

        /// <summary>Starts the core of one simulated computer and its monitoring loop.</summary>
        private static string Boot(HubController controller)
        {
            string error = controller.StartCore();
            if (error == null) controller.StartMonitoring();
            return error;
        }

        private static bool ExpectFormat(string text)
        {
            try { Invite.Decode(text); return false; }
            catch (FormatException) { return true; }
        }

        private static bool IsFalse(JObject obj, string name) => obj != null && obj[name] != null && obj[name].Type == JTokenType.Boolean && !(bool)obj[name];

        private static bool ListensOnly(JObject options, string address) =>
            options != null && options["listenAddresses"] is JArray list && list.Count == 1 && (string)list[0] == address;

        private static bool HasAddress(JObject device, string address) =>
            device?["addresses"] is JArray list && list.Values<string>().Any(x => x == address);

        private static bool HasDevice(JObject folder, string deviceId) =>
            folder?["devices"] is JArray list && list.Any(d => (string)d["deviceID"] == deviceId);

        private static MemberState Member(HubController from, string deviceId) =>
            from.Snapshot.Members.FirstOrDefault(m => m.DeviceId == deviceId);

        /// <summary>Folder running with nothing to transfer.</summary>
        private static bool InSync(HubController controller) =>
            controller.Snapshot.HasSharedFolder && controller.Snapshot.NeedBytes == 0 && controller.Snapshot.NeedItems == 0 &&
            controller.Snapshot.FolderState == "idle";

        /// <summary>Folder idle, whether it is running (auto mode) or waiting (manual mode).</summary>
        private static bool Quiet(HubController controller) =>
            controller.Snapshot.HasSharedFolder && controller.Snapshot.NeedBytes == 0 && controller.Snapshot.NeedItems == 0 &&
            (controller.Snapshot.FolderState == "idle" || controller.Snapshot.FolderState == "paused");

        /// <summary>Manual mode with no exchange going on: the shared folder is paused.</summary>
        private static bool GateClosed(HubController controller) =>
            controller.Snapshot.HasSharedFolder && !controller.Snapshot.GateOpen && controller.Snapshot.FolderState == "paused";

        private static string Describe(HubController controller)
        {
            HubSnapshot s = controller.Snapshot;
            string responses = s.OwnOffer == null
                ? ""
                : " [" + string.Join(",", s.OwnOffer.Responses.Select(r => r.Name + "=" + (r.Result ?? "waiting") + "/" + r.Completion.ToString("0") + "/" + r.Connected)) + "]";
            return "state=" + s.FolderState + " gate=" + s.GateOpen + " need=" + s.NeedBytes + " offers=" + s.Offers.Count +
                   " own=" + (s.OwnOffer != null ? "open" : "none") + " receiving=" + s.ReceivingFrom.Count + responses;
        }

        private static string ControlListing(HubController controller)
        {
            try { return string.Join(",", Directory.GetFiles(controller.Paths.ControlDir).Select(Path.GetFileName)); }
            catch { return "(no control folder)"; }
        }

        private static bool NoOffers(HubController controller) =>
            !ControlListing(controller).Split(',').Any(f => f.StartsWith(ControlChannel.OfferPrefix, StringComparison.Ordinal));

        private static bool NoAcks(HubController controller) =>
            !ControlListing(controller).Split(',').Any(f => f.StartsWith(ControlChannel.AckPrefix, StringComparison.Ordinal));

        private static bool Exists(string root, string relative) => File.Exists(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));

        private static bool ProjectFilesArrived(string root) =>
            Exists(root, "project.godot") && Exists(root, "scenes/main.tscn") && Exists(root, "scripts/player.gd") &&
            Exists(root, "Content/x.uasset") && Exists(root, "Content/Maps/Level1.umap") && Exists(root, "MyGame.uproject");

        private static bool ThirdPartyArrived(string root) =>
            Exists(root, "Plugins/P/Binaries/ThirdParty/Lib/lib.dll") && Exists(root, "Plugins/P/P.uplugin");

        private static int Conflicts(string root)
        {
            List<string> samples;
            return ConflictScanner.Scan(root, 8, TimeSpan.FromSeconds(5), out samples);
        }

        private static string Listing(string root, string pattern) =>
            string.Join(", ", Directory.GetFiles(root, pattern).Select(Path.GetFileName));

        private static bool WaitUntil(Func<bool> condition, TimeSpan timeout)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (watch.Elapsed < timeout)
            {
                if (condition()) return true;
                Thread.Sleep(500);
            }
            return condition();
        }

        private static HubController CreateComputer(string appDir, string workDir, string tag, int octet, int guiPort, List<HubController> controllers)
        {
            string dataDir = Path.Combine(workDir, "pc-" + tag);
            TryDelete(dataDir);
            HubController controller = new HubController(new HubPaths(appDir, dataDir), HubSettings.ForLoopbackTest(octet));
            controllers.Add(controller);
            controller.ConfigureIdentity("电脑" + tag, octet);
            controller.Config.GuiPort = guiPort;
            controller.SaveConfig();
            return controller;
        }

        private static void CreateFixture(string folder)
        {
            Put(folder, "project.godot", "config_version=5");
            Put(folder, "scenes/main.tscn", "scene");
            Put(folder, "scripts/player.gd", "extends Node");
            Put(folder, "Content/x.uasset", "asset");
            Put(folder, "Content/Maps/Level1.umap", "map");
            Put(folder, "MyGame.uproject", "{}");
            Put(folder, "Plugins/P/P.uplugin", "{}");
            Put(folder, "Plugins/P/Binaries/ThirdParty/Lib/lib.dll", "lib");
            Put(folder, "Plugins/P/Binaries/Win64/mod.dll", "module");
            Put(folder, "Plugins/P/Intermediate/build.obj", "obj");
            Put(folder, ".godot/editor/cache.dat", "cache");
            Put(folder, "Intermediate/x.txt", "x");
            Put(folder, "Saved/Logs/test.log", "log");
        }

        private static void Put(string root, string relative, string content)
        {
            string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content);
        }

        private static void Check(string name, bool ok, string detail = null)
        {
            lock (_consoleGate)
            {
                if (ok) _passed++;
                else _failed++;
                string line = (ok ? "  [PASS] " : "  [FAIL] ") + name + (ok || string.IsNullOrEmpty(detail) ? "" : "  -- " + detail);
                Console.WriteLine(line);
                File.AppendAllText(_logFile, line + Environment.NewLine);
            }
        }

        private static void Say(string line)
        {
            lock (_consoleGate)
            {
                Console.WriteLine(line);
                File.AppendAllText(_logFile, line + Environment.NewLine);
            }
        }

        private static string StripPrefix(string line) => line.Length > 20 ? line.Substring(20) : line;

        private static void TryDelete(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); }
            catch { /* a file may still be mapped; the next run overwrites */ }
        }
    }
}
