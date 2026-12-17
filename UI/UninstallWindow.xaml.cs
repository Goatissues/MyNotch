using System.Diagnostics;
using System.IO;
using System.Windows;
using MyNotch.Services;

namespace MyNotch.UI;

public partial class UninstallWindow : Window
{
    private readonly string? _exePath;
    private bool _uninstalled;
    private bool _scheduleExeDelete;
    private bool _scheduleDataDelete;

    public UninstallWindow()
    {
        InitializeComponent();
        Icon = AppRegistrationService.CreateWindowIcon(64);
        VersionLabel.Text = AppRegistrationService.GetCurrentVersion();

        _exePath = Environment.ProcessPath;
        bool isDevRepo = AppRegistrationService.IsInsideDevelopmentRepo(_exePath);
        DeleteExeCheck.IsChecked = !isDevRepo;
        if (!string.IsNullOrWhiteSpace(_exePath))
        {
            ExePathLabel.Text = isDevRepo
                ? $"Dev folder detected — kept off by default ({Path.GetFileName(_exePath)})"
                : _exePath;
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        AppRegistrationService.ApplyDarkRoundedChrome(this);
    }

    private void CancelClicked(object sender, RoutedEventArgs e)
    {
        if (_uninstalled)
        {
            FinishAndClose();
            return;
        }
        Close();
    }

    private async void UninstallClicked(object sender, RoutedEventArgs e)
    {
        UninstallBtn.IsEnabled = false;
        StatusText.Text = "Removing MyNotch...";

        bool deleteExe = DeleteExeCheck.IsChecked == true;
        bool deleteData = DeleteDataCheck.IsChecked == true;

        await Task.Run(() =>
        {
            StopOtherMyNotchInstances();
            TaskbarAppService.ForceShowNativeTaskbar();
            AppRegistrationService.RemoveRegistrationAndShortcuts();
        });

        _uninstalled = true;
        _scheduleExeDelete = deleteExe;
        _scheduleDataDelete = deleteData;

        ConfirmPanel.Visibility = Visibility.Collapsed;
        ConfirmButtons.Visibility = Visibility.Collapsed;
        DonePanel.Visibility = Visibility.Visible;
        CloseDoneBtn.Visibility = Visibility.Visible;
        StatusText.Text = string.Empty;

        DoneSummaryText.Text = deleteExe
            ? "Your native Windows taskbar is restored, Windows Search & Startup entries are removed, and MyNotch.exe will be deleted when you close this window."
            : "Your native Windows taskbar is restored and all MyNotch shortcuts, startup entries, and Installed Apps registrations have been removed.";
    }

    private void CloseDoneClicked(object sender, RoutedEventArgs e)
    {
        FinishAndClose();
    }

    private void FinishAndClose()
    {
        if (_uninstalled && (_scheduleExeDelete || _scheduleDataDelete))
        {
            AppRegistrationService.ScheduleSelfCleanup(_exePath, _scheduleExeDelete, _scheduleDataDelete);
        }

        Close();
    }

    private static void StopOtherMyNotchInstances()
    {
        int currentPid = Environment.ProcessId;
        try
        {
            foreach (Process proc in Process.GetProcessesByName("MyNotch"))
            {
                try
                {
                    if (proc.Id != currentPid)
                    {
                        proc.Kill(entireProcessTree: false);
                        proc.WaitForExit(1500);
                    }
                }
                catch
                {
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
        }
    }
}