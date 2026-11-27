using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace SiamSee;

public partial class App : Application
{
    private void Application_Startup(object sender, StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) => args.SetObserved();

        string? initialPath = e.Args.Length > 0 ? e.Args[0] : null;
        var win = new MainWindow(initialPath);
        win.Show();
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
