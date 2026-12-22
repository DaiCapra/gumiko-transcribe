using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using GumikoTranscribe.Controllers;
using GumikoTranscribe.Data;
using GumikoTranscribe.Presentation;
using GumikoTranscribe.Presentation.Overlay;

namespace GumikoTranscribe;

public partial class App : Application
{
    private const int MaxRecoveredErrors = 10;
    private static readonly TimeSpan _errorWindow = TimeSpan.FromSeconds(5);

    // Created outside the service container so a failure to build the container is still recorded.
    private readonly CrashLog _crashLog = new(AppPaths.Default);
    private readonly Queue<DateTime> _recentErrors = new();
    private ServiceProvider? _services;

    /// <summary>The main window closed and the app is shutting down.</summary>
    public event Action? MainWindowClosed;

    /// <summary>True on the first run after installing, to ask whether to start with Windows.</summary>
    public bool AskStartWithWindows { get; init; }

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            _services = new ServiceCollection()
                .AddGumikoTranscribe()
                .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });

            // Before any window, so all of them show their text in the chosen language, and again on each change.
            var settings = _services.GetRequiredService<ISettingsController>();
            settings.ApplyDisplayLanguage();
            settings.DisplayLanguageChanged += (_, _) => Translator.Instance.Refresh();

            var log = _services.GetRequiredService<IAppLog>();
            log.Write("Gumiko Transcribe started");

            if (!PowerThrottling.Disable())
            {
                log.Write("Windows may slow transcribing down while the app is in the background");
            }

            // Closing it quits the app (ShutdownMode in App.xaml), even with the hidden overlay still open.
            var mainWindow = _services.GetRequiredService<MainWindow>();
            MainWindow = mainWindow;
            mainWindow.Closed += (_, _) => MainWindowClosed?.Invoke();
            mainWindow.ShowOnStartup();

            // Once the window is up, so the question sits over it rather than appearing on its own.
            if (AskStartWithWindows)
            {
                var prompt = _services.GetRequiredService<StartupPrompt>();
                Dispatcher.BeginInvoke(() => prompt.AskAsync());
            }

            // Hidden until the hotkey is held; it shows and hides itself.
            _services.GetRequiredService<RecordingOverlay>();

            // After the window, so it is there to show the first clip.
            _services.GetRequiredService<IDictationController>().Start();
            _services.GetRequiredService<ISoundsController>().Start();

            // In the background, off the UI thread, so the network never slows startup; the window shows an
            // update button if a new version is found.
            var updates = _services.GetRequiredService<IUpdateController>();
            _ = Task.Run(updates.StartChecking);

            // Downloads the app closed during carry on where they stopped.
            _services.GetRequiredService<IModelsController>().ResumeDownloads();
        }
        catch (Exception ex)
        {
            Record("Startup", ex);
            MessageBox.Show(
                string.Format(Strings.App_StartFailed, ex.Message, AppPaths.Default.CrashLogFile),
                "Gumiko Transcribe",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>Shows the main window in front, for when the app is started again while it runs.</summary>
    public void BringToFront() => _services?.GetService<MainWindow>()?.BringToFront();

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        base.OnExit(e);
    }

    /// <summary>
    /// An error on the UI thread, such as a failed button click. It is recorded and the app keeps
    /// running, unless errors keep coming, which means something is broken on every frame.
    /// </summary>
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var now = DateTime.UtcNow;
        _recentErrors.Enqueue(now);
        while (now - _recentErrors.Peek() > _errorWindow)
        {
            _recentErrors.Dequeue();
        }

        if (_recentErrors.Count > MaxRecoveredErrors)
        {
            Record("UI thread, closing after repeated errors", e.Exception);
            return;
        }

        Record("UI thread", e.Exception);
        e.Handled = true;
    }

    /// <summary>An error on a background thread. The process cannot continue after this; it is only recorded.</summary>
    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            Record("Background thread", ex);
        }
    }

    /// <summary>A background task failed and nothing awaited it.</summary>
    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Record("Background task", e.Exception);
        e.SetObserved();
    }

    private void Record(string source, Exception exception)
    {
        _crashLog.Write(source, exception);

        try
        {
            _services?.GetService<IAppLog>()?.Write(
                $"Error ({source}): {exception.Message} Details saved to {AppPaths.Default.CrashLogFile}");
        }
        catch
        {
            // The crash file already has the error; the Log tab is a best-effort extra.
        }
    }
}
