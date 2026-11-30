using System.Windows;
using ItTalksTTS.App.Services;
using ItTalksTTS.Core.Services;

namespace ItTalksTTS.App;

public partial class App : Application
{
    public static AppServices Services { get; } = new();

    public App()
    {
        InitializeComponent();
        SessionEnding += OnSessionEnding;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => string.Equals(a, "/installCursorHooks", StringComparison.OrdinalIgnoreCase)))
        {
            Services.Initialize();
            var (ok, msg) = CursorHookInstaller.Install();
            Services.Log.Append(msg);
            Shutdown(ok ? 0 : 1);
            return;
        }

        Services.Initialize();
        try
        {
            await Services.StartApiAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Services.Log.Append("API start failed: " + ex.Message);
        }

        var w = new MainWindow();
        MainWindow = w;
        w.Show();
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e) =>
        ShutdownForExit();

    protected override void OnExit(ExitEventArgs e)
    {
        ShutdownForExit();
        base.OnExit(e);
    }

    /// <summary>
    /// Runs cleanup off the UI thread. Speech callbacks used to call Dispatcher.Invoke
    /// while this thread was blocked in shutdown, so the window disappeared and the
    /// voice (and worker processes) kept going. If cleanup stalls, force the process
    /// down — child processes are in a kill-on-close job, so they die with it.
    /// </summary>
    private static void ShutdownForExit()
    {
        try
        {
            Services.RequestShutdown();
            var shutdown = Task.Run(() => Services.ShutdownAsync());
            if (shutdown.Wait(TimeSpan.FromSeconds(4)))
                return;
        }
        catch
        {
            /* fall through to a hard exit */
        }

        try { Services.ForceStopChildren(); } catch { /* ignore */ }
        Environment.Exit(0);
    }
}
