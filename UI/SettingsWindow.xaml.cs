using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyNotch.Models;
using MyNotch.Services;
using SkiaSharp;

namespace MyNotch.UI;

public partial class SettingsWindow : Window
{
    private NotchConfig _originalConfig;
    private readonly Action<NotchConfig> _onLiveUpdate;
    private readonly Action<NotchConfig> _onSave;
    private readonly Action<bool> _onPreviewExpandedChanged;
    private readonly Func<string>? _hotkeyStatusProvider;
    private readonly Func<string>? _notificationStatusProvider;
    private readonly Action<string, int>? _onAddReminder;
    private readonly Action? _onTestNotification;
    private readonly Action? _onTestHud;
    private readonly Func<Task<string>>? _onEnableLocalWeather;
    private readonly Action? _onOpenSetupWizard;

    private readonly Dictionary<NotchThemePreset, RadioButton> _surfaceButtons = new();
    private readonly Dictionary<string, RadioButton> _accentButtons = new(StringComparer.OrdinalIgnoreCase);

    private NotchConfig _workingConfig = new();
    private IslandMode _lastUiMode;
    private string _lastIconAccentHex = string.Empty;
    private bool _isLoadingUi = true;
    private bool _saved;
    private UpdateCheckResult? _latestUpdate;
    private bool _isUpdating;
    private readonly TranslateTransform _entranceTranslate = new(0, 10);
    private bool _previewUpdateQueued;
    private bool _initialUiQueued;
    private bool _initialUiReady;
    private bool _isAppShuttingDown;

