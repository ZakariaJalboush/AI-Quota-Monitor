using System.Security.Principal;
using AiQuotaMonitor.Services;
using System.Windows;

namespace AiQuotaMonitor;

public partial class App : Application
{
    internal static LocalDiagnostics Log { get; } = new();
    private Mutex? _instance;
    private bool _ownsInstance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User?.Value ?? throw new InvalidOperationException("Missing user identity.");
            _instance = new Mutex(false, @"Global\AiQuotaMonitor.Instance." + sid);
            try { _ownsInstance = _instance.WaitOne(0); }
            catch (AbandonedMutexException) { _ownsInstance = true; }
            if (!_ownsInstance)
            {
                bool restored;
                try { restored = await SingleInstanceActivation.RequestAsync(sid, TimeSpan.FromSeconds(5)); }
                catch (Exception error)
                {
                    Log.Record(Operation.Activation, error);
                    restored = false;
                }
                if (!restored)
                    MessageBox.Show("The existing window could not be restored. Check the taskbar or another session, or retry after shutdown.\nتعذّرت استعادة النافذة. افحص شريط المهام أو الجلسة الأخرى أو أعد المحاولة بعد الإغلاق.", "AI QUOTA MONITOR");
                Shutdown(restored ? 0 : 1);
                return;
            }
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
            window.StartActivation(sid);
        }
        catch (Exception error)
        {
            Log.Record(Operation.Startup, error);
            MessageBox.Show("Could not start AI QUOTA MONITOR.", "AI QUOTA MONITOR", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsInstance) _instance?.ReleaseMutex();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
