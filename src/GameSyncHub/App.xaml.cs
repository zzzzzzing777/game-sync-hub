using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using GameSyncHub.Core;
using GameSyncHub.ViewModels;

namespace GameSyncHub
{
    /// <summary>
    /// Command line:
    ///   --minimized            start hidden in the notification area
    ///   --data-dir &lt;path&gt;    keep settings and sync data somewhere else than %LOCALAPPDATA%\GameSyncHub
    ///   --loopback             single-machine test mode: talk only to 127.0.0.1, no firewall or network setup
    /// </summary>
    public partial class App : Application
    {
        private Mutex _instance;
        private HubController _controller;
        private TrayIconController _tray;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            bool startHidden = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
            string dataDir = FindOption(e.Args, "--data-dir");
            bool loopback = e.Args.Any(a => string.Equals(a, "--loopback", StringComparison.OrdinalIgnoreCase));

            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                try { _controller?.Log.Error("未处理的异常：" + args.ExceptionObject); } catch { /* nothing left to do */ }
            };
            TaskScheduler.UnobservedTaskException += (s, args) => args.SetObserved();

            HubPaths paths = dataDir != null
                ? new HubPaths(AppDomain.CurrentDomain.BaseDirectory, Path.GetFullPath(dataDir))
                : HubPaths.CreateDefault();

            // One instance per data folder, so a test instance can run next to the real one.
            string instanceKey;
            using (SHA256 sha = SHA256.Create())
            {
                instanceKey = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(paths.DataDir.ToUpperInvariant()))).Substring(0, 16);
            }
            _instance = new Mutex(true, @"Local\GameSyncHub." + instanceKey, out bool firstInstance);
            if (!firstInstance)
            {
                MessageBox.Show("游戏共享同步平台已经在运行了。请看任务栏右下角的托盘图标。", "游戏共享同步平台",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }

            HubSettings settings = new HubSettings();
            if (loopback) settings = HubSettings.ForLoopbackTest(AppConfig.Load(paths.ConfigFile).IpOctet, enableLinkMonitor: true);
            _controller = new HubController(paths, settings);
            _controller.Log.Info("程序启动，版本 " + typeof(App).Assembly.GetName().Version + "，程序目录 " + paths.AppDir +
                (settings.LoopbackMode ? "，单机测试模式" : ""));

            if (!_controller.Config.SetupDone)
            {
                SetupWindow setup = new SetupWindow(_controller);
                if (setup.ShowDialog() != true || !setup.Completed)
                {
                    Shutdown();
                    return;
                }
            }
            else
            {
                // The wizard starts the core itself; on later runs it starts here.
                Task.Run(() =>
                {
                    string error = _controller.StartCore();
                    if (error != null) _controller.Log.Error(error);
                });
            }

            MainViewModel viewModel = new MainViewModel(_controller, action => Dispatcher.BeginInvoke(DispatcherPriority.Normal, action));
            MainWindow window = new MainWindow(_controller, viewModel);
            MainWindow = window;
            _tray = new TrayIconController(window, viewModel, _controller);
            window.Tray = _tray;

            Task.Run(() =>
            {
                // StartCore above may still be running; monitoring copes with a not-yet-ready core.
                _controller.StartMonitoring();
            });

            if (startHidden)
            {
                window.ShowInTaskbar = false;
                window.Show();
                window.Hide();
                window.ShowInTaskbar = true;
            }
            else
            {
                window.Show();
            }
        }

        private static string FindOption(string[] args, string name)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) return args[i + 1];
                if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase)) return args[i].Substring(name.Length + 1);
            }
            return null;
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            try { _controller?.Log.Error("界面出现未处理的异常：" + e.Exception); } catch { /* ignore */ }
            MessageBox.Show("程序遇到了一个意外错误，已经记录在日志里：\n" + e.Exception.Message, "游戏共享同步平台",
                MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { _tray?.Dispose(); } catch { /* ignore */ }
            try { _controller?.Dispose(); } catch { /* ignore */ }
            try { _instance?.ReleaseMutex(); } catch { /* ignore */ }
            _instance?.Dispose();
            base.OnExit(e);
        }
    }
}
