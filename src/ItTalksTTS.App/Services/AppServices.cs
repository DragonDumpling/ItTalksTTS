using System.IO;
using System.Threading;
using System.Windows;
using ItTalksTTS.Api;
using ItTalksTTS.Core;
using ItTalksTTS.Core.Models;
using ItTalksTTS.Core.Services;
using ItTalksTTS.Tts;
using ItTalksTTS.Tts.Preprocess;

namespace ItTalksTTS.App.Services;

public sealed class AppServices
{
    private int _shutdownGate;
    private readonly SemaphoreSlim _preprocessStartGate = new(1, 1);
    private readonly TaskCompletionSource _shutdownCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _shuttingDown;

    public bool IsShuttingDown => _shuttingDown;

    public SettingsStore SettingsStore { get; } = new();

    public AppSettingsModel Settings { get; private set; } = null!;

    public QueueManager Queue { get; } = new();

    public ServiceLogBuffer Log { get; } = new();

    public FileLogSink LogFile { get; } = new(AppPaths.LogFilePath);

    public WorkerSupervisor Worker { get; }

    public KokoroSetupService Setup { get; }

    /// <summary>Optional local-LLM speech-friendly text preprocessor (independent of TTS engine).</summary>
    public PreprocessSetupService PreprocessSetup { get; }

    public PreprocessSupervisor Preprocess { get; }

    public PlaybackService Playback { get; }

    public LocalApiServer Api { get; }

    public AppServices()
    {
        // Mirror every in-memory log line to disk so logs survive after the app closes.
        Log.OnAppend = LogFile.Append;
        void LogLine(string s) => Log.Append(s);
        Worker = new WorkerSupervisor(LogLine, () => EngineRegistry.FromKey(Settings?.SelectedModel));
        Setup = new KokoroSetupService(LogLine);
        PreprocessSetup = new PreprocessSetupService(LogLine);
        Preprocess = new PreprocessSupervisor(
            LogLine,
            () => Settings is null ? null : PreprocessModelRegistry.FromId(Settings.PreprocessModelId),
            () => PreprocessSetup.ResolvePythonExe(),
            () => PreprocessSetupService.ResolveWorkerScript());
        Playback = new PlaybackService(this, LogLine);
        Api = new LocalApiServer(Queue, () => Settings, SettingsStore, OnItemEnqueuedViaApi);
    }

    private void OnItemEnqueuedViaApi(Guid id)
    {
        if (_shuttingDown)
            return;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
            return;
        _ = dispatcher.InvokeAsync(async () =>
        {
            if (_shuttingDown || !Settings.Autoplay || Playback.IsPlaying)
                return;
            await Playback.TryAutoplayChainAsync().ConfigureAwait(true);
        });
    }

    public void Initialize()
    {
        AppPaths.EnsureRoot();
        Log.Append($"Logs: {LogFile.Path}");
        Settings = SettingsStore.Load();
        Queue.LoadFromDisk();
        // Keep the deployed worker script in sync with this build (e.g. after an update).
        Setup.TryRefreshDeployedWorkerScripts();
        // If preprocessing was on last session and the model is still installed, warm it up.
        _ = StartPreprocessIfEnabledAsync();
    }

    /// <summary>Starts the preprocessing worker when enabled + installed; no-op otherwise.</summary>
    public async Task StartPreprocessIfEnabledAsync(CancellationToken cancellationToken = default)
    {
        // Initialize and the Voice-tab checkbox both call this at launch. Without
        // the gate both observe Stopped and start a worker; the second assignment
        // orphans the first process.
        await _preprocessStartGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_shuttingDown || !Settings.PreprocessEnabled)
                return;
            if (Preprocess.State == PreprocessState.Running || Preprocess.State == PreprocessState.Starting)
                return;
            var model = PreprocessModelRegistry.FromId(Settings.PreprocessModelId);
            if (!PreprocessSetup.IsInstalled(model))
            {
                Log.Append("Preprocess: enabled but not installed — use Install on the Voice tab.");
                return;
            }
            await Preprocess.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _preprocessStartGate.Release();
        }
    }

    public void PersistSettings() => SettingsStore.Save(Settings);

    public async Task StartApiAsync(CancellationToken ct = default)
    {
        await Api.StartAsync(ct).ConfigureAwait(false);
        Log.Append($"API listening on http://127.0.0.1:{Api.Port}/ (see runtime.json for token).");
    }

    /// <summary>
    /// Stops speech immediately and refuses new playback. Safe to call from the
    /// window Closing handler; <see cref="ShutdownAsync"/> finishes the rest.
    /// </summary>
    public void RequestShutdown()
    {
        _shuttingDown = true;
        try
        {
            Playback.SilenceOutput();
        }
        catch
        {
            /* ignore */
        }

        try
        {
            Queue.ResetPlayingToPending();
        }
        catch
        {
            /* ignore */
        }
    }

    /// <summary>Kills worker processes without waiting. Used when shutdown itself is stuck.</summary>
    public void ForceStopChildren()
    {
        RequestShutdown();
        try { Worker.KillNow(); } catch { /* ignore */ }
        try { Preprocess.KillNow(); } catch { /* ignore */ }
    }

    /// <summary>Idempotent: safe to call from both SessionEnding and OnExit. Later callers wait for the first.</summary>
    public async Task ShutdownAsync()
    {
        if (Interlocked.Exchange(ref _shutdownGate, 1) != 0)
        {
            await _shutdownCompleted.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            RequestShutdown();
            try { Log.Append("Shutting down."); } catch { /* ignore */ }

            // Kill engines before waiting on playback. A stuck speak session must
            // not keep Python workers, or the preprocessor, alive after the window is gone.
            try { Worker.KillNow(); } catch { /* ignore */ }
            try { Preprocess.KillNow(); } catch { /* ignore */ }

            await TryStep("playback", Playback.StopAsync(TimeSpan.FromSeconds(2)), TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await TryStep("worker", Worker.StopAsync(TimeSpan.FromSeconds(2)), TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await TryStep("preprocess", Preprocess.StopAsync(TimeSpan.FromSeconds(2)), TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await TryStep("API", Api.DisposeAsync().AsTask(), TimeSpan.FromSeconds(2)).ConfigureAwait(false);

            try
            {
                if (File.Exists(AppPaths.RuntimePath))
                    File.Delete(AppPaths.RuntimePath);
            }
            catch
            {
                /* ignore */
            }
        }
        finally
        {
            _shutdownCompleted.TrySetResult();
        }
    }

    private async Task TryStep(string name, Task work, TimeSpan budget)
    {
        try
        {
            var finished = await Task.WhenAny(work, Task.Delay(budget)).ConfigureAwait(false);
            if (finished != work)
            {
                try { Log.Append($"Shutdown: {name} timed out."); } catch { /* ignore */ }
                return;
            }

            await work.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { Log.Append($"Shutdown: {name} failed: " + ex.Message); } catch { /* ignore */ }
        }
    }
}
