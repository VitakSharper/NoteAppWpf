using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MaterialDesignThemes.Wpf;
using Microsoft.Win32;
using NoteApp.Services;

namespace NoteApp.ViewModels;

// The lock delay is picked from a list, so the label lives with the value.
public sealed record LockTimeoutOption(int Minutes)
{
    public override string ToString() => Minutes switch
    {
        0 => "Never",
        1 => "1 minute",
        _ => $"{Minutes} minutes"
    };

    public static readonly IReadOnlyList<LockTimeoutOption> All =
        [new(0), new(1), new(2), new(5), new(10), new(15), new(30)];

    public static LockTimeoutOption For(int minutes) =>
        All.FirstOrDefault(o => o.Minutes == minutes)
        ?? All.Single(o => o.Minutes == AppSettings.Default.LockEncryptedNotesAfterMinutes);
}

// How many backups an automatic one leaves behind.
public sealed record KeepBackupsOption(int Count)
{
    public override string ToString() => Count == 0 ? "All of them" : $"The last {Count}";

    public static readonly IReadOnlyList<KeepBackupsOption> All = [new(5), new(10), new(20), new(50), new(0)];

    public static KeepBackupsOption For(int count) =>
        All.FirstOrDefault(o => o.Count == count)
        ?? All.Single(o => o.Count == AppSettings.Default.KeepBackups);
}

// How many earlier states of a note a save keeps.
public sealed record KeepVersionsOption(int Count)
{
    public override string ToString() => Count == 0 ? "None (no history)" : $"The last {Count}";

    public static readonly IReadOnlyList<KeepVersionsOption> All = [new(0), new(5), new(10), new(20), new(50)];

    public static KeepVersionsOption For(int count) =>
        All.FirstOrDefault(o => o.Count == count)
        ?? All.Single(o => o.Count == AppSettings.Default.KeepVersions);
}

public partial class SettingsViewModel : ObservableObject
{
    private readonly AppSettingsService _settingsService;
    private readonly BackupService _backupService;

    [ObservableProperty] private bool _confirmNoteDeletion;
    [ObservableProperty] private bool _confirmTagDeletion;
    [ObservableProperty] private StartupPage _startupPage;
    [ObservableProperty] private bool _isDarkMode;
    [ObservableProperty] private string _backupPassword = "";
    [ObservableProperty] private string _backupFolderPath = AppSettings.DefaultBackupFolderPath;
    [ObservableProperty] private bool _isBackingUp;
    [ObservableProperty] private LockTimeoutOption _lockTimeout = LockTimeoutOption.For(AppSettings.Default.LockEncryptedNotesAfterMinutes);
    [ObservableProperty] private bool _lockWhenWindowsLocks = AppSettings.Default.LockEncryptedNotesWhenWindowsLocks;
    [ObservableProperty] private KeepVersionsOption _keepVersions = KeepVersionsOption.For(AppSettings.Default.KeepVersions);
    [ObservableProperty] private bool _closeToTray = AppSettings.Default.CloseToTray;
    [ObservableProperty] private bool _quickNoteHotKey = AppSettings.Default.QuickNoteHotKey;
    [ObservableProperty] private bool _checkForUpdates = AppSettings.Default.CheckForUpdates;

    public IReadOnlyList<KeepVersionsOption> KeepVersionsOptions { get; } = KeepVersionsOption.All;
    [ObservableProperty] private AutoBackupInterval _autoBackup;
    [ObservableProperty] private KeepBackupsOption _keepBackups = KeepBackupsOption.For(AppSettings.Default.KeepBackups);

    public IReadOnlyList<StartupPage> StartupPages { get; } = Enum.GetValues<StartupPage>();
    public IReadOnlyList<LockTimeoutOption> LockTimeouts { get; } = LockTimeoutOption.All;
    public IReadOnlyList<AutoBackupInterval> AutoBackupIntervals { get; } = Enum.GetValues<AutoBackupInterval>();
    public IReadOnlyList<KeepBackupsOption> KeepBackupsOptions { get; } = KeepBackupsOption.All;
    public string SettingsFilePath => _settingsService.SettingsFilePath;

    public event Action<string>? ShowMessage;
    public event Action? CloseRequested;

    public bool CanBackup => !IsBackingUp && !string.IsNullOrWhiteSpace(BackupPassword);

    public SettingsViewModel(AppSettingsService settingsService, BackupService backupService)
    {
        _settingsService = settingsService;
        _backupService = backupService;
        LoadFrom(_settingsService.Current);
    }

    partial void OnIsBackingUpChanged(bool value) => OnPropertyChanged(nameof(CanBackup));
    partial void OnBackupPasswordChanged(string value) => OnPropertyChanged(nameof(CanBackup));

    // The theme repaints the window at once, so it is saved at once too: switched but never
    // saved, it came back light at the next start. Only this field — the rest of the form
    // still waits for "Save settings".
    partial void OnIsDarkModeChanged(bool value)
    {
        ApplyTheme(value);
        if (!_isLoading)
            _settingsService.Save(_settingsService.Current with { IsDarkMode = value });
    }

