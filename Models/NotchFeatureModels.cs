using SkiaSharp;

namespace MyNotch.Models;

public enum HudPopupKind
{
    None,
    Volume,
    Brightness,
    CapsLock,
    NumLock,
    ScrollLock,
    Power,
    Notification,
    Reminder,
    MicMute,
    AgentNudge,
    Screenshot,
    ColorPicker,
    Bluetooth,
    Clipboard
}

public enum PowerProfileKind
{
    Balanced,
    PowerSaver,
    HighPerformance
}

public readonly record struct AudioEndpointInfo(
    string Id,
    string Name,
    bool IsDefault);

public sealed record QuickControlsState(
    float VolumePercent,
    bool IsMuted,
    string OutputDeviceName,
    IReadOnlyList<AudioEndpointInfo> OutputDevices,
    bool HasBrightnessControl,
    int BrightnessPercent,
    bool? WifiEnabled,
    bool? BluetoothEnabled,
    PowerProfileKind PowerMode,
    bool DoNotDisturb,
    bool NightLightEnabled = false)
{
    public static QuickControlsState Empty { get; } = new(
        VolumePercent: 50f,
        IsMuted: false,
        OutputDeviceName: "Default Speakers",
        OutputDevices: Array.Empty<AudioEndpointInfo>(),
        HasBrightnessControl: false,
        BrightnessPercent: 50,
        WifiEnabled: null,
        BluetoothEnabled: null,
        PowerMode: PowerProfileKind.Balanced,
        DoNotDisturb: false,
        NightLightEnabled: false);
}

public readonly record struct HudPopupState(
    HudPopupKind Kind,
    string Title,
    string Subtitle,
    float? LevelPercent,
    bool IsWarning,
    bool IsActive)
{
    public static HudPopupState Empty => default;
}

public sealed record MirroredNotification(
    uint Id,
    string AppName,
    string Title,
    string Body,
    DateTimeOffset Timestamp,
    bool IsLocalAlert = false)
{
    public SKImage? AppIcon { get; init; }
    public string? AppUserModelId { get; init; }
}

public sealed record ReminderItem(
    Guid Id,
    string Title,
    DateTimeOffset DueAt,
    bool IsTriggered,
    bool IsDone);

public sealed record CompletingReminder(
    ReminderItem Item,
    float Progress);

public sealed record NotificationFeedState(
    bool IsListenerConnected,
    string ListenerStatus,
    IReadOnlyList<MirroredNotification> Notifications,
    IReadOnlyList<ReminderItem> Reminders,
    MirroredNotification? ActiveBanner,
    ReminderItem? DueReminderBanner)
{
    public static NotificationFeedState Empty { get; } = new(
        IsListenerConnected: false,
        ListenerStatus: "Initializing...",
        Notifications: Array.Empty<MirroredNotification>(),
        Reminders: Array.Empty<ReminderItem>(),
        ActiveBanner: null,
        DueReminderBanner: null);

    public int PendingCount =>
        Notifications.Count + Reminders.Count(r => !r.IsDone);
}

public enum ClipboardCategoryFilter
{
    All,
    Text,
    Links,
    Images,
    Files,
    Snippets
}

public sealed record ClipboardEntryItem(
    Guid Id,
    ClipboardCategoryFilter Category,
    string Title,
    string PreviewText,
    string? FullText,
    IReadOnlyList<string> FilePaths,
    DateTimeOffset CapturedAt,
    bool IsPinned,
    SKImage? Thumbnail = null);

public sealed record ClipboardState(
    IReadOnlyList<ClipboardEntryItem> Items,
    ClipboardCategoryFilter ActiveFilter)
{
    public static ClipboardState Empty { get; } = new(Array.Empty<ClipboardEntryItem>(), ClipboardCategoryFilter.All);
}

public sealed record ShelfFileItem(
    Guid Id,
    string FileName,
    string FullPath,
    string ExtensionBadge,
    long SizeBytes,
    bool IsDirectory,
    SKImage? Thumbnail = null);

