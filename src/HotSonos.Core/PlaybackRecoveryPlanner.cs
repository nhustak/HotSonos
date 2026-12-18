namespace HotSonos.Core;

/// <summary>What playback recovery should do after an unexpected stop.</summary>
public enum PlaybackRecoveryAction
{
    /// <summary>No queue position known; keep the existing Next/Play recovery.</summary>
    Default,
    /// <summary>Seek to <see cref="PlaybackRecoveryPlan.TargetTrack"/> and play.</summary>
    SeekToTrack,
    /// <summary>Nothing playable is left after the failed track; rebuild the shuffle.</summary>
    Reshuffle,
}

public readonly record struct PlaybackRecoveryPlan(PlaybackRecoveryAction Action, int TargetTrack, int FailedTrack);

/// <summary>
/// Picks the track to resume on when a queue track fails to play (for example a
/// file deleted from the NAS that is still in the Sonos index). Sonos may stop on
/// the bad track, or fail it and reset its cursor to track 1. Either way the
/// resume point is past the failed track, never Next from wherever the cursor is.
/// </summary>
public static class PlaybackRecoveryPlanner
{
    /// <summary>Consecutive unplayable tracks skipped inside one recovery before giving up and reshuffling.</summary>
    public const int MaxBadTrackSkips = 8;

    /// <summary>
    /// Plan one resume attempt.
    /// </summary>
    /// <param name="lastPlayingTrack">1-based queue index of the last track seen playing.</param>
    /// <param name="stoppedTrack">1-based queue index Sonos reports while stopped.</param>
    /// <param name="queueTotal">Queue length, or null/0 when unknown.</param>
    /// <param name="badSkips">How many resume targets already failed in this recovery (0 on the first attempt).</param>
    public static PlaybackRecoveryPlan Plan(int? lastPlayingTrack, int? stoppedTrack, int? queueTotal, int badSkips = 0)
    {
        var last = lastPlayingTrack is int l && l > 0 ? l : 0;
        var stopped = stoppedTrack is int s && s > 0 ? s : 0;
        if (last == 0 && stopped == 0)
            return new(PlaybackRecoveryAction.Default, 0, 0);

        int failed;
        if (last == 0)
            failed = stopped;
        else if (stopped > last)
            failed = stopped;          // stopped on the track that would not play
        else if (stopped == last)
            failed = last;             // the playing track itself failed
        else
            failed = last + 1;         // cursor reset backwards (often to 1): the next track failed

        var target = failed + 1 + Math.Max(0, badSkips);
        if (queueTotal is int total && total > 0 && target > total)
            return new(PlaybackRecoveryAction.Reshuffle, 0, failed);

        return new(PlaybackRecoveryAction.SeekToTrack, target, failed);
    }
}
