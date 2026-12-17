using System.Windows;
using MyNotch.Services;

namespace MyNotch.UI;

public partial class WhatsNewWindow : Window
{
    public WhatsNewWindow()
    {
        InitializeComponent();
        Icon = AppRegistrationService.CreateWindowIcon(64);
        VersionBadge.Text = $"v{AppRegistrationService.GetCurrentVersion()}";
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        AppRegistrationService.ApplyDarkRoundedChrome(this);
    }

    private void CloseClicked(object sender, RoutedEventArgs e)
    {
        AppRegistrationService.MarkCurrentVersionSeen();
        Close();
    }
}