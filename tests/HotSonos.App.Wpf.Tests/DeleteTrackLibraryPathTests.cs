using System.IO;
using System.Text.Json;
using System.Xml.Linq;
using HotSonos.App.Library;
using HotSonos.App.Models;
using HotSonos.App.Services;

namespace HotSonos.App.Wpf.Tests;

/// <summary>
/// Delete track resolves the playing library URI straight to its file when the cache has no row,
/// deletes only the library file when no master mapping covers that root, and deletes the master
/// twin too when a mapping exists. Plus the Delete playing track hotkey (unassigned by default).
/// </summary>
public class DeleteTrackLibraryPathTests : IDisposable
{
    private readonly string _dir = ToUncShare(Path.Combine(Path.GetTempPath(), "HotSonosDeleteTests", Guid.NewGuid().ToString("n")));

    public DeleteTrackLibraryPathTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* ignore */ }
    }

    private string MakeFile(params string[] parts)
    {
        var path = Path.Combine(new[] { _dir }.Concat(parts).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    private LibraryService Service(AppSettings settings) =>
        new(() => settings, databasePath: Path.Combine(_dir, "library-" + Guid.NewGuid().ToString("n") + ".db"));

    /// <summary>Local temp path → UNC via the localhost admin share, since library roots are UNC paths.</summary>
    private static string ToUncShare(string local)
    {
        var full = Path.GetFullPath(local);
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return full;
        return @"\\localhost\" + full[0] + "$" + full[2..];
    }

    private static string ToCifs(string unc)
    {
        Assert.True(SonosPath.TryToCifsUri(unc, out var uri));
        return uri;
    }

    [Theory]
    [InlineData("Bradley The Brown Nosed Reindeer.mp3")]
    [InlineData("Rock & Roll (Live) - 100% Fun!.mp3")]
    [InlineData("Björk + Sigur #1.flac")]
    public void Resolve_FallsBackToUncPath_WhenTrackIsNotInCache(string fileName)
    {
        var lib = Path.Combine(_dir, "Seasonal", "Christmas");
        var file = MakeFile("Seasonal", "Christmas", "Comedy", fileName);
        var settings = new AppSettings { SonosLibraryRoots = [lib] }.EnsureShape();
        using var svc = Service(settings);

        var uri = ToCifs(file);
        Assert.Contains("%20", uri);
        Assert.Null(svc.FindBySonosUri(uri));

        var resolved = svc.ResolvePlayingLibraryTrack(uri);
        Assert.NotNull(resolved);
        Assert.Equal(Path.GetFullPath(file), resolved!.Path, ignoreCase: true);

        // Query suffix and smb schemes resolve the same way.
        Assert.Equal(resolved.Path, svc.ResolvePlayingLibraryTrack(uri + "?sid=1")!.Path, ignoreCase: true);
        var smb = "x-file-smb://" + uri["x-file-cifs://".Length..];
        Assert.Equal(resolved.Path, svc.ResolvePlayingLibraryTrack(smb)!.Path, ignoreCase: true);
    }

    [Fact]
    public void Resolve_ReturnsNull_WhenFileMissingOrOutsideLibraryRoots()
    {
        var lib = Path.Combine(_dir, "Lib");
        Directory.CreateDirectory(lib);
        var outside = MakeFile("Other", "song.mp3");
        var settings = new AppSettings { SonosLibraryRoots = [lib] }.EnsureShape();
        using var svc = Service(settings);

        Assert.Null(svc.ResolvePlayingLibraryTrack(ToCifs(outside)));
        Assert.Null(svc.ResolvePlayingLibraryTrack(ToCifs(Path.Combine(lib, "missing.mp3"))));
        Assert.Null(svc.ResolvePlayingLibraryTrack("x-sonos-spotify:spotify%3atrack%3aabc"));
    }

    [Fact]
    public void Delete_WithNoMasterMapping_DeletesOnlyTheLibraryFile()
    {
        var lib = Path.Combine(_dir, "Seasonal", "Christmas");
        var file = MakeFile("Seasonal", "Christmas", "Comedy", "Bradley The Brown Nosed Reindeer.mp3");
        // A master archive exists and is mapped to a different Sonos root, with a same-named twin.
        var sonosRoot = Path.Combine(_dir, "Sonos");
        Directory.CreateDirectory(sonosRoot);
        var twin = MakeFile("Master", "Bradley The Brown Nosed Reindeer.mp3");
        var settings = new AppSettings
        {
            SonosLibraryRoots = [lib, sonosRoot],
            MasterLibraryMappings = [new MasterLibraryMapping { SonosPath = sonosRoot, MasterRoot = Path.Combine(_dir, "Master") }],
        }.EnsureShape();
        using var svc = Service(settings);

        var resolved = svc.ResolvePlayingLibraryTrack(ToCifs(file));
        Assert.NotNull(resolved);
        var result = svc.DeleteTrack(resolved!.Path, deleteMaster: true);

        Assert.True(result.Ok, result.Message);
        Assert.True(result.SonosDeleted);
        Assert.False(result.MasterDeleted);
        Assert.False(File.Exists(file));
        Assert.True(File.Exists(twin));
    }

    [Fact]
    public void Delete_AcceptsLibraryUri_AndRemovesCacheRowWhenPresent()
    {
        var lib = Path.Combine(_dir, "Lib");
        var file = MakeFile("Lib", "A B.mp3");
        var settings = new AppSettings { SonosLibraryRoots = [lib] }.EnsureShape();
        using var svc = Service(settings);

        var result = svc.DeleteTrack(ToCifs(file), deleteMaster: true);
        Assert.True(result.Ok, result.Message);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Delete_WithMasterMapping_DeletesLibraryAndMasterTwin()
    {
        var lib = Path.Combine(_dir, "Sonos");
        var file = MakeFile("Sonos", "Artist", "Song One.flac");
        var twin = MakeFile("Master", "Artist", "Song One.flac");
        var settings = new AppSettings
        {
            SonosLibraryRoots = [lib],
            MasterLibraryMappings = [new MasterLibraryMapping { SonosPath = lib, MasterRoot = Path.Combine(_dir, "Master") }],
        }.EnsureShape();
        using var svc = Service(settings);

        var resolved = svc.ResolvePlayingLibraryTrack(ToCifs(file));
        Assert.NotNull(resolved);
        var result = svc.DeleteTrack(resolved!.Path, deleteMaster: true);

        Assert.True(result.Ok, result.Message);
        Assert.True(result.SonosDeleted);
        Assert.True(result.MasterDeleted, result.Message);
        Assert.False(File.Exists(file));
        Assert.False(File.Exists(twin));
    }

    [Fact]
    public void DeleteTrackHotkey_IsUnassignedByDefault_AndRoundTrips()
    {
        Assert.False(new AppSettings().DeleteTrack.IsSet);
        Assert.False(AppSettings.CreateDefault().EnsureShape().DeleteTrack.IsSet);
        Assert.False(new AppSettings().EnsureShape().HotkeyFor(HotsonosAction.DeleteTrack).IsSet);

        var s = new AppSettings { DeleteTrack = new HotkeyConfig { Control = true, Alt = true, Key = "Delete" } };
        var json = JsonSerializer.Serialize(s);
        var back = JsonSerializer.Deserialize<AppSettings>(json)!.EnsureShape();
        var hk = back.HotkeyFor(HotsonosAction.DeleteTrack);
        Assert.True(hk.IsSet);
        Assert.Equal("Delete", hk.Key);
        Assert.True(hk.Control && hk.Alt);

        // Clearing stays cleared after EnsureShape (no reseed).
        back.DeleteTrack = new HotkeyConfig();
        Assert.False(back.EnsureShape().DeleteTrack.IsSet);
    }

    [Fact]
    public void DeleteTrackHotkey_IsInDuplicateChecker()
    {
        var s = new AppSettings().EnsureShape();
        s.DeleteTrack = new HotkeyConfig { Control = true, Alt = true, Key = "F11" };
        s.Next = new HotkeyConfig { Control = true, Alt = true, Key = "F11" };
        var dups = HotkeyDuplicateChecker.FindDuplicates(HotkeySlots.FromSettings(s));
        Assert.Contains(dups, d => d.First.Id == "deleteTrack" || d.Second.Id == "deleteTrack");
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
    public void DeleteTrackHotkey_IsWiredInHotkeysTabAndDispatch()
    {
        var root = RepoRoot();
        var x = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        var doc = XDocument.Load(Path.Combine(root, "src", "HotSonos.App", "MainWindow.xaml"));
        var box = doc.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "DeleteTrackHotkeyBox");
        var grid = box.Parent!;
        var prev = grid.Elements().Single(e => (string?)e.Attribute(x + "Name") == "PreviousHotkeyBox");
        Assert.Equal(int.Parse((string)prev.Attribute("Grid.Row")!) + 1, int.Parse((string)box.Attribute("Grid.Row")!));
        Assert.Contains(grid.Elements(), e => (string?)e.Attribute("Tag") == "DeleteTrack");

        var mw = File.ReadAllText(Path.Combine(root, "src", "HotSonos.App", "MainWindow.xaml.cs"));
        Assert.Contains("_settings.DeleteTrack = _deleteTrack;", mw);
        Assert.Contains("new(\"deleteTrack\", \"Delete playing track\", _deleteTrack)", mw);
        Assert.Contains("ResolvePlayingLibraryTrack(np.TrackUri)", mw);

        var app = File.ReadAllText(Path.Combine(root, "src", "HotSonos.App", "App.xaml.cs"));
        Assert.Contains("HotsonosAction.DeleteTrack", app);
        Assert.Contains("DeletePlayingTrackAsync(fromHotkey: true)", app);
    }
}
