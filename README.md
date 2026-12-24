# VideoCatcher

English | [简体中文](README.zh-CN.md)

A Windows video grabber with a built-in browser. Browse as usual; videos that play show up in the sidebar, and one click on Download saves them as files PotPlayer plays directly.

Built on WPF, WebView2 (the Edge engine) and ffmpeg.

## Features

- **Automatic capture**: watches page network responses for `video/*`, `audio/*`, m3u8 (HLS), mpd (DASH) and common video extensions. Small files are filtered out by size, and range requests for the same file show up once. m3u8 entries show an estimated size, resolution and duration, and the variant playlists of a master playlist aren't listed separately.
- **Resumable downloads**: pause and continue, and unfinished downloads come back paused after a restart; HLS skips segments it already has and direct files continue each part from where it stopped.
- **Download by URL**: paste a link to any file and pick a folder. Video, m3u8 and mpd links are handled as video; anything else is saved as it is, under its own name and extension. The built-in browser's login cookies for that site are sent along.
- **Parallel downloads**: HLS segments download several at a time (AES-128 decryption included), and direct files from servers that support byte ranges download in several parts at once; the number of connections is set in Settings (8 by default). ffmpeg then only remuxes the local files.
- **Automatic naming**: uses the source file name, taken from the server's `Content-Disposition` header or else the last URL path segment. When there is none, or it's a generic name like `index`, `master` or `playlist`, 8 random letters are used instead. Invalid characters are replaced, and name clashes get a ` (1)` suffix.
- **Automatic remux**: everything goes through ffmpeg `-c copy`, which changes only the container, so there's no quality loss.
- **Proxy**: `http://` and `socks5://` (credentials optional). Browsing and downloads both use it; a toolbar switch turns it on or off instantly, no restart needed.
- **Favorites**: star a page from the address bar (or Ctrl+D); the favorites bar shows on new tabs.
- **Session restore**: tabs, the selected tab, and window size and position come back on the next start; restored tabs load only when you switch to them.
- **Languages**: English and Simplified Chinese. The default follows the Windows display language (Chinese for Chinese Windows, English otherwise); switch in Settings, which applies at once.
- Edge-style UI that follows the system light/dark theme: tabs in the title bar, https auto-completion in the address bar, multiple tabs, fullscreen playback, persistent logins.

## Install

Download `VideoCatcher-Setup-x.y.z.exe` from [Releases](../../releases) and run it:

- Requires the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (x64). If it's missing, the app offers a download link on first launch.
- ffmpeg is bundled.
- Installs per user to `%LocalAppData%\Programs\VideoCatcher`; no admin rights needed.
- Requires the WebView2 Runtime (built into Windows 11, and usually already present on Windows 10).
- The installer is unsigned. If SmartScreen warns about an unknown publisher, choose "More info → Run anyway".

## Usage

