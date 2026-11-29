using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VideoCatcher;

sealed record SavedTab(string Url, string Title);

// Normal (restored) bounds, plus whether the window was maximized on top of them.
sealed record WindowPlacement(double Left, double Top, double Width, double Height, bool Maximized);

sealed class Settings
{
    static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VideoCatcher", "settings.json");

    public static Settings Current { get; } = File.Exists(FilePath)
        ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath))!
        : new Settings();

    public string SaveFolder { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);

    // Where the new-download dialog starts; empty means SaveFolder until it's set in Settings.
    public string NewDownloadFolder { get; set; } = "";

    // "zh-CN", "en", or empty to follow the Windows display language.
    public string Language { get; set; } = "";

    // Empty = direct; otherwise http://[user:pass@]host:port or socks5://[user:pass@]host:port.
    public string Proxy { get; set; } = "";

    // Toolbar switch; keeps Proxy so turning it back on needs no retyping.
    public bool ProxyEnabled { get; set; } = true;

    public int MinSizeMB { get; set; } = 1;

    // Connections per download: HLS segments fetched at once, or parts a ranged file is split into.
    public int DownloadThreads { get; set; } = 8;

    public bool SidebarExpanded { get; set; } = true;

    public double SidebarWidth { get; set; } = 320;

    // Session saved on close and restored on the next start.
    public List<SavedTab> Tabs { get; set; } = [];

    public int SelectedTab { get; set; }

    public WindowPlacement? Window { get; set; }

    [JsonIgnore]
    public Uri? UpstreamProxy => ProxyEnabled && Proxy.Length > 0 ? new Uri(Proxy) : null;

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