    [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed record ComboOption<T>(T Value, string Label)
    {
        public FontFamily? PreviewFontFamily { get; init; }

        public override string ToString() => Label;
    }

    public SettingsWindow(
        NotchConfig currentConfig,
        Action<NotchConfig> onLiveUpdate,
        Action<NotchConfig> onSave,
        Action<bool> onPreviewExpandedChanged,
        Func<string>? hotkeyStatusProvider = null,
        Func<string>? notificationStatusProvider = null,
        Action<string, int>? onAddReminder = null,
        Action? onTestNotification = null,
        Action? onTestHud = null,
        Func<Task<string>>? onEnableLocalWeather = null,
        Action? onOpenSetupWizard = null)
    {
        _isLoadingUi = true;
        InitializeComponent();
        string appVersion = $"v{UpdateService.NormalizeVersionString(AppRegistrationService.GetCurrentVersion())}";
        SidebarVersionText.Text = appVersion;
        AboutVersionText.Text = appVersion;

        _originalConfig = currentConfig.Clone();
        _workingConfig = currentConfig.Clone();
        _onLiveUpdate = onLiveUpdate;
        _onSave = onSave;
        _onPreviewExpandedChanged = onPreviewExpandedChanged;
        _hotkeyStatusProvider = hotkeyStatusProvider;
        _notificationStatusProvider = notificationStatusProvider;
        _onAddReminder = onAddReminder;
        _onTestNotification = onTestNotification;
        _onTestHud = onTestHud;
        _onEnableLocalWeather = onEnableLocalWeather;
        _onOpenSetupWizard = onOpenSetupWizard;

        RootWindowBorder.Opacity = 0;
        RootWindowBorder.RenderTransform = _entranceTranslate;

        ContentRendered += (_, _) => QueueInitialUiSetup();
        SizeChanged += (_, _) => QueueLiveWallpaperPreviewUpdate();
        StateChanged += (_, _) => UpdateMaximizedChromeState();
    }

    public void PrepareForReopen(NotchConfig currentConfig)
    {
        _originalConfig = currentConfig.Clone();
        _workingConfig = currentConfig.Clone();
        _saved = false;

        if (!_initialUiReady)
        {
            return;
        }

        _isLoadingUi = true;
        NavAppearance.IsChecked = true;
        LoadConfigIntoUi(_workingConfig);
        ApplyAdaptiveWindowTheme(_workingConfig);
        UpdateWindowBrandIcon(_workingConfig.AccentColor);
        UpdateLiveWallpaperPreview(_workingConfig);
        SettingsScrollViewer.ScrollToTop();
    }

    public void PrepareForAppShutdown() => _isAppShuttingDown = true;

    private void QueueInitialUiSetup()
    {
        if (_initialUiReady || _initialUiQueued || _isAppShuttingDown)
        {
            return;
        }

        _initialUiQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _initialUiQueued = false;
            if (!IsLoaded || _isAppShuttingDown || _initialUiReady)
            {
                return;
            }

            BuildDynamicSwatches();
            PopulateComboBoxes();
            LoadConfigIntoUi(_workingConfig);
            UpdateVersionTitle.Text = $"MyNotch v{UpdateService.NormalizeVersionString(AppRegistrationService.GetCurrentVersion())}";
            ApplyAdaptiveWindowTheme(_workingConfig);
            UpdateWindowBrandIcon(_workingConfig.AccentColor);
            _initialUiReady = true;
            BeginSmoothEntrance();
        }, DispatcherPriority.Background);
    }

    public void SyncTaskbarEnabled(bool enabled)
    {
        _isLoadingUi = true;
        _originalConfig.EnableGlassTaskbar = enabled;
        _workingConfig.EnableGlassTaskbar = enabled;
        _isLoadingUi = false;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        UpdateTitleBarTheme(_workingConfig);
    }

    private void BeginSmoothEntrance()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fadeAnim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(185))
        {
            EasingFunction = ease
        };
        var slideAnim = new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(210))
        {
            EasingFunction = ease
        };

        RootWindowBorder.BeginAnimation(OpacityProperty, fadeAnim);
        _entranceTranslate.BeginAnimation(TranslateTransform.YProperty, slideAnim);

        // Defer live blur preview until after the first composited frame
        QueueLiveWallpaperPreviewUpdate();
    }

    private void QueueLiveWallpaperPreviewUpdate()
    {
        if (_previewUpdateQueued || !IsLoaded)
        {
            return;
        }

        _previewUpdateQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _previewUpdateQueued = false;
            if (IsLoaded)
            {
                UpdateLiveWallpaperPreview(_workingConfig);
            }
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Renders the MyNotch Pixel-M brand logo with the active accent dot directly into a
    /// crisp 64×64 BitmapSource so the window taskbar icon and Alt+Tab switcher never show
    /// the generic Windows placeholder icon.
    /// </summary>
    private void UpdateWindowBrandIcon(SKColor accent)
    {
        string key = $"{accent.Red:X2}{accent.Green:X2}{accent.Blue:X2}";
        if (string.Equals(_lastIconAccentHex, key, StringComparison.Ordinal))
        {
            return;
        }
        _lastIconAccentHex = key;

        try
        {
            const int size = 64;
            var info = new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            if (surface is null) return;

            SKCanvas canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);

            var bgRect = new SKRoundRect(new SKRect(2, 2, size - 2, size - 2), 15, 15);
            using (var bgPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill })
            {
                bgPaint.Shader = SKShader.CreateLinearGradient(
                    new SKPoint(0, 0),
                    new SKPoint(size, size),
                    new[] { new SKColor(22, 24, 34, 255), new SKColor(10, 11, 16, 255) },
                    SKShaderTileMode.Clamp);
                canvas.DrawRoundRect(bgRect, bgPaint);
            }

            using (var borderPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2f,
                Color = new SKColor(255, 255, 255, 58)
            })
            {
                canvas.DrawRoundRect(new SKRoundRect(new SKRect(3, 3, size - 3, size - 3), 14, 14), borderPaint);
            }

            const float ox = 14f;
            const float oy = 14f;
            const float u = 3f;

            using var whitePaint = new SKPaint { IsAntialias = false, Color = new SKColor(244, 245, 248, 255) };
            using var accentPaint = new SKPaint { IsAntialias = false, Color = new SKColor(accent.Red, accent.Green, accent.Blue, 255) };

            canvas.DrawRect(ox + 1f * u, oy + 1.5f * u, 2f * u, 9f * u, whitePaint);
            canvas.DrawRect(ox + 3f * u, oy + 3.5f * u, 2f * u, 2f * u, whitePaint);
            canvas.DrawRect(ox + 5f * u, oy + 5.5f * u, 2f * u, 2f * u, whitePaint);
            canvas.DrawRect(ox + 7f * u, oy + 3.5f * u, 2f * u, 2f * u, whitePaint);
            canvas.DrawRect(ox + 9f * u, oy + 1.5f * u, 2f * u, 6.5f * u, whitePaint);
            canvas.DrawRect(ox + 9f * u, oy + 8.8f * u, 2f * u, 2f * u, accentPaint);

            canvas.Flush();

            using SKImage snapshot = surface.Snapshot();
            byte[] pixels = new byte[size * size * 4];
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                snapshot.ReadPixels(info, handle.AddrOfPinnedObject(), size * 4, 0, 0);
            }
            finally
            {
                handle.Free();
            }

            var bmp = BitmapSource.Create(size, size, 96, 96, PixelFormats.Pbgra32, null, pixels, size * 4);
            bmp.Freeze();
            Icon = bmp;
        }
        catch
        {
            // Non-fatal fallback
        }
    }

    private void UpdateMaximizedChromeState()
    {
        if (WindowState == WindowState.Maximized)
        {
            RootWindowBorder.Margin = new Thickness(7);
            RootWindowBorder.BorderThickness = new Thickness(0);
            MaxRestoreIcon.Data = Geometry.Parse("M 2.5 0.75 H 9.25 V 7.5 M 0.75 2.75 H 7.25 V 9.25 H 0.75 Z");
        }
        else
        {
            RootWindowBorder.Margin = new Thickness(0);
            RootWindowBorder.BorderThickness = new Thickness(1);
            MaxRestoreIcon.Data = Geometry.Parse("M 0.75 0.75 H 9.25 V 9.25 H 0.75 Z");
        }
    }

    private void MinimizeWindowClicked(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeRestoreClicked(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindowClicked(object sender, RoutedEventArgs e)
    {
        _saved = false;
        Close();
    }

    private void ClearSearchClicked(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            SaveClicked(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (!string.IsNullOrEmpty(SearchBox.Text))
            {
                SearchBox.Clear();
                e.Handled = true;
            }
        }
    }

    private void BuildDynamicSwatches()
    {
        SurfaceSwatchesPanel.Children.Clear();
        _surfaceButtons.Clear();

        foreach (ThemeDefinition theme in NotchThemes.BuiltIn)
        {
            var rb = new RadioButton
            {
                Content = theme.DisplayName,
                GroupName = "SurfacePresetGroup",
                Tag = theme.Preset,
                Cursor = Cursors.Hand,
                Margin = new Thickness(3.5),
                Template = CreateSurfaceCardTemplate(theme)
            };
            rb.Checked += SurfacePresetChecked;
            _surfaceButtons[theme.Preset] = rb;
            SurfaceSwatchesPanel.Children.Add(rb);
        }

        AccentSwatchesPanel.Children.Clear();
        _accentButtons.Clear();

        foreach (string hex in NotchThemes.AccentSwatches)
        {
            SKColor sk = NotchConfig.ParseColor(hex, SKColors.DodgerBlue);
            var rb = new RadioButton
            {
                GroupName = "AccentCircleGroup",
                Tag = hex,
                Cursor = Cursors.Hand,
                Margin = new Thickness(0, 0, 9, 8),
                Template = CreateAccentCircleTemplate(Color.FromArgb(255, sk.Red, sk.Green, sk.Blue))
            };
            rb.Checked += AccentSwatchChecked;
            _accentButtons[hex] = rb;
            AccentSwatchesPanel.Children.Add(rb);
        }
    }

    private static ControlTemplate CreateSurfaceCardTemplate(ThemeDefinition theme)
    {
        var template = new ControlTemplate(typeof(RadioButton));
        var cardFactory = new FrameworkElementFactory(typeof(Border));
        cardFactory.Name = "Card";
        cardFactory.SetValue(WidthProperty, 128.0);
        cardFactory.SetValue(HeightProperty, 46.0);
        cardFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
        cardFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1.2));
        cardFactory.SetResourceReference(Border.BorderBrushProperty, "BorderBrushSubtle");
        cardFactory.SetResourceReference(Border.BackgroundProperty, "CardBgBrush");
        cardFactory.SetValue(Border.PaddingProperty, new Thickness(8, 0, 9, 0));

        var gridFactory = new FrameworkElementFactory(typeof(Grid));
        gridFactory.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);

        var col0 = new FrameworkElementFactory(typeof(ColumnDefinition));
        col0.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        var col1 = new FrameworkElementFactory(typeof(ColumnDefinition));
        col1.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
        var col2 = new FrameworkElementFactory(typeof(ColumnDefinition));
        col2.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        gridFactory.AppendChild(col0);
        gridFactory.AppendChild(col1);
        gridFactory.AppendChild(col2);

        SKColor skBg = NotchConfig.ParseColor(theme.BackgroundHex, new SKColor(20, 22, 30, 255));
        SKColor skBorder = NotchConfig.ParseColor(theme.BorderHex, new SKColor(255, 255, 255, 80));

        Brush swatchBrush;
        if (theme.Preset == NotchThemePreset.CandyGlass)
        {
            swatchBrush = new LinearGradientBrush(
                Color.FromArgb(240, 255, 119, 233),
                Color.FromArgb(240, 82, 239, 232),
                new Point(0, 0), new Point(1, 1));
        }
        else if (theme.Preset == NotchThemePreset.Rose)
        {
            swatchBrush = new LinearGradientBrush(
                Color.FromArgb(238, 138, 40, 82),
                Color.FromArgb(246, 40, 15, 30),
                new Point(0, 0), new Point(1, 1));
        }
        else if (theme.Preset == NotchThemePreset.Sakura)
        {
            swatchBrush = new LinearGradientBrush(
                Color.FromArgb(238, 146, 52, 92),
                Color.FromArgb(246, 44, 21, 34),
                new Point(1, 0), new Point(0, 1));
        }
        else if (theme.Preset == NotchThemePreset.Lavender)
        {
            swatchBrush = new LinearGradientBrush(
                Color.FromArgb(238, 114, 84, 192),
                Color.FromArgb(246, 32, 22, 56),
                new Point(0, 0), new Point(1, 1));
        }
        else if (theme.Preset == NotchThemePreset.Peach)
        {
            swatchBrush = new LinearGradientBrush(
                Color.FromArgb(238, 186, 94, 60),
                Color.FromArgb(246, 48, 24, 18),
                new Point(0, 0), new Point(1, 1));
        }
        else if (theme.Preset == NotchThemePreset.Glass)
        {
            swatchBrush = new LinearGradientBrush(
                Color.FromArgb(180, 96, 152, 232),
                Color.FromArgb(110, 26, 34, 54),
                new Point(0, 0), new Point(1, 1));
        }
        else
        {
            swatchBrush = new SolidColorBrush(Color.FromArgb(Math.Max((byte)195, skBg.Alpha), skBg.Red, skBg.Green, skBg.Blue));
        }

        // Tactile material swatch with top specular sheen (zero corner dots)
        var chipFactory = new FrameworkElementFactory(typeof(Border));
        chipFactory.SetValue(Grid.ColumnProperty, 0);
        chipFactory.SetValue(WidthProperty, 26.0);
        chipFactory.SetValue(HeightProperty, 26.0);
        chipFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(7.5));
        chipFactory.SetValue(Border.BackgroundProperty, swatchBrush);
        chipFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        chipFactory.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(155, skBorder.Red, skBorder.Green, skBorder.Blue)));
        chipFactory.SetValue(MarginProperty, new Thickness(0, 0, 8, 0));
        chipFactory.SetValue(ClipToBoundsProperty, true);

        var sheenFactory = new FrameworkElementFactory(typeof(Border));
        sheenFactory.SetValue(HeightProperty, 11.0);
        sheenFactory.SetValue(VerticalAlignmentProperty, VerticalAlignment.Top);
        sheenFactory.SetValue(Border.BackgroundProperty, new LinearGradientBrush(
            Color.FromArgb(62, 255, 255, 255),
            Color.FromArgb(0, 255, 255, 255),
            new Point(0, 0), new Point(0, 1)));
        chipFactory.AppendChild(sheenFactory);

        var textFactory = new FrameworkElementFactory(typeof(TextBlock));
        textFactory.SetValue(Grid.ColumnProperty, 1);
        textFactory.SetValue(TextBlock.TextProperty, theme.DisplayName);
        textFactory.SetValue(TextBlock.FontSizeProperty, 11.5);
        textFactory.SetValue(TextBlock.FontWeightProperty, FontWeights.Medium);
        textFactory.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        textFactory.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        textFactory.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        // Crisp 1.5px vector checkmark in FIXED UiAccentBrush
        var checkFactory = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        checkFactory.Name = "CheckMark";
        checkFactory.SetValue(Grid.ColumnProperty, 2);
        checkFactory.SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M 1 4.5 L 3.5 7 L 8.5 1.5"));
        checkFactory.SetValue(System.Windows.Shapes.Shape.StrokeThicknessProperty, 1.7);
        checkFactory.SetValue(System.Windows.Shapes.Shape.StrokeStartLineCapProperty, PenLineCap.Round);
        checkFactory.SetValue(System.Windows.Shapes.Shape.StrokeEndLineCapProperty, PenLineCap.Round);
        checkFactory.SetValue(System.Windows.Shapes.Shape.StrokeLineJoinProperty, PenLineJoin.Round);
        checkFactory.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "UiAccentBrush");
        checkFactory.SetValue(WidthProperty, 9.5);
        checkFactory.SetValue(HeightProperty, 8.5);
        checkFactory.SetValue(MarginProperty, new Thickness(4, 0, 0, 0));
        checkFactory.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        checkFactory.SetValue(VisibilityProperty, Visibility.Collapsed);

        gridFactory.AppendChild(chipFactory);
        gridFactory.AppendChild(textFactory);
        gridFactory.AppendChild(checkFactory);
        cardFactory.AppendChild(gridFactory);
        template.VisualTree = cardFactory;

        var checkedTrigger = new Trigger { Property = RadioButton.IsCheckedProperty, Value = true };
        checkedTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("UiAccentBrush"), "Card"));
        checkedTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("UiAccentSoftBrush"), "Card"));
        checkedTrigger.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible, "CheckMark"));
        template.Triggers.Add(checkedTrigger);

        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("HoverSurfaceBrush"), "Card"));
        template.Triggers.Add(hoverTrigger);

        return template;
    }

    private static ControlTemplate CreateAccentCircleTemplate(Color fillColor)
    {
        var template = new ControlTemplate(typeof(RadioButton));
        var gridFactory = new FrameworkElementFactory(typeof(Grid));
        gridFactory.SetValue(WidthProperty, 28.0);
        gridFactory.SetValue(HeightProperty, 28.0);

        var ringFactory = new FrameworkElementFactory(typeof(Border));
        ringFactory.Name = "Ring";
        ringFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(14));
        ringFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1.8));
        ringFactory.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
        ringFactory.SetValue(Border.PaddingProperty, new Thickness(2.2));

        var fillBorder = new FrameworkElementFactory(typeof(Border));
        fillBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(11));
        fillBorder.SetValue(Border.BackgroundProperty, new SolidColorBrush(fillColor));
        fillBorder.SetValue(Border.BorderThicknessProperty, new Thickness(0.8));
        fillBorder.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(55, 0, 0, 0)));

        double luminance = (0.299 * fillColor.R + 0.587 * fillColor.G + 0.114 * fillColor.B) / 255.0;
        Brush checkStroke = luminance > 0.68 ? new SolidColorBrush(Color.FromRgb(18, 20, 28)) : Brushes.White;

        var checkPath = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        checkPath.Name = "SwatchCheck";
        checkPath.SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M 1 4.5 L 3.8 7.3 L 9 1.8"));
        checkPath.SetValue(System.Windows.Shapes.Shape.StrokeProperty, checkStroke);
        checkPath.SetValue(System.Windows.Shapes.Shape.StrokeThicknessProperty, 1.7);
        checkPath.SetValue(System.Windows.Shapes.Shape.StrokeStartLineCapProperty, PenLineCap.Round);
        checkPath.SetValue(System.Windows.Shapes.Shape.StrokeEndLineCapProperty, PenLineCap.Round);
        checkPath.SetValue(System.Windows.Shapes.Shape.StrokeLineJoinProperty, PenLineJoin.Round);
        checkPath.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        checkPath.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        checkPath.SetValue(VisibilityProperty, Visibility.Collapsed);

        fillBorder.AppendChild(checkPath);
        ringFactory.AppendChild(fillBorder);
        gridFactory.AppendChild(ringFactory);
        template.VisualTree = gridFactory;

        var checkedTrigger = new Trigger { Property = RadioButton.IsCheckedProperty, Value = true };
        checkedTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("UiAccentBrush"), "Ring"));
        checkedTrigger.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible, "SwatchCheck"));
        template.Triggers.Add(checkedTrigger);

        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("UiAccentBorderBrush"), "Ring"));
        template.Triggers.Add(hoverTrigger);

        return template;
    }

    private void PopulateComboBoxes()
    {
        MonitorCombo.Items.Clear();
        MonitorCombo.Items.Add(new ComboOption<string>(string.Empty, "Primary Display (Auto)"));
        foreach (DisplayMonitorInfo mon in MonitorService.GetMonitors())
        {
            MonitorCombo.Items.Add(new ComboOption<string>(mon.DeviceName, mon.FriendlyName));
        }

        RestingFaceCombo.ItemsSource = new[]
        {
            new ComboOption<RestingFace>(RestingFace.ClockDate, "Clock & Date"),
            new ComboOption<RestingFace>(RestingFace.Clock, "Clock Only"),
            new ComboOption<RestingFace>(RestingFace.Battery, "Battery"),
            new ComboOption<RestingFace>(RestingFace.Cpu, "CPU Load"),
            new ComboOption<RestingFace>(RestingFace.Brand, "MyNotch Brand"),
            new ComboOption<RestingFace>(RestingFace.MinimalDot, "Minimal Dot")
        };

        MusicRuleCombo.ItemsSource = new[]
        {
            new ComboOption<MusicAppRuleMode>(MusicAppRuleMode.AllApps, "All Media Apps"),
            new ComboOption<MusicAppRuleMode>(MusicAppRuleMode.ExcludeApps, "Exclude Listed Apps"),
            new ComboOption<MusicAppRuleMode>(MusicAppRuleMode.OnlyListedApps, "Only Listed Apps")
        };

        RecordingQualityCombo.ItemsSource = new[]
        {
            new ComboOption<RecordingQualityPreset>(RecordingQualityPreset.Auto60, "Auto (native · 60 fps)"),
            new ComboOption<RecordingQualityPreset>(RecordingQualityPreset.Hd1080p60, "1080p · 60 fps (~12 Mbps)"),
            new ComboOption<RecordingQualityPreset>(RecordingQualityPreset.Hd1080p120, "1080p · 120 fps (~22 Mbps)"),
            new ComboOption<RecordingQualityPreset>(RecordingQualityPreset.Qhd1440p60, "1440p · 60 fps (~20 Mbps)"),
            new ComboOption<RecordingQualityPreset>(RecordingQualityPreset.Uhd2160p60, "4K (2160p) · 60 fps (~35 Mbps)")
        };

        FontCombo.ItemsSource = new[]
        {
            new ComboOption<string>("Segoe UI", "Segoe UI (Default)") { PreviewFontFamily = new FontFamily("Segoe UI") },
            new ComboOption<string>("Segoe UI Variable", "Segoe UI Variable") { PreviewFontFamily = new FontFamily("Segoe UI Variable") },
            new ComboOption<string>("Bahnschrift", "Bahnschrift") { PreviewFontFamily = new FontFamily("Bahnschrift") },
            new ComboOption<string>("Calibri", "Calibri") { PreviewFontFamily = new FontFamily("Calibri") },
            new ComboOption<string>("Cascadia Mono", "Cascadia Mono") { PreviewFontFamily = new FontFamily("Cascadia Mono") },
            new ComboOption<string>("Consolas", "Consolas") { PreviewFontFamily = new FontFamily("Consolas") }
        };

        LyricsFontCombo.ItemsSource = new[]
        {
            new ComboOption<string>("", "Default (Match App)") { PreviewFontFamily = new FontFamily(_workingConfig.FontFamily) },
            new ComboOption<string>("Segoe UI Variable", "Segoe UI Variable") { PreviewFontFamily = new FontFamily("Segoe UI Variable") },
            new ComboOption<string>("Georgia", "Georgia") { PreviewFontFamily = new FontFamily("Georgia") },
            new ComboOption<string>("Palatino Linotype", "Palatino Linotype") { PreviewFontFamily = new FontFamily("Palatino Linotype") },
            new ComboOption<string>("Bahnschrift", "Bahnschrift") { PreviewFontFamily = new FontFamily("Bahnschrift") },
            new ComboOption<string>("Trebuchet MS", "Trebuchet MS") { PreviewFontFamily = new FontFamily("Trebuchet MS") },
            new ComboOption<string>("Cascadia Mono", "Cascadia Mono") { PreviewFontFamily = new FontFamily("Cascadia Mono") },
            new ComboOption<string>("Segoe Script", "Segoe Script") { PreviewFontFamily = new FontFamily("Segoe Script") }
        };

        DefaultTabCombo.ItemsSource = new[]
        {
            new ComboOption<DefaultTabMode>(DefaultTabMode.LastUsed, "Last Used Tab"),
            new ComboOption<DefaultTabMode>(DefaultTabMode.Music, "Music"),
            new ComboOption<DefaultTabMode>(DefaultTabMode.Web, "Web Drawer"),
            new ComboOption<DefaultTabMode>(DefaultTabMode.Notifications, "Notifications"),
            new ComboOption<DefaultTabMode>(DefaultTabMode.Agents, "AI Agents"),
            new ComboOption<DefaultTabMode>(DefaultTabMode.Shelf, "File Shelf"),
            new ComboOption<DefaultTabMode>(DefaultTabMode.Clipboard, "Clipboard"),
            new ComboOption<DefaultTabMode>(DefaultTabMode.Widgets, "Widgets"),
            new ComboOption<DefaultTabMode>(DefaultTabMode.Controls, "Controls"),
            new ComboOption<DefaultTabMode>(DefaultTabMode.Launcher, "Launcher"),
            new ComboOption<DefaultTabMode>(DefaultTabMode.Calls, "Calls & Mic"),
            new ComboOption<DefaultTabMode>(DefaultTabMode.Deck, "PC Deck")
        };

        var widgetOptions = new[]
        {
            new ComboOption<WidgetKind>(WidgetKind.Clock, "Clock & Date / World Clock"),
            new ComboOption<WidgetKind>(WidgetKind.Calendar, "Calendar Week Strip"),
            new ComboOption<WidgetKind>(WidgetKind.Todo, "To-do & Reminders"),
            new ComboOption<WidgetKind>(WidgetKind.Focus, "Focus Ring Timer"),
            new ComboOption<WidgetKind>(WidgetKind.Weather, "Local Weather"),
            new ComboOption<WidgetKind>(WidgetKind.Battery, "Battery (This PC)"),
            new ComboOption<WidgetKind>(WidgetKind.PcStats, "PC Stats (CPU · GPU · RAM · Net)")
        };
        WidgetSlot0Combo.ItemsSource = widgetOptions;
        WidgetSlot1Combo.ItemsSource = widgetOptions;
        WidgetSlot2Combo.ItemsSource = widgetOptions;
        WidgetSlot3Combo.ItemsSource = widgetOptions;
        WorldClockCombo.ItemsSource = NotchConfig.WorldClockPresets
            .Select(p => new ComboOption<string>(p.City, p.DisplayLabel))
            .ToArray();
    }

    private void LoadConfigIntoUi(NotchConfig cfg)
    {
        _isLoadingUi = true;

        NotchModeRadio.IsChecked = cfg.Mode == IslandMode.Notch;
        IslandModeRadio.IsChecked = cfg.Mode == IslandMode.Island;
        ConcaveFilletsCheck.IsChecked = cfg.ConcaveNotchFillets;
        ConcaveFilletsCheck.IsEnabled = cfg.Mode == IslandMode.Notch;
        FilletRadiusSlider.Value = cfg.NotchFilletRadius;
        FilletRadiusSlider.IsEnabled = cfg.Mode == IslandMode.Notch && cfg.ConcaveNotchFillets;

        SizePercentSlider.Value = cfg.SizePercent;
        OpenSizePercentSlider.Value = cfg.OpenSizePercent;
        CornersPercentSlider.Value = cfg.CornersPercent;

        MotionFluidRadio.IsChecked = cfg.MotionMode == MotionMode.Fluid;
        MotionBalancedRadio.IsChecked = cfg.MotionMode == MotionMode.Balanced;
        MotionBatteryRadio.IsChecked = cfg.MotionMode == MotionMode.BatterySaver;

        VizPixelsRadio.IsChecked = cfg.VisualizerStyle == VisualizerStyle.Pixels;
        VizBarsRadio.IsChecked = cfg.VisualizerStyle == VisualizerStyle.Bars;
        VizOffRadio.IsChecked = cfg.VisualizerStyle == VisualizerStyle.Off;

        if (_surfaceButtons.TryGetValue(cfg.ThemePreset, out RadioButton? surfaceBtn))
        {
            surfaceBtn.IsChecked = true;
        }
        GlassOpacitySlider.Value = cfg.GlassOpacityPercent;
        GlassBlurSlider.Value = cfg.GlassBlurRadius;
        LiveBackdropBlurCheck.IsChecked = cfg.LiveBackdropBlur;
        LiveBackdropBlurCheck.IsEnabled = true;
        GlassBlurSlider.IsEnabled = cfg.UsesBackdropBlur;
        GlassSettingsPanel.Visibility = IsTranslucentSurface(cfg.ThemePreset)
            ? Visibility.Visible
            : Visibility.Collapsed;

        AccentHexBox.Text = cfg.AccentColorHex;
        SyncAccentCircleSelection(cfg.AccentColorHex);

        SelectComboValue(FontCombo, cfg.FontFamily, StringComparer.OrdinalIgnoreCase);
        SelectComboValue(LyricsFontCombo, cfg.LyricsFontFamily, StringComparer.OrdinalIgnoreCase);

        BgAlbumRadio.IsChecked = cfg.AmbientAlbumArtBackground;
        BgPlainRadio.IsChecked = !cfg.AmbientAlbumArtBackground;

        ProgWaveRadio.IsChecked = cfg.ProgressBarStyle == ProgressBarStyle.Wave;
        ProgPixelsRadio.IsChecked = cfg.ProgressBarStyle == ProgressBarStyle.Pixels;
        ProgCometRadio.IsChecked = cfg.ProgressBarStyle == ProgressBarStyle.Comet;
        ProgSongShapeRadio.IsChecked = cfg.ProgressBarStyle == ProgressBarStyle.SongShape;
        ProgSimpleRadio.IsChecked = cfg.ProgressBarStyle == ProgressBarStyle.Simple;

        // Island page
        SelectComboValue(MonitorCombo, cfg.MonitorDeviceName, StringComparer.OrdinalIgnoreCase);
        PlaceLeftRadio.IsChecked = cfg.Placement == NotchPlacement.Left;
        PlaceCenterRadio.IsChecked = cfg.Placement == NotchPlacement.Center;
        PlaceRightRadio.IsChecked = cfg.Placement == NotchPlacement.Right;
        _lastUiMode = cfg.Mode;
        IslandGapSlider.Value = cfg.Mode == IslandMode.Notch ? cfg.NotchTopGap : cfg.IslandTopGap;
        IslandGapSlider.IsEnabled = true;

        SelectComboValue(RestingFaceCombo, cfg.RestingFace);
        Clock24HourCheck.IsChecked = cfg.Use24HourClock;
        SongTitleClosedCheck.IsChecked = cfg.ShowSongTitleInClosedPill;
        HiddenUntilHoverCheck.IsChecked = cfg.HiddenUntilHover;
        ReverseWheelCheck.IsChecked = cfg.ReverseMouseWheel;

        // General page
        LaunchOnStartupCheck.IsChecked = cfg.LaunchOnStartup;
        SelectComboValue(DefaultTabCombo, cfg.DefaultTab);
        SelectComboValue(RecordingQualityCombo, cfg.RecordingQualityPreset);
        ModWebCheck.IsChecked = cfg.EnableWebModule;
        ModAgentsCheck.IsChecked = cfg.EnableAgentsModule;
        ModShelfCheck.IsChecked = cfg.EnableShelfModule;
        ModClipboardCheck.IsChecked = cfg.EnableClipboardModule;
        ModWidgetsCheck.IsChecked = cfg.EnableWidgetsModule;
        SelectComboValue(WidgetSlot0Combo, cfg.WidgetSlots.Count > 0 ? cfg.WidgetSlots[0] : WidgetKind.Clock);
        SelectComboValue(WidgetSlot1Combo, cfg.WidgetSlots.Count > 1 ? cfg.WidgetSlots[1] : WidgetKind.Todo);
        SelectComboValue(WidgetSlot2Combo, cfg.WidgetSlots.Count > 2 ? cfg.WidgetSlots[2] : WidgetKind.Weather);
        SelectComboValue(WidgetSlot3Combo, cfg.WidgetSlots.Count > 3 ? cfg.WidgetSlots[3] : WidgetKind.Battery);
        SelectComboValue(WorldClockCombo, cfg.WorldClockCity, StringComparer.OrdinalIgnoreCase);
        ModControlsCheck.IsChecked = cfg.EnableControlsModule;
        ModLauncherCheck.IsChecked = cfg.EnableLauncherModule;
        ModCallsCheck.IsChecked = cfg.EnableCallsModule;
        ModDeckCheck.IsChecked = cfg.EnableDeckModule;
        PrivacySensorDotCheck.IsChecked = cfg.EnablePrivacySensorDot;
        LoopbackApiCheck.IsChecked = cfg.EnableLoopbackApi;

        EnableStatusHudCheck.IsChecked = cfg.EnableStatusHudPopups;
        HudDurationSlider.Value = cfg.HudPopupDurationMs;
        HudDurationSlider.IsEnabled = cfg.EnableStatusHudPopups;

        EnableNotificationMirrorCheck.IsChecked = cfg.EnableNotificationMirror;
        NotificationBannerCheck.IsChecked = cfg.NotificationPopupBanner;
        if (string.IsNullOrWhiteSpace(ReminderTitleBox.Text))
        {
            ReminderTitleBox.Text = "Stretch & Hydrate";
        }
        NotificationStatusText.Text = _notificationStatusProvider?.Invoke() ?? string.Empty;

        CaptureAutoRadio.IsChecked = cfg.CaptureVisibility == CaptureVisibilityMode.Auto;
        CaptureVisibleRadio.IsChecked = cfg.CaptureVisibility == CaptureVisibilityMode.AlwaysVisibleInCaptures;
        CaptureHiddenRadio.IsChecked = cfg.CaptureVisibility == CaptureVisibilityMode.AlwaysHiddenFromCaptures;

        // Gaming page
        FsHandleRadio.IsChecked = cfg.FullscreenBehavior == FullscreenBehavior.TopEdgeHandle;
        FsPillRadio.IsChecked = cfg.FullscreenBehavior == FullscreenBehavior.FloatingPill;
        FsNormalRadio.IsChecked = cfg.FullscreenBehavior == FullscreenBehavior.ShowNormal;
        FsHideRadio.IsChecked = cfg.FullscreenBehavior == FullscreenBehavior.Hide;
        FsStripRadio.IsChecked = cfg.FullscreenBehavior == FullscreenBehavior.GameStrip;
        DetectEveryFsCheck.IsChecked = cfg.DetectEveryFullscreenApp;
        PillOnMaximizedCheck.IsChecked = cfg.PillOnMaximizedWindows;
        PillOnMaximizedCheck.IsEnabled = cfg.FullscreenBehavior is FullscreenBehavior.TopEdgeHandle or FullscreenBehavior.FloatingPill;
        FsExcludedAppsBox.Text = cfg.FullscreenExcludedApps;

        StripGlassRadio.IsChecked = cfg.GameStripBackground == GameStripBackground.Glass;
        StripNumbersRadio.IsChecked = cfg.GameStripBackground == GameStripBackground.NumbersOnly;
        StripFpsCheck.IsChecked = cfg.GameStripShowFps;
        StripGpuCheck.IsChecked = cfg.GameStripShowGpu;
        StripUsageBarsCheck.IsChecked = cfg.GameStripShowUsageBars;
        StripNetworkCheck.IsChecked = cfg.GameStripShowNetwork;
        StripClockCheck.IsChecked = cfg.GameStripShowClock;

        // Keys page
        EnableHotkeysCheck.IsChecked = cfg.EnableGlobalHotkeys;
        HotkeyToggleBox.Text = cfg.HotkeyToggleIsland;
        HotkeyHideBox.Text = cfg.HotkeyHideIsland;
        HotkeyPlayPauseBox.Text = cfg.HotkeyPlayPause;
        HotkeyMuteMicBox.Text = cfg.HotkeyMuteMic;
        RefreshHotkeyStatus();

        OpenDelaySlider.Value = cfg.OpenDelayMs;
        CollapseDelaySlider.Value = cfg.CollapseDelayMs;
        SmoothingSlider.Value = cfg.Smoothing;

        // Music Rules & Dimensions
        SyncedLyricsCheck.IsChecked = cfg.EnableSyncedLyrics;
        SelectComboValue(MusicRuleCombo, cfg.MusicRuleMode);
        MusicFilterBox.Text = cfg.MusicAppFilterList;
        MusicFilterBox.IsEnabled = cfg.MusicRuleMode != MusicAppRuleMode.AllApps;

        CollapsedWidthSlider.Value = cfg.CollapsedWidth;
        CollapsedHeightSlider.Value = cfg.CollapsedHeight;
        ExpandedWidthSlider.Minimum = CollapsedWidthSlider.Value + 40d;
        ExpandedHeightSlider.Minimum = Math.Max(140d, CollapsedHeightSlider.Value + 40d);
        ExpandedWidthSlider.Value = cfg.ExpandedWidth;
        ExpandedHeightSlider.Value = cfg.ExpandedHeight;
        HorizontalOffsetSlider.Value = cfg.HorizontalOffset;
        VerticalOffsetSlider.Value = cfg.VerticalOffset;

        UpdateValueLabels();
        _isLoadingUi = false;
    }

    private void SyncAccentCircleSelection(string hex)
    {
        foreach (var kvp in _accentButtons)
        {
            kvp.Value.IsChecked = string.Equals(kvp.Key, hex, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void SelectComboValue<T>(ComboBox combo, T value, IEqualityComparer<T>? comparer = null)
    {
        comparer ??= EqualityComparer<T>.Default;
        foreach (object item in combo.Items)
        {
            if (item is ComboOption<T> opt && comparer.Equals(opt.Value, value))
            {
                combo.SelectedItem = item;
                return;
            }
        }

        if (combo.Items.Count > 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private static T GetComboValue<T>(ComboBox combo, T fallback) =>
        combo.SelectedItem is ComboOption<T> opt ? opt.Value : fallback;

    private void UpdateValueLabels()
    {
        SizePercentValue.Text = $"{(int)SizePercentSlider.Value}%";
        OpenSizePercentValue.Text = $"{(int)OpenSizePercentSlider.Value}%";
        CornersPercentValue.Text = $"{(int)CornersPercentSlider.Value}%";
        GlassOpacityValue.Text = $"{(int)GlassOpacitySlider.Value}%";
        GlassBlurValue.Text = $"{(int)GlassBlurSlider.Value} px";

        FilletRadiusValue.Text = $"{(int)FilletRadiusSlider.Value} px";
        IslandGapValue.Text = $"{(int)IslandGapSlider.Value} px";
        OpenDelayValue.Text = $"{(int)OpenDelaySlider.Value} ms";
        CollapseDelayValue.Text = $"{(int)CollapseDelaySlider.Value} ms";
        SmoothingValue.Text = $"{SmoothingSlider.Value:0.00}";
        HudDurationValue.Text = $"{(int)HudDurationSlider.Value} ms";

        CollapsedWidthValue.Text = $"{(int)CollapsedWidthSlider.Value} px";
        CollapsedHeightValue.Text = $"{(int)CollapsedHeightSlider.Value} px";
        ExpandedWidthValue.Text = $"{(int)ExpandedWidthSlider.Value} px";
        ExpandedHeightValue.Text = $"{(int)ExpandedHeightSlider.Value} px";
        HorizontalOffsetValue.Text = $"{(int)HorizontalOffsetSlider.Value} px";
        VerticalOffsetValue.Text = $"{(int)VerticalOffsetSlider.Value} px";
    }

    private void PushLiveConfig()
    {
        if (_isLoadingUi || !IsLoaded)
        {
            return;
        }

        IslandMode newMode = IslandModeRadio.IsChecked == true ? IslandMode.Island : IslandMode.Notch;
        bool modeChanged = newMode != _lastUiMode;
        _workingConfig.Mode = newMode;
        if (modeChanged)
        {
            _lastUiMode = newMode;
            _isLoadingUi = true;
            IslandGapSlider.Value = newMode == IslandMode.Notch ? _workingConfig.NotchTopGap : _workingConfig.IslandTopGap;
            _isLoadingUi = false;
        }
        _workingConfig.ConcaveNotchFillets = ConcaveFilletsCheck.IsChecked == true;
        _workingConfig.NotchFilletRadius = (float)FilletRadiusSlider.Value;

        ConcaveFilletsCheck.IsEnabled = _workingConfig.Mode == IslandMode.Notch;
        FilletRadiusSlider.IsEnabled = _workingConfig.Mode == IslandMode.Notch && _workingConfig.ConcaveNotchFillets && _workingConfig.EffectiveTopMargin <= 0.5f;
        IslandGapSlider.IsEnabled = true;

        _workingConfig.SizePercent = (int)SizePercentSlider.Value;
        _workingConfig.OpenSizePercent = (int)OpenSizePercentSlider.Value;
        _workingConfig.CornersPercent = (int)CornersPercentSlider.Value;
        _workingConfig.GlassOpacityPercent = (int)GlassOpacitySlider.Value;
        _workingConfig.GlassBlurRadius = (int)GlassBlurSlider.Value;
        _workingConfig.LiveBackdropBlur = LiveBackdropBlurCheck.IsChecked == true;

        _workingConfig.MotionMode = MotionBatteryRadio.IsChecked == true
            ? MotionMode.BatterySaver
            : MotionBalancedRadio.IsChecked == true
                ? MotionMode.Balanced
                : MotionMode.Fluid;

        _workingConfig.VisualizerStyle = VizOffRadio.IsChecked == true
            ? VisualizerStyle.Off
            : VizBarsRadio.IsChecked == true
                ? VisualizerStyle.Bars
                : VisualizerStyle.Pixels;

        _workingConfig.AccentColorHex = AccentHexBox.Text.Trim();
        _workingConfig.FontFamily = GetComboValue(FontCombo, "Segoe UI");
        _workingConfig.LyricsFontFamily = GetComboValue(LyricsFontCombo, string.Empty);
        _workingConfig.AmbientAlbumArtBackground = BgAlbumRadio.IsChecked == true;

        _workingConfig.ProgressBarStyle = ProgPixelsRadio.IsChecked == true
            ? ProgressBarStyle.Pixels
            : ProgCometRadio.IsChecked == true
                ? ProgressBarStyle.Comet
                : ProgSongShapeRadio.IsChecked == true
                    ? ProgressBarStyle.SongShape
                    : ProgSimpleRadio.IsChecked == true
                        ? ProgressBarStyle.Simple
                        : ProgressBarStyle.Wave;

        _workingConfig.MonitorDeviceName = GetComboValue(MonitorCombo, string.Empty);
        _workingConfig.Placement = PlaceLeftRadio.IsChecked == true
            ? NotchPlacement.Left
            : PlaceRightRadio.IsChecked == true
                ? NotchPlacement.Right
                : NotchPlacement.Center;
        if (_workingConfig.Mode == IslandMode.Notch)
        {
            _workingConfig.NotchTopGap = (float)IslandGapSlider.Value;
        }
        else
        {
            _workingConfig.IslandTopGap = (float)IslandGapSlider.Value;
        }

        _workingConfig.RestingFace = GetComboValue(RestingFaceCombo, RestingFace.ClockDate);
        _workingConfig.Use24HourClock = Clock24HourCheck.IsChecked == true;
        _workingConfig.ShowSongTitleInClosedPill = SongTitleClosedCheck.IsChecked == true;
        _workingConfig.HiddenUntilHover = HiddenUntilHoverCheck.IsChecked == true;
        _workingConfig.ReverseMouseWheel = ReverseWheelCheck.IsChecked == true;

        _workingConfig.LaunchOnStartup = LaunchOnStartupCheck.IsChecked == true;
        _workingConfig.EnableGlassTaskbar = false;
        _workingConfig.DefaultTab = GetComboValue(DefaultTabCombo, DefaultTabMode.LastUsed);
        _workingConfig.RecordingQualityPreset = GetComboValue(RecordingQualityCombo, RecordingQualityPreset.Auto60);
        _workingConfig.EnableWebModule = ModWebCheck.IsChecked == true;
        _workingConfig.EnableAgentsModule = ModAgentsCheck.IsChecked == true;
        _workingConfig.EnableShelfModule = ModShelfCheck.IsChecked == true;
        _workingConfig.EnableClipboardModule = ModClipboardCheck.IsChecked == true;
        _workingConfig.EnableWidgetsModule = ModWidgetsCheck.IsChecked == true;
        _workingConfig.WidgetSlots = new List<WidgetKind>
        {
            GetComboValue(WidgetSlot0Combo, WidgetKind.Clock),
            GetComboValue(WidgetSlot1Combo, WidgetKind.Todo),
            GetComboValue(WidgetSlot2Combo, WidgetKind.Weather),
            GetComboValue(WidgetSlot3Combo, WidgetKind.Battery)
        };
        string chosenCity = GetComboValue(WorldClockCombo, string.Empty);
        WorldClockPreset? wcPreset = NotchConfig.WorldClockPresets
            .FirstOrDefault(p => string.Equals(p.City, chosenCity, StringComparison.OrdinalIgnoreCase));
        if (wcPreset is not null)
        {
            _workingConfig.WorldClockCity = wcPreset.City;
            _workingConfig.WorldClockTimeZoneId = wcPreset.TimeZoneId;
            _workingConfig.WorldClockOffsetHours = wcPreset.OffsetHours;
        }
        _workingConfig.EnableControlsModule = ModControlsCheck.IsChecked == true;
        _workingConfig.EnableLauncherModule = ModLauncherCheck.IsChecked == true;
        _workingConfig.EnableCallsModule = ModCallsCheck.IsChecked == true;
        _workingConfig.EnableDeckModule = ModDeckCheck.IsChecked == true;
        _workingConfig.EnablePrivacySensorDot = PrivacySensorDotCheck.IsChecked == true;
        _workingConfig.EnableLoopbackApi = LoopbackApiCheck.IsChecked == true;

        _workingConfig.EnableStatusHudPopups = EnableStatusHudCheck.IsChecked == true;
        _workingConfig.HudPopupDurationMs = (int)HudDurationSlider.Value;
        HudDurationSlider.IsEnabled = _workingConfig.EnableStatusHudPopups;

        _workingConfig.EnableNotificationMirror = EnableNotificationMirrorCheck.IsChecked == true;
        _workingConfig.NotificationPopupBanner = NotificationBannerCheck.IsChecked == true;
        NotificationStatusText.Text = _notificationStatusProvider?.Invoke() ?? string.Empty;

        _workingConfig.CaptureVisibility = CaptureVisibleRadio.IsChecked == true
            ? CaptureVisibilityMode.AlwaysVisibleInCaptures
            : CaptureHiddenRadio.IsChecked == true
                ? CaptureVisibilityMode.AlwaysHiddenFromCaptures
                : CaptureVisibilityMode.Auto;
        LiveBackdropBlurCheck.IsEnabled = true;
        GlassBlurSlider.IsEnabled = _workingConfig.UsesBackdropBlur;

        _workingConfig.FullscreenBehavior = FsPillRadio.IsChecked == true
            ? FullscreenBehavior.FloatingPill
            : FsNormalRadio.IsChecked == true
                ? FullscreenBehavior.ShowNormal
                : FsHideRadio.IsChecked == true
                    ? FullscreenBehavior.Hide
                    : FsStripRadio.IsChecked == true
                        ? FullscreenBehavior.GameStrip
                        : FullscreenBehavior.TopEdgeHandle;
        _workingConfig.DetectEveryFullscreenApp = DetectEveryFsCheck.IsChecked == true;
        _workingConfig.PillOnMaximizedWindows = PillOnMaximizedCheck.IsChecked == true;
        PillOnMaximizedCheck.IsEnabled = _workingConfig.FullscreenBehavior is FullscreenBehavior.TopEdgeHandle or FullscreenBehavior.FloatingPill;
        _workingConfig.FullscreenExcludedApps = FsExcludedAppsBox.Text.Trim();

        _workingConfig.GameStripBackground = StripNumbersRadio.IsChecked == true
            ? GameStripBackground.NumbersOnly
            : GameStripBackground.Glass;
        _workingConfig.GameStripShowFps = StripFpsCheck.IsChecked == true;
        _workingConfig.GameStripShowGpu = StripGpuCheck.IsChecked == true;
        _workingConfig.GameStripShowUsageBars = StripUsageBarsCheck.IsChecked == true;
        _workingConfig.GameStripShowNetwork = StripNetworkCheck.IsChecked == true;
        _workingConfig.GameStripShowClock = StripClockCheck.IsChecked == true;

        _workingConfig.EnableGlobalHotkeys = EnableHotkeysCheck.IsChecked == true;
        _workingConfig.HotkeyToggleIsland = HotkeyToggleBox.Text.Trim();
        _workingConfig.HotkeyHideIsland = HotkeyHideBox.Text.Trim();
        _workingConfig.HotkeyPlayPause = HotkeyPlayPauseBox.Text.Trim();
        _workingConfig.HotkeyMuteMic = HotkeyMuteMicBox.Text.Trim();
        _workingConfig.OpenDelayMs = (int)OpenDelaySlider.Value;
        _workingConfig.CollapseDelayMs = (int)CollapseDelaySlider.Value;
        _workingConfig.Smoothing = (float)SmoothingSlider.Value;

        _workingConfig.EnableSyncedLyrics = SyncedLyricsCheck.IsChecked == true;
        _workingConfig.MusicRuleMode = GetComboValue(MusicRuleCombo, MusicAppRuleMode.AllApps);
        _workingConfig.MusicAppFilterList = MusicFilterBox.Text.Trim();
        MusicFilterBox.IsEnabled = _workingConfig.MusicRuleMode != MusicAppRuleMode.AllApps;

        _workingConfig.CollapsedWidth = (float)CollapsedWidthSlider.Value;
        _workingConfig.CollapsedHeight = (float)CollapsedHeightSlider.Value;

        _isLoadingUi = true;
        ExpandedWidthSlider.Minimum = CollapsedWidthSlider.Value + 40d;
        ExpandedHeightSlider.Minimum = Math.Max(140d, CollapsedHeightSlider.Value + 40d);
        _isLoadingUi = false;

        _workingConfig.ExpandedWidth = MathF.Max(_workingConfig.CollapsedWidth + 40f, (float)ExpandedWidthSlider.Value);
        _workingConfig.ExpandedHeight = MathF.Max(_workingConfig.CollapsedHeight + 40f, (float)ExpandedHeightSlider.Value);
        _workingConfig.HorizontalOffset = (float)HorizontalOffsetSlider.Value;
        _workingConfig.VerticalOffset = (float)VerticalOffsetSlider.Value;

        UpdateValueLabels();
        ApplyAdaptiveWindowTheme(_workingConfig);
        UpdateLiveWallpaperPreview(_workingConfig);
        _onLiveUpdate(_workingConfig.Clone());
        RefreshHotkeyStatus();
    }

    private void RefreshHotkeyStatus()
    {
        if (_hotkeyStatusProvider is not null)
        {
            HotkeyStatusText.Text = $"Status: {_hotkeyStatusProvider()}";
        }
    }

    private void ApplyAdaptiveWindowTheme(NotchConfig cfg)
    {
        ThemeDefinition def = NotchThemes.Get(cfg.ThemePreset);
        bool isLight = cfg.ThemePreset == NotchThemePreset.PureWhite;

        Resources["WindowBgBrush"] = BrushFromHex(def.SettingsWindowBgHex);
        Resources["SidebarBgBrush"] = BrushFromHex(def.SettingsSidebarBgHex);
        Resources["CardBgBrush"] = BrushFromHex(def.SettingsCardBgHex);
        Resources["InputBgBrush"] = BrushFromHex(isLight ? "#E6E9F0" : "#0F1117");
        Resources["BorderBrushSubtle"] = BrushFromHex(isLight ? "#20000000" : "#1FFFFFFF");
        Resources["DividerBrush"] = BrushFromHex(isLight ? "#14000000" : "#14FFFFFF");
        Resources["HoverSurfaceBrush"] = BrushFromHex(isLight ? "#12000000" : "#14FFFFFF");
        Resources["ActiveSurfaceBrush"] = BrushFromHex(isLight ? "#1A000000" : "#1EFFFFFF");
        Resources["TextPrimaryBrush"] = BrushFromHex(isLight ? "#14161D" : "#F3F5F9");
        Resources["TextSecondaryBrush"] = BrushFromHex(isLight ? "#5B6272" : "#8C95AA");
        Resources["SegTrackBrush"] = BrushFromHex(isLight ? "#DDE1EC" : "#0C0D12");
        Resources["SegActiveBgBrush"] = BrushFromHex(isLight ? "#14161D" : "#F1EFEA");
        Resources["SegActiveFgBrush"] = BrushFromHex(isLight ? "#FFFFFF" : "#0B0C10");
        Resources["PrimaryBtnBgBrush"] = BrushFromHex(isLight ? "#14161D" : "#F1EFEA");
        Resources["PrimaryBtnFgBrush"] = BrushFromHex(isLight ? "#FFFFFF" : "#0B0C10");
        Resources["ToggleOffTrackBrush"] = BrushFromHex(isLight ? "#26000000" : "#24FFFFFF");
        Resources["ToggleOffBorderBrush"] = BrushFromHex(isLight ? "#36000000" : "#34FFFFFF");
        Resources["ToggleOffKnobBrush"] = BrushFromHex(isLight ? "#FFFFFF" : "#DCE0EA");

        // FIXED high-contrast Settings UI accent (never changes when user picks white/other notch accent colours)
        Resources["UiAccentBrush"] = BrushFromHex(isLight ? "#2563EB" : "#3B82F6");
        Resources["UiAccentSoftBrush"] = BrushFromHex(isLight ? "#182563EB" : "#1C3B82F6");
        Resources["UiAccentBorderBrush"] = BrushFromHex(isLight ? "#592563EB" : "#663B82F6");

        // Dynamic Notch Accent (only used for Pixel-M brand dot & live desktop preview)
        SKColor accent = cfg.AccentColor;
        Resources["AccentBrush"] = new SolidColorBrush(Color.FromArgb(255, accent.Red, accent.Green, accent.Blue));

        UpdateWindowBrandIcon(accent);
        UpdateTitleBarTheme(cfg);
    }

    private void UpdateTitleBarTheme(NotchConfig cfg)
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            int dark = cfg.ThemePreset == NotchThemePreset.PureWhite ? 0 : 1;
            _ = DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));

            // Enable native Windows 11 rounded corners & drop shadow for WindowStyle="None"
            int cornerPref = 2; // DWMWCP_ROUND
            _ = DwmSetWindowAttribute(hwnd, 33, ref cornerPref, sizeof(int));
        }
    }

    private void UpdateLiveWallpaperPreview(NotchConfig cfg)
    {
        bool isOpen = PreviewOpenRadio.IsChecked == true;
        bool isNotch = cfg.Mode == IslandMode.Notch && cfg.EffectiveTopMargin <= 0.5f;

        MiniRestingContent.Visibility = isOpen ? Visibility.Collapsed : Visibility.Visible;
        MiniOpenContent.Visibility = isOpen ? Visibility.Visible : Visibility.Collapsed;

        double scale = isOpen ? cfg.OpenSizePercent / 100.0 : cfg.SizePercent / 100.0;
        double baseW = isOpen ? cfg.ExpandedWidth : cfg.CollapsedWidth;
        double baseH = isOpen ? cfg.ExpandedHeight : cfg.CollapsedHeight;
        double previewMaxWidth = Math.Max(250, Math.Min(660, ActualWidth - 320));
        double shellW = Math.Clamp(baseW * scale, 130, previewMaxWidth);
        double shellH = Math.Clamp(baseH * scale, 20, 118);
        MiniPreviewShell.Width = shellW;
        MiniPreviewShell.Height = shellH;

        double baseRadius = isOpen ? cfg.ExpandedRadius : cfg.CollapsedRadius;
        double r = Math.Clamp(baseRadius * scale * (cfg.CornersPercent / 100.0), 0, Math.Min(shellW / 2.0, shellH / (isNotch ? 1.0 : 2.0)));
        double topMargin = isNotch ? 0 : Math.Clamp(cfg.EffectiveTopMargin, 4, 24);
        MiniPreviewShell.CornerRadius = isNotch ? new CornerRadius(0, 0, r, r) : new CornerRadius(r);
        MiniPreviewShell.Margin = new Thickness(0, topMargin, 0, 0);
        MiniPreviewShell.BorderThickness = isNotch ? new Thickness(1, 0, 1, 1) : new Thickness(1);

        MiniPreviewGlassTint.Width = shellW;
        MiniPreviewGlassTint.Height = shellH;
        MiniPreviewGlassTint.Margin = new Thickness(0, topMargin, 0, 0);
        MiniPreviewGlassTint.Visibility = cfg.UsesBackdropBlur ? Visibility.Visible : Visibility.Collapsed;
        MiniPreviewGlassTint.CornerRadius = isNotch ? new CornerRadius(0, 0, r, r) : new CornerRadius(r);

        SKColor bg = cfg.BackgroundColor;
        SKColor border = cfg.BorderColor;
        SKColor accent = cfg.AccentColor;
        SKColor text = cfg.TextColor;

        MiniPreviewShell.Background = new SolidColorBrush(Color.FromArgb(bg.Alpha, bg.Red, bg.Green, bg.Blue));
        MiniPreviewShell.BorderBrush = new SolidColorBrush(Color.FromArgb(border.Alpha, border.Red, border.Green, border.Blue));
        MiniProgressFill.Background = new SolidColorBrush(Color.FromArgb(255, accent.Red, accent.Green, accent.Blue));
        MiniAlbumArt.Background = new SolidColorBrush(Color.FromArgb(145, accent.Red, accent.Green, accent.Blue));
        MiniTrackTitle.Foreground = new SolidColorBrush(Color.FromArgb(245, text.Red, text.Green, text.Blue));
        MiniTrackArtist.Foreground = new SolidColorBrush(Color.FromArgb(180, text.Red, text.Green, text.Blue));
    }

    private static SolidColorBrush BrushFromHex(string hex)
    {
        SKColor c = NotchConfig.ParseColor(hex, new SKColor(17, 18, 24, 255));
        return new SolidColorBrush(Color.FromArgb(c.Alpha, c.Red, c.Green, c.Blue));
    }

    private void NavCategoryChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        PageGeneral.Visibility = NavGeneral.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageAppearance.Visibility = NavAppearance.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageIsland.Visibility = NavIsland.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageGaming.Visibility = NavGaming.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageMusicRules.Visibility = NavMusicRules.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageKeys.Visibility = NavKeys.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageDimensions.Visibility = NavDimensions.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageHelp.Visibility = NavHelp.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageAbout.Visibility = NavAbout.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PreviewWallpaperCard.Visibility = NavHelp.IsChecked == true || NavAbout.IsChecked == true
            ? Visibility.Collapsed
            : Visibility.Visible;

        PageTitleText.Text = NavGeneral.IsChecked == true ? "General"
            : NavAppearance.IsChecked == true ? "Appearance"
            : NavIsland.IsChecked == true ? "Island"
            : NavGaming.IsChecked == true ? "Gaming"
            : NavMusicRules.IsChecked == true ? "Music & Rules"
            : NavKeys.IsChecked == true ? "Shortcuts"
            : NavHelp.IsChecked == true ? "Help"
            : NavAbout.IsChecked == true ? "About"
            : "Dimensions";

        SettingsScrollViewer.ScrollToTop();
    }

    private void OpenExternalLinkClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string url })
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            AboutStatusText.Visibility = Visibility.Collapsed;
        }
        catch
        {
            CopyLinkForFallback(url, "Could not open the browser. Link copied to clipboard.");
        }
    }

    private void CopySocialLinkClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url })
        {
            CopyLinkForFallback(url, "Link copied to clipboard.");
        }
    }

    private void CopyLinkForFallback(string url, string successText)
    {
        try
        {
            Clipboard.SetText(url);
            AboutStatusText.Text = successText;
        }
        catch
        {
            AboutStatusText.Text = url;
        }

        AboutStatusText.Visibility = Visibility.Visible;
    }

    private async void AboutCheckUpdatesClicked(object sender, RoutedEventArgs e)
    {
        AboutCheckUpdatesBtn.IsEnabled = false;
        AboutUpdateStatusText.Text = "Checking GitHub Releases…";
        AboutUpdateStatusText.Visibility = Visibility.Visible;

        UpdateCheckResult res = await UpdateService.CheckForUpdateAsync();
        AboutCheckUpdatesBtn.IsEnabled = true;

        if (!string.IsNullOrWhiteSpace(res.ErrorMessage))
        {
            AboutUpdateStatusText.Text = res.ErrorMessage;
        }
        else if (res.IsUpdateAvailable)
        {
            AboutUpdateStatusText.Text = $"Update available: v{res.LatestVersion}. Open Settings, General to install it.";
        }
        else
        {
            AboutUpdateStatusText.Text = $"You're up to date (latest on GitHub: v{res.LatestVersion}).";
        }
    }

    private void OpenConfigFolderClicked(object sender, RoutedEventArgs e)
    {
        string? dir = Path.GetDirectoryName(ConfigStore.ConfigPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
    }

    private void OpenLogsFolderClicked(object sender, RoutedEventArgs e)
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MyNotch",
            "logs");
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
    }

    private void HeaderPinOpenChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        bool open = HeaderPinOpenCheck.IsChecked == true;
        if (open != (PreviewOpenRadio.IsChecked == true))
        {
            if (open) PreviewOpenRadio.IsChecked = true;
            else PreviewRestingRadio.IsChecked = true;
        }
    }

    private void ExportConfigClicked(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export MyNotch Profile",
            Filter = "MyNotch Profile (*.json)|*.json",
            FileName = $"mynotch-profile-{DateTime.Now:yyyyMMdd}.json"
        };
        if (dlg.ShowDialog() != true) return;

        var copy = _workingConfig.Clone();
        copy.Normalize();
        string json = System.Text.Json.JsonSerializer.Serialize(copy, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        });
        File.WriteAllText(dlg.FileName, json);
        ManagementStatusText.Text = $"Exported profile to {Path.GetFileName(dlg.FileName)}.";
    }

    private void ImportConfigClicked(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import MyNotch Profile",
            Filter = "JSON Profile (*.json)|*.json"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            string json = File.ReadAllText(dlg.FileName);
            var imported = System.Text.Json.JsonSerializer.Deserialize<NotchConfig>(json, new System.Text.Json.JsonSerializerOptions
            {
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            });
            if (imported is null)
            {
                ManagementStatusText.Text = "Selected file did not contain a valid MyNotch profile.";
                return;
            }
            imported.MigrateIfNeeded();
            imported.Normalize();
            _workingConfig = imported;
            LoadConfigIntoUi(_workingConfig);
            ApplyAdaptiveWindowTheme(_workingConfig);
            UpdateLiveWallpaperPreview(_workingConfig);
            _onLiveUpdate(_workingConfig.Clone());
            ManagementStatusText.Text = $"Imported {Path.GetFileName(dlg.FileName)} — click Save & Close to keep permanently.";
        }
        catch (Exception ex)
        {
            ManagementStatusText.Text = $"Import failed: {ex.Message}";
        }
    }

    private void SaveDiagnosticsClicked(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save MyNotch Diagnostics Report",
            Filter = "Text Report (*.txt)|*.txt",
            FileName = $"mynotch-diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.txt"
        };
        if (dlg.ShowDialog() != true) return;

        string logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyNotch", "logs", "app.log");
        string logTail = File.Exists(logPath)
            ? string.Join(Environment.NewLine, File.ReadLines(logPath).TakeLast(80))
            : "(no app.log entries)";

        var sanitizedCfg = _workingConfig.Clone();
        sanitizedCfg.WebBookmarks = new List<WebBookmarkConfig>();
        string cfgJson = System.Text.Json.JsonSerializer.Serialize(sanitizedCfg, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        });

        string report = $"""
            MyNotch Diagnostics Report
            Generated: {DateTimeOffset.Now:O}
            OS: {Environment.OSVersion}
            Runtime: {Environment.Version}
            Monitors: {MonitorService.GetMonitors().Count}

            --- Current Config (Bookmarks/Secrets Redacted) ---
            {cfgJson}

            --- Recent app.log (Last 80 lines) ---
            {logTail}
            """;

        File.WriteAllText(dlg.FileName, report);
        ManagementStatusText.Text = $"Saved diagnostics report to {Path.GetFileName(dlg.FileName)}.";
    }

    private void AddReminderClicked(object sender, RoutedEventArgs e)
    {
        string title = ReminderTitleBox.Text.Trim();
        if (!int.TryParse(ReminderMinutesBox.Text.Trim(), out int mins) || mins < 1)
        {
            mins = 5;
        }
        _onAddReminder?.Invoke(string.IsNullOrEmpty(title) ? "Reminder" : title, mins);
        NotificationStatusText.Text = $"Added \"{(string.IsNullOrEmpty(title) ? "Reminder" : title)}\" in {mins} min.";
    }

    private void TestNotificationClicked(object sender, RoutedEventArgs e) => _onTestNotification?.Invoke();

    private void TestHudClicked(object sender, RoutedEventArgs e) => _onTestHud?.Invoke();

    private void WidgetPresetClassicClicked(object sender, RoutedEventArgs e) =>
        ApplyWidgetPreset(WidgetKind.Clock, WidgetKind.Todo, WidgetKind.Weather, WidgetKind.Battery);

    private void WidgetPresetFocusStatsClicked(object sender, RoutedEventArgs e) =>
        ApplyWidgetPreset(WidgetKind.Calendar, WidgetKind.Focus, WidgetKind.Weather, WidgetKind.PcStats);

    private void ApplyWidgetPreset(WidgetKind s0, WidgetKind s1, WidgetKind s2, WidgetKind s3)
    {
        _isLoadingUi = true;
        SelectComboValue(WidgetSlot0Combo, s0);
        SelectComboValue(WidgetSlot1Combo, s1);
        SelectComboValue(WidgetSlot2Combo, s2);
        SelectComboValue(WidgetSlot3Combo, s3);
        _isLoadingUi = false;
        PushLiveConfig();
    }

    private async void EnableLocalWeatherClicked(object sender, RoutedEventArgs e)
    {
        EnableLocalWeatherButton.IsEnabled = false;
        LocalWeatherStatusText.Text = "Waiting for Windows location permission…";
        try
        {
            LocalWeatherStatusText.Text = _onEnableLocalWeather is null
                ? "Local weather is unavailable."
                : await _onEnableLocalWeather();
        }
        catch
        {
            LocalWeatherStatusText.Text = "Could not enable local weather.";
        }
        finally
        {
            EnableLocalWeatherButton.IsEnabled = true;
        }
    }

    private (RadioButton Nav, StackPanel Page)[] GetSettingsPages() =>
    [
        (NavGeneral, PageGeneral),
        (NavAppearance, PageAppearance),
        (NavIsland, PageIsland),
        (NavGaming, PageGaming),
        (NavMusicRules, PageMusicRules),
        (NavKeys, PageKeys),
        (NavDimensions, PageDimensions)
    ];

    private void SearchTextChanged(object sender, TextChangedEventArgs e)
    {
        string q = SearchBox.Text.Trim();
        bool empty = string.IsNullOrEmpty(q);
        SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        SearchShortcutBadge.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

        (RadioButton Nav, StackPanel Page)[] pages = GetSettingsPages();

        if (empty)
        {
            foreach (var (_, page) in pages)
            {
                foreach (object child in page.Children)
                {
                    if (child is UIElement el)
                    {
                        el.Visibility = Visibility.Visible;
                    }
                }
            }
            return;
        }

        RadioButton? currentNav = pages.FirstOrDefault(p => p.Nav.IsChecked == true).Nav;
        bool currentHasMatches = false;
        RadioButton? firstMatchNav = null;

        foreach (var (nav, page) in pages)
        {
            int pageMatches = 0;
            TextBlock? pendingHeader = null;
            bool pendingHeaderUsed = false;

            foreach (object child in page.Children)
            {
                if (child is TextBlock header)
                {
                    pendingHeader = header;
                    pendingHeader.Visibility = Visibility.Collapsed;
                    pendingHeaderUsed = false;
                }
                else if (child is Border card)
                {
                    bool match = DoesCardMatchSearch(card, q);
                    card.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                    if (match)
                    {
                        pageMatches++;
                        if (pendingHeader is not null && !pendingHeaderUsed)
                        {
                            pendingHeader.Visibility = Visibility.Visible;
                            pendingHeaderUsed = true;
                        }
                    }
                }
            }

            if (pageMatches > 0)
            {
                firstMatchNav ??= nav;
                if (nav == currentNav)
                {
                    currentHasMatches = true;
                }
            }
        }

        if (!currentHasMatches && firstMatchNav is not null)
        {
            firstMatchNav.IsChecked = true;
        }
    }

    private static bool DoesCardMatchSearch(Border card, string query)
    {
        if (card.Tag is string tags && tags.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return ContainsMatchingText(card, query);
    }

    private static bool ContainsMatchingText(DependencyObject root, string query)
    {
        if (root is TextBlock tb && !string.IsNullOrEmpty(tb.Text) &&
            tb.Text.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (root is ContentControl cc && cc.Content is string contentText &&
            contentText.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject dep && ContainsMatchingText(dep, query))
            {
                return true;
            }
        }

        return false;
    }

    private void PreviewModeChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        bool isOpen = PreviewOpenRadio.IsChecked == true;
        if (HeaderPinOpenCheck.IsChecked != isOpen)
        {
            HeaderPinOpenCheck.IsChecked = isOpen;
        }
        UpdateLiveWallpaperPreview(_workingConfig);
        _onPreviewExpandedChanged(isOpen);
    }

    private void SurfacePresetChecked(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi || !IsLoaded || sender is not RadioButton { Tag: NotchThemePreset preset })
        {
            return;
        }

        _isLoadingUi = true;
        NotchThemes.ApplyTo(_workingConfig, preset, preserveAccent: true);
        GlassOpacitySlider.Value = _workingConfig.GlassOpacityPercent;
        GlassBlurSlider.Value = _workingConfig.GlassBlurRadius;
        GlassBlurSlider.IsEnabled = _workingConfig.UsesBackdropBlur;
        AccentHexBox.Text = _workingConfig.AccentColorHex;
        SyncAccentCircleSelection(_workingConfig.AccentColorHex);
        GlassSettingsPanel.Visibility = IsTranslucentSurface(preset)
            ? Visibility.Visible
            : Visibility.Collapsed;
        _isLoadingUi = false;

        PushLiveConfig();
    }

    private static bool IsTranslucentSurface(NotchThemePreset preset) =>
        preset is NotchThemePreset.Glass
            or NotchThemePreset.Acrylic
            or NotchThemePreset.CandyGlass
            or NotchThemePreset.Rose
            or NotchThemePreset.Lavender
            or NotchThemePreset.Peach
            or NotchThemePreset.Sakura;

    private void AccentSwatchChecked(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi || !IsLoaded || sender is not RadioButton { Tag: string hex })
        {
            return;
        }

        _isLoadingUi = true;
        AccentHexBox.Text = hex;
        _isLoadingUi = false;
        PushLiveConfig();
    }

    private void ControlChanged(object sender, RoutedEventArgs e) => PushLiveConfig();
    private void OpenSetupWizardClicked(object sender, RoutedEventArgs e) => _onOpenSetupWizard?.Invoke();
    private void SliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => PushLiveConfig();
    private void ComboSelectionChanged(object sender, SelectionChangedEventArgs e) => PushLiveConfig();
    private void TextBoxChanged(object sender, TextChangedEventArgs e) => PushLiveConfig();

    private void ColorHexChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingUi || !IsLoaded)
        {
            return;
        }

        _isLoadingUi = true;
        SyncAccentCircleSelection(AccentHexBox.Text.Trim());
        _isLoadingUi = false;
        PushLiveConfig();
    }

    private void ResetDefaultsClicked(object sender, RoutedEventArgs e)
    {
        _workingConfig = new NotchConfig();
        LoadConfigIntoUi(_workingConfig);
        ApplyAdaptiveWindowTheme(_workingConfig);
        UpdateLiveWallpaperPreview(_workingConfig);
        _onLiveUpdate(_workingConfig.Clone());
    }

    private void SaveClicked(object sender, RoutedEventArgs e)
    {
        _onSave(_workingConfig.Clone());
        _saved = true;
        Close();
    }

    private void CancelClicked(object sender, RoutedEventArgs e)
    {
        _saved = false;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_isAppShuttingDown)
        {
            _onPreviewExpandedChanged(false);
            if (!_saved)
            {
                _onLiveUpdate(_originalConfig.Clone());
            }

            _saved = false;
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }

    private async void CheckUpdatesClicked(object sender, RoutedEventArgs e)
    {
        if (_isUpdating) return;
        CheckUpdatesBtn.IsEnabled = false;
        InstallUpdateBtn.Visibility = Visibility.Collapsed;
        UpdateNotesPanel.Visibility = Visibility.Collapsed;
        UpdateVersionTitle.Text = $"MyNotch v{UpdateService.NormalizeVersionString(AppRegistrationService.GetCurrentVersion())}";
        UpdateStatusText.Text = "Checking GitHub Releases…";

        UpdateCheckResult res = await UpdateService.CheckForUpdateAsync();
        _latestUpdate = res;
        CheckUpdatesBtn.IsEnabled = true;

        if (!string.IsNullOrWhiteSpace(res.ErrorMessage))
        {
            UpdateStatusText.Text = res.ErrorMessage;
            return;
        }

        if (res.IsUpdateAvailable)
        {
            UpdateVersionTitle.Text = $"Update available: v{res.LatestVersion} (installed v{res.CurrentVersion})";
            UpdateStatusText.Text = "Ready to download, verify SHA-256, and update automatically.";
            InstallUpdateBtn.Content = $"Update to v{res.LatestVersion}";
            InstallUpdateBtn.Visibility = Visibility.Visible;
            if (!string.IsNullOrWhiteSpace(res.ReleaseNotes))
            {
                UpdateNotesHeader.Text = string.IsNullOrWhiteSpace(res.ReleaseTitle) ? $"What's new in v{res.LatestVersion}" : res.ReleaseTitle;
                UpdateNotesText.Text = res.ReleaseNotes;
                UpdateNotesPanel.Visibility = Visibility.Visible;
            }
        }
        else
        {
            UpdateVersionTitle.Text = $"MyNotch v{res.CurrentVersion}";
            UpdateStatusText.Text = $"You're up to date (latest on GitHub: v{res.LatestVersion}).";
        }
    }

    private async void InstallUpdateClicked(object sender, RoutedEventArgs e)
    {
        if (_isUpdating || _latestUpdate is null || !_latestUpdate.IsUpdateAvailable) return;
        _isUpdating = true;
        CheckUpdatesBtn.IsEnabled = false;
        InstallUpdateBtn.IsEnabled = false;
        UpdateProgressPanel.Visibility = Visibility.Visible;
        UpdateProgressBar.Value = 2;
        UpdateProgressLabel.Text = $"Starting download for v{_latestUpdate.LatestVersion}…";

        var progress = new Progress<(int Percent, string Status)>(p =>
        {
            UpdateProgressBar.Value = p.Percent;
            UpdateProgressLabel.Text = p.Status;
        });

        var (ok, message) = await UpdateService.DownloadAndApplyUpdateAsync(_latestUpdate, progress);
        if (ok)
        {
            UpdateStatusText.Text = message;
            UpdateProgressBar.Value = 100;
            UpdateProgressLabel.Text = message;
            await Task.Delay(450);
            Application.Current.Shutdown();
            return;
        }

        _isUpdating = false;
        CheckUpdatesBtn.IsEnabled = true;
        InstallUpdateBtn.IsEnabled = true;
        UpdateProgressPanel.Visibility = Visibility.Collapsed;
        UpdateStatusText.Text = message;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);
}
