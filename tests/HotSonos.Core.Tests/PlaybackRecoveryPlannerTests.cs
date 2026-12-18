using HotSonos.Core;
using Xunit;

namespace HotSonos.Core.Tests;

public class PlaybackRecoveryPlannerTests
{
    [Fact]
    public void CursorResetToTrack1_SeeksPastTheFailedTrack()
    {
        // 2026-12-18: track 6 finished, track 7 was missing, Sonos stopped and reset to track 1.
        var plan = PlaybackRecoveryPlanner.Plan(lastPlayingTrack: 6, stoppedTrack: 1, queueTotal: 80);

        Assert.Equal(PlaybackRecoveryAction.SeekToTrack, plan.Action);
        Assert.Equal(7, plan.FailedTrack);
        Assert.Equal(8, plan.TargetTrack);
    }

    [Fact]
    public void StoppedOnTheBadTrack_SeeksPastIt()
    {
        var plan = PlaybackRecoveryPlanner.Plan(lastPlayingTrack: 6, stoppedTrack: 7, queueTotal: 80);

        Assert.Equal(PlaybackRecoveryAction.SeekToTrack, plan.Action);
        Assert.Equal(7, plan.FailedTrack);
        Assert.Equal(8, plan.TargetTrack);
    }

    [Fact]
    public void PlayingTrackItselfFailed_SeeksToTheNextTrack()
    {
        var plan = PlaybackRecoveryPlanner.Plan(lastPlayingTrack: 6, stoppedTrack: 6, queueTotal: 80);

        Assert.Equal(PlaybackRecoveryAction.SeekToTrack, plan.Action);
        Assert.Equal(7, plan.TargetTrack);
    }

    [Theory]
    [InlineData(0, 8)]
    [InlineData(1, 9)]
    [InlineData(2, 10)]
    public void ConsecutiveBadTracks_KeepAdvancing(int badSkips, int expectedTarget)
    {
        var plan = PlaybackRecoveryPlanner.Plan(lastPlayingTrack: 6, stoppedTrack: 1, queueTotal: 80, badSkips);

        Assert.Equal(PlaybackRecoveryAction.SeekToTrack, plan.Action);
        Assert.Equal(expectedTarget, plan.TargetTrack);
    }

    [Fact]
    public void FailedTrackIsLastInQueue_Reshuffles()
    {
        var plan = PlaybackRecoveryPlanner.Plan(lastPlayingTrack: 79, stoppedTrack: 1, queueTotal: 80);

        Assert.Equal(PlaybackRecoveryAction.Reshuffle, plan.Action);
    }

    [Fact]
    public void ConsecutiveBadTracksReachEndOfQueue_Reshuffles()
    {
        var plan = PlaybackRecoveryPlanner.Plan(lastPlayingTrack: 76, stoppedTrack: 1, queueTotal: 80, badSkips: 3);

        Assert.Equal(PlaybackRecoveryAction.Reshuffle, plan.Action);
    }

    [Fact]
    public void UnknownQueueTotal_StillSeeksPastTheFailedTrack()
    {
        var plan = PlaybackRecoveryPlanner.Plan(lastPlayingTrack: 6, stoppedTrack: 1, queueTotal: null);

        Assert.Equal(PlaybackRecoveryAction.SeekToTrack, plan.Action);
        Assert.Equal(8, plan.TargetTrack);
    }

    [Fact]
    public void NoLastPlayingTrack_UsesStoppedPositionWhenAhead()
    {
        var plan = PlaybackRecoveryPlanner.Plan(lastPlayingTrack: null, stoppedTrack: 7, queueTotal: 80);

        Assert.Equal(PlaybackRecoveryAction.SeekToTrack, plan.Action);
        Assert.Equal(8, plan.TargetTrack);
    }

    [Fact]
    public void NoPositionAtAll_FallsBackToDefaultRecovery()
    {
        var plan = PlaybackRecoveryPlanner.Plan(lastPlayingTrack: null, stoppedTrack: null, queueTotal: 80);

        Assert.Equal(PlaybackRecoveryAction.Default, plan.Action);
    }
}
