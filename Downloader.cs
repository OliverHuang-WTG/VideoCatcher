using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VideoCatcher;

sealed class Downloader(ProxyRelay relay, MediaFetcher fetcher)
{
    const int MaxConcurrent = 3;

    // PotPlayer plays these containers as-is; everything else (m3u8, mpd, m4s, ...) is remuxed to mp4.
    static readonly string[] KeepExts = [".mp4", ".mkv", ".webm", ".flv", ".ts", ".mov", ".avi", ".wmv", ".m4v"];

    static readonly string Ffmpeg = File.Exists(Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"))
        ? Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe")
        : "ffmpeg";

    static readonly Regex DurationRegex = new(@"Duration: (\d+:\d+:\d+\.\d+)");

    static readonly string DataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VideoCatcher");

    // Finished downloads, newest first, so they're still listed after a restart.
    static readonly string HistoryPath = Path.Combine(DataFolder, "downloads.json");

    // Unfinished downloads, so they can continue after a restart.
    static readonly string PendingPath = Path.Combine(DataFolder, "pending.json");

    readonly SemaphoreSlim _slots = new(MaxConcurrent);

    // Target paths of running downloads; the files don't exist on disk until they finish.
    readonly HashSet<string> _reserved = new(StringComparer.OrdinalIgnoreCase);

    // Unfinished downloads come back paused, above the finished ones.
    public ObservableCollection<DownloadTask> Tasks { get; } =
    [
        .. Read<PendingDownload>(PendingPath).Select(pending => new DownloadTask(pending, DownloadState.Paused)),
        .. Read<DownloadRecord>(HistoryPath).Select(record => new DownloadTask(record)),
    ];

    public bool HasActive => Tasks.Any(t => t.IsActive);

    public event Action? ActiveChanged;

    // The work folder sits in the target folder so the final move stays on one drive.
    public void Start(MediaItem item, string folder)
    {
        var task = new DownloadTask(
            new PendingDownload(item, folder, Path.Combine(folder, $".videocatcher-{Guid.NewGuid():N}")),
            DownloadState.Queued);
        Tasks.Insert(0, task);
        _ = RunAsync(task);
    }

    // Stops the download but keeps what it fetched, so Resume continues from there.
    public void Pause(DownloadTask task)
    {
        if (task.IsActive) task.Cts.Cancel();
    }

    // Stops the download and deletes what it fetched.
    public void Cancel(DownloadTask task)
    {
        task.CancelRequested = true;
        task.Cts.Cancel();
    }

    public void Resume(DownloadTask task)
    {
        if (!task.CanResume) return;
        task.CancelRequested = false;
        _ = RunAsync(task);
    }

    // On closing: the downloads come back paused next time.
    public void PauseAll()
    {
        foreach (var task in Tasks.Where(t => t.IsActive)) task.Cts.Cancel();
    }

    // Removes the list entry, and an unfinished download's fetched parts; a finished file stays on disk.
    public void Remove(DownloadTask task)
    {
        if (task.IsActive) return;
        Tasks.Remove(task);
        DeleteWorkFolder(task);
        Save();
    }

    // Removes finished, failed and cancelled entries; running and paused downloads stay, and files stay on disk.
    public void ClearFinished()
    {
        foreach (var task in Tasks.Where(t => t.State is DownloadState.Completed or DownloadState.Failed
                     or DownloadState.Cancelled).ToList())
        {
            Tasks.Remove(task);
            DeleteWorkFolder(task);
        }
        Save();
    }

    static List<T> Read<T>(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path))! : [];

    void Save()
    {
        Directory.CreateDirectory(DataFolder);
        File.WriteAllText(HistoryPath, JsonSerializer.Serialize(Tasks.Select(t => t.Record).OfType<DownloadRecord>()));
        // Running downloads are included: if the app exits mid-download they come back paused.
        File.WriteAllText(PendingPath, JsonSerializer.Serialize(Tasks
            .Where(t => t.State is not (DownloadState.Completed or DownloadState.Cancelled))
            .Select(t => t.Pending)
            .OfType<PendingDownload>()));
    }

