using System;
using System.IO;
using System.Windows;
using GameSyncHub.Core;
using GameSyncHub.ViewModels;
using Application = System.Windows.Application;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace GameSyncHub
{
    /// <summary>The notification-area icon: keeps the app reachable while the window is hidden.</summary>
    public sealed class TrayIconController : IDisposable
    {
        private readonly WinForms.NotifyIcon _tray;
        private readonly Window _window;
        private bool _hinted;

        public TrayIconController(Window window, MainViewModel viewModel, HubController controller)
        {
            _window = window;
            _tray = new WinForms.NotifyIcon
            {
                Icon = LoadIcon(),
                Text = "游戏共享同步平台",
                Visible = true,
            };

            WinForms.ContextMenuStrip menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("打开主界面", null, (s, e) => ShowWindow());
            menu.Items.Add("数据同步", null, (s, e) =>
            {
                try
                {
                    string error = controller.PressSync();
                    if (error != null) ShowBalloon(WinForms.ToolTipIcon.Warning, "数据同步没有开始", error);
                }
                catch (Exception ex)
                {
                    ShowBalloon(WinForms.ToolTipIcon.Error, "数据同步没有开始", ex.Message);
                }
            });
            menu.Items.Add("立即重新连接成员", null, (s, e) => controller.NudgeReconnect(force: true));
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("退出", null, (s, e) => Application.Current.Shutdown());
            _tray.ContextMenuStrip = menu;
            _tray.DoubleClick += (s, e) => ShowWindow();

            viewModel.NoticeRaised += banner =>
            {
                try
                {
                    _tray.BalloonTipIcon = banner.Kind == "error" ? WinForms.ToolTipIcon.Error
                        : banner.Kind == "warn" ? WinForms.ToolTipIcon.Warning
                        : WinForms.ToolTipIcon.Info;
                    _tray.BalloonTipTitle = "游戏共享同步平台";
                    _tray.BalloonTipText = banner.Message;
                    _tray.ShowBalloonTip(4000);
                }
                catch { /* the shell may refuse balloons; nothing to do */ }
            };
        }

        private void ShowBalloon(WinForms.ToolTipIcon icon, string title, string text)
        {
            try
            {
                _tray.BalloonTipIcon = icon;
                _tray.BalloonTipTitle = title;
                _tray.BalloonTipText = text;
                _tray.ShowBalloonTip(5000);
            }
            catch { /* ignore */ }
        }

        public void ShowWindow()
        {
            _window.Show();
            _window.WindowState = WindowState.Normal;
            _window.Activate();
        }

        /// <summary>Tells the user once that closing the window did not quit the app.</summary>
        public void HintBackgroundOnce()
        {
            if (_hinted) return;
            _hinted = true;
            try
            {
                _tray.BalloonTipTitle = "游戏共享同步平台";
                _tray.BalloonTipText = "程序仍在后台运行，同步不会中断。双击这个图标可以重新打开窗口。";
                _tray.BalloonTipIcon = WinForms.ToolTipIcon.Info;
                _tray.ShowBalloonTip(5000);
            }
            catch { /* ignore */ }
        }

        private static Drawing.Icon LoadIcon()
        {
            // The .ico is compiled into the exe as a WPF resource; take the 32px entry for the tray.
            using (MemoryStream copy = new MemoryStream())
            {
                Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico")).Stream.CopyTo(copy);
                copy.Position = 0;
                using (Drawing.Icon all = new Drawing.Icon(copy))
                {
                    return new Drawing.Icon(all, new Drawing.Size(32, 32));
                }
            }
        }

        public void Dispose()
        {
            _tray.Visible = false;
            _tray.Icon?.Dispose();
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
        }
    }
}
