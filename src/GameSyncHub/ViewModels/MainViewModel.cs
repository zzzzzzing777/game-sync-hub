using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using GameSyncHub.Core;

namespace GameSyncHub.ViewModels
{
    /// <summary>One of the three big cards on the main window (wired cable / USB / Bluetooth).</summary>
    public sealed class LinkCardViewModel : ViewModelBase
    {
        public LinkCardViewModel(LinkKind kind)
        {
            Kind = kind;
        }

        public LinkKind Kind { get; }
        public bool IsBluetooth => Kind == LinkKind.Bluetooth;
        public bool IsUsb => Kind == LinkKind.Usb;
        public string Title => IsBluetooth ? "蓝牙共享" : IsUsb ? "USB / Type-C 直连" : "有线连接共享";
        public string Glyph => IsBluetooth ? "\uE702" : IsUsb ? "\uE95F" : "\uE839";

        public ICommand PrimaryCommand { get; set; }
        public ICommand SecondaryCommand { get; set; }

        string _statusText = "正在检测…";
        public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }

        string _statusTag = "idle";
        public string StatusTag { get => _statusTag; set => SetProperty(ref _statusTag, value); }

        string _detailText = "";
        public string DetailText { get => _detailText; set => SetProperty(ref _detailText, value); }

        string _reachableText = "";
        public string ReachableText { get => _reachableText; set => SetProperty(ref _reachableText, value); }

        string _hintText = "";
        public string HintText { get => _hintText; set => SetProperty(ref _hintText, value); }

        string _primaryText = "";
        public string PrimaryText { get => _primaryText; set => SetProperty(ref _primaryText, value); }

        string _secondaryText = "";
        public string SecondaryText { get => _secondaryText; set => SetProperty(ref _secondaryText, value); }

        bool _isBusy;
        public bool IsBusy { get => _isBusy; set => SetProperty(ref _isBusy, value); }

