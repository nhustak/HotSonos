using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using HotSonos.App.Infrastructure;
using HotSonos.App.Library;
using HotSonos.App.Mcp;
using HotSonos.App.Models;
using HotSonos.App.Services;
using HotSonos.App.Windows;
using HotSonos.Core;
using HotSonos.Core.Models;
using HotSonos.Remote.Protocol;

namespace HotSonos.App;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = "HotSonos.SingleInstance.A0E1";
    private const string ShowWindowEventName = "Local\\HotSonos.ShowWindow.A0E1";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private Thread? _showWindowListener;
    private ConfigStore _store = null!;
    private AppSettings _settings = null!;
    private SonosManager _sonos = null!;
    private SpeakerOutageLog _speakerOutages = null!;
    private SpeakerReachabilityGate? _speakerWatcherGate;
    private GlobalHotkeyManager _hotkeys = null!;
    private TrayController _tray = null!;
    private NowPlayingFlyout? _flyout;
    private NowPlaying? _lastNowPlaying;
    private MainWindow? _mainWindow;
    private System.Threading.Timer? _nightlyTimer;
    private System.Threading.Timer? _heartbeatTimer; // unused; UI timer below
    private System.Windows.Threading.DispatcherTimer? _heartbeatUiTimer;
    private WakeMusicService? _wake;
    private HotSonosMcpHost? _mcpHost;
    private HotSonosMcpState? _mcpState;
    private HotSonos.App.Remote.HotSonosRemoteHost? _remoteHost;
    private readonly SemaphoreSlim _remoteBindGate = new(1, 1);
    private int _remoteBindDirty;
    private LibraryService? _library;
    private FailureDiagnosticService? _failureDiagnostic;
    private int _failureDiagnosticRunning; // 0/1
    private System.Threading.Timer? _pendingTagTimer;
    private readonly SemaphoreSlim _actionGate = new(1, 1);
    private readonly Stopwatch _uptime = Stopwatch.StartNew();

    /// <summary>Coalesced ±volume while gate/Sonos is slow — never one hotkey = one queued full action.</summary>
    private int _pendingVolumeDelta;
    private int _volumeDrainRunning; // 0/1
    private int _groupingPullInFlight;
    private DateTime _lastGroupingPullUtc = DateTime.MinValue;
    private bool _isExiting;
    /// <summary>False until first discovery finishes — GENA/flyout must not run UI work before tray + room exist.</summary>
    private bool _startupReady;
    private Window? _keepAliveWindow;


    protected override void OnStartup(StartupEventArgs e)
    {
        // Isolation #5: hard-death dumps (ModuleInitializer also runs earlier). Re-assert
        // so a restarted process without cold-start still has env vars set.
        CrashDumpBootstrap.Enable();
        CrashDumpBootstrap.TouchAlive("OnStartup enter");

        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var isNew);
        if (!isNew)
        {
            // Another instance owns the tray — ask it to show the window, then exit.
            try
            {
                if (EventWaitHandle.TryOpenExisting(ShowWindowEventName, out var showEvt))
                {
                    showEvt.Set();
                    showEvt.Dispose();
                }
                else
                {
                    System.Windows.MessageBox.Show(
                        "HotSonos is already running (check the system tray near the clock).\n\n" +
                        "If you don't see the icon, open the hidden icons overflow (^).",
                        "HotSonos",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
            }
            catch
            {
                System.Windows.MessageBox.Show(
                    "HotSonos is already running in the system tray.",
                    "HotSonos",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }

            AppLog.Lifecycle("Second instance exit (single-instance mutex held)");
            Shutdown();
            return;
        }

        try
        {
            _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
            _showWindowListener = new Thread(ShowWindowListenerLoop)
            {
                IsBackground = true,
                Name = "HotSonos.ShowWindowListener",
            };
            _showWindowListener.Start();
        }
        catch (Exception ex)
        {
            // Non-fatal: second-instance activate just won't work.
            System.Diagnostics.Debug.WriteLine(ex);
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        // Software rendering avoids GPU/driver glitches that can freeze or blank
        // always-on tray utilities on some multi-monitor / hybrid-GPU setups
        // (same approach as HotNotify). Slightly higher CPU than hardware render.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        // Hidden non-transparent WPF window — required so Application.Run keeps a live
        // dispatcher when UI is tray-only (WinForms NotifyIcon). Without this the process
        // can exit ~15–20s after startup with no exception once async startup completes.
        _keepAliveWindow = new Window
        {
            Title = "HotSonos",
            Width = 0,
            Height = 0,
            WindowStyle = WindowStyle.ToolWindow,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            Left = -32000,
            Top = -32000,
        };
        // Isolation #6: if something closes the keep-alive window, WPF can tear
        // down the process. Cancel close unless we are intentionally exiting.
        _keepAliveWindow.Closing += (_, args) =>
        {
            if (_isExiting)
            {
                AppLog.Lifecycle("KeepAlive window Closing (expected, isExiting=true)");
                return;
            }

            args.Cancel = true;
            AppLog.Lifecycle(
                "KeepAlive window Closing CANCELLED (unexpected — process would die). " +
                "isExiting=false");
        };
        _keepAliveWindow.Closed += (_, _) =>
        {
            AppLog.Lifecycle($"KeepAlive window Closed isExiting={_isExiting}");
        };
        _keepAliveWindow.Show();

        // Isolation #4: lifecycle trail + last-action (before overwriting trail with Starting).
        AppLog.NoteUncleanPriorExitIfAny();
        AppLog.Lifecycle($"Starting {AppVersion.DisplayName} pid={Environment.ProcessId} (args: {string.Join(' ', e.Args)})");
        AppLog.Lifecycle(CrashDumpBootstrap.Describe());
        CrashDumpBootstrap.TouchAlive($"Starting {AppVersion.Current}");

        // A tray utility must survive stray errors (e.g. flaky album-art loads or
        // event-callback hiccups) rather than vanish. Log + surface instead.
        DispatcherUnhandledException += (_, ex) =>
        {
            ex.Handled = true;
            AppLog.Error("Dispatcher unhandled exception", ex.Exception);
            try { _tray?.ShowBalloon("HotSonos", $"Recovered from an error: {ex.Exception.Message}"); }
            catch (Exception balloonEx) { AppLog.Warn("Balloon after dispatcher error failed", balloonEx); }
        };
        TaskScheduler.UnobservedTaskException += (_, ex) =>
        {
            AppLog.Error("Unobserved task exception", ex.Exception);
            ex.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
        {
            var err = ex.ExceptionObject as Exception;
            AppLog.Error("AppDomain unhandled exception (IsTerminating=" + ex.IsTerminating + ")", err);
            AppLog.Lifecycle(
                $"AppDomain unhandled IsTerminating={ex.IsTerminating}: " +
                (err?.GetType().Name ?? "?") + " " + (err?.Message ?? ex.ExceptionObject?.ToString() ?? "?"));
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            // Last chance — may run after WPF teardown; keep it tiny and durable.
            AppLog.Lifecycle(
                $"ProcessExit uptime={_uptime.Elapsed:hh\\:mm\\:ss} isExiting={_isExiting} " +
                $"exitCode={Environment.ExitCode}");
        };
        // Isolation #6: logoff / reboot / user session end (not the same as tray Exit).
        SystemEvents.SessionEnding += OnSessionEnding;
        Exit += (_, args) =>
        {
            try { SystemEvents.SessionEnding -= OnSessionEnding; } catch { /* ignore */ }
            AppLog.Lifecycle(
                $"WPF Exit Application.ExitCode={args.ApplicationExitCode} isExiting={_isExiting} " +
                $"uptime={_uptime.Elapsed:hh\\:mm\\:ss}");
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;
            try { _heartbeatUiTimer?.Stop(); } catch { /* ignore */ }
            _heartbeatUiTimer = null;
        };

        try
        {
        _store = new ConfigStore();
        _settings = _store.Load().EnsureShape();
        // One-time undo of crash-isolation flags that were WRITTEN into settings.json.
        // Do not force-disable features at startup again — match pre-isolation product behavior.
        var restoredIsolation = false;
        if (!_settings.ShowFlyoutOnTrackChange)
        {
            _settings.ShowFlyoutOnTrackChange = true;
            restoredIsolation = true;
        }
        if (!_settings.AutoRecoverPlayback)
        {
            _settings.AutoRecoverPlayback = true;
            restoredIsolation = true;
        }
        // Isolation #3: do NOT force McpEnabled back on — respect settings.json
        // (in-process Kestrel was on every hard-death; forcing undoes intentional toggles).
        if (restoredIsolation)
            AppLog.Info("Restored settings that isolation had forced off (flyout / auto-recover)");

        try { _store.Save(_settings); }
        catch (Exception ex) { AppLog.Warn("Settings save after load/normalize failed", ex); }

        // Isolation ladder (crash1): version 1.0.0.59-N where N = last item applied.
        // #1 GENA default off (poll-only). Options checkbox or HOTSONOS_GENA=1 re-enables.
        // #2 MCP ManualHostLifetime + Kestrel limits (see HotSonosMcpHost).
        // #3 Do not force McpEnabled=true on startup.
        // #4 AppLog: lifecycle trail, Before/WriteThrough last-action, Heartbeat split.
        // #5 CrashDumpBootstrap (WER + DOTNET dumps + last-alive).
        // #6 Keep-alive close-cancel + SessionEnding / extra exit-lifecycle.
        var envGena = string.Equals(
            Environment.GetEnvironmentVariable("HOTSONOS_GENA"), "1", StringComparison.Ordinal);
        var useGena = _settings.GenaEnabled || envGena;
        SonosManager.UseGenaSubscriptions = useGena;
        SonosManager.UseNowPlayingPoll = true;
        AppLog.Lifecycle(
            useGena
                ? envGena && !_settings.GenaEnabled
                    ? "Transport: GENA+poll (HOTSONOS_GENA=1) — isolation #1 overridden"
                    : "Transport: GENA+poll (Options)"
                : "Transport: POLL-ONLY — 1.0.0.70");
        _sonos = new SonosManager(() => _settings);
        _sonos.NowPlayingChanged += OnNowPlayingChanged;
        _sonos.TopologyChanged += OnTopologyChanged;
        _sonos.SpeakerAvailabilityChanged += OnSpeakerAvailabilityChanged;

        // Independent liveness check: topology reports membership, not whether a
        // speaker still answers. Records every drop/recovery so an intermittent
        // speaker can be proven after the fact instead of chased live.
        _speakerOutages = new SpeakerOutageLog();
        _speakerOutages.Recorded += OnSpeakerOutageRecorded;
        // Background pings run only while "Notify when a speaker stops responding" is on.
        _speakerWatcherGate = new SpeakerReachabilityGate(() => new SpeakerReachabilityWatcher(_sonos, _speakerOutages));
        _speakerWatcherGate.Apply(_settings.ShowSpeakerOfflineNotifications);
        if (!_settings.ShowSpeakerOfflineNotifications)
            AppLog.Info("Speaker reachability watcher off (speaker notifications off): no background speaker pings");

        _hotkeys = new GlobalHotkeyManager();
        _hotkeys.HotkeyPressed += OnHotkeyPressed;
        _hotkeys.LayoutHotkeyPressed += OnLayoutHotkeyPressed;

        _wake = new WakeMusicService(
            _sonos,
            () => _settings,
            status => Dispatcher.InvokeAsync(() =>
            {
                if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
                    EnsureFlyout().ShowAction(status);
            }),
            () => Dispatcher.InvokeAsync(() => _tray?.SetWakeActive(_wake?.IsActive == true)),
            _actionGate);

        _library = new LibraryService(
            () => _settings,
            discoverRootsFromSonos: ct => _sonos.DiscoverMusicLibraryRootsAsync(ct),
            persistSettings: () =>
            {
                try { _store.Save(_settings); }
                catch (Exception ex) { AppLog.Warn("Settings save after library root discovery failed", ex); }
            });
        // One-shot: map leftover slow/medium/… tokens → catalog keys; clear HOTSONOS_TEMPO.
        // Must NOT re-run every launch — was dual-writing 100+ FLACs to NAS and thrashing TagLib.
        ScheduleLegacyTagMigrationOnce();
        // Retry tag writes that were deferred while Sonos had the file open.
        _pendingTagTimer = new System.Threading.Timer(
            _ =>
            {
                try { ProcessPendingTagWritesSafe(); }
                catch (Exception ex) { AppLog.Warn("Pending tag timer failed", ex); }
            },
            null,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(30));
        _heartbeatUiTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(15),
        };
        _heartbeatUiTimer.Tick += (_, _) =>
        {
            try
            {
                var wsMb = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
                var mode = _sonos is null
                    ? "?"
                    : _sonos.ShuffleSessionActive
                        ? "shuffle"
                        : _sonos.CanResumeShuffle
                            ? "special/folder"
                            : "none";
                var np = _lastNowPlaying?.DisplayLine ?? "(none)";
                var src = _lastNowPlaying?.SourceLabel;
                if (!string.IsNullOrEmpty(src))
                    np = $"{np} | src={src}";
                if (np.Length > 90) np = np[..87] + "...";
                // Isolation #4: heartbeat is log/ring only — never lifecycle trail.
                AppLog.Heartbeat(
                    $"Heartbeat uptime={_uptime.Elapsed:hh\\:mm\\:ss} ws={wsMb:F0}MB " +
                    $"groups={_sonos?.Groups.Count ?? 0} mode={mode} mcp={_mcpHost?.IsRunning == true} np={np}");
                // Isolation #5: tiny last-alive pulse (survives hard death without ProcessExit).
                CrashDumpBootstrap.TouchAlive(
                    $"heartbeat up={_uptime.Elapsed:hh\\:mm\\:ss} groups={_sonos?.Groups.Count ?? 0}");
                AppLog.Before(
                    $"idle/heartbeat up={_uptime.Elapsed:hh\\:mm\\:ss} mcp={_mcpHost?.IsRunning == true}");
                if (BackgroundPollCadence.ShouldRefreshGrouping(
                        DateTime.UtcNow, _lastGroupingPullUtc, _sonos?.IsGenaTopologyHealthy == true))
                {
                    _lastGroupingPullUtc = DateTime.UtcNow;
                    _ = RefreshGroupingOnHeartbeatAsync();
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("Heartbeat failed", ex);
            }
        };
        _heartbeatUiTimer.Start();

        _mcpState = new HotSonosMcpState
        {
            Sonos = _sonos,
            Settings = () => _settings,
            Wake = _wake,
            Library = _library,
            GetLastNowPlaying = () => _lastNowPlaying,
            RefreshDevicesAsync = McpRefreshDevicesAsync,
            ExecuteActionAsync = McpExecuteActionAsync,
            ApplyLayoutAsync = ApplySpeakerLayoutResultAsync,
            SetActiveRoom = OnTraySetRoom,
            PersistSettings = () =>
            {
                try { _store.Save(_settings); }
                catch (Exception ex) { AppLog.Warn("Settings save from MCP failed", ex); }
            },
            AfterSettingsChanged = () =>
            {
                var app = System.Windows.Application.Current;
                if (app is null)
                    return;
                app.Dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        ScheduleNightlyReset();
                        _wake?.Schedule();
                        _sonos.ApplyGenaEnabled(_settings.GenaEnabled);
                        _mainWindow?.RefreshFromSharedSettings();
                        _speakerWatcherGate?.Apply(_settings.ShowSpeakerOfflineNotifications);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn("Phone settings refresh failed", ex);
                    }
                });
            },
            PlayLibraryTrackAsync = McpPlayLibraryTrackAsync,
            QueueNowAsync = McpQueueNowAsync,
            QueueAppendAsync = McpQueueAppendAsync,
            ReplaceQueueWithTrackAsync = McpReplaceQueueWithTrackAsync,
            ResumeShuffleAsync = McpResumeShuffleAsync,
            PlayTaggedTracksAsync = McpPlayTaggedTracksAsync,
            PlayGenreTracksAsync = McpPlayGenreTracksAsync,
            PlayLibraryFolderAsync = McpPlayLibraryFolderAsync,
        };
        _mcpHost = new HotSonosMcpHost();
        _failureDiagnostic = new FailureDiagnosticService(
            _sonos,
            () => _settings,
            () => _lastNowPlaying,
            _library,
            () => _mcpHost?.IsRunning == true,
            () => _mcpHost?.IsRunning == true ? _mcpHost.Endpoint : null);

        _tray = new TrayController(
            AppVersion.DisplayName,
            new TrayController.Callbacks(
                OpenSettings: ShowMainWindow,
                OpenMcpDebug: () => ShowMainWindowTab("mcp"),
                OpenLibrary: () => ShowMainWindowTab("library"),
                OpenTopology: () => ShowMainWindowTab("topology"),
                OpenLogs: () => ShowMainWindowTab("logs"),
                OpenReports: () => ShowMainWindowTab("reports"),
                Refresh: OnTrayRefresh,
                FreshStart: () => _ = ExecuteActionAsync(HotsonosAction.FreshStart),
                ShuffleLibrary: () => _ = ExecuteActionAsync(HotsonosAction.ShuffleLibrary),
                PlayPause: () => _ = ExecuteActionAsync(HotsonosAction.PlayPause),
                Next: () => _ = ExecuteActionAsync(HotsonosAction.Next),
                Previous: () => _ = ExecuteActionAsync(HotsonosAction.Previous),
                VolumeUp: () => _ = ExecuteActionAsync(HotsonosAction.VolumeUp),
                VolumeDown: () => _ = ExecuteActionAsync(HotsonosAction.VolumeDown),
                Mute: () => _ = ExecuteActionAsync(HotsonosAction.Mute),
                PlayFavoriteSlot: slot => _ = ExecuteActionAsync(HotsonosAction.Favorite1 + slot),
                LevelVolumes: () => _ = ExecuteActionAsync(HotsonosAction.LevelVolumes),
                SetRoom: OnTraySetRoom,
                OpenLogFolder: () => AppLog.OpenLogFolder(),
                CopyDiagnostics: OnCopyDiagnostics,
                FailureDiagnostic: () => _ = RunFailureDiagnosticAsync(),
                StopWake: () => _wake?.Cancel(),
                CopyMcpEndpoint: OnCopyMcpEndpoint,
                CopyRemoteEndpoint: OnCopyRemoteEndpoint,
                DoubleClick: OnTrayDoubleClick,
                OpenPhone: () =>
                {
                    ShowMainWindow();
                    _mainWindow?.ShowPhonePairing();
                },
                RegroupDaily: () => _ = RegroupDailyFromTrayAsync(),
                ApplyLayout: id => _ = ApplyLayoutFromTrayAsync(id),
                CycleLayouts: () => _ = ExecuteActionAsync(HotsonosAction.CycleLayouts),
                Exit: ExitApplication));

        var failures = ApplyBindings();
        if (failures.Count > 0)
            AppLog.Warn($"Hotkey registration failed for: {string.Join(", ", failures)}");

        // Tray-only on start (open Settings from tray). Discover → ready → optional MCP.
        _ = StartupSequenceAsync(openMainWindow: false);

        // Isolation: no library auto-scan on start (disk thrash).
        }

        catch (Exception ex)
        {
            AppLog.Error("Fatal startup failure", ex);
            AppLog.Lifecycle($"Fatal startup failure: {ex.GetType().Name}: {ex.Message}");
            CrashDumpBootstrap.TouchAlive($"fatal startup: {ex.GetType().Name}");
            try
            {
                System.Windows.MessageBox.Show(
                    $"HotSonos failed to start:\n\n{ex.Message}\n\nSee logs under %LocalAppData%\\HotSonos\\logs",
                    "HotSonos",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch { /* ignore */ }
            Shutdown();
        }
    }

    /// <summary>
    /// Runs legacy tag/tempo migration at most once. After success, stamps
    /// <see cref="AppSettings.LegacyTagMigrationCompletedUtc"/> so restarts stay light.
    /// </summary>
    private void ScheduleLegacyTagMigrationOnce()
    {
        if (_library is null)
            return;

        if (!string.IsNullOrWhiteSpace(_settings.LegacyTagMigrationCompletedUtc))
        {
            AppLog.Info(
                $"Legacy tag migration already completed ({_settings.LegacyTagMigrationCompletedUtc}) — skipped");
            return;
        }

        // Prior builds rewrote all tagged files on every boot (dual-write to NAS). If we got
        // this far with a populated library, assume that work already happened — stamp and skip
        // so this launch is not another 100+ TagLib dual-write storm (crash suspect).
        if (_library.GetStatus().TrackCount > 0)
        {
            _settings.LegacyTagMigrationCompletedUtc = DateTime.UtcNow.ToString("o");
            try { _store.Save(_settings); }
            catch (Exception ex) { AppLog.Warn("Could not persist LegacyTagMigrationCompletedUtc", ex); }
            AppLog.Info(
                "Legacy tag migration assumed complete (library already scanned; prior boots rewrote tags) — skipped");
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                AppLog.Info("Legacy tag migration starting (one-shot, empty cache path)");
                var r = _library.MigrateLegacyTagTokens();
                AppLog.Info(r.Message);
                _settings.LegacyTagMigrationCompletedUtc = DateTime.UtcNow.ToString("o");
                try { _store.Save(_settings); }
                catch (Exception saveEx) { AppLog.Warn("Could not persist LegacyTagMigrationCompletedUtc", saveEx); }
                AppLog.Info("Legacy tag migration marked complete (will not re-run on next start)");
            }
            catch (Exception ex)
            {
                AppLog.Warn("Legacy tag migration failed", ex);
            }
        });
    }

    private async Task StartMcpIfEnabledAsync()
    {
        if (_mcpHost is null || _mcpState is null || !_settings.McpEnabled)
        {
            AppLog.Info("MCP disabled in settings");
            return;
        }

        try
        {
            await _mcpHost.StartAsync(_mcpState, _settings.McpPort).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
                _tray?.SetMcpEndpoint(_mcpHost.Endpoint));
        }
        catch (Exception ex)
        {
            AppLog.Error("MCP server failed to start (is the port in use?)", ex);
            try
            {
                _tray?.ShowBalloon("HotSonos", $"MCP failed to start on port {_settings.McpPort}: {ex.Message}");
            }
            catch { /* ignore */ }
        }
    }

    /// <summary>
    /// Binds the phone-remote host to the LAN address that shares a /24 with a speaker.
    /// Safe to call often: a matching listen is left alone. Coalesces overlapping calls.
    /// </summary>
    private async Task EnsureRemoteBoundAsync()
    {
        if (_isExiting)
            return;

        Interlocked.Exchange(ref _remoteBindDirty, 1);
        if (!await _remoteBindGate.WaitAsync(0).ConfigureAwait(false))
            return;

        try
        {
            while (Interlocked.Exchange(ref _remoteBindDirty, 0) == 1)
            {
                if (_isExiting)
                    return;
                await BindRemoteCoreAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Remote bind failed", ex);
        }
        finally
        {
            _remoteBindGate.Release();
            if (Volatile.Read(ref _remoteBindDirty) == 1 && !_isExiting)
                _ = EnsureRemoteBoundAsync();
        }
    }

    private async Task BindRemoteCoreAsync()
    {
        if (_mcpState is null)
            return;

        var settings = _settings.EnsureShape();
        if (!settings.RemoteEnabled)
        {
            await StopRemoteHostAsync().ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() => _tray?.SetRemoteEndpoint(null));
            return;
        }

        var ip = HotSonos.Remote.Protocol.RemoteNet.ChooseLanAddress(
            HotSonos.App.Remote.HotSonosRemoteHost.LocalIpv4(),
            _sonos.KnownSpeakerAddresses());
        var port = settings.RemotePort;
        var desired = ip is null ? null : $"http://{ip}:{port}";
        if (desired is not null && _remoteHost?.IsRunning == true && _remoteHost.Endpoint == desired)
            return;

        await StopRemoteHostAsync().ConfigureAwait(false);
        if (ip is null)
        {
            AppLog.Info("Remote not bound — no LAN address shares a subnet with a speaker");
            await Dispatcher.InvokeAsync(() => _tray?.SetRemoteEndpoint(null));
            return;
        }

        var host = new HotSonos.App.Remote.HotSonosRemoteHost();
        try
        {
            await host.StartAsync(_mcpState, new HotSonos.App.Remote.RemoteHooks
            {
                IsBusy = () => _actionGate.CurrentCount == 0,
                Version = () => AppVersion.Current,
                SetLogicalVolumeAsync = RemoteSetVolumeAsync,
                SampleVolumeAsync = ct => _sonos.SampleHouseVolumeAsync(ct),
            }, ip, port).ConfigureAwait(false);
            _remoteHost = host;
            var endpoint = host.Endpoint;
            await Dispatcher.InvokeAsync(() => _tray?.SetRemoteEndpoint(endpoint));
        }
        catch (Exception ex)
        {
            AppLog.Error($"Remote failed to start on {desired}", ex);
            try { await host.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
            await Dispatcher.InvokeAsync(() =>
            {
                _tray?.SetRemoteEndpoint(null);
                _tray?.ShowBalloon("HotSonos", $"Remote failed to start on port {port}: {ex.Message}");
            });
        }
    }

    private Task<int> RemoteSetVolumeAsync(int percent, CancellationToken ct)
    {
        if (_wake?.IsActive == true)
            _wake.Cancel();
        return _sonos.SetHouseLogicalVolumeAsync(percent, ct);
    }

    private async Task StopRemoteHostAsync()
    {
        var host = _remoteHost;
        _remoteHost = null;
        if (host is null)
            return;
        try { await host.StopAsync().ConfigureAwait(false); }
        catch (Exception ex) { AppLog.Warn("Remote stop failed", ex); }
    }

    private async Task<string> McpRefreshDevicesAsync()
    {
        await _sonos.RefreshAsync(_settings.ActiveRoom).ConfigureAwait(false);
        _settings.ActiveRoom ??= _sonos.ActiveRoom;
        await Dispatcher.InvokeAsync(() =>
        {
            UpdateTrayDynamic();
            // Settings window re-populates from the same manager when open.
            if (_mainWindow is { IsVisible: true })
                _mainWindow.RefreshDevicesInBackground();
        });
        return $"OK: {_sonos.Groups.Count} group(s), active={_sonos.ActiveRoom ?? "(none)"}, offline=[{string.Join(", ", _sonos.OfflineSpeakers)}]";
    }

    /// <summary>"Play X" — keep the current queue, put the song on top, play it.</summary>
    private async Task<string> McpPlayLibraryTrackAsync(
        string path, string? title, string? artist, CancellationToken ct)
    {
        await _actionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            AppLog.Info($"MCP play_library_track (keep queue, on top): {path}");
            var toast = await _sonos.PlayLibraryTrackNowAsync(path, title, artist, ct).ConfigureAwait(false);
            if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
                await Dispatcher.InvokeAsync(() => EnsureFlyout().ShowAction(toast));
            return toast;
        }
        finally
        {
            _actionGate.Release();
        }
    }

    private async Task<string> McpQueueNowAsync(
        string path, string? title, string? artist, CancellationToken ct)
    {
        await _actionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            AppLog.Info($"MCP queue_track: {path}");
            var toast = await _sonos.QueueLibraryTrackNextAsync(path, title, artist, ct).ConfigureAwait(false);
            if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
                await Dispatcher.InvokeAsync(() => EnsureFlyout().ShowAction(toast));
            return toast;
        }
        finally
        {
            _actionGate.Release();
        }
    }

    private async Task<string> McpQueueAppendAsync(
        string path, string? title, string? artist, CancellationToken ct)
    {
        await _actionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            AppLog.Info($"Remote queue append: {path}");
            var toast = await _sonos.QueueLibraryTrackAppendAsync(path, title, artist, ct).ConfigureAwait(false);
            if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
                await Dispatcher.InvokeAsync(() => EnsureFlyout().ShowAction(toast));
            return toast;
        }
        finally
        {
            _actionGate.Release();
        }
    }

    private async Task<string> McpReplaceQueueWithTrackAsync(
        string path, string? title, string? artist, CancellationToken ct)
    {
        await _actionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            AppLog.Info($"MCP replace_queue_with_track: {path}");
            var toast = await _sonos.PlayLibraryTrackAsync(path, title, artist, ct).ConfigureAwait(false);
            if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
                await Dispatcher.InvokeAsync(() => EnsureFlyout().ShowAction(toast));
            return toast;
        }
        finally
        {
            _actionGate.Release();
        }
    }

    private async Task<string> McpResumeShuffleAsync(CancellationToken ct)
    {
        if (!await _actionGate.WaitAsync(0).ConfigureAwait(false))
            return "Busy — already re-syncing / shuffling…";

        try
        {
            AppLog.Info("MCP resume_shuffle");
            if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
                await Dispatcher.InvokeAsync(() => EnsureFlyout().ShowAction("🔀 Resume shuffle…"));
            var toast = await _sonos.ResumeShuffleAsync(ct).ConfigureAwait(false);
            if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
                await Dispatcher.InvokeAsync(() => EnsureFlyout().ShowAction(toast));
            return toast;
        }
        finally
        {
            _actionGate.Release();
        }
    }

    private async Task<string> McpPlayTaggedTracksAsync(string tag, bool shuffle, CancellationToken ct)
    {
        if (_library is null)
            throw new InvalidOperationException("Library service not available.");

        if (!await _actionGate.WaitAsync(0).ConfigureAwait(false))
            return "Busy — already re-syncing / shuffling…";

        try
        {
            AppLog.Info($"MCP play_tag: {tag} shuffle={shuffle}");
            if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
                await Dispatcher.InvokeAsync(() => EnsureFlyout().ShowAction($"▶ {tag}…"));
            var toast = await _sonos.PlayTaggedTracksAsync(_library, tag, shuffle, ct).ConfigureAwait(false);
            if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
                await Dispatcher.InvokeAsync(() => EnsureFlyout().ShowAction(toast));
            return toast;
        }
        finally
        {
            _actionGate.Release();
        }
    }

    private async Task<string> McpPlayGenreTracksAsync(string genre, bool shuffle, CancellationToken ct)
    {
        if (_library is null)
            throw new InvalidOperationException("Library service not available.");

        if (!await _actionGate.WaitAsync(0).ConfigureAwait(false))
            return "Busy — already re-syncing / shuffling…";

        try
        {
            AppLog.Info($"MCP play_genre: {genre} shuffle={shuffle}");
            if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
                await Dispatcher.InvokeAsync(() => EnsureFlyout().ShowAction($"▶ Genre · {genre}…"));
            var toast = await _sonos.PlayGenreTracksAsync(_library, genre, shuffle, ct).ConfigureAwait(false);
            if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
                await Dispatcher.InvokeAsync(() => EnsureFlyout().ShowAction(toast));
            return toast;
        }
        finally
        {
            _actionGate.Release();
        }
    }

    private async Task<string> McpPlayLibraryFolderAsync(string folderPath, bool shuffle, CancellationToken ct)
    {
        if (_library is null)
            throw new InvalidOperationException("Library service not available.");

        if (!await _actionGate.WaitAsync(0).ConfigureAwait(false))
            return "Busy — already re-syncing / shuffling…";

        try
        {
            AppLog.Info($"MCP play_folder: {folderPath} shuffle={shuffle}");
            var name = System.IO.Path.GetFileName(folderPath.TrimEnd('\\', '/'));
            if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
                await Dispatcher.InvokeAsync(() => EnsureFlyout().ShowAction($"▶ Folder · {name}…"));
            await _sonos.GroupAllSpeakersAsync(ct).ConfigureAwait(false);
            var toast = await _sonos.PlayLibraryFolderAsync(_library, folderPath, shuffle, ct).ConfigureAwait(false);
            if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
                await Dispatcher.InvokeAsync(() => EnsureFlyout().ShowAction(toast));
            return toast;
        }
        finally
        {
            _actionGate.Release();
        }
    }

    private Task<string?> McpExecuteActionAsync(HotsonosAction action)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                // Capture toast via Execute without duplicating gate logic: call the real path.
                var toast = await ExecuteActionAsync(action);
                tcs.TrySetResult(toast);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    private void OnCopyMcpEndpoint()
    {
        var ep = _mcpHost?.Endpoint ?? $"http://127.0.0.1:{_settings.McpPort}/mcp (not running)";
        try
        {
            System.Windows.Clipboard.SetText(ep);
            _tray.ShowBalloon("HotSonos", _mcpHost?.IsRunning == true
                ? $"MCP endpoint copied:\n{ep}"
                : "MCP is not running — endpoint pattern copied.");
            AppLog.Info($"MCP endpoint copied: {ep}");
        }
        catch (Exception ex)
        {
            AppLog.Warn("Copy MCP endpoint failed", ex);
        }
    }

    private void OnCopyRemoteEndpoint()
    {
        var ep = _remoteHost?.Endpoint ?? $"http://<this-pc>:{_settings.RemotePort} (not running)";
        try
        {
            System.Windows.Clipboard.SetText(ep);
            _tray?.ShowBalloon("HotSonos", _remoteHost?.IsRunning == true
                ? $"Remote address copied:\n{ep}"
                : "Remote is not listening yet — address pattern copied.");
            AppLog.Info($"Remote endpoint copied: {ep}");
        }
        catch (Exception ex)
        {
            AppLog.Warn("Copy remote endpoint failed", ex);
        }
    }

    private void OnCopyDiagnostics()
    {
        if (AppLog.TryCopyRecentToClipboard())
        {
            AppLog.Info("Diagnostics copied to clipboard");
            _tray.ShowBalloon("HotSonos", "Recent log copied to clipboard.");
        }
        else
        {
            _tray.ShowBalloon("HotSonos", "Could not copy diagnostics — open the log folder instead.");
        }
    }

    private async Task StartupSequenceAsync(bool openMainWindow)
    {
        try
        {
            await InitialDiscoveryAsync().ConfigureAwait(true);
            // MCP stays off in stability isolation (settings forced false).
            await StartMcpIfEnabledAsync().ConfigureAwait(true);
            await EnsureRemoteBoundAsync().ConfigureAwait(true);
            if (openMainWindow)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    try { ShowMainWindow(); }
                    catch (Exception ex) { AppLog.Error("ShowMainWindow after discovery failed", ex); }
                });
            }

            AppLog.Info(
                $"Startup sequence complete (GENA={SonosManager.UseGenaSubscriptions}, " +
                $"poll={SonosManager.UseNowPlayingPoll}, mcp={_settings.McpEnabled})");
            CrashDumpBootstrap.TouchAlive(
                $"startup complete groups={_sonos.Groups.Count} mcp={_mcpHost?.IsRunning == true}");
        }
        catch (Exception ex)
        {
            AppLog.Error("Startup sequence failed", ex);
            CrashDumpBootstrap.TouchAlive($"startup FAILED: {ex.GetType().Name}");
            _startupReady = true;
        }
    }

    private async Task InitialDiscoveryAsync()
    {
        try
        {
            await _sonos.RefreshAsync(_settings.ActiveRoom).ConfigureAwait(true);
            _settings.ActiveRoom ??= _sonos.ActiveRoom;
            UpdateTrayDynamic();
            AppLog.Info($"Initial discovery: {_sonos.Groups.Count} group(s), active={_settings.ActiveRoom ?? "(none)"}");
        }
        catch (Exception ex)
        {
            // Discovery failures are non-fatal; the user can Refresh from the tray.
            AppLog.Warn("Initial discovery failed", ex);
        }
        finally
        {
            _startupReady = true;
            // Replay last GENA snapshot now that tray/controller exist (safe path).
            if (_lastNowPlaying is not null)
            {
                try { OnNowPlayingChanged(_lastNowPlaying); }
                catch (Exception ex) { AppLog.Warn("Deferred now-playing apply failed", ex); }
            }
            AppLog.Info("Startup ready (discovery finished)");
        }
    }

    /// <summary>Re-registers hotkeys from settings and refreshes the tray; returns failures.</summary>
    private IReadOnlyList<HotsonosAction> ApplyBindings()
    {
        var failures = _hotkeys.ApplyBindings(_settings);
        UpdateTrayDynamic();
        ScheduleNightlyReset();
        _wake?.Schedule();
        return failures;
    }

    /// <summary>Arms a one-shot timer for the next nightly reset; re-arms itself after firing.</summary>
    private void ScheduleNightlyReset()
    {
        _nightlyTimer?.Dispose();
        _nightlyTimer = null;
        if (!_settings.NightlyResetEnabled)
            return;

        var now = DateTime.Now;
        var target = now.Date.AddMinutes(_settings.NightlyResetMinutes);
        if (target <= now)
            target = target.AddDays(1);

        AppLog.Info($"Nightly reset scheduled for {target:yyyy-MM-dd HH:mm} (reshuffle={_settings.NightlyResetReshuffle})");
        _nightlyTimer = new System.Threading.Timer(async _ =>
        {
            try
            {
                var status = await _sonos.NightlyResetAsync(_settings.NightlyResetReshuffle);
                AppLog.Info($"Nightly reset: {status}");
            }
            catch (Exception ex)
            {
                AppLog.Error("Nightly reset failed", ex);
            }
            await Dispatcher.InvokeAsync(ScheduleNightlyReset); // re-arm for tomorrow
        }, null, target - now, System.Threading.Timeout.InfiniteTimeSpan);
    }

    private void UpdateTrayDynamic()
    {
        var groups = _sonos.Groups.Select(g => (g.DisplayName, g.CoordinatorRoom)).ToList();
        _tray.UpdateRooms(groups, _settings.ActiveRoom ?? _sonos.ActiveRoom);
        var grouping = GroupingDisplay.From(_sonos, _settings);
        _tray.UpdateLiveGrouping(grouping.Summary, grouping.PresetLabel, grouping.MatchesDaily);
        _tray.UpdateFavorites(_settings.FavoriteSlots
            .Select(s => s.IsSet ? s.DisplayLabel(_settings) : null)
            .ToList());
        _tray.UpdateLayouts(_settings.EnsureShape().SpeakerLayouts.Select(l => (l.Id, l.Name)).ToList());
        _tray.UpdateOfflineSpeakers(_sonos.OfflineSpeakers);
    }

    /// <summary>
    /// Re-reads ZoneGroupState and repaints the tray. Does not raise TopologyChanged,
    /// so Keep house grouped is not scheduled from the heartbeat.
    /// </summary>
    private async Task RefreshGroupingOnHeartbeatAsync()
    {
        if (_sonos is null || _isExiting)
            return;
        if (System.Threading.Interlocked.CompareExchange(ref _groupingPullInFlight, 1, 0) != 0)
            return;

        try
        {
            await _sonos.PullZoneGroupStateAsync().ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (_isExiting || _tray is null)
                    return;
                UpdateTrayDynamic();
                _mainWindow?.RefreshLiveGrouping();
            });
        }
        catch (Exception ex)
        {
            AppLog.Warn("Heartbeat grouping refresh failed", ex);
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _groupingPullInFlight, 0);
        }
    }

    private async Task RegroupDailyFromTrayAsync()
    {
        if (!_startupReady || _sonos is null)
            return;
        if (!await _actionGate.WaitAsync(0).ConfigureAwait(false))
        {
            await Dispatcher.InvokeAsync(() => _tray?.ShowBalloon("HotSonos", "Busy — try Regroup again in a moment."));
            return;
        }

        try
        {
            await Dispatcher.InvokeAsync(() => _tray?.ShowBalloon("HotSonos", "Regrouping the Daily group…"));
            var settings = _settings.EnsureShape();
            var preferred = settings.PreferredHouseCoordinatorRoom;
            string message;
            if (!string.IsNullOrWhiteSpace(preferred))
            {
                message = await _sonos.SetHouseCoordinatorAsync(preferred).ConfigureAwait(false);
                settings.PreferredHouseCoordinatorRoom = preferred;
                settings.ActiveRoom = preferred;
                try { _store.Save(settings); }
                catch (Exception ex) { AppLog.Warn("Settings save after regroup failed", ex); }
            }
            else
            {
                await _sonos.GroupAllSpeakersAsync().ConfigureAwait(false);
                message = "Regrouped the Daily group.";
            }

            await Dispatcher.InvokeAsync(() =>
            {
                UpdateTrayDynamic();
                _mainWindow?.RefreshLiveGrouping();
                var toast = message.Length > 200 ? message[..197] + "..." : message;
                _tray?.ShowBalloon("HotSonos", toast);
            });
        }
        catch (Exception ex)
        {
            AppLog.Warn("Tray regroup failed", ex);
            await Dispatcher.InvokeAsync(() => _tray?.ShowBalloon("HotSonos", "Regroup failed. See the log."));
        }
        finally
        {
            _actionGate.Release();
        }
    }

    private async void OnLayoutHotkeyPressed(string layoutId)
    {
        if (!_startupReady)
        {
            AppLog.Info($"Layout hotkey {layoutId} ignored — still starting");
            return;
        }

        _ = ApplyLayoutFromTrayAsync(layoutId);
    }

    private async Task ApplyLayoutFromTrayAsync(string layoutId)
    {
        var toast = await ApplySpeakerLayoutByIdAsync(layoutId);
        await Dispatcher.InvokeAsync(() =>
        {
            UpdateTrayDynamic();
            _mainWindow?.RefreshLiveGrouping();
            if (!string.IsNullOrWhiteSpace(toast))
            {
                EnsureFlyout().ShowAction(toast);
                _tray?.ShowBalloon("HotSonos", toast);
            }
        });
    }

    /// <summary>Look up a saved layout and apply it. Takes the action gate.</summary>
    public async Task<string> ApplySpeakerLayoutByIdAsync(string? id, CancellationToken ct = default) =>
        FormatLayoutToast(await ApplySpeakerLayoutResultAsync(id, ct).ConfigureAwait(false));

    public async Task<BondApplyResult> ApplySpeakerLayoutResultAsync(string? id, CancellationToken ct = default)
    {
        var layout = _settings.EnsureShape().SpeakerLayouts
            .FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase));
        if (layout is null)
            return new BondApplyResult(false, "No such layout.", FailedStep: "Validate");
        if (!await _actionGate.WaitAsync(0, ct).ConfigureAwait(false))
            return new BondApplyResult(false, "Busy — try again in a moment.", FailedStep: "Busy");
        try
        {
            return await ApplySpeakerLayoutUnlockedAsync(layout, ct).ConfigureAwait(false);
        }
        finally
        {
            _actionGate.Release();
        }
    }

    private async Task<string> CycleLayoutsUnlockedAsync(CancellationToken ct = default)
    {
        var snap = _sonos.LastTopology;
        if (snap is null)
            return "No topology yet.";
        var next = SonosBonding.NextLayout(_settings.EnsureShape().SpeakerLayouts, snap);
        if (next is null)
            return "No layouts saved.";
        return FormatLayoutToast(await ApplySpeakerLayoutUnlockedAsync(next, ct).ConfigureAwait(false));
    }

    private async Task<BondApplyResult> ApplySpeakerLayoutUnlockedAsync(SpeakerLayout layout, CancellationToken ct)
    {
        AppLog.Info($"Apply layout {layout.Name}");
        var result = await _sonos.ApplySpeakerLayoutAsync(layout, ct).ConfigureAwait(false);
        var toast = FormatLayoutToast(result);
        AppLog.Info($"Apply layout {layout.Name} → {toast}");
        return result with { Message = result.Ok ? result.Message : toast };
    }

    internal static string FormatLayoutToast(BondApplyResult result) =>
        result.Ok || string.IsNullOrWhiteSpace(result.FailedStep)
            ? result.Message
            : $"{result.FailedStep}: {result.Message}";

    private async void OnHotkeyPressed(HotsonosAction action)
    {
        if (!_startupReady)
        {
            AppLog.Info($"Hotkey {action} ignored — still starting");
            return;
        }

        if (action == HotsonosAction.QuickTag)
        {
            _ = ShowQuickTagOverlayAsync();
            return;
        }

        if (action == HotsonosAction.QuickPlay)
        {
            _ = ShowQuickPlayOverlayAsync();
            return;
        }

        if (action == HotsonosAction.FailureDiagnostic)
        {
            _ = RunFailureDiagnosticAsync();
            return;
        }

        if (action == HotsonosAction.DeleteTrack)
        {
            _ = DeletePlayingTrackFromHotkeyAsync();
            return;
        }

        await ExecuteActionAsync(action);
    }

    /// <summary>
    /// Delete playing track hotkey: same confirm-then-delete flow as the Control trash button.
    /// Creates the main window if needed but does not show it; the confirmations get a
    /// topmost owner when the window is hidden so they are never stranded behind other windows.
    /// </summary>
    private async Task DeletePlayingTrackFromHotkeyAsync()
    {
        try
        {
            if (_mainWindow is null)
            {
                _mainWindow = new MainWindow(_sonos, _store, _settings, _library, ApplyBindings, OnRoomChangedFromWindow,
                    action => ExecuteActionAsync(action),
                    mcpEndpoint: () => _mcpHost?.Endpoint ?? _mcpState?.Endpoint,
                    remoteEndpoint: () => _remoteHost?.IsRunning == true ? _remoteHost.Endpoint : null,
                    onRemoteSettingsChanged: () => _ = EnsureRemoteBoundAsync(),
                    showQuickTag: () => _ = ShowQuickTagOverlayAsync(),
                    applyLayout: id => ApplySpeakerLayoutByIdAsync(id));
                _mainWindow.SettingsSaved += (_, _) => _speakerWatcherGate?.Apply(_settings.ShowSpeakerOfflineNotifications);
                _mainWindow.HideToTrayRequested += (_, _) => _mainWindow?.Hide();
                _mainWindow.Closing += OnMainWindowClosing;
            }

            await _mainWindow.DeletePlayingTrackAsync(fromHotkey: true);
        }
        catch (Exception ex)
        {
            AppLog.Error("Delete playing track hotkey failed", ex);
        }
    }

    /// <summary>
    /// Hard failure snapshot: ping gateway/NAS/speakers, TCP 1400, SMB roots, topology, now-playing.
    /// Writes %LocalAppData%\HotSonos\diagnostics\failure-*.txt and copies report to clipboard.
    /// </summary>
    private async Task RunFailureDiagnosticAsync()
    {
        if (_failureDiagnostic is null)
            return;
        if (System.Threading.Interlocked.CompareExchange(ref _failureDiagnosticRunning, 1, 0) != 0)
        {
            try { _tray?.ShowBalloon("HotSonos", "Failure diagnostic already running…"); } catch { /* ignore */ }
            return;
        }

        try
        {
            try { _tray?.ShowBalloon("HotSonos", "Running failure diagnostic…"); } catch { /* ignore */ }
            if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
            {
                try { EnsureFlyout().ShowAction("Failure diagnostic running…"); }
                catch { /* ignore */ }
            }

            var result = await Task.Run(() => _failureDiagnostic.RunAsync()).ConfigureAwait(true);

            try
            {
                System.Windows.Clipboard.SetText(result.ReportText);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Could not copy failure diagnostic to clipboard", ex);
            }

            var summary = result.IssueCount == 0
                ? $"Diagnostic OK ({result.ElapsedMs}ms) — report copied"
                : $"Diagnostic: {result.IssueCount} issue(s) ({result.ElapsedMs}ms) — report copied";
            try { _tray?.ShowBalloon("HotSonos", summary); } catch { /* ignore */ }
            if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
            {
                try { EnsureFlyout().ShowAction(summary); }
                catch { /* ignore */ }
            }

            if (!string.IsNullOrEmpty(result.ReportPath))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = result.ReportPath,
                        UseShellExecute = true,
                    });
                }
                catch (Exception ex)
                {
                    AppLog.Warn("Could not open failure diagnostic report", ex);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Failure diagnostic crashed", ex);
            try { _tray?.ShowBalloon("HotSonos", "Failure diagnostic failed — see log"); } catch { /* ignore */ }
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _failureDiagnosticRunning, 0);
        }
    }

    /// <summary>HotLaunch-style overlay: digit keys apply tag presets to the playing library track.</summary>
    private async Task ShowQuickTagOverlayAsync()
    {
        if (_library is null)
        {
            EnsureFlyout().ShowAction("Library service not available.");
            return;
        }

        // Prefer cache; if empty (or stale), one-shot SOAP so tagging works immediately.
        var np = _lastNowPlaying;
        if (np is null || np.IsEmpty)
        {
            try
            {
                np = await _sonos.FetchNowPlayingAsync().ConfigureAwait(true);
                if (np is not null && !np.IsEmpty)
                    _lastNowPlaying = np;
            }
            catch (Exception ex)
            {
                AppLog.Warn("Quick Tag: live now-playing fetch failed", ex);
            }
        }

        string? path = null;
        string? resolveMsg = null;
        string line = np is null || np.IsEmpty ? "(nothing playing)" : np.DisplayLine;

        var libraryPath = np is null || np.IsEmpty || string.IsNullOrWhiteSpace(np.TrackUri)
            ? null
            : _library.FindBySonosUri(np.TrackUri)?.Path;
        var target = NowPlayingTagTarget.Resolve(
            np is null || np.IsEmpty,
            np is null || string.IsNullOrWhiteSpace(np.TrackUri),
            libraryPath);
        path = target.Path;
        resolveMsg = target.Message;

        // Close any prior overlay instance
        foreach (Window w in Current.Windows)
        {
            if (w is QuickTagOverlay existing)
            {
                try { existing.Close(); } catch { /* ignore */ }
            }
        }

        var overlay = new QuickTagOverlay(_library, _settings, line, path, resolveMsg);
        overlay.Show();
        overlay.Activate();
    }

    /// <summary>
    /// HotLaunch-style picker: 1 = library shuffle, 2–9 = tags then Sonos favorites/playlists.
    /// </summary>
    private async Task ShowQuickPlayOverlayAsync()
    {
        IReadOnlyList<string> sonosTitles = [];
        try
        {
            var favorites = await _sonos.GetFavoritesAsync().ConfigureAwait(true);
            sonosTitles = favorites.Where(f => f.IsPlayable).Select(f => f.Title).ToList();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Quick play: favorites load failed", ex);
        }

        foreach (Window w in Current.Windows)
        {
            if (w is QuickPlayOverlay existing)
            {
                try { existing.Close(); } catch { /* ignore */ }
            }
        }

        var overlay = new QuickPlayOverlay(_sonos, _library, _settings, sonosTitles);
        overlay.Show();
        overlay.Activate();
    }

    /// <summary>
    /// True for multi-second library work that must not stack (queue clear/enqueue races).
    /// </summary>
    private static bool IsExclusiveAction(HotsonosAction action) =>
        action is HotsonosAction.ShuffleLibrary or HotsonosAction.FreshStart;

    private static bool IsVolumeAction(HotsonosAction action) =>
        action is HotsonosAction.VolumeUp or HotsonosAction.VolumeDown
            or HotsonosAction.Mute or HotsonosAction.LevelVolumes;

    private static bool IsVolumeStepAction(HotsonosAction action) =>
        action is HotsonosAction.VolumeUp or HotsonosAction.VolumeDown;

    private async Task<string?> ExecuteActionAsync(HotsonosAction action)
    {
        // User volume control cancels an in-progress wake ramp (they take over).
        if (IsVolumeAction(action) && _wake?.IsActive == true)
            _wake.Cancel();

        // Volume ± must NOT queue N separate actions behind a slow gate/topology storm.
        // That is what walked volume to 100%: each held keypress became +step after lag.
        // Coalesce into one pending delta (hard-capped) and apply once.
        if (IsVolumeStepAction(action))
        {
            QueueVolumeStep(action == HotsonosAction.VolumeUp ? 1 : -1);
            return null;
        }

        // Exclusive actions refuse re-entry immediately so a double hotkey cannot
        // interleave two shuffles. Other actions wait their turn so skip/mute
        // still run after a long shuffle finishes.
        if (IsExclusiveAction(action))
        {
            if (!await _actionGate.WaitAsync(0))
            {
                AppLog.Info($"Ignored concurrent exclusive action: {action}");
                const string busy = "Busy — already re-syncing / shuffling…";
                // Always surface — double-hit while scanning is easy to miss.
                EnsureFlyout().ShowAction(busy);
                return busy;
            }
        }
        else
        {
            await _actionGate.WaitAsync();
        }

        try
        {
            // Acknowledge immediately so UI/hotkey doesn't look dead during long queue builds.
            if (action == HotsonosAction.FreshStart)
                EnsureFlyout().ShowAction("🔄 Fresh start: re-syncing…");
            else if (action == HotsonosAction.ShuffleLibrary)
                EnsureFlyout().ShowAction("🔀 Building shuffle queue…");

            try
            {
                AppLog.Info($"Action {action}");
                if (action == HotsonosAction.CycleLayouts)
                {
                    var cycleToast = await CycleLayoutsUnlockedAsync();
                    if (!string.IsNullOrEmpty(cycleToast))
                    {
                        AppLog.Info($"Action {action} → {cycleToast}");
                        EnsureFlyout().ShowAction(cycleToast);
                        _tray?.ShowBalloon("HotSonos", cycleToast);
                    }
                    return cycleToast;
                }

                var toast = await _sonos.ExecuteAsync(action, _settings, library: _library);
                if (!string.IsNullOrEmpty(toast))
                {
                    AppLog.Info($"Action {action} → {toast}");
                    // Always show completion for exclusive work (user needs to know it finished).
                    if (IsExclusiveAction(action)
                        || _settings.ShowFlyoutOnAction
                        || _settings.FlyoutPinned)
                        EnsureFlyout().ShowAction(toast!);
                }

                return toast;
            }
            catch (Exception ex)
            {
                AppLog.Error($"Action {action} failed", ex);
                try { _sonos.Activity.NoteError($"Action {action} failed", ex.Message); }
                catch { /* the report log must not hide the failure */ }
                var message = FriendlyError(ex);
                EnsureFlyout().ShowAction(message); // errors always surface
                return message;
            }
        }
        finally
        {
            _actionGate.Release();
        }
    }

    /// <summary>
    /// Short, readable flyout text for a failed action. Raw exception messages run
    /// well past the flyout width (the HttpClient timeout text is ~100 chars), and
    /// say nothing a user can act on. Full detail still goes to the log.
    /// </summary>
    /// <summary>
    /// Surfaces speaker drops the moment they happen. A coordinator going away
    /// breaks play/pause for the whole house, so that case is called out by name
    /// rather than left for the user to infer from failing commands.
    /// </summary>
    private void OnSpeakerOutageRecorded(SpeakerOutageEvent ev)
    {
        try
        {
            _sonos.Activity.NoteReachability(
                ev.Room,
                ev.Ip,
                online: !string.Equals(ev.Kind, "down", StringComparison.OrdinalIgnoreCase),
                isCoordinator: ev.IsCoordinator,
                detail: ev.Describe());
        }
        catch (Exception ex)
        {
            AppLog.Warn("Activity reachability log failed", ex);
        }

        if (!_settings.ShowSpeakerOfflineNotifications)
            return;

        Dispatcher.InvokeAsync(() =>
        {
            try
            {
                if (ev.Kind == "down" && ev.IsCoordinator)
                {
                    _tray?.ShowBalloon("HotSonos",
                        $"{ev.Room} (group coordinator) stopped responding — play/pause/next will fail until it returns.");
                    EnsureFlyout().ShowAction($"⛔ {ev.Room} unreachable (coordinator)");
                }
                else if (ev.Kind == "down")
                {
                    _tray?.ShowBalloon("HotSonos", $"{ev.Room} stopped responding.");
                }
                else if (ev.IsCoordinator)
                {
                    _tray?.ShowBalloon("HotSonos", $"{ev.Room} is back after {ev.DownSeconds:F0}s.");
                    EnsureFlyout().ShowAction($"✅ {ev.Room} back after {ev.DownSeconds:F0}s");
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("Speaker outage notification failed", ex);
            }
        });
    }

    private static string FriendlyError(Exception ex)
    {
        var reason = ex switch
        {
            TaskCanceledException or OperationCanceledException => "speaker did not respond (timeout)",
            HttpRequestException => "cannot reach speaker (network)",
            _ => ex.Message,
        };

        // Belt and braces: the flyout wraps to two lines, so keep it inside that.
        const int max = 80;
        if (reason.Length > max)
            reason = string.Concat(reason.AsSpan(0, max - 1), "…");

        return $"Sonos error: {reason}";
    }

    /// <summary>
    /// Accumulates volume hotkeys into a single bounded delta. Cap prevents
    /// "mash during lag → jump to 100%" even if many key events fire.
    /// </summary>
    private void QueueVolumeStep(int direction)
    {
        var step = Math.Max(1, _settings.EnsureShape().VolumeStep);
        var add = direction >= 0 ? step : -step;
        // At most ~4 steps of credit while delayed (e.g. step 5 → ±20%).
        var maxPend = Math.Clamp(step * 4, 10, 20);

        while (true)
        {
            var cur = Volatile.Read(ref _pendingVolumeDelta);
            var next = Math.Clamp(cur + add, -maxPend, maxPend);
            if (Interlocked.CompareExchange(ref _pendingVolumeDelta, next, cur) == cur)
                break;
        }

        _ = DrainPendingVolumeAsync();
    }

    private async Task DrainPendingVolumeAsync()
    {
        if (Interlocked.CompareExchange(ref _volumeDrainRunning, 1, 0) != 0)
            return;

        try
        {
            while (true)
            {
                var delta = Interlocked.Exchange(ref _pendingVolumeDelta, 0);
                if (delta == 0)
                    break;

                // Never wait on the shared action gate — shuffle/topology work must not delay volume.
                try
                {
                    var pct = await _sonos.AdjustVolumeByAsync(delta).ConfigureAwait(false);
                    var toast = pct > 0 ? $"🔊 Volume {pct}%" : "🔊 Volume adjusted";
                    // Toast only — no AppLog per press (disk I/O added lag under spam).
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
                            EnsureFlyout().ShowAction(toast);
                    });
                }
                catch (Exception ex)
                {
                    AppLog.Error("Volume delta failed", ex);
                    await Dispatcher.InvokeAsync(() =>
                        EnsureFlyout().ShowAction(FriendlyError(ex)));
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _volumeDrainRunning, 0);
            // More keypresses arrived during the last apply — drain again.
            if (Volatile.Read(ref _pendingVolumeDelta) != 0)
                _ = DrainPendingVolumeAsync();
        }
    }

    private NowPlayingFlyout EnsureFlyout()
    {
        if (_flyout is null)
        {
            _flyout = new NowPlayingFlyout(_settings, TrySaveSettings);
            if (_lastNowPlaying is not null)
                _flyout.ShowNowPlaying(_lastNowPlaying);
        }
        return _flyout;
    }

    private CancellationTokenSource? _keepHouseGroupedCts;
    private int _keepHouseGroupedInFlight; // 0/1
    private DateTime _keepHouseGroupedLastUtc = DateTime.MinValue;
    private DateTime _lastTrayTopologyRefreshUtc = DateTime.MinValue;

    private void OnTopologyChanged()
    {
        // Tray only — never do SOAP/regroup/UI map work on the GENA thread path.
        // Throttle: GENA can fire dozens of times during GroupAll; rebuilding the tray menu
        // that often contributed to WPF StackOverflowException (PresentationFramework).
        var now = DateTime.UtcNow;
        if ((now - _lastTrayTopologyRefreshUtc).TotalMilliseconds < 750)
            return;
        _lastTrayTopologyRefreshUtc = now;
        Dispatcher.BeginInvoke(() =>
        {
            UpdateTrayDynamic();
            _mainWindow?.RefreshLiveGrouping();
        });
        MaybeScheduleKeepHouseGrouped();
        _ = EnsureRemoteBoundAsync();
    }

    /// <summary>
    /// Optional (settings off by default). Debounced + 60s cooldown. One GroupAll only —
    /// no refresh/retry storm (that delayed audio when topology flapped).
    /// </summary>
    private void MaybeScheduleKeepHouseGrouped()
    {
        if (!_settings.EnsureShape().KeepHouseGrouped)
            return;
        if (_sonos.Groups.Count <= 1)
            return;
        if ((DateTime.UtcNow - _keepHouseGroupedLastUtc).TotalSeconds < 60)
            return;

        var split = string.Join(" | ", _sonos.Groups.Select(g => g.DisplayName));
        AppLog.Info($"KeepHouseGrouped: schedule in 8s — {_sonos.Groups.Count} group(s) ({split})");

        try { _keepHouseGroupedCts?.Cancel(); } catch { /* ignore */ }
        _keepHouseGroupedCts?.Dispose();
        var cts = new CancellationTokenSource();
        _keepHouseGroupedCts = cts;
        _ = KeepHouseGroupedAfterDelayAsync(cts.Token);
    }

    private async Task KeepHouseGroupedAfterDelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(8000, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return;
            if (!_settings.EnsureShape().KeepHouseGrouped)
            {
                AppLog.Info("KeepHouseGrouped: stood down — switch is off");
                return;
            }
            if (_sonos.Groups.Count <= 1)
            {
                AppLog.Info("KeepHouseGrouped: stood down — already one group");
                return;
            }
            if ((DateTime.UtcNow - _keepHouseGroupedLastUtc).TotalSeconds < 60)
            {
                AppLog.Info("KeepHouseGrouped: stood down — cooldown");
                return;
            }
            if (System.Threading.Interlocked.CompareExchange(ref _keepHouseGroupedInFlight, 1, 0) != 0)
            {
                AppLog.Info("KeepHouseGrouped: stood down — regroup already in flight");
                return;
            }

            try
            {
                var n = _sonos.Groups.Count;
                var split = string.Join(" | ", _sonos.Groups.Select(g => g.DisplayName));
                // Flushed before the call. If the tray dies inside GroupAll, last-action.txt
                // and lifecycle.log stay on this line and there is no "returned" line.
                AppLog.Lifecycle($"KeepHouseGrouped GroupAll start groups={n} ({split})");
                AppLog.Before($"KeepHouseGrouped GroupAll start groups={n}");
                _keepHouseGroupedLastUtc = DateTime.UtcNow;
                await _sonos.GroupAllSpeakersAsync(ct).ConfigureAwait(false);
                AppLog.Lifecycle($"KeepHouseGrouped GroupAll returned groups={_sonos.Groups.Count}");
                AppLog.Info($"KeepHouseGrouped: GroupAll returned, groups={_sonos.Groups.Count}");
            }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _keepHouseGroupedInFlight, 0);
            }
        }
        catch (OperationCanceledException)
        {
            AppLog.Info("KeepHouseGrouped: wait cancelled (another flap reset the 8s timer)");
        }
        catch (Exception ex)
        {
            System.Threading.Interlocked.Exchange(ref _keepHouseGroupedInFlight, 0);
            AppLog.Lifecycle($"KeepHouseGrouped GroupAll failed: {ex.GetType().Name}: {ex.Message}");
            AppLog.Warn("KeepHouseGrouped auto-regroup failed", ex);
        }
    }

    private void OnSpeakerAvailabilityChanged(string room, bool isOnline) =>
        Dispatcher.BeginInvoke(() =>
        {
            // Notify only — never auto GroupAll from topology flaps. That cascade (GroupAll →
            // GENA flood → more online events) is the best match for hard process death after
            // recent "keep house grouped on reconnect" work. User can Regroup / Shuffle manually.
            var message = isOnline ? $"✓ {room} back online" : $"⚠️ {room} dropped off the network";
            AppLog.Info(isOnline ? $"Speaker online: {room} (no auto-regroup)" : $"Speaker offline: {room}");
            if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
                EnsureFlyout().ShowAction(message);
        });

    private string? _lastUiNowPlayingKey;

    private void OnNowPlayingChanged(NowPlaying nowPlaying)
    {
        // Raised on a background (listener) thread — marshal to the UI thread.
        // Cache only until startup discovery finishes (GENA often fires before tray/controller ready).
        if (!_startupReady)
        {
            _lastNowPlaying = nowPlaying;
            return;
        }

        TryLogUnplayableNowPlaying(nowPlaying);

        var key = $"{nowPlaying.State}|{PlayHistoryStore.NormalizeKey(nowPlaying.TrackUri)}|{nowPlaying.Title}";
        var trackOrStateChanged = !string.Equals(key, _lastUiNowPlayingKey, StringComparison.Ordinal);
        if (!trackOrStateChanged)
            return;
        _lastUiNowPlayingKey = key;

        Dispatcher.BeginInvoke(() =>
        {
            if (_isExiting || _tray is null)
                return;

            _lastNowPlaying = nowPlaying;
            try
            {
                if (nowPlaying.IsEmpty)
                    _tray.UpdateNowPlaying(null);
                else
                {
                    var tip = nowPlaying.DisplayLine;
                    var src = nowPlaying.SourceLabel;
                    if (!string.IsNullOrEmpty(src))
                        tip = $"{tip} [{src}]";
                    _tray.UpdateNowPlaying(tip);
                }
            }
            catch (Exception ex) { AppLog.Warn("Tray now-playing update failed", ex); }

            // Flyout only on real track/state changes (already filtered). Art load is still expensive.
            if (_settings.ShowFlyoutOnTrackChange || _settings.FlyoutPinned)
            {
                try { EnsureFlyout().ShowNowPlaying(nowPlaying); }
                catch (Exception ex) { AppLog.Warn("Flyout now-playing update failed", ex); }
            }

            // Do NOT ProcessPendingTagWrites here — TagLib on the UI path under GENA was risky.
            // Timer every 12s handles the queue.
        });
    }

    private void ProcessPendingTagWritesSafe()
    {
        try
        {
            if (_library is null) return;
            var n = _library.ProcessPendingTagWrites();
            if (n > 0)
            {
                AppLog.Info($"Applied {n} queued tag write(s)");
                if (_settings.ShowFlyoutOnAction || _settings.FlyoutPinned)
                    EnsureFlyout().ShowAction($"Tagged {n} queued track(s)");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("ProcessPendingTagWrites failed", ex);
        }
    }

    /// <summary>
    /// When GENA reports a track (or TransportStatus error), look up the file in the
    /// library cache and log if format heuristics say Sonos should not play it.
    /// Live "skip because unplayable" is still imperfect — speakers often just advance.
    /// </summary>
    private void TryLogUnplayableNowPlaying(NowPlaying nowPlaying)
    {
        try
        {
            if (_library is null)
                return;

            var status = nowPlaying.TransportStatus;
            if (!string.IsNullOrWhiteSpace(status)
                && status.Contains("ERROR", StringComparison.OrdinalIgnoreCase))
            {
                AppLog.Warn(
                    $"Sonos TransportStatus={status} title={nowPlaying.Title} uri={nowPlaying.TrackUri}");
                // Auto-recover is handled in SonosManager (Next → Play → reshuffle).
            }

            if (string.IsNullOrWhiteSpace(nowPlaying.TrackUri)
                && string.IsNullOrWhiteSpace(nowPlaying.Title))
                return;

            var track = _library.FindBySonosUri(nowPlaying.TrackUri);
            if (track is null)
                return;

            if (!track.SonosPlayable)
            {
                AppLog.Warn(
                    $"Now playing may be Sonos-unplayable (format): {track.Title} — {track.Artist} | " +
                    $"{track.AudioFormatLabel} | {track.SonosPlayIssue} | {track.Path}");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Unplayable now-playing check failed", ex);
        }
    }

    private void OnTrayRefresh() => _ = OnTrayRefreshAsync();

    private async Task OnTrayRefreshAsync()
    {
        try
        {
            await _sonos.RefreshAsync(_settings.ActiveRoom);
            _settings.ActiveRoom ??= _sonos.ActiveRoom;
            UpdateTrayDynamic();
            _tray.ShowBalloon("HotSonos", $"Found {_sonos.Groups.Count} speaker group(s).");
        }
        catch (Exception ex)
        {
            AppLog.Error("Tray refresh discovery failed", ex);
            _tray.ShowBalloon("HotSonos", $"Discovery failed: {ex.Message}");
        }
    }

    private void OnTraySetRoom(string room)
    {
        _sonos.SetActiveRoom(room);
        _settings.ActiveRoom = room;
        TrySaveSettings();
        UpdateTrayDynamic();
    }

    /// <summary>Tray icon double-click always opens the main window. Never shuffles or runs playback.</summary>
    private void OnTrayDoubleClick() => ShowMainWindow();

    private void OnRoomChangedFromWindow(string room)
    {
        _settings.ActiveRoom = room;
        UpdateTrayDynamic();
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            _mainWindow = new MainWindow(_sonos, _store, _settings, _library, ApplyBindings, OnRoomChangedFromWindow,
                action => ExecuteActionAsync(action),
                mcpEndpoint: () => _mcpHost?.Endpoint ?? _mcpState?.Endpoint,
                remoteEndpoint: () => _remoteHost?.IsRunning == true ? _remoteHost.Endpoint : null,
                onRemoteSettingsChanged: () => _ = EnsureRemoteBoundAsync(),
                showQuickTag: () => _ = ShowQuickTagOverlayAsync(),
                applyLayout: id => ApplySpeakerLayoutByIdAsync(id));
            _mainWindow.SettingsSaved += (_, _) => _speakerWatcherGate?.Apply(_settings.ShowSpeakerOfflineNotifications);
            _mainWindow.HideToTrayRequested += (_, _) => _mainWindow?.Hide();
            _mainWindow.Closing += OnMainWindowClosing;
        }

        if (!_mainWindow.IsVisible)
            _mainWindow.Show(); // IsVisibleChanged kicks off device discovery
        else
            _mainWindow.RefreshDevicesInBackground(); // already open: still re-discover

        BringMainWindowToFront();
    }

    /// <summary>
    /// Force the main window above other apps. Plain <see cref="Window.Activate"/> is often
    /// ignored by Windows when focus is elsewhere (tray click is a common case).
    /// </summary>
    private void BringMainWindowToFront()
    {
        if (_mainWindow is null)
            return;

        if (!_mainWindow.IsVisible)
            _mainWindow.Show();

        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;

        _mainWindow.Activate();
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;
        _mainWindow.Focus();
    }

    /// <summary>Open main window on a specific tab (settings | library | mcp).</summary>
    private void ShowMainWindowTab(string tab)
    {
        ShowMainWindow();
        _mainWindow?.SelectTab(tab);
    }

    /// <summary>Background wait: second-instance launches set this event to surface the UI.</summary>
    private void ShowWindowListenerLoop()
    {
        var evt = _showWindowEvent;
        if (evt is null) return;

        try
        {
            while (!_isExiting)
            {
                if (!evt.WaitOne(TimeSpan.FromSeconds(1)))
                    continue;
                if (_isExiting) break;
                try
                {
                    Dispatcher.Invoke(() =>
                    {
                        ShowMainWindow();
                        _tray?.ShowBalloon("HotSonos", "Already running — opened Settings.");
                    });
                }
                catch (Exception ex)
                {
                    AppLog.Warn("Show-window signal failed", ex);
                }
            }
        }
        catch (ObjectDisposedException) { /* exit */ }
        catch (Exception ex)
        {
            AppLog.Warn("Show-window listener ended", ex);
        }
    }

    private void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_isExiting)
            return;

        e.Cancel = true;
        _mainWindow?.Hide();
    }

    private void TrySaveSettings()
    {
        try
        {
            _store.Save(_settings);
        }
        catch (Exception ex)
        {
            // Non-fatal: a failed save just means the room choice isn't persisted.
            AppLog.Error("Settings save failed", ex);
        }
    }

    private void ExitApplication()
    {
        _isExiting = true;
        AppLog.Lifecycle($"Exit requested (tray/menu) uptime={_uptime.Elapsed:hh\\:mm\\:ss}");

        try { _showWindowEvent?.Set(); } catch { /* exit */ }
        try { _showWindowEvent?.Dispose(); } catch { /* exit */ }
        _showWindowEvent = null;

        _nightlyTimer?.Dispose();
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;
        _pendingTagTimer?.Dispose();
        _pendingTagTimer = null;
        _wake?.Dispose();
        try { _library?.Dispose(); } catch { /* exit */ }
        try { _mcpHost?.StopAsync().Wait(TimeSpan.FromSeconds(2)); } catch { /* exit */ }
        try { _remoteHost?.StopAsync().Wait(TimeSpan.FromSeconds(2)); } catch { /* exit */ }
        _hotkeys?.Dispose();

        // Best-effort unsubscribe so speakers do not hold dead SIDs until timeout.
        // Block briefly at process exit; do not hang forever if a speaker is offline.
        if (_sonos is not null)
        {
            try
            {
                var dispose = _sonos.DisposeEventsAsync().AsTask();
                if (!dispose.Wait(TimeSpan.FromSeconds(2)))
                    AppLog.Warn("Event dispose timed out after 2s on exit");
            }
            catch (Exception ex)
            {
                AppLog.Warn("Event dispose on exit failed", ex);
            }

            try { _sonos.Activity.Dispose(); }
            catch { /* exit */ }
        }

        _flyout?.HardClose();
        _actionGate.Dispose();

        if (_mainWindow is not null)
        {
            _mainWindow.Closing -= OnMainWindowClosing;
            _mainWindow.Close();
        }

        _tray?.Dispose();
        Shutdown();
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        AppLog.Lifecycle(
            $"Windows SessionEnding reason={e.Reason} cancel={e.Cancel} " +
            $"uptime={_uptime.Elapsed:hh\\:mm\\:ss} isExiting={_isExiting}");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLog.Lifecycle(
            $"OnExit exitCode={e.ApplicationExitCode} isExiting={_isExiting} " +
            $"uptime={_uptime.Elapsed:hh\\:mm\\:ss}");
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
