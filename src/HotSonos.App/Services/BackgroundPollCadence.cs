using HotSonos.Core.Models;

namespace HotSonos.App.Services;

/// <summary>
/// Cadence for background SOAP polls. With GENA pushing changes, the polls are only a
/// safety net and run slower; without GENA they keep the original pace.
/// </summary>
internal static class BackgroundPollCadence
{
    public static readonly TimeSpan NowPlayingFast = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan NowPlayingGenaPlaying = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan NowPlayingGenaIdle = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan GroupingFast = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan GroupingGenaHealthy = TimeSpan.FromSeconds(60);

    /// <summary>Delay before the next now-playing poll.</summary>
    public static TimeSpan NowPlayingPollInterval(bool genaHealthy, SonosTransportState? state)
    {
        if (!genaHealthy)
            return NowPlayingFast;
        return state is SonosTransportState.Playing or SonosTransportState.Transitioning
            ? NowPlayingGenaPlaying
            : NowPlayingGenaIdle;
    }

    /// <summary>Minimum time between heartbeat grouping pulls (GetZoneGroupState).</summary>
    public static TimeSpan GroupingRefreshInterval(bool genaTopologyHealthy) =>
        genaTopologyHealthy ? GroupingGenaHealthy : GroupingFast;

    /// <summary>True when a heartbeat tick should pull grouping again.</summary>
    public static bool ShouldRefreshGrouping(DateTime utcNow, DateTime lastPullUtc, bool genaTopologyHealthy) =>
        lastPullUtc == DateTime.MinValue
        || utcNow - lastPullUtc >= GroupingRefreshInterval(genaTopologyHealthy) - TimeSpan.FromSeconds(1);
}
