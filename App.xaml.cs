using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using MyNotch.Models;
using MyNotch.Rendering;
using MyNotch.Services;
using MyNotch.UI;
using MyNotch.Windowing;

namespace MyNotch;

public partial class App : Application
{
    private const string InstanceMutexName = @"Local\MyNotch_MainInstance";
    private const string ActivateEventName = @"Local\MyNotch_ActivateSettings";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private CancellationTokenSource? _activateCts;
    private NotchConfig _config = new();
    private NotchWindow? _notchWindow;
    private TrayIcon? _trayIcon;
    private MediaService? _mediaService;
    private SystemStatusService? _systemStatusService;
    private LocalWeatherService? _localWeatherService;
    private LyricsService? _lyricsService;
    private QuickControlsService? _controlsService;
    private NotificationReminderService? _notificationService;
    private FullscreenMonitorService? _fullscreenService;
    private GlobalHotkeyService? _hotkeyService;
    private ClipboardHistoryService? _clipboardService;
    private FileShelfService? _shelfService;
    private PhoneQrPopoverWindow? _phoneQrPopover;
    private CallsPrivacyService? _callsService;
    private FocusTimerService? _focusTimerService;
    private LauncherCaptureService? _launcherService;
    private AgentsLoopbackService? _agentsService;
    private WebDrawerService? _webDrawerService;
    private PcDeckService? _pcDeckService;
    private TaskbarAppService? _taskbarService;
    private bool _taskbarAppsEnabled;
    private SettingsWindow? _settingsWindow;
    private OnboardingWindow? _onboardingWindow;
    private WhatsNewWindow? _whatsNewWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        RuntimeShield.EnforceReleaseGuards();
        if (e.Args.Length >= 2 &&
            string.Equals(e.Args[0], "--taskbar-watchdog", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(e.Args[1], out int parentPid))
        {
            RunTaskbarWatchdogAndExit(parentPid);
            return;
        }

        if (e.Args.Any(a =>
                string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "/uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnLastWindowClose;
            var uninstaller = new UninstallWindow();
            MainWindow = uninstaller;
            uninstaller.Show();
            uninstaller.Activate();
            return;
        }

        base.OnStartup(e);

        _instanceMutex = new Mutex(true, InstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            // Another instance is already running (e.g. user clicked MyNotch in Windows Search) -> open Settings
            try
            {
                using var existingEvt = EventWaitHandle.OpenExisting(ActivateEventName);
                existingEvt.Set();
            }
            catch
            {
            }

            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown();
            return;
        }

        StartSingleInstanceActivationListener();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnCurrentDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        _config = ConfigStore.Load();
        _config.EnableGlassTaskbar = false;
        TaskbarAppService.ForceShowNativeTaskbar();

        // Keep Windows Search / Start Menu shortcut & Installed Apps uninstall entry up to date
        Task.Run(() => AppRegistrationService.EnsureRegistered());

        _notchWindow = new NotchWindow(_config);
        _notchWindow.SettingsRequested += () => Dispatcher.BeginInvoke(OpenSettings);
        _notchWindow.PaletteToggleRequested += () => Dispatcher.BeginInvoke(HandlePaletteToggle);
        _notchWindow.ModeToggleRequested += () => Dispatcher.BeginInvoke(ToggleMode);
        _notchWindow.ExpandedStateChanged += () => Dispatcher.BeginInvoke(SyncAuxiliaryServices);
        _notchWindow.LyricsVisibilityChanged += () => Dispatcher.BeginInvoke(RefreshLyricsIfNeeded);

        _systemStatusService = new SystemStatusService(Dispatcher);
        _systemStatusService.StatusUpdated += status =>
        {
            _notchWindow?.UpdateSystemStatus(status);
            _pcDeckService?.UpdateSystemStatus(status);
        };
        _notchWindow.UpdateSystemStatus(_systemStatusService.Current);
        _localWeatherService = new LocalWeatherService(Dispatcher, _systemStatusService);

        _lyricsService = new LyricsService(Dispatcher);
        _lyricsService.LyricsUpdated += lyrics => _notchWindow?.UpdateLyrics(lyrics);

        _controlsService = new QuickControlsService(Dispatcher);
        _controlsService.UpdateConfig(_config);
        _controlsService.StateChanged += state =>
        {
            _notchWindow?.UpdateControlsState(state);
            _pcDeckService?.UpdateControls(state);
            _notificationService?.UpdateConfig(_config, state.DoNotDisturb);
        };
        _controlsService.HudChanged += hud => _notchWindow?.UpdateHudPopup(hud);
        _controlsService.ScreenshotTriggerDetected += () => _notchWindow?.ActivateTemporaryScreenshotVisibility();
        _notchWindow.UpdateControlsState(_controlsService.Current);

        _notificationService = new NotificationReminderService(Dispatcher);
        _notificationService.UpdateConfig(_config, _controlsService.Current.DoNotDisturb);
        _notificationService.FeedChanged += feed =>
        {
            _notchWindow?.UpdateNotificationsState(feed);
        };
        _notchWindow.UpdateNotificationsState(_notificationService.Current);

        _notchWindow.VolumeSetRequested += pct => _controlsService?.SetVolumePercent(pct);
        _notchWindow.VolumeMuteToggleRequested += () => _controlsService?.ToggleMute();
        _notchWindow.BrightnessSetRequested += pct => _controlsService?.SetBrightnessPercent(pct);
        _notchWindow.OutputDeviceCycleRequested += () => _controlsService?.CycleOutputDevice();
        _notchWindow.WifiToggleRequested += () => _ = _controlsService?.ToggleWifiAsync();
        _notchWindow.BluetoothToggleRequested += () => _ = _controlsService?.ToggleBluetoothAsync();
        _notchWindow.DndToggleRequested += () => _controlsService?.ToggleDoNotDisturb();
        _notchWindow.NightLightToggleRequested += () => _controlsService?.ToggleNightLight();
        _notchWindow.PowerModeCycleRequested += () => _controlsService?.CyclePowerMode();
        _notchWindow.PowerModeSetRequested += mode => _controlsService?.SetPowerMode(mode);
        _notchWindow.QuickReminderAddRequested += (title, mins) => _notificationService?.AddReminder(title, mins);
        _notchWindow.ReminderCompleteRequested += id => _notificationService?.CompleteReminder(id);
        _notchWindow.ReminderSnoozeRequested += id => _notificationService?.SnoozeReminder(id, 5);
        _notchWindow.NotificationDismissRequested += id => _notificationService?.DismissNotification(id);
        _notchWindow.NotificationAppLaunchRequested += id => _notificationService?.OpenNotificationApp(id);
        _notchWindow.ClearAllNotificationsRequested += () => _notificationService?.ClearAllNotifications();
        _notchWindow.DismissBannerRequested += () => _notificationService?.DismissActiveBanner();
        _notchWindow.BannerHoverChanged += hovered => _notificationService?.SetBannerHovered(hovered);

        _ = _notificationService.InitializeAsync();

        _mediaService = new MediaService(Dispatcher);
        _mediaService.UpdateMusicFilter(_config.MusicRuleMode, _config.MusicAppFilterList);
        _mediaService.StateChanged += state =>
        {
            _notchWindow?.UpdateMediaState(state);
            _pcDeckService?.UpdateMedia(state);
            RefreshLyricsIfNeeded();
            SyncAuxiliaryServices();
        };

        _notchWindow.PlayPauseRequested += () => _ = _mediaService.TogglePlayPauseAsync();
        _notchWindow.NextRequested += () => _ = _mediaService.NextAsync();
        _notchWindow.PreviousRequested += () => _ = _mediaService.PreviousAsync();
        _notchWindow.SeekRequested += ratio => _ = _mediaService.SeekToRatioAsync(ratio);

        _fullscreenService = new FullscreenMonitorService(Dispatcher);

        _fullscreenService.FullscreenChanged += isFull =>
        {
            _notchWindow?.SetFullscreenActive(isFull);
            SyncAuxiliaryServices();
        };
        _fullscreenService.OverlapChanged += isOverlapped =>
        {
            _notchWindow?.SetOverlapActive(isOverlapped);
        };
        _fullscreenService.FullscreenEnsureTopmostRequested += () => _notchWindow?.EnsureTopmostIfBuried();
        _fullscreenService.UpdateConfig(_config);

        _hotkeyService = new GlobalHotkeyService();
        _hotkeyService.ToggleIslandPressed += () => Dispatcher.BeginInvoke(() => _notchWindow?.ToggleExpanded());
        _hotkeyService.HideIslandPressed += () => Dispatcher.BeginInvoke(() => _notchWindow?.ToggleManualHidden());
        _hotkeyService.PlayPausePressed += () => _ = _mediaService.TogglePlayPauseAsync();
        _hotkeyService.MuteMicPressed += () => Dispatcher.BeginInvoke(() => _callsService?.ToggleMicMute());
        _hotkeyService.Apply(_config.EnableGlobalHotkeys, _config.HotkeyToggleIsland, _config.HotkeyHideIsland, _config.HotkeyPlayPause, _config.HotkeyMuteMic);

        // Initialize complete NotchPixel module suite
        _clipboardService = new ClipboardHistoryService(Dispatcher);
        _clipboardService.SetEnabled(_config.EnableClipboardModule);
        _clipboardService.StateChanged += state => _notchWindow?.UpdateClipboardState(state);
        _notchWindow.UpdateClipboardState(_clipboardService.Current);
        _notchWindow.ClipboardFilterRequested += f => _clipboardService?.SetFilter(f);
        _notchWindow.ClipboardClearRequested += () => _clipboardService?.ClearUnpinned();
        _notchWindow.ClipboardCopyRequested += id => _clipboardService?.CopyEntry(id);
        _notchWindow.ClipboardPinRequested += id => _clipboardService?.TogglePin(id);
        _notchWindow.ClipboardDeleteRequested += id => _clipboardService?.DeleteEntry(id);

        _shelfService = new FileShelfService(Dispatcher);
        _phoneQrPopover = new PhoneQrPopoverWindow(_config);
        _phoneQrPopover.AttachOwner(_notchWindow.Handle);
        _phoneQrPopover.CloseRequested += () => _pcDeckService?.HideQr();
        _phoneQrPopover.OpenFirewallSettingsRequested += () =>
            NetworkFirewallHelper.AllowCurrentAppViaUacOrOpenSettings(() => _pcDeckService?.RecheckFirewall());
        _notchWindow.TopmostAsserted += () => _phoneQrPopover?.EnsureAboveNotch();
        _shelfService.StateChanged += state =>
        {
            _notchWindow?.UpdateShelfState(state);
            _pcDeckService?.UpdateShelf(state);
            SyncPhoneQrPopover();
        };
        _notchWindow.UpdateShelfState(_shelfService.Current);
        _notchWindow.FilesDroppedOnNotch += paths => _shelfService?.AddPaths(paths);
        _notchWindow.ShelfAddFilesRequested += () => _shelfService?.PromptAddFiles();
        _notchWindow.ShelfClearAllRequested += () => _shelfService?.ClearAll();
        _notchWindow.ShelfSendToPhoneRequested += () =>
        {
            if (_shelfService?.Current.IsPhoneTransferActive == true)
            {
                _pcDeckService?.HideQr();
                return;
            }

            if (_pcDeckService is { HasConnectedClients: true })
            {
                var (sent, fileCount, deviceName) = _pcDeckService.PushShelfToConnectedPhone();
                if (sent)
                {
                    _shelfService?.SetTransientNotice($"Sent {fileCount} to {deviceName}");
                }
                else
                {
                    string target = string.IsNullOrWhiteSpace(deviceName) ? "phone" : deviceName;
                    string msg = (_shelfService?.Current.Files.Count ?? 0) > 0
                        ? "Folders can't be pushed — drop files"
                        : $"Drop files first — {target} connected";
                    _shelfService?.SetTransientNotice(msg);
                }
                return;
            }

            _pcDeckService?.EnsureQrOpen();
        };
        _notchWindow.ShelfOpenFileRequested += id => _shelfService?.OpenFile(id);
        _notchWindow.ShelfRemoveFileRequested += id => _shelfService?.RemoveFile(id);
        _notchWindow.ShelfRevealFileRequested += id => _shelfService?.RevealFile(id);

        _callsService = new CallsPrivacyService(Dispatcher);
        _callsService.StateChanged += state =>
        {
            _notchWindow?.UpdateCallsState(state);
            _pcDeckService?.UpdateCalls(state);
        };
        _callsService.MicMuteToggled += muted =>
        {
            _controlsService?.TriggerHud(new HudPopupState(
                HudPopupKind.MicMute,
                muted ? "Mic Muted" : "Mic Live",
                muted ? "Muted" : "Live",
                null,
                IsWarning: muted,
                IsActive: true));
        };
        _notchWindow.UpdateCallsState(_callsService.Current);
        _notchWindow.CallsToggleMicMuteRequested += () => _callsService?.ToggleMicMute();
        _notchWindow.CallsTestAudioRequested += () => _callsService?.PlayTestTone();
        _notchWindow.CallsTestMicRequested += () => _callsService?.StartMicTest();
        _notchWindow.CallsToggleCameraPreviewRequested += () => _callsService?.ToggleCameraPreview();
        _notchWindow.InputDeviceCycleRequested += () => _callsService?.CycleInputDevice();

        _focusTimerService = new FocusTimerService(Dispatcher, _config.FocusDefaultMinutes, _config.FocusBreakMinutes);
        _focusTimerService.StateChanged += state =>
        {
            _notchWindow?.UpdateFocusTimerState(state);
        };
        _focusTimerService.Completed += () =>
        {
            _notificationService?.PushTestNotification("Focus Timer", "Focus session complete!", "Great work — take a short break.");
        };
        _notchWindow.UpdateFocusTimerState(_focusTimerService.Current);
        _notchWindow.FocusToggleStartPauseRequested += () => _focusTimerService?.ToggleStartPause();
        _notchWindow.FocusAdjustMinutesRequested += delta => _focusTimerService?.AdjustMinutes(delta);
        _notchWindow.FocusResetRequested += () => _focusTimerService?.Reset();
        _notchWindow.FocusCyclePresetRequested += () =>
        {
            _focusTimerService?.CyclePreset();
            if (_focusTimerService is not null)
            {
                _config.FocusDefaultMinutes = Math.Max(1, (int)Math.Round(_focusTimerService.Current.TotalDuration.TotalMinutes));
                _config.FocusBreakMinutes = _focusTimerService.Current.BreakMinutes;
                ConfigStore.Save(_config);
            }
        };
        _notchWindow.WidgetClockCycleRequested += CycleWorldClock;
        _notchWindow.WidgetWeatherRefreshRequested += () => _ = _localWeatherService?.RequestAccessAndRefreshAsync();

        _launcherService = new LauncherCaptureService(Dispatcher, _config.LauncherSlots);
        _launcherService.StateChanged += state =>
        {
            _notchWindow?.UpdateLauncherState(state);
            _pcDeckService?.UpdateLauncher(state);
        };
        _launcherService.ScreenshotCaptured += path =>
        {
            _shelfService?.AddPaths(new[] { path });
            _controlsService?.TriggerHud(new HudPopupState(HudPopupKind.Screenshot, "Screenshot", "Saved & copied", null, false, true));
        };
        _launcherService.ColorPicked += hex =>
        {
            _controlsService?.TriggerHud(new HudPopupState(HudPopupKind.ColorPicker, "Color Copied", hex, null, false, true));
        };
        _launcherService.SlotsChanged += slots =>
        {
            _config.LauncherSlots = new List<LauncherSlotConfig>(slots);
            ConfigStore.Save(_config);
            _notchWindow?.UpdateConfig(_config);
        };
        _launcherService.UpdateRecordingQuality(_config.RecordingQualityPreset);
        _notchWindow.UpdateLauncherState(_launcherService.Current);
        _notchWindow.LaunchScreenshotRequested += () => _launcherService?.TakeScreenshot(_config.MonitorDeviceName);
        _notchWindow.LaunchSnipRequested += () => _launcherService?.TriggerSnip();
        _notchWindow.LaunchRecordRequested += () => _launcherService?.ToggleRecording(_config.MonitorDeviceName);
        _notchWindow.StopRecordingRequested += () => _launcherService?.StopScreenRecordingAndOpenFolder();
        _notchWindow.LaunchColorPickerRequested += () => _launcherService?.PickScreenColorAtCursor();
        _notchWindow.LaunchSlotRequested += idx => _launcherService?.ActivateSlot(idx);
        _notchWindow.LaunchSlotClearRequested += idx => _launcherService?.ClearSlot(idx);

        _agentsService = new AgentsLoopbackService(Dispatcher);
        _agentsService.StateChanged += state => _notchWindow?.UpdateAgentsState(state);
        _agentsService.AgentCompleted += item =>
        {
            string ws = string.IsNullOrWhiteSpace(item.Workspace) ? "session" : item.Workspace;
            string detail = string.Equals(item.ActionText, "Turn completed", StringComparison.OrdinalIgnoreCase)
                ? $"Completed turn in {ws}"
                : $"{item.ActionText} · {ws}";
            _notificationService?.PushTestNotification(item.Name, $"{item.Name} finished", detail);
        };
        _agentsService.CustomNotifyReceived += (app, title, msg) =>
        {
            _notificationService?.PushTestNotification(app, title, msg);
        };
        _agentsService.UpdateConfig(_config.EnableLoopbackApi, _config.LoopbackApiPort);
        _notchWindow.AgentsClearRequested += () => _agentsService?.ClearDone();
        _notchWindow.AgentFocusRequested += id => _agentsService?.FocusAgent(id);
        _notchWindow.AgentDismissRequested += id => _agentsService?.DismissAgent(id);
        _notchWindow.AgentHookCopyRequested += () =>
        {
            try
            {
                Clipboard.SetText("""curl -X POST http://127.0.0.1:47823/agent -d "{\"id\":\"claude-1\",\"name\":\"Claude Code\",\"action\":\"Allow Bash?\",\"workspace\":\"mynotch\",\"status\":\"needs_you\"}" """);
            }
            catch { }
        };

        _webDrawerService = new WebDrawerService();
        _webDrawerService.IconsUpdated += () => Dispatcher.BeginInvoke(() =>
            _notchWindow?.UpdateWebIcons(_webDrawerService.GetCachedIconsSnapshot()));
        _webDrawerService.DrawerStateChanged += () => Dispatcher.BeginInvoke(() =>
        {
            _notchWindow?.UpdateOpenWebHosts(_webDrawerService.GetOpenHostsSnapshot());
            _fullscreenService?.EvaluateNow();
        });
        _fullscreenService.SetExtraWindowRectsProvider(() => _webDrawerService?.GetVisibleDrawerBounds() ?? Array.Empty<(int, int, int, int)>());
        _webDrawerService.EnsureFaviconsLoaded(_config.WebBookmarks);
        _notchWindow.WebSiteOpenRequested += url =>
        {
            WebBookmarkConfig? match = _config.WebBookmarks.FirstOrDefault(b => string.Equals(b.Url, url, StringComparison.OrdinalIgnoreCase));
            _webDrawerService?.OpenSite(url, MonitorService.GetTargetMonitor(_config.MonitorDeviceName), match?.Title, match?.AccentHex);
        };
        _notchWindow.WebSiteAddRequested += () =>
        {
            WebBookmarkConfig? added = _webDrawerService?.PromptAddSite();
            if (added is not null)
            {
                _config.WebBookmarks.Add(added);
                ConfigStore.Save(_config);
                _notchWindow?.UpdateConfig(_config);
                _webDrawerService?.EnsureFaviconsLoaded(_config.WebBookmarks);
            }
        };
        _notchWindow.WebSiteRemoveRequested += idx =>
        {
            if (idx >= 0 && idx < _config.WebBookmarks.Count)
            {
                string removedUrl = _config.WebBookmarks[idx].Url;
                _webDrawerService?.CloseSiteIfOpen(removedUrl);
                _config.WebBookmarks.RemoveAt(idx);
                ConfigStore.Save(_config);
                _notchWindow?.UpdateConfig(_config);
            }
        };

        _pcDeckService = new PcDeckService(Dispatcher);
        _taskbarService = new TaskbarAppService(Dispatcher);
        _taskbarService.SnapshotChanged += snapshot => _pcDeckService?.UpdateTaskbar(snapshot);
        _taskbarService.SetEnabled(false);
        _pcDeckService.StateChanged += state =>
        {
            _notchWindow?.UpdatePcDeckState(state);
            _shelfService?.ApplyPhoneTransfer(state);
            SyncTaskbarAppService();
        };
        _pcDeckService.PairingApprovalRequested += req =>
        {
            _notchWindow?.SwitchToTab(NotchTab.Deck);
        };
        _pcDeckService.MediaPlayPauseRequested += () => _ = _mediaService.TogglePlayPauseAsync();
        _pcDeckService.MediaNextRequested += () => _ = _mediaService.NextAsync();
        _pcDeckService.MediaPreviousRequested += () => _ = _mediaService.PreviousAsync();
        _pcDeckService.MediaSeekRequested += ratio => _ = _mediaService.SeekToRatioAsync(ratio);
        _pcDeckService.VolumeSetRequested += pct => _controlsService?.SetVolumePercent(pct);
        _pcDeckService.BrightnessSetRequested += pct => _controlsService?.SetBrightnessPercent(pct);
        _pcDeckService.VolumeMuteToggleRequested += () => _controlsService?.ToggleMute();
        _pcDeckService.MicMuteToggleRequested += () => _callsService?.ToggleMicMute();
        _pcDeckService.ScreenshotRequested += () => _launcherService?.TakeScreenshot(_config.MonitorDeviceName);
        _pcDeckService.RecordToggleRequested += () => _launcherService?.ToggleRecording(_config.MonitorDeviceName);
        _pcDeckService.LaunchPinnedSlotRequested += idx => _launcherService?.ActivateSlot(idx);
        _pcDeckService.LaunchTaskbarAppRequested += key =>
        {
            TaskbarAppItem? item = _taskbarService?.Current.Items.FirstOrDefault(i =>
                string.Equals(i.Key, key, StringComparison.OrdinalIgnoreCase));
            if (item is not null)
            {
                _taskbarService?.ActivateOrLaunch(item, forceFocus: true);
            }
        };
        _pcDeckService.UpdateMedia(_mediaService.CurrentState);
        _pcDeckService.UpdateSystemStatus(_systemStatusService.Current);
        _pcDeckService.UpdateControls(_controlsService.Current);
        _pcDeckService.UpdateCalls(_callsService.Current);
        _pcDeckService.UpdateLauncher(_launcherService.Current);
        _pcDeckService.UpdateShelf(_shelfService.Current);
        _pcDeckService.ShelfFileUploaded += path =>
        {
            _shelfService?.AddPaths(new[] { path });
            _notificationService?.PushTestNotification("MyNotch Shelf", "File received from phone", Path.GetFileName(path));
        };
        _notchWindow.UpdatePcDeckState(_pcDeckService.Current);
        SyncTaskbarAppService();

        _notchWindow.PcDeckTogglePowerRequested += () => _pcDeckService?.TogglePower();
        _notchWindow.PcDeckToggleQrRequested += () => _pcDeckService?.ToggleQr();
        _notchWindow.PcDeckToggleTutorialRequested += () => _pcDeckService?.ToggleTutorial();
        _notchWindow.PcDeckApprovePairingRequested += () => _pcDeckService?.ApprovePendingPairing(saveDevice: true);
        _notchWindow.PcDeckApproveOnceRequested += () => _pcDeckService?.ApprovePendingPairing(saveDevice: false);
        _notchWindow.PcDeckDenyPairingRequested += () => _pcDeckService?.DenyPendingPairing();
        _notchWindow.PcDeckSaveDeviceRequested += id => _pcDeckService?.SaveDevice(id);
        _notchWindow.PcDeckRemoveDeviceRequested += id => _pcDeckService?.RevokeDevice(id);
        _notchWindow.PcDeckForgetDevicesRequested += () => _pcDeckService?.ForgetAllDevices();
        _notchWindow.PcDeckOpenFirewallRequested += () =>
            NetworkFirewallHelper.AllowCurrentAppViaUacOrOpenSettings(() => _pcDeckService?.RecheckFirewall());

        _ = _mediaService.InitializeAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(12000).ConfigureAwait(false);
                UpdateCheckResult upd = await UpdateService.CheckForUpdateAsync().ConfigureAwait(false);
                if (upd.IsUpdateAvailable)
                {
                    _ = Dispatcher.BeginInvoke(() =>
                        _notificationService?.PushTestNotification(
                            "MyNotch Update",
                            $"Version v{upd.LatestVersion} is available",
                            "Open Settings → General → Software Updates to install."));
                }
            }
            catch { }
        });
        SyncAuxiliaryServices();

        _trayIcon = new TrayIcon("MyNotch");
        _trayIcon.OpenSettingsRequested += () => Dispatcher.BeginInvoke(OpenSettings);
        _trayIcon.ToggleModeRequested += () => Dispatcher.BeginInvoke(ToggleMode);
        _trayIcon.ToggleHideRequested += () => Dispatcher.BeginInvoke(() => _notchWindow?.ToggleManualHidden());
        _trayIcon.ExitRequested += () => Dispatcher.BeginInvoke(ExitApp);

        if (!_config.HasCompletedOnboarding)
        {
            Dispatcher.BeginInvoke(OpenOnboarding);
        }
        else if (AppRegistrationService.ShouldShowWhatsNew())
        {
            Dispatcher.BeginInvoke(OpenWhatsNew);
        }
    }

    private void StartSingleInstanceActivationListener()
    {
        try
        {
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            _activateCts = new CancellationTokenSource();
            CancellationToken ct = _activateCts.Token;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                WaitHandle[] handles = { _activateEvent, ct.WaitHandle };
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        int idx = WaitHandle.WaitAny(handles);
                        if (idx == 0 && !ct.IsCancellationRequested)
                        {
                            Dispatcher.BeginInvoke(OpenSettings);
                        }
                        else
                        {
                            break;
                        }
                    }
                    catch
                    {
                        break;
                    }
                }
            });
        }
        catch
        {
        }
    }

    private static void RunTaskbarWatchdogAndExit(int parentPid)
    {
        try
        {
            using Process parent = Process.GetProcessById(parentPid);
            parent.WaitForExit();
        }
        catch
        {
        }

        // Brief grace period so a clean app restart can claim the instance mutex before restoring
        Thread.Sleep(150);
        if (!Mutex.TryOpenExisting(InstanceMutexName, out Mutex? existing))
        {
            TaskbarAppService.ForceShowNativeTaskbar();
        }
        else
        {
            existing.Dispose();
        }

        Environment.Exit(0);
    }

    private void SyncAuxiliaryServices()
    {
        if (_systemStatusService is null || _notchWindow is null || _mediaService is null)
        {
            return;
        }

        SyncTaskbarAppService();

        bool isGameStrip = _notchWindow.IsGameStripActive;
        bool needsStatusInExpanded = _notchWindow.IsExpanded && _notchWindow.ActiveTab is NotchTab.Widgets or NotchTab.Controls;
        _localWeatherService?.SetActive(_notchWindow.IsExpanded && _notchWindow.ActiveTab == NotchTab.Widgets);
        _callsService?.SetCallsTabVisible(_notchWindow.IsExpanded && _notchWindow.ActiveTab == NotchTab.Calls);
        SyncPhoneQrPopover();
        if (_notchWindow.IsExpanded && _notchWindow.ActiveTab == NotchTab.Controls)
        {
            _controlsService?.RefreshAll();
        }
        _agentsService?.SetAgentsTabVisible(_notchWindow.IsExpanded && _notchWindow.ActiveTab == NotchTab.Agents);
        bool needsRestingTelemetry = !_notchWindow.IsExpanded &&
                                     !_config.HiddenUntilHover &&
                                     !_notchWindow.IsTopEdgeHandleActive &&
                                     !_mediaService.CurrentState.HasSession &&
                                     (_config.RestingFace is RestingFace.Clock or RestingFace.ClockDate or RestingFace.Battery or RestingFace.Cpu);

        bool deckConnected = (_pcDeckService?.Current.ConnectedCount ?? 0) > 0;
        bool widgetsNet = _notchWindow.IsExpanded && _notchWindow.ActiveTab == NotchTab.Widgets;
        bool active = isGameStrip || needsStatusInExpanded || needsRestingTelemetry || deckConnected;
        _systemStatusService.SetActive(
            active,
            includeNetwork: (isGameStrip && _config.GameStripShowNetwork) || deckConnected || widgetsNet,
            includeFps: isGameStrip && _config.GameStripShowFps);
    }

    private void SyncTaskbarAppService()
    {
        bool needTaskbarApps = _config.EnableGlassTaskbar || (_pcDeckService?.Current.IsRunning ?? false);
        if (_taskbarAppsEnabled == needTaskbarApps)
        {
            return;
        }

        _taskbarAppsEnabled = needTaskbarApps;
        _taskbarService?.SetEnabled(needTaskbarApps, hideNativeTaskbar: _config.EnableGlassTaskbar);
        if (needTaskbarApps)
        {
            _pcDeckService?.UpdateTaskbar(_taskbarService?.Current ?? TaskbarSnapshot.Empty);
        }
    }

    private void CycleWorldClock()
    {
        IReadOnlyList<WorldClockPreset> presets = NotchConfig.WorldClockPresets;
        int curIdx = -1;
        for (int i = 0; i < presets.Count; i++)
        {
            if (string.Equals(presets[i].City, _config.WorldClockCity, StringComparison.OrdinalIgnoreCase))
            {
                curIdx = i;
                break;
            }
        }
        WorldClockPreset next = presets[(curIdx + 1) % presets.Count];
        _config.WorldClockCity = next.City;
        _config.WorldClockTimeZoneId = next.TimeZoneId;
        _config.WorldClockOffsetHours = next.OffsetHours;
        ConfigStore.Save(_config);
        _notchWindow?.UpdateConfig(_config);
    }

    private void SyncPhoneQrPopover()
    {
        if (_phoneQrPopover is null || _shelfService is null || _notchWindow is null)
        {
            return;
        }

        FileShelfState shelf = _shelfService.Current;
        bool shouldShow = _notchWindow.IsExpanded &&
                          !_notchWindow.IsWindowHidden &&
                          _notchWindow.ActiveTab == NotchTab.Shelf &&
                          shelf.IsPhoneTransferActive;
        var (rightX, bottomY, dpiScale) = _notchWindow.GetShelfSendToPhoneScreenAnchor();
        _phoneQrPopover.UpdateState(shelf, shouldShow, rightX, bottomY, dpiScale);
        if (shouldShow)
        {
            _phoneQrPopover.EnsureAboveNotch();
        }
    }

    private void RefreshLyricsIfNeeded()
    {
        if (_lyricsService is null || _mediaService is null || _notchWindow is null)
        {
            return;
        }

        MediaState media = _mediaService.CurrentState;
        bool shouldFetch = _config.EnableSyncedLyrics && _notchWindow.ShowLyrics && media.HasSession;
        _lyricsService.EnsureForTrack(media.Title, media.Artist, media.AlbumTitle, media.Duration, shouldFetch);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Write("Unhandled dispatcher exception", e.Exception);
        e.Handled = true;
    }

    private static void OnCurrentDomainUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            AppLog.Write($"AppDomain unhandled exception (terminating={e.IsTerminating})", ex);
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLog.Write("Unobserved task exception", e.Exception);
        e.SetObserved();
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

        SettingsWindow settingsWindow;
        if (_settingsWindow is null)
        {
            settingsWindow = new SettingsWindow(
                _config,
                onLiveUpdate: ApplyLiveConfig,
                onSave: saved =>
                {
                    _config = saved;
                    ConfigStore.Save(_config);
                    StartupService.Apply(_config.LaunchOnStartup);
                    ApplyLiveConfig(_config);
                },
                onPreviewExpandedChanged: pinned => _notchWindow?.SetPinnedExpanded(pinned),
                hotkeyStatusProvider: () => _hotkeyService?.LastRegistrationSummary ?? string.Empty,
                notificationStatusProvider: () => _notificationService?.Current.ListenerStatus ?? string.Empty,
                onAddReminder: (title, mins) => _notificationService?.AddReminder(title, mins),
                onTestNotification: () => _notificationService?.PushTestNotification("MyNotch", "Notifications Ready", "Windows alerts & reminders appear cleanly here."),
                onTestHud: () => _controlsService?.TriggerHud(new HudPopupState(HudPopupKind.Volume, "Volume", $"{MathF.Round(_controlsService.Current.VolumePercent):0}%", _controlsService.Current.VolumePercent, false, true)),
                onEnableLocalWeather: () => _localWeatherService?.RequestAccessAndRefreshAsync() ?? Task.FromResult("Local weather is unavailable."),
                onOpenSetupWizard: () => Dispatcher.BeginInvoke(OpenOnboarding));

            _settingsWindow = settingsWindow;
            settingsWindow.Closed += (_, _) => _settingsWindow = null;
        }
        else
        {
            settingsWindow = _settingsWindow;
            settingsWindow.PrepareForReopen(_config);
        }

        settingsWindow.Show();
        settingsWindow.Activate();
    }

    private void OpenOnboarding()
    {
        if (_onboardingWindow is { IsVisible: true })
        {
            _onboardingWindow.Activate();
            return;
        }

        _onboardingWindow = new OnboardingWindow(
            _config.Clone(),
            onComplete: updated =>
            {
                _config = updated;
                ConfigStore.Save(_config);
                StartupService.Apply(_config.LaunchOnStartup);
                ApplyLiveConfig(_config);
                _notificationService?.PushTestNotification("MyNotch Ready", "MyNotch is live at the top edge", "Hover the notch or press Ctrl+Alt+N anytime.");
            },
            onEnableWeather: () => _localWeatherService?.RequestAccessAndRefreshAsync() ?? Task.FromResult("Local weather unavailable."));

        _onboardingWindow.Closed += (_, _) => _onboardingWindow = null;
        _onboardingWindow.Show();
        _onboardingWindow.Activate();
    }

    private void OpenWhatsNew()
    {
        if (_whatsNewWindow is { IsVisible: true })
        {
            _whatsNewWindow.Activate();
            return;
        }

        _whatsNewWindow = new WhatsNewWindow();
        _whatsNewWindow.Closed += (_, _) => _whatsNewWindow = null;
        _whatsNewWindow.Show();
        _whatsNewWindow.Activate();
    }

    private void ApplyLiveConfig(NotchConfig updated)
    {
        _config = updated;
        _config.EnableGlassTaskbar = false;
        _notchWindow?.UpdateConfig(_config);
        _mediaService?.UpdateMusicFilter(_config.MusicRuleMode, _config.MusicAppFilterList);
        _controlsService?.UpdateConfig(_config);
        _notificationService?.UpdateConfig(_config, _controlsService?.Current.DoNotDisturb ?? false);
        _fullscreenService?.UpdateConfig(_config);
        _hotkeyService?.Apply(_config.EnableGlobalHotkeys, _config.HotkeyToggleIsland, _config.HotkeyHideIsland, _config.HotkeyPlayPause, _config.HotkeyMuteMic);
        _clipboardService?.SetEnabled(_config.EnableClipboardModule);
        _agentsService?.UpdateConfig(_config.EnableLoopbackApi, _config.LoopbackApiPort);
        _launcherService?.UpdateSlots(_config.LauncherSlots);
        _launcherService?.UpdateRecordingQuality(_config.RecordingQualityPreset);
        SyncTaskbarAppService();
        RefreshLyricsIfNeeded();
        SyncAuxiliaryServices();
    }

    private void HandlePaletteToggle()
    {
        if (_notchWindow?.ActiveTab == NotchTab.Music && (_mediaService?.CurrentState.HasSession ?? false))
        {
            _config.AmbientAlbumArtBackground = !_config.AmbientAlbumArtBackground;
            ConfigStore.Save(_config);
            _notchWindow.UpdateConfig(_config);
            return;
        }

        NotchThemePreset next = NotchThemes.NextBuiltIn(_config.ThemePreset);
        NotchThemes.ApplyTo(_config, next);
        ConfigStore.Save(_config);
        _notchWindow?.UpdateConfig(_config);
        _phoneQrPopover?.UpdateConfig(_config);
    }

    private void ToggleMode()
    {
        _config.Mode = _config.Mode == IslandMode.Notch ? IslandMode.Island : IslandMode.Notch;
        ConfigStore.Save(_config);
        _notchWindow?.UpdateConfig(_config);
        _phoneQrPopover?.UpdateConfig(_config);
    }

    private void ExitApp()
    {
        _whatsNewWindow?.Close();
        _onboardingWindow?.Close();
        _settingsWindow?.PrepareForAppShutdown();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _settingsWindow?.PrepareForAppShutdown();
        _settingsWindow?.Close();
        _settingsWindow = null;

        _activateCts?.Cancel();
        _activateCts?.Dispose();
        _activateCts = null;

        _activateEvent?.Dispose();
        _activateEvent = null;

        _trayIcon?.Dispose();
        _trayIcon = null;

        _pcDeckService?.Dispose();
        _pcDeckService = null;

        _taskbarService?.SetEnabled(false);
        _taskbarService?.Dispose();
        _taskbarService = null;

        _agentsService?.Dispose();
        _agentsService = null;

        _webDrawerService?.Dispose();
        _webDrawerService = null;

        _launcherService?.Dispose();
        _launcherService = null;

        _focusTimerService?.Dispose();
        _focusTimerService = null;

        _callsService?.Dispose();
        _callsService = null;

        _phoneQrPopover?.Dispose();
        _phoneQrPopover = null;

        _shelfService?.Dispose();
        _shelfService = null;

        _clipboardService?.Dispose();
        _clipboardService = null;

        _hotkeyService?.Dispose();
        _hotkeyService = null;

        _notificationService?.Dispose();
        _notificationService = null;

        _controlsService?.Dispose();
        _controlsService = null;

        _fullscreenService?.Dispose();
        _fullscreenService = null;

        _lyricsService?.Dispose();
        _lyricsService = null;

        _localWeatherService?.Dispose();
        _localWeatherService = null;

        _systemStatusService?.Dispose();
        _systemStatusService = null;

        _mediaService?.Dispose();
        _mediaService = null;

        _notchWindow?.Dispose();
        _notchWindow = null;

        _instanceMutex?.Dispose();
        _instanceMutex = null;

        base.OnExit(e);
    }
}
