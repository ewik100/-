using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace OpenMUD;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception exception)
                WriteStartupDiagnostic(exception, "Unhandled application-domain exception");
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteStartupDiagnostic(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            // Create and show the main window explicitly. This avoids relying on
            // StartupUri-generated startup behavior and gives startup failures a
            // visible diagnostic instead of leaving a headless process behind.
            var window = new MainWindow
            {
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                ShowActivated = true,
                ShowInTaskbar = true,
                WindowState = WindowState.Normal
            };

            MainWindow = window;
            window.Show();
            window.Activate();

            // Re-assert visibility after the first dispatcher/layout pass.
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                if (!window.IsVisible)
                    window.Show();

                if (window.WindowState == WindowState.Minimized)
                    window.WindowState = WindowState.Normal;

                window.Activate();
            }));
        }
        catch (Exception exception)
        {
            WriteStartupDiagnostic(exception, "Failed to create or display the main window");
            MessageBox.Show(
                $"OpenMUD не смог открыть главное окно.\n\n{exception.Message}\n\nЖурнал диагностики: {DiagnosticPath}",
                "Ошибка запуска OpenMUD",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteStartupDiagnostic(e.Exception, "Unhandled UI dispatcher exception");
        MessageBox.Show(
            $"В OpenMUD произошла ошибка. Подробности записаны в журнал:\n{DiagnosticPath}\n\n{e.Exception.Message}",
            "Ошибка OpenMUD",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
        Shutdown(-1);
    }

    private static string DiagnosticPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OpenMUD",
        "startup.log");

    internal static void WriteStartupDiagnostic(Exception exception, string context)
    {
        try
        {
            var directory = Path.GetDirectoryName(DiagnosticPath)!;
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                DiagnosticPath,
                $"[{DateTimeOffset.Now:O}] {context}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Diagnostics must never introduce a second startup failure.
        }
    }
}
