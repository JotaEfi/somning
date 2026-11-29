using System.Diagnostics;
using System.Threading.Channels;
using Serilog;
using Somning.App.Dictation;
using Somning.App.Engine;
using Somning.App.Recovery;
using Somning.Core.Cloud;
using Somning.Core.Dictation;
using Somning.Core.Engine;
using Somning.Core.Model;
using Somning.Core.Output;
using Somning.App.Update;
using Somning.Core.Overlay;
using Somning.Core.Paths;
using Somning.Core.Ports;
using Somning.Core.Settings;
using Somning.Core.Trigger;
using Somning.Platform.Windows.Audio;
using Somning.Platform.Windows.Autostart;
using Somning.Platform.Windows.Clipboard;
using Somning.Platform.Windows.Hook;
using Somning.Platform.Windows.Overlay;
using Somning.Platform.Windows.Paste;
using Somning.Platform.Windows.Power;
using Somning.Platform.Windows.Recording;
using Somning.Platform.Windows.Settings;
using Somning.Platform.Windows.Tray;
#if SOMNING_TEST_HARNESS
using Somning.App.TestHarness;
#endif

namespace Somning.App.Composition;

/// <summary>
/// Wires the running app: engine supervisor, clipboard/paste, target probe, keyboard hook, audio source factory,
/// sidecar store, the single-writer DictationHost and its EffectRunner. Startup ORDER is owned by Program (H9).
/// </summary>
public sealed class AppComposition : IAsyncDisposable
{
    private readonly Channel<KeyEvent> keys = Channel.CreateUnbounded<KeyEvent>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ClipboardWriter clipboard;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TargetPaster paster;
    private readonly ForegroundProbe probe;
    private Task engineStart = Task.CompletedTask;
    private Task recovery = Task.CompletedTask;
    private Action? shutdownCallback;
    private static readonly TimeSpan DefaultHookWatchdogInterval = TimeSpan.FromSeconds(30);
    private readonly HookLivenessWatchdog hookWatchdog;
    private CancellationTokenSource? watchdogCts;
    private Task watchdogTask = Task.CompletedTask;
    private readonly object modelSwitchLock = new();
    private CancellationTokenSource? modelSwitchCts;
    private CancellationTokenSource? startupDownloadCts;
    private Task modelSwitch = Task.CompletedTask;
    private volatile LocalEngineSelection? activeSelection;
    private bool engineStartRequested;

    private sealed record LocalEngineSelection(string Backend, LocalModelSpec Spec);

    /// <summary>Reports inline: Progress&lt;T&gt; posts to the pool, so a late percentage could overwrite the final status.</summary>
    private sealed class InlineProgress(Action<ModelDownloadProgress> report) : IProgress<ModelDownloadProgress>
    {
        public void Report(ModelDownloadProgress value) => report(value);
    }