1. New tabs open blank with the cursor in the address bar. Open a video page and start playback. The address bar behaves like Edge's: input with a scheme opens as typed; host-like input (such as `example.com` or `localhost:3000`) tries `https://` first and falls back to `http://` if the connection fails; anything else is a Bing search.
2. The sidebar on the right lists the current page's videos on top and your downloads below; drag the line between them to resize the two sections. Choose Download next to a video; progress appears in the downloads section.
3. Collapse the sidebar with its arrow button; it shrinks to a single icon that shows how many videos were captured and expands it again. Drag its left edge to change its width. Both are remembered.
4. A running download has pause and cancel buttons; cancel also deletes what was fetched. A paused, failed or cancelled one has a continue button: paused and failed downloads pick up where they stopped, a cancelled one starts over. Closing the app pauses running downloads, and they're listed as paused next time.
5. The "+" in the downloads header adds a download by URL. Besides the link, choose the folder it goes to: the dialog starts at the "New download folder" from Settings, and picking another applies to that download only.
6. Double-click a finished download to open it in the default player. Right-click it to show it in its folder or remove it from the list (an unfinished download's fetched parts are deleted with it), or use "Clear list" in the section header to remove every finished, failed or cancelled entry at once. Downloaded files stay on disk either way, and finished downloads are kept across restarts.
7. Settings holds the save folder (for downloads from the sidebar), the new download folder (where the "+" dialog starts), proxy address, minimum file size, download threads (1–32 connections per download) and language. The toolbar's proxy button turns the proxy on or off: it's filled with the accent color and reads "Proxy on" while on.
8. Click the star at the right end of the address bar (or press Ctrl+D) to add or remove the current page from favorites. The favorites bar appears on new tabs: click to open, middle-click to open in a new tab, right-click to delete. Favorites that don't fit move into the bar's overflow menu.
9. Closing the window saves the open tabs and window placement; the next start restores them. Restored tabs show their saved titles and load when selected. Back/forward history and captured video lists aren't restored.

| Shortcut | Action |
|---|---|
| Ctrl+T | New tab |
| Ctrl+W / middle-click a tab | Close tab |
| Ctrl+L | Focus the address bar |
| Ctrl+D | Add or remove the current page from favorites |
| F5 | Reload |

### Output formats

| Captured resource | Output |
|---|---|
| mp4 / mkv / webm / flv / ts / mov / avi / wmv / m4v | Kept as is |
| m3u8 / mpd / m4s / other | `.mp4` |
| Audio | `.m4a` |
| Writing the format above fails (the container can't hold the codec) | Retried as `.mkv` |
| Any other file, added by URL | Kept as is |

### Proxy

Enter in Settings, for example:

```text
http://127.0.0.1:7890
socks5://user:pass@127.0.0.1:1080
```

The toolbar's proxy button is highlighted while the proxy is on; when it's off or no address is set, connections go direct. Internally the app runs a relay on `127.0.0.1` that both WebView2 and ffmpeg connect to, and the relay forwards to your upstream proxy. That's why switching needs no restart and why ffmpeg can use socks5. Switching interrupts downloads in progress.

## Known limitations

- DRM-protected (Widevine) content can't be captured.
- Sites that serve audio and video separately (such as bilibili) list two `.m4s` entries; they can only be downloaded separately for now, not merged.
- Live HLS streams, DASH (mpd) and encryption other than AES-128 are still downloaded by ffmpeg itself, one segment at a time, and can't resume: continuing them starts over. So do servers that don't support byte ranges.
- Many sites sign their video URLs or tie them to cookies; continuing long after pausing may fail once those expire, and the video has to be captured again.
- Sites using proprietary delivery protocols, such as YouTube, rarely yield usable URLs.
- Some sites don't allow Google sign-in from an embedded browser.
- Limited subtitle support: the bundled minimal ffmpeg only understands WebVTT subtitles in HLS streams; when present, the download is saved as `.mkv` because mp4 can't hold them.

## Data locations

| Data | Path |
|---|---|
| Settings and last session | `%AppData%\VideoCatcher\settings.json` |
| Download history | `%AppData%\VideoCatcher\downloads.json` |
| Unfinished downloads | `%AppData%\VideoCatcher\pending.json`; fetched parts in a hidden `.videocatcher-*` folder inside the download folder |
| Favorites | `%AppData%\VideoCatcher\favorites.json` |
| Browser data (cookies, logins) | `%LocalAppData%\VideoCatcher\WebView2` |

## Build from source

Requires the .NET 10 SDK:

```bash
dotnet publish VideoCatcher.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

Put `ffmpeg.exe` in `publish/` next to `VideoCatcher.exe` (otherwise `ffmpeg` from PATH is used). Any full ffmpeg build works. To match the minimal build in the installers, install `gcc-mingw-w64-x86-64` and `cmake` on Linux or WSL and run:

```bash
bash ffmpeg/build.sh ffmpeg-out
```

## Releasing

Pushing a `v*` tag triggers [release.yml](.github/workflows/release.yml). It cross-compiles the minimal ffmpeg on Ubuntu (cached by the contents of `build.sh`) and smoke-tests it against public test streams, publishes a framework-dependent build, packages it with Inno Setup, and creates the GitHub release.

```bash
git tag vX.Y.Z
git push origin vX.Y.Z
```

## Third-party components

- [FFmpeg](https://ffmpeg.org/): the installers bundle a minimal LGPL build compiled from the official source by [ffmpeg/build.sh](ffmpeg/build.sh). It keeps only the protocols, container and parsing components that stream copy (`-c copy`) needs, with no encoders. `ffmpeg -version` lists the full configure flags; the license is in `ffmpeg-LICENSE.txt` in the install folder.
- [Microsoft Edge WebView2](https://developer.microsoft.com/microsoft-edge/webview2/)
