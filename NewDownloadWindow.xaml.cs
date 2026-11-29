using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace VideoCatcher;

public partial class NewDownloadWindow : Window
{
    public NewDownloadWindow()
    {
        InitializeComponent();
        var settings = Settings.Current;
        FolderBox.Text = settings.NewDownloadFolder.Length > 0 ? settings.NewDownloadFolder : settings.SaveFolder;
        Loaded += (_, _) => UrlBox.Focus();
    }

    public Uri Url { get; private set; } = null!;

    public string Folder { get; private set; } = "";

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { InitialDirectory = FolderBox.Text };
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }

    void Start_Click(object sender, RoutedEventArgs e)
    {
        if (!Uri.TryCreate(UrlBox.Text.Trim(), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
        {
            Warn("请输入 http:// 或 https:// 开头的网址");
            return;
        }
        var folder = FolderBox.Text.Trim();
        if (!Directory.Exists(folder))
        {
            Warn("下载文件夹不存在");
            return;
        }

        Settings.Current.NewDownloadFolder = folder;
        Settings.Current.Save();
        Url = url;
        Folder = folder;
        DialogResult = true;
    }

    void Warn(string message) => MessageBox.Show(this, message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
}