    public AppComposition(Func<IAudioSource> audioSourceFactory, ISettingsStore? settingsStore = null, DynamicAudioSourceFactory? dynamicAudio = null, IAutostartManager? autostartManager = null, PowerSessionListener? powerListener = null)
    {
        ArgumentNullException.ThrowIfNull(audioSourceFactory);
        Directory.CreateDirectory(SomningPaths.RecordingsDir);
        Directory.CreateDirectory(SomningPaths.LogsDir);
        DynamicAudioFactory = dynamicAudio;
        AutostartManager = autostartManager ?? new RegistryAutostartManager();
        PowerListener = powerListener ?? TryCreatePowerListener();
        SettingsStore = settingsStore ?? new JsonSettingsStore();
        Settings = SettingsStore.LoadAsync().GetAwaiter().GetResult();
        if (!HotkeyBindings.TryValidate(Settings, out var hotkeyError))
        {
            Log.Warning("Invalid saved shortcuts; restored shortcut defaults: {Reason}", hotkeyError);
            var defaults = new UserSettings();
            Settings = Settings with { Hotkey = defaults.Hotkey, CancelHotkey = defaults.CancelHotkey, ConfirmHotkey = defaults.ConfirmHotkey };
        }
        AutoPasteEnabled = Settings.AutoPaste;
        SoundPlayer.Enabled = Settings.PlaySoundCues;
        SoundPlayer.Theme = Settings.SoundTheme;
        if (DynamicAudioFactory is not null && !string.IsNullOrEmpty(Settings.MicrophoneDeviceId))
        {
            DynamicAudioFactory.CurrentDeviceId = Settings.MicrophoneDeviceId;
        }

        Engine = new EngineSupervisor(options: SupervisorOptionsForHost());
        CloudClient = new CloudTranscriptionClient();
        Transcriber = new RouterTranscriber(Engine, CloudClient, () => Settings, new DpapiSettingsProtector());
        clipboard = new ClipboardWriter();
        var integrity = new IntegrityReader();
        probe = new ForegroundProbe(integrity);
        paster = new TargetPaster(clipboard, probe, integrity, new ModifierWaiter(), new PasteInjector());
        Sidecars = new SidecarStore(SomningPaths.RecordingsDir);
        Hook = new KeyboardHook(keys.Writer);
        Hook.ConfigureHotkeys(Settings);
        Hook.PreserveInputLanguage = Settings.PreserveInputLanguage;
        // Only the shortcut recorder needs the keyboard to itself; dictation stays usable with Settings open.
        Hook.ShouldIgnoreHotkeys = () => SettingsWindow?.IsCapturingHotkey == true;
        // Pre-hook snapshot (H9): paths/IDs only; repair, model wait and inference all happen later in RecoveryService.
        Snapshot = RecoverySnapshot.Take(SomningPaths.RecordingsDir);
        // Live captures run normally while admission is pending; only transcription/copy dispatch waits (D-05, D-11).
        Host = new DictationHost(Hook.AreActivationModifiersDown, idTaken: IdTaken,
            initialState: DictationState.Initial with { RecoveryAdmissionPending = true });
        Hook.IsRecordingActive = () => Host.State.Capture is not null;
        hookWatchdog = new HookLivenessWatchdog(new HookLivenessProbe(Hook), new HookLivenessPolicy(),
            () => ReinstallHookAfterWake("Watchdog: hook probe missed"), () => Host.State.Capture is not null,
            LogWatchdog, interval: ResolveWatchdogInterval());
        Runner = new EffectRunner(e => Host.Post(e), Sidecars, SomningPaths.RecordingsDir, audioSourceFactory, probe, Transcriber, paster, History, () => Overlay, AudioLevelTracker, () => AutoPasteEnabled, SoundPlayer);
        Engine.RequestWritten += Runner.OnRequestWritten;
        Engine.StatusChanged += status => Host.Post(new EngineStatusChanged(status));
        Host.Notified += OnNotified;

        // DIST-03: a sleep/resume or lock/unlock cycle can silently drop the low-level hook.
        if (PowerListener is not null)
        {
            PowerListener.Suspended += OnSystemSuspended;
            PowerListener.Resumed += OnSystemResumed;
            PowerListener.SessionLocked += OnSessionLocked;
            PowerListener.SessionUnlocked += OnSessionUnlocked;
            PowerListener.SessionEnding += OnSessionEnding;
        }
    }

