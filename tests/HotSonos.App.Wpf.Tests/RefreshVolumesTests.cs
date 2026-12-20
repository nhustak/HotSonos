using System.IO;
using System.Windows;
using System.Windows.Controls;
using HotSonos.App.Services;

namespace HotSonos.App.Wpf.Tests;

/// <summary>
/// Refresh volumes: overlapping reloads must never duplicate speaker rows, repeat clicks are
/// debounced, and the working state always resets.
/// </summary>
public class RefreshVolumesTests
{
    private static readonly string[] Rooms =
        ["Game Room", "Garage", "Hobby", "Kitchen", "Living Room", "Master Bath",
         "Move 2 (offline)", "Office", "Sun Room", "Theater", "Workshop"];

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            // Behave like the WPF UI thread: await continuations come back to this thread.
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext());
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static List<string> RowNames(StackPanel panel) =>
        panel.Children.OfType<FrameworkElement>().Select(e => (string)e.Tag).ToList();

    /// <summary>Mimics ReloadSpeakerVolumesCoreAsync: slow reads with awaits, then an atomic swap.</summary>
    private static async Task ReloadPassAsync(StackPanel panel, int delayMs)
    {
        await Task.Delay(delayMs);
        var rows = new List<UIElement>();
        foreach (var room in Rooms)
        {
            await Task.Yield();
            rows.Add(new Border { Tag = room });
        }
        await Task.Delay(delayMs);
        SpeakerRowsRenderer.Replace(panel, rows);
    }

    [Fact]
    public void OldClearThenAwaitPattern_DuplicatesRows_WhenReloadsOverlap()
    {
        // Documents the bug: clear, await, append -> two overlapping reloads give every row twice.
        RunSta(() =>
        {
            var panel = new StackPanel();
            async Task OldReloadAsync()
            {
                panel.Children.Clear();
                await Task.Delay(20);
                foreach (var room in Rooms)
                    panel.Children.Add(new Border { Tag = room });
            }

            var a = OldReloadAsync();
            var b = OldReloadAsync();
            PumpUntil(() => a.IsCompleted && b.IsCompleted);
            Assert.Equal(Rooms.Length * 2, panel.Children.Count);
        });
    }

    [Fact]
    public void OverlappingReloads_FromEveryCaller_NeverDuplicateRows()
    {
        RunSta(() =>
        {
            var panel = new StackPanel();
            var concurrent = 0;
            var maxConcurrent = 0;
            var passes = 0;
            var queue = new SpeakerListReloadQueue(async () =>
            {
                concurrent++;
                maxConcurrent = Math.Max(maxConcurrent, concurrent);
                passes++;
                try { await ReloadPassAsync(panel, 10); }
                finally { concurrent--; }
            });

            // Startup, discovery, live volume events, window restore and button clicks racing.
            var tasks = new List<Task>();
            for (var i = 0; i < 12; i++)
                tasks.Add(queue.RequestAsync(force: i % 3 == 0));
            PumpUntil(() => tasks.All(t => t.IsCompleted));

            Assert.Equal(1, maxConcurrent);
            Assert.InRange(passes, 1, 2);
            Assert.Equal(Rooms, RowNames(panel));
            Assert.False(queue.IsRunning);
        });
    }

    [Fact]
    public void RequestsDuringAPass_AreCoalescedIntoOneFollowUp_AndCallersWaitForIt()
    {
        RunSta(() =>
        {
            var starts = 0;
            var gates = new List<TaskCompletionSource>();
            var queue = new SpeakerListReloadQueue(() =>
            {
                starts++;
                var g = new TaskCompletionSource();
                gates.Add(g);
                return g.Task;
            });

            var first = queue.RequestAsync();
            Assert.Equal(1, starts);

            var forced = queue.RequestAsync(force: true);
            var auto = queue.RequestAsync();
            var forced2 = queue.RequestAsync(force: true);
            Assert.Equal(1, starts);
            Assert.False(forced.IsCompleted);

            gates[0].SetResult();
            PumpUntil(() => starts == 2);
            Assert.True(first.IsCompleted); // served by the pass it started
            Assert.False(forced.IsCompleted);
            Assert.False(auto.IsCompleted);

            gates[1].SetResult();
            PumpUntil(() => first.IsCompleted && forced.IsCompleted && auto.IsCompleted && forced2.IsCompleted);
            Assert.Equal(2, starts);
            Assert.False(queue.IsRunning);

            // Idle again: a new request starts a fresh pass.
            var third = queue.RequestAsync(force: true);
            Assert.Equal(3, starts);
            gates[2].SetResult();
            PumpUntil(() => third.IsCompleted);
        });
    }

    [Fact]
    public void FailingPass_FaultsItsCallers_AndQueueKeepsWorking()
    {
        RunSta(() =>
        {
            var calls = 0;
            var queue = new SpeakerListReloadQueue(() =>
            {
                calls++;
                return calls == 1 ? Task.FromException(new InvalidOperationException("boom")) : Task.CompletedTask;
            });

            var bad = queue.RequestAsync(force: true);
            PumpUntil(() => bad.IsCompleted);
            Assert.True(bad.IsFaulted);
            Assert.False(queue.IsRunning);

            var good = queue.RequestAsync(force: true);
            PumpUntil(() => good.IsCompleted);
            Assert.True(good.IsCompletedSuccessfully);
            Assert.Equal(2, calls);
        });
    }

    [Fact]
    public void ClickGuard_IgnoresClicksWhileBusy_AndDuringDebounceWindow()
    {
        var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        var guard = new RefreshVolumesClickGuard(TimeSpan.FromMilliseconds(750), () => now);

        Assert.True(guard.TryEnter());
        Assert.True(guard.IsBusy);
        Assert.False(guard.TryEnter()); // second click while running
        Assert.False(guard.TryEnter());

        guard.Exit();
        Assert.False(guard.IsBusy);
        now = now.AddMilliseconds(300);
        Assert.False(guard.TryEnter()); // inside debounce window
        now = now.AddMilliseconds(449);
        Assert.False(guard.TryEnter());
        now = now.AddMilliseconds(1);
        Assert.True(guard.TryEnter()); // 750 ms after completion
        guard.Exit();
    }

    [Fact]
    public void Renderer_ReplacesRowsInsteadOfAppending()
    {
        RunSta(() =>
        {
            var panel = new StackPanel();
            SpeakerRowsRenderer.Replace(panel, Rooms.Select(r => (UIElement)new Border { Tag = r }));
            SpeakerRowsRenderer.Replace(panel, Rooms.Select(r => (UIElement)new Border { Tag = r }));
            Assert.Equal(Rooms, RowNames(panel));
        });
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "HotSonos.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    [Fact]
    public void MainWindow_ReloadNeverClearsBeforeAnAwait_AndButtonShowsWorkingState()
    {
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "src", "HotSonos.App", "MainWindow.xaml.cs"));

        var core = Between(src, "private async Task ReloadSpeakerVolumesCoreAsync()", "private readonly RefreshVolumesClickGuard");
        Assert.DoesNotContain("SpeakersPanel.Children.Clear()", core);
        Assert.DoesNotContain("SpeakersPanel.Children.Add(", core);
        Assert.Contains("SpeakerRowsRenderer.Replace(SpeakersPanel, rows);", core);

        var click = Between(src, "private async void RefreshVolumesButton_Click", "private void SetRefreshVolumesBusy");
        Assert.Contains("if (!_refreshVolumesClicks.TryEnter())", click);
        Assert.Contains("SetRefreshVolumesBusy(true);", click);
        var fin = click[click.IndexOf("finally", StringComparison.Ordinal)..];
        Assert.Contains("SetRefreshVolumesBusy(false);", fin);
        Assert.Contains("_refreshVolumesClicks.Exit();", fin);

        var busy = Between(src, "private void SetRefreshVolumesBusy(bool busy)", "Shared name-column width");
        Assert.Contains("RefreshVolumesButton.IsEnabled = !busy;", busy);
        Assert.Contains("\"Refreshing\\u2026\"", busy.Replace("Refreshing\u2026", "Refreshing\\u2026"));
    }

    private static string Between(string s, string start, string end)
    {
        var i = s.IndexOf(start, StringComparison.Ordinal);
        Assert.True(i >= 0, $"missing {start}");
        var j = s.IndexOf(end, i + start.Length, StringComparison.Ordinal);
        Assert.True(j > i, $"missing {end}");
        return s[i..j];
    }

    /// <summary>Runs the dispatcher until the condition holds (continuations are posted to this STA thread).</summary>
    private static void PumpUntil(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!done())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Dispatcher pump timed out.");
            var frame = new System.Windows.Threading.DispatcherFrame();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            Thread.Sleep(1);
        }
    }
}
