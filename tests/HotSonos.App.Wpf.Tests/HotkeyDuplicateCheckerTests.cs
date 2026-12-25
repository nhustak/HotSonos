using System.IO;
using System.Text.Json;
using HotSonos.App.Models;
using HotSonos.App.Services;
using HotSonos.Core;

namespace HotSonos.App.Wpf.Tests;

public class HotkeyDuplicateCheckerTests
{
    private static HotkeyConfig K(string key, bool ctrl = true, bool alt = true, bool shift = false, bool win = false) =>
        new() { Control = ctrl, Alt = alt, Shift = shift, Win = win, Key = key };

    private static SpeakerLayout Layout(string id, string name) => new()
    {
        Id = id,
        Name = name,
        Rooms = [new LayoutRoom { RoomName = "Office", PrimaryUuid = "RINCON_TEST" }],
    };

    private static AppSettings Fresh()
    {
        var s = new AppSettings().EnsureShape();
        s.ShuffleLibrary = new();
        s.FreshStart = new();
        s.PlayPause = new();
        s.Next = new();
        s.Previous = new();
        s.VolumeUp = new();
        s.VolumeDown = new();
        s.Mute = new();
        s.LevelVolumes = new();
        s.QuickTag = new();
        s.QuickPlay = new();
        s.FailureDiagnostic = new();
        s.CycleLayouts = new();
        s.DeleteTrack = new();
        foreach (var slot in s.FavoriteSlots)
            slot.Hotkey = new();
        s.LayoutHotkeys.Clear();
        return s;
    }

    public static IEnumerable<object[]> StandardSlots() =>
    [
        ["shuffle", "Shuffle library"],
        ["freshStart", "Restart fresh"],
        ["playPause", "Play / Pause"],
        ["next", "Next track"],
        ["previous", "Previous track"],
        ["volumeUp", "Volume up"],
        ["volumeDown", "Volume down"],
        ["mute", "Mute"],
        ["levelVolumes", "Level volumes"],
        ["quickTag", "Quick tag"],
        ["quickPlay", "Quick play"],
        ["failureDiagnostic", "Failure diagnostic"],
        ["cycleLayouts", "Cycle layouts"],
        ["deleteTrack", "Delete playing track"],
        ["fav:0", "Slot 1"],
        ["fav:1", "Slot 2"],
        ["fav:2", "Slot 3"],
        ["fav:3", "Slot 4"],
        ["fav:4", "Slot 5"],
        ["fav:5", "Slot 6"],
    ];

    private static void Assign(AppSettings s, string id, HotkeyConfig k)
    {
        switch (id)
        {
            case "shuffle": s.ShuffleLibrary = k; break;
            case "freshStart": s.FreshStart = k; break;
            case "playPause": s.PlayPause = k; break;
            case "next": s.Next = k; break;
            case "previous": s.Previous = k; break;
            case "volumeUp": s.VolumeUp = k; break;
            case "volumeDown": s.VolumeDown = k; break;
            case "mute": s.Mute = k; break;
            case "levelVolumes": s.LevelVolumes = k; break;
            case "quickTag": s.QuickTag = k; break;
            case "quickPlay": s.QuickPlay = k; break;
            case "failureDiagnostic": s.FailureDiagnostic = k; break;
            case "cycleLayouts": s.CycleLayouts = k; break;
            case "deleteTrack": s.DeleteTrack = k; break;
            default:
                if (id.StartsWith("fav:"))
                    s.FavoriteSlots[int.Parse(id[4..])].Hotkey = k;
                else
                    throw new ArgumentException(id);
                break;
        }
    }

    [Fact]
    public void Slots_CoverEveryStandardSlotFavoriteSlotAndLayoutHotkey()
    {
        var s = Fresh();
        s.SpeakerLayouts.Add(Layout("lay1", "Theater"));
        s.LayoutHotkeys["lay1"] = K("L");
        var ids = HotkeySlots.FromSettings(s).Select(x => x.Id).ToList();
        foreach (var row in StandardSlots())
            Assert.Contains((string)row[0], ids);
        Assert.Contains("layout:lay1", ids);
        Assert.Equal(21, ids.Count);
    }

    [Theory]
    [MemberData(nameof(StandardSlots))]
    public void Conflict_DetectedAgainstEveryStandardSlot(string id, string label)
    {
        var s = Fresh();
        Assign(s, id, K("N"));
        var slots = HotkeySlots.FromSettings(s);
        Assert.Equal(label, HotkeyDuplicateChecker.FindConflict(slots, "someOtherSlot", K("N")));
        var dup = Assert.Single(HotkeyDuplicateChecker.FindDuplicates(
            slots.Append(new HotkeySlot("someOtherSlot", "Other", K("N")))));
        Assert.Equal(label, dup.First.Label);
    }

    [Fact]
    public void Conflict_DetectedAgainstLayoutHotkey_WithLayoutLabel()
    {
        var s = Fresh();
        s.SpeakerLayouts.Add(Layout("lay1", "Theater"));
        s.LayoutHotkeys["lay1"] = K("L");
        var slots = HotkeySlots.FromSettings(s);
        Assert.Equal("Layout: Theater", HotkeyDuplicateChecker.FindConflict(slots, "next", K("L")));
        Assert.Null(HotkeyDuplicateChecker.FindConflict(slots, "layout:lay1", K("L")));
    }

