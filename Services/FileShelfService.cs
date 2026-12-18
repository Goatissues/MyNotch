using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using MyNotch.Models;
using SkiaSharp;

namespace MyNotch.Services;

/// <summary>
/// Thread-safe NotchPixel File Shelf. Phone transfer runs on PcDeckService's single local server;
/// this service only mirrors that server's pairing QR state for the Shelf "Send to phone" popover.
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

    private bool _phoneTransferActive;
    private string? _transferUrl;
    private string _statusNote = string.Empty;
    private bool _firewallBlocking;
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

    public void RevealFile(Guid id)
    {
        ShelfFileItem? item;
        lock (_filesLock)
        {
            item = _files.FirstOrDefault(f => f.Id == id);
        }
        if (item is null) return;
        if (!File.Exists(item.FullPath) && !Directory.Exists(item.FullPath)) return;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FullPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Write("Reveal shelf file", ex);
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

    public void ApplyPhoneTransfer(PcDeckState pc)
    {
        bool active = pc.IsRunning && pc.ShowQr && !string.IsNullOrWhiteSpace(pc.PairingUrl);
        string? url = active ? pc.PairingUrl : null;
        string note = active ? pc.StatusNote : string.Empty;
        if (active == _phoneTransferActive &&
            string.Equals(url, _transferUrl, StringComparison.Ordinal) &&
            string.Equals(note, _statusNote, StringComparison.Ordinal) &&
            pc.IsFirewallBlocking == _firewallBlocking)
        {
            return;
        }

        _phoneTransferActive = active;
        _transferUrl = url;
        _statusNote = note;
        _firewallBlocking = pc.IsFirewallBlocking;
        PublishState();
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
            _phoneTransferActive,
            _transferUrl,
            null,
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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
