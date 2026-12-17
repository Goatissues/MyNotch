using System.Windows;
using System.Windows.Media;
using MyNotch.Models;
using MyNotch.Services;
using Windows.Devices.Geolocation;
using Windows.Foundation.Metadata;
using Windows.UI.Notifications.Management;

namespace MyNotch.UI;

public partial class OnboardingWindow : Window
{
    private readonly NotchConfig _config;
    private readonly Action<NotchConfig> _onComplete;
    private readonly Func<Task<string>>? _onEnableWeather;
    private int _step = 1;

    private static readonly SolidColorBrush ActiveStepBrush = new(Color.FromRgb(0xF1, 0xEF, 0xEA));
    private static readonly SolidColorBrush InactiveStepBrush = new(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));

    public OnboardingWindow(
        NotchConfig config,
        Action<NotchConfig> onComplete,
        Func<Task<string>>? onEnableWeather = null)
    {
        InitializeComponent();
        _config = config;
        _onComplete = onComplete;
        _onEnableWeather = onEnableWeather;

        Icon = AppRegistrationService.CreateWindowIcon(64);
        VersionLabel.Text = AppRegistrationService.GetCurrentVersion();

        NotchRadio.IsChecked = config.Mode == IslandMode.Notch;
        IslandRadio.IsChecked = config.Mode == IslandMode.Island;
        StartupCheck.IsChecked = config.LaunchOnStartup;
        StartMenuCheck.IsChecked = true;

        UpdateStepVisuals();

        Loaded += async (_, _) => await RefreshPermissionStatusesAsync();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        AppRegistrationService.ApplyDarkRoundedChrome(this);
    }

    private void UpdateStepVisuals()
    {
        Step1Panel.Visibility = _step == 1 ? Visibility.Visible : Visibility.Collapsed;
        Step2Panel.Visibility = _step == 2 ? Visibility.Visible : Visibility.Collapsed;
        Step3Panel.Visibility = _step == 3 ? Visibility.Visible : Visibility.Collapsed;

        StepInd1.Width = _step == 1 ? 20 : 6;
        StepInd1.Background = _step == 1 ? ActiveStepBrush : InactiveStepBrush;

        StepInd2.Width = _step == 2 ? 20 : 6;
        StepInd2.Background = _step == 2 ? ActiveStepBrush : InactiveStepBrush;

        StepInd3.Width = _step == 3 ? 20 : 6;
        StepInd3.Background = _step == 3 ? ActiveStepBrush : InactiveStepBrush;

        BackBtn.Visibility = _step > 1 ? Visibility.Visible : Visibility.Collapsed;
        NextBtn.Content = _step == 3 ? "Get Started" : "Next";
    }

    private void BackClicked(object sender, RoutedEventArgs e)
    {
        if (_step > 1)
        {
            _step--;
            UpdateStepVisuals();
        }
    }

    private void NextClicked(object sender, RoutedEventArgs e)
    {
        if (_step < 3)
        {
            _step++;
            UpdateStepVisuals();
            return;
        }

        CompleteSetup();
    }

    private void CloseClicked(object sender, RoutedEventArgs e)
    {
        CompleteSetup();
    }

    private void CompleteSetup()
    {
        _config.Mode = IslandRadio.IsChecked == true ? IslandMode.Island : IslandMode.Notch;
        _config.LaunchOnStartup = StartupCheck.IsChecked == true;
        _config.HasCompletedOnboarding = true;

        bool addToSearch = StartMenuCheck.IsChecked == true;
        Task.Run(() =>
        {
            AppRegistrationService.EnsureRegistered(createStartMenuShortcut: addToSearch);
            if (!addToSearch)
            {
                AppRegistrationService.SetStartMenuShortcut(false);
            }
            AppRegistrationService.MarkCurrentVersionSeen();
        });

        _onComplete(_config);
        Close();
    }

    private async Task RefreshPermissionStatusesAsync()
    {
        try
        {
            if (ApiInformation.IsTypePresent("Windows.UI.Notifications.Management.UserNotificationListener"))
            {
                var listener = UserNotificationListener.Current;
                var access = await listener.RequestAccessAsync();
                NotifPermStatus.Text = access == UserNotificationListenerAccessStatus.Allowed
                    ? "Allowed — Windows notifications sync automatically."
                    : "Click Grant access to enable Notification Mirroring in Windows Privacy.";
                GrantNotifBtn.Content = access == UserNotificationListenerAccessStatus.Allowed ? "Allowed" : "Grant access";
            }
        }
        catch { }

        try
        {
            var geo = await Geolocator.RequestAccessAsync();
            LocPermStatus.Text = geo == GeolocationAccessStatus.Allowed
                ? "Allowed — local weather & area name enabled."
                : "Optional: click Enable to allow local weather lookup.";
            GrantLocBtn.Content = geo == GeolocationAccessStatus.Allowed ? "Allowed" : "Enable";
        }
        catch { }

        bool blocked = NetworkFirewallHelper.IsInboundBlockedForCurrentApp();
        NetPermStatus.Text = blocked
            ? "Firewall blocks Public Wi-Fi — switch Wi-Fi to Private or allow MyNotch."
            : "Ready on Private Wi-Fi for Phone Deck & Shelf QR.";
    }

    private async void GrantNotifClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "ms-settings:privacy-notifications",
                UseShellExecute = true
            });
        }
        catch { }
        await Task.Delay(500);
        await RefreshPermissionStatusesAsync();
    }

    private async void GrantLocClicked(object sender, RoutedEventArgs e)
    {
        if (_onEnableWeather is not null)
        {
            string msg = await _onEnableWeather();
            LocPermStatus.Text = msg;
        }
        await RefreshPermissionStatusesAsync();
    }

    private void OpenNetworkClicked(object sender, RoutedEventArgs e)
    {
        NetworkFirewallHelper.OpenFirewallOrNetworkSettings();
    }
}