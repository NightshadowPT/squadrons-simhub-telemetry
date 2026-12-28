using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using SquadronsTelemetry.Core.Diagnostics;

namespace SquadronsTelemetry.App;

public partial class App : Application
{
    private static readonly string LogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MotionForge");

    private static readonly string LogPath = Path.Combine(LogDir, "startup.log");

    protected override async void OnStartup(StartupEventArgs e)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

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
            AppDiagnosticsLogger.Error("TASK", "UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        SplashWindow? splash = null;
        try
        {
            WriteLog($"=== Starting Motion Forge ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
            WriteLog($"BaseDirectory: {AppContext.BaseDirectory}");
            WriteLog($".NET Runtime: {Environment.Version} | OS: {Environment.OSVersion}");
            AppDiagnosticsLogger.Info("STARTUP", $"=== Starting Motion Forge | BaseDir={AppContext.BaseDirectory} | .NET={Environment.Version} | OS={Environment.OSVersion} ===");

            base.OnStartup(e);

            var sw = Stopwatch.StartNew();
            splash = new SplashWindow();
            splash.Show();

            // Let WPF paint the splash screen & begin initial fill animation
            await Task.Delay(180);
            splash.AnimateProgressTo(0.68, 520);

            WriteLog("Creating MainWindow...");
            var window = new MainWindow();
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            bool startMinimized =
                e.Args.Any(a => a.Equals(SquadronsTelemetry.Windows.SystemIntegration.WindowsStartupService.MinimizedArgument, StringComparison.OrdinalIgnoreCase)) ||
                window.ShouldStartMinimized;

            // Smoothly finish the animated loading bar to 100% before revealing MainWindow or tucking into System Tray
            int remainingMs = (int)Math.Max(420, 1750 - sw.ElapsedMilliseconds);
            splash.AnimateProgressTo(1.0, Math.Max(260, remainingMs - 160));
            await Task.Delay(remainingMs);

            if (startMinimized)
            {
                window.StartHiddenInTray();
                WriteLog("MainWindow started minimized to System Tray.");
                AppDiagnosticsLogger.Info("STARTUP", "MainWindow started minimized to System Tray.");
            }
            else
            {
                window.Show();
                window.Activate();
                WriteLog("MainWindow shown successfully.");
                AppDiagnosticsLogger.Info("STARTUP", "MainWindow shown successfully.");
            }

            await splash.FadeOutAndCloseAsync(320);
        }
        catch (Exception ex)
        {
            try { splash?.Close(); } catch { }
            ReportCrash("Startup Error", ex);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppDiagnosticsLogger.Info("SHUTDOWN", $"Application exiting with code {e.ApplicationExitCode}.");
        base.OnExit(e);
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
        AppDiagnosticsLogger.Error("FATAL", title, ex);
        try
        {
            string details =
                $"Motion Forge encountered an error:\n\n" +
                $"{ex.GetType().Name}: {ex.Message}\n\n" +
                $"{(ex.InnerException != null ? $"Inner: {ex.InnerException.GetType().Name}: {ex.InnerException.Message}\n\n" : "")}" +
                $"Diagnostic logs saved to:\n{AppDiagnosticsLogger.LogFilePath}\n{LogPath}";

            MessageBox.Show(details, $"Motion Forge — {title}", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch
        {
            // Ignore if MessageBox cannot display
        }
    }
}