    public EngineSupervisor Engine { get; }
    public HookLivenessWatchdog HookWatchdog => hookWatchdog;
    public CloudTranscriptionClient CloudClient { get; }
    public RouterTranscriber Transcriber { get; }
    public KeyboardHook Hook { get; }
    public DictationHost Host { get; }
    public EffectRunner Runner { get; }
    public SidecarStore Sidecars { get; }
    public RecoverySnapshot Snapshot { get; }
    public ITranscriptHistory History { get; } = new TranscriptHistory();
    public AudioLevelTracker AudioLevelTracker { get; } = new();
    public SoundCuePlayer SoundPlayer { get; } = new();
    public bool AutoPasteEnabled { get; set; } = true;
    public ISettingsStore SettingsStore { get; }
    public IAutostartManager AutostartManager { get; }
    public PowerSessionListener? PowerListener { get; }
    public UserSettings Settings { get; private set; }
    public DynamicAudioSourceFactory? DynamicAudioFactory { get; }
    public IOverlayView? Overlay { get; private set; }
    private UpdateService? updateService;
    public ISettingsWindow? SettingsWindow { get; private set; }
    public TrayIconManager? Tray { get; private set; }

    public void EnableOverlay(IOverlayView? customOverlay = null)
    {
        Overlay = customOverlay ?? new OverlayWindowManager();
        Overlay.SetDropStyle(Settings.DropStyle);
    }

    public void EnableSettings(ISettingsWindow? customWindow = null)
    {
        SettingsWindow = customWindow ?? new SettingsWindowManager();
    }

    public void OpenSettings()
    {
        if (SettingsWindow is null) EnableSettings();
        SettingsWindow?.Show(Settings, OnSettingsSaved);
    }

    public void OnSettingsSaved(UserSettings updated) => ApplySettings(updated);

    /// <summary>
    /// Persists the settings and applies them to the live components. The autostart registry entry is only
    /// rewritten when its state diverges from the saved setting (no needless HKCU writes on every save).
    /// </summary>
    public void ApplySettings(UserSettings updated)
    {
        Hook.ConfigureHotkeys(updated);
        Hook.PreserveInputLanguage = updated.PreserveInputLanguage;
        var previousSelection = SelectLocalEngine(Settings);
        var updatedSelection = SelectLocalEngine(updated);
        bool isLeavingCloud = UsesCloud(Settings) && !UsesCloud(updated);
        Settings = updated;
        _ = SettingsStore.SaveAsync(updated);
        AutoPasteEnabled = updated.AutoPaste;
        SoundPlayer.Enabled = updated.PlaySoundCues;
        SoundPlayer.Theme = updated.SoundTheme;
        Overlay?.SetDropStyle(updated.DropStyle);
        if (DynamicAudioFactory is not null)
        {
            DynamicAudioFactory.CurrentDeviceId = updated.MicrophoneDeviceId;
        }
        // DIST-02: keep HKCU\...\Run in sync with the "Iniciar com o Windows" toggle.
        if (AutostartManager.IsEnabled() != updated.StartWithWindows)
        {
            AutostartManager.SetEnabled(updated.StartWithWindows);
        }
        Log.Information("Settings updated. Mic={Mic} AutoPaste={AutoPaste} SoundCues={SoundCues} StartWithWindows={StartWithWindows} Provider={Provider}",
            updated.MicrophoneDeviceId, updated.AutoPaste, updated.PlaySoundCues, updated.StartWithWindows, updated.CloudProvider);
        // Startup skips the download for cloud users, so going local fetches it now (no-op when the engine is ready).
        if (updatedSelection != previousSelection || isLeavingCloud) BeginLocalModelSwitch(updatedSelection);
    }

    private static LocalEngineSelection SelectLocalEngine(UserSettings settings)
    {
        var profile = LocalModelCatalog.EffectiveProfile(settings.LightweightMode, settings.LocalModelProfile);
        var backend = LocalModelCatalog.ResolveBackend(settings.LightweightMode, StartupBackend());
        return new LocalEngineSelection(backend, LocalModelCatalog.Resolve(profile, backend));
    }

