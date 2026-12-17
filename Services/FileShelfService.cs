using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using MyNotch.Models;
using MyNotch.Rendering;
using SkiaSharp;

namespace MyNotch.Services;

/// <summary>
/// Thread-safe NotchPixel File Shelf + non-admin LAN Wi-Fi QR Phone Transfer server
/// using TcpListener (works on standard Windows accounts without URLACL elevation).
/// </summary>
public sealed class FileShelfService : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly object _filesLock = new();
    private readonly object _persistLock = new();
    private readonly List<ShelfFileItem> _files = new();
    private readonly string _shelfStorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MyNotch",
        "shelf.json");
    private readonly string _inboxDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads",
        "MyNotch Phone");

    private TcpListener? _listener;
    private CancellationTokenSource? _serverCts;
    private SKImage? _qrImage;
    private string? _transferUrl;
    private string _sessionToken = string.Empty;
    private string _statusNote = string.Empty;
    private string _cachedClipboardText = string.Empty;
    private bool _firewallBlocking;
    private DispatcherTimer? _clipboardSyncTimer;
    private bool _disposed;

    public FileShelfState Current { get; private set; } = FileShelfState.Empty;
    public event Action<FileShelfState>? StateChanged;

    public FileShelfService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        LoadPersistedFiles();
    }

    public void AddPaths(IEnumerable<string> paths)
    {
        if (AddPathsInternal(paths))
        {
            SavePersistedFiles();
            PublishState();
        }
    }

    private bool AddPathsInternal(IEnumerable<string> paths)
    {
        bool changed = false;
        lock (_filesLock)
        {
            foreach (string raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string full = raw.Trim();
                if (!File.Exists(full) && !Directory.Exists(full)) continue;
                if (_files.Any(f => string.Equals(f.FullPath, full, StringComparison.OrdinalIgnoreCase))) continue;

                bool isDir = Directory.Exists(full);
                long size = 0;
                if (!isDir)
                {
                    try { size = new FileInfo(full).Length; } catch { }
                }

                string ext = isDir ? "DIR" : Path.GetExtension(full).TrimStart('.').ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(ext)) ext = "FILE";
                if (ext.Length > 4) ext = ext[..4];

                SKImage? thumb = !isDir ? TryBuildThumbnail(full) : null;
                _files.Add(new ShelfFileItem(
                    Guid.NewGuid(),
                    Path.GetFileName(full),
                    full,
                    ext,
                    size,
                    isDir,
                    thumb));
                changed = true;
            }
        }
        return changed;
    }

    private void LoadPersistedFiles()
    {
        try
        {
            if (!File.Exists(_shelfStorePath)) return;
            string json = File.ReadAllText(_shelfStorePath, Encoding.UTF8);
            string[]? savedPaths = JsonSerializer.Deserialize<string[]>(json);
            if (savedPaths is null || savedPaths.Length == 0) return;

            AddPathsInternal(savedPaths);

            int restoredCount;
            lock (_filesLock)
            {
                restoredCount = _files.Count;
            }

            // Prune missing/deleted paths from disk store if any no longer exist
            if (restoredCount != savedPaths.Length)
            {
                SavePersistedFiles();
            }

            if (restoredCount > 0)
            {
                PublishState();
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Load persisted shelf files", ex);
        }
    }

    private void SavePersistedFiles()
    {
        string[] paths;
        lock (_filesLock)
        {
            paths = _files.Select(f => f.FullPath).ToArray();
        }

        lock (_persistLock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_shelfStorePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string json = JsonSerializer.Serialize(paths);
                string tmpPath = _shelfStorePath + ".tmp";
                File.WriteAllText(tmpPath, json, Encoding.UTF8);
                File.Move(tmpPath, _shelfStorePath, overwrite: true);
            }
            catch (Exception ex)
            {
                AppLog.Write("Save persisted shelf files", ex);
            }
        }
    }

    public void PromptAddFiles()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Add files to MyNotch Shelf",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
        {
            AddPaths(dlg.FileNames);
        }
    }

    public void OpenFile(Guid id)
    {
        ShelfFileItem? item;
        lock (_filesLock)
        {
            item = _files.FirstOrDefault(f => f.Id == id);
        }
        if (item is null) return;
        if (!File.Exists(item.FullPath) && !Directory.Exists(item.FullPath))
        {
            RemoveFile(id);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Write("Open shelf file", ex);
        }
    }

    public void RemoveFile(Guid id)
    {
        SKImage? retiredThumb = null;
        lock (_filesLock)
        {
            int idx = _files.FindIndex(f => f.Id == id);
            if (idx < 0) return;
            retiredThumb = _files[idx].Thumbnail;
            _files.RemoveAt(idx);
        }

        SavePersistedFiles();
        PublishState();
        RetireImageAsync(retiredThumb);
    }

    public void ClearAll()
    {
        List<SKImage> retired = new();
        lock (_filesLock)
        {
            foreach (ShelfFileItem item in _files)
            {
                if (item.Thumbnail is not null) retired.Add(item.Thumbnail);
            }
            _files.Clear();
        }

        SavePersistedFiles();
        PublishState();
        foreach (SKImage img in retired) RetireImageAsync(img);
    }

    public void TogglePhoneTransfer()
    {
        if (_listener is not null)
        {
            StopPhoneTransfer();
        }
        else
        {
            StartPhoneTransfer();
        }
    }

    public void StartPhoneTransfer()
    {
        StopPhoneTransfer();
        string? lanIp = GetLocalWifiIp();
        if (string.IsNullOrWhiteSpace(lanIp))
        {
            _statusNote = "Connect to Wi-Fi / LAN first";
            PublishState();
            return;
        }

        _sessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

        for (int port = 47830; port <= 47845; port++)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                _listener = listener;
                _transferUrl = $"http://{lanIp}:{port}/?k={_sessionToken}";
                _qrImage = QrCodeEncoder.RenderSkImage(_transferUrl, 256);
                _statusNote = $"Scan on phone ({lanIp}:{port})";
                _firewallBlocking = false;
                _serverCts = new CancellationTokenSource();
                RefreshCachedClipboard();
                StartClipboardSyncTimer();
                _ = AcceptLoopAsync(listener, _serverCts.Token);
                CancellationToken fwCt = _serverCts.Token;
                _ = Task.Run(() => NetworkFirewallHelper.IsInboundBlockedForCurrentApp(), fwCt)
                    .ContinueWith(t =>
                    {
                        if (!t.IsCompletedSuccessfully || _disposed || fwCt.IsCancellationRequested || _listener is null) return;
                        if (t.Result)
                        {
                            _ = _dispatcher.BeginInvoke(() =>
                            {
                                if (_disposed || _listener is null) return;
                                _firewallBlocking = true;
                                PublishState();
                            });
                        }
                    }, CancellationToken.None);
                PublishState();
                return;
            }
            catch
            {
            }
        }

        _statusNote = "Could not open LAN port";
        PublishState();
    }

    public void StopPhoneTransfer()
    {
        _clipboardSyncTimer?.Stop();
        try { _serverCts?.Cancel(); } catch { }
        _serverCts?.Dispose();
        _serverCts = null;

        if (_listener is not null)
        {
            try { _listener.Stop(); } catch { }
            _listener = null;
        }

        SKImage? oldQr = _qrImage;
        _qrImage = null;
        _transferUrl = null;
        _statusNote = string.Empty;
        _firewallBlocking = false;
        PublishState();
        RetireImageAsync(oldQr);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 15000;
                client.SendTimeout = 15000;
                using NetworkStream stream = client.GetStream();

                // Read HTTP headers up to \r\n\r\n (cap 64 KB)
                byte[] headerBuf = new byte[65536];
                int headerLen = 0;
                int headerEnd = -1;
                while (headerLen < headerBuf.Length)
                {
                    int read = await stream.ReadAsync(headerBuf.AsMemory(headerLen, headerBuf.Length - headerLen), ct).ConfigureAwait(false);
                    if (read <= 0) break;
                    headerLen += read;
                    headerEnd = FindHeaderEnd(headerBuf, headerLen);
                    if (headerEnd >= 0) break;
                }

                if (headerEnd < 0)
                {
                    await WriteResponseAsync(stream, 400, "text/plain", "Bad Request"u8.ToArray(), ct).ConfigureAwait(false);
                    return;
                }

                string headerText = Encoding.ASCII.GetString(headerBuf, 0, headerEnd);
                string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return;

                string[] reqParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (reqParts.Length < 2) return;

                string method = reqParts[0].ToUpperInvariant();
                string rawTarget = reqParts[1];
                (string path, Dictionary<string, string> query) = ParseTarget(rawTarget);

                if (path == "/favicon.ico")
                {
                    await WriteResponseAsync(stream, 204, "image/x-icon", Array.Empty<byte>(), ct).ConfigureAwait(false);
                    return;
                }

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon > 0)
                    {
                        headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                    }
                }

                string? presentedToken = ExtractPresentedToken(query, headers);
                if (!IsValidToken(presentedToken))
                {
                    await WriteResponseAsync(stream, 403, "text/plain", "Forbidden"u8.ToArray(), ct).ConfigureAwait(false);
                    return;
                }

                int bodyStart = headerEnd + 4;
                int alreadyReadBody = headerLen - bodyStart;
                long contentLength = headers.TryGetValue("Content-Length", out string? clStr) && long.TryParse(clStr, out long cl) ? cl : 0;

                if (_firewallBlocking)
                {
                    _ = _dispatcher.BeginInvoke(() =>
                    {
                        if (!_disposed && _firewallBlocking)
                        {
                            _firewallBlocking = false;
                            PublishState();
                        }
                    });
                }

                if (headers.TryGetValue("Expect", out string? expect) &&
                    expect.Contains("100-continue", StringComparison.OrdinalIgnoreCase) &&
                    alreadyReadBody == 0)
                {
                    await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
                }

                if (path == "/state" && method == "GET")
                {
                    byte[] jsonBytes = Encoding.UTF8.GetBytes(BuildStateJson());
                    await WriteResponseAsync(stream, 200, "application/json; charset=utf-8", jsonBytes, ct).ConfigureAwait(false);
                    return;
                }

                if (path == "/download" && method is "GET" or "HEAD")
                {
                    ShelfFileItem? file = null;
                    if (query.TryGetValue("id", out string? idStr) && Guid.TryParse(idStr, out Guid id))
                    {
                        lock (_filesLock)
                        {
                            file = _files.FirstOrDefault(f => f.Id == id && !f.IsDirectory && File.Exists(f.FullPath));
                        }
                    }

                    if (file is null)
                    {
                        await WriteResponseAsync(stream, 404, "text/plain", "Not Found"u8.ToArray(), ct).ConfigureAwait(false);
                        return;
                    }

                    client.SendTimeout = 240000;
                    long fileSize = new FileInfo(file.FullPath).Length;
                    string mime = ResolveMimeType(file.FullPath);
                    string safeAscii = file.FileName.Replace("\"", "'").Replace("\\", "_");
                    string encodedName = Uri.EscapeDataString(file.FileName);
                    string respHeader =
                        $"HTTP/1.1 200 OK\r\n" +
                        $"Content-Type: {mime}\r\n" +
                        $"Content-Disposition: attachment; filename=\"{safeAscii}\"; filename*=UTF-8''{encodedName}\r\n" +
                        $"Content-Length: {fileSize}\r\n" +
                        $"Cache-Control: no-store\r\n" +
                        $"Connection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(respHeader), ct).ConfigureAwait(false);
                    if (method == "GET")
                    {
                        await using FileStream fs = File.OpenRead(file.FullPath);
                        await fs.CopyToAsync(stream, ct).ConfigureAwait(false);
                    }
                    return;
                }

                if (path == "/upload" && method == "POST")
                {
                    client.ReceiveTimeout = 120000;
                    if (contentLength <= 0 || contentLength > 512L * 1024L * 1024L)
                    {
                        await WriteResponseAsync(stream, 413, "text/plain", "Invalid size"u8.ToArray(), ct).ConfigureAwait(false);
                        return;
                    }

                    Directory.CreateDirectory(_inboxDir);
                    string rawName = headers.TryGetValue("X-File-Name", out string? hn) ? hn : $"phone_{DateTime.Now:yyyyMMdd_HHmmss}.bin";
                    string safeName = Path.GetFileName(Uri.UnescapeDataString(rawName));
                    if (string.IsNullOrWhiteSpace(safeName)) safeName = $"phone_{DateTime.Now:HHmmss}.bin";
                    string dest = GetUniqueDestinationPath(_inboxDir, safeName);

                    await using (FileStream fs = File.Create(dest))
                    {
                        int firstChunk = (int)Math.Min(alreadyReadBody, contentLength);
                        if (firstChunk > 0)
                        {
                            await fs.WriteAsync(headerBuf.AsMemory(bodyStart, firstChunk), ct).ConfigureAwait(false);
                        }
                        long remaining = contentLength - firstChunk;
                        byte[] buf = new byte[32768];
                        while (remaining > 0)
                        {
                            int toRead = (int)Math.Min(buf.Length, remaining);
                            int n = await stream.ReadAsync(buf.AsMemory(0, toRead), ct).ConfigureAwait(false);
                            if (n <= 0) break;
                            await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                            remaining -= n;
                        }
                    }

                    _ = _dispatcher.BeginInvoke(() =>
                    {
                        AddPaths(new[] { dest });
                        _statusNote = $"Received {Path.GetFileName(dest)}";
                        PublishState();
                    });

                    await WriteResponseAsync(stream, 200, "application/json", "{\"ok\":true}"u8.ToArray(), ct).ConfigureAwait(false);
                    return;
                }

                if (path == "/text" && method == "POST")
                {
                    if (contentLength <= 0 || contentLength > 1024 * 1024)
                    {
                        await WriteResponseAsync(stream, 400, "text/plain", "Bad text"u8.ToArray(), ct).ConfigureAwait(false);
                        return;
                    }

                    byte[] bodyBytes = new byte[contentLength];
                    int firstChunk = (int)Math.Min(alreadyReadBody, contentLength);
                    if (firstChunk > 0)
                    {
                        Array.Copy(headerBuf, bodyStart, bodyBytes, 0, firstChunk);
                    }
                    int offset = firstChunk;
                    while (offset < bodyBytes.Length)
                    {
                        int n = await stream.ReadAsync(bodyBytes.AsMemory(offset, bodyBytes.Length - offset), ct).ConfigureAwait(false);
                        if (n <= 0) break;
                        offset += n;
                    }

                    string text = Encoding.UTF8.GetString(bodyBytes, 0, offset);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        _ = _dispatcher.BeginInvoke(() =>
                        {
                            try { System.Windows.Clipboard.SetText(text); } catch { }
                            Volatile.Write(ref _cachedClipboardText, text.Length > 2000 ? text[..2000] : text);
                            _statusNote = "Text copied to PC clipboard";
                            PublishState();
                        });
                    }
                    await WriteResponseAsync(stream, 200, "application/json", "{\"ok\":true}"u8.ToArray(), ct).ConfigureAwait(false);
                    return;
                }

                byte[] htmlBytes = Encoding.UTF8.GetBytes(BuildMobilePageHtml());
                string extraHdr = query.ContainsKey("k")
                    ? $"Set-Cookie: nf_k={_sessionToken}; Path=/; HttpOnly; SameSite=Strict; Max-Age=43200\r\n"
                    : string.Empty;
                await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", htmlBytes, ct, extraHdr).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private static string GetUniqueDestinationPath(string dir, string fileName)
    {
        string candidate = Path.Combine(dir, fileName);
        if (!File.Exists(candidate)) return candidate;
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 1; i < 1000; i++)
        {
            string next = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(next)) return next;
        }
        return Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    private static int FindHeaderEnd(byte[] buf, int len)
    {
        for (int i = 0; i <= len - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static (string Path, Dictionary<string, string> Query) ParseTarget(string rawTarget)
    {
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int qIdx = rawTarget.IndexOf('?');
        string path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
        if (qIdx >= 0 && qIdx + 1 < rawTarget.Length)
        {
            foreach (string pair in rawTarget[(qIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq > 0)
                {
                    query[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
                }
            }
        }
        return (path, query);
    }

    private bool IsValidToken(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrEmpty(_sessionToken)) return false;
        byte[] a = Encoding.UTF8.GetBytes(candidate.Trim());
        byte[] b = Encoding.UTF8.GetBytes(_sessionToken);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string? ExtractPresentedToken(Dictionary<string, string> query, Dictionary<string, string> headers)
    {
        if (query.TryGetValue("k", out string? qk) && !string.IsNullOrWhiteSpace(qk)) return qk.Trim();
        if (headers.TryGetValue("X-Session-Key", out string? hk) && !string.IsNullOrWhiteSpace(hk)) return hk.Trim();
        if (headers.TryGetValue("Cookie", out string? cookieHeader))
        {
            foreach (string part in cookieHeader.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && string.Equals(part[..eq].Trim(), "nf_k", StringComparison.Ordinal))
                {
                    return Uri.UnescapeDataString(part[(eq + 1)..].Trim());
                }
            }
        }
        return null;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int statusCode, string contentType, byte[] body, CancellationToken ct, string? extraHeaders = null)
    {
        string statusText = statusCode switch
        {
            200 => "OK",
            204 => "No Content",
            400 => "Bad Request",
            403 => "Forbidden",
            404 => "Not Found",
            413 => "Payload Too Large",
            _ => "Error"
        };
        string hdr =
            $"HTTP/1.1 {statusCode} {statusText}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "X-Frame-Options: DENY\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            (extraHeaders ?? string.Empty) +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr), ct).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }
    }

    private static string ResolveMimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".mp4" => "video/mp4",
        ".mov" => "video/quicktime",
        ".mp3" => "audio/mpeg",
        ".pdf" => "application/pdf",
        ".txt" or ".md" or ".log" => "text/plain; charset=utf-8",
        ".zip" => "application/zip",
        _ => "application/octet-stream"
    };

    private void StartClipboardSyncTimer()
    {
        if (_clipboardSyncTimer is null)
        {
            _clipboardSyncTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(1500)
            };
            _clipboardSyncTimer.Tick += (_, _) => RefreshCachedClipboard();
        }
        _clipboardSyncTimer.Start();
    }

    private void RefreshCachedClipboard()
    {
        if (_disposed) return;
        try
        {
            if (_dispatcher.CheckAccess())
            {
                string txt = System.Windows.Clipboard.ContainsText() ? (System.Windows.Clipboard.GetText() ?? string.Empty) : string.Empty;
                Volatile.Write(ref _cachedClipboardText, txt.Length > 2000 ? txt[..2000] : txt);
            }
            else
            {
                _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, RefreshCachedClipboard);
            }
        }
        catch
        {
        }
    }

    private string ReadPcClipboardTextSafe()
    {
        RefreshCachedClipboard();
        return Volatile.Read(ref _cachedClipboardText);
    }

    private string BuildStateJson()
    {
        ShelfFileItem[] files;
        lock (_filesLock)
        {
            files = _files.Where(f => !f.IsDirectory).ToArray();
        }
        string clip = ReadPcClipboardTextSafe();
        if (clip.Length > 2000) clip = clip[..2000];
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("pcName", Environment.MachineName);
            w.WriteString("clipboard", clip);
            w.WriteStartArray("files");
            foreach (ShelfFileItem f in files)
            {
                w.WriteStartObject();
                w.WriteString("id", f.Id.ToString());
                w.WriteString("name", f.FileName);
                w.WriteString("ext", f.ExtensionBadge);
                w.WriteString("sizeLabel", FormatSize(f.SizeBytes));
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / (1024f * 1024f):0.0} MB" : $"{Math.Max(1, bytes / 1024)} KB";

    private string BuildMobilePageHtml()
    {
        ShelfFileItem[] downloadable;
        lock (_filesLock)
        {
            downloadable = _files.Where(f => !f.IsDirectory).ToArray();
        }
        string pcName = WebUtility.HtmlEncode(Environment.MachineName);
        string pcClip = ReadPcClipboardTextSafe();
        if (pcClip.Length > 2000) pcClip = pcClip[..2000];

        var sb = new StringBuilder();
        sb.Append($$"""
        <!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
        <meta name="theme-color" content="#000000">
        <title>Swap files with {{pcName}}</title>
        <style>
        *{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
        :root{--bg:#000;--surf:#121214;--surf2:#1a1a1d;--bdr:rgba(255,255,255,.11);--txt:#f4f4f5;--mut:#8b8b92;--red:#d71921;--mono:ui-monospace,'SF Mono','JetBrains Mono',Menlo,Consolas,monospace}
        body{font-family:-apple-system,BlinkMacSystemFont,'Inter','Segoe UI',Roboto,sans-serif;background:radial-gradient(rgba(255,255,255,.06) 1px,transparent 1px) 0 0/14px 14px,var(--bg);color:var(--txt);margin:0;padding:24px 18px 44px;max-width:520px;margin-inline:auto}
        .eyebrow{display:inline-flex;align-items:center;gap:8px;font-family:var(--mono);font-size:10.5px;letter-spacing:.14em;color:var(--mut);text-transform:uppercase;margin:0 0 8px}
        .ndot{width:6px;height:6px;border-radius:50%;background:var(--red)}
        h1{font-size:27px;font-weight:700;letter-spacing:-.025em;margin:0 0 22px;line-height:1.12}
        .sec-hdr{display:flex;justify-content:space-between;align-items:center;margin:20px 0 9px}
        .sec-title{font-family:var(--mono);font-size:10.5px;letter-spacing:.13em;color:var(--mut);text-transform:uppercase;font-weight:600}
        .ref-btn{background:var(--surf);border:1px solid var(--bdr);border-radius:999px;color:var(--txt);font-family:var(--mono);font-size:10px;letter-spacing:.1em;text-transform:uppercase;cursor:pointer;padding:5px 11px}
        .card{background:var(--surf);border:1px solid var(--bdr);border-radius:20px;padding:10px 14px;margin-bottom:10px}
        .file-row{display:flex;justify-content:space-between;align-items:center;gap:12px;padding:11px 2px;border-bottom:1px solid rgba(255,255,255,.08);text-decoration:none;color:var(--txt)}
        .file-row:last-child{border-bottom:0}
        .f-name{font-size:14.5px;font-weight:600;word-break:break-word}
        .f-meta{display:flex;align-items:center;gap:6px;font-family:var(--mono);font-size:10px;color:var(--mut);margin-top:4px;letter-spacing:.05em}
        .ext-tag{background:var(--surf2);border:1px solid var(--bdr);border-radius:6px;padding:1px 5px;color:var(--txt);font-size:9.5px}
        .dl-ic{width:34px;height:34px;flex-shrink:0;border-radius:50%;background:var(--surf2);border:1px solid var(--bdr);display:flex;align-items:center;justify-content:center;color:var(--txt)}
        .dl-ic svg{width:15px;height:15px;stroke:currentColor;fill:none;stroke-width:1.85;stroke-linecap:round;stroke-linejoin:round}
        .btn-white{display:flex;align-items:center;justify-content:center;gap:9px;width:100%;background:var(--txt);color:#000;border:0;border-radius:999px;padding:14px 18px;font-weight:600;font-size:14.5px;cursor:pointer}
        .btn-white svg{width:17px;height:17px;stroke:currentColor;fill:none;stroke-width:2;stroke-linecap:round;stroke-linejoin:round}
        .btn-sec{display:flex;align-items:center;justify-content:center;gap:8px;width:100%;background:var(--surf2);color:var(--txt);border:1px solid var(--bdr);border-radius:999px;padding:13px 18px;font-weight:600;font-size:14px;cursor:pointer;margin-top:10px}
        .btn-sec:active,.btn-white:active{transform:scale(.98)}
        .hint{color:var(--mut);font-size:12px;line-height:1.45;margin:10px 4px 0}
        textarea{width:100%;background:var(--surf);color:var(--txt);border:1px solid var(--bdr);border-radius:16px;padding:13px 14px;min-height:80px;font-family:inherit;font-size:14px;resize:vertical;outline:none}
        textarea:focus{border-color:rgba(255,255,255,.32)}
        .prog-wrap{display:none;height:4px;background:var(--surf2);border-radius:999px;overflow:hidden;margin-top:10px}
        .prog-bar{height:100%;width:0%;background:var(--red);transition:width .1s}
        .clip-box{font-family:var(--mono);font-size:12.5px;color:var(--txt);white-space:pre-wrap;word-break:break-word;margin-bottom:10px;max-height:110px;overflow:auto;line-height:1.45}
        .copy-pill{background:var(--surf2);color:var(--txt);border:1px solid var(--bdr);border-radius:999px;padding:6px 13px;font-family:var(--mono);font-size:10.5px;letter-spacing:.08em;text-transform:uppercase;font-weight:600;cursor:pointer}
        </style></head><body>
        <p class="eyebrow"><span class="ndot"></span>MYNOTCH // LOCAL WI-FI</p>
        <h1>Swap files with<br>{{pcName}}</h1>

        <div class="sec-hdr"><span class="sec-title">01 &nbsp;FROM PC <span id="fCount">({{downloadable.Length}})</span></span><button class="ref-btn" onclick="refreshState()">Refresh</button></div>
        <div class="card" id="pcFiles">
        """);

        if (downloadable.Length == 0)
        {
            sb.Append("<p style='color:#8b8b92;font-size:13px;margin:6px 2px'>Drop files on the notch shelf to download them here.</p>");
        }
        else
        {
            foreach (ShelfFileItem f in downloadable)
            {
                string escName = WebUtility.HtmlEncode(f.FileName);
                string ext = WebUtility.HtmlEncode(f.ExtensionBadge);
                sb.Append($"<a class='file-row' href='/download?id={f.Id}'><div><div class='f-name'>{escName}</div><div class='f-meta'><span class='ext-tag'>{ext}</span><span>{FormatSize(f.SizeBytes)}</span></div></div><div class='dl-ic'><svg viewBox='0 0 24 24'><path d='M12 5v14'/><polyline points='19 12 12 19 5 12'/></svg></div></a>");
            }
        }

        sb.Append($$"""
        </div>

        <div id="clipWrap" style="display:{{(string.IsNullOrWhiteSpace(pcClip) ? "none" : "block")}}">
          <div class="sec-hdr"><span class="sec-title">PC CLIPBOARD</span></div>
          <div class="card"><div class="clip-box" id="clipTxt">{{WebUtility.HtmlEncode(pcClip)}}</div><button class="copy-pill" onclick="copyPcClip()">Copy to phone</button></div>
        </div>

        <div class="sec-hdr"><span class="sec-title">02 &nbsp;TO PC</span></div>
        <input id="fi" type="file" multiple style="display:none">
        <label class="btn-white" for="fi"><svg viewBox="0 0 24 24"><path d='M12 19V5'/><polyline points='5 12 12 5 19 12'/></svg><span>Choose photos or files</span></label>
        <div class="prog-wrap" id="pw"><div class="prog-bar" id="pb"></div></div>
        <p class="hint" id="st">Lands in Downloads\MyNotch Phone and on the notch shelf.</p>

        <div class="sec-hdr"><span class="sec-title">03 &nbsp;TEXT TO PC</span></div>
        <textarea id="tx" placeholder="Paste a link or note to copy onto your PC clipboard."></textarea>
        <button class="btn-sec" id="sendTxtBtn" onclick="sendText()">Send text to PC</button>
        <p class="hint">Local Wi-Fi transfer only · Closes when you click Done on PC.</p>

        <script>
        const k='{{_sessionToken}}';
        try{ if(location.search.includes('k=')) history.replaceState(null,'','/'); }catch{}
        function uploadFile(f, idx, total){
          return new Promise((res, rej)=>{
            const xhr=new XMLHttpRequest();
            xhr.open('POST','/upload');
            xhr.setRequestHeader('X-Session-Key', k);
            xhr.setRequestHeader('X-File-Name', encodeURIComponent(f.name));
            xhr.upload.onprogress=(ev)=>{
              if(ev.lengthComputable){
                const pct=Math.round((ev.loaded/ev.total)*100);
                document.getElementById('pb').style.width=pct+'%';
                document.getElementById('st').textContent=`Sending (${idx}/${total}) ${f.name} · ${pct}%`;
              }
            };
            xhr.onload=()=>xhr.status===200?res():rej();
            xhr.onerror=()=>rej();
            xhr.send(f);
          });
        }
        document.getElementById('fi').addEventListener('change', async (e) => {
          const files=[...e.target.files];
          if(!files.length)return;
          const pw=document.getElementById('pw'), st=document.getElementById('st');
          pw.style.display='block';
          let okCount=0;
          for(let i=0;i<files.length;i++){
            try{ await uploadFile(files[i], i+1, files.length); okCount++; }catch{}
          }
          pw.style.display='none'; document.getElementById('pb').style.width='0%';
          e.target.value='';
          st.textContent=okCount===files.length?`Sent ${okCount} file(s) to PC shelf!`:`Sent ${okCount}/${files.length} file(s).`;
          refreshState();
        });
        async function sendText(){
          const tx=document.getElementById('tx'), v=tx.value, btn=document.getElementById('sendTxtBtn');
          if(!v)return;
          await fetch('/text',{method:'POST',headers:{'X-Session-Key':k},body:v});
          tx.value='';
          document.getElementById('st').textContent='Text copied to PC clipboard!';
          if(btn){ btn.textContent='Copied to PC ✓'; setTimeout(()=>btn.textContent='Send text to PC',1800); }
        }
        async function copyPcClip(){
          const txt=document.getElementById('clipTxt').textContent;
          if(navigator.clipboard) await navigator.clipboard.writeText(txt);
          document.getElementById('st').textContent='Copied PC text on phone!';
          const cpBtn=document.querySelector('.copy-pill');
          if(cpBtn){ cpBtn.textContent='Copied ✓'; setTimeout(()=>cpBtn.textContent='Copy to phone',1600); }
        }
        function escHtml(s){const d=document.createElement('div');d.textContent=s;return d.innerHTML;}
        async function refreshState(){
          try{
            const r=await fetch('/state',{ headers:{'X-Session-Key':k} });
            if(!r.ok)return;
            const d=await r.json();
            const box=document.getElementById('pcFiles'), fc=document.getElementById('fCount');
            if(fc) fc.textContent=`(${d.files?d.files.length:0})`;
            if(!d.files||!d.files.length){
              box.innerHTML="<p style='color:#8b8b92;font-size:13px;margin:6px 2px'>Drop files on the notch shelf to download them here.</p>";
            }else{
              box.innerHTML=d.files.map(f=>`<a class='file-row' href='/download?id=${f.id}'><div><div class='f-name'>${escHtml(f.name)}</div><div class='f-meta'><span class='ext-tag'>${escHtml(f.ext)}</span><span>${escHtml(f.sizeLabel)}</span></div></div><div class='dl-ic'><svg viewBox='0 0 24 24'><path d='M12 5v14'/><polyline points='19 12 12 19 5 12'/></svg></div></a>`).join('');
            }
            const cw=document.getElementById('clipWrap'), ct=document.getElementById('clipTxt');
            if(d.clipboard&&d.clipboard.trim()){cw.style.display='block';ct.textContent=d.clipboard;}
            else{cw.style.display='none';}
          }catch{}
        }
        </script></body></html>
        """);
        return sb.ToString();
    }

    private void PublishState()
    {
        ShelfFileItem[] snap;
        lock (_filesLock)
        {
            snap = _files.ToArray();
        }
        Current = new FileShelfState(
            snap,
            _listener is not null,
            _transferUrl,
            _qrImage,
            _statusNote,
            _firewallBlocking);
        StateChanged?.Invoke(Current);
    }

    private void RetireImageAsync(SKImage? image)
    {
        if (image is null) return;
        if (_disposed)
        {
            image.Dispose();
            return;
        }
        _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, () => image.Dispose());
    }

    private static SKImage? TryBuildThumbnail(string filePath)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" or ".gif")
        {
            try
            {
                using FileStream fs = File.OpenRead(filePath);
                using var bmp = SKBitmap.Decode(fs);
                if (bmp is not null && bmp.Width > 0 && bmp.Height > 0)
                {
                    float scale = MathF.Min(1f, 128f / Math.Max(bmp.Width, bmp.Height));
                    int w = Math.Max(1, (int)MathF.Round(bmp.Width * scale));
                    int h = Math.Max(1, (int)MathF.Round(bmp.Height * scale));
                    using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
                    if (surface is not null)
                    {
                        surface.Canvas.Clear(SKColors.Transparent);
                        using var srcImg = SKImage.FromBitmap(bmp);
                        using var p = new SKPaint { IsAntialias = true };
                        surface.Canvas.DrawImage(srcImg, new SKRect(0, 0, w, h), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), p);
                        return surface.Snapshot();
                    }
                    return SKImage.FromBitmap(bmp);
                }
            }
            catch
            {
            }
        }
        return null;
    }

    private static string? GetLocalWifiIp()
    {
        try
        {
            var candidates = new List<(int Score, string Ip)>();
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                string desc = $"{ni.Name} {ni.Description}";
                bool isVirtual = desc.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ||
                                 desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                                 desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                                 desc.Contains("WSL", StringComparison.OrdinalIgnoreCase) ||
                                 desc.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
                                 desc.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) ||
                                 desc.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
                                 desc.Contains("TAP-", StringComparison.OrdinalIgnoreCase) ||
                                 desc.Contains("WireGuard", StringComparison.OrdinalIgnoreCase);

                IPInterfaceProperties props = ni.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(g.Address));
                foreach (UnicastIPAddressInformation addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(addr.Address))
                    {
                        continue;
                    }

                    string ipStr = addr.Address.ToString();
                    if (ipStr.StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    int score = 0;
                    if (!isVirtual) score += 100;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) score += 50;
                    else if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet) score += 30;
                    if (hasGateway) score += 40;
                    if (ipStr.StartsWith("192.168.", StringComparison.Ordinal) ||
                        ipStr.StartsWith("10.", StringComparison.Ordinal))
                    {
                        score += 10;
                    }

                    candidates.Add((score, ipStr));
                }
            }

            if (candidates.Count > 0)
            {
                return candidates.OrderByDescending(c => c.Score).First().Ip;
            }

            // Routing-table fallback (no packet sent)
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect("1.1.1.1", 53);
            if (socket.LocalEndPoint is IPEndPoint ep)
            {
                return ep.Address.ToString();
            }
        }
        catch
        {
        }
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopPhoneTransfer();
        lock (_filesLock)
        {
            foreach (ShelfFileItem f in _files)
            {
                f.Thumbnail?.Dispose();
            }
            _files.Clear();
        }
    }
}