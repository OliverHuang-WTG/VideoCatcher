using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;

namespace VideoCatcher;

public partial class MainWindow : Window
{
    const string HomePage = "about:blank";
    const double TabWidth = 240;
    const double SidebarMinWidth = 260;
    const double SidebarMaxWidth = 600;

    readonly ProxyRelay _relay = new(Settings.Current.UpstreamProxy);
    readonly Downloader _downloader;
    readonly Task<CoreWebView2Environment> _env;
    readonly ObservableCollection<BrowserTab> _tabs = [];
    WindowState _stateBeforeFullScreen;
    bool _fullScreen;

    public MainWindow()
    {
        // Before anything builds text from the strings.
        Strings.Apply(Settings.Current.Language);
        InitializeComponent();
        TabStrip.ItemsSource = _tabs;
        Fetcher = new MediaFetcher(_relay);
        _downloader = new Downloader(_relay, Fetcher);
        _downloader.ActiveChanged += UpdateDownloads;
        DownloadList.ItemsSource = _downloader.Tasks;
        UpdateDownloads();
        UpdateProxyButton();
        ApplySidebar();
        FavoritesList.ItemsSource = Favorites.Items;
        RestorePlacement();

        // All tabs share one environment, so one profile (logins persist) and one proxy argument.
        var userData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VideoCatcher", "WebView2");
        _env = CoreWebView2Environment.CreateAsync(null, userData,
            new CoreWebView2EnvironmentOptions($"--proxy-server=http://127.0.0.1:{_relay.Port}")
            {
                // Edge's thin overlay scrollbars instead of Chromium's classic ones.
                ScrollBarStyle = CoreWebView2ScrollbarStyle.FluentOverlay,
            });

        Loaded += (_, _) => RestoreTabs();
    }

    // Shared by tabs (reading captured playlists) and the downloader.
    internal MediaFetcher Fetcher { get; }