    // The schedule is saved at once: it lives in the backup card, far from "Save settings",
    // and a schedule picked but never saved would silently never run.
    private bool _isLoading;
    partial void OnAutoBackupChanged(AutoBackupInterval value) => PersistUnlessLoading();
    partial void OnKeepBackupsChanged(KeepBackupsOption value) => PersistUnlessLoading();

    private void PersistUnlessLoading()
    {
        if (!_isLoading)
            PersistSettings();
    }

    // From the current settings, not a new record: the ones this form does not show (the
    // editor zoom, set with Ctrl+wheel) must survive a "Save settings".
    private bool PersistSettings()
    {
        return _settingsService.Save(_settingsService.Current with
        {
            ConfirmNoteDeletion = ConfirmNoteDeletion,
            ConfirmTagDeletion = ConfirmTagDeletion,
            LaunchPage = StartupPage,
            IsDarkMode = IsDarkMode,
            BackupPassword = BackupPassword,
            BackupFolderPath = BackupFolderPath,
            LockEncryptedNotesAfterMinutes = LockTimeout.Minutes,
            LockEncryptedNotesWhenWindowsLocks = LockWhenWindowsLocks,
            KeepVersions = KeepVersions.Count,
            CloseToTray = CloseToTray,
            QuickNoteHotKey = QuickNoteHotKey,
            CheckForUpdates = CheckForUpdates,
            AutoBackup = AutoBackup,
            KeepBackups = KeepBackups.Count
        });
    }

    [RelayCommand]
    private void Save()
    {
        ShowMessage?.Invoke(PersistSettings()
            ? "Settings saved."
            : $"Settings applied, but {_settingsService.SettingsFilePath} could not be written: they will be lost at the next start.");
    }

    [RelayCommand]
    private async Task BackupAsync()
    {
        PersistSettings();

        IsBackingUp = true;
        try
        {
            var result = await _backupService.ExportAsync(BackupPassword, BackupFolderPath);
            result.Match(
                success: path => ShowMessage?.Invoke($"Backup saved to {path}"),
                failure: error => ShowMessage?.Invoke($"Backup failed: {error.Message}"));
        }
        finally
        {
            IsBackingUp = false;
        }
    }

    [RelayCommand]
    private void BrowseBackupFolder()
    {
        var dialog = new OpenFolderDialog { Title = "Select backup folder" };

        if (Directory.Exists(BackupFolderPath))
            dialog.InitialDirectory = BackupFolderPath;

        if (dialog.ShowDialog() == true)
            BackupFolderPath = dialog.FolderName;
    }

    [RelayCommand]
    private void OpenBackupFolder()
    {
        // Walk up to the nearest existing ancestor so Explorer always opens something
        var path = BackupFolderPath;
        while (!string.IsNullOrEmpty(path) && !Directory.Exists(path))
            path = Path.GetDirectoryName(path);

        if (string.IsNullOrEmpty(path))
            path = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        Process.Start(new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = true
        });
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    [RelayCommand]
    private void ResetDefaults()
    {
        LoadFrom(AppSettings.Default);
        Save();
    }

    private void LoadFrom(AppSettings settings)
    {
        _isLoading = true;
        try { Fill(settings); }
        finally { _isLoading = false; }
    }

    private void Fill(AppSettings settings)
    {
        ConfirmNoteDeletion = settings.ConfirmNoteDeletion;
        ConfirmTagDeletion = settings.ConfirmTagDeletion;
        StartupPage = settings.LaunchPage;
        IsDarkMode = settings.IsDarkMode;
        BackupPassword = settings.BackupPassword;
        BackupFolderPath = settings.BackupFolderPath;
        LockTimeout = LockTimeoutOption.For(settings.LockEncryptedNotesAfterMinutes);
        LockWhenWindowsLocks = settings.LockEncryptedNotesWhenWindowsLocks;
        KeepVersions = KeepVersionsOption.For(settings.KeepVersions);
        CloseToTray = settings.CloseToTray;
        QuickNoteHotKey = settings.QuickNoteHotKey;
        CheckForUpdates = settings.CheckForUpdates;
        AutoBackup = settings.AutoBackup;
        KeepBackups = KeepBackupsOption.For(settings.KeepBackups);
    }

    public static void ApplyTheme(bool isDark)
    {
        var paletteHelper = new PaletteHelper();
        var theme = paletteHelper.GetTheme();
        theme.SetBaseTheme(isDark ? BaseTheme.Dark : BaseTheme.Light);

        // Modern Violet accent
        var violet = Color.FromRgb(0x6C, 0x79, 0xFF);
        var violetLight = Color.FromRgb(0x9A, 0xA3, 0xFF); // lighter for dark-mode contrast
        theme.SetPrimaryColor(isDark ? violetLight : violet);
        theme.SetSecondaryColor(isDark ? violetLight : violet);

        paletteHelper.SetTheme(theme);
    }
}
