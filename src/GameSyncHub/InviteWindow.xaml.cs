using System;
using System.IO;
using System.Text;
using System.Windows;
using Microsoft.Win32;

namespace GameSyncHub
{
    public partial class InviteWindow : Window
    {
        private readonly string _invite;

        public InviteWindow(string invite)
        {
            InitializeComponent();
            _invite = invite ?? "";
            InviteBox.Text = _invite;
        }

        private void Copy_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(_invite);
                StatusText.Text = "已复制到剪贴板。";
            }
            catch (Exception ex)
            {
                StatusText.Text = "复制失败：" + ex.Message;
                StatusText.Foreground = FindResource("ErrorBrush") as System.Windows.Media.Brush ?? StatusText.Foreground;
            }
        }

        private void Save_Click(object sender, RoutedEventArgs e)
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
                File.WriteAllText(dialog.FileName, _invite, new UTF8Encoding(false));
                StatusText.Text = "已保存到 " + dialog.FileName;
            }
            catch (Exception ex)
            {
                StatusText.Text = "保存失败：" + ex.Message;
            }
        }
    }
}
