using System.Windows;
using System.Windows.Threading;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Windows.Services;

namespace WSR.Windows;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\WSR.Windows.SoundRecorder";
    private const string ActivationEventName = @"Local\WSR.Windows.SoundRecorder.Activate";

    private Mutex? singleInstanceMutex;
    private EventWaitHandle? activationEvent;
    private RegisteredWaitHandle? activationWait;
    private bool ownsSingleInstanceMutex;
    private bool activationRequested;
    private bool exceptionLoggingRegistered;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Any(argument =>
                string.Equals(argument, "--smoke-test", StringComparison.OrdinalIgnoreCase)))
        {
            // Packaging CI uses this side-effect-free path to prove that the
            // published executable can load the WPF application and resources.
            // Do not touch user settings, acquire the single-instance mutex, or
            // construct a window during this probe.
            base.OnStartup(e);
            Shutdown(0);
            return;
        }

        RegisterExceptionLogging();

        var durableSettingsStore = new AppSettingsStore();
        var settings = durableSettingsStore.Load();
        LocalizationService.Current.Apply(settings.LanguagePreference);

        singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            var activationSignalled = SignalRunningInstance();
            if (!activationSignalled)
            {
                System.Windows.MessageBox.Show(
                    LocalizationService.Current.Get("AlreadyRunningMessage"),
                    LocalizationService.Current.Get("AppTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }

            singleInstanceMutex.Dispose();
            singleInstanceMutex = null;
            Shutdown();
            return;
        }

        ownsSingleInstanceMutex = true;
        StartActivationListener();
        base.OnStartup(e);
        var window = new MainWindow(new PreloadedAppSettingsStore(durableSettingsStore, settings));
        MainWindow = window;
        window.Show();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (activationRequested && TryActivateMainWindow())
        {
            activationRequested = false;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        activationWait?.Unregister(null);
        activationWait = null;
        activationEvent?.Dispose();
        activationEvent = null;

        if (singleInstanceMutex is not null)
        {
            if (ownsSingleInstanceMutex)
            {
                try
                {
                    singleInstanceMutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // The mutex may already have been released during abnormal shutdown.
                }
            }

            singleInstanceMutex.Dispose();
            singleInstanceMutex = null;
            ownsSingleInstanceMutex = false;
        }

        UnregisterExceptionLogging();
        base.OnExit(e);
    }

    private static bool SignalRunningInstance()
    {
        try
        {
            // Creating the event when the first process has not reached its listener yet
            // is intentional: the signalled state is retained until that listener opens it.
            using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivationEventName);
            return signal.Set();
        }
        catch
        {
            return false;
        }
    }

    private void StartActivationListener()
    {
        try
        {
            activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivationEventName);
            activationWait = ThreadPool.RegisterWaitForSingleObject(
                activationEvent,
                (_, timedOut) =>
                {
                    if (timedOut || Dispatcher.HasShutdownStarted)
                    {
                        return;
                    }

                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!TryActivateMainWindow())
                        {
                            activationRequested = true;
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                if (TryActivateMainWindow())
                                {
                                    activationRequested = false;
                                }
                            }, DispatcherPriority.ApplicationIdle);
                        }
                    }, DispatcherPriority.Send);
                },
                null,
                Timeout.InfiniteTimeSpan,
                executeOnlyOnce: false);
        }
        catch (Exception ex)
        {
            CrashLogService.Write(ex, "single-instance activation listener");
            activationWait?.Unregister(null);
            activationWait = null;
            activationEvent?.Dispose();
            activationEvent = null;
        }
    }

    private bool TryActivateMainWindow()
    {
        var window = MainWindow ?? Windows.OfType<Window>().FirstOrDefault();
        if (window is null)
        {
            return false;
        }

        if (!window.IsVisible)
        {
            window.Show();
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();
        return true;
    }

    private void RegisterExceptionLogging()
    {
        if (exceptionLoggingRegistered)
        {
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        exceptionLoggingRegistered = true;
    }

    private void UnregisterExceptionLogging()
    {
        if (!exceptionLoggingRegistered)
        {
            return;
        }

        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        exceptionLoggingRegistered = false;
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        CrashLogService.Write(e.Exception, "WPF dispatcher");
        // Do not continue after an unknown UI failure. Session manifests make the
        // interrupted recording recoverable on the next clean start.
    }

    private static void OnDomainUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            CrashLogService.Write(exception, "application domain");
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        CrashLogService.Write(e.Exception, "unobserved task");
        e.SetObserved();
    }

    private sealed class PreloadedAppSettingsStore(
        IAppSettingsStore durableStore,
        AppSettings preloadedSettings) : IAppSettingsStore
    {
        private AppSettings? pendingSettings = preloadedSettings;

        public AppSettings Load()
        {
            return Interlocked.Exchange(ref pendingSettings, null) ?? durableStore.Load();
        }

        public void Save(AppSettings settings)
        {
            durableStore.Save(settings);
        }
    }
}
