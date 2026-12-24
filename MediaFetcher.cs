using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace VideoCatcher;

// What a one-byte range request says about a URL.
sealed record ProbeResult(bool Ranges, long? Length, string? ContentType, string? ContentDisposition);

// The HTTP side of downloading, over several connections at once and through the proxy relay so the toolbar switch
// applies. ffmpeg's own HTTP input fetches one segment at a time, which is what made downloads slow.
sealed class MediaFetcher(ProxyRelay relay)
{
    const int Attempts = 5;

    // Per request, and for ranged downloads per read, so a stalled connection is retried instead of hanging.
    static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    readonly HttpClient _http = new(new SocketsHttpHandler
    {
        Proxy = new WebProxy($"http://127.0.0.1:{relay.Port}"),
        UseCookies = false, // the captured Cookie header is sent as is
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    // text: the playlist body when the browser already has it; otherwise it's fetched.
    public async Task<HlsSource> LoadHlsAsync(MediaItem item, string? text, CancellationToken ct)
    {
        var playlist = HlsPlaylist.Parse(text ?? await GetStringAsync(item, item.Url, ct), item.Url);
        if (!playlist.IsMaster) return new HlsSource(playlist, null, null, []);

        var variant = playlist.Variants.MaxBy(v => v.Bandwidth)!;
        var video = HlsPlaylist.Parse(await GetStringAsync(item, variant.Url, ct), variant.Url);
        var audio = variant.AudioUrl is { } audioUrl
            ? HlsPlaylist.Parse(await GetStringAsync(item, audioUrl, ct), audioUrl)
            : null;
        return new HlsSource(video, audio, variant, playlist.Children);
    }

    // Exact when every segment is a byte range; otherwise bitrate × duration, or the first segment's size ×
    // segment count for a playlist that came without a bitrate.
    public async Task<long?> EstimateSizeAsync(MediaItem item, HlsSource source, CancellationToken ct)
    {
        if (source.Video.IsLive) return null;
        if (source.Video.ByteSize is { } exact) return exact + (source.Audio?.ByteSize ?? 0);
        if (source.Variant is { } variant)
            return (long)((variant.AverageBandwidth ?? variant.Bandwidth) * source.Video.Duration.TotalSeconds / 8);
        if (source.Video.Segments.FirstOrDefault() is not { } first) return null;
        return (await ProbeAsync(item, first.Url, ct)).Length * source.Video.Segments.Count;
    }

    // Progress reports Existing = true for data an earlier run already saved: it counts toward progress, not speed.
    // Segments download DownloadThreads at a time into numbered files, then concatenate in order: TS segments form a
    // valid TS stream, and an fMP4 init section followed by its fragments a valid fragmented MP4. Finished segment
    // files survive a pause, so resuming only fetches the missing ones.
    public async Task DownloadPlaylistAsync(MediaItem item, HlsPlaylist playlist, string output,
        IProgress<(long Bytes, int Segments, bool Existing)> progress, CancellationToken ct)
    {
        var segments = playlist.Segments;
        var parts = ResumableDirectory(output + ".parts", segments.Count.ToString());
        var keys = new ConcurrentDictionary<Uri, Task<byte[]>>();
        await Parallel.ForEachAsync(Enumerable.Range(0, segments.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Settings.Current.DownloadThreads, CancellationToken = ct },
            async (i, token) =>
            {
                var path = Path.Combine(parts, i.ToString());
                if (File.Exists(path))
                {
                    progress.Report((0, 1, true));
                    return;
                }
                var segment = segments[i];
                var data = await GetBytesAsync(item, segment.Url, segment.Offset, segment.Length, token);
                if (segment.Key is { } key)
                {
                    using var aes = Aes.Create();
                    aes.Key = await keys.GetOrAdd(key.Url, url => GetBytesAsync(item, url, null, null, token));
                    data = aes.DecryptCbc(data, key.Iv ?? SequenceIv(segment.Sequence));
                }
                // Written under a temporary name so a segment cut off by a pause is never taken for a whole one.
                await File.WriteAllBytesAsync(path + ".tmp", data, token);
                File.Move(path + ".tmp", path);
                progress.Report((data.Length, 1, false));
            });

        await using var file = File.Create(output);
        HlsMap? written = null;
        for (var i = 0; i < segments.Count; i++)
        {
            if (segments[i].Map is { } map && map != written)
            {
                await file.WriteAsync(await GetBytesAsync(item, map.Url, map.Offset, map.Length, ct), ct);
                written = map;
            }
            await using var part = File.OpenRead(Path.Combine(parts, i.ToString()));
            await part.CopyToAsync(file, ct);
        }
    }

    // Each connection appends its slice to its own part file, so a part's length is how far that slice got: a dropped
    // connection or a resumed download continues from there. The parts are joined once all are complete.
    public async Task DownloadRangesAsync(MediaItem item, long length, string output,
        IProgress<(long Bytes, int Segments, bool Existing)> progress, CancellationToken ct)
    {
        var parts = output + ".parts";
        var marker = Path.Combine(parts, "layout");
        // An earlier run's slice count is kept so its parts still line up, even if the thread setting changed since.
        var connections = File.Exists(marker) && File.ReadAllText(marker).Split('/') is [var saved, var count]
            && saved == length.ToString()
                ? int.Parse(count)
                : Settings.Current.DownloadThreads;
        ResumableDirectory(parts, $"{length}/{connections}");
        var slice = (length + connections - 1) / connections;
        await Parallel.ForEachAsync(Enumerable.Range(0, connections),
            new ParallelOptions { MaxDegreeOfParallelism = connections, CancellationToken = ct },
            async (i, token) =>
            {
                var start = i * slice;
                var end = Math.Min(length, start + slice);
                var path = Path.Combine(parts, i.ToString());
                var position = start + (File.Exists(path) ? new FileInfo(path).Length : 0);
                progress.Report((position - start, 0, true));
                for (var attempt = 1; position < end; attempt++)
                {
                    try
                    {
                        using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
                        stall.CancelAfter(StallTimeout);
                        using var response = await _http.SendAsync(Request(item, item.Url, position, end - position),
                            HttpCompletionOption.ResponseHeadersRead, stall.Token);
                        // A server that answers a range with the whole file would overwrite the other slices.
                        if (response.StatusCode != HttpStatusCode.PartialContent)
                            throw new HttpRequestException($"Range request returned {(int)response.StatusCode}.", null,
                                response.StatusCode);
                        await using var stream = await response.Content.ReadAsStreamAsync(stall.Token);
                        await using var file = new FileStream(path, FileMode.Append, FileAccess.Write);
                        var buffer = new byte[256 * 1024];
                        int read;
                        while (position < end && (read = await stream.ReadAsync(buffer, stall.Token)) > 0)
                        {
                            await file.WriteAsync(buffer.AsMemory(0, read), token);
                            position += read;
                            progress.Report((read, 0, false));
                            stall.CancelAfter(StallTimeout);
                        }
                        if (position < end) throw new IOException("Connection closed before the range was complete.");
                    }
                    catch (Exception e) when (IsTransient(e, token) && attempt < Attempts)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(attempt), token);
                    }
                }
            });

        await using var joined = File.Create(output);
        for (var i = 0; i < connections; i++)
        {
            // A file smaller than the slice count leaves the last slices empty, with no part file.
            var path = Path.Combine(parts, i.ToString());
            if (!File.Exists(path)) continue;
            await using var part = File.OpenRead(path);
            await part.CopyToAsync(joined, ct);
        }
    }

