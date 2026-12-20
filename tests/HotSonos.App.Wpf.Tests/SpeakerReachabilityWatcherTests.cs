using System.IO;
using HotSonos.App.Services;
using HotSonos.Core.Models;

namespace HotSonos.App.Wpf.Tests;

public class SpeakerReachabilityWatcherTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hs-reach-" + Guid.NewGuid().ToString("n"));
    private readonly List<SpeakerOutageEvent> _events = [];
    private readonly SpeakerOutageLog _log;
    private bool _answers = true;
    private int _probes;

    public SpeakerReachabilityWatcherTests()
    {
        Directory.CreateDirectory(_dir);
        _log = new SpeakerOutageLog(Path.Combine(_dir, "outages.jsonl"));
        _log.Recorded += ev => _events.Add(ev);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
    }

    private static SonosTopologySnapshot Topology() => new()
    {
        Members =
        [
            new SonosTopologyMember
            {
                RoomName = "Office", Uuid = "RINCON_A", IpAddress = "10.0.0.1",
                CoordinatorUuid = "RINCON_A", CoordinatorIpAddress = "10.0.0.1", GroupId = "G1",
            },
            new SonosTopologyMember
            {
                RoomName = "Kitchen", Uuid = "RINCON_B", IpAddress = "10.0.0.2",
                CoordinatorUuid = "RINCON_A", CoordinatorIpAddress = "10.0.0.1", GroupId = "G1",
            },
        ],
    };

    private SpeakerReachabilityWatcher NewWatcher() => new(
        _log,
        Topology,
        () => "Office",
        (_, _) => { Interlocked.Increment(ref _probes); return Task.FromResult(_answers); });

    [Fact]
    public async Task OneOrTwoMissedProbes_DoNotReportDown()
    {
        using var w = NewWatcher();
        _answers = false;
        await w.ProbeOnceAsync();
        await w.ProbeOnceAsync();

        Assert.Empty(_events);
        Assert.Empty(w.CurrentlyDownIps);
    }

    [Fact]
    public async Task ThreeConsecutiveMissedProbes_ReportDownOnce()
    {
        using var w = NewWatcher();
        _answers = false;
        await w.ProbeOnceAsync();
        await w.ProbeOnceAsync();
        await w.ProbeOnceAsync();
        await w.ProbeOnceAsync();

        Assert.Equal(2, _events.Count);
        Assert.All(_events, e => Assert.Equal("down", e.Kind));
        Assert.Equal(2, w.CurrentlyDownIps.Count);
    }

    [Fact]
    public async Task SuccessfulProbe_ResetsTheMissCounter()
    {
        using var w = NewWatcher();
        _answers = false;
        await w.ProbeOnceAsync();
        await w.ProbeOnceAsync();
        _answers = true;
        await w.ProbeOnceAsync();
        _answers = false;
        await w.ProbeOnceAsync();
        await w.ProbeOnceAsync();

        Assert.Empty(_events);

        await w.ProbeOnceAsync();
        Assert.Equal(2, _events.Count(e => e.Kind == "down"));
    }

    [Fact]
    public async Task RecoveryAfterDown_ReportsUp()
    {
        using var w = NewWatcher();
        _answers = false;
        for (var i = 0; i < 3; i++)
            await w.ProbeOnceAsync();
        _answers = true;
        await w.ProbeOnceAsync();

        Assert.Equal(2, _events.Count(e => e.Kind == "up"));
        Assert.Empty(w.CurrentlyDownIps);
    }

    [Fact]
    public async Task RecoveryAfterUnreportedMisses_IsSilent()
    {
        using var w = NewWatcher();
        _answers = false;
        await w.ProbeOnceAsync();
        _answers = true;
        await w.ProbeOnceAsync();

        Assert.Empty(_events);
    }

    [Fact]
    public void Defaults_AreSlowAndTolerant()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), SpeakerReachabilityWatcher.DefaultInterval);
        Assert.Equal(TimeSpan.FromSeconds(3), SpeakerReachabilityWatcher.ProbeTimeout);
        Assert.Equal(3, SpeakerReachabilityWatcher.MissesBeforeDown);
    }

    [Fact]
    public async Task Gate_NotificationsOff_NeverStartsTheWatcher()
    {
        var created = 0;
        using var gate = new SpeakerReachabilityGate(() => { created++; return NewWatcher(); });

        Assert.False(gate.Apply(false));
        Assert.False(gate.IsRunning);
        Assert.Equal(0, created);

        await Task.Delay(200);
        Assert.Equal(0, _probes);
    }

    [Fact]
    public void Gate_FollowsTheNotificationToggle()
    {
        var created = 0;
        using var gate = new SpeakerReachabilityGate(() => { created++; return NewWatcher(); });

        Assert.True(gate.Apply(true));
        Assert.True(gate.IsRunning);
        Assert.False(gate.Apply(true)); // already on: no second watcher
        Assert.Equal(1, created);

        Assert.True(gate.Apply(false));
        Assert.False(gate.IsRunning);

        Assert.True(gate.Apply(true));
        Assert.True(gate.IsRunning);
        Assert.Equal(2, created);
    }

    [Fact]
    public void App_GatesTheWatcherOnTheNotificationSetting()
    {
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "src", "HotSonos.App", "App.xaml.cs"));
        Assert.DoesNotContain("_speakerWatcher.Start()", src);
        Assert.Contains("_speakerWatcherGate.Apply(_settings.ShowSpeakerOfflineNotifications);", src);
        Assert.Contains("_mainWindow.SettingsSaved += (_, _) => _speakerWatcherGate?.Apply(_settings.ShowSpeakerOfflineNotifications);", src);
    }

    [Fact]
    public void TopologyTab_PingsOnceWhenShown_AndHasPingButton()
    {
        var root = RepoRoot();
        var cs = File.ReadAllText(Path.Combine(root, "src", "HotSonos.App", "MainWindow.xaml.cs"));
        var xaml = File.ReadAllText(Path.Combine(root, "src", "HotSonos.App", "MainWindow.xaml"));
        Assert.Contains("Content=\"Ping speakers\"", xaml);
        Assert.Contains("Click=\"TopologyPing_Click\"", xaml);

        var tab = cs.IndexOf("else if (MainTabs.SelectedItem == TopologyTab)", StringComparison.Ordinal);
        Assert.True(tab >= 0);
        Assert.Contains("PingTopologyIfShowing();", cs.Substring(tab, 200));

        var vis = cs.IndexOf("private void OnIsVisibleChanged(", StringComparison.Ordinal);
        Assert.True(vis >= 0);
        Assert.Contains("PingTopologyIfShowing();", cs.Substring(vis, 700));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "HotSonos.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
