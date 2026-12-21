using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using MyNotch.Models;
using SkiaSharp;

namespace MyNotch.Services;

/// <summary>
/// Manages single-instance notch Web Drawer windows (lazy WebView2 with persistent profile,
/// hide-on-minimize with zero taskbar entry, plus single-instance Chromium --app fallback) and website favicons.
/// </summary>
public sealed class WebDrawerService : IDisposable
{
    private static readonly HttpClient s_http = new() { Timeout = TimeSpan.FromSeconds(4.5) };
    private static readonly string FaviconCacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MyNotch",
        "favicons");
    private static readonly string WebViewUserDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MyNotch",
        "WebView2Profile");

    private readonly ConcurrentDictionary<string, SKImage> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WebDrawerPopupWindow> _drawerWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, nint> _fallbackSiteHwnds = new(StringComparer.OrdinalIgnoreCase);
    private readonly WinEventProc _minimizeProc;
    private readonly Dispatcher _dispatcher;
    private CoreWebView2Environment? _sharedWebEnv;
    private Task<CoreWebView2Environment?>? _sharedWebEnvTask;
    private nint _minimizeHook;
    private bool _webViewUnavailable;
    private bool _disposed;

    public event Action? IconsUpdated;
    public event Action? DrawerStateChanged;

    public WebDrawerService(Dispatcher? dispatcher = null)
    {
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _minimizeProc = OnFallbackWinEvent;
    }

    public IReadOnlyDictionary<string, SKImage> GetCachedIconsSnapshot() =>
        _iconCache.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

    public void EnsureFaviconsLoaded(IEnumerable<WebBookmarkConfig> sites)
    {
        if (_disposed) return;

        foreach (WebBookmarkConfig site in sites)
        {
            string? host = NormalizeHost(site.Url);
            if (string.IsNullOrEmpty(host) || _iconCache.ContainsKey(host))
            {
                continue;
            }

            if (TryLoadCachedFaviconFromDisk(host, out SKImage? diskImg) && diskImg is not null)
            {
                if (!_iconCache.TryAdd(host, diskImg))
                {
                    diskImg.Dispose();
                }
                else
                {
                    IconsUpdated?.Invoke();
                }
                continue;
            }

            if (_inFlight.TryAdd(host, 1))
            {
                _ = FetchFaviconAsync(host);
            }
        }
    }

    private async Task FetchFaviconAsync(string host)
    {
        try
        {
            string fetchUrl = $"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(host)}&sz=64";
            byte[] bytes = await s_http.GetByteArrayAsync(fetchUrl).ConfigureAwait(false);
            if (_disposed || bytes.Length < 64) return;

            using var data = SKData.CreateCopy(bytes);
            SKImage? decoded = SKImage.FromEncodedData(data);
            if (decoded is null) return;

            try
            {
                Directory.CreateDirectory(FaviconCacheDir);
                string filePath = GetDiskCachePath(host);
                await File.WriteAllBytesAsync(filePath, bytes).ConfigureAwait(false);
            }
            catch
            {
                // Disk cache failure should not prevent in-memory icon display
            }

            if (_disposed || !_iconCache.TryAdd(host, decoded))
            {
                decoded.Dispose();
                return;
            }

            IconsUpdated?.Invoke();
        }
        catch
        {
            // Offline or blocked host falls back to built-in monogram/brand glyph
        }
        finally
        {
            _inFlight.TryRemove(host, out _);
        }
    }

    private static bool TryLoadCachedFaviconFromDisk(string host, out SKImage? image)
    {
        image = null;
        try
        {
            string path = GetDiskCachePath(host);
            if (!File.Exists(path)) return false;

            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length < 64) return false;

            using var data = SKData.CreateCopy(bytes);
            image = SKImage.FromEncodedData(data);
            return image is not null;
        }
        catch
        {
            return false;
        }
    }

    private static string GetDiskCachePath(string host)
    {
        string safe = string.Concat(host.Select(ch => char.IsLetterOrDigit(ch) || ch == '.' || ch == '-' ? ch : '_'));
        return Path.Combine(FaviconCacheDir, safe + ".png");
    }

    public static string? NormalizeHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        string trimmed = url.Trim();
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "https://" + trimmed;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) && !string.IsNullOrWhiteSpace(uri.Host)
            ? uri.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant()
            : null;
    }

    public IReadOnlySet<string> GetOpenHostsSnapshot()
    {
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _drawerWindows)
        {
            if (!kv.Value.IsClosed) active.Add(kv.Key);
        }
        foreach (var kv in _fallbackSiteHwnds)
        {
            if (kv.Value != 0 && IsWindow(kv.Value)) active.Add(kv.Key);
        }
        return active;
    }

    public IReadOnlyList<(int Left, int Top, int Right, int Bottom)> GetVisibleDrawerBounds()
    {
        var bounds = new List<(int, int, int, int)>();
        foreach (WebDrawerPopupWindow win in _drawerWindows.Values)
        {
            if (!win.IsClosed && win.IsVisible && win.Hwnd != 0 && TryGetExtendedBounds(win.Hwnd, out RECT r))
            {
                bounds.Add((r.Left, r.Top, r.Right, r.Bottom));
            }
        }
        foreach (nint hwnd in _fallbackSiteHwnds.Values)
        {
            if (hwnd != 0 && IsWindow(hwnd) && IsWindowVisible(hwnd) && TryGetExtendedBounds(hwnd, out RECT r))
            {
                bounds.Add((r.Left, r.Top, r.Right, r.Bottom));
            }
        }
        return bounds;
    }

    public void CloseSiteIfOpen(string url)
    {
        string? siteKey = BuildSiteKey(url);
        if (string.IsNullOrEmpty(siteKey)) return;
        if (_drawerWindows.Remove(siteKey, out WebDrawerPopupWindow? win) && !win.IsClosed)
        {
            win.ForceClose();
            DrawerStateChanged?.Invoke();
        }
    }

    private static string BuildSiteKey(string url) =>
        NormalizeHost(url) ?? url.Trim().ToLowerInvariant();

    public void OpenSite(string url, DisplayMonitorInfo? monitor = null, string? titleHint = null, string? accentHex = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(url)) return;
        if (!_dispatcher.CheckAccess())
        {
            _ = _dispatcher.BeginInvoke(() => OpenSite(url, monitor, titleHint, accentHex));
            return;
        }
        string normalized = url.Trim();
        if (!normalized.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !normalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            normalized = "https://" + normalized;
        }

        string siteKey = BuildSiteKey(normalized);
        DisplayMonitorInfo target = monitor ?? MonitorService.GetTargetMonitor(null);

        // 1. Single instance check across Notch WebView2 drawer windows (open OR minimized-in-notch)
        if (_drawerWindows.TryGetValue(siteKey, out WebDrawerPopupWindow? existing))
        {
            if (!existing.IsClosed)
            {
                existing.RestoreAndFocus(target);
                DrawerStateChanged?.Invoke();
                return;
            }
            _drawerWindows.Remove(siteKey);
        }

        // 2. Fallback --app single-instance check if WebView2 runtime was unavailable
        if (_fallbackSiteHwnds.TryGetValue(siteKey, out nint fallbackHwnd))
        {
            if (fallbackHwnd != 0 && IsWindow(fallbackHwnd))
            {
                ShowWindow(fallbackHwnd, 5); // SW_SHOW
                ShowWindow(fallbackHwnd, 9); // SW_RESTORE
                SetForegroundWindow(fallbackHwnd);
                DrawerStateChanged?.Invoke();
                return;
            }
            _fallbackSiteHwnds.Remove(siteKey);
        }

        if (!_webViewUnavailable && TryCheckWebView2Available())
        {
            try
            {
                string initialTitle = !string.IsNullOrWhiteSpace(titleHint) ? titleHint : (NormalizeHost(normalized) ?? normalized);
                string? diskFavicon = File.Exists(GetDiskCachePath(siteKey)) ? GetDiskCachePath(siteKey) : null;
                var popup = new WebDrawerPopupWindow(
                    normalized,
                    initialTitle,
                    siteKey,
                    diskFavicon,
                    target,
                    GetOrCreateWebViewEnvironmentAsync,
                    onClosed: () =>
                    {
                        _drawerWindows.Remove(siteKey);
                        DrawerStateChanged?.Invoke();
                    },
                    onVisibilityChanged: () => DrawerStateChanged?.Invoke());
                _drawerWindows[siteKey] = popup;
                popup.Show();
                popup.Activate();
                DrawerStateChanged?.Invoke();
                return;
            }
            catch (Exception ex)
            {
                AppLog.Write("WebView2 drawer fallback", ex);
                _webViewUnavailable = true;
                _drawerWindows.Remove(siteKey);
            }
        }

        OpenFallbackAppMode(normalized, siteKey, target);
    }

    private static bool TryCheckWebView2Available()
    {
        try
        {
            string ver = CoreWebView2Environment.GetAvailableBrowserVersionString();
            return !string.IsNullOrWhiteSpace(ver);
        }
        catch
        {
            return false;
        }
    }

    private Task<CoreWebView2Environment?> GetOrCreateWebViewEnvironmentAsync()
    {
        if (_sharedWebEnv is not null) return Task.FromResult<CoreWebView2Environment?>(_sharedWebEnv);
        _sharedWebEnvTask ??= CreateWebViewEnvironmentInternalAsync();
        return _sharedWebEnvTask;
    }

    private async Task<CoreWebView2Environment?> CreateWebViewEnvironmentInternalAsync()
    {
        try
        {
            Directory.CreateDirectory(WebViewUserDataDir);
            _sharedWebEnv = await CoreWebView2Environment.CreateAsync(null, WebViewUserDataDir);
            return _sharedWebEnv;
        }
        catch (Exception ex)
        {
            AppLog.Write("WebView2 environment init", ex);
            _webViewUnavailable = true;
            return null;
        }
    }

    private void OpenFallbackAppMode(string normalized, string siteKey, DisplayMonitorInfo target)
    {
        try
        {
            string? browserExe = FindAppModeBrowser();
            if (!string.IsNullOrEmpty(browserExe))
            {
                EnsureMinimizeHook();
                HashSet<nint> existingWindows = SnapshotVisibleBrowserWindows();
                int initW = (int)MathF.Round(396f * target.DpiScale);
                int initH = (int)MathF.Round(660f * target.DpiScale);
                var psi = new ProcessStartInfo(browserExe)
                {
                    UseShellExecute = false
                };
                psi.ArgumentList.Add($"--app={normalized}");
                psi.ArgumentList.Add($"--window-size={initW},{initH}");
                Process.Start(psi);
                _ = EnforceCompactDrawerSizeAndTrackAsync(siteKey, existingWindows, target);
                return;
            }

            Process.Start(new ProcessStartInfo(normalized) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Write("Open web drawer site", ex);
        }
    }

    private void EnsureMinimizeHook()
    {
        if (_minimizeHook != 0) return;
        _minimizeHook = SetWinEventHook(0x0016, 0x0016, 0, _minimizeProc, 0, 0, 0); // EVENT_SYSTEM_MINIMIZESTART
    }

    private void OnFallbackWinEvent(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (_disposed || hwnd == 0 || idObject != 0 || idChild != 0) return;
        foreach (var kv in _fallbackSiteHwnds)
        {
            if (kv.Value == hwnd)
            {
                // Hide minimized fallback drawer window off the Windows taskbar cleanly
                ShowWindow(hwnd, 0); // SW_HIDE
                DrawerStateChanged?.Invoke();
                break;
            }
        }
    }

    private async Task EnforceCompactDrawerSizeAndTrackAsync(string siteKey, HashSet<nint> existingWindows, DisplayMonitorInfo target)
    {
        try
        {
            nint newHwnd = 0;
            for (int attempt = 0; attempt < 54; attempt++)
            {
                await Task.Delay(75).ConfigureAwait(false);
                nint found = FindNewVisibleBrowserWindow(existingWindows);
                if (found != 0)
                {
                    newHwnd = found;
                    break;
                }
            }
            if (newHwnd == 0) return;

            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                _fallbackSiteHwnds[siteKey] = newHwnd;
                DrawerStateChanged?.Invoke();
            });

            // Allow Chromium 1-2 frames to apply persisted window bounds, then enforce compact mobile drawer geometry
            await Task.Delay(110).ConfigureAwait(false);
            ApplyCompactDrawerBounds(newHwnd, target);

            // Re-verify 150ms later in case Edge/Chrome snapped back after initial navigation
            await Task.Delay(150).ConfigureAwait(false);
            if (GetWindowRect(newHwnd, out RECT current))
            {
                int expectedMaxW = (int)MathF.Round(420f * Math.Max(1f, target.DpiScale)) + 24;
                if ((current.Right - current.Left) > expectedMaxW || IsZoomed(newHwnd))
                {
                    ApplyCompactDrawerBounds(newHwnd, target);
                }
            }
        }
        catch
        {
        }
    }

    private static Color ParseMediaColor(string? hex, Color fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex) && ColorConverter.ConvertFromString(hex) is Color c) return c;
        }
        catch { }
        return fallback;
    }

    private static bool TryGetExtendedBounds(nint hwnd, out RECT rect)
    {
        if (DwmGetWindowAttributeRect(hwnd, 9, out rect, Marshal.SizeOf<RECT>()) == 0 &&
            rect.Right > rect.Left && rect.Bottom > rect.Top)
        {
            return true;
        }
        return GetWindowRect(hwnd, out rect);
    }

    private static void ApplyCompactDrawerBounds(nint hwnd, DisplayMonitorInfo target)
    {
        if (hwnd == 0 || !IsWindow(hwnd)) return;
        if (IsZoomed(hwnd)) ShowWindow(hwnd, 9); // SW_RESTORE

        float dpi = Math.Max(1f, target.DpiScale);
        var (workLeft, workTop, workRight, workBottom) = GetWorkAreaRect(target);
        int workW = Math.Max(320, workRight - workLeft);
        int workH = Math.Max(420, workBottom - workTop);

        // +14px width / +7px height compensates for Windows 11 invisible DWM resize borders so visible size matches ~392x660 DIPs
        int wPx = Math.Min(workW - 16, (int)MathF.Round(392f * dpi) + 14);
        int topPx = Math.Max(workTop + 8, target.Top + (int)MathF.Round(56f * dpi));
        int maxH = Math.Max(360, workBottom - topPx - 12);
        int hPx = Math.Min(Math.Min(workH - 16, maxH), (int)MathF.Round(660f * dpi) + 7);
        int xPx = Math.Clamp(target.Left + (target.Width - wPx) / 2, workLeft + 8, Math.Max(workLeft + 8, workRight - wPx - 8));

        SetWindowPos(hwnd, 0, xPx, topPx, wPx, hPx, 0x0004 | 0x0010); // SWP_NOZORDER | SWP_NOACTIVATE
    }

    private static (int Left, int Top, int Right, int Bottom) GetWorkAreaRect(DisplayMonitorInfo target)
    {
        nint hMon = MonitorFromPoint(new POINT { X = target.Left + target.Width / 2, Y = target.Top + target.Height / 2 }, 1);
        var mi = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        if (hMon != 0 && GetMonitorInfo(hMon, ref mi))
        {
            return (mi.Work.Left, mi.Work.Top, mi.Work.Right, mi.Work.Bottom);
        }
        return (target.Left, target.Top, target.Right, target.Bottom);
    }

    private static HashSet<nint> SnapshotVisibleBrowserWindows()
    {
        var set = new HashSet<nint>();
        EnumWindows((hwnd, _) =>
        {
            if (IsChromeWidgetWindow(hwnd)) set.Add(hwnd);
            return true;
        }, 0);
        return set;
    }

    private static nint FindNewVisibleBrowserWindow(HashSet<nint> existing)
    {
        nint found = 0;
        EnumWindows((hwnd, _) =>
        {
            if (!existing.Contains(hwnd) && IsChromeWidgetWindow(hwnd) && GetWindowTextLength(hwnd) > 0)
            {
                found = hwnd;
                return false;
            }
            return true;
        }, 0);
        return found;
    }

    private static bool IsChromeWidgetWindow(nint hwnd)
    {
        if (!IsWindowVisible(hwnd)) return false;
        var sb = new StringBuilder(64);
        if (GetClassName(hwnd, sb, sb.Capacity) <= 0) return false;
        return string.Equals(sb.ToString(), "Chrome_WidgetWin_1", StringComparison.Ordinal);
    }

    public WebBookmarkConfig? PromptAddSite()
    {
        WebBookmarkConfig? result = null;
        string selectedHex = "#FFD97706";

        var dlg = new Window
        {
            Title = "Add a site",
            Width = 388,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false
        };

        var outerBorder = new Border
        {
            Margin = new Thickness(12),
            CornerRadius = new CornerRadius(15),
            Background = new SolidColorBrush(Color.FromRgb(16, 17, 22)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 20,
                ShadowDepth = 6,
                Opacity = 0.58
            }
        };

        var root = new StackPanel();

        // Frameless draggable header bar matching NotchPixel's .isl-settings card
        var header = new Border
        {
            Padding = new Thickness(16, 12, 10, 11),
            BorderBrush = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Background = Brushes.Transparent,
            Cursor = Cursors.Arrow
        };
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try { dlg.DragMove(); } catch { }
            }
        };

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headerBadge = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(Color.FromRgb(36, 40, 52)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "🌐",
                FontSize = 12.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetColumn(headerBadge, 0);

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = "Add pinned site",
            FontFamily = new FontFamily("Segoe UI Semibold"),
            FontSize = 13.5,
            Foreground = new SolidColorBrush(Color.FromRgb(244, 244, 246))
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = "Opens signed in, one click from your notch",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 152, 165)),
            Margin = new Thickness(0, 1, 0, 0)
        });
        Grid.SetColumn(titleStack, 1);

        var closeBtn = CreateDarkIconCloseButton(() =>
        {
            dlg.DialogResult = false;
            dlg.Close();
        });
        Grid.SetColumn(closeBtn, 2);

        headerGrid.Children.Add(headerBadge);
        headerGrid.Children.Add(titleStack);
        headerGrid.Children.Add(closeBtn);
        header.Child = headerGrid;
        root.Children.Add(header);

        // Form body
        var body = new StackPanel { Margin = new Thickness(16, 13, 16, 15) };

        body.Children.Add(new TextBlock
        {
            Text = "QUICK PICK",
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(125, 128, 140)),
            Margin = new Thickness(0, 0, 0, 6)
        });

        var quickRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        (string Name, string Url, string Hex)[] presets =
        [
            ("Claude", "https://claude.ai", "#FFD97706"),
            ("ChatGPT", "https://chatgpt.com", "#FF10A37F"),
            ("GitHub", "https://github.com", "#FF64748B"),
            ("Perplexity", "https://perplexity.ai", "#FF20B2AA"),
            ("Notion", "https://notion.so", "#FF94A3B8"),
            ("Reddit", "https://reddit.com", "#FFFF4500")
        ];

        var titleBox = CreateDarkTextBox("Claude");
        var urlBox = CreateDarkTextBox("https://claude.ai");

        var swatchBorders = new List<(string Hex, Border Border)>();
        void SelectColor(string hex)
        {
            selectedHex = hex;
            foreach (var (h, b) in swatchBorders)
            {
                bool active = string.Equals(h, hex, StringComparison.OrdinalIgnoreCase);
                b.BorderBrush = new SolidColorBrush(active ? Color.FromRgb(239, 237, 232) : Color.FromArgb(40, 255, 255, 255));
                b.BorderThickness = new Thickness(active ? 2 : 1);
            }
        }

        foreach (var preset in presets)
        {
            var chip = new Button
            {
                Content = preset.Name,
                Margin = new Thickness(0, 0, 6, 5),
                Style = BuildPillButtonStyle(
                    Color.FromRgb(30, 32, 41),
                    Color.FromRgb(42, 45, 58),
                    Color.FromRgb(220, 223, 232),
                    fontSize: 11.5,
                    padH: 10,
                    padV: 4,
                    radius: 11)
            };
            chip.Click += (_, _) =>
            {
                titleBox.Text = preset.Name;
                urlBox.Text = preset.Url;
                SelectColor(preset.Hex);
            };
            quickRow.Children.Add(chip);
        }
        body.Children.Add(quickRow);

        body.Children.Add(CreateFieldLabel("Site name"));
        body.Children.Add(WrapDarkInput(titleBox, new Thickness(0, 0, 0, 10)));

        body.Children.Add(CreateFieldLabel("URL"));
        body.Children.Add(WrapDarkInput(urlBox, new Thickness(0, 0, 0, 12)));

        // Accent swatch selector
        var colorRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 14)
        };
        colorRow.Children.Add(new TextBlock
        {
            Text = "Tint",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(165, 168, 180)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        });

        string[] accentHexes = ["#FFD97706", "#FF38BDF8", "#FF10A37F", "#FFEF4444", "#FFA855F7", "#FFEC4899", "#FF64748B"];
        foreach (string hex in accentHexes)
        {
            SKColor sk = NotchConfig.ParseColor(hex, SKColors.SkyBlue);
            var dot = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(Color.FromRgb(sk.Red, sk.Green, sk.Blue)),
                Margin = new Thickness(0, 0, 7, 0),
                Cursor = Cursors.Hand
            };
            dot.MouseLeftButtonUp += (_, _) => SelectColor(hex);
            swatchBorders.Add((hex, dot));
            colorRow.Children.Add(dot);
        }
        SelectColor(selectedHex);
        body.Children.Add(colorRow);

        // Footer buttons
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var cancelBtn = new Button
        {
            Content = "Cancel",
            IsCancel = true,
            Margin = new Thickness(0, 0, 8, 0),
            Style = BuildPillButtonStyle(
                Color.FromRgb(30, 32, 41),
                Color.FromRgb(42, 45, 58),
                Color.FromRgb(212, 215, 224),
                fontSize: 12.5,
                padH: 15,
                padV: 7,
                radius: 15)
        };
        cancelBtn.Click += (_, _) =>
        {
            dlg.DialogResult = false;
            dlg.Close();
        };

        var addBtn = new Button
        {
            Content = "Add site",
            IsDefault = true,
            FontWeight = FontWeights.SemiBold,
            Style = BuildPillButtonStyle(
                Color.FromRgb(239, 237, 232),
                Color.FromRgb(255, 255, 255),
                Color.FromRgb(12, 12, 14),
                fontSize: 12.5,
                padH: 18,
                padV: 7,
                radius: 15)
        };
        addBtn.Click += (_, _) =>
        {
            string t = titleBox.Text.Trim();
            string u = urlBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(u))
            {
                if (!u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    u = "https://" + u;
                }
                if (string.IsNullOrWhiteSpace(t))
                {
                    t = NormalizeHost(u) ?? "Site";
                }
                result = new WebBookmarkConfig(t, u, selectedHex);
                dlg.DialogResult = true;
            }
            dlg.Close();
        };

        footer.Children.Add(cancelBtn);
        footer.Children.Add(addBtn);
        body.Children.Add(footer);

        root.Children.Add(body);
        outerBorder.Child = root;
        dlg.Content = outerBorder;
        dlg.Loaded += (_, _) =>
        {
            titleBox.Focus();
            titleBox.SelectAll();
        };
        dlg.ShowDialog();
        return result;
    }

    private static TextBlock CreateFieldLabel(string text) => new()
    {
        Text = text,
        FontSize = 11.5,
        FontWeight = FontWeights.Medium,
        Foreground = new SolidColorBrush(Color.FromRgb(185, 188, 198)),
        Margin = new Thickness(0, 0, 0, 5)
    };

    private static TextBox CreateDarkTextBox(string initialText) => new()
    {
        Text = initialText,
        Background = Brushes.Transparent,
        BorderThickness = new Thickness(0),
        Foreground = new SolidColorBrush(Color.FromRgb(244, 245, 247)),
        CaretBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
        SelectionBrush = new SolidColorBrush(Color.FromArgb(110, 56, 189, 248)),
        FontSize = 13,
        Padding = new Thickness(10, 7, 10, 7)
    };

    private static Border WrapDarkInput(TextBox inner, Thickness margin)
    {
        var box = new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.FromRgb(25, 27, 35)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Margin = margin,
            Child = inner
        };
        inner.GotKeyboardFocus += (_, _) => box.BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248));
        inner.LostKeyboardFocus += (_, _) => box.BorderBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
        return box;
    }

    private static Button CreateDarkIconCloseButton(Action onClick)
    {
        var btn = new Button
        {
            Content = "✕",
            Width = 26,
            Height = 26,
            VerticalAlignment = VerticalAlignment.Center,
            Style = BuildPillButtonStyle(
                Colors.Transparent,
                Color.FromArgb(24, 255, 255, 255),
                Color.FromRgb(180, 184, 196),
                fontSize: 12,
                padH: 0,
                padV: 0,
                radius: 7)
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Style BuildPillButtonStyle(Color normalBg, Color hoverBg, Color fg, double fontSize, double padH, double padV, double radius)
    {
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.ForegroundProperty, new SolidColorBrush(fg)));
        style.Setters.Add(new Setter(Control.FontSizeProperty, fontSize));
        style.Setters.Add(new Setter(Control.CursorProperty, Cursors.Hand));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(padH, padV, padH, padV)));

        var template = new ControlTemplate(typeof(Button));
        var borderFactory = new FrameworkElementFactory(typeof(Border), "bd");
        borderFactory.SetValue(Border.BackgroundProperty, new SolidColorBrush(normalBg));
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        borderFactory.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var presenterFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        presenterFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenterFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(presenterFactory);
        template.VisualTree = borderFactory;

        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(hoverBg), "bd"));
        template.Triggers.Add(hoverTrigger);

        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
    }

    private static string? FindAppModeBrowser()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BraveSoftware", "Brave-Browser", "Application", "brave.exe")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_minimizeHook != 0)
        {
            UnhookWinEvent(_minimizeHook);
            _minimizeHook = 0;
        }
        foreach (WebDrawerPopupWindow win in _drawerWindows.Values.ToArray())
        {
            win.ForceClose();
        }
        _drawerWindows.Clear();
        _fallbackSiteHwnds.Clear();
        foreach (SKImage img in _iconCache.Values)
        {
            img.Dispose();
        }
        _iconCache.Clear();
    }

    private sealed class WebDrawerPopupWindow : Window
    {
        private readonly string _url;
        private readonly string _host;
        private readonly Func<Task<CoreWebView2Environment?>> _envFactory;
        private readonly Action _onClosed;
        private readonly Action _onVisibilityChanged;
        private readonly WebView2 _webView;
        private readonly TextBlock _titleBlock;
        private readonly ContentControl _faviconHost;
        private bool _forceClosing;

        public bool IsClosed { get; private set; }
        public nint Hwnd { get; private set; }

        public WebDrawerPopupWindow(
            string url,
            string initialTitle,
            string host,
            string? initialFaviconPath,
            DisplayMonitorInfo monitor,
            Func<Task<CoreWebView2Environment?>> envFactory,
            Action onClosed,
            Action onVisibilityChanged)
        {
            _url = url;
            _host = host;
            _envFactory = envFactory;
            _onClosed = onClosed;
            _onVisibilityChanged = onVisibilityChanged;

            double dipScale = Math.Max(1.0, monitor.DpiScale);
            double monLeftDip = monitor.Left / dipScale;
            double monTopDip = monitor.Top / dipScale;
            double monWidthDip = monitor.Width / dipScale;
            double monHeightDip = monitor.Height / dipScale;

            Title = initialTitle;
            Width = 406;
            Height = Math.Clamp(monHeightDip - 96, 460, 680);
            MinWidth = 340;
            MinHeight = 420;
            Left = monLeftDip + Math.Max(12, (monWidthDip - Width) / 2.0);
            Top = monTopDip + 56;
            WindowStartupLocation = WindowStartupLocation.Manual;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = false;
            ResizeMode = ResizeMode.CanResize;
            ShowInTaskbar = false;
            Background = new SolidColorBrush(Color.FromRgb(15, 17, 23));

            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 36,
                ResizeBorderThickness = new Thickness(5),
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(14),
                UseAeroCaptionButtons = false
            });

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var header = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(18, 20, 25)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(22, 255, 255, 255)),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(10, 0, 8, 0)
            };
            var hdrGrid = new Grid();
            hdrGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            hdrGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var leftInfo = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = url
            };
            _faviconHost = new ContentControl
            {
                Width = 16,
                Height = 16,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Content = CreateFallbackGlobeGlyph()
            };
            if (!string.IsNullOrWhiteSpace(initialFaviconPath))
            {
                try
                {
                    SetFaviconBytes(File.ReadAllBytes(initialFaviconPath));
                }
                catch { }
            }
            var faviconPlate = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromArgb(15, 255, 255, 255)),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = _faviconHost
            };
            leftInfo.Children.Add(faviconPlate);
            _titleBlock = new TextBlock
            {
                Text = initialTitle,
                Foreground = new SolidColorBrush(Color.FromArgb(240, 244, 244, 245)),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 192
            };
            leftInfo.Children.Add(_titleBlock);
            Grid.SetColumn(leftInfo, 0);
            hdrGrid.Children.Add(leftInfo);

            var controls = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            controls.Children.Add(MakeChromeBtn("M10 3.5 L5.5 8 L10 12.5", "Back", () =>
            {
                if (_webView?.CoreWebView2?.CanGoBack == true) _webView.CoreWebView2.GoBack();
            }));
            controls.Children.Add(MakeChromeBtn("M13 8 A5 5 0 1 1 11.4 4.3 M12.8 2.6 V5.2 H10.2", "Reload", () =>
            {
                _webView?.CoreWebView2?.Reload();
            }));
            controls.Children.Add(MakeChromeBtn("M9.5 3.5 H12.5 V6.5 M12.2 3.8 L7 9 M6.5 4.5 H4.8 A1.3 1.3 0 0 0 3.5 5.8 V11.2 A1.3 1.3 0 0 0 4.8 12.5 H10.2 A1.3 1.3 0 0 0 11.5 11.2 V9.5", "Open in browser", () =>
            {
                try
                {
                    string candidate = _webView?.Source?.ToString() ?? _url;
                    if (Uri.TryCreate(candidate, UriKind.Absolute, out Uri? safeUri) &&
                        (safeUri.Scheme == Uri.UriSchemeHttp || safeUri.Scheme == Uri.UriSchemeHttps))
                    {
                        Process.Start(new ProcessStartInfo(safeUri.AbsoluteUri) { UseShellExecute = true });
                    }
                }
                catch { }
            }));
            controls.Children.Add(new Border
            {
                Width = 1,
                Height = 12,
                Margin = new Thickness(4, 0, 4, 0),
                Background = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
                VerticalAlignment = VerticalAlignment.Center
            });
            controls.Children.Add(MakeChromeBtn("M3.5 8 H12.5", "Minimize to notch", MinimizeToNotch));
            controls.Children.Add(MakeChromeBtn("M4.2 4.2 H11.8 V11.8 H4.2 Z", "Maximize / Restore", () =>
            {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            }));
            controls.Children.Add(MakeChromeBtn("M4.3 4.3 L11.7 11.7 M11.7 4.3 L4.3 11.7", "Close", () =>
            {
                _forceClosing = true;
                Close();
            }, isClose: true));
            Grid.SetColumn(controls, 1);
            hdrGrid.Children.Add(controls);

            header.Child = hdrGrid;
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            _webView = new WebView2
            {
                DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 15, 17, 23)
            };
            Grid.SetRow(_webView, 1);
            root.Children.Add(_webView);

            Content = root;

            SourceInitialized += (_, _) =>
            {
                Hwnd = new WindowInteropHelper(this).Handle;
                if (Hwnd != 0)
                {
                    nint ex = GetWindowLongPtr(Hwnd, -20); // GWL_EXSTYLE
                    ex = (ex | 0x00000080) & ~new nint(0x00040000); // +WS_EX_TOOLWINDOW, -WS_EX_APPWINDOW (never appears in taskbar/Alt+Tab)
                    SetWindowLongPtr(Hwnd, -20, ex);
                    int dark = 1;
                    DwmSetWindowAttributeInt(Hwnd, 20, ref dark, sizeof(int));
                    int round = 2; // DWMWCP_ROUND
                    DwmSetWindowAttributeInt(Hwnd, 33, ref round, sizeof(int));
                }
            };

            StateChanged += (_, _) =>
            {
                if (WindowState == WindowState.Minimized && !_forceClosing && !IsClosed)
                {
                    WindowState = WindowState.Normal;
                    Hide();
                    _onVisibilityChanged();
                }
            };

            Closing += (_, e) =>
            {
                if (!_forceClosing)
                {
                    // Treat Alt+F4/close only when explicit X or ForceClose, else allow normal close cleanly
                }
            };

            Closed += (_, _) =>
            {
                IsClosed = true;
                try { _webView.Dispose(); } catch { }
                _onClosed();
            };

            Loaded += async (_, _) => await InitializeAsync();
        }

        private async Task InitializeAsync()
        {
            try
            {
                CoreWebView2Environment? env = await _envFactory();
                if (IsClosed) return;
                if (env is not null)
                    await _webView.EnsureCoreWebView2Async(env);
                else
                    await _webView.EnsureCoreWebView2Async();

                if (IsClosed || _webView.CoreWebView2 is null) return;
                _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
#if !DEBUG
                _webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
#endif
                _webView.CoreWebView2.FaviconChanged += (_, _) => _ = RefreshFaviconAsync();
                _webView.CoreWebView2.NavigationCompleted += (_, _) => _ = RefreshFaviconAsync();
                _webView.CoreWebView2.DocumentTitleChanged += (_, _) =>
                {
                    string docTitle = _webView.CoreWebView2?.DocumentTitle ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(docTitle))
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            Title = docTitle;
                            _titleBlock.Text = docTitle;
                        });
                    }
                };
                _webView.CoreWebView2.NewWindowRequested += (_, e) =>
                {
                    // Allow OAuth/SSO login popups cleanly, keep normal site links inside single drawer window
                    bool isAuthPopup = e.Uri.Contains("accounts.google.", StringComparison.OrdinalIgnoreCase) ||
                                       e.Uri.Contains("login.microsoftonline.", StringComparison.OrdinalIgnoreCase) ||
                                       e.Uri.Contains("github.com/login", StringComparison.OrdinalIgnoreCase) ||
                                       e.Uri.Contains("appleid.apple.com", StringComparison.OrdinalIgnoreCase) ||
                                       e.Uri.Contains("discord.com/oauth2", StringComparison.OrdinalIgnoreCase);
                    if (!isAuthPopup && !string.IsNullOrWhiteSpace(e.Uri))
                    {
                        e.Handled = true;
                        _webView.CoreWebView2.Navigate(e.Uri);
                    }
                };
                _webView.Source = new Uri(_url);
            }
            catch (Exception ex)
            {
                const int EAbort = unchecked((int)0x80004004);
                if (IsClosed ||
                    ex is OperationCanceledException ||
                    ex is ObjectDisposedException ||
                    (ex is System.Runtime.InteropServices.COMException comEx && comEx.HResult == EAbort))
                {
                    return;
                }
                AppLog.Write("WebDrawer WebView2 init", ex);
            }
        }

        public void MinimizeToNotch()
        {
            if (IsClosed) return;
            Hide();
            _onVisibilityChanged();
        }

        public void RestoreAndFocus(DisplayMonitorInfo target)
        {
            if (IsClosed) return;
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Focus();
        }

        public void ForceClose()
        {
            if (IsClosed) return;
            _forceClosing = true;
            try { Close(); } catch { }
        }

        private async Task RefreshFaviconAsync()
        {
            try
            {
                if (IsClosed || _webView.CoreWebView2 is null) return;
                using Stream stream = await _webView.CoreWebView2.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
                if (stream is null || stream.Length < 16) return;
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms);
                byte[] bytes = ms.ToArray();
                _ = Dispatcher.BeginInvoke(() => SetFaviconBytes(bytes));
            }
            catch { }
        }

        private void SetFaviconBytes(byte[] bytes)
        {
            if (IsClosed || bytes.Length < 16) return;
            try
            {
                var bmp = new BitmapImage();
                using (var ms = new MemoryStream(bytes))
                {
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms;
                    bmp.DecodePixelWidth = 32;
                    bmp.EndInit();
                    bmp.Freeze();
                }
                _faviconHost.Content = new Image
                {
                    Source = bmp,
                    Width = 15,
                    Height = 15,
                    Stretch = Stretch.Uniform
                };
            }
            catch { }
        }

        private static UIElement CreateFallbackGlobeGlyph() => new System.Windows.Shapes.Path
        {
            Width = 13,
            Height = 13,
            Stretch = Stretch.Uniform,
            Stroke = new SolidColorBrush(Color.FromRgb(145, 152, 168)),
            StrokeThickness = 1.45,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Data = Geometry.Parse("M8 1.5 A6.5 6.5 0 1 0 8 14.5 A6.5 6.5 0 1 0 8 1.5 M1.8 8 H14.2 M8 1.7 C9.8 3.6 10.6 5.7 10.6 8 C10.6 10.3 9.8 12.4 8 14.3 C6.2 12.4 5.4 10.3 5.4 8 C5.4 5.7 6.2 3.6 8 1.7")
        };

        private static Button MakeChromeBtn(string pathData, string tooltip, Action onClick, bool isClose = false)
        {
            var iconPath = new System.Windows.Shapes.Path
            {
                Width = 12,
                Height = 12,
                Stretch = Stretch.Uniform,
                StrokeThickness = 1.5,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Data = Geometry.Parse(pathData)
            };
            iconPath.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new System.Windows.Data.Binding("Foreground")
            {
                RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1)
            });

            var btn = new Button
            {
                Content = iconPath,
                ToolTip = tooltip,
                Width = 24,
                Height = 24,
                Margin = new Thickness(1, 0, 1, 0),
                Style = BuildPillButtonStyle(
                    Colors.Transparent,
                    isClose ? Color.FromArgb(205, 220, 38, 38) : Color.FromArgb(24, 255, 255, 255),
                    Color.FromRgb(186, 192, 206),
                    fontSize: 12,
                    padH: 0,
                    padV: 0,
                    radius: 6)
            };
            WindowChrome.SetIsHitTestVisibleInChrome(btn, true);
            btn.Click += (_, _) => onClick();
            return btn;
        }
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void WinEventProc(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int Size; public RECT Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder sb, int maxCount);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(POINT pt, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(nint hMonitor, ref MONITORINFO lpmi);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtr(nint hwnd, int nIndex);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtr(nint hwnd, int nIndex, nint dwNewLong);
    [DllImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute")] private static extern int DwmSetWindowAttributeInt(nint hwnd, uint attr, ref int val, int size);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetWindowAttributeRect(nint hwnd, uint attr, out RECT val, int size);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint hmod, WinEventProc proc, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
}
