using System.Windows.Input;
using HotSonos.App.Models;

namespace HotSonos.App.Services;

/// <summary>One assignable global-hotkey slot: a stable id, a human-readable label, and its chord.</summary>
public readonly record struct HotkeySlot(string Id, string Label, HotkeyConfig Hotkey);

/// <summary>A pair of slots that share the same chord.</summary>
public readonly record struct HotkeyDuplicate(HotkeySlot First, HotkeySlot Second);

/// <summary>
/// Pure duplicate detection across every global-hotkey slot. Two slots conflict when both are
/// assigned and resolve to the same virtual key with the same modifiers. Unset or unparseable
/// keys never conflict.
/// </summary>
public static class HotkeyDuplicateChecker
{
    /// <summary>Virtual-key code for the stored key name, case-insensitive; 0 when unset or unparseable.</summary>
    public static uint VirtualKeyOf(HotkeyConfig? hotkey) =>
        hotkey is { IsSet: true } && Enum.TryParse<Key>(hotkey.Key.Trim(), ignoreCase: true, out var k)
            ? (uint)KeyInterop.VirtualKeyFromKey(k)
            : 0u;

    public static bool IsAssigned(HotkeyConfig? hotkey) => VirtualKeyOf(hotkey) != 0;

    public static bool SameChord(HotkeyConfig? a, HotkeyConfig? b) =>
        IsAssigned(a) && IsAssigned(b) && VirtualKeyOf(a) == VirtualKeyOf(b) && a!.Modifiers == b!.Modifiers;

    /// <summary>
    /// Label of another slot that already uses <paramref name="candidate"/>, or null when there is
    /// no conflict. The slot being edited (<paramref name="slotId"/>) never conflicts with itself.
    /// </summary>
    public static string? FindConflict(IEnumerable<HotkeySlot> slots, string? slotId, HotkeyConfig candidate)
    {
        if (!IsAssigned(candidate))
            return null;

        foreach (var slot in slots)
        {
            if (slotId is not null && string.Equals(slot.Id, slotId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (SameChord(slot.Hotkey, candidate))
                return slot.Label;
        }

        return null;
    }

    /// <summary>Every pair of distinct slots that share a chord.</summary>
    public static IReadOnlyList<HotkeyDuplicate> FindDuplicates(IEnumerable<HotkeySlot> slots)
    {
        var assigned = slots.Where(s => IsAssigned(s.Hotkey)).ToList();
        var pairs = new List<HotkeyDuplicate>();
        for (var i = 0; i < assigned.Count; i++)
        {
            for (var j = i + 1; j < assigned.Count; j++)
            {
                if (!string.Equals(assigned[i].Id, assigned[j].Id, StringComparison.OrdinalIgnoreCase)
                    && SameChord(assigned[i].Hotkey, assigned[j].Hotkey))
                {
                    pairs.Add(new HotkeyDuplicate(assigned[i], assigned[j]));
                }
            }
        }

        return pairs;
    }

    /// <summary>Short notice for a rejected capture, e.g. "Ctrl + Alt + N is already assigned to Next track."</summary>
    public static string CaptureMessage(HotkeyConfig candidate, string otherLabel) =>
        $"{candidate} is already assigned to {otherLabel}.";

    /// <summary>Short notice for a blocked save, naming every conflicting pair.</summary>
    public static string SaveMessage(IReadOnlyList<HotkeyDuplicate> duplicates) =>
        "Not saved. " + string.Join(" ", duplicates.Select(d =>
            $"{d.First.Hotkey} is assigned to both {d.First.Label} and {d.Second.Label}."));
}

/// <summary>Builds the full list of hotkey slots held in <see cref="AppSettings"/>.</summary>
public static class HotkeySlots
{
    public static List<HotkeySlot> FromSettings(AppSettings settings)
    {
        var s = settings.EnsureShape();
        var slots = new List<HotkeySlot>
        {
            new("shuffle", "Shuffle library", s.ShuffleLibrary),
            new("freshStart", "Restart fresh", s.FreshStart),
            new("playPause", "Play / Pause", s.PlayPause),
            new("next", "Next track", s.Next),
            new("previous", "Previous track", s.Previous),
            new("volumeUp", "Volume up", s.VolumeUp),
            new("volumeDown", "Volume down", s.VolumeDown),
            new("mute", "Mute", s.Mute),
            new("levelVolumes", "Level volumes", s.LevelVolumes),
            new("quickTag", "Quick tag", s.QuickTag),
            new("quickPlay", "Quick play", s.QuickPlay),
            new("failureDiagnostic", "Failure diagnostic", s.FailureDiagnostic),
            new("cycleLayouts", "Cycle layouts", s.CycleLayouts),
            new("deleteTrack", "Delete playing track", s.DeleteTrack),
        };

        for (var i = 0; i < s.FavoriteSlots.Count; i++)
            slots.Add(new HotkeySlot($"fav:{i}", $"Slot {i + 1}", s.FavoriteSlots[i].Hotkey ?? new HotkeyConfig()));

        foreach (var (id, hotkey) in s.LayoutHotkeys)
        {
            var layout = s.SpeakerLayouts.FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase));
            var name = string.IsNullOrWhiteSpace(layout?.Name) ? id : layout!.Name;
            slots.Add(new HotkeySlot(LayoutSlotId(id), $"Layout: {name}", hotkey ?? new HotkeyConfig()));
        }

        return slots;
    }

    public static string LayoutSlotId(string layoutId) => "layout:" + layoutId;
}