    [Fact]
    public void Conflict_BetweenTwoLayoutHotkeys()
    {
        var s = Fresh();
        s.SpeakerLayouts.Add(Layout("a", "Theater"));
        s.SpeakerLayouts.Add(Layout("b", "Music"));
        s.LayoutHotkeys["a"] = K("L");
        s.LayoutHotkeys["b"] = K("L");
        var dup = Assert.Single(HotkeyDuplicateChecker.FindDuplicates(HotkeySlots.FromSettings(s)));
        Assert.Equal("Layout: Theater", dup.First.Label);
        Assert.Equal("Layout: Music", dup.Second.Label);
    }

    [Fact]
    public void SameKeyOnSameAction_IsNotAConflict()
    {
        var s = Fresh();
        s.Next = K("N");
        var slots = HotkeySlots.FromSettings(s);
        Assert.Null(HotkeyDuplicateChecker.FindConflict(slots, "next", K("N")));
        Assert.Empty(HotkeyDuplicateChecker.FindDuplicates(slots));
    }

    [Fact]
    public void UnsetHotkeys_NeverConflict()
    {
        var s = Fresh();
        var slots = HotkeySlots.FromSettings(s);
        Assert.Empty(HotkeyDuplicateChecker.FindDuplicates(slots));
        Assert.Null(HotkeyDuplicateChecker.FindConflict(slots, "next", new HotkeyConfig()));
        Assert.Null(HotkeyDuplicateChecker.FindConflict(slots, "next", new HotkeyConfig { Control = true }));
    }

    [Fact]
    public void UnparseableKey_NeverConflicts()
    {
        var slots = new[]
        {
            new HotkeySlot("a", "A", new HotkeyConfig { Key = "NotAKey" }),
            new HotkeySlot("b", "B", new HotkeyConfig { Key = "NotAKey" }),
        };
        Assert.Empty(HotkeyDuplicateChecker.FindDuplicates(slots));
    }

    [Fact]
    public void DifferentModifiers_SameKey_DoNotConflict()
    {
        var s = Fresh();
        s.Next = K("N", ctrl: true, alt: false);
        var slots = HotkeySlots.FromSettings(s);
        Assert.Null(HotkeyDuplicateChecker.FindConflict(slots, "previous", K("N")));
        Assert.Null(HotkeyDuplicateChecker.FindConflict(slots, "previous", K("N", ctrl: true, alt: false, shift: true)));
        Assert.Equal("Next track", HotkeyDuplicateChecker.FindConflict(slots, "previous", K("N", ctrl: true, alt: false)));
    }

    [Fact]
    public void KeyNames_AreCaseInsensitive()
    {
        var s = Fresh();
        s.Next = K("n");
        var slots = HotkeySlots.FromSettings(s);
        Assert.Equal("Next track", HotkeyDuplicateChecker.FindConflict(slots, "previous", K("N")));
        s.Next = K("f5");
        slots = HotkeySlots.FromSettings(s);
        Assert.Equal("Next track", HotkeyDuplicateChecker.FindConflict(slots, "previous", K("F5")));
    }

    [Fact]
    public void Defaults_HaveNoDuplicates()
    {
        Assert.Empty(HotkeyDuplicateChecker.FindDuplicates(HotkeySlots.FromSettings(AppSettings.CreateDefault())));
    }

    [Fact]
    public void Messages_AreShortAndNameTheConflict()
    {
        Assert.Equal("Ctrl + Alt + N is already assigned to Next track.",
            HotkeyDuplicateChecker.CaptureMessage(K("N"), "Next track"));
        var msg = HotkeyDuplicateChecker.SaveMessage(
        [
            new HotkeyDuplicate(new HotkeySlot("next", "Next track", K("N")), new HotkeySlot("fav:0", "Slot 1", K("N"))),
        ]);
        Assert.Equal("Not saved. Ctrl + Alt + N is assigned to both Next track and Slot 1.", msg);
    }
}

public class TrayDoubleClickRemovedTests
{
    [Theory]
    [InlineData("shuffle")]
    [InlineData("control")]
    [InlineData("library")]
    public void Load_OldSettingsWithTrayDoubleClickAction_LoadsCleanly(string value)
    {
        var dir = Path.Combine(Path.GetTempPath(), "hotsonos-tray-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, $$"""{ "ActiveRoom": "Office", "TrayDoubleClickAction": "{{value}}", "Next": { "Control": true, "Alt": true, "Key": "F11" } }""");
            var loaded = new ConfigStore(path).Load();
            Assert.Equal("Office", loaded.ActiveRoom);
            Assert.Equal("F11", loaded.Next.Key);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TrayDoubleClickAction_IsRetired()
    {
        Assert.Null(typeof(AppSettings).GetProperty("TrayDoubleClickAction"));
    }

    [Fact]
    public void TrayDoubleClick_OnlyOpensMainWindow()
    {
        var app = File.ReadAllText(Path.Combine(RepoRoot(), "src", "HotSonos.App", "App.xaml.cs"));
        var start = app.IndexOf("private void OnTrayDoubleClick()", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var body = app.Substring(start, app.IndexOf("private void OnRoomChangedFromWindow", start, StringComparison.Ordinal) - start);
        Assert.Contains("ShowMainWindow()", body);
        Assert.DoesNotContain("ShuffleLibrary", body);
        Assert.DoesNotContain("ExecuteActionAsync", body);

        var xaml = File.ReadAllText(Path.Combine(RepoRoot(), "src", "HotSonos.App", "MainWindow.xaml"));
        Assert.DoesNotContain("TrayDoubleClickCombo", xaml);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "HotSonos.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