    async Task RunAsync(DownloadTask task)
    {
        var pending = task.Pending!;
        task.Cts = new CancellationTokenSource();
        task.Status = Strings.Get("Queued");
        SetState(task, DownloadState.Queued);
        Save();
        try
        {
            await _slots.WaitAsync(task.Cts.Token);
            try
            {
                SetState(task, DownloadState.Running);
                var item = pending.Item;
                var ext = OutputExt(item);
                task.Status = Strings.Get("Downloading");
                var inputs = await FetchAsync(task);
                if (inputs is [var local] && (item.Kind == MediaKind.File
                    || item.Kind is MediaKind.Video or MediaKind.Audio
                    && string.Equals(Path.GetExtension(local), ext, StringComparison.OrdinalIgnoreCase)))
                {
                    // Not media, or already a container PotPlayer plays: nothing to remux.
                    var target = Reserve(task, ext);
                    try
                    {
                        File.Move(local, target);
                        Complete(task, target);
                    }
                    finally
                    {
                        _reserved.Remove(target);
                    }
                    return;
                }
                // -c copy fails when the container can't hold the codec (e.g. mp4 + some subtitle/audio formats);
                // mkv accepts nearly everything and PotPlayer plays it.
                if (!await RemuxAsync(task, inputs, ext) && ext != ".mkv" && !task.Cts.IsCancellationRequested)
                    await RemuxAsync(task, inputs, ".mkv");
                // A remux killed by pause or cancel reports failure; the cancellation handler below sorts it out.
                task.Cts.Token.ThrowIfCancellationRequested();
                if (task.State != DownloadState.Completed) SetState(task, DownloadState.Failed);
            }
            finally
            {
                _slots.Release();
            }
        }
        catch (OperationCanceledException)
        {
            task.Status = Strings.Get(task.CancelRequested ? "Cancelled" : "Paused");
            SetState(task, task.CancelRequested ? DownloadState.Cancelled : DownloadState.Paused);
        }
        catch (Exception e)
        {
            task.Status = Strings.Format("Failed", e.Message);
            SetState(task, DownloadState.Failed);
        }
        finally
        {
            // Paused and failed downloads keep their parts so they can continue; finished and cancelled ones don't.
            if (task.State is DownloadState.Completed or DownloadState.Cancelled) DeleteWorkFolder(task);
            Save();
        }
    }

    // Local copies fetched over parallel connections, or null when ffmpeg has to read the URL itself:
    // live HLS, DASH, encryption other than AES-128, and servers without byte ranges. Only the local copies can
    // resume; ffmpeg starts over.
    // The fetches run on the thread pool; Progress<T> still reports back on the UI thread.
    async Task<string[]?> FetchAsync(DownloadTask task)
    {
        var item = task.Pending!.Item;
        var workDir = task.Pending.WorkDir;
        var ct = task.Cts.Token;
        var watch = Stopwatch.StartNew();
        long saved = 0; // already on disk from an earlier run: counts toward progress, not speed
        long fetched = 0;

        if (item.Kind is MediaKind.Video or MediaKind.Audio or MediaKind.File)
        {
            var probe = await fetcher.ProbeAsync(item, item.Url, ct);
            // A media file the server can't serve in ranges is left to ffmpeg; any other file comes down in one
            // stream, which can't resume.
            if (probe is not { Ranges: true, Length: not null } && item.Kind != MediaKind.File) return null;
            var ext = item.Kind == MediaKind.File ? item.Extension : Path.GetExtension(item.Url.AbsolutePath);
            var path = Path.Combine(CreateWorkFolder(workDir), "source" + ext);
            var progress = new Progress<(long Bytes, int Segments, bool Existing)>(p =>
            {
                if (p.Existing) saved += p.Bytes;
                else fetched += p.Bytes;
                var received = MediaItem.FormatSize(saved + fetched);
                if (probe.Length is { } length)
                {
                    task.Progress = (saved + fetched) * 100.0 / length;
                    received += " / " + MediaItem.FormatSize(length);
                }
                task.Status = Strings.Format("DownloadingBytes", received, Speed(fetched, watch));
            });
            if (probe is { Ranges: true, Length: { } ranged })
                await Task.Run(() => fetcher.DownloadRangesAsync(item, ranged, path, progress, ct), ct);
            else
                await Task.Run(() => fetcher.DownloadWholeAsync(item, path, progress, ct), ct);
            return [path];
        }

        if (item.Kind != MediaKind.Hls) return null;
        var source = await fetcher.LoadHlsAsync(item, null, ct);
        (string Name, HlsPlaylist Playlist)[] playlists = source.Audio is { } audio
            ? [("video", source.Video), ("audio", audio)]
            : [("video", source.Video)];
        if (playlists.Any(p => p.Playlist.IsLive || p.Playlist.HasUnsupportedEncryption)) return null;

        var total = playlists.Sum(p => p.Playlist.Segments.Count);
        var done = 0;
        var segmentProgress = new Progress<(long Bytes, int Segments, bool Existing)>(p =>
        {
            fetched += p.Bytes;
            done += p.Segments;
            task.Progress = done * 100.0 / total;
            task.Status = Strings.Format("DownloadingSegments", done, total, Speed(fetched, watch));
        });
        var files = new List<string>();
        foreach (var (name, playlist) in playlists)
        {
            var path = Path.Combine(CreateWorkFolder(workDir), name + SegmentExt(playlist));
            await Task.Run(() => fetcher.DownloadPlaylistAsync(item, playlist, path, segmentProgress, ct), ct);
            files.Add(path);
        }
        return [.. files];
    }

