using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace VideoCatcher;

public partial class SettingsWindow : Window
{
    readonly ProxyRelay _relay;
    readonly Downloader _downloader;

    internal SettingsWindow(ProxyRelay relay, Downloader downloader)
    {
        InitializeComponent();
        _relay = relay;
        _downloader = downloader;
        var settings = Settings.Current;
        SaveFolderBox.Text = settings.SaveFolder;
        NewDownloadFolderBox.Text =
            settings.NewDownloadFolder.Length > 0 ? settings.NewDownloadFolder : settings.SaveFolder;
        ProxyBox.Text = settings.Proxy;
        MinSizeBox.Text = settings.MinSizeMB.ToString();
        ThreadsBox.Text = settings.DownloadThreads.ToString();
        LanguageBox.SelectedItem = LanguageBox.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == settings.Language);
    }

    void BrowseSaveFolder_Click(object sender, RoutedEventArgs e) => Browse(SaveFolderBox);

    void BrowseNewDownloadFolder_Click(object sender, RoutedEventArgs e) => Browse(NewDownloadFolderBox);

    void Browse(TextBox box)
    {
        var dialog = new OpenFolderDialog { InitialDirectory = box.Text };
        if (dialog.ShowDialog(this) == true) box.Text = dialog.FolderName;
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        var folder = SaveFolderBox.Text.Trim();
        var newDownloadFolder = NewDownloadFolderBox.Text.Trim();
        var proxy = ProxyBox.Text.Trim();
        if (!Directory.Exists(folder))
        {
            Warn("SaveFolderMissing");
            return;
        }
        if (!Directory.Exists(newDownloadFolder))
        {
            Warn("NewDownloadFolderMissing");
            return;
        }
        if (proxy.Length > 0 &&
            !(Uri.TryCreate(proxy, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "socks5" && uri.Port > 0))
        {
            Warn("InvalidProxy");
            return;
        }
        if (!int.TryParse(MinSizeBox.Text, out var minSize) || minSize < 0)
        {
            Warn("InvalidMinSize");
            return;
        }
        // More connections than this mostly gets a client throttled or banned by the server.
        if (!int.TryParse(ThreadsBox.Text, out var threads) || threads is < 1 or > 32)
        {
            Warn("InvalidThreads");
            return;
        }

        var settings = Settings.Current;
        // With the toolbar switch off, editing the address doesn't change what traffic goes through.
        var upstreamChanged = proxy != settings.Proxy && settings.ProxyEnabled;
        // Switching drops every relayed connection, including the ones ffmpeg is downloading through.
        if (upstreamChanged && _downloader.HasActive &&
            MessageBox.Show(this, Strings.Get("ProxySwitchConfirm"), Title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        settings.SaveFolder = folder;
        settings.NewDownloadFolder = newDownloadFolder;
        settings.Proxy = proxy;
        settings.MinSizeMB = minSize;
        settings.DownloadThreads = threads;
        settings.Language = (string)((ComboBoxItem)LanguageBox.SelectedItem).Tag;
        settings.Save();
        if (upstreamChanged) _relay.SetUpstream(settings.UpstreamProxy);
        Strings.Apply(settings.Language);
        DialogResult = true;
    }

    void Warn(string key) =>
        MessageBox.Show(this, Strings.Get(key), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
}
