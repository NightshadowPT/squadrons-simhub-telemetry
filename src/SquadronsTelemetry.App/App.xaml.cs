using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace SquadronsTelemetry.App;

public partial class App : Application
{
    private static readonly string LogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SquadronsSimHubBridge");

    private static readonly string LogPath = Path.Combine(LogDir, "startup.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                ReportCrash("AppDomain Unhandled Exception", ex);
        };

        DispatcherUnhandledException += (_, args) =>
        {
            ReportCrash("UI Dispatcher Unhandled Exception", args.Exception);
            args.Handled = true;
            Shutdown(1);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteLog($"[UnobservedTaskException] {args.Exception}");
            args.SetObserved();
        };

        try
        {
            WriteLog($"=== Starting SquadronsSimHubBridge ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
            WriteLog($"BaseDirectory: {AppContext.BaseDirectory}");
            WriteLog($".NET Runtime: {Environment.Version} | OS: {Environment.OSVersion}");

            base.OnStartup(e);

            WriteLog("Creating MainWindow...");
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
            WriteLog("MainWindow shown successfully.");
        }
        catch (Exception ex)
        {
            ReportCrash("Startup Error", ex);
            Shutdown(1);
        }
    }

    private static void WriteLog(string message)
    {
        try
        {
            Directory.CreateDirectory(LogDir);
            File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // Ignore logging failures
        }
    }

    private static void ReportCrash(string title, Exception ex)
    {
        WriteLog($"[FATAL: {title}] {ex}");
        try
        {
            string details =
                $"SquadronsSimHubBridge encountered an error during startup:\n\n" +
                $"{ex.GetType().Name}: {ex.Message}\n\n" +
                $"{(ex.InnerException != null ? $"Inner: {ex.InnerException.GetType().Name}: {ex.InnerException.Message}\n\n" : "")}" +
                $"Full log saved to:\n{LogPath}";

            MessageBox.Show(details, $"SquadronsSimHubBridge — {title}", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch
        {
            // Ignore if MessageBox cannot display
        }
    }
}
