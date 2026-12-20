using System.Windows.Controls;

namespace HotSonos.App.Services;

/// <summary>
/// Serializes rebuilds of the Control tab speaker list. Every caller (startup, discovery,
/// live volume events, window restore, Level all, Refresh volumes) goes through one pass at a
/// time; requests that arrive while a pass runs are folded into a single follow-up pass, and
/// each caller completes only after a pass that started after its request has finished.
/// </summary>
internal sealed class SpeakerListReloadQueue
{
    private readonly Func<Task> _pass;
    private readonly List<TaskCompletionSource> _waiting = [];
    private bool _running;
    private bool _followUp;

    public SpeakerListReloadQueue(Func<Task> pass) => _pass = pass;

    /// <summary>True while a pass is running.</summary>
    public bool IsRunning => _running;

    /// <summary>
    /// Requests a rebuild. <paramref name="force"/> (Refresh volumes) guarantees a pass that
    /// starts after this call; otherwise a request made while a pass runs and nothing is waiting
    /// for fresher data is satisfied by the running pass.
    /// </summary>
    public Task RequestAsync(bool force = false)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_running)
        {
            if (force || _waiting.Count > 0)
                _followUp = true;
            _waiting.Add(tcs);
            return tcs.Task;
        }

        _running = true;
        _waiting.Add(tcs);
        _ = RunAsync();
        return tcs.Task;
    }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                // Everyone waiting now is served by the pass about to start.
                var served = _waiting.ToList();
                _waiting.Clear();
                _followUp = false;

                Exception? error = null;
                try
                {
                    await _pass().ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    error = ex;
                }

                foreach (var w in served)
                {
                    if (error is null) w.TrySetResult();
                    else w.TrySetException(error);
                }

                if (!_followUp && _waiting.Count == 0)
                {
                    _running = false;
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            _running = false;
            foreach (var w in _waiting)
                w.TrySetException(ex);
            _waiting.Clear();
        }
    }
}

/// <summary>
/// Code-level guard for the Refresh volumes button: rejects clicks while a click is being
/// handled and for a short debounce window after it finishes.
/// </summary>
internal sealed class RefreshVolumesClickGuard
{
    private readonly TimeSpan _debounce;
    private readonly Func<DateTime> _now;
    private bool _busy;
    private DateTime _blockedUntil = DateTime.MinValue;

    public RefreshVolumesClickGuard(TimeSpan debounce, Func<DateTime>? now = null)
    {
        _debounce = debounce;
        _now = now ?? (() => DateTime.UtcNow);
    }

    public bool IsBusy => _busy;

    /// <summary>Returns true and marks busy when the click may run; false when it must be ignored.</summary>
    public bool TryEnter()
    {
        if (_busy || _now() < _blockedUntil)
            return false;
        _busy = true;
        return true;
    }

    /// <summary>Ends the click and starts the debounce window.</summary>
    public void Exit()
    {
        _busy = false;
        _blockedUntil = _now() + _debounce;
    }
}

internal static class SpeakerRowsRenderer
{
    /// <summary>
    /// Replaces the speaker rows in one synchronous step (no await between clear and add),
    /// so the list always holds exactly the rows of the latest pass.
    /// </summary>
    public static void Replace(System.Windows.Controls.Panel panel, IEnumerable<System.Windows.UIElement> rows)
    {
        var list = rows as IList<System.Windows.UIElement> ?? rows.ToList();
        panel.Children.Clear();
        foreach (var row in list)
            panel.Children.Add(row);
    }
}