        bool _showGuide;
        public bool ShowGuide { get => _showGuide; set => SetProperty(ref _showGuide, value); }
    }

    public sealed class MemberRow : ViewModelBase
    {
        public MemberRow(string deviceId)
        {
            DeviceId = deviceId;
        }

        public string DeviceId { get; }

        string _name = "";
        public string Name { get => _name; set => SetProperty(ref _name, value); }

        string _addressText = "";
        public string AddressText { get => _addressText; set => SetProperty(ref _addressText, value); }

        string _linkText = "";
        public string LinkText { get => _linkText; set => SetProperty(ref _linkText, value); }

        string _stateText = "";
        public string StateText { get => _stateText; set => SetProperty(ref _stateText, value); }

        string _stateTag = "idle";
        public string StateTag { get => _stateTag; set => SetProperty(ref _stateTag, value); }

        string _progressText = "";
        public string ProgressText { get => _progressText; set => SetProperty(ref _progressText, value); }

        double _completion;
        public double Completion { get => _completion; set => SetProperty(ref _completion, value); }

        bool _isConnected;
        public bool IsConnected { get => _isConnected; set => SetProperty(ref _isConnected, value); }

        bool _isPaused;
        public bool IsPaused { get => _isPaused; set => SetProperty(ref _isPaused, value); }

        bool _isInitiator;
        public bool IsInitiator { get => _isInitiator; set => SetProperty(ref _isInitiator, value); }

        string _pauseText = "暂停";
        public string PauseText { get => _pauseText; set => SetProperty(ref _pauseText, value); }
    }

    // Row objects shown through data binding: WPF binds to properties only, never to fields.
    public sealed class PendingRow
    {
        public string DeviceId { get; set; }
        public string Title { get; set; }
        public string Detail { get; set; }
    }

    /// <summary>A member's request to sync, waiting for this computer's 接收 / 不接收.</summary>
    public sealed class OfferRow
    {
        public string OfferId { get; set; }
        public string Title { get; set; }
        public string Detail { get; set; }
    }

    /// <summary>How one member answered this computer's 数据同步.</summary>
    public sealed class OfferResponseRow
    {
        public string DeviceId { get; set; }
        public string Name { get; set; }
        public string State { get; set; }
        /// <summary>"ok", "warn" or "idle": colours the status dot.</summary>
        public string Tag { get; set; }
    }

    public sealed class ChangeRow
    {
        public string TimeText { get; set; }
        public string Item { get; set; }
        public string State { get; set; }
        public bool IsError { get; set; }
    }

    public sealed class ConflictItem
    {
        public string RelativePath { get; set; }
        public string FullPath { get; set; }
    }

    public sealed class NoticeBanner
    {
        /// <summary>"info", "warn" or "error".</summary>
        public string Kind { get; set; }
        public string Message { get; set; }
        public string TimeText { get; set; }
    }

    /// <summary>
    /// Everything the main window shows. The window calls <see cref="Refresh"/>
    /// on the UI thread about twice a second with the controller's snapshot;
    /// rows are updated in place so lists do not flicker.
    /// </summary>
    public sealed class MainViewModel : ViewModelBase
    {
        private readonly HubController _controller;
        private readonly Action<Action> _onUi;
        private readonly Dictionary<string, MemberRow> _rows = new Dictionary<string, MemberRow>(StringComparer.Ordinal);
        private HubSnapshot _snapshot = new HubSnapshot();
        private DateTime _noticeShownAt = DateTime.MinValue;
        private DateTime _logRefreshedAt = DateTime.MinValue;
        private bool _initialized;

        public MainViewModel(HubController controller, Action<Action> onUi)
        {
            _controller = controller ?? throw new ArgumentNullException(nameof(controller));
            _onUi = onUi ?? (action => action());

            // Cards get their commands first because the card view models are created below.
            OpenFolderCommand = new RelayCommand(() => Run(_controller.OpenSharedFolder));
            OpenGuiCommand = new RelayCommand(() => Run(_controller.OpenSyncthingGui), () => _controller.IsCoreRunning);
            EditIgnoresCommand = new RelayCommand(() => EditIgnores?.Invoke(), () => _controller.Config.FolderId != null);
            RunNetworkInitCommand = new RelayCommand(() => NetworkInit(undo: false), () => !IsNetworkBusy && !IsTestMode);
            UndoNetworkInitCommand = new RelayCommand(() => NetworkInit(undo: true), () => !IsNetworkBusy && NetworkReady && !IsTestMode);
            RecheckNetworkCommand = new RelayCommand(() => RecheckNetwork(), () => !IsNetworkBusy && !IsTestMode);
            RestartCoreCommand = new RelayCommand(() => RestartCore(), () => _controller.Config.SetupDone);
            NudgeCommand = new RelayCommand(() => _controller.NudgeReconnect(force: true), () => _controller.IsCoreRunning);
            OpenLogFolderCommand = new RelayCommand(OpenLogFolder);
            DismissNoticeCommand = new RelayCommand(() => Notice = null);
            ShowInviteCommand = new RelayCommand(() => ShowInvite?.Invoke(_controller.BuildInviteText()), () => _controller.Config.IsInitiator);
            CopyCommand = new RelayCommand(text => Copy(text as string ?? ""));
            OpenConflictCommand = new RelayCommand(OpenConflictFolder);
            ConnectBluetoothCommand = new RelayCommand(ConnectBluetooth);
            HideBluetoothGuideCommand = new RelayCommand(() => Bluetooth.ShowGuide = false);
            ApproveCommand = new RelayCommand(item =>
            {
                if (item is PendingRow row) Run(() => _controller.ApproveDevice(row.DeviceId));
            });
            DismissPendingCommand = new RelayCommand(item =>
            {
                if (item is PendingRow row) _controller.DismissPending(row.DeviceId);
            });
            RemoveMemberCommand = new RelayCommand(RemoveMember);
            TogglePauseCommand = new RelayCommand(TogglePause);
            CopyAddressCommand = new RelayCommand(item =>
            {
                if (item is MemberRow row && !string.IsNullOrEmpty(row.AddressText)) Copy(row.AddressText);
            });
            SyncCommand = new RelayCommand(Sync, () => _controller.IsCoreRunning && _controller.Config.FolderId != null && _controller.Config.ManualSync);
            EndSyncCommand = new RelayCommand(() => _controller.EndSync(), () => HasOwnOffer);
            AcceptOfferCommand = new RelayCommand(item =>
            {
                if (item is OfferRow row) Run(() => _controller.AcceptOffer(row.OfferId));
            });
            DeclineOfferCommand = new RelayCommand(item =>
            {
                if (item is OfferRow row) Run(() => _controller.DeclineOffer(row.OfferId));
            });
            ManualSyncCommand = new RelayCommand(() => SetSyncMode(manual: true));
            AutoSyncCommand = new RelayCommand(() => SetSyncMode(manual: false));

            Wired = new LinkCardViewModel(LinkKind.Wired) { PrimaryCommand = RunNetworkInitCommand, SecondaryCommand = RecheckNetworkCommand };
            Usb = new LinkCardViewModel(LinkKind.Usb) { PrimaryCommand = RunNetworkInitCommand, SecondaryCommand = RecheckNetworkCommand };
            Bluetooth = new LinkCardViewModel(LinkKind.Bluetooth) { PrimaryCommand = ConnectBluetoothCommand };
            _controller.NoticeRaised += notice => _onUi(() => ShowNotice(notice));

            _manualSync = _controller.Config.ManualSync;
            AllowOtherNetworks = _controller.Config.AllowOtherNetworks;
            StartWithWindows = _controller.Config.StartWithWindows;
            CloseToTray = _controller.Config.CloseToTray;
            DeviceName = _controller.Config.DeviceName;
            OwnAddress = _controller.Config.OwnAddress;
            AppVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
            SyncthingVersion = SyncthingBuild.Version;
        }

        // Services supplied by the window so the view model stays free of dialogs.
        public Func<string, string, bool> Confirm { get; set; }
        public Action<string, string> ShowError { get; set; }
        public Action<string> ShowMessage { get; set; }
        public Action EditIgnores { get; set; }
        public Action<string> ShowInvite { get; set; }

        /// <summary>Raised for every notice so the tray icon can show a balloon.</summary>
        public event Action<NoticeBanner> NoticeRaised;

        public LinkCardViewModel Bluetooth { get; }
        public LinkCardViewModel Wired { get; }
        public LinkCardViewModel Usb { get; }
        public ObservableCollection<MemberRow> Members { get; } = new ObservableCollection<MemberRow>();
        public ObservableCollection<PendingRow> Pending { get; } = new ObservableCollection<PendingRow>();
        public ObservableCollection<OfferRow> Offers { get; } = new ObservableCollection<OfferRow>();
        public ObservableCollection<OfferResponseRow> OfferResponses { get; } = new ObservableCollection<OfferResponseRow>();
        public ObservableCollection<ChangeRow> RecentChanges { get; } = new ObservableCollection<ChangeRow>();
        public ObservableCollection<ConflictItem> Conflicts { get; } = new ObservableCollection<ConflictItem>();
        public HubSnapshot Current => _snapshot;

        /// <summary>Single-machine test mode (--loopback): no firewall or network setup is needed or offered.</summary>
        public bool IsTestMode => _controller.Settings.LoopbackMode;

        public ICommand OpenFolderCommand { get; }
        public ICommand OpenGuiCommand { get; }
        public ICommand EditIgnoresCommand { get; }
        public ICommand RunNetworkInitCommand { get; }
        public ICommand UndoNetworkInitCommand { get; }
        public ICommand RecheckNetworkCommand { get; }
        public ICommand RestartCoreCommand { get; }
        public ICommand NudgeCommand { get; }
        public ICommand OpenLogFolderCommand { get; }
        public ICommand DismissNoticeCommand { get; }
        public ICommand ShowInviteCommand { get; }
        public ICommand CopyCommand { get; }
        public ICommand OpenConflictCommand { get; }
        public ICommand ConnectBluetoothCommand { get; }
        public ICommand HideBluetoothGuideCommand { get; }
        public ICommand ApproveCommand { get; }
        public ICommand DismissPendingCommand { get; }
        public ICommand RemoveMemberCommand { get; }
        public ICommand TogglePauseCommand { get; }
        public ICommand CopyAddressCommand { get; }
        public ICommand SyncCommand { get; }
        public ICommand EndSyncCommand { get; }
        public ICommand AcceptOfferCommand { get; }
        public ICommand DeclineOfferCommand { get; }
        public ICommand ManualSyncCommand { get; }
        public ICommand AutoSyncCommand { get; }

        // ---- header -------------------------------------------------------

        string _coreStatusText = "正在启动…";
        public string CoreStatusText { get => _coreStatusText; set => SetProperty(ref _coreStatusText, value); }

        string _coreStatusTag = "idle";
        public string CoreStatusTag { get => _coreStatusTag; set => SetProperty(ref _coreStatusTag, value); }

        string _myInfo = "";
        public string MyInfo { get => _myInfo; set => SetProperty(ref _myInfo, value); }

        string _folderSummary = "";
        public string FolderSummary { get => _folderSummary; set => SetProperty(ref _folderSummary, value); }

        bool _hasSharedFolder;
        public bool HasSharedFolder { get => _hasSharedFolder; set => SetProperty(ref _hasSharedFolder, value); }

        bool _hasPending;
        public bool HasPending { get => _hasPending; set => SetProperty(ref _hasPending, value); }

        string _pendingHeaderText = "";
        public string PendingHeaderText { get => _pendingHeaderText; set => SetProperty(ref _pendingHeaderText, value); }

        // ---- 数据同步 bar -------------------------------------------------

        string _syncCaption = "";
        public string SyncCaption { get => _syncCaption; set => SetProperty(ref _syncCaption, value); }

        string _syncButtonText = "数据同步";
        public string SyncButtonText { get => _syncButtonText; set => SetProperty(ref _syncButtonText, value); }

        bool _hasOwnOffer;
        public bool HasOwnOffer { get => _hasOwnOffer; set => SetProperty(ref _hasOwnOffer, value); }

        // ---- requests from other members (接收 / 不接收) --------------------

        bool _hasOffers;
        public bool HasOffers { get => _hasOffers; set => SetProperty(ref _hasOffers, value); }

        string _offersHeaderText = "";
        public string OffersHeaderText { get => _offersHeaderText; set => SetProperty(ref _offersHeaderText, value); }

        bool _hasOfferResponses;
        public bool HasOfferResponses { get => _hasOfferResponses; set => SetProperty(ref _hasOfferResponses, value); }

        // ---- sync mode ----------------------------------------------------

        bool _manualSync = true;
        /// <summary>
        /// Two radio buttons bind to this and <see cref="AutoSync"/>. A click is a request to
        /// switch; the next refresh sets the value the controller actually has.
        /// </summary>
        public bool ManualSync
        {
            get => _manualSync;
            set
            {
                if (value == _manualSync) return;
                if (value) SetSyncMode(manual: true);
            }
        }

        public bool AutoSync
        {
            get => !_manualSync;
            set
            {
                if (value == !_manualSync) return;
                if (value) SetSyncMode(manual: false);
            }
        }

        // ---- sync tab -----------------------------------------------------

        string _syncHeadline = "";
        public string SyncHeadline { get => _syncHeadline; set => SetProperty(ref _syncHeadline, value); }

        string _syncTag = "idle";
        public string SyncTag { get => _syncTag; set => SetProperty(ref _syncTag, value); }

        string _syncDetail = "";
        public string SyncDetail { get => _syncDetail; set => SetProperty(ref _syncDetail, value); }

        bool _isSyncing;
        public bool IsSyncing { get => _isSyncing; set => SetProperty(ref _isSyncing, value); }

        string _needInText = "";
        public string NeedInText { get => _needInText; set => SetProperty(ref _needInText, value); }

        string _needOutText = "";
        public string NeedOutText { get => _needOutText; set => SetProperty(ref _needOutText, value); }

        bool _needInfoVisible;
        public bool NeedInfoVisible { get => _needInfoVisible; set => SetProperty(ref _needInfoVisible, value); }

        string _conflictsText = "";
        public string ConflictsText { get => _conflictsText; set => SetProperty(ref _conflictsText, value); }

        bool _hasConflicts;
        public bool HasConflicts { get => _hasConflicts; set => SetProperty(ref _hasConflicts, value); }

        bool _hasChanges;
        public bool HasChanges { get => _hasChanges; set => SetProperty(ref _hasChanges, value); }

        bool _isWaitingForApproval;
        public bool IsWaitingForApproval { get => _isWaitingForApproval; set => SetProperty(ref _isWaitingForApproval, value); }

        // ---- notice -------------------------------------------------------

        NoticeBanner _notice;
        public NoticeBanner Notice { get => _notice; set => SetProperty(ref _notice, value); }

        // ---- settings -----------------------------------------------------

        bool _allowOtherNetworks;
        public bool AllowOtherNetworks
        {
            get => _allowOtherNetworks;
            set
            {
                if (!SetProperty(ref _allowOtherNetworks, value)) return;
                if (_initialized) Run(() => _controller.SetAllowOtherNetworks(value));
            }
        }

        bool _startWithWindows;
        public bool StartWithWindows
        {
            get => _startWithWindows;
            set
            {
                if (!SetProperty(ref _startWithWindows, value)) return;
                if (_initialized) Run(() => _controller.SetStartWithWindows(value));
            }
        }

        bool _closeToTray;
        public bool CloseToTray
        {
            get => _closeToTray;
            set
            {
                if (!SetProperty(ref _closeToTray, value)) return;
                _controller.Config.CloseToTray = value;
                _controller.SaveConfig();
            }
        }

        string _networkSummary = "尚未检查";
        public string NetworkSummary { get => _networkSummary; set => SetProperty(ref _networkSummary, value); }

        string _networkTag = "idle";
        public string NetworkTag { get => _networkTag; set => SetProperty(ref _networkTag, value); }

        string _networkDetails = "";
        public string NetworkDetails { get => _networkDetails; set => SetProperty(ref _networkDetails, value); }

        bool _isNetworkBusy;
        public bool IsNetworkBusy { get => _isNetworkBusy; set => SetProperty(ref _isNetworkBusy, value); }

        bool _networkReady;
        public bool NetworkReady { get => _networkReady; set => SetProperty(ref _networkReady, value); }

        bool _networkInitNeedsRedo;
        public bool NetworkInitNeedsRedo { get => _networkInitNeedsRedo; set => SetProperty(ref _networkInitNeedsRedo, value); }

        string _sharedFolderPath = "";
        public string SharedFolderPath { get => _sharedFolderPath; set => SetProperty(ref _sharedFolderPath, value); }

        string _guiAddress = "";
        public string GuiAddress { get => _guiAddress; set => SetProperty(ref _guiAddress, value); }

        string _guiUser = "";
        public string GuiUser { get => _guiUser; set => SetProperty(ref _guiUser, value); }

        string _guiPassword = "";
        public string GuiPassword { get => _guiPassword; set => SetProperty(ref _guiPassword, value); }

        bool _showPassword;
        public bool ShowPassword { get => _showPassword; set => SetProperty(ref _showPassword, value); }

        string _ownDeviceId = "";
        public string OwnDeviceId { get => _ownDeviceId; set => SetProperty(ref _ownDeviceId, value); }

        string _ownAddress = "";
        public string OwnAddress { get => _ownAddress; set => SetProperty(ref _ownAddress, value); }

        string _deviceName = "";
        public string DeviceName { get => _deviceName; set => SetProperty(ref _deviceName, value); }

        string _logTail = "";
        public string LogTail { get => _logTail; set => SetProperty(ref _logTail, value); }

        string _appVersion = "";
        public string AppVersion { get => _appVersion; set => SetProperty(ref _appVersion, value); }

        string _syncthingVersion = "";
        public string SyncthingVersion { get => _syncthingVersion; set => SetProperty(ref _syncthingVersion, value); }

        // ------------------------------------------------------------------
        // Refresh
        // ------------------------------------------------------------------

        /// <summary>Called on the UI thread with the latest snapshot.</summary>
        public void Refresh(HubSnapshot snapshot)
        {
            _snapshot = snapshot;
            string prefix = _controller.Config.AddressPrefix;

            bool healthy = snapshot.CoreRunning && snapshot.CoreError == null;
            CoreStatusTag = !snapshot.CoreRunning ? "error" : healthy ? "ok" : "warn";
            CoreStatusText = !snapshot.CoreRunning ? "同步内核未运行" : healthy ? "同步内核运行中" : "同步内核有异常";

            MyInfo = "本机：" + snapshot.OwnName + "  ·  " + snapshot.OwnAddress;
            HasSharedFolder = snapshot.HasSharedFolder;
            FolderSummary = !snapshot.HasSharedFolder
                ? "还没有共享文件夹"
                : snapshot.ManualSync && !snapshot.GateOpen
                    ? "共享文件夹：" + (snapshot.FolderLabel ?? "") + "    等待同步"
                    : "共享文件夹：" + (snapshot.FolderLabel ?? "") + "    " + snapshot.GlobalFiles.ToString("N0") + " 个文件 · " + Format.Bytes(snapshot.GlobalBytes);

            OwnDeviceId = snapshot.OwnDeviceId ?? "";
            if (SetProperty(ref _manualSync, snapshot.ManualSync, nameof(ManualSync))) Raise(nameof(AutoSync));
            UpdateMembers(snapshot, prefix);
            UpdateCard(Wired, snapshot);
            UpdateCard(Usb, snapshot);
            UpdateCard(Bluetooth, snapshot);
            UpdatePending(snapshot, prefix);
            UpdateSyncBar(snapshot);
            UpdateOffers(snapshot);
            UpdateSync(snapshot);
            UpdateSettings(snapshot);
            RefreshLog();

            _initialized = true;
            if (Notice != null && Notice.Kind == "info" && (DateTime.Now - _noticeShownAt).TotalSeconds > 8) Notice = null;
        }

        private void UpdateCard(LinkCardViewModel card, HubSnapshot s)
        {
            List<string> reachable = new List<string>();
            foreach (MemberState member in s.Members)
            {
                if (!(member.Connected || member.IsReachableOnLink)) continue;
                bool onThisLink = IsTestMode || member.ViaLink == card.Kind || member.Links.Contains(card.Kind);
                if (onThisLink) reachable.Add(StripNumberSuffix(member.Name));
            }
            string testNote = IsTestMode ? "（单机测试模式：成员都在本机，不使用防火墙和固定地址）" : "";
            card.ReachableText = s.Members.Count == 0
                ? "还没有其他成员" + testNote
                : reachable.Count > 0
                    ? "通过这条连接可达：" + string.Join("、", reachable) + testNote
                    : "其他成员暂不在这条连接上" + testNote;

            LinkSnapshot links = s.Links ?? LinkSnapshot.Empty;
            if (links.TakenAt == default(DateTime))
            {
                card.StatusText = "正在检测…";
                card.StatusTag = "idle";
                card.DetailText = card.HintText = "";
                card.PrimaryText = card.IsBluetooth ? "连接蓝牙" : "重新检测";
                return;
            }
            LinkInfo info = card.IsBluetooth ? links.Bluetooth : card.IsUsb ? links.Usb : links.Wired;

            if (card.IsBluetooth)
            {
                card.PrimaryText = "连接蓝牙";
                card.IsBusy = false;
                if (!info.AdapterPresent)
                {
                    card.StatusText = "没有可用的蓝牙";
                    card.StatusTag = "idle";
                    card.DetailText = "";
                    card.HintText = "这台电脑没有蓝牙适配器，或者蓝牙被关闭了。";
                    return;
                }
                card.StatusTag = info.IsUp ? "ok" : "idle";
                card.StatusText = info.IsUp ? "已连接" : "未连接";
                card.DetailText = info.IsUp
                    ? "地址 " + (info.Address ?? "（正在获取）") + "  ·  链路 3 Mbps"
                    : "两台电脑先配对，再加入对方的个人区域网";
                card.HintText = IsTestMode
                    ? "单机测试模式里不使用蓝牙。"
                    : "蓝牙很慢（约 100 KB/s），适合传脚本和小改动。首次同步和大资源请用有线。";
            }
            else if (card.IsUsb)
            {
                card.IsBusy = IsNetworkBusy && !IsTestMode;
                if (!info.AdapterPresent)
                {
                    card.StatusText = "未连接";
                    card.StatusTag = "idle";
                    card.DetailText = "";
                    card.HintText = "三种接法：① USB/Type-C 网卡转接器 + 网线；② 两台都有雷电或 USB4 接口时，用雷电/USB4 数据线直连；③ 带「对拷」功能的 USB 桥接线（需装驱动）。";
                    card.PrimaryText = IsTestMode ? "" : NetworkReady ? "" : "网络初始化（管理员）";
                    return;
                }
                card.PrimaryText = IsTestMode ? "" : NetworkReady ? "" : "网络初始化（管理员）";
                card.StatusTag = info.IsUp ? "ok" : "idle";
                card.StatusText = info.IsUp ? "已连接" : "未连接";
                card.DetailText = info.IsUp
                    ? info.AdapterName + (string.IsNullOrEmpty(info.Speed) ? "" : "  ·  " + info.Speed) + (string.IsNullOrEmpty(info.Address) ? "" : "  ·  " + info.Address)
                    : "把数据线插到两台电脑之间，或把 USB 网卡接上网线";
                card.HintText = info.IsUp
                    ? ""
                    : "普通 USB-C 数据线不能直接连两台电脑，需要上面的接法之一。";
            }
            else
            {
                card.IsBusy = IsNetworkBusy && !IsTestMode;
                if (!info.AdapterPresent)
                {
                    card.StatusText = "没有检测到网口";
                    card.StatusTag = "error";
                    card.DetailText = "";
                    card.HintText = "笔记本通常需要 USB / Type-C 网卡转接器（见右边的卡片）。3–4 台电脑请用一个 5 口千兆交换机。";
                    card.PrimaryText = IsTestMode ? "" : "网络初始化（管理员）";
                    return;
                }
                card.PrimaryText = IsTestMode ? "" : NetworkReady ? "重新检测" : "网络初始化（管理员）"; // nothing to do in test mode
                card.StatusTag = info.IsUp ? "ok" : "idle";
                card.StatusText = info.IsUp ? "已连接" : "网线未插入";
                card.DetailText = info.IsUp
                    ? info.AdapterName + (string.IsNullOrEmpty(info.Speed) ? "" : "  ·  " + info.Speed) + (string.IsNullOrEmpty(info.Address) ? "" : "  ·  " + info.Address)
                    : "把网线插到交换机（只有两台电脑时可以直接互连）";
                card.HintText = IsTestMode ? "" : NetworkReady ? "" : "首次使用需要做一次「网络初始化」：放行防火墙并设置固定地址。";
            }
        }

        /// <summary>The text next to the 数据同步 button: what will happen when it is pressed, or what is happening now.</summary>
        private void UpdateSyncBar(HubSnapshot s)
        {
            HasOwnOffer = s.OwnOffer != null;
            SyncButtonText = "数据同步";
            if (!s.HasSharedFolder)
            {
                SyncCaption = "创建或加入共享文件夹后，点这里把本机的改动发给其他电脑。";
                return;
            }
            if (!s.ManualSync)
            {
                SyncCaption = "自动同步已开启：保存的文件会自动同步到所有电脑，不需要按键。";
                return;
            }
            if (s.OwnOffer != null)
            {
                int waiting = s.OwnOffer.Responses.Count(r => r.Result == null);
                SyncCaption = waiting > 0
                    ? "已通知其他电脑，正在等待 " + waiting + " 台回应。没联网的电脑 45 秒后会自动跳过。"
                    : "正在把数据发给已接收的电脑…";
                return;
            }
            if (s.ReceivingFrom.Count > 0)
            {
                SyncCaption = "正在接收「" + string.Join("」、「", s.ReceivingFrom) + "」的数据…";
                return;
            }
            if (s.Offers.Count > 0)
            {
                SyncCaption = "有其他电脑发来了数据更新，请在上方选择「接收」或「不接收」。";
                return;
            }
            if (s.Members.Count == 0)
            {
                SyncCaption = "手动同步：改动先留在本机。有其他电脑加入后，点「数据同步」才会发出去。";
                return;
            }
            SyncCaption = "手动同步：改动先留在本机。点「数据同步」才会发给其他电脑，对方可以选择接收或不接收。";
        }

        private void UpdateOffers(HubSnapshot s)
        {
            List<OfferRow> rows = s.Offers.Select(o => new OfferRow
            {
                OfferId = o.Id,
                Title = "「" + StripNumberSuffix(o.FromName) + "」  ·  " + o.Time.ToString("HH:mm"),
                Detail = "接收后，这台电脑会收到对方的改动，两台电脑的共享文件夹保持一致。",
            }).ToList();
            HasOffers = rows.Count > 0;
            OffersHeaderText = rows.Count == 1
                ? "收到一条数据同步请求，请选择接收或不接收"
                : "收到 " + rows.Count + " 条数据同步请求，请选择接收或不接收";
            if (Same(rows, Offers)) return;
            Offers.Clear();
            foreach (OfferRow row in rows) Offers.Add(row);
        }

        private void UpdateOfferResponses(HubSnapshot s)
        {
            List<OfferResponseRow> rows = new List<OfferResponseRow>();
            OwnSyncOffer own = s.OwnOffer;
            if (own != null)
            {
                foreach (OfferResponse response in own.Responses)
                {
                    string state;
                    string tag;
                    if (response.Result == ControlChannel.Declined)
                    {
                        state = "未接收";
                        tag = "idle";
                    }
                    else if (response.Result == ControlChannel.Accepted)
                    {
                        bool done = response.Connected && response.Completion >= 100;
                        state = done ? "已接收 · 已同步" : response.Connected ? "已接收 · 正在传输 " + Format.Percent(response.Completion) : "已接收 · 等待上线";
                        tag = done ? "ok" : "warn";
                    }
                    else
                    {
                        state = response.Connected ? "等待回应" : "未连接，等待回应";
                        tag = "idle";
                    }
                    rows.Add(new OfferResponseRow
                    {
                        DeviceId = response.DeviceId,
                        Name = StripNumberSuffix(response.Name),
                        State = state,
                        Tag = tag,
                    });
                }
            }
            HasOfferResponses = rows.Count > 0;
            if (Same(rows, OfferResponses)) return;
            OfferResponses.Clear();
            foreach (OfferResponseRow row in rows) OfferResponses.Add(row);
        }

        private static bool Same(List<OfferRow> left, ObservableCollection<OfferRow> right)
        {
            if (left.Count != right.Count) return false;
            for (int i = 0; i < left.Count; i++)
            {
                if (left[i].OfferId != right[i].OfferId || left[i].Title != right[i].Title) return false;
            }
            return true;
        }

        private static bool Same(List<OfferResponseRow> left, ObservableCollection<OfferResponseRow> right)
        {
            if (left.Count != right.Count) return false;
            for (int i = 0; i < left.Count; i++)
            {
                if (left[i].DeviceId != right[i].DeviceId || left[i].State != right[i].State) return false;
            }
            return true;
        }

        private void UpdateMembers(HubSnapshot s, string prefix)
        {
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            List<MemberState> ordered = s.Members.OrderBy(m => m.Name, StringComparer.CurrentCulture).ToList();
            for (int index = 0; index < ordered.Count; index++)
            {
                MemberState member = ordered[index];
                seen.Add(member.DeviceId);
                if (!_rows.TryGetValue(member.DeviceId, out MemberRow row))
                {
                    row = new MemberRow(member.DeviceId);
                    _rows[member.DeviceId] = row;
                    Members.Insert(Math.Min(index, Members.Count), row);
                }
                row.Name = StripNumberSuffix(member.Name);
                row.AddressText = member.Octet.HasValue ? prefix + member.Octet.Value : member.PlannedAddress ?? "";
                row.IsConnected = member.Connected;
                row.IsPaused = member.Paused;
                row.IsInitiator = member.Introducer;
                row.PauseText = member.Paused ? "恢复" : "暂停";
                row.Completion = member.Completion;
                bool linkKnown = member.Connected || member.IsReachableOnLink;
                row.LinkText = Format.LinkName(linkKnown ? member.ViaLink : LinkKind.None);
                if (member.Paused)
                {
                    row.StateText = "已暂停";
                    row.StateTag = "idle";
                    row.ProgressText = member.NeedBytes > 0 ? "还有 " + Format.Bytes(member.NeedBytes) + " 没有同步" : "";
                }
                else if (!member.Connected)
                {
                    row.StateText = member.IsReachableOnLink ? "正在连接…" : "未连接";
                    row.StateTag = member.IsReachableOnLink ? "warn" : "idle";
                    row.ProgressText = member.NeedBytes > 0 ? "离线，还有 " + Format.Bytes(member.NeedBytes) + " 等着接收" : "";
                }
                else if (s.ManualSync && !s.GateOpen)
                {
                    // Nothing is exchanged right now; what the member has is not known.
                    row.StateText = "已连接 · 等待同步";
                    row.StateTag = "idle";
                    row.ProgressText = "";
                }
                else if (member.Completion >= 100)
                {
                    row.StateText = "已连接 · 已同步";
                    row.StateTag = "ok";
                    row.ProgressText = "";
                }
                else
                {
                    row.StateText = "已连接 · 同步中";
                    row.StateTag = "warn";
                    string eta = member.ViaLink == LinkKind.Bluetooth ? "，蓝牙约需 " + Format.BluetoothEstimate(member.NeedBytes) : "";
                    row.ProgressText = member.NeedItems > 0
                        ? Format.Bytes(member.NeedBytes) + " / " + member.NeedItems.ToString("N0") + " 项" + eta
                        : Format.Percent(member.Completion);
                }
            }
            foreach (string gone in _rows.Keys.Where(id => !seen.Contains(id)).ToList())
            {
                Members.Remove(_rows[gone]);
                _rows.Remove(gone);
            }
        }

        /// <summary>The stored name ends with the address number ("小明的电脑 [13]"); the list shows the number separately.</summary>
        private static string StripNumberSuffix(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            int open = name.LastIndexOf('[');
            return open > 0 && name.EndsWith("]", StringComparison.Ordinal) ? name.Substring(0, open).TrimEnd() : name;
        }

        private void UpdatePending(HubSnapshot s, string prefix)
        {
            Pending.Clear();
            foreach (PendingRequest request in s.Pending)
            {
                Pending.Add(new PendingRow
                {
                    DeviceId = request.DeviceId,
                    Title = StripNumberSuffix(request.Name) + (request.SuggestedOctet.HasValue ? "  ·  " + prefix + request.SuggestedOctet.Value : ""),
                    Detail = "设备 " + Format.ShortId(request.DeviceId) + (string.IsNullOrEmpty(request.Address) ? "" : "  ·  来自 " + request.Address),
                });
            }
            HasPending = Pending.Count > 0;
            PendingHeaderText = Pending.Count == 1 ? "有 1 台电脑请求加入共享文件夹" : "有 " + Pending.Count + " 台电脑请求加入共享文件夹";
        }

        private void UpdateSync(HubSnapshot s)
        {
            IsWaitingForApproval = s.IsWaitingForApproval;
            UpdateOfferResponses(s);
            if (!s.HasSharedFolder)
            {
                SyncHeadline = "还没有共享文件夹";
                SyncTag = "idle";
                SyncDetail = "";
                IsSyncing = false;
            }
            else if (!s.CoreRunning)
            {
                SyncHeadline = "同步内核未运行";
                SyncTag = "error";
                SyncDetail = s.CoreError ?? "";
                IsSyncing = false;
            }
            else if (s.ManualSync && s.Offers.Count > 0)
            {
                SyncHeadline = "收到数据同步请求";
                SyncTag = "warn";
                SyncDetail = "请在窗口上方选择「接收」或「不接收」。";
                IsSyncing = false;
            }
            else if (s.ManualSync && !s.GateOpen)
            {
                SyncHeadline = s.Members.Count == 0 ? "共享文件夹已就绪（手动同步）" : "改动留在本机，等待「数据同步」";
                SyncTag = "idle";
                SyncDetail = s.GlobalFiles == 0
                    ? "共享文件夹还是空的。点上方「数据同步」接收其他电脑上的现有文件。"
                    : "点上方「数据同步」后，其他电脑会收到请求，由对方选择接收或不接收。别人发来的请求会出现在主窗口上方。";
                IsSyncing = false;
            }
            else if (s.NeedBytes > 0 || s.NeedItems > 0)
            {
                SyncHeadline = "正在接收 " + Format.Bytes(s.NeedBytes);
                SyncTag = "warn";
                SyncDetail = s.NeedItems.ToString("N0") + " 项等待完成" + (ActiveLink(s) == LinkKind.Bluetooth ? "  ·  当前走蓝牙，约需 " + Format.BluetoothEstimate(s.NeedBytes) : "");
                IsSyncing = true;
            }
            else if (s.ManualSync && s.OwnOffer != null)
            {
                int waiting = s.OwnOffer.Responses.Count(r => r.Result == null);
                SyncHeadline = waiting > 0 ? "正在同步，等待 " + waiting + " 台电脑回应" : "正在同步";
                SyncTag = "warn";
                SyncDetail = "已接收的电脑正在接收本机的改动；两小时后仍未回应的电脑不再等待。";
                IsSyncing = true;
            }
            else if (s.Members.Any(m => m.Connected && m.Completion < 100))
            {
                SyncHeadline = "正在发送给其他成员";
                SyncTag = "warn";
                SyncDetail = "";
                IsSyncing = true;
            }
            else if (s.ConnectedCount == 0 && s.Members.Count > 0)
            {
                SyncHeadline = "没有连接到任何成员";
                SyncTag = "idle";
                SyncDetail = "请确认网线或蓝牙已经连接，对方的电脑也已打开本程序。";
                IsSyncing = false;
            }
            else
            {
                SyncHeadline = s.Members.Count == 0 ? "共享文件夹已就绪" : s.ManualSync ? "本次同步完成" : "所有成员都已同步";
                SyncTag = "ok";
                SyncDetail = s.ManualSync ? "改动留在本机，直到下次点「数据同步」。" : "";
                IsSyncing = false;
            }
            NeedInText = s.HasSharedFolder && s.NeedBytes > 0 ? "本机待接收：" + Format.Bytes(s.NeedBytes) : "";
            long sending = s.Members.Where(m => m.Connected).Sum(m => m.NeedBytes);
            NeedOutText = s.HasSharedFolder && sending > 0 ? "待发送给成员：" + Format.Bytes(sending) : "";
            NeedInfoVisible = NeedInText.Length > 0 || NeedOutText.Length > 0;

            HasConflicts = s.ConflictCount > 0;
            ConflictsText = HasConflicts ? s.ConflictCount + " 个冲突文件。两个人同时改了同一个文件时，两个版本都会保留下来。" : "";
            if (!Same(s.ConflictSamples, Conflicts))
            {
                Conflicts.Clear();
                foreach (string sample in s.ConflictSamples)
                {
                    Conflicts.Add(new ConflictItem { RelativePath = sample, FullPath = System.IO.Path.Combine(s.SharedFolderPath ?? "", sample) });
                }
            }

            List<ChangeRow> changes = s.RecentChanges.Take(40).Select(c => new ChangeRow
            {
                TimeText = c.Time.ToString("HH:mm:ss"),
                Item = c.Item,
                State = c.IsError ? "失败" : c.Action == "delete" ? "已删除" : "已同步",
                IsError = c.IsError,
            }).ToList();
            HasChanges = changes.Count > 0;
            if (!Same(changes, RecentChanges))
            {
                RecentChanges.Clear();
                foreach (ChangeRow change in changes) RecentChanges.Add(change);
            }
        }

        private static bool Same(IReadOnlyList<string> left, ObservableCollection<ConflictItem> right)
        {
            if (left.Count != right.Count) return false;
            for (int i = 0; i < left.Count; i++)
            {
                if (left[i] != right[i].RelativePath) return false;
            }
            return true;
        }

        private static bool Same(List<ChangeRow> left, ObservableCollection<ChangeRow> right)
        {
            if (left.Count != right.Count) return false;
            for (int i = 0; i < left.Count; i++)
            {
                if (left[i].TimeText != right[i].TimeText || left[i].Item != right[i].Item || left[i].State != right[i].State) return false;
            }
            return true;
        }

        private static LinkKind ActiveLink(HubSnapshot s)
        {
            LinkSnapshot links = s.Links ?? LinkSnapshot.Empty;
            return links.Bluetooth.IsUp && !links.Wired.IsUp ? LinkKind.Bluetooth : LinkKind.Wired;
        }

        private void UpdateSettings(HubSnapshot s)
        {
            NetworkInitResult init = s.NetworkInit;
            NetworkInitNeedsRedo = _controller.NetworkInitNeedsRedo;
            if (IsTestMode)
            {
                // Nothing to initialize: there are no network buttons in this mode.
                NetworkSummary = "单机测试模式";
                NetworkTag = "ok";
                NetworkDetails = "不使用防火墙和固定地址，所有成员都在本机（127.0.0.1）。";
                NetworkReady = false;
                NetworkInitNeedsRedo = false;
            }
            else if (init == null)
            {
                NetworkSummary = "尚未检查";
                NetworkTag = "idle";
                NetworkDetails = "点击「重新检测」可以查看防火墙和固定地址的状态。";
                NetworkReady = false;
            }
            else
            {
                NetworkReady = init.SyncthingRule && init.IpConfigured && !NetworkInitNeedsRedo;
                NetworkTag = NetworkReady ? "ok" : "warn";
                AppConfig config = _controller.Config;
                string allAddresses = config.OwnAddress + " / " + config.BluetoothAddress + " / " + config.UsbAddress;
                List<string> parts = new List<string>();
                if (!init.SyncthingRule) parts.Add("防火墙还没有放行同步程序");
                else if (NetworkInitNeedsRedo) parts.Add("程序目录移动过，防火墙规则需要重新创建");
                if (!init.IpConfigured)
                {
                    List<string> missing = init.Adapters
                        .Where(a => !a.HasIp && !string.Equals(a.Status, "Disabled", StringComparison.OrdinalIgnoreCase))
                        .Select(a => "「" + a.Name + "」还没有固定地址 " + a.Address)
                        .ToList();
                    if (missing.Count > 0) parts.AddRange(missing);
                    else parts.Add("固定地址 " + allAddresses + " 还没有配置");
                }
                if (parts.Count == 0) parts.Add("防火墙已放行，固定地址 " + allAddresses + " 已配置（网线 / 蓝牙 / USB）");
                NetworkSummary = NetworkReady ? "网络已就绪" : "网络初始化未完成";
                NetworkDetails = string.Join("；", parts) + "。" + (init.Errors.Count > 0 ? " " + string.Join("；", init.Errors) : "");
            }
            GuiAddress = _controller.IsCoreRunning ? "http://127.0.0.1:" + _controller.Config.GuiPort + "/" : "";
            GuiUser = _controller.Config.GuiUser;
            GuiPassword = _controller.Config.GuiPassword;
            SharedFolderPath = _controller.Config.SharedFolderPath ?? "";
        }

        private void RefreshLog()
        {
            if ((DateTime.Now - _logRefreshedAt).TotalSeconds < 3) return;
            _logRefreshedAt = DateTime.Now;
            IReadOnlyList<string> tail = _controller.Log.Tail;
            StringBuilder sb = new StringBuilder();
            for (int i = Math.Max(0, tail.Count - 200); i < tail.Count; i++) sb.AppendLine(tail[i]);
            LogTail = sb.ToString();
        }

        // ------------------------------------------------------------------
        // Actions
        // ------------------------------------------------------------------

        private void ShowNotice(Notice notice)
        {
            Notice = new NoticeBanner { Kind = notice.Kind, Message = notice.Message, TimeText = DateTime.Now.ToString("HH:mm:ss") };
            _noticeShownAt = DateTime.Now;
            NoticeRaised?.Invoke(Notice);
        }

        /// <summary>Runs something that returns an error text; the error is shown through <see cref="ShowError"/>.</summary>
        private void Run(Func<string> action)
        {
            Task.Run(() =>
            {
                string error;
                try { error = action(); }
                catch (Exception ex) { error = ex.Message; }
                if (!string.IsNullOrEmpty(error)) _onUi(() => ShowError?.Invoke("操作没有完成", error));
            });
        }

        private void NetworkInit(bool undo)
        {
            IsNetworkBusy = true;
            Task.Run(async () =>
            {
                NetworkInitResult result = await _controller.RunNetworkInitAsync(undo).ConfigureAwait(false);
                _onUi(() =>
                {
                    IsNetworkBusy = false;
                    if (!result.Ok && !result.UserCancelled)
                    {
                        ShowError?.Invoke(undo ? "撤销网络设置没有完成" : "网络初始化没有完成", string.Join("\n", result.Errors));
                    }
                });
            });
        }

        /// <summary>The 数据同步 button: announces this computer's changes; the other members answer.</summary>
        private void Sync()
        {
            Task.Run(() =>
            {
                string error = _controller.PressSync();
                if (!string.IsNullOrEmpty(error)) _onUi(() => ShowError?.Invoke("数据同步没有开始", error));
            });
        }

        private void SetSyncMode(bool manual)
        {
            Run(() => _controller.SetSyncMode(manual ? AppConfig.ManualMode : AppConfig.AutoMode));
        }

        private void RecheckNetwork()
        {
            IsNetworkBusy = true;
            Task.Run(async () =>
            {
                try { await _controller.QueryNetworkStateAsync().ConfigureAwait(false); }
                catch { /* the snapshot carries the failure */ }
                finally { _onUi(() => IsNetworkBusy = false); }
            });
        }

        private void RestartCore()
        {
            if (Confirm != null && !Confirm("重启同步内核", "这会中断同步几秒钟，确定要重启吗？")) return;
            Task.Run(() =>
            {
                string error;
                try { _controller.RestartCore(); error = null; }
                catch (Exception ex) { error = ex.Message; }
                if (error != null) _onUi(() => ShowError?.Invoke("重启失败", error));
            });
        }

        private void RemoveMember(object parameter)
        {
            if (!(parameter is MemberRow row)) return;
            if (Confirm != null && !Confirm("移除成员", "确定要把「" + row.Name + "」移出共享文件夹吗？\n对方的电脑上会保留已经同步的文件，但不再收到新的改动。")) return;
            Run(() => _controller.RemoveMember(row.DeviceId));
        }

        private void TogglePause(object parameter)
        {
            if (!(parameter is MemberRow row)) return;
            try { _controller.SetDevicePaused(row.DeviceId, !row.IsPaused); }
            catch (Exception ex) { ShowError?.Invoke("操作失败", ex.Message); }
        }

        private void OpenConflictFolder(object parameter)
        {
            if (!(parameter is ConflictItem conflict)) return;
            try { Shell.OpenDirectory(System.IO.Path.GetDirectoryName(conflict.FullPath)); }
            catch (Exception ex) { ShowError?.Invoke("无法打开文件夹", ex.Message); }
        }

        private void OpenLogFolder()
        {
            try { Shell.OpenDirectory(System.IO.Path.GetDirectoryName(_controller.Paths.HubLogFile)); }
            catch (Exception ex) { ShowError?.Invoke("无法打开文件夹", ex.Message); }
        }

        private void ConnectBluetooth()
        {
            try { HubController.OpenBluetoothSettings(); }
            catch (Exception ex)
            {
                ShowError?.Invoke("无法打开设置", ex.Message);
                return;
            }
            Bluetooth.ShowGuide = true;
        }

        private void Copy(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try
            {
                Clipboard.SetText(text);
                ShowMessage?.Invoke("已复制到剪贴板");
            }
            catch (Exception ex)
            {
                ShowError?.Invoke("复制失败", ex.Message);
            }
        }
    }
}
