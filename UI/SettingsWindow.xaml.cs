using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MyNotch.Models;
using SkiaSharp;

namespace MyNotch.UI;

public partial class SettingsWindow : Window
{
    private readonly NotchConfig _originalConfig;
    private readonly Action<NotchConfig> _onLiveUpdate;
    private readonly Action<NotchConfig> _onSave;
    private readonly Action<bool> _onPreviewExpandedChanged;

    private NotchConfig _workingConfig = new();
    private bool _isLoadingUi = true;
    private bool _saved;

    public SettingsWindow(
        NotchConfig currentConfig,
        Action<NotchConfig> onLiveUpdate,
        Action<NotchConfig> onSave,
        Action<bool> onPreviewExpandedChanged)
    {
        _isLoadingUi = true;
        InitializeComponent();

        _originalConfig = currentConfig.Clone();
        _workingConfig = currentConfig.Clone();
        _onLiveUpdate = onLiveUpdate;
        _onSave = onSave;
        _onPreviewExpandedChanged = onPreviewExpandedChanged;

        LoadConfigIntoUi(_workingConfig);
    }

    private void LoadConfigIntoUi(NotchConfig cfg)
    {
        _isLoadingUi = true;

        NotchModeRadio.IsChecked = cfg.Mode == IslandMode.Notch;
        IslandModeRadio.IsChecked = cfg.Mode == IslandMode.Island;

        IslandGapSlider.Value = cfg.IslandTopGap;
        IslandGapSlider.IsEnabled = cfg.Mode == IslandMode.Island;
        HorizontalOffsetSlider.Value = cfg.HorizontalOffset;
        VerticalOffsetSlider.Value = cfg.VerticalOffset;

        CollapsedWidthSlider.Value = cfg.CollapsedWidth;
        CollapsedHeightSlider.Value = cfg.CollapsedHeight;
        CollapsedRadiusSlider.Value = cfg.CollapsedRadius;
        ExpandedWidthSlider.Minimum = CollapsedWidthSlider.Value + 20d;
        ExpandedHeightSlider.Minimum = Math.Max(90d, CollapsedHeightSlider.Value + 20d);
        ExpandedWidthSlider.Value = cfg.ExpandedWidth;
        ExpandedHeightSlider.Value = cfg.ExpandedHeight;
        ExpandedRadiusSlider.Value = cfg.ExpandedRadius;

        BgHexBox.Text = cfg.BackgroundColorHex;
        BorderHexBox.Text = cfg.BorderColorHex;
        AccentHexBox.Text = cfg.AccentColorHex;
        TextHexBox.Text = cfg.TextColorHex;

        SmoothingSlider.Value = cfg.Smoothing;
        CollapseDelaySlider.Value = cfg.CollapseDelayMs;

        UpdateValueLabelsAndSwatches();
        _isLoadingUi = false;
    }

    private void UpdateValueLabelsAndSwatches()
    {
        IslandGapValue.Text = $"{(int)IslandGapSlider.Value} px";
        HorizontalOffsetValue.Text = $"{(int)HorizontalOffsetSlider.Value} px";
        VerticalOffsetValue.Text = $"{(int)VerticalOffsetSlider.Value} px";

        CollapsedWidthValue.Text = $"{(int)CollapsedWidthSlider.Value} px";
        CollapsedHeightValue.Text = $"{(int)CollapsedHeightSlider.Value} px";
        CollapsedRadiusValue.Text = $"{(int)CollapsedRadiusSlider.Value} px";
        ExpandedWidthValue.Text = $"{(int)ExpandedWidthSlider.Value} px";
        ExpandedHeightValue.Text = $"{(int)ExpandedHeightSlider.Value} px";
        ExpandedRadiusValue.Text = $"{(int)ExpandedRadiusSlider.Value} px";

        SmoothingValue.Text = $"{SmoothingSlider.Value:0.00}";
        CollapseDelayValue.Text = $"{(int)CollapseDelaySlider.Value} ms";

        UpdateSwatch(BgSwatch, _workingConfig.BackgroundColor);
        UpdateSwatch(BorderSwatch, _workingConfig.BorderColor);
        UpdateSwatch(AccentSwatch, _workingConfig.AccentColor);
        UpdateSwatch(TextSwatch, _workingConfig.TextColor);
    }