    /// <summary>Supersedes any pending switch. Switches run one after the other, so two never share a partial download.</summary>
    private void BeginLocalModelSwitch(LocalEngineSelection target)
    {
        lock (modelSwitchLock)
        {
            // Before StartEngineInBackground there is nothing to reload: startup reads the saved settings.
            if (!engineStartRequested || lifetime.IsCancellationRequested) return;
            modelSwitchCts?.Cancel();
            startupDownloadCts?.Cancel(); // Startup re-reads Settings and downloads the newly selected model instead.
            var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var previous = modelSwitch;
            modelSwitchCts = cts;
            modelSwitch = Task.Run(() => SwitchLocalModelAsync(target, previous, cts), CancellationToken.None);
        }
    }

    private async Task SwitchLocalModelAsync(LocalEngineSelection target, Task previous, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            await previous.ConfigureAwait(false); // Never faults: this method handles every exception.
            await engineStart.WaitAsync(ct).ConfigureAwait(false);
            if (target == activeSelection && Engine.Status == EngineStatus.Ready)
            {
                ReportModelStatus(null, ct);
                return;
            }
            await EnsureModelSpecAvailableAsync(target.Spec, ct).ConfigureAwait(false);
            ReportModelStatus("Carregando modelo...", ct);
            await Engine.ReloadAsync(target.Backend, target.Spec.FileName, ct).ConfigureAwait(false);
            activeSelection = target;
            Log.Information("Local model switched backend={Backend} model={Model}", target.Backend, target.Spec.FileName);
            ReportModelStatus(null, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Log.Debug("Local model switch to {Model} was superseded", target.Spec.FileName);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Local model switch failed backend={Backend} model={Model}", target.Backend, target.Spec.FileName);
            ReportModelStatus(DescribeModelFailure(ex), ct);
        }
        finally
        {
            lock (modelSwitchLock)
            {
                if (ReferenceEquals(modelSwitchCts, cts)) modelSwitchCts = null;
            }
            cts.Dispose();
        }
    }

    private static string DescribeModelFailure(Exception failure) => failure switch
    {
        ModelChecksumMismatchException => "O modelo baixado está corrompido. Tente novamente.",
        ModelDownloadFailedException => "Não foi possível baixar o modelo. Verifique sua conexão e tente novamente.",
        _ => "Não foi possível carregar o modelo selecionado."
    };

    /// <summary>A superseded operation stays silent so it cannot overwrite the status of the one that replaced it.</summary>
    private void ReportModelStatus(string? message, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        try { SettingsWindow?.SetModelStatus(message); }
        catch (Exception ex) { Log.Debug(ex, "Model status could not be shown"); }
    }

    /// <summary>
    /// DIST-02: on a normal start, re-creates the HKCU\...\Run entry when "Iniciar com o Windows" is on, pointing at
    /// the running executable. Settings are only written to the registry when changed, so an entry removed by anything
    /// else (an uninstall of an older copy, a cleanup tool) stayed missing while the toggle still showed on. It never
    /// deletes the entry and never touches StartupApproved, so disabling Somning in Task Manager stays respected.
    /// </summary>
    public void EnsureAutostartMatchesSettings()
    {
        if (!Settings.StartWithWindows) return;
        try
        {
            AutostartManager.SetEnabled(true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException or ArgumentException)
        {
            Log.Warning(ex, "Could not restore the start-with-Windows entry");
        }
    }

    public void EnableTray(Action requestShutdown)
    {
        shutdownCallback = requestShutdown;
        Tray = new TrayIconManager();
        Tray.CanRepaste = () => History.HasTranscript;
        Tray.OpenSettingsRequested += () => OpenSettings();
        Tray.RepasteLastRequested += () => _ = RepasteLastAsync();
        Tray.OpenLogsRequested += () => OpenLogsDirectory();
        updateService = new UpdateService(() => Settings.CheckForUpdates, () => Host.State.Capture is not null, requestShutdown);
        Tray.CheckForUpdatesRequested += () => _ = updateService.CheckNowAsync();
        updateService.StartBackground();
        Tray.ExitRequested += () => shutdownCallback?.Invoke();
    }

    public async Task<bool> RepasteLastAsync()
    {
        if (!History.HasTranscript || string.IsNullOrEmpty(History.LastTranscript))
            return false;

        var text = History.LastTranscript;
        var target = probe.Capture();
        var result = await paster.DeliverAsync(text, target, CancellationToken.None).ConfigureAwait(false);
        Log.Information("Repasted last transcript outcome={Outcome}", result.Outcome);
        return result.Outcome is "pasted" or "copied" or "paste_deferred";
    }

    public static void OpenLogsDirectory()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = SomningPaths.LogsDir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to open logs directory");
        }
    }

