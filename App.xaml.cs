using System.Windows;
using System.Windows.Threading;
using MyNotch.Models;
using MyNotch.Services;
using MyNotch.UI;
using MyNotch.Windowing;

namespace MyNotch;

public partial class App : Application
{
    private NotchConfig _config = new();
    private NotchWindow? _notchWindow;
    private TrayIcon? _trayIcon;
    private MediaService? _mediaService;
    private SettingsWindow? _settingsWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        _config = ConfigStore.Load();

        _notchWindow = new NotchWindow(_config);
        _notchWindow.SettingsRequested += () => Dispatcher.BeginInvoke(OpenSettings);

        _mediaService = new MediaService(Dispatcher);
        _mediaService.StateChanged += state => _notchWindow?.UpdateMediaState(state);

        _notchWindow.PlayPauseRequested += () => _ = _mediaService.TogglePlayPauseAsync();
        _notchWindow.NextRequested += () => _ = _mediaService.NextAsync();
        _notchWindow.PreviousRequested += () => _ = _mediaService.PreviousAsync();
        _notchWindow.SeekRequested += ratio => _ = _mediaService.SeekToRatioAsync(ratio);

        _ = _mediaService.InitializeAsync();

        _trayIcon = new TrayIcon("MyNotch");
        _trayIcon.OpenSettingsRequested += () => Dispatcher.BeginInvoke(OpenSettings);
        _trayIcon.ToggleModeRequested += () => Dispatcher.BeginInvoke(ToggleMode);
        _trayIcon.ExitRequested += () => Dispatcher.BeginInvoke(ExitApp);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            $"Unexpected error:\n{e.Exception.Message}",
            "MyNotch Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        Services.AppLog.Write("Unhandled dispatcher exception", e.Exception);
    }

    private void OpenSettings()
    {
        if (_settingsWindow is { IsVisible: true })
        {
            if (_settingsWindow.WindowState == WindowState.Minimized)
            {
                _settingsWindow.WindowState = WindowState.Normal;
            }
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(
            _config,
            onLiveUpdate: updated => _notchWindow?.UpdateConfig(updated),
            onSave: saved =>
            {
                _config = saved;
                ConfigStore.Save(_config);
                _notchWindow?.UpdateConfig(_config);
            },
            onPreviewExpandedChanged: pinned => _notchWindow?.SetPinnedExpanded(pinned));

        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void ToggleMode()
    {
        _config.Mode = _config.Mode == IslandMode.Notch ? IslandMode.Island : IslandMode.Notch;
        ConfigStore.Save(_config);
        _notchWindow?.UpdateConfig(_config);
    }

    private void ExitApp()
    {
        _settingsWindow?.Close();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayIcon?.Dispose();
        _trayIcon = null;

        _mediaService?.Dispose();
        _mediaService = null;

        _notchWindow?.Dispose();
        _notchWindow = null;

        base.OnExit(e);
    }
}