    private static void UpdateSwatch(Border swatch, SKColor color)
    {
        swatch.Background = new SolidColorBrush(Color.FromArgb(color.Alpha, color.Red, color.Green, color.Blue));
    }

    private void PushLiveConfig()
    {
        if (_isLoadingUi || !IsLoaded)
        {
            return;
        }

        _workingConfig.Mode = IslandModeRadio.IsChecked == true ? IslandMode.Island : IslandMode.Notch;
        IslandGapSlider.IsEnabled = _workingConfig.Mode == IslandMode.Island;

        _workingConfig.IslandTopGap = (float)IslandGapSlider.Value;
        _workingConfig.HorizontalOffset = (float)HorizontalOffsetSlider.Value;
        _workingConfig.VerticalOffset = (float)VerticalOffsetSlider.Value;

        _workingConfig.CollapsedWidth = (float)CollapsedWidthSlider.Value;
        _workingConfig.CollapsedHeight = (float)CollapsedHeightSlider.Value;
        _workingConfig.CollapsedRadius = (float)CollapsedRadiusSlider.Value;
        _isLoadingUi = true;
        ExpandedWidthSlider.Minimum = CollapsedWidthSlider.Value + 20d;
        ExpandedHeightSlider.Minimum = Math.Max(90d, CollapsedHeightSlider.Value + 20d);
        _isLoadingUi = false;
        _workingConfig.ExpandedWidth = MathF.Max(_workingConfig.CollapsedWidth + 20f, (float)ExpandedWidthSlider.Value);
        _workingConfig.ExpandedHeight = MathF.Max(_workingConfig.CollapsedHeight + 20f, (float)ExpandedHeightSlider.Value);
        _workingConfig.ExpandedRadius = (float)ExpandedRadiusSlider.Value;

        _workingConfig.BackgroundColorHex = BgHexBox.Text.Trim();
        _workingConfig.BorderColorHex = BorderHexBox.Text.Trim();
        _workingConfig.AccentColorHex = AccentHexBox.Text.Trim();
        _workingConfig.TextColorHex = TextHexBox.Text.Trim();

        _workingConfig.Smoothing = (float)SmoothingSlider.Value;
        _workingConfig.CollapseDelayMs = (int)CollapseDelaySlider.Value;

        UpdateValueLabelsAndSwatches();
        _onLiveUpdate(_workingConfig.Clone());
    }

    private void ModeRadioChanged(object sender, RoutedEventArgs e) => PushLiveConfig();
    private void SliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => PushLiveConfig();
    private void ColorHexChanged(object sender, TextChangedEventArgs e) => PushLiveConfig();

    private void PreviewExpandedChanged(object sender, RoutedEventArgs e)
    {
        _onPreviewExpandedChanged(PreviewExpandedCheck.IsChecked == true);
    }

    private void ApplyPreset(string bg, string border, string accent, string text)
    {
        _isLoadingUi = true;
        BgHexBox.Text = bg;
        BorderHexBox.Text = border;
        AccentHexBox.Text = accent;
        TextHexBox.Text = text;
        _isLoadingUi = false;
        PushLiveConfig();
    }

    private void ApplyObsidianPreset(object sender, RoutedEventArgs e) =>
        ApplyPreset("#F00F0F12", "#24FFFFFF", "#FF4F8CFF", "#EBEBF0");

    private void ApplyMidnightPreset(object sender, RoutedEventArgs e) =>
        ApplyPreset("#EB0D1526", "#307AA2FF", "#FF66B2FF", "#F0F4FF");

    private void ApplyEmeraldPreset(object sender, RoutedEventArgs e) =>
        ApplyPreset("#EC0C1914", "#3034D399", "#FF34D399", "#ECFFF6");

    private void ApplyRosePreset(object sender, RoutedEventArgs e) =>
        ApplyPreset("#EC1C1016", "#30FB7185", "#FFFB7185", "#FFF1F4");

    private void ResetDefaultsClicked(object sender, RoutedEventArgs e)
    {
        _workingConfig = new NotchConfig();
        LoadConfigIntoUi(_workingConfig);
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
        _onPreviewExpandedChanged(false);
        if (!_saved)
        {
            _onLiveUpdate(_originalConfig.Clone());
        }

        base.OnClosing(e);
    }
}
