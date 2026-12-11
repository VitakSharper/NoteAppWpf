using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Win32;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.DependencyInjection;
using NoteApp.Data;
using NoteApp.Data.Repositories;
using NoteApp.Services;
using NoteApp.ViewModels;
using NoteApp.Views;

namespace NoteApp;

public partial class App : Application
{
    private static string CrashLogPath => AppPaths.CrashLog;

    private ServiceProvider? _serviceProvider;
    private MainViewModel? _mainViewModel;
    private MainWindow? _mainWindow;
    private TrayIcon? _tray;
    private GlobalHotKey? _quickNoteKey;
    private QuickNoteWindow? _quickNote;
    private SingleInstance? _instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

        // BaseDirectory, not the current directory: the latter depends on how the
        // exe was launched (shortcut, terminal, double-click) and appsettings.json
        // sits next to the binary. In the published build that binary is a
        // self-extracting bundle (IncludeAllContentForSelfExtract, see NoteApp.csproj),
        // so BaseDirectory is the extraction folder in %TEMP% and the copy an operator
        // drops beside the exe has to be read from ProcessPath as well - last one wins.
        var exeDirectory = Path.GetDirectoryName(Environment.ProcessPath);

        // Environment and command line come last so they can override the user secrets:
        // NOTEAPP_ConnectionStrings__NoteDb / --ConnectionStrings:NoteDb= point a test
        // instance at a scratch database, NOTEAPP_DataFolder / --DataFolder= give it its
        // own settings, crash log, drafts and backups (see AppPaths).
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile(Path.Combine(exeDirectory ?? AppContext.BaseDirectory, "appsettings.json"), optional: true)
            .AddUserSecrets<App>(optional: true)
            .AddEnvironmentVariables(EnvironmentPrefix)
            .AddCommandLine(e.Args)
            .Build();

        AppPaths.UseDataFolder(configuration["DataFolder"]);

        // Already running on this data folder: that instance comes forward, this one goes.
        _instance = new SingleInstance(AppPaths.DataFolder,
            () => Dispatcher.BeginInvoke(new Action(() => _mainWindow?.ShowFromTray())));
        if (!_instance.IsFirst)
        {
            _instance.Dispose();
            _instance = null;
            Shutdown();
            return;
        }

        var services = new ServiceCollection();

        var connectionString = configuration.GetConnectionString("NoteDb")
            ?? throw new InvalidOperationException("Connection string 'NoteDb' not found. Run: dotnet user-secrets set \"ConnectionStrings:NoteDb\" \"<your-connection-string>\"");

        // A factory rather than a scoped context: everything below is resolved
        // from the root provider, so a scoped DbContext would live as long as the
        // app and fail as soon as two async operations overlapped.
        services.AddDbContextFactory<NoteDbContext>(options =>
            options.UseSqlServer(connectionString));

        services.AddSingleton<AppSettingsService>();
        // How many versions a save keeps is read from the settings at each save.
        services.AddSingleton<INoteRepository>(sp => new NoteRepository(
            sp.GetRequiredService<IDbContextFactory<NoteDbContext>>(),
            () => sp.GetRequiredService<AppSettingsService>().Current.KeepVersions));
        services.AddSingleton<ITagRepository, TagRepository>();
        services.AddSingleton<NoteService>();

