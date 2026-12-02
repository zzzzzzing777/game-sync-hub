using System.Windows;

namespace GameSyncHub
{
    public partial class IgnoreEditorWindow : Window
    {
        private readonly string _template;

        public IgnoreEditorWindow(string currentText, string templateText)
        {
            InitializeComponent();
            _template = templateText ?? "";
            EditorBox.Text = currentText ?? _template;
            EditorBox.CaretIndex = 0;
        }

        public string Text => EditorBox.Text;

        private void Reset_Click(object sender, RoutedEventArgs e) => EditorBox.Text = _template;

        private void Save_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    }
}
