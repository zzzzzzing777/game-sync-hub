using System;
using System.ComponentModel;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using GameSyncHub.Core;
using GameSyncHub.ViewModels;

namespace GameSyncHub
{
    public partial class MainWindow : Window
    {
        private readonly HubController _controller;
        private readonly MainViewModel _viewModel;
        private readonly DispatcherTimer _timer;

        public MainWindow(HubController controller, MainViewModel viewModel)
        {
            InitializeComponent();
            _controller = controller;
            _viewModel = viewModel;
            DataContext = viewModel;

            // Dialog services stay in the view so the view model has no UI dependencies.
            _viewModel.Confirm = (title, text) =>
                MessageBox.Show(this, text, title, MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;
            _viewModel.ShowError = (title, text) =>
                MessageBox.Show(this, text, title, MessageBoxButton.OK, MessageBoxImage.Error);
            _viewModel.ShowMessage = text => ShowNotice("info", text);
            _viewModel.EditIgnores = EditIgnores;
            _viewModel.ShowInvite = ShowInvite;

            _timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(1200),
            };
            _timer.Tick += (s, e) => _viewModel.Refresh(_controller.Snapshot);
            _timer.Start();
            _viewModel.Refresh(_controller.Snapshot);
        }

        /// <summary>Set by the application so minimize / close can fall back to the tray.</summary>
        public TrayIconController Tray { get; set; }

        public void ShowNotice(string kind, string message)
        {
            _viewModel.Notice = new NoticeBanner { Kind = kind, Message = message, TimeText = DateTime.Now.ToString("HH:mm:ss") };
        }

        private void EditIgnores()
        {
            IgnoreEditorWindow editor = new IgnoreEditorWindow(
                _controller.GetIgnoresText(),
                string.Join("\n", GameSyncHub.Core.IgnoreRules.LoadTemplate(_controller.Paths.IgnoreTemplate)))
            {
                Owner = this,
            };
            if (editor.ShowDialog() != true) return;
            string error = _controller.SetIgnoresText(editor.Text);
            if (error != null) MessageBox.Show(this, error, "规则没有保存", MessageBoxButton.OK, MessageBoxImage.Error);
            else ShowNotice("info", "排除规则已更新。");
        }

        private void ShowInvite(string inviteText)
        {
            if (string.IsNullOrEmpty(inviteText))
            {
                MessageBox.Show(this, "同步内核还没有准备好，请等几秒钟再试。", "暂时无法生成邀请码", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            new InviteWindow(inviteText) { Owner = this }.ShowDialog();
        }

        protected override void OnStateChanged(EventArgs e)
        {
            base.OnStateChanged(e);
            if (WindowState == WindowState.Minimized && Tray != null)
            {
                Hide();
                Tray.HintBackgroundOnce();
            }
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (_viewModel.CloseToTray && Tray != null)
            {
                e.Cancel = true;
                Hide();
                Tray.HintBackgroundOnce();
                return;
            }
            _timer.Stop();
        }
    }
}