        var sqlBuilder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString);
        services.AddSingleton(new BackupService(connectionString, sqlBuilder.InitialCatalog));
        services.AddSingleton<AutoBackupService>();
        services.AddSingleton<DraftStore>();

        services.AddTransient<NoteListViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddTransient<TagManagerViewModel>();
        services.AddTransient<MainViewModel>();

        _serviceProvider = services.BuildServiceProvider();

        // Apply saved theme before showing the window
        var settingsService = _serviceProvider.GetRequiredService<AppSettingsService>();
        SettingsViewModel.ApplyTheme(settingsService.Current.IsDarkMode);

        _mainViewModel = _serviceProvider.GetRequiredService<MainViewModel>();
        var mainWindow = new MainWindow
        {
            DataContext = _mainViewModel
        };

        // Raised on a thread of their own; static, so unhooked again in OnExit.
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        // A test instance says so in its title bar: two windows that look the same but
        // write to different databases are an accident waiting to happen.
        if (IsOverridden(configuration, "ConnectionStrings:NoteDb"))
            mainWindow.Title = $"NoteApp — {sqlBuilder.InitialCatalog} (test instance)";

        _mainWindow = mainWindow;
        _tray = new TrayIcon();
        _tray.OpenRequested += mainWindow.ShowFromTray;
        _tray.QuickNoteRequested += ShowQuickNote;
        _tray.ExitRequested += mainWindow.ExitFromTray;
        mainWindow.Tray = _tray;
        _mainViewModel.ReminderDue += (title, text, open) => _tray.Notify(title, text, () =>
        {
            mainWindow.ShowFromTray();
            open();
        });
        SessionEnding += (_, _) => mainWindow.PrepareForSessionEnd();

        if (settingsService.Current.QuickNoteHotKey)
        {
            _quickNoteKey = new GlobalHotKey(mainWindow, System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Alt,
                System.Windows.Input.Key.N, ShowQuickNote);
            if (!_quickNoteKey.IsRegistered)
                _mainViewModel.MessageQueue.Enqueue("Ctrl+Alt+N is already taken by another program: the quick-note shortcut is off (the tray icon still has Quick note).");
        }

        mainWindow.Show();
        _ = OfferUpdateLaterAsync(_mainViewModel);
    }

    private static readonly System.Net.Http.HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    // Not during startup: half a minute in, once.
    private static async Task OfferUpdateLaterAsync(MainViewModel vm)
    {
        await Task.Delay(TimeSpan.FromSeconds(30));
        var current = typeof(App).Assembly.GetName().Version ?? new Version(0, 0, 0);
        await vm.OfferUpdateAsync(() => UpdateCheck.FetchAsync(Http, CancellationToken.None), current, DateTime.UtcNow);
    }

    // One at a time: the shortcut again brings the open one to the front.
    private void ShowQuickNote()
    {
        if (_quickNote is { IsLoaded: true })
        {
            _quickNote.Activate();
            return;
        }

        if (_mainViewModel is not { } vm)
            return;

        _quickNote = new QuickNoteWindow(vm.SaveQuickNoteAsync);
        _quickNote.Closed += (_, _) => _quickNote = null;
        _quickNote.Show();
    }

    public const string EnvironmentPrefix = "NOTEAPP_";

    // True when the winning value comes from the environment or the command line
    // rather than from the files and user secrets a normal launch reads.
    private static bool IsOverridden(IConfigurationRoot configuration, string key) =>
        configuration.Providers.Reverse().FirstOrDefault(p => p.TryGet(key, out _))
            is EnvironmentVariablesConfigurationProvider or CommandLineConfigurationProvider;

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
            LockForAbsence("when Windows was locked");
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
            LockForAbsence("before the computer went to sleep");
    }

    private void LockForAbsence(string why) =>
        Dispatcher.BeginInvoke(new Func<Task>(() => _mainViewModel?.LockForAbsenceAsync(why) ?? Task.CompletedTask));

    protected override void OnExit(ExitEventArgs e)
    {
        _quickNoteKey?.Dispose();
        _tray?.Dispose();
        _mainViewModel?.SaveReminderCheckpoint();
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        // A password copied in the last 30 s does not stay on the clipboard after NoteApp.
        SensitiveClipboard.ClearIfStillOurs();
        _serviceProvider?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash(e.Exception);
        MessageBox.Show(
            $"An unexpected error occurred:\n\n{e.Exception.Message}\n\nDetails were written to:\n{CrashLogPath}",
            "NoteApp", MessageBoxButton.OK, MessageBoxImage.Error);

        e.Handled = true;

        // Before the window exists there is nothing to keep alive (e.g. missing
        // connection string); afterwards, staying up beats losing unsaved notes.
        if (MainWindow is null)
            Shutdown(1);
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
            LogCrash(exception);
    }

    private static void LogCrash(Exception exception)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CrashLogPath)!);
            File.AppendAllText(CrashLogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never be the reason the app dies.
        }
    }
}