    // inputs == null: ffmpeg downloads the captured URL itself; otherwise it only remuxes local files.
    async Task<bool> RemuxAsync(DownloadTask task, string[]? inputs, string ext)
    {
        var target = Reserve(task, ext);
        var part = Path.ChangeExtension(target, ".part" + ext);
        var label = Strings.Get(inputs is null ? "Downloading" : "Merging");
        task.Progress = 0;
        task.Status = label;
        try
        {
            var psi = new ProcessStartInfo(Ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var arg in Arguments(task.Pending!.Item, inputs, part)) psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi)!;
            using var cancel = task.Cts.Token.Register(() =>
            {
                if (!process.HasExited) process.Kill();
            });

            var duration = TimeSpan.Zero;
            var lastError = "";
            async Task ReadErrorsAsync()
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                {
                    if (DurationRegex.Match(line) is { Success: true } match)
                        duration = TimeSpan.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                    else if (line.Length > 0)
                        lastError = line.Trim();
                }
            }

            var errors = ReadErrorsAsync();
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.StartsWith("out_time_us=") && long.TryParse(line[12..], out var us) && duration > TimeSpan.Zero)
                    task.Progress = Math.Min(100, us / 10.0 / duration.TotalMilliseconds);
                else if (line.StartsWith("total_size=") && long.TryParse(line[11..], out var size))
                    task.Status = $"{label} {MediaItem.FormatSize(size)}";
            }
            await errors;
            await process.WaitForExitAsync();

            if (process.ExitCode == 0)
            {
                File.Move(part, target);
                Complete(task, target);
                return true;
            }

            File.Delete(part);
            task.Status = Strings.Format("Failed", lastError);
            return false;
        }
        finally
        {
            _reserved.Remove(target);
        }
    }

    string Reserve(DownloadTask task, string ext)
    {
        var target = FileNamer.Build(task.Pending!.Item.Name, task.Pending.Folder, ext,
            path => _reserved.Contains(path) || File.Exists(path));
        _reserved.Add(target);
        task.FileName = Path.GetFileName(target);
        return target;
    }

    void Complete(DownloadTask task, string target)
    {
        task.Complete(new DownloadRecord(target, new FileInfo(target).Length, DateTime.Now));
        SetState(task, DownloadState.Completed);
    }

    void SetState(DownloadTask task, DownloadState state)
    {
        task.State = state;
        ActiveChanged?.Invoke();
    }

    static string CreateWorkFolder(string workDir)
    {
        Directory.CreateDirectory(workDir).Attributes |= FileAttributes.Hidden;
        return workDir;
    }

    static void DeleteWorkFolder(DownloadTask task)
    {
        if (task.Pending is { } pending && Directory.Exists(pending.WorkDir))
            Directory.Delete(pending.WorkDir, recursive: true);
    }

    static string OutputExt(MediaItem item)
    {
        if (item.Kind == MediaKind.File) return item.Extension;
        if (item.Kind == MediaKind.Audio) return ".m4a";
        var ext = Path.GetExtension(item.Url.AbsolutePath).ToLowerInvariant();
        return item.Kind == MediaKind.Video && KeepExts.Contains(ext) ? ext : ".mp4";
    }

    // The extension only steers ffmpeg's probing: fMP4 segments join into an MP4, packed-audio renditions keep
    // their audio format, everything else is MPEG-TS.
    static string SegmentExt(HlsPlaylist playlist)
    {
        if (playlist.HasMap) return ".mp4";
        var ext = Path.GetExtension(playlist.Segments.FirstOrDefault()?.Url.AbsolutePath ?? "").ToLowerInvariant();
        return ext is ".aac" or ".mp3" or ".ac3" or ".ec3" ? ext : ".ts";
    }

    static string Speed(long bytes, Stopwatch watch) =>
        MediaItem.FormatSize((long)(bytes / Math.Max(watch.Elapsed.TotalSeconds, 0.001))) + "/s";

    IEnumerable<string> Arguments(MediaItem item, string[]? inputs, string output)
    {
        // Downloads added by URL have no page to refer from.
        var headers = (item.Referer.Length > 0 ? $"Referer: {item.Referer}\r\n" : "")
            + (item.Cookie.Length > 0 ? $"Cookie: {item.Cookie}\r\n" : "");
        // With separate video and audio files, ffmpeg's default stream selection takes the video from one and the
        // audio from the other.
        string[] input = inputs is null
            ?
            [
                // ffmpeg's hls/dash demuxers forward http_proxy, headers and user_agent to every segment request.
                "-http_proxy", $"http://127.0.0.1:{relay.Port}",
                "-user_agent", item.UserAgent,
                .. headers.Length > 0 ? new[] { "-headers", headers } : [],
                "-i", item.Url.AbsoluteUri,
            ]
            : [.. inputs.SelectMany(path => new[] { "-i", path })];
        return ["-hide_banner", "-nostdin", "-y", .. input, "-c", "copy", "-progress", "pipe:1", "-nostats", output];
    }
}

