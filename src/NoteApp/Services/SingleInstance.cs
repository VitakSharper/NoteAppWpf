using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace NoteApp.Services;

// One NoteApp per data folder. Started again — the exe launched while the first one sits in the
// notification area — it brings the first window forward and exits, instead of running a second
// tray icon, a second reminder timer and a second automatic backup. A test instance has its own
// data folder (NOTEAPP_DataFolder), hence its own names, and still runs beside the real one.
// Names in the Local\ namespace: one instance per Windows session, not per machine.
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _showRequest;
    private readonly RegisteredWaitHandle? _listener;

    // False when another instance runs on the same data folder: it has been asked to show itself.
    public bool IsFirst { get; }

    // showRequested runs on a thread-pool thread, each time another start asks.
    public SingleInstance(string dataFolder, Action showRequested)
    {
        var name = NameFor(dataFolder);
        _mutex = new Mutex(initiallyOwned: true, $@"Local\{name}.instance", out var createdNew);
        IsFirst = createdNew;
        _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.show");

        if (IsFirst)
        {
            _listener = ThreadPool.RegisterWaitForSingleObject(_showRequest, (_, _) => showRequested(), null,
                Timeout.Infinite, executeOnlyOnce: false);
        }
        else
        {
            // This process was just started by the user, so it may hand its right to the
            // foreground over: without that, Windows only flashes the other window's taskbar button.
            AllowSetForegroundWindow(AnyProcess);
            _showRequest.Set();
        }
    }

    // The same folder however it was written (case, trailing separator, relative path).
    public static string NameFor(string dataFolder)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataFolder)).ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(folder));
        return $"NoteApp-{Convert.ToHexString(hash, 0, 12)}";
    }

    public void Dispose()
    {
        _listener?.Unregister(null);
        _showRequest.Dispose();
        if (IsFirst)
            _mutex.ReleaseMutex();
        _mutex.Dispose();
    }

    private const int AnyProcess = -1;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
