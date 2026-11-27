using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using SiamCore;
using SiamSee.Models;

namespace SiamSee;

public partial class App : Application
{
    private async void Application_Startup(object sender, StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) => args.SetObserved();

        if (e.Args.Length >= 2 && IsExplorerVerb(e.Args[0]))
        {
            string verb = e.Args[0].ToLowerInvariant();
            var initialFiles = e.Args.Skip(1).Where(File.Exists).ToList();
            if (initialFiles.Count == 0)
            {
                Shutdown();
                return;
            }

            // Collect multi-selected files launched in parallel by Windows Explorer into ONE window!
            var collected = await CollectExplorerMultiSelectAsync(verb, initialFiles);
            if (collected == null)
            {
                // Handed off to the primary instance
                Shutdown();
                return;
            }

            ApplySavedTheme();
            LaunchVerbWindow(verb, collected);
            return;
        }

        string? initialPath = e.Args.Length > 0 ? e.Args[0] : null;
        var win = new MainWindow(initialPath);
        win.Show();
    }

    private static bool IsExplorerVerb(string arg) => arg.ToLowerInvariant() is
        "--view" or "--decorate" or "--batch" or "--rotate" or "--convert" or "--resize";

    private static async Task<List<string>?> CollectExplorerMultiSelectAsync(string verb, List<string> ownFiles)
    {
        string cleanVerb = verb.TrimStart('-');
        string mutexName = $@"Local\SiamSee_Verb_{cleanVerb}";
        string pipeName = $"SiamSee_Pipe_{cleanVerb}";

        using var mutex = new Mutex(initiallyOwned: true, mutexName, out bool isPrimary);
        if (!isPrimary)
        {
            // Forward our file path(s) to the primary collector instance and exit
            try
            {
                using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
                await client.ConnectAsync(1500);
                using var writer = new StreamWriter(client) { AutoFlush = true };
                foreach (var f in ownFiles)
                    await writer.WriteLineAsync(f);
            }
            catch { }
            return null;
        }

        // Primary instance: listen briefly to collect all sibling files from Explorer multi-select
        var results = new List<string>(ownFiles);
        var seen = new HashSet<string>(ownFiles, StringComparer.OrdinalIgnoreCase);

        using var totalCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2200));
        long lastReceivedTicks = Environment.TickCount64;

        var serverTask = Task.Run(async () =>
        {
            while (!totalCts.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        pipeName, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(totalCts.Token);
                    waitCts.CancelAfter(260);
                    await server.WaitForConnectionAsync(waitCts.Token);

                    using var reader = new StreamReader(server);
                    string? line;
                    while ((line = await reader.ReadLineAsync(totalCts.Token)) != null)
                    {
                        if (!string.IsNullOrWhiteSpace(line) && File.Exists(line) && seen.Add(line))
                        {
                            lock (results) results.Add(line);
                            Interlocked.Exchange(ref lastReceivedTicks, Environment.TickCount64);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    if (Environment.TickCount64 - Interlocked.Read(ref lastReceivedTicks) >= 240)
                        break;
                }
                catch
                {
                    break;
                }
            }
        });

        await serverTask;

        // Sort naturally by file name so multi-select order is clean & predictable
        results.Sort((a, b) => string.Compare(Path.GetFileName(a), Path.GetFileName(b), StringComparison.CurrentCultureIgnoreCase));
        return results;
    }

    private void LaunchVerbWindow(string verb, List<string> files)
    {
        if (verb == "--view")
        {
            var main = new MainWindow(files[0]);
            main.Show();
            return;
        }

        var items = files
            .Select(ImageToolsHelper.CreateExplorerItemFromFile)
            .Where(x => x != null)
            .Cast<ExplorerItem>()
            .ToList();

        if (items.Count == 0)
        {
            Shutdown();
            return;
        }

        ShutdownMode = ShutdownMode.OnLastWindowClose;

        switch (verb)
        {
            case "--convert":
                new FormatConvertWindow(null, items).Show();
                break;
            case "--resize":
                new ImageResizeWindow(null, items).Show();
                break;
            case "--batch":
                new BatchEditWindow(null, items).Show();
                break;
            case "--decorate":
                new SiamDecorateWindow(null, items).Show();
                break;
            case "--rotate":
                _ = LaunchRotateStandaloneAsync(items);
                break;
            default:
                new MainWindow(files[0]).Show();
                break;
        }
    }

    private async Task LaunchRotateStandaloneAsync(List<ExplorerItem> items)
    {
        int n = await ImageToolsHelper.ShowRotateDialogAsync(null, items);
        if (n > 0)
            SiamDialog.ShowInfo(null, "회전 완료", $"{n}개 이미지 회전을 완료했어요! ↻", SiamDialogMood.Info);
        Shutdown();
    }

    private static void ApplySavedTheme()
    {
        try
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SiamSuite", "siamsee_settings.json");
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("IsDarkTheme", out var p) && p.GetBoolean())
                {
                    ThemeManager.ApplyTheme(Current.Resources, true);
                    return;
                }
            }
        }
        catch { }
        ThemeManager.ApplyTheme(Current.Resources, false);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (e.Exception is OperationCanceledException or ObjectDisposedException)
        {
            e.Handled = true;
            return;
        }
        try
        {
            string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SiamSuite");
            Directory.CreateDirectory(logDir);
            File.AppendAllText(Path.Combine(logDir, "error.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {e.Exception}\n\n");
        }
        catch { }
        e.Handled = true;
    }
}