enum DownloadState { Queued, Running, Paused, Failed, Cancelled, Completed }

sealed record DownloadRecord(string FilePath, long Size, DateTime CompletedAt);

// What an unfinished download needs to run again, possibly after a restart: the captured request, the folder the
// file goes to, and the work folder holding what was fetched so far.
sealed record PendingDownload(MediaItem Item, string Folder, string WorkDir);

sealed class DownloadTask : INotifyPropertyChanged
{
    string _fileName;
    string _status;
    double _progress;
    DownloadState _state;
    DownloadRecord? _record;

    public DownloadTask(PendingDownload pending, DownloadState state)
    {
        Pending = pending;
        _fileName = pending.Item.Name;
        _state = state;
        _status = Strings.Get(state == DownloadState.Paused ? "Paused" : "Queued");
    }

    public DownloadTask(DownloadRecord record)
    {
        _record = record;
        _state = DownloadState.Completed;
        _fileName = Path.GetFileName(record.FilePath);
        _status = File.Exists(record.FilePath) ? CompletedStatus(record) : Strings.Get("FileRemoved");
    }

    // Null for finished downloads restored from history; those never run again.
    public PendingDownload? Pending { get; }

    // Replaced on every run: pausing cancels it, and a cancelled source can't be reused.
    public CancellationTokenSource Cts { get; set; } = new();

    // Set by Cancel, so the run it stops ends cancelled (parts deleted) rather than paused.
    public bool CancelRequested { get; set; }

    public DownloadState State
    {
        get => _state;
        set
        {
            Set(ref _state, value);
            Raise(nameof(IsActive));
            Raise(nameof(IsIdle));
            Raise(nameof(CanResume));
        }
    }

    // Drives the pause and cancel buttons and the progress bar.
    public bool IsActive => _state is DownloadState.Queued or DownloadState.Running;

    // Enables "remove from list", which makes no sense mid-download.
    public bool IsIdle => !IsActive;

    // Paused and failed downloads continue where they stopped; a cancelled one starts over.
    public bool CanResume =>
        Pending is not null && _state is DownloadState.Paused or DownloadState.Failed or DownloadState.Cancelled;

    // Set once the file is on disk; opening and showing in folder need it.
    public DownloadRecord? Record
    {
        get => _record;
        private set
        {
            Set(ref _record, value);
            Raise(nameof(IsCompleted));
        }
    }

    public bool IsCompleted => _record is not null;

    public string FileName { get => _fileName; set => Set(ref _fileName, value); }

    public string Status { get => _status; set => Set(ref _status, value); }

    public double Progress { get => _progress; set => Set(ref _progress, value); }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Complete(DownloadRecord record)
    {
        Record = record;
        Progress = 100;
        Status = CompletedStatus(record);
    }

    static string CompletedStatus(DownloadRecord record) =>
        Strings.Format("Completed", MediaItem.FormatSize(record.Size), record.CompletedAt.ToString("MM-dd HH:mm"));

    void Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        field = value;
        Raise(name);
    }

    void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
