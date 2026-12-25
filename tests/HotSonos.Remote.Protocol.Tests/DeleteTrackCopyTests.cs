using HotSonos.Remote.Protocol;

namespace HotSonos.Remote.Protocol.Tests;

public class DeleteTrackCopyTests
{
    [Fact]
    public void LibrarySheet_WithTags_EndsWithDeleteTrack()
    {
        Assert.Equal(["Play now", "Play next", "Add to queue", "Toggle tag", "Delete track"], LibraryRowActions.Sheet(tags: true));
        Assert.Equal(["Play now", "Play next", "Add to queue"], LibraryRowActions.Sheet(tags: false));
    }

    [Fact]
    public void Confirm_ListsLibraryFile_AndMasterTwinWhenPresent()
    {
        var single = new RemoteDeletePreviewResponse(true, true, @"\\\\nas\\lib\\Song.mp3", null, "Song", "Artist", null);
        var text = DeleteTrackCopy.ConfirmPlaying(single);
        Assert.StartsWith("Permanently delete the playing track from disk?", text);
        Assert.Contains("Song — Artist", text);
        Assert.Contains(@"\\\\nas\\lib\\Song.mp3", text);
        Assert.DoesNotContain("Master:", text);
        Assert.Contains("This cannot be undone.", text);
        Assert.Equal("Last chance: delete this track from disk?", DeleteTrackCopy.Final(single));

        var mapped = single with { MasterPath = @"\\\\nas\\master\\Song.flac" };
        var libText = DeleteTrackCopy.ConfirmLibrary(mapped);
        Assert.StartsWith("Permanently delete from disk?", libText);
        Assert.Contains(@"Master: \\\\nas\\master\\Song.flac", libText);
        Assert.Equal("Last chance: delete this track and its master twin from disk?", DeleteTrackCopy.Final(mapped));
    }

    [Fact]
    public void Confirm_FallsBackToFileNameFreeText_WhenNoTitle()
    {
        var preview = new RemoteDeletePreviewResponse(true, true, @"\\\\nas\\lib\\Song.mp3", null, null, null, null);
        var text = DeleteTrackCopy.ConfirmLibrary(preview);
        Assert.DoesNotContain("—", text);
        Assert.Contains("Song.mp3", text);
    }
}