    BrowserTab? Current => TabStrip.SelectedItem as BrowserTab;

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    // Windows 11 doesn't round custom-chrome windows by default. Windows 10 rejects the attribute and stays square;
    // maximized and fullscreen windows are never rounded.
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        const int DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2;
        var preference = DWMWCP_ROUND;
        DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, DWMWA_WINDOW_CORNER_PREFERENCE,
            ref preference, sizeof(int));
    }

    // url == null leaves the page blank so it can be handed to NewWindowRequested.
    internal async Task<CoreWebView2> NewTab(string? url)
    {
        var tab = AddTab(url, Strings.Get("NewTab"));
        TabStrip.SelectedItem = tab; // selecting starts loading
        var core = await tab.LoadAsync(_env);
        // Like Edge, a new blank tab is ready for typing.
        if (url == HomePage) Address.Focus();
        return core;
    }

    BrowserTab AddTab(string? url, string title)
    {
        var tab = new BrowserTab(this, url, title);
        Views.Children.Add(tab.View);
        _tabs.Add(tab);
        LayoutTabs();
        return tab;
    }

    // Restored tabs only load when selected, so just the active one starts at launch.
    void RestoreTabs()
    {
        var saved = Settings.Current.Tabs;
        if (saved.Count == 0)
        {
            _ = NewTab(HomePage);
            return;
        }
        // A saved blank tab's title is in whatever language was active when it was saved.
        foreach (var tab in saved) AddTab(tab.Url, tab.Url == HomePage ? Strings.Get("NewTab") : tab.Title);
        TabStrip.SelectedIndex = Math.Clamp(Settings.Current.SelectedTab, 0, saved.Count - 1);
    }

    // Back where it was, unless that spot is on a monitor that's no longer connected.
    void RestorePlacement()
    {
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        // The title bar has to be reachable to move the window.
        if (Settings.Current.Window is not { } placement
            || !screen.IntersectsWith(new Rect(placement.Left, placement.Top, placement.Width, 40)))
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return;
        }
        WindowStartupLocation = WindowStartupLocation.Manual;
        (Left, Top, Width, Height) = (placement.Left, placement.Top, placement.Width, placement.Height);
        if (placement.Maximized) WindowState = WindowState.Maximized;
    }

    void SaveSession()
    {
        var settings = Settings.Current;
        settings.Tabs = [.. _tabs.Select(t => new SavedTab(t.Url, t.Title))];
        settings.SelectedTab = TabStrip.SelectedIndex;
        // RestoreBounds holds the normal bounds while maximized or fullscreen.
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        var maximized = (_fullScreen ? _stateBeforeFullScreen : WindowState) == WindowState.Maximized;
        settings.Window = new WindowPlacement(bounds.Left, bounds.Top, bounds.Width, bounds.Height, maximized);
        settings.Save();
    }

    internal void CloseTab(BrowserTab tab)
    {
        var index = _tabs.IndexOf(tab);
        _tabs.Remove(tab);
        Views.Children.Remove(tab.View);
        tab.View.Dispose();
        if (_tabs.Count == 0)
        {
            _ = NewTab(HomePage);
            return;
        }
        // ListBox leaves nothing selected when the selected item is removed.
        TabStrip.SelectedItem ??= _tabs[Math.Min(index, _tabs.Count - 1)];
        LayoutTabs();
    }

    internal void OnTabChanged(BrowserTab tab)
    {
        if (tab == Current) ShowTab(tab);
    }

    internal void SetFullScreen(bool on)
    {
        _fullScreen = on;
        TitleBar.Visibility = Toolbar.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        ApplySidebar();
        if (Current is { } tab) ShowTab(tab);
        if (on)
        {
            _stateBeforeFullScreen = WindowState;
            // Re-maximizing after removing the border is what makes the window cover the taskbar.
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = _stateBeforeFullScreen;
        }
    }

    // Fixed-width tabs that shrink evenly once they no longer fit, leaving room for the new-tab button.
    void LayoutTabs()
    {
        var available = TitleBar.ColumnDefinitions[0].ActualWidth - 56;
        TabStrip.Width = Math.Max(0, Math.Min(_tabs.Count * TabWidth, available));
    }

    // Expanded: resizable panel. Collapsed: icon rail sized to its content. Fullscreen: hidden.
    void ApplySidebar()
    {
        var expanded = Settings.Current.SidebarExpanded;
        var panel = expanded && !_fullScreen;
        Sidebar.Visibility = _fullScreen ? Visibility.Collapsed : Visibility.Visible;
        SidebarPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        SidebarRail.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        SidebarSplitter.Visibility = panel ? Visibility.Visible : Visibility.Collapsed;
        SidebarColumn.MinWidth = panel ? SidebarMinWidth : 0;
        SidebarColumn.MaxWidth = panel ? SidebarMaxWidth : double.PositiveInfinity;
        SidebarColumn.Width = panel ? new GridLength(Settings.Current.SidebarWidth) : GridLength.Auto;
    }

    void SetSidebarExpanded(bool expanded)
    {
        Settings.Current.SidebarExpanded = expanded;
        Settings.Current.Save();
        ApplySidebar();
    }

    void ShowTab(BrowserTab tab)
    {
        _ = tab.LoadAsync(_env);
        foreach (UIElement view in Views.Children)
            view.Visibility = view == tab.View ? Visibility.Visible : Visibility.Collapsed;
        VideoList.ItemsSource = tab.Media;
        var count = tab.Media.Count;
        VideoHeader.Text = count > 0 ? Strings.Format("PageVideosCount", count) : Strings.Get("PageVideos");
        VideoEmpty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RailBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RailBadgeText.Text = count > 99 ? "99+" : count.ToString();

        var core = tab.View.CoreWebView2;
        var blank = tab.Url == HomePage;
        var source = blank ? "" : tab.Url;
        if (!Address.IsKeyboardFocusWithin) Address.Text = source;
        FavoritesBar.Visibility = blank && !_fullScreen ? Visibility.Visible : Visibility.Collapsed;
        FavoritesHint.Visibility = Favorites.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        StarButton.Visibility = blank ? Visibility.Collapsed : Visibility.Visible;
        var starred = Favorites.Find(tab.Url) is not null;
        StarButton.IsChecked = starred;
        StarButton.Content = starred ? "" : "";
        StarButton.ToolTip = Strings.Get(starred ? "StarRemoveTip" : "StarAddTip");
        AddressIcon.Text = source.StartsWith("https://") ? "" : "";
        BackButton.IsEnabled = core?.CanGoBack == true;
        ForwardButton.IsEnabled = core?.CanGoForward == true;
        Title = blank ? "VideoCatcher" : $"{tab.Title} - VideoCatcher";
    }

    void UpdateDownloads() =>
        DownloadEmpty.Visibility = _downloader.Tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    void UpdateProxyButton()
    {
        var settings = Settings.Current;
        var on = settings.UpstreamProxy is not null;
        ProxyButton.IsChecked = on;
        if (settings.Proxy.Length == 0)
        {
            ProxyLabel.Text = Strings.Get("ProxySetUp");
            ProxyButton.ToolTip = Strings.Get("ProxySetUpTip");
            return;
        }
        ProxyLabel.Text = Strings.Get(on ? "ProxyOn" : "ProxyOff");
        // Host and port only: the address may carry credentials.
        var proxy = new Uri(settings.Proxy);
        ProxyButton.ToolTip =
            Strings.Format(on ? "ProxyOnTip" : "ProxyOffTip", $"{proxy.Scheme}://{proxy.Host}:{proxy.Port}");
    }

    // Text set from code doesn't follow a language switch on its own, so it's refreshed here.
    void OpenSettings()
    {
        new SettingsWindow(_relay, _downloader) { Owner = this }.ShowDialog();
        UpdateProxyButton();
        if (Current is { } tab) ShowTab(tab);
    }

    void OpenDownload(DownloadTask task)
    {
        if (ExistingFile(task) is { } path) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    // Null when the download isn't finished, or the file was deleted since (the status then says so).
    static string? ExistingFile(DownloadTask task)
    {
        if (task.Record is not { } record) return null;
        if (File.Exists(record.FilePath)) return record.FilePath;
        task.Status = Strings.Get("FileRemoved");
        return null;
    }

    static DownloadTask TaskOf(object sender) => (DownloadTask)((FrameworkElement)sender).DataContext;

    void Window_StateChanged(object? sender, EventArgs e)
    {
        // A maximized WindowChrome window extends past the screen by its resize border; pad the content back in.
        Root.Margin = WindowState == WindowState.Maximized && !_fullScreen
            ? SystemParameters.WindowResizeBorderThickness
            : default;
        MaximizeButton.Content = WindowState == WindowState.Maximized ? "" : "";
    }

    void TitleBar_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutTabs();

    void TabStrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Current is { } tab) ShowTab(tab);
    }

    void Tab_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle) CloseTab((BrowserTab)((FrameworkElement)sender).DataContext);
    }

    void CloseTab_Click(object sender, RoutedEventArgs e) =>
        CloseTab((BrowserTab)((FrameworkElement)sender).DataContext);

    void NewTab_Click(object sender, RoutedEventArgs e) => _ = NewTab(HomePage);

    void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    void Close_Click(object sender, RoutedEventArgs e) => Close();

    // Edge selects the whole URL on the first click so typing replaces it.
    void Address_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Address.IsKeyboardFocusWithin) return;
        Address.Focus();
        Address.SelectAll();
        e.Handled = true;
    }

    void Address_KeyDown(object sender, KeyEventArgs e)
    {
        if (Current is not { } tab) return;
        if (e.Key == Key.Enter)
        {
            tab.Navigate(Address.Text);
            tab.View.Focus();
        }
        else if (e.Key == Key.Escape)
        {
            Address.Text = tab.View.CoreWebView2?.Source is { } url and not HomePage ? url : "";
            tab.View.Focus();
        }
    }

    void Back_Click(object sender, RoutedEventArgs e) => Current?.View.GoBack();

    void Forward_Click(object sender, RoutedEventArgs e) => Current?.View.GoForward();

    void Reload_Click(object sender, RoutedEventArgs e) => Current?.View.Reload();

    void Proxy_Click(object sender, RoutedEventArgs e)
    {
        var settings = Settings.Current;
        if (settings.Proxy.Length == 0)
        {
            UpdateProxyButton();
            OpenSettings();
            return;
        }
        // Switching drops every relayed connection, including the ones ffmpeg is downloading through.
        if (_downloader.HasActive &&
            MessageBox.Show(this, Strings.Get("ProxySwitchConfirm"), "VideoCatcher",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            UpdateProxyButton();
            return;
        }
        settings.ProxyEnabled = !settings.ProxyEnabled;
        settings.Save();
        _relay.SetUpstream(settings.UpstreamProxy);
        UpdateProxyButton();
    }

    void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    void Star_Click(object sender, RoutedEventArgs e) => ToggleFavorite();

    void ToggleFavorite()
    {
        if (Current is not { } tab || tab.Url == HomePage) return;
        if (Favorites.Find(tab.Url) is { } existing)
            Favorites.Items.Remove(existing);
        else
            Favorites.Items.Add(new Favorite
            {
                Title = tab.Title,
                Url = tab.Url,
                Icon = tab.FaviconPng is { } png ? Convert.ToBase64String(png) : null,
            });
        Favorites.Save();
        ShowTab(tab);
    }

    static Favorite FavoriteOf(object sender) => (Favorite)((FrameworkElement)sender).DataContext;

    void Favorite_Click(object sender, RoutedEventArgs e) => Current?.Navigate(FavoriteOf(sender).Url);

    void Favorite_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        _ = NewTab(FavoriteOf(sender).Url);
        e.Handled = true;
    }

    void FavoriteNewTab_Click(object sender, RoutedEventArgs e) => _ = NewTab(FavoriteOf(sender).Url);

    void FavoriteDelete_Click(object sender, RoutedEventArgs e)
    {
        Favorites.Items.Remove(FavoriteOf(sender));
        Favorites.Save();
        if (Current is { } tab) ShowTab(tab);
    }

    void ToggleSidebar_Click(object sender, RoutedEventArgs e) => SetSidebarExpanded(!Settings.Current.SidebarExpanded);

    void SidebarSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        Settings.Current.SidebarWidth = SidebarColumn.ActualWidth;
        Settings.Current.Save();
    }

    // The new download appears at the top of the downloads section, so make sure the sidebar shows it.
    void Download_Click(object sender, RoutedEventArgs e)
    {
        _downloader.Start((MediaItem)((FrameworkElement)sender).DataContext, Settings.Current.SaveFolder);
        if (!Settings.Current.SidebarExpanded) SetSidebarExpanded(true);
    }

    async void NewDownload_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new NewDownloadWindow { Owner = this };
        if (dialog.ShowDialog() != true) return;
        MediaItem? item;
        try
        {
            item = await ItemFromUrlAsync(dialog.Url);
        }
        // The URL is checked with a network request; an unreachable address is reported, not thrown.
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            MessageBox.Show(this, Strings.Format("UrlUnreachable", ex.Message), Strings.Get("NewDownload"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (item is null)
        {
            MessageBox.Show(this, Strings.Get("UrlNotMedia"), Strings.Get("NewDownload"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _downloader.Start(item, dialog.Folder);
        if (!Settings.Current.SidebarExpanded) SetSidebarExpanded(true);
    }

    // A download added by URL gets what a captured one has: its kind (from the extension, else the server's
    // Content-Type), a file name, and the built-in browser's cookies and user agent for that site. Null when the
    // URL isn't media.
    async Task<MediaItem?> ItemFromUrlAsync(Uri url)
    {
        var core = await Current!.LoadAsync(_env);
        var cookies = await core.CookieManager.GetCookiesAsync(url.AbsoluteUri);
        var item = new MediaItem
        {
            Url = url,
            Kind = MediaKind.Video,
            Name = "",
            Referer = "",
            UserAgent = core.Settings.UserAgent,
            Cookie = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}")),
        };
        var probe = await Fetcher.ProbeAsync(item, url, CancellationToken.None);
        if (MediaSniffer.Classify(url, probe.ContentType, probe.Length, 0, false) is not { } kind) return null;
        return item with
        {
            Kind = kind,
            Size = kind is MediaKind.Hls or MediaKind.Dash ? null : probe.Length,
            Name = FileNamer.SourceName(url, probe.ContentDisposition),
        };
    }

    void Pause_Click(object sender, RoutedEventArgs e) => _downloader.Pause(TaskOf(sender));

    void Resume_Click(object sender, RoutedEventArgs e) => _downloader.Resume(TaskOf(sender));

    void Cancel_Click(object sender, RoutedEventArgs e) => _downloader.Cancel(TaskOf(sender));

    void DownloadList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is DownloadTask task) OpenDownload(task);
    }

    void OpenDownload_Click(object sender, RoutedEventArgs e) => OpenDownload(TaskOf(sender));

    void ShowInFolder_Click(object sender, RoutedEventArgs e)
    {
        if (ExistingFile(TaskOf(sender)) is { } path) Process.Start("explorer.exe", $"/select,\"{path}\"");
    }

    void RemoveDownload_Click(object sender, RoutedEventArgs e)
    {
        _downloader.Remove(TaskOf(sender));
        UpdateDownloads();
    }

    void ClearDownloads_Click(object sender, RoutedEventArgs e)
    {
        _downloader.ClearFinished();
        UpdateDownloads();
    }

    void OpenFolder_Click(object sender, RoutedEventArgs e) =>
        Process.Start("explorer.exe", $"\"{Settings.Current.SaveFolder}\"");

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        switch (e.Key)
        {
            case Key.T when ctrl:
                _ = NewTab(HomePage);
                break;
            case Key.W when ctrl:
                if (Current is { } tab) CloseTab(tab);
                break;
            case Key.L when ctrl:
                Address.Focus();
                Address.SelectAll();
                break;
            case Key.D when ctrl:
                ToggleFavorite();
                break;
            case Key.F5:
                Current?.View.Reload();
                break;
            default:
                base.OnPreviewKeyDown(e);
                return;
        }
        e.Handled = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_downloader.HasActive &&
            MessageBox.Show(this, Strings.Get("ExitConfirm"),
                "VideoCatcher", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        // ffmpeg is a separate process and would outlive the window otherwise.
        _downloader.PauseAll();
        SaveSession();
        base.OnClosing(e);
    }
}
