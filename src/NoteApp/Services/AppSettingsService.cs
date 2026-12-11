using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NoteApp.Services;

public sealed class AppSettingsService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string SettingsFilePath { get; }
    public AppSettings Current { get; private set; }

    public AppSettingsService() : this(AppPaths.SettingsFile)
    {
    }

    // Tests point this at a temporary file; the app uses the parameterless overload.
    public AppSettingsService(string settingsFilePath)
    {
        SettingsFilePath = settingsFilePath;
        Current = Load();
    }

    // Through a temporary file, as DraftStore does: the file is rewritten often (zoom, reminder
    // checkpoint, update check), and a crash in the middle of a write used to leave a truncated
    // file that loaded as the defaults — every setting gone, the backup password with them.
    // The settings apply in memory either way; false when the file could not be written (locked
    // by another program, a read-only folder), which only the explicit "Save settings" reports.
    public bool Save(AppSettings settings)
    {
        Current = settings;
        var temporary = SettingsFilePath + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            File.WriteAllText(temporary, JsonSerializer.Serialize(PersistedSettings.From(settings), SerializerOptions));
            File.Move(temporary, SettingsFilePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }

    private AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
                return AppSettings.Default;

            var persisted = JsonSerializer.Deserialize<PersistedSettings>(File.ReadAllText(SettingsFilePath), SerializerOptions);
            return persisted?.ToSettings() ?? AppSettings.Default;
        }
        catch
        {
            return AppSettings.Default;
        }
    }

    // On-disk shape. The backup password is protected with DPAPI (current user)
    // rather than written in clear; the legacy `BackupPassword` field is still
    // read so existing files keep working and get upgraded on the next save.
    private sealed record PersistedSettings(
        bool ConfirmNoteDeletion,
        bool ConfirmTagDeletion,
        StartupPage LaunchPage,
        bool IsDarkMode,
        string? BackupFolderPath,
        string? BackupPasswordProtected,
        string? BackupPassword,
        // Nullable so a file written before the setting existed takes the default
        // rather than "never".
        int? LockEncryptedNotesAfterMinutes,
        AutoBackupInterval? AutoBackup = null,
        int? KeepBackups = null,
        double? EditorZoom = null,
        bool? LockEncryptedNotesWhenWindowsLocks = null,
        int? KeepVersions = null,
        bool? CloseToTray = null,
        bool? QuickNoteHotKey = null,
        DateTime? LastReminderCheckUtc = null,
        bool? CheckForUpdates = null,
        DateTime? LastUpdateCheckUtc = null)
    {
        public static PersistedSettings From(AppSettings settings) => new(
            settings.ConfirmNoteDeletion,
            settings.ConfirmTagDeletion,
            settings.LaunchPage,
            settings.IsDarkMode,
            settings.BackupFolderPath,
            Protect(settings.BackupPassword),
            BackupPassword: null,
            settings.LockEncryptedNotesAfterMinutes,
            settings.AutoBackup,
            settings.KeepBackups,
            settings.EditorZoom,
            settings.LockEncryptedNotesWhenWindowsLocks,
            settings.KeepVersions,
            settings.CloseToTray,
            settings.QuickNoteHotKey,
            settings.LastReminderCheckUtc,
            settings.CheckForUpdates,
            settings.LastUpdateCheckUtc);

        public AppSettings ToSettings() => new(
            ConfirmNoteDeletion,
            ConfirmTagDeletion,
            LaunchPage,
            IsDarkMode,
            Unprotect(BackupPasswordProtected) ?? BackupPassword ?? string.Empty,
            string.IsNullOrWhiteSpace(BackupFolderPath) ? AppSettings.DefaultBackupFolderPath : BackupFolderPath,
            LockEncryptedNotesAfterMinutes ?? AppSettings.Default.LockEncryptedNotesAfterMinutes,
            AutoBackup ?? AppSettings.Default.AutoBackup,
            KeepBackups ?? AppSettings.Default.KeepBackups,
            Math.Clamp(EditorZoom ?? AppSettings.Default.EditorZoom, AppSettings.MinEditorZoom, AppSettings.MaxEditorZoom),
            LockEncryptedNotesWhenWindowsLocks ?? AppSettings.Default.LockEncryptedNotesWhenWindowsLocks,
            Math.Max(0, KeepVersions ?? AppSettings.Default.KeepVersions),
            CloseToTray ?? AppSettings.Default.CloseToTray,
            QuickNoteHotKey ?? AppSettings.Default.QuickNoteHotKey,
            LastReminderCheckUtc is { } check ? DateTime.SpecifyKind(check, DateTimeKind.Utc) : null,
            CheckForUpdates ?? AppSettings.Default.CheckForUpdates,
            LastUpdateCheckUtc is { } updateCheck ? DateTime.SpecifyKind(updateCheck, DateTimeKind.Utc) : null);

        private static string? Protect(string value) =>
            string.IsNullOrEmpty(value)
                ? null
                : Convert.ToBase64String(ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(value), optionalEntropy: null, DataProtectionScope.CurrentUser));

        private static string? Unprotect(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return null;

            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                    Convert.FromBase64String(value), optionalEntropy: null, DataProtectionScope.CurrentUser));
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                // Another Windows account or a tampered file: the password has to be re-entered.
                return null;
            }
        }
    }
}
