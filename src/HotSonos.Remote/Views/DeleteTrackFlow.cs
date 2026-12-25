using HotSonos.Remote.Protocol;

namespace HotSonos.Remote.Views;

/// <summary>
/// Phone Delete track: preview the files, two confirmations on the shell page (as the PC asks twice),
/// then delete the previewed path. Returns the result text, or null when cancelled.
/// </summary>
static class DeleteTrackFlow
{
    public static async Task<string?> RunAsync(
        Page caller,
        Func<Task<RemoteCall<RemoteDeletePreviewResponse>>> preview,
        Func<string, Task<RemoteCall<RemoteDeleteResponse>>> delete,
        bool playing)
    {
        var listed = await preview().ConfigureAwait(true);
        if (listed.Kind != RemoteCallKind.Ok || listed.Value is null)
            return listed.Value?.Message ?? PairingPrompt.Miss(listed, "Could not check the track.");

        var target = listed.Value;
        if (!target.CanDelete || string.IsNullOrWhiteSpace(target.Path))
            return target.Message ?? DeleteTrackCopy.NotLibraryTrack;

        var first = playing ? DeleteTrackCopy.ConfirmPlaying(target) : DeleteTrackCopy.ConfirmLibrary(target);
        if (!await Dialogs.Confirm(caller, DeleteTrackCopy.ConfirmTitle, first).ConfigureAwait(true))
            return null;
        if (!await Dialogs.Confirm(caller, DeleteTrackCopy.FinalTitle, DeleteTrackCopy.Final(target)).ConfigureAwait(true))
            return null;

        var result = await delete(target.Path!).ConfigureAwait(true);
        if (result.Kind == RemoteCallKind.Ok && result.Value is { } value)
            return value.Ok || value.SonosDeleted ? value.Message ?? "Deleted." : value.Error ?? value.Message ?? "Delete failed.";
        return result.Value?.Error ?? PairingPrompt.Miss(result, "Delete failed.");
    }
}