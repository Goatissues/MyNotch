using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using SkiaSharp;

namespace MyNotch.Services;

/// <summary>
/// Handles Windows Search / Start Menu app registration, multi-resolution Pixel-M icon
/// generation, Windows Installed Apps (Apps &amp; Features) uninstall registration,
/// What's New version tracking, and native Win11 dark rounded window chrome.
/// </summary>
public static class AppRegistrationService
{
    public const string AppDisplayName = "MyNotch";
    public const string FallbackVersion = "1.0.0";
    private const string UninstallRegSubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\MyNotch";

    public static string LocalDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyNotch");

    public static string AppIconPath => Path.Combine(LocalDataDir, "mynotch.ico");
    private static string LastVersionPath => Path.Combine(LocalDataDir, "last_version.txt");

    public static string StartMenuShortcutPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            "MyNotch.lnk");

    public static string DesktopShortcutPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "MyNotch.lnk");

    public static string GetCurrentVersion()
    {
        try
        {
            var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
            var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(infoVer))
            {
                int plus = infoVer.IndexOf('+');
                string clean = plus > 0 ? infoVer[..plus] : infoVer;
                return clean;
            }

            Version? ver = asm.GetName().Version;
            if (ver is not null && (ver.Major != 1 || ver.Minor != 0 || ver.Build != 0))
            {
                return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
            }
        }
        catch
        {
        }

        return FallbackVersion;
    }

    public static bool ShouldShowWhatsNew()
    {
        try
        {
            if (!File.Exists(LastVersionPath))
            {
                return true;
            }

            string seen = File.ReadAllText(LastVersionPath).Trim();
            return !string.Equals(seen, GetCurrentVersion(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static void MarkCurrentVersionSeen()
    {
        try
        {
            Directory.CreateDirectory(LocalDataDir);
            File.WriteAllText(LastVersionPath, GetCurrentVersion());
        }
        catch
        {
        }
    }

    /// <summary>
    /// Ensures the multi-resolution Pixel-M icon, Windows Start Menu / Search shortcut,
    /// and Windows Settings -> Installed Apps uninstall entry are registered and pointing
    /// to the current executable path.
    /// </summary>
    public static void EnsureRegistered(bool createStartMenuShortcut = true, bool createDesktopShortcut = false)
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                return;
            }

            // Skip registering dotnet.exe when launched via `dotnet run`
            if (string.Equals(Path.GetFileName(exePath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string iconPath = EnsureAppIconFile();

            if (createStartMenuShortcut)
            {
                CreateShortcut(
                    StartMenuShortcutPath,
                    exePath,
                    arguments: string.Empty,
                    description: "MyNotch — Dynamic Island & Floating Glass Taskbar",
                    iconPath: iconPath);
            }

            if (createDesktopShortcut)
            {
                CreateShortcut(
                    DesktopShortcutPath,
                    exePath,
                    arguments: string.Empty,
                    description: "MyNotch — Dynamic Island & Floating Glass Taskbar",
                    iconPath: iconPath);
            }

            RegisterUninstallEntry(exePath, iconPath);
        }
        catch (Exception ex)
        {
            AppLog.Write("AppRegistrationService.EnsureRegistered failed", ex);
        }
    }

    public static void SetStartMenuShortcut(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                TryDeleteFile(StartMenuShortcutPath);
                return;
            }

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                return;
            }

            string iconPath = EnsureAppIconFile();
            CreateShortcut(
                StartMenuShortcutPath,
                exePath,
                arguments: string.Empty,
                description: "MyNotch — Dynamic Island & Floating Glass Taskbar",
                iconPath: iconPath);
        }
        catch
        {
        }
    }

    public static void SetDesktopShortcut(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                TryDeleteFile(DesktopShortcutPath);
                return;
            }

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                return;
            }

            string iconPath = EnsureAppIconFile();
            CreateShortcut(
                DesktopShortcutPath,
                exePath,
                arguments: string.Empty,
                description: "MyNotch — Dynamic Island & Floating Glass Taskbar",
                iconPath: iconPath);
        }
        catch
        {
        }
    }

    private static void RegisterUninstallEntry(string exePath, string iconPath)
    {
        using RegistryKey? key = Registry.CurrentUser.CreateSubKey(UninstallRegSubKey, writable: true);
        if (key is null)
        {
            return;
        }

        string version = GetCurrentVersion();
        string installDir = Path.GetDirectoryName(exePath) ?? string.Empty;
        int estimatedKb = 0;
        try
        {
            estimatedKb = Math.Max(1024, (int)(new FileInfo(exePath).Length / 1024L));
        }
        catch
        {
            estimatedKb = 48000;
        }

        key.SetValue("DisplayName", AppDisplayName, RegistryValueKind.String);
        key.SetValue("DisplayVersion", version, RegistryValueKind.String);
        key.SetValue("Publisher", "MyNotch", RegistryValueKind.String);
        key.SetValue("DisplayIcon", iconPath, RegistryValueKind.String);
        key.SetValue("InstallLocation", installDir, RegistryValueKind.String);
        key.SetValue("UninstallString", $"\"{exePath}\" --uninstall", RegistryValueKind.String);
        key.SetValue("QuietUninstallString", $"\"{exePath}\" --uninstall", RegistryValueKind.String);
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"), RegistryValueKind.String);
        key.SetValue("EstimatedSize", estimatedKb, RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    /// <summary>
    /// Removes Windows Installed Apps registry entry, Start Menu &amp; Desktop shortcuts,
    /// and Windows Startup entry.
    /// </summary>
    public static void RemoveRegistrationAndShortcuts()
    {
        try
        {
            StartupService.Apply(false);
        }
        catch
        {
        }

        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(UninstallRegSubKey, throwOnMissingSubKey: false);
        }
        catch
        {
        }

        TryDeleteFile(StartMenuShortcutPath);
        TryDeleteFile(DesktopShortcutPath);
    }

    public static bool IsInsideDevelopmentRepo(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        try
        {
            DirectoryInfo? dir = Directory.GetParent(exePath);
            for (int depth = 0; depth < 6 && dir is not null; depth++, dir = dir.Parent)
            {
                if (dir.GetFiles("*.csproj").Length > 0)
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    /// <summary>
    /// Schedules clean self-deletion of the executable (and optional local data folder)
    /// shortly after the uninstaller process exits.
    /// </summary>
    public static void ScheduleSelfCleanup(string? exePath, bool deleteExe, bool deleteLocalData)
    {
        var cmds = new List<string> { "timeout /t 2 /nobreak >nul" };

        if (deleteLocalData && Directory.Exists(LocalDataDir))
        {
            cmds.Add($"rmdir /s /q \"{LocalDataDir}\"");
        }

        if (deleteExe && !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            cmds.Add($"del /f /q \"{exePath}\"");
        }

        if (cmds.Count <= 1)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c " + string.Join(" & ", cmds),
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                UseShellExecute = false
            });
        }
        catch
        {
        }
    }

    /// <summary>
    /// Generates a crisp multi-resolution Windows .ico file (256, 64, 48, 32, 16 px)
    /// featuring the obsidian glass Pixel-M emblem for Windows Search, Start Menu,
    /// Taskbar, and Installed Apps.
    /// </summary>
    public static string EnsureAppIconFile()
    {
        Directory.CreateDirectory(LocalDataDir);

        int[] sizes = { 256, 64, 48, 32, 16 };
        var pngFrames = new List<(int Size, byte[] Bytes)>(sizes.Length);

        foreach (int s in sizes)
        {
            byte[] png = RenderBrandBadgePng(s);
            if (png.Length > 0)
            {
                pngFrames.Add((s, png));
            }
        }

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        // ICO Header: Reserved (0), Type (1 = Icon), Count
        bw.Write((ushort)0);
        bw.Write((ushort)1);
        bw.Write((ushort)pngFrames.Count);

        int dataOffset = 6 + (16 * pngFrames.Count);
        foreach (var (size, bytes) in pngFrames)
        {
            bw.Write((byte)(size >= 256 ? 0 : size));
            bw.Write((byte)(size >= 256 ? 0 : size));
            bw.Write((byte)0);   // Color palette
            bw.Write((byte)0);   // Reserved
            bw.Write((ushort)1); // Color planes
            bw.Write((ushort)32);// Bits per pixel
            bw.Write(bytes.Length);
            bw.Write(dataOffset);
            dataOffset += bytes.Length;
        }

        foreach (var (_, bytes) in pngFrames)
        {
            bw.Write(bytes);
        }

        bw.Flush();
        File.WriteAllBytes(AppIconPath, ms.ToArray());
        return AppIconPath;
    }

    public static BitmapSource? CreateWindowIcon(int size = 64)
    {
        try
        {
            byte[] png = RenderBrandBadgePng(size);
            if (png.Length == 0)
            {
                return null;
            }

            using var stream = new MemoryStream(png);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapSource frame = decoder.Frames[0];
            frame.Freeze();
            return frame;
        }
        catch
        {
            return null;
        }
    }

    private static byte[] RenderBrandBadgePng(int size)
    {
        var info = new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        if (surface is null)
        {
            return Array.Empty<byte>();
        }

        SKCanvas canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        float pad = size * 0.05f;
        float box = size - (pad * 2f);
        float radius = box * 0.26f;
        var rect = new SKRect(pad, pad, pad + box, pad + box);

        // Obsidian glass squircle fill with subtle vertical depth gradient
        using (var bgPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(rect.Left, rect.Top),
                new SKPoint(rect.Left, rect.Bottom),
                new[] { new SKColor(0x1C, 0x22, 0x30), new SKColor(0x0B, 0x0D, 0x13) },
                SKShaderTileMode.Clamp)
        })
        {
            canvas.DrawRoundRect(rect, radius, radius, bgPaint);
        }

        // Subtle top inner blue-white glow
        using (var glowPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Shader = SKShader.CreateRadialGradient(
                new SKPoint(rect.MidX, rect.Top + (box * 0.12f)),
                box * 0.65f,
                new[] { new SKColor(0x3B, 0x82, 0xF6, 0x38), new SKColor(0x3B, 0x82, 0xF6, 0x00) },
                SKShaderTileMode.Clamp)
        })
        {
            canvas.DrawRoundRect(rect, radius, radius, glowPaint);
        }

        // Specular 1px rim border
        using (var borderPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(1f, size * 0.032f),
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(rect.Left, rect.Top),
                new SKPoint(rect.Left, rect.Bottom),
                new[] { new SKColor(0xFF, 0xFF, 0xFF, 0x48), new SKColor(0xFF, 0xFF, 0xFF, 0x16) },
                SKShaderTileMode.Clamp)
        })
        {
            var inset = borderPaint.StrokeWidth * 0.5f;
            canvas.DrawRoundRect(SKRect.Inflate(rect, -inset, -inset), Math.Max(1f, radius - inset), Math.Max(1f, radius - inset), borderPaint);
        }

        // Crisp Pixel-M glyph scaled cleanly to icon size
        float u = box / 14f;
        float ox = rect.Left + (u * 2f);
        float oy = rect.Top + (u * 2.5f);
        float pr = Math.Max(0.5f, u * 0.16f);

        using var whitePaint = new SKPaint { IsAntialias = true, Color = new SKColor(0xF5, 0xF7, 0xFA) };
        using var accentPaint = new SKPaint { IsAntialias = true, Color = new SKColor(0x3B, 0x82, 0xF6) };

        // Left stem
        canvas.DrawRoundRect(new SKRect(ox, oy, ox + (u * 2f), oy + (u * 9f)), pr, pr, whitePaint);
        // Inner V diagonals
        canvas.DrawRoundRect(new SKRect(ox + (u * 2f), oy + (u * 2f), ox + (u * 4f), oy + (u * 4f)), pr, pr, whitePaint);
        canvas.DrawRoundRect(new SKRect(ox + (u * 4f), oy + (u * 4f), ox + (u * 6f), oy + (u * 6f)), pr, pr, whitePaint);
        canvas.DrawRoundRect(new SKRect(ox + (u * 6f), oy + (u * 2f), ox + (u * 8f), oy + (u * 4f)), pr, pr, whitePaint);
        // Right upper stem
        canvas.DrawRoundRect(new SKRect(ox + (u * 8f), oy, ox + (u * 10f), oy + (u * 6.4f)), pr, pr, whitePaint);
        // Signature electric-blue bottom-right pixel accent
        canvas.DrawRoundRect(new SKRect(ox + (u * 8f), oy + (u * 7.1f), ox + (u * 10f), oy + (u * 9f)), pr, pr, accentPaint);

        using SKImage img = surface.Snapshot();
        using SKData data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>
    /// Applies native Windows 11 dark immersive chrome and rounded window corners.
    /// </summary>
    public static void ApplyDarkRoundedChrome(Window window)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            int dark = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            int cornerPref = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
        }
        catch
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void CreateShortcut(string shortcutPath, string targetPath, string arguments, string description, string iconPath)
    {
        string? dir = Path.GetDirectoryName(shortcutPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var link = (IShellLinkW)new ShellLink();
        try
        {
            link.SetPath(targetPath);
            link.SetWorkingDirectory(Path.GetDirectoryName(targetPath) ?? string.Empty);
            if (!string.IsNullOrEmpty(arguments))
            {
                link.SetArguments(arguments);
            }
            link.SetDescription(description);
            if (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath))
            {
                link.SetIconLocation(iconPath, 0);
            }

            var file = (IPersistFile)link;
            file.Save(shortcutPath, true);
        }
        finally
        {
            Marshal.FinalReleaseComObject(link);
        }
    }

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}