using System.IO;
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

        // Auto-heal Open With & Explorer menu paths if SiamSee.exe was moved/renamed
        FileAssociationHelper.RepairRegistrationIfMoved();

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
        string dropDir = Path.Combine(Path.GetTempPath(), $"SiamSee_MultiSelect_{cleanVerb}");
        Directory.CreateDirectory(dropDir);

        // 1. Every spawned Explorer process writes its own file list FIRST (zero contention, zero dropped files!)
        string ticketPath = Path.Combine(dropDir, $"{Environment.ProcessId}_{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllLinesAsync(ticketPath, ownFiles);
        }
        catch { }

        // 2. Elect a single primary collector via Mutex; all other instances exit immediately
        using var mutex = new Mutex(initiallyOwned: true, mutexName, out bool isPrimary);
        if (!isPrimary)
            return null;

        // 3. Primary waits until no new Explorer-spawned tickets arrive for 650ms (max 6s for huge batches)
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long startTicks = Environment.TickCount64;
        long lastArrivalTicks = startTicks;

        while (Environment.TickCount64 - startTicks < 6000)
        {
            bool gotNew = false;
            string[] tickets;
            try { tickets = Directory.GetFiles(dropDir, "*.txt"); }
            catch { tickets = Array.Empty<string>(); }

            foreach (string t in tickets)
            {
                try
                {
                    var lines = await File.ReadAllLinesAsync(t);
                    foreach (string line in lines)
                    {
                        if (!string.IsNullOrWhiteSpace(line) && File.Exists(line) && seen.Add(line))
                        {
                            results.Add(line);
                            gotNew = true;
                        }
                    }
                    File.Delete(t);
                }
                catch
                {
                    // File might still be finishing its write; retry on next poll tick
                    gotNew = true;
                }
            }

            if (gotNew)
                lastArrivalTicks = Environment.TickCount64;
            else if (Environment.TickCount64 - lastArrivalTicks >= 650 && results.Count > 0)
                break;

            await Task.Delay(50);
        }

        // Ensure own files are always included
        foreach (string f in ownFiles)
            if (File.Exists(f) && seen.Add(f)) results.Add(f);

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