#if SOMNING_TEST_HARNESS
    public HarnessJournal? Journal { get; private set; }
    public HarnessPipeServer? Pipe { get; private set; }

    /// <summary>Gate that delays startup recovery processing (armed only when a test asks for it).</summary>
    public HarnessGate RecoveryGate { get; } = new();

    /// <summary>
    /// Debug-only (D-20): the journal subscribes to Host.Notified BEFORE the loop starts so no milestone is missed,
    /// the delivery barrier is wired into the EffectRunner, and the pipe server starts listening. Call before StartLoop.
    /// </summary>
    public void EnableHarness(HarnessFixture fixture, Action requestShutdown, bool holdRecovery)
    {
        if (Journal is not null) throw new InvalidOperationException("Harness already enabled.");
        Journal = new HarnessJournal();
        Journal.Attach(Host);
        var deliveryBarrier = new HarnessGate();
        Runner.BeforeDeliver = deliveryBarrier.WaitIfArmedAsync;
        if (holdRecovery) RecoveryGate.Arm();
        var status = new HarnessStatusSource(() => Engine.Status.ToString(), () => Host.State,
            () => Hook.InstallCount, () => Hook.ProbeSeenCount, () => Hook.ReinstallCompletedCount,
            () => hookWatchdog.ReinstallRequests);
        var controls = new HarnessControls(InjectTapAsync, enabled => AutoPasteEnabled = enabled);
        Pipe = new HarnessPipeServer(Journal, status, fixture, deliveryBarrier, RecoveryGate, requestShutdown, controls);
        Pipe.Start();
    }
#endif

    /// <summary>DIST-03: starts the periodic hook liveness probe. Call right after Hook.Start().</summary>
    public void StartHookWatchdog()
    {
        if (watchdogCts is not null) return;
        watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = watchdogCts.Token;
        watchdogTask = Task.Run(() => hookWatchdog.RunAsync(token), CancellationToken.None);
    }

    private static void LogWatchdog(string message)
    {
        if (message.Contains("limit reached", StringComparison.Ordinal)) Log.Error("{Message}", message);
        else Log.Warning("{Message}", message);
    }

    private static TimeSpan ResolveWatchdogInterval()
    {
#if SOMNING_TEST_HARNESS
        // Override exists only in harness-enabled builds (the symbol is compiled out of the default Release package).
        var raw = Environment.GetEnvironmentVariable("SOMNING_HOOK_WATCHDOG_MS");
        if (int.TryParse(raw, out var ms) && ms >= 50) return TimeSpan.FromMilliseconds(ms);
#endif
        return DefaultHookWatchdogInterval;
    }

#if SOMNING_TEST_HARNESS
    /// <summary>
    /// Headless tap: emits the same TriggerDown/TriggerUp pair the hook produces for a quick tap straight into the
    /// key channel, so the single-writer loop sees a normal toggle without any OS input.
    /// </summary>
    public async Task InjectTapAsync()
    {
        keys.Writer.TryWrite(new KeyEvent(KeyEventKind.TriggerDown, Environment.TickCount64, true));
        await Task.Delay(40).ConfigureAwait(false);
        keys.Writer.TryWrite(new KeyEvent(KeyEventKind.TriggerUp, Environment.TickCount64, true));
    }
