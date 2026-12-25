namespace HotSonos.Remote.Protocol;

/// <summary>
/// What deleting one library track would remove (<c>GET /api/now/delete</c>, <c>GET /api/library/delete</c>).
/// <see cref="MasterPath"/> is set only when a master mapping covers the track's root and a twin was found.
/// </summary>
public sealed record RemoteDeletePreviewResponse(
    bool Ok,
    bool CanDelete,
    string? Path,
    string? MasterPath,
    string? Title,
    string? Artist,
    string? Message);

/// <summary>Body of <c>POST /api/now/delete</c> and <c>POST /api/library/delete</c>. Path is the one the preview showed.</summary>
public sealed class RemoteDeleteBody
{
    public string? Path { get; set; }
}

/// <summary>Result of a phone delete. Same outcome text as the PC Delete track status line.</summary>
public sealed record RemoteDeleteResponse(
    bool Ok,
    string? Message,
    string? Error,
    string? Path,
    bool SonosDeleted,
    bool MasterDeleted,
    string? MasterPath);

/// <summary>Phone Delete track wording. Mirrors the PC's two confirmations, and lists the files that go.</summary>
public static class DeleteTrackCopy
{
    public const string Action = "Delete track";

    public const string ConfirmTitle = "Confirm permanent delete";

    public const string FinalTitle = "Final confirmation";

    public const string NeedsPc = "Delete track needs the PC.";

    public const string NotLibraryTrack =
        "Could not match the playing track to a library file path. Delete it from Library after a rescan.";

    public const string NothingPlaying = "Nothing is playing (or no track URI yet).";

    public const string LibraryUnavailable = "Library service not available.";

    public const string TrackChanged = "The playing track changed. Try again.";

    public static string ConfirmPlaying(RemoteDeletePreviewResponse preview) =>
        "Permanently delete the playing track from disk?" + "\n\n" + Files(preview) + "\n\nThis cannot be undone.";

    public static string ConfirmLibrary(RemoteDeletePreviewResponse preview) =>
        "Permanently delete from disk?" + "\n\n" + Files(preview) + "\n\nThis cannot be undone.";

    public static string Final(RemoteDeletePreviewResponse preview) =>
        string.IsNullOrWhiteSpace(preview.MasterPath)
            ? "Last chance: delete this track from disk?"
            : "Last chance: delete this track and its master twin from disk?";

    static string Files(RemoteDeletePreviewResponse preview)
    {
        var title = string.IsNullOrWhiteSpace(preview.Title) ? null : preview.Title!.Trim();
        var artist = string.IsNullOrWhiteSpace(preview.Artist) ? null : preview.Artist!.Trim();
        var lines = new List<string>();
        if (title is not null)
            lines.Add(artist is null ? title : title + " — " + artist);
        lines.Add(preview.Path ?? "");
        if (!string.IsNullOrWhiteSpace(preview.MasterPath))
            lines.Add("Master: " + preview.MasterPath);
        return string.Join("\n", lines);
    }
}