public sealed record FileShelfState(
    IReadOnlyList<ShelfFileItem> Files,
    bool IsPhoneTransferActive,
    string? TransferUrl,
    SKImage? QrCodeImage,
    string StatusNote,
    bool IsFirewallBlocking = false)
{
    public static FileShelfState Empty { get; } = new(Array.Empty<ShelfFileItem>(), false, null, null, string.Empty);
}

public sealed record CallsPrivacyState(
    bool MicInUse,
    bool CameraInUse,
    bool IsMicMuted,
    string ActiveMicApp,
    string ActiveCameraApp,
    TimeSpan CallElapsed,
    string InputDeviceName,
    IReadOnlyList<AudioEndpointInfo> InputDevices,
    bool IsTestingAudio,
    float MicInputLevel = 0f,
    bool IsMicTesting = false,
    int MicTestPeakPercent = 0,
    bool HasCamera = false,
    string CameraName = "Camera",
    bool IsCameraPreviewOpen = false,
    SKImage? CameraPreviewFrame = null,
    string CameraStatusNote = "")
{
    public static CallsPrivacyState Empty { get; } = new(
        false, false, false, string.Empty, string.Empty, TimeSpan.Zero, "Default Microphone", Array.Empty<AudioEndpointInfo>(), false);
}

public enum AgentRunStatus
{
    NeedsYou,
    Working,
    Done
}

public sealed record AgentStatusItem(
    string Id,
    string Name,
    string ActionText,
    string Workspace,
    AgentRunStatus Status,
    DateTimeOffset UpdatedAt,
    DateTimeOffset StartedAt,
    int ProcessId = 0);

public sealed record AgentsState(
    IReadOnlyList<AgentStatusItem> Agents)
{
    public static AgentsState Empty { get; } = new(Array.Empty<AgentStatusItem>());

    public int NeedsYouCount => Agents.Count(a => a.Status == AgentRunStatus.NeedsYou);
    public int WorkingCount => Agents.Count(a => a.Status == AgentRunStatus.Working);
    public int DoneCount => Agents.Count(a => a.Status == AgentRunStatus.Done);
}

public sealed record LauncherState(
    bool IsRecording,
    TimeSpan RecordingDuration,
    string? LastPickedHex,
    IReadOnlyList<LauncherSlotConfig> Slots)
{
    public static LauncherState Empty { get; } = new(false, TimeSpan.Zero, null, Array.Empty<LauncherSlotConfig>());
}

public sealed record PcDeckDeviceInfo(
    string Id,
    string Name,
    string TokenHash,
    DateTime CreatedUtc,
    DateTime LastSeenUtc,
    bool IsSaved = true);

public sealed record PcDeckPendingApproval(
    string RequestId,
    string DeviceName,
    string RemoteIp,
    DateTime ExpiresUtc);

public sealed record PcDeckState(
    bool IsRunning,
    string ServerUrl,
    string PairingUrl,
    string PairingCode,
    bool ShowQr,
    bool ShowTutorial,
    int ConnectedCount,
    string ConnectedDeviceName,
    IReadOnlyList<PcDeckDeviceInfo> PairedDevices,
    PcDeckPendingApproval? PendingApproval,
    string StatusNote,
    bool IsFirewallBlocking = false)
{
    public static PcDeckState Off { get; } = new(
        IsRunning: false,
        ServerUrl: string.Empty,
        PairingUrl: string.Empty,
        PairingCode: string.Empty,
        ShowQr: false,
        ShowTutorial: false,
        ConnectedCount: 0,
        ConnectedDeviceName: string.Empty,
        PairedDevices: Array.Empty<PcDeckDeviceInfo>(),
        PendingApproval: null,
        StatusNote: "Off until you turn it on");
}

public sealed record FocusTimerState(
    bool IsRunning,
    TimeSpan Remaining,
    TimeSpan TotalDuration,
    int BreakMinutes = 5)
{
    public static FocusTimerState Default { get; } = new(false, TimeSpan.FromMinutes(25), TimeSpan.FromMinutes(25), 5);
}
