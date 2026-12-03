using System.Threading;
using System.Windows;

namespace NRemote.App;

public partial class App : Application
{
    private Mutex? _instance;
    private EventWaitHandle? _activate;
    private RegisteredWaitHandle? _activationWait;
    private bool _ownsInstance;
    protected override void OnStartup(StartupEventArgs e)
    {
        // Both objects are local to the interactive Windows session.
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\NRemote.Activate");
        _instance = new Mutex(true, @"Local\NRemote.Application", out _ownsInstance);
        if (!_ownsInstance)
        {
            _activate.Set();
            Shutdown();
            return;
        }
        _activationWait = ThreadPool.RegisterWaitForSingleObject(_activate, (_, _) =>
        {
            if (!Dispatcher.HasShutdownStarted)
                _ = Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.Reveal());
        }, null, Timeout.Infinite, false);
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activationWait?.Unregister(null);
        _activate?.Dispose();
        if (_ownsInstance) _instance?.ReleaseMutex();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
