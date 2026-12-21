using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyNotch.Models;
using SkiaSharp;

namespace MyNotch.Services;

/// <summary>
/// Event-driven clipboard history monitor using Win32 AddClipboardFormatListener (0% idle CPU),
/// password-manager exclusion, DPAPI per-user encrypted persistence, and instant click-to-recopy.
/// </summary>
public sealed class ClipboardHistoryService : IDisposable
{
    private const uint WM_CLIPBOARDUPDATE = 0x031D;
    private const int MaxEntries = 48;
    private static readonly nint HWND_MESSAGE = new(-3);
    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MyNotch",
        "clipboard.dat");
    private const string ProtectedImageExtension = ".dpapi";

    private static readonly string ImagesDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MyNotch",
        "clipboard_images");

    private static readonly string[] IgnoredPasswordProcesses =
    [
        "1password", "bitwarden", "keepass", "keepassxc", "dashlane", "lastpass", "enpass", "credentialuibroker"
    ];

    private readonly Dispatcher _dispatcher;
    private readonly WndProcDelegate _wndProc;
    private readonly nint _hwnd;
    private readonly List<ClipboardEntryItem> _items = new();
    private readonly Dictionary<Guid, string> _imagePaths = new();

    private ClipboardCategoryFilter _activeFilter = ClipboardCategoryFilter.All;
    private bool _enabled = true;
    private long _suppressUntilTick;
    private string _lastSignature = string.Empty;
    private bool _disposed;

    public ClipboardState Current { get; private set; } = ClipboardState.Empty;
    public event Action<ClipboardState>? StateChanged;
    public event Action<string>? EntryCopied;

    public ClipboardHistoryService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _wndProc = WndProc;

        LoadPersisted();

        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = GetModuleHandle(null),
            lpszClassName = "MyNotchClipboardListenerClass"
        };
        RegisterClassEx(ref wc);

        _hwnd = CreateWindowEx(
            0,
            wc.lpszClassName,
            "MyNotchClipboardListener",
            0,
            0, 0, 0, 0,
            HWND_MESSAGE, 0, wc.hInstance, 0);

        if (_hwnd != 0)
        {
            AddClipboardFormatListener(_hwnd);
        }

        PublishState();
    }

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
    }

    public void SetFilter(ClipboardCategoryFilter filter)
    {
        if (_activeFilter == filter) return;
        _activeFilter = filter;
        PublishState();
    }

    public IReadOnlyList<ClipboardEntryItem> GetFilteredItems()
    {
        if (_activeFilter == ClipboardCategoryFilter.All)
        {
            return Current.Items;
        }
        if (_activeFilter == ClipboardCategoryFilter.Snippets)
        {
            return Current.Items.Where(i => i.IsPinned).ToArray();
        }
        return Current.Items.Where(i => i.Category == _activeFilter).ToArray();
    }

    public void CopyEntry(Guid id)
    {
        ClipboardEntryItem? item = _items.FirstOrDefault(x => x.Id == id);
        if (item is null) return;

        _suppressUntilTick = Environment.TickCount64 + 1400;
        try
        {
            if (item.Category == ClipboardCategoryFilter.Images &&
                _imagePaths.TryGetValue(item.Id, out string? imgPath) &&
                File.Exists(imgPath))
            {
                byte[]? png = ReadProtectedImage(imgPath);
                if (png is null) return;
                BitmapImage? bmp = TryDecodeClipboardBitmap(png);
                if (bmp is not null)
                {
                    Clipboard.SetImage(bmp);
                }
            }
            else if (item.Category == ClipboardCategoryFilter.Files && item.FilePaths.Count > 0)
            {
                var sc = new StringCollection();
                foreach (string p in item.FilePaths)
                {
                    if (File.Exists(p) || Directory.Exists(p)) sc.Add(p);
                }
                if (sc.Count > 0)
                {
                    Clipboard.SetFileDropList(sc);
                }
            }
            else if (!string.IsNullOrEmpty(item.FullText))
            {
                Clipboard.SetText(item.FullText, TextDataFormat.UnicodeText);
            }

            // Move to top of unpinned/recent list
            _items.Remove(item);
            _items.Insert(0, item);
            SortPinnedFirst();
            SavePersisted();
            PublishState();
            EntryCopied?.Invoke(item.Title);
        }
        catch (Exception ex)
        {
            AppLog.Write("Copy clipboard history entry", ex);
        }
    }

    private static BitmapImage? TryDecodeClipboardBitmap(byte[] bytes)
    {
        try
        {
            var bmp = new BitmapImage();
            using var ms = new MemoryStream(bytes);
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or COMException)
        {
            // Fallback for WebP/AVIF or WIC-unsupported blobs: normalize to standard PNG via SkiaSharp.
            try
            {
                using SKImage? skImg = SKImage.FromEncodedData(bytes);
                if (skImg is null) return null;
                using SKData? pngData = skImg.Encode(SKEncodedImageFormat.Png, 100);
                if (pngData is null) return null;

                var bmp = new BitmapImage();
                using var ms = new MemoryStream(pngData.ToArray());
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
        }
    }

    public void TogglePin(Guid id)
    {
        int idx = _items.FindIndex(x => x.Id == id);
        if (idx < 0) return;

        ClipboardEntryItem updated = _items[idx] with { IsPinned = !_items[idx].IsPinned };
        _items[idx] = updated;
        SortPinnedFirst();
        SavePersisted();
        PublishState();
    }

    public void DeleteEntry(Guid id)
    {
        int idx = _items.FindIndex(x => x.Id == id);
        if (idx < 0) return;

        ClipboardEntryItem removed = _items[idx];
        _items.RemoveAt(idx);
        if (_imagePaths.Remove(id, out string? imgPath) && File.Exists(imgPath))
        {
            try { File.Delete(imgPath); } catch { }
        }
        SavePersisted();
        PublishState();
        RetireImageAsync(removed.Thumbnail);
    }

    public void ClearUnpinned()
    {
        var retired = new List<SKImage>();
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (_items[i].IsPinned) continue;
            ClipboardEntryItem item = _items[i];
            _items.RemoveAt(i);
            if (item.Thumbnail is not null) retired.Add(item.Thumbnail);
            if (_imagePaths.Remove(item.Id, out string? imgPath) && File.Exists(imgPath))
            {
                try { File.Delete(imgPath); } catch { }
            }
        }
        SavePersisted();
        PublishState();
        foreach (SKImage img in retired) RetireImageAsync(img);
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WM_CLIPBOARDUPDATE)
        {
            if (!_disposed && _enabled && Environment.TickCount64 >= _suppressUntilTick)
            {
                _dispatcher.BeginInvoke(CaptureClipboard);
            }
            return 0;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void CaptureClipboard()
    {
        if (_disposed || !_enabled || IsPasswordManagerFocusedOrClipboardSensitive())
        {
            return;
        }

        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                StringCollection files = Clipboard.GetFileDropList();
                var list = new List<string>(files.Count);
                foreach (string? f in files)
                {
                    if (!string.IsNullOrWhiteSpace(f)) list.Add(f);
                }
                if (list.Count == 0) return;

                string sig = "files|" + string.Join("|", list);
                if (sig == _lastSignature) return;
                _lastSignature = sig;

                string firstName = Path.GetFileName(list[0]);
                string title = list.Count == 1 ? firstName : $"{list.Count} files";
                string preview = list.Count == 1 ? (Path.GetDirectoryName(list[0]) ?? list[0]) : string.Join(", ", list.Select(Path.GetFileName).Take(3));

                AddEntry(new ClipboardEntryItem(
                    Guid.NewGuid(),
                    ClipboardCategoryFilter.Files,
                    title,
                    preview,
                    string.Join(Environment.NewLine, list),
                    list.ToArray(),
                    DateTimeOffset.Now,
                    IsPinned: false));
                return;
            }

            if (Clipboard.ContainsImage() || Clipboard.ContainsData("PNG"))
            {
                Directory.CreateDirectory(ImagesDir);
                Guid id = Guid.NewGuid();
                string imgPath = Path.Combine(ImagesDir, $"{id:N}{ProtectedImageExtension}");
                int pixelWidth = 0;
                int pixelHeight = 0;
                byte[] png;

                if (Clipboard.ContainsData("PNG") && Clipboard.GetData("PNG") is MemoryStream pngStream)
                {
                    png = pngStream.ToArray();
                }
                else
                {
                    BitmapSource? src = Clipboard.GetImage();
                    if (src is null) return;
                    pixelWidth = src.PixelWidth;
                    pixelHeight = src.PixelHeight;
                    using var pngBuf = new MemoryStream();
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(src));
                    encoder.Save(pngBuf);
                    png = pngBuf.ToArray();
                }

                if (!TryDpapiProtect(png, out byte[] cipher)) return;
                File.WriteAllBytes(imgPath, cipher);

                SKImage? thumb = LoadDownscaledImage(imgPath, 220, out int origW, out int origH);
                if (pixelWidth <= 0) pixelWidth = origW;
                if (pixelHeight <= 0) pixelHeight = origH;

                string sig = $"img|{pixelWidth}x{pixelHeight}|{new FileInfo(imgPath).Length}";
                if (sig == _lastSignature)
                {
                    thumb?.Dispose();
                    try { File.Delete(imgPath); } catch { }
                    return;
                }
                _lastSignature = sig;
                _imagePaths[id] = imgPath;

                AddEntry(new ClipboardEntryItem(
                    id,
                    ClipboardCategoryFilter.Images,
                    $"{pixelWidth} × {pixelHeight}",
                    "Image",
                    null,
                    Array.Empty<string>(),
                    DateTimeOffset.Now,
                    IsPinned: false,
                    Thumbnail: thumb));
                return;
            }

            if (Clipboard.ContainsText())
            {
                string text = Clipboard.GetText(TextDataFormat.UnicodeText);
                if (string.IsNullOrWhiteSpace(text)) return;

                string trimmed = text.Trim();
                string sig = "txt|" + trimmed;
                if (sig == _lastSignature) return;
                _lastSignature = sig;

                bool isLink = Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) &&
                              (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

                string singleLine = trimmed.Replace('\r', ' ').Replace('\n', ' ');
                string title = isLink ? (uri?.Host ?? "Link") : singleLine;
                if (title.Length > 42) title = title[..42] + "…";

                AddEntry(new ClipboardEntryItem(
                    Guid.NewGuid(),
                    isLink ? ClipboardCategoryFilter.Links : ClipboardCategoryFilter.Text,
                    title,
                    singleLine,
                    text,
                    Array.Empty<string>(),
                    DateTimeOffset.Now,
                    IsPinned: false));
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Capture clipboard", ex);
        }
    }

    private void AddEntry(ClipboardEntryItem item)
    {
        // Deduplicate matching unpinned text/link items
        if (!string.IsNullOrEmpty(item.FullText))
        {
            int dup = _items.FindIndex(x => !x.IsPinned && string.Equals(x.FullText, item.FullText, StringComparison.Ordinal));
            if (dup >= 0)
            {
                _items[dup].Thumbnail?.Dispose();
                _items.RemoveAt(dup);
            }
        }

        _items.Insert(0, item);
        SortPinnedFirst();

        var retired = new List<SKImage>();
        while (_items.Count > MaxEntries)
        {
            int removeIdx = _items.FindLastIndex(x => !x.IsPinned);
            if (removeIdx < 0) removeIdx = _items.Count - 1;
            ClipboardEntryItem drop = _items[removeIdx];
            _items.RemoveAt(removeIdx);
            if (drop.Thumbnail is not null) retired.Add(drop.Thumbnail);
            if (_imagePaths.Remove(drop.Id, out string? imgPath) && File.Exists(imgPath))
            {
                try { File.Delete(imgPath); } catch { }
            }
        }

        SavePersisted();
        PublishState();
        foreach (SKImage img in retired) RetireImageAsync(img);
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

    private void SortPinnedFirst()
    {
        var pinned = _items.Where(x => x.IsPinned).ToList();
        var unpinned = _items.Where(x => !x.IsPinned).ToList();
        _items.Clear();
        _items.AddRange(pinned);
        _items.AddRange(unpinned);
    }

    private void PublishState()
    {
        Current = new ClipboardState(_items.ToArray(), _activeFilter);
        StateChanged?.Invoke(Current);
    }

    private static bool IsPasswordManagerFocusedOrClipboardSensitive()
    {
        try
        {
            if (Clipboard.ContainsData("Clipboard Viewer Ignore") ||
                Clipboard.ContainsData("ExcludeClipboardContentFromMonitorProcessing"))
            {
                return true;
            }

            nint fg = GetForegroundWindow();
            if (fg != 0)
            {
                GetWindowThreadProcessId(fg, out uint pid);
                if (pid != 0)
                {
                    using var p = Process.GetProcessById((int)pid);
                    string proc = p.ProcessName;
                    if (IgnoredPasswordProcesses.Any(k => proc.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private static SKImage? LoadDownscaledImage(string path, int maxDim, out int origW, out int origH)
    {
        origW = 0;
        origH = 0;
        try
        {
            byte[]? png = ReadProtectedImage(path);
            if (png is null) return null;
            using var decoded = SKBitmap.Decode(png);
            if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0) return null;

            origW = decoded.Width;
            origH = decoded.Height;
            RepairZeroAlphaIfOpaqueRgb(decoded);

            float scale = MathF.Min(1f, maxDim / (float)Math.Max(decoded.Width, decoded.Height));
            int tw = Math.Max(1, (int)MathF.Round(decoded.Width * scale));
            int th = Math.Max(1, (int)MathF.Round(decoded.Height * scale));

            using var surface = SKSurface.Create(new SKImageInfo(tw, th, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (surface is not null)
            {
                surface.Canvas.Clear(SKColors.Transparent);
                using var srcImg = SKImage.FromBitmap(decoded);
                using var p = new SKPaint { IsAntialias = true };
                surface.Canvas.DrawImage(srcImg, new SKRect(0, 0, tw, th), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), p);
                return surface.Snapshot();
            }

            return SKImage.FromBitmap(decoded);
        }
        catch
        {
            return null;
        }
    }

    private static void RepairZeroAlphaIfOpaqueRgb(SKBitmap bmp)
    {
        if (bmp.ColorType != SKColorType.Bgra8888 && bmp.ColorType != SKColorType.Rgba8888)
        {
            return;
        }

        int stepX = Math.Max(1, bmp.Width / 8);
        int stepY = Math.Max(1, bmp.Height / 8);
        bool anyNonZeroAlpha = false;
        bool anyColor = false;
        for (int y = 0; y < bmp.Height && !anyNonZeroAlpha; y += stepY)
        {
            for (int x = 0; x < bmp.Width; x += stepX)
            {
                SKColor px = bmp.GetPixel(x, y);
                if (px.Alpha > 0) { anyNonZeroAlpha = true; break; }
                if (px.Red > 0 || px.Green > 0 || px.Blue > 0) anyColor = true;
            }
        }

        if (!anyNonZeroAlpha && anyColor)
        {
            for (int y = 0; y < bmp.Height; y++)
            {
                for (int x = 0; x < bmp.Width; x++)
                {
                    SKColor px = bmp.GetPixel(x, y);
                    bmp.SetPixel(x, y, px.WithAlpha(255));
                }
            }
        }
    }

    private void LoadPersisted()
    {
        try
        {
            if (!File.Exists(StorePath)) return;
            byte[] cipher = File.ReadAllBytes(StorePath);
            if (!TryDpapiUnprotect(cipher, out byte[] plain)) return;
            using JsonDocument doc = JsonDocument.Parse(plain);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;

            foreach (JsonElement el in doc.RootElement.EnumerateArray().Take(MaxEntries))
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                Guid id = el.TryGetProperty("Id", out JsonElement idEl) && Guid.TryParse(idEl.GetString(), out Guid parsedId)
                    ? parsedId
                    : Guid.NewGuid();
                ClipboardCategoryFilter cat = el.TryGetProperty("Category", out JsonElement catEl) && catEl.TryGetInt32(out int catVal) && Enum.IsDefined(typeof(ClipboardCategoryFilter), catVal)
                    ? (ClipboardCategoryFilter)catVal
                    : ClipboardCategoryFilter.Text;
                string title = el.TryGetProperty("Title", out JsonElement tEl) ? (tEl.GetString() ?? string.Empty) : string.Empty;
                string previewText = el.TryGetProperty("PreviewText", out JsonElement pEl) ? (pEl.GetString() ?? string.Empty) : string.Empty;
                string? fullText = el.TryGetProperty("FullText", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String ? fEl.GetString() : null;
                string? imgPath = el.TryGetProperty("ImagePath", out JsonElement imgEl) && imgEl.ValueKind == JsonValueKind.String ? imgEl.GetString() : null;
                DateTimeOffset capturedAt = el.TryGetProperty("CapturedAt", out JsonElement dtEl) && dtEl.TryGetDateTimeOffset(out DateTimeOffset dt)
                    ? dt
                    : DateTimeOffset.Now;
                bool isPinned = el.TryGetProperty("IsPinned", out JsonElement pinEl) && pinEl.ValueKind == JsonValueKind.True;

                string[] filePaths = Array.Empty<string>();
                if (el.TryGetProperty("FilePaths", out JsonElement fpEl) && fpEl.ValueKind == JsonValueKind.Array)
                {
                    filePaths = fpEl.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString() ?? string.Empty)
                        .Where(x => !string.IsNullOrEmpty(x))
                        .ToArray();
                }

                SKImage? thumb = null;
                if (!string.IsNullOrEmpty(imgPath) && File.Exists(imgPath))
                {
                    imgPath = MigrateLegacyImage(imgPath);
                    _imagePaths[id] = imgPath;
                    thumb = LoadDownscaledImage(imgPath, 220, out _, out _);
                }

                _items.Add(new ClipboardEntryItem(
                    id,
                    cat,
                    title,
                    previewText,
                    fullText,
                    filePaths,
                    capturedAt,
                    isPinned,
                    thumb));
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Load clipboard store", ex);
        }
    }

    private void SavePersisted()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartArray();
                foreach (ClipboardEntryItem i in _items)
                {
                    writer.WriteStartObject();
                    writer.WriteString("Id", i.Id);
                    writer.WriteNumber("Category", (int)i.Category);
                    writer.WriteString("Title", i.Title);
                    writer.WriteString("PreviewText", i.PreviewText);
                    if (i.FullText is not null) writer.WriteString("FullText", i.FullText);
                    else writer.WriteNull("FullText");

                    writer.WriteStartArray("FilePaths");
                    foreach (string fp in i.FilePaths) writer.WriteStringValue(fp);
                    writer.WriteEndArray();

                    if (_imagePaths.TryGetValue(i.Id, out string? img)) writer.WriteString("ImagePath", img);
                    else writer.WriteNull("ImagePath");

                    writer.WriteString("CapturedAt", i.CapturedAt);
                    writer.WriteBoolean("IsPinned", i.IsPinned);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }

            if (TryDpapiProtect(ms.ToArray(), out byte[] cipher))
            {
                File.WriteAllBytes(StorePath, cipher);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Save clipboard store", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hwnd != 0)
        {
            RemoveClipboardFormatListener(_hwnd);
            DestroyWindow(_hwnd);
        }
        foreach (ClipboardEntryItem item in _items)
        {
            item.Thumbnail?.Dispose();
        }
        _items.Clear();
    }

    private static byte[]? ReadProtectedImage(string path)
    {
        try
        {
            return TryDpapiUnprotect(File.ReadAllBytes(path), out byte[] plain) ? plain : null;
        }
        catch
        {
            return null;
        }
    }

    private static string MigrateLegacyImage(string imgPath)
    {
        if (!imgPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return imgPath;
        try
        {
            if (!TryDpapiProtect(File.ReadAllBytes(imgPath), out byte[] cipher)) return imgPath;
            string protectedPath = Path.ChangeExtension(imgPath, ProtectedImageExtension);
            File.WriteAllBytes(protectedPath, cipher);
            File.Delete(imgPath);
            return protectedPath;
        }
        catch
        {
            return imgPath;
        }
    }

    private static bool TryDpapiProtect(byte[] plain, out byte[] cipher)
    {
        cipher = Array.Empty<byte>();
        var inBlob = new DATA_BLOB();
        var outBlob = new DATA_BLOB();
        GCHandle handle = GCHandle.Alloc(plain, GCHandleType.Pinned);
        try
        {
            inBlob.cbData = plain.Length;
            inBlob.pbData = handle.AddrOfPinnedObject();
            if (!CryptProtectData(ref inBlob, "MyNotchClipboard", 0, 0, 0, 0x01, ref outBlob))
            {
                return false;
            }
            cipher = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, cipher, 0, outBlob.cbData);
            return true;
        }
        finally
        {
            handle.Free();
            if (outBlob.pbData != 0) LocalFree(outBlob.pbData);
        }
    }

    private static bool TryDpapiUnprotect(byte[] cipher, out byte[] plain)
    {
        plain = Array.Empty<byte>();
        var inBlob = new DATA_BLOB();
        var outBlob = new DATA_BLOB();
        GCHandle handle = GCHandle.Alloc(cipher, GCHandleType.Pinned);
        try
        {
            inBlob.cbData = cipher.Length;
            inBlob.pbData = handle.AddrOfPinnedObject();
            if (!CryptUnprotectData(ref inBlob, 0, 0, 0, 0, 0x01, ref outBlob))
            {
                return false;
            }
            plain = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, plain, 0, outBlob.cbData);
            return true;
        }
        finally
        {
            handle.Free();
            if (outBlob.pbData != 0) LocalFree(outBlob.pbData);
        }
    }

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style;
        public nint lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public nint pbData;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(uint exStyle, string? cls, string? title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DefWindowProc(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool AddClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RemoveClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string? szDataDescr, nint pOptionalEntropy, nint pvReserved, nint pPromptStruct, uint dwFlags, ref DATA_BLOB pDataOut);
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, nint ppszDataDescr, nint pOptionalEntropy, nint pvReserved, nint pPromptStruct, uint dwFlags, ref DATA_BLOB pDataOut);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint hMem);
}