#endif

    /// <summary>Starts the single-writer loop, its 50 ms tick and the hook pump (the hook itself is started by Program).</summary>
    public void StartLoop() => Host.Start(Runner.Run, keys.Reader);

    /// <summary>
    /// Starts the engine in the background and returns immediately: nothing on the startup path awaits readiness,
    /// so the hook and loop work during model load; dictations captured meanwhile wait in the reducer FIFO (D-05).
    /// </summary>
    public Task StartEngineInBackground()
    {
        lock (modelSwitchLock)
        {
            engineStartRequested = true;
            engineStart = Task.Run(RunEngineStartAsync);
            return engineStart;
        }
    }

    /// <summary>
    /// Starts startup recovery in the background right after the hook is installed; it does not await engine readiness
    /// and always completes recovery admission (RecoveryAdmissionCompleted), even on failure.
    /// </summary>
    public Task StartRecoveryInBackground()
    {
        Func<CancellationToken, Task>? beforeProcessing = null;
#if SOMNING_TEST_HARNESS
        beforeProcessing = RecoveryGate.WaitIfArmedAsync;
#endif
        var service = new RecoveryService(Snapshot, Sidecars, SomningPaths.RecordingsDir, Host, beforeProcessing);
        recovery = Task.Run(() => service.RunAsync(lifetime.Token));
        return recovery;
    }

    public ModelDownloadManager ModelDownloader { get; } = new();

    /// <summary>Downloads the model when it is missing, reporting whole percentages. Download failures are thrown.</summary>
    public async Task EnsureModelSpecAvailableAsync(LocalModelSpec spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var modelPath = Path.Combine(SomningPaths.ModelsDir, spec.FileName);
        if (File.Exists(modelPath)) return;

        var (downloadUri, sha256) = DownloadOverride(spec) ?? (spec.DownloadUri, spec.Sha256);
        int lastPercent = -1;
        var progress = new InlineProgress(p =>
        {
            int percent = (int)p.Percent;
            if (percent == lastPercent) return;
            lastPercent = percent;
            Log.Debug("Model download progress: {Percent}%", percent);
            ReportModelStatus($"Baixando modelo... {percent}%", cancellationToken);
        });
        await ModelDownloader.DownloadAsync(downloadUri, modelPath, sha256, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>SOMNING_MODEL_DOWNLOAD_URL/SHA256 keep overriding where the default model comes from.</summary>
    private static (Uri DownloadUri, string Sha256)? DownloadOverride(LocalModelSpec spec)
    {
        var downloadUrl = Environment.GetEnvironmentVariable("SOMNING_MODEL_DOWNLOAD_URL");
        var sha256 = Environment.GetEnvironmentVariable("SOMNING_MODEL_SHA256");
        if (spec.FileName != EngineDefaults.ModelFile || string.IsNullOrEmpty(sha256)) return null;
        return Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri) ? (uri, sha256) : null;
    }

    private static bool UsesCloud(UserSettings settings) => CloudProvider.IsCloud(CloudProvider.Normalize(settings.CloudProvider));

    /// <summary>Cloud users never pay for an unrequested local download; harness builds never reach the real model host.</summary>
    private bool MayDownloadAtStartup(LocalModelSpec spec)
    {
        if (UsesCloud(Settings)) return false;
#if SOMNING_TEST_HARNESS
        return DownloadOverride(spec) is not null;
#else
        _ = spec;
        return true;
#endif
    }

    /// <summary>The overlay is shared with the dictation droplet, which always wins over model notices.</summary>
    private void UpdateModelNotice(bool show)
    {
        if (Host.State.Capture is not null) return;
        if (show) Overlay?.ShowNotice(OverlayNoticeKind.ModelMissing);
        else Overlay?.Hide();
    }

    /// <summary>
    /// Makes the selected model available before the first worker starts. A settings change during the download
    /// cancels it and the new selection is prepared instead; a failed download still lets the engine report its state.
    /// FailureStatus is what the settings window shows if the engine then fails to start.
    /// </summary>
    private async Task<(LocalEngineSelection Selection, string? FailureStatus)> PrepareStartupModelAsync()
    {
        const string LoadFailure = "Não foi possível carregar o modelo selecionado.";
        while (true)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            LocalEngineSelection selection;
            lock (modelSwitchLock)
            {
                selection = SelectLocalEngine(Settings);
                startupDownloadCts = cts;
            }
            try
            {
                if (File.Exists(Path.Combine(SomningPaths.ModelsDir, selection.Spec.FileName))) return (selection, LoadFailure);
                if (!MayDownloadAtStartup(selection.Spec))
                {
                    Log.Information("Local model {Model} is missing; startup download skipped", selection.Spec.FileName);
                    return (selection, UsesCloud(Settings) ? null : LoadFailure);
                }
                UpdateModelNotice(show: true);
                await EnsureModelSpecAvailableAsync(selection.Spec, cts.Token).ConfigureAwait(false);
                UpdateModelNotice(show: false);
                ReportModelStatus("Carregando modelo...", cts.Token);
                return (selection, LoadFailure);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested && !lifetime.IsCancellationRequested)
            {
                Log.Information("Startup model download superseded by a settings change");
                UpdateModelNotice(show: false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning(ex, "Automatic model download failed");
                var failure = DescribeModelFailure(ex);
                ReportModelStatus(failure, cts.Token);
                return (selection, failure);
            }
            finally
            {
                lock (modelSwitchLock) startupDownloadCts = null;
            }
        }
    }

    /// <summary>
    /// The backend the engine starts with. Test builds accept SOMNING_ENGINE_BACKEND=cpu|vulkan: CI machines have no
    /// GPU but expose a software Vulkan device that the engine would pick, which is far slower than the real CPU path.
    /// </summary>
    private static string StartupBackend()
    {
#if SOMNING_TEST_HARNESS
        var forced = Environment.GetEnvironmentVariable("SOMNING_ENGINE_BACKEND");
        if (forced is "cpu" or "vulkan") return forced;
#endif
        return EngineDefaults.Backend;
    }

    private async Task RunEngineStartAsync()
    {
        string? failureStatus = null;
        try
        {
            (var selection, failureStatus) = await PrepareStartupModelAsync().ConfigureAwait(false);
            await Engine.StartAsync(selection.Backend, lifetime.Token, selection.Spec.FileName).ConfigureAwait(false);
            if (Engine.Status == EngineStatus.Ready && Engine.Session is { } session)
            {
                activeSelection = selection;
                ReportModelStatus(null, lifetime.Token);
                Log.Information("engine ready backend={Backend} load_ms={LoadMs} warm_ms={WarmMs}",
                    session.Backend, session.LoadMs, session.WarmMs);
                Host.Notify("engine_ready");
            }
            else
            {
                Log.Error("engine failed to start status={Status}", Engine.Status);
                ReportModelStatus(failureStatus, lifetime.Token); // Never leaves "Carregando modelo..." on screen.
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Error(ex, "engine failed to start");
            ReportModelStatus(failureStatus, lifetime.Token);
        }
    }

    /// <summary>
    /// The supervisor strips fault-injection variables from the inherited environment, so a harness run forwards
    /// SOMNING_ENGINE_READY_DELAY_MS / SOMNING_ENGINE_FAULT explicitly to the first worker (Debug only; Release workers never see it).
    /// </summary>
    private static SupervisorOptions SupervisorOptionsForHost()
    {
#if SOMNING_TEST_HARNESS
        var firstWorkerEnvironment = new Dictionary<string, string>();
        var delay = Environment.GetEnvironmentVariable("SOMNING_ENGINE_READY_DELAY_MS");
        var fault = Environment.GetEnvironmentVariable("SOMNING_ENGINE_FAULT");
        if (!string.IsNullOrEmpty(delay)) firstWorkerEnvironment["SOMNING_ENGINE_READY_DELAY_MS"] = delay;
        if (!string.IsNullOrEmpty(fault)) firstWorkerEnvironment["SOMNING_ENGINE_FAULT"] = fault;
        if (firstWorkerEnvironment.Count > 0)
            return new SupervisorOptions(FirstWorkerEnvironment: firstWorkerEnvironment);
#endif
        return new SupervisorOptions();
    }

    private static void OnNotified(DictationNotification notification) =>
        Log.Debug("notification {Kind} {Id}", notification.Kind, notification.Id);

    private static PowerSessionListener? TryCreatePowerListener()
    {
        try { return new PowerSessionListener(); }
        catch (Exception ex)
        {
            // Power/session notifications are an enhancement: never block startup on them.
            Log.Warning(ex, "Power/session listener unavailable");
            return null;
        }
    }

    private static void OnSystemSuspended() =>
        Log.Information("System suspending; interrupted captures will be recovered");

    private void OnSystemResumed() => ReinstallHookAfterWake("System resumed from sleep");

    private static void OnSessionLocked() => Log.Information("Session locked");

    private void OnSessionUnlocked() => ReinstallHookAfterWake("Session unlocked");

    private void OnSessionEnding()
    {
        Log.Information("Windows session ending; shutting down cleanly");
        Engine.PrepareForSystemShutdown();
        shutdownCallback?.Invoke();
    }

    /// <summary>
    /// DIST-03: Windows may drop WH_KEYBOARD_LL across power transitions; reinstall it on the hook thread.
    /// Events can arrive before Program calls Hook.Start(), so a failed reinstall is logged, not thrown.
    /// </summary>
    private void ReinstallHookAfterWake(string reason)
    {
        Log.Information("{Reason}; reinstalling keyboard hook", reason);
        try { Hook.Reinstall(); }
        catch (Exception ex) { Log.Warning(ex, "Keyboard hook reinstall failed after {Reason}", reason); }
    }

    private static bool IdTaken(string id) =>
        File.Exists(Path.Combine(SomningPaths.RecordingsDir, id + ".wav"))
        || File.Exists(Path.Combine(SomningPaths.RecordingsDir, id + ".json"));

    public async ValueTask DisposeAsync()
    {
        if (lifetime.IsCancellationRequested) return;
        lifetime.Cancel();
#if SOMNING_TEST_HARNESS
        if (Pipe is not null) await Pipe.DisposeAsync().ConfigureAwait(false);
#endif
        updateService?.Dispose();
        SoundPlayer.Dispose();
        SettingsWindow?.Dispose();
        Overlay?.Dispose();
        Tray?.Dispose();
        PowerListener?.Dispose();
        try { watchdogCts?.Cancel(); await watchdogTask.ConfigureAwait(false); }
        catch (Exception ex) { Log.Debug(ex, "Hook watchdog ended during shutdown"); }
        watchdogCts?.Dispose();
        Hook.Dispose();
        try { await recovery.ConfigureAwait(false); }
        catch (Exception ex) { Log.Debug(ex, "Recovery ended during shutdown"); }
        await Host.DisposeAsync().ConfigureAwait(false);
        await Runner.DisposeAsync().ConfigureAwait(false);
        try { await engineStart.ConfigureAwait(false); }
        catch (Exception ex) { Log.Debug(ex, "Engine start ended during shutdown"); }
        // The switch is linked to lifetime (already cancelled) and disposes its own CTS. It is awaited after the
        // engine because a reload past its point of no return only ends when the supervisor shuts down.
        Task pendingSwitch;
        lock (modelSwitchLock) pendingSwitch = modelSwitch;
        await Engine.DisposeAsync().ConfigureAwait(false);
        await pendingSwitch.ConfigureAwait(false);
        clipboard.Dispose();
        lifetime.Dispose();
    }
}
