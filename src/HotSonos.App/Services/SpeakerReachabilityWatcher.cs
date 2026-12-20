using System.Net.Http;
using HotSonos.App.Infrastructure;
using HotSonos.Core.Models;

namespace HotSonos.App.Services;

/// <summary>
/// Asks every known speaker "are you there?" on a slow interval and records the
/// transitions. Sonos topology reports membership, not liveness — a speaker that
/// has stopped answering keeps appearing in the group until its peers give up on
/// it, which is how a dead coordinator can look healthy while every command
/// times out.
///
/// This background loop only runs while "Notify when a speaker stops responding"
/// is on. With that option off (the default) HotSonos sends no background
/// reachability traffic; the Topology tab pings once when opened instead.
/// </summary>
public sealed class SpeakerReachabilityWatcher : IDisposable
{
    /// <summary>Default time between probe rounds.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(60);

    /// <summary>Per-speaker HTTP timeout for one probe.</summary>
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Consecutive missed probes before a speaker is reported down.</summary>
    public const int MissesBeforeDown = 3;

    private static readonly HttpClient Http = new() { Timeout = ProbeTimeout };

    private readonly SpeakerOutageLog _log;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _startupDelay;
    private readonly Func<SonosTopologySnapshot?> _topology;
    private readonly Func<string?> _groupLabel;
    private readonly Func<string, CancellationToken, Task<bool>> _probe;
    private readonly CancellationTokenSource _cts = new();

    /// <summary>Per-IP state: consecutive misses, whether "down" was reported, and when the first miss happened.</summary>
    private readonly Dictionary<string, ProbeState> _state = new(StringComparer.OrdinalIgnoreCase);

    private Task? _loop;
    private bool _disposed;

    private sealed class ProbeState
    {
        public int Misses;
        public bool ReportedDown;
        public DateTimeOffset FirstMissAt;
    }

    public SpeakerReachabilityWatcher(SonosManager sonos, SpeakerOutageLog log, TimeSpan? interval = null)
        : this(log, () => sonos.LastTopology, () => sonos.ActiveGroupLabel, ProbeHttpAsync, interval)
    {
    }

    /// <summary>Test seam: supply topology, group label, and the per-IP probe directly.</summary>
    internal SpeakerReachabilityWatcher(
        SpeakerOutageLog log,
        Func<SonosTopologySnapshot?> topology,
        Func<string?> groupLabel,
        Func<string, CancellationToken, Task<bool>> probe,
        TimeSpan? interval = null,
        TimeSpan? startupDelay = null)
    {
        _log = log;
        _topology = topology;
        _groupLabel = groupLabel;
        _probe = probe;
        _interval = interval ?? DefaultInterval;
        _startupDelay = startupDelay ?? TimeSpan.FromSeconds(20);
    }

    /// <summary>True between <see cref="Start"/> and <see cref="Dispose"/>.</summary>
    public bool IsRunning => _loop is not null && !_disposed;

    /// <summary>Rooms reported down (after <see cref="MissesBeforeDown"/> consecutive misses).</summary>
    public IReadOnlyCollection<string> CurrentlyDownIps
    {
        get { lock (_state) return _state.Where(kv => kv.Value.ReportedDown).Select(kv => kv.Key).ToList(); }
    }

    public void Start()
    {
        if (_disposed) return;
        _loop ??= Task.Run(() => LoopAsync(_cts.Token));
    }

    private static async Task<bool> ProbeHttpAsync(string ip, CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync(
                $"http://{ip}:1400/xml/device_description.xml",
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        // Let discovery settle before the first probe so startup is not noisy.
        try { await Task.Delay(_startupDelay, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ProbeOnceAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                AppLog.Warn("Speaker reachability probe failed", ex);
            }

            try { await Task.Delay(_interval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>One round: probe every known speaker once and update the miss counters.</summary>
    internal async Task ProbeOnceAsync(CancellationToken ct = default)
    {
        var topology = _topology();
        if (topology is null || topology.Members.Count == 0)
            return;

        var targets = topology.Members
            .Where(m => !string.IsNullOrWhiteSpace(m.IpAddress))
            .GroupBy(m => m.IpAddress, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var results = await Task.WhenAll(targets.Select(async m =>
            (Member: m, Ok: await _probe(m.IpAddress, ct).ConfigureAwait(false)))).ConfigureAwait(false);

        if (ct.IsCancellationRequested || _disposed)
            return;

        var groupLabel = _groupLabel();

        foreach (var (member, ok) in results)
        {
            SpeakerOutageEvent? ev = null;
            lock (_state)
            {
                _state.TryGetValue(member.IpAddress, out var state);

                if (!ok)
                {
                    if (state is null)
                    {
                        state = new ProbeState { FirstMissAt = DateTimeOffset.Now };
                        _state[member.IpAddress] = state;
                    }

                    state.Misses++;
                    if (!state.ReportedDown && state.Misses >= MissesBeforeDown)
                    {
                        state.ReportedDown = true;
                        ev = new SpeakerOutageEvent
                        {
                            Kind = "down",
                            Room = member.RoomName,
                            Ip = member.IpAddress,
                            IsCoordinator = member.IsCoordinator && !member.Invisible,
                            Group = groupLabel,
                        };
                    }
                }
                else if (state is not null)
                {
                    _state.Remove(member.IpAddress);
                    if (state.ReportedDown)
                    {
                        ev = new SpeakerOutageEvent
                        {
                            Kind = "up",
                            Room = member.RoomName,
                            Ip = member.IpAddress,
                            IsCoordinator = member.IsCoordinator && !member.Invisible,
                            Group = groupLabel,
                            DownSeconds = (DateTimeOffset.Now - state.FirstMissAt).TotalSeconds,
                            MissedProbes = state.Misses,
                        };
                    }
                }
            }

            if (ev is null)
                continue;

            if (ev.Kind == "down")
                AppLog.Warn(ev.Describe());
            else
                AppLog.Info(ev.Describe());
            _log.Record(ev);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { /* ignore */ }
        _cts.Dispose();
    }
}

/// <summary>
/// Starts the background <see cref="SpeakerReachabilityWatcher"/> only while the
/// speaker stopped-responding notifications are on, and stops it as soon as they
/// are turned off.
/// </summary>
public sealed class SpeakerReachabilityGate : IDisposable
{
    private readonly Func<SpeakerReachabilityWatcher> _factory;
    private SpeakerReachabilityWatcher? _watcher;

    public SpeakerReachabilityGate(Func<SpeakerReachabilityWatcher> factory)
    {
        _factory = factory;
    }

    public bool IsRunning => _watcher?.IsRunning == true;

    /// <summary>Match the watcher to the current setting. Returns true when the running state changed.</summary>
    public bool Apply(bool notificationsEnabled)
    {
        if (notificationsEnabled)
        {
            if (_watcher is not null)
                return false;
            _watcher = _factory();
            _watcher.Start();
            AppLog.Info("Speaker reachability watcher started (speaker notifications on): every 60s, down after 3 missed probes");
            return true;
        }

        if (_watcher is null)
            return false;
        _watcher.Dispose();
        _watcher = null;
        AppLog.Info("Speaker reachability watcher stopped (speaker notifications off): no background speaker pings");
        return true;
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _watcher = null;
    }
}
