using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using GameSyncHub.Core;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace GameSyncHub
{
    /// <summary>
    /// First-run wizard: name and number, network initialization, create the
    /// shared folder or join one. The core is started only after the network
    /// step, so the firewall rules exist before Syncthing listens.
    /// </summary>
    public partial class SetupWindow : Window
    {
        private enum Step { Welcome, Identity, Network, Role, Create, Join, Invite, Done }

        private readonly HubController _controller;
        private Step _step = Step.Welcome;
        private bool _busy;
        private NetworkInitResult _network;
        private string _invite;
        private bool _joinPathTouched;

        public bool Completed { get; private set; }

        public SetupWindow(HubController controller)
        {
            InitializeComponent();
            _controller = controller;
            NameBox.Text = controller.Config.DeviceName;
            NumberBox.Text = Math.Max(AppConfig.MinOctet, controller.Config.IpOctet).ToString();
            UpdateAddressPreview();
            ShowStep(Step.Welcome);
        }

        // ------------------------------------------------------------------
        // Navigation
        // ------------------------------------------------------------------

        private void ShowStep(Step step)
        {
            _step = step;
            ErrorText.Text = "";
            PanelWelcome.Visibility = step == Step.Welcome ? Visibility.Visible : Visibility.Collapsed;
            PanelIdentity.Visibility = step == Step.Identity ? Visibility.Visible : Visibility.Collapsed;
            PanelNetwork.Visibility = step == Step.Network ? Visibility.Visible : Visibility.Collapsed;
            PanelRole.Visibility = step == Step.Role ? Visibility.Visible : Visibility.Collapsed;
            PanelCreate.Visibility = step == Step.Create ? Visibility.Visible : Visibility.Collapsed;
            PanelJoin.Visibility = step == Step.Join ? Visibility.Visible : Visibility.Collapsed;
            PanelInvite.Visibility = step == Step.Invite ? Visibility.Visible : Visibility.Collapsed;
            PanelDone.Visibility = step == Step.Done ? Visibility.Visible : Visibility.Collapsed;

            NextButton.Visibility = Visibility.Visible;
            SkipButton.Visibility = Visibility.Collapsed;
            BackButton.Visibility = Visibility.Visible;
            switch (step)
            {
                case Step.Welcome:
                    StepTitle.Text = "欢迎使用";
                    StepHint.Text = "先花一分钟了解它会做什么。";
                    NextButton.Content = "开始";
                    BackButton.Visibility = Visibility.Collapsed;
                    break;
                case Step.Identity:
                    StepTitle.Text = "第 1 步：本机信息";
                    StepHint.Text = "名字和编号会显示给其他成员。";
                    NextButton.Content = "下一步";
                    break;
                case Step.Network:
                    if (_controller.Settings.LoopbackMode)
                    {
                        ShowStep(Step.Role); // nothing to initialize in single-machine test mode
                        break;
                    }
                    StepTitle.Text = "第 2 步：网络初始化";
                    StepHint.Text = "放行防火墙并设置固定地址，需要管理员确认一次。";
                    NextButton.Content = "网络初始化（管理员）";
                    SkipButton.Visibility = Visibility.Visible;
                    _ = RecheckNetworkAsync();
                    break;
                case Step.Role:
                    StepTitle.Text = "第 3 步：创建或加入";
                    StepHint.Text = "选择这台电脑的角色。";
                    NextButton.Visibility = Visibility.Collapsed;
                    break;
                case Step.Create:
                    StepTitle.Text = "创建共享文件夹";
                    StepHint.Text = "这台电脑是发起人：文件夹里的内容会成为大家的起点。";
                    NextButton.Content = "创建并生成邀请码";
                    BackButton.Visibility = Visibility.Visible;
                    if (string.IsNullOrWhiteSpace(CreatePathBox.Text))
                    {
                        CreatePathBox.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GameSync", "共享游戏");
                    }
                    if (string.IsNullOrWhiteSpace(LabelBox.Text)) LabelBox.Text = new DirectoryInfo(CreatePathBox.Text).Name;
                    break;
                case Step.Join:
                    StepTitle.Text = "用邀请码加入";
                    StepHint.Text = "粘贴发起人发给你的邀请码。";
                    NextButton.Content = "加入";
                    BackButton.Visibility = Visibility.Visible;
                    break;
                case Step.Invite:
                    StepTitle.Text = "邀请码";
                    StepHint.Text = "把它发给其他电脑，他们就能加入。";
                    NextButton.Content = "完成";
                    BackButton.Visibility = Visibility.Collapsed;
                    break;
                case Step.Done:
                    StepTitle.Text = "等待发起人同意";
                    StepHint.Text = "同意之后文件就会开始同步。";
                    NextButton.Content = "完成";
                    BackButton.Visibility = Visibility.Collapsed;
                    break;
            }
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            NextButton.IsEnabled = !busy;
            BackButton.IsEnabled = !busy;
            SkipButton.IsEnabled = !busy;
        }

        private bool NetworkReady() =>
            _network != null && _network.SyncthingRule && _network.IpConfigured && !_controller.NetworkInitNeedsRedo;

        // ------------------------------------------------------------------
        // Button handlers
        // ------------------------------------------------------------------

        private async void Next_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            ErrorText.Text = "";
            switch (_step)
            {
                case Step.Welcome:
                    ShowStep(Step.Identity);
                    break;
                case Step.Identity:
                {
                    if (!int.TryParse(NumberBox.Text, out int octet))
                    {
                        ErrorText.Text = "请输入 " + AppConfig.MinOctet + " 到 " + AppConfig.MaxOctet + " 之间的编号。";
                        return;
                    }
                    string problem = HubController.ValidateIdentity(NameBox.Text, octet);
                    if (problem != null)
                    {
                        ErrorText.Text = problem;
                        return;
                    }
                    _controller.ConfigureIdentity(NameBox.Text, octet);
                    ShowStep(Step.Network);
                    break;
                }
                case Step.Network:
                    if (NetworkReady())
                    {
                        ShowStep(Step.Role);
                    }
                    else
                    {
                        await RunNetworkInitAsync();
                    }
                    break;
                case Step.Create:
                    await CreateAsync();
                    break;
                case Step.Join:
                    await JoinAsync();
                    break;
                case Step.Invite:
                case Step.Done:
                    Finish();
                    break;
            }
        }

        private void Finish()
        {
            _controller.FinishSetup();
            Completed = true;
            DialogResult = true;
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            switch (_step)
            {
                case Step.Identity: ShowStep(Step.Welcome); break;
                case Step.Network: ShowStep(Step.Identity); break;
                case Step.Role: ShowStep(Step.Network); break;
                case Step.Create:
                case Step.Join: ShowStep(Step.Role); break;
            }
        }

        private void Skip_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            if (_step == Step.Network) ShowStep(Step.Role);
        }

        private void CreateCard_Click(object sender, RoutedEventArgs e)
        {
            if (!_busy) ShowStep(Step.Create);
        }

        private void JoinCard_Click(object sender, RoutedEventArgs e)
        {
            if (!_busy) ShowStep(Step.Join);
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            // The folder exists from the invite step on; never send the user through the wizard again.
            if (_step == Step.Invite || _step == Step.Done) Finish();
            base.OnClosing(e);
        }

        // ------------------------------------------------------------------
        // Network step
        // ------------------------------------------------------------------

        private async Task RecheckNetworkAsync()
        {
            SetBusy(true);
            NetworkStatusText.Text = "正在检查…";
            try
            {
                _network = await _controller.QueryNetworkStateAsync().ConfigureAwait(true);
                NetworkStatusText.Text = RenderNetwork(_network);
                NextButton.Content = NetworkReady() ? "下一步" : "网络初始化（管理员）";
            }
            catch (Exception ex)
            {
                NetworkStatusText.Text = "检查失败：" + ex.Message;
            }
            finally
            {
                SetBusy(false);
            }
        }

        private async Task RunNetworkInitAsync()
        {
            SetBusy(true);
            NextButton.Content = "等待管理员确认…";
            NetworkStatusText.Text = "请在弹出的窗口里点「是」。";
            try
            {
                NetworkInitResult result = await _controller.RunNetworkInitAsync(undo: false).ConfigureAwait(true);
                if (result.Ok)
                {
                    _network = result;
                    NetworkStatusText.Text = RenderNetwork(result);
                    ShowStep(Step.Role);
                    return;
                }
                ErrorText.Text = result.UserCancelled
                    ? "已取消管理员确认，网络设置没有更改。可以再点一次按钮，或者选择「跳过，稍后再做」。"
                    : "网络初始化没有完成：" + string.Join("\n", result.Errors);
                _network = result;
                NetworkStatusText.Text = RenderNetwork(result);
            }
            catch (Exception ex)
            {
                ErrorText.Text = "网络初始化出错：" + ex.Message;
            }
            finally
            {
                SetBusy(false);
            }
        }

        private string RenderNetwork(NetworkInitResult result)
        {
            StringBuilder sb = new StringBuilder();
            AppConfig config = _controller.Config;
            sb.AppendLine("网线 / USB 网卡（地址 " + config.OwnAddress + "）");
            bool anyWired = false;
            foreach (AdapterState adapter in result.Adapters)
            {
                if (adapter.Kind != "wired") continue;
                anyWired = true;
                sb.Append("  ").Append(adapter.Name).Append("  (").Append(adapter.Description).AppendLine(")");
                sb.Append("    网线：").AppendLine(string.Equals(adapter.Status, "Up", StringComparison.OrdinalIgnoreCase) ? "已连接" : "未插入");
                sb.Append("    固定地址 ").Append(adapter.Address ?? config.OwnAddress).Append("：").AppendLine(adapter.HasIp ? "已配置" : "未配置");
            }
            if (!anyWired) sb.AppendLine("  没有检测到网口（笔记本可以用 USB / Type-C 网卡转接器）");

            bool anyUsb = false;
            foreach (AdapterState adapter in result.Adapters)
            {
                if (adapter.Kind != "usb") continue;
                if (!anyUsb) sb.AppendLine("USB / Type-C 直连（地址 " + config.UsbAddress + "）");
                anyUsb = true;
                sb.Append("  ").Append(adapter.Name).Append("  (").Append(adapter.Description).AppendLine(")");
                sb.Append("    固定地址 ").Append(adapter.Address ?? config.UsbAddress).Append("：").AppendLine(adapter.HasIp ? "已配置" : "未配置");
            }
            if (!anyUsb) sb.AppendLine("USB / Type-C 直连：未检测到（插上雷电/USB4 数据线或 USB 直连线后可以再做一次）");

            sb.AppendLine("蓝牙（地址 " + config.BluetoothAddress + "）");
            bool anyBluetooth = false;
            foreach (AdapterState adapter in result.Adapters)
            {
                if (adapter.Kind != "bluetooth") continue;
                anyBluetooth = true;
                sb.Append("  ").AppendLine(adapter.Name);
                sb.Append("    固定地址 ").Append(adapter.Address ?? config.BluetoothAddress).Append("：").AppendLine(adapter.HasIp ? "已配置" : "未配置");
            }
            if (!anyBluetooth) sb.AppendLine("  没有检测到蓝牙适配器");
            sb.Append("防火墙（同步程序）：").AppendLine(result.SyncthingRule ? "已放行" : "未放行");
            if (result.Errors.Count > 0) sb.AppendLine("提示：" + string.Join("；", result.Errors));
            return sb.ToString().TrimEnd();
        }

        // ------------------------------------------------------------------
        // Create / join
        // ------------------------------------------------------------------

        private async Task CreateAsync()
        {
            string path = CreatePathBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(path))
            {
                ErrorText.Text = "请选择共享文件夹的位置。";
                return;
            }
            string label = LabelBox.Text; // read on the UI thread; the work below runs elsewhere
            SetBusy(true);
            try
            {
                string error = await Task.Run(() => _controller.StartCore()).ConfigureAwait(true);
                if (error != null)
                {
                    ErrorText.Text = error;
                    return;
                }
                string invite = null;
                error = await Task.Run(() => _controller.CreateSharedFolder(path, label, out invite)).ConfigureAwait(true);
                if (error != null)
                {
                    ErrorText.Text = error;
                    return;
                }
                _invite = invite;
                InviteOutBox.Text = invite;
                ShowStep(Step.Invite);
            }
            finally
            {
                SetBusy(false);
            }
        }

        private async Task JoinAsync()
        {
            InvitePayload payload;
            try
            {
                payload = Invite.Decode(InviteBox.Text);
            }
            catch (FormatException ex)
            {
                ErrorText.Text = ex.Message;
                return;
            }
            string path = JoinPathBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(path)) path = DefaultJoinPath(payload);
            string inviteText = InviteBox.Text; // read on the UI thread; the work below runs elsewhere
            SetBusy(true);
            try
            {
                string error = await Task.Run(() => _controller.StartCore()).ConfigureAwait(true);
                if (error != null)
                {
                    ErrorText.Text = error;
                    return;
                }
                error = await Task.Run(() => _controller.JoinByInvite(inviteText, path)).ConfigureAwait(true);
                if (error != null)
                {
                    ErrorText.Text = error;
                    return;
                }
                DonePathText.Text = _controller.Config.SharedFolderPath;
                ShowStep(Step.Done);
            }
            finally
            {
                SetBusy(false);
            }
        }

        private static string DefaultJoinPath(InvitePayload payload)
        {
            string label = string.IsNullOrWhiteSpace(payload.Folder.Label) ? "共享游戏" : SanitizeFileName(payload.Folder.Label);
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GameSync", label);
        }

        private static string SanitizeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name.Trim();
        }

        // ------------------------------------------------------------------
        // Small controls
        // ------------------------------------------------------------------

        private void UpdateAddressPreview()
        {
            AddressPreview.Text = "这台电脑的地址：" + _controller.Config.AddressPrefix + NumberBox.Text;
        }

        private void NumberBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            e.Handled = !(e.Text.Length > 0 && char.IsDigit(e.Text[0]));
        }

        private void NumberBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            UpdateAddressPreview();
        }

        private void InviteBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (_joinPathTouched) return;
            try
            {
                JoinPathBox.Text = DefaultJoinPath(Invite.Decode(InviteBox.Text));
            }
            catch (FormatException)
            {
                // Not a complete invite yet; leave the path box alone.
            }
        }

        private void BrowseCreate_Click(object sender, RoutedEventArgs e)
        {
            string picked = PickFolder("选择共享文件夹（可以直接选现有的游戏项目文件夹）");
            if (picked != null)
            {
                CreatePathBox.Text = picked;
                LabelBox.Text = new DirectoryInfo(picked).Name;
            }
        }

        private void BrowseJoin_Click(object sender, RoutedEventArgs e)
        {
            string picked = PickFolder("选择同步到哪个文件夹");
            if (picked != null)
            {
                JoinPathBox.Text = picked;
                _joinPathTouched = true;
            }
        }

        private string PickFolder(string description)
        {
            using (Forms.FolderBrowserDialog dialog = new Forms.FolderBrowserDialog
            {
                Description = description,
                ShowNewFolderButton = true,
            })
            {
                return dialog.ShowDialog(new WindowHandle(this)) == Forms.DialogResult.OK ? dialog.SelectedPath : null;
            }
        }

        private sealed class WindowHandle : Forms.IWin32Window
        {
            public WindowHandle(Window window)
            {
                Handle = new WindowInteropHelper(window).Handle;
            }

            public IntPtr Handle { get; }
        }

        private void CopyInvite_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(_invite ?? InviteOutBox.Text);
                StepHint.Text = "已复制到剪贴板。";
            }
            catch (Exception ex)
            {
                ErrorText.Text = "复制失败：" + ex.Message;
            }
        }

        private void SaveInvite_Click(object sender, RoutedEventArgs e)
        {
            SaveFileDialog dialog = new SaveFileDialog
            {
                FileName = "GameSyncHub-邀请码.txt",
                Filter = "文本文件 (*.txt)|*.txt",
                Title = "保存邀请码",
            };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                File.WriteAllText(dialog.FileName, _invite ?? InviteOutBox.Text, new UTF8Encoding(false));
                StepHint.Text = "已保存到 " + dialog.FileName;
            }
            catch (Exception ex)
            {
                ErrorText.Text = "保存失败：" + ex.Message;
            }
        }

        private void LoadInviteFile_Click(object sender, RoutedEventArgs e)
        {
            OpenFileDialog dialog = new OpenFileDialog { Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*", Title = "读取邀请码" };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                InviteBox.Text = File.ReadAllText(dialog.FileName, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                ErrorText.Text = "读取失败：" + ex.Message;
            }
        }
    }
}