    // For a server without byte ranges: one connection, from the start every time.
    public async Task DownloadWholeAsync(MediaItem item, string output,
        IProgress<(long Bytes, int Segments, bool Existing)> progress, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);
        using var response = await _http.SendAsync(Request(item, item.Url, null, null),
            HttpCompletionOption.ResponseHeadersRead, stall.Token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(stall.Token);
        await using var file = File.Create(output);
        var buffer = new byte[256 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, stall.Token)) > 0)
        {
            await file.WriteAsync(buffer.AsMemory(0, read), ct);
            progress.Report((read, 0, false));
            stall.CancelAfter(StallTimeout);
        }
    }

    public async Task<ProbeResult> ProbeAsync(MediaItem item, Uri url, CancellationToken ct)
    {
        using var response =
            await _http.SendAsync(Request(item, url, 0, 1), HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var headers = response.Content.Headers;
        var ranges = response.StatusCode == HttpStatusCode.PartialContent;
        return new ProbeResult(ranges, ranges ? headers.ContentRange?.Length : headers.ContentLength,
            headers.ContentType?.MediaType, headers.ContentDisposition?.ToString());
    }

    // Keeps parts from an earlier run only if they were made for the same layout (segment count, or file length and
    // slice count); a playlist or file that changed since starts over.
    static string ResumableDirectory(string path, string layout)
    {
        var marker = Path.Combine(path, "layout");
        if (Directory.Exists(path) && (!File.Exists(marker) || File.ReadAllText(marker) != layout))
            Directory.Delete(path, recursive: true);
        Directory.CreateDirectory(path);
        File.WriteAllText(marker, layout);
        return path;
    }

    async Task<string> GetStringAsync(MediaItem item, Uri url, CancellationToken ct) =>
        Encoding.UTF8.GetString(await GetBytesAsync(item, url, null, null, ct));

    async Task<byte[]> GetBytesAsync(MediaItem item, Uri url, long? offset, long? length, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stall.CancelAfter(StallTimeout);
                using var response = await _http.SendAsync(Request(item, url, offset, length), stall.Token);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsByteArrayAsync(stall.Token);
            }
            catch (Exception e) when (IsTransient(e, ct) && attempt < Attempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
            }
        }
    }

    // Same headers the browser sent, so segment hosts that check Referer or cookies accept us.
    static HttpRequestMessage Request(MediaItem item, Uri url, long? offset, long? length)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", item.UserAgent);
        // Downloads added by URL have no page to refer from.
        if (item.Referer.Length > 0) request.Headers.TryAddWithoutValidation("Referer", item.Referer);
        if (item.Cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", item.Cookie);
        if (offset is { } from) request.Headers.Range = new RangeHeaderValue(from, from + length - 1);
        return request;
    }

    // Client errors won't change on retry; dropped connections, timeouts and server errors might.
    static bool IsTransient(Exception e, CancellationToken userCancel) => !userCancel.IsCancellationRequested && e switch
    {
        HttpRequestException { StatusCode: { } status } =>
            status >= HttpStatusCode.InternalServerError || status == HttpStatusCode.TooManyRequests,
        HttpRequestException or IOException or OperationCanceledException => true,
        _ => false,
    };

    // Without an explicit IV, HLS uses the segment's media sequence number as a 128-bit big-endian integer.
    static byte[] SequenceIv(long sequence)
    {
        var iv = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(iv.AsSpan(8), sequence);
        return iv;
    }
}
