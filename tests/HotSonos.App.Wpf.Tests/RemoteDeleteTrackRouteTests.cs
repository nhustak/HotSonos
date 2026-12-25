using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using HotSonos.Activity;
using HotSonos.App.Library;
using HotSonos.App.Mcp;
using HotSonos.App.Models;
using HotSonos.App.Remote;
using HotSonos.App.Services;
using HotSonos.Core.Models;
using HotSonos.Remote.Protocol;

namespace HotSonos.App.Wpf.Tests;

/// <summary>
/// Phone Delete track routes: preview lists the library file (and master twin only when mapped),
/// delete uses the same core rules as PC Delete track. Temp folders only; never Nick's music.
/// </summary>
public class RemoteDeleteTrackRouteTests : IDisposable
{
    private readonly string _dir = ToUncShare(Path.Combine(Path.GetTempPath(), "HotSonosRemoteDelete", Guid.NewGuid().ToString("n")));
    private readonly bool _poll = SonosManager.UseNowPlayingPoll;
    private HotSonosRemoteHost? _host;
    private LibraryService? _library;

    public RemoteDeleteTrackRouteTests()
    {
        Directory.CreateDirectory(_dir);
        SonosManager.UseNowPlayingPoll = false;
    }

    public void Dispose()
    {
        SonosManager.UseNowPlayingPoll = _poll;
        if (_host is not null)
            _host.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _library?.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { /* ignore */ }
    }

    private string MakeFile(params string[] parts)
    {
        var path = Path.Combine(new[] { _dir }.Concat(parts).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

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

    private sealed class Rig
    {
        public required int Port { get; init; }
        public required List<HotsonosAction> Actions { get; init; }
        public NowPlaying? Now { get; set; }
    }

    private async Task<Rig> StartAsync(AppSettings settings, NowPlaying? now)
    {
        settings.RemotePin = "123456";
        settings.EnsureShape();
        _library = new LibraryService(() => settings, databasePath: Path.Combine(_dir, "library-" + Guid.NewGuid().ToString("n") + ".db"));
        var rig = new Rig { Port = FreeTcpPort(), Actions = [], Now = now };
        var sonos = new SonosManager(
            () => settings,
            new PlayHistoryStore(() => 14, Path.Combine(_dir, "play-history.json")),
            new PlayEventLog(Path.Combine(_dir, "play-events.jsonl")),
            new HeardOutsideLibraryLog(Path.Combine(_dir, "heard.json"), Path.Combine(_dir, "play-events.jsonl")),
            new TopologyEventLog(Path.Combine(_dir, "topology-events.jsonl")),
            new ShuffleQueueStateStore(Path.Combine(_dir, "shuffle-queue-state.json")),
            ActivityLog.Empty());
        var state = new HotSonosMcpState
        {
            Sonos = sonos,
            Settings = () => settings,
            Library = _library,
            GetLastNowPlaying = () => rig.Now,
            ExecuteActionAsync = action =>
            {
                rig.Actions.Add(action);
                return Task.FromResult<string?>(null);
            },
        };
        _host = new HotSonosRemoteHost();
        await _host.StartAsync(
            state,
            new RemoteHooks
            {
                IsBusy = () => false,
                Version = () => "test",
                SetLogicalVolumeAsync = (_, _) => Task.FromResult(0),
                SampleVolumeAsync = _ => Task.FromResult<(int? Volume, bool? Muted)>((null, null)),
            },
            "127.0.0.1",
            rig.Port);
        return rig;
    }

    private static async Task<(HttpStatusCode Status, JsonDocument Doc)> SendAsync(int port, HttpMethod method, string path, string? pin, string? json = null)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var attempt = 0;
        while (true)
        {
            try
            {
                using var request = new HttpRequestMessage(method, $"http://127.0.0.1:{port}{path}");
                if (pin is not null)
                    request.Headers.TryAddWithoutValidation(RemoteApi.PinHeader, pin);
                if (json is not null)
                    request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                using var response = await http.SendAsync(request);
                var body = await response.Content.ReadAsStringAsync();
                return (response.StatusCode, JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body));
            }
            catch (HttpRequestException) when (attempt++ < 30)
            {
                await Task.Delay(100);
            }
        }
    }

    private static string Body(string path) => JsonSerializer.Serialize(new { path });

    static int FreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public async Task PlayingPreview_SingleCopyLibraryPath_NoMasterTwin()
    {
        var lib = Path.Combine(_dir, "Seasonal", "Christmas");
        var file = MakeFile("Seasonal", "Christmas", "Comedy", "Bradley The Brown Nosed Reindeer.mp3");
        var sonosRoot = Path.Combine(_dir, "Sonos");
        Directory.CreateDirectory(sonosRoot);
        var twin = MakeFile("Master", "Bradley The Brown Nosed Reindeer.mp3");
        var settings = new AppSettings
        {
            SonosLibraryRoots = [lib, sonosRoot],
            MasterLibraryMappings = [new MasterLibraryMapping { SonosPath = sonosRoot, MasterRoot = Path.Combine(_dir, "Master") }],
        };
        var rig = await StartAsync(settings, new NowPlaying { Title = "Bradley", Artist = "Someone", TrackUri = ToCifs(file) });

        var (status, doc) = await SendAsync(rig.Port, HttpMethod.Get, "/api/now/delete", "123456");
        Assert.Equal(HttpStatusCode.OK, status);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("canDelete").GetBoolean());
        Assert.Equal(Path.GetFullPath(file), root.GetProperty("path").GetString(), ignoreCase: true);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("masterPath").ValueKind);
        Assert.Equal("Bradley", root.GetProperty("title").GetString());
        Assert.True(File.Exists(file));
        Assert.True(File.Exists(twin));
        Assert.Empty(rig.Actions);
    }

    [Fact]
    public async Task PlayingDelete_SingleCopy_SkipsThenDeletesOnlyLibraryFile()
    {
        var lib = Path.Combine(_dir, "Seasonal", "Christmas");
        var file = MakeFile("Seasonal", "Christmas", "Comedy", "Reindeer.mp3");
        var sonosRoot = Path.Combine(_dir, "Sonos");
        Directory.CreateDirectory(sonosRoot);
        var twin = MakeFile("Master", "Reindeer.mp3");
        var settings = new AppSettings
        {
            SonosLibraryRoots = [lib, sonosRoot],
            MasterLibraryMappings = [new MasterLibraryMapping { SonosPath = sonosRoot, MasterRoot = Path.Combine(_dir, "Master") }],
        };
        var rig = await StartAsync(settings, new NowPlaying { Title = "Reindeer", TrackUri = ToCifs(file) });

        var (_, preview) = await SendAsync(rig.Port, HttpMethod.Get, "/api/now/delete", "123456");
        var path = preview.RootElement.GetProperty("path").GetString()!;
        var (status, doc) = await SendAsync(rig.Port, HttpMethod.Post, "/api/now/delete", "123456", Body(path));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), doc.RootElement.ToString());
        Assert.True(doc.RootElement.GetProperty("sonosDeleted").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("masterDeleted").GetBoolean());
        Assert.False(File.Exists(file));
        Assert.True(File.Exists(twin));
        Assert.Equal([HotsonosAction.Next], rig.Actions);
    }

    [Fact]
    public async Task PlayingDelete_MappedMasterTwin_DeletesBoth()
    {
        var lib = Path.Combine(_dir, "Sonos");
        var file = MakeFile("Sonos", "Artist", "Song One.flac");
        var twin = MakeFile("Master", "Artist", "Song One.flac");
        var settings = new AppSettings
        {
            SonosLibraryRoots = [lib],
            MasterLibraryMappings = [new MasterLibraryMapping { SonosPath = lib, MasterRoot = Path.Combine(_dir, "Master") }],
        };
        var rig = await StartAsync(settings, new NowPlaying { Title = "Song One", TrackUri = ToCifs(file) });

        var (_, preview) = await SendAsync(rig.Port, HttpMethod.Get, "/api/now/delete", "123456");
        var master = preview.RootElement.GetProperty("masterPath").GetString();
        Assert.Equal(Path.GetFullPath(twin), master, ignoreCase: true);
        var path = preview.RootElement.GetProperty("path").GetString()!;

        var (_, doc) = await SendAsync(rig.Port, HttpMethod.Post, "/api/now/delete", "123456", Body(path));
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), doc.RootElement.ToString());
        Assert.True(doc.RootElement.GetProperty("masterDeleted").GetBoolean(), doc.RootElement.ToString());
        Assert.False(File.Exists(file));
        Assert.False(File.Exists(twin));
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("nothing")]
    [InlineData("outside")]
    public async Task PlayingPreview_And_Delete_RejectNonLibraryTrack(string kind)
    {
        var lib = Path.Combine(_dir, "Lib");
        Directory.CreateDirectory(lib);
        var outside = MakeFile("Other", "song.mp3");
        NowPlaying? now = kind switch
        {
            "spotify" => new NowPlaying { Title = "Stream", TrackUri = "x-sonos-spotify:spotify%3atrack%3aabc" },
            "outside" => new NowPlaying { Title = "Outside", TrackUri = ToCifs(outside) },
            _ => null,
        };
        var rig = await StartAsync(new AppSettings { SonosLibraryRoots = [lib] }, now);

        var (_, preview) = await SendAsync(rig.Port, HttpMethod.Get, "/api/now/delete", "123456");
        Assert.False(preview.RootElement.GetProperty("canDelete").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(preview.RootElement.GetProperty("message").GetString()));

        var (_, del) = await SendAsync(rig.Port, HttpMethod.Post, "/api/now/delete", "123456", Body(outside));
        Assert.False(del.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(File.Exists(outside));
        Assert.Empty(rig.Actions);
    }

    [Fact]
    public async Task PlayingDelete_RefusesWhenPlayingTrackChangedSincePreview()
    {
        var lib = Path.Combine(_dir, "Lib");
        var first = MakeFile("Lib", "First.mp3");
        var second = MakeFile("Lib", "Second.mp3");
        var rig = await StartAsync(new AppSettings { SonosLibraryRoots = [lib] }, new NowPlaying { Title = "First", TrackUri = ToCifs(first) });

        var (_, preview) = await SendAsync(rig.Port, HttpMethod.Get, "/api/now/delete", "123456");
        var path = preview.RootElement.GetProperty("path").GetString()!;
        rig.Now = new NowPlaying { Title = "Second", TrackUri = ToCifs(second) };

        var (_, del) = await SendAsync(rig.Port, HttpMethod.Post, "/api/now/delete", "123456", Body(path));
        Assert.False(del.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(DeleteTrackCopy.TrackChanged, del.RootElement.GetProperty("error").GetString());
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.Empty(rig.Actions);
    }

    [Fact]
    public async Task LibraryPreview_And_Delete_SingleCopy()
    {
        var lib = Path.Combine(_dir, "Lib");
        var file = MakeFile("Lib", "Row Song.mp3");
        var rig = await StartAsync(new AppSettings { SonosLibraryRoots = [lib] }, null);

        var (_, preview) = await SendAsync(rig.Port, HttpMethod.Get, "/api/library/delete?path=" + Uri.EscapeDataString(file), "123456");
        Assert.True(preview.RootElement.GetProperty("canDelete").GetBoolean(), preview.RootElement.ToString());
        Assert.Equal(JsonValueKind.Null, preview.RootElement.GetProperty("masterPath").ValueKind);
        Assert.Equal("Row Song.mp3", preview.RootElement.GetProperty("title").GetString());

        var (_, del) = await SendAsync(rig.Port, HttpMethod.Post, "/api/library/delete", "123456", Body(file));
        Assert.True(del.RootElement.GetProperty("ok").GetBoolean(), del.RootElement.ToString());
        Assert.False(File.Exists(file));
        Assert.Empty(rig.Actions);
    }

    [Fact]
    public async Task LibraryDelete_MappedMasterTwin_DeletesBoth()
    {
        var lib = Path.Combine(_dir, "Sonos");
        var file = MakeFile("Sonos", "Artist", "Row Two.flac");
        var twin = MakeFile("Master", "Artist", "Row Two.flac");
        var settings = new AppSettings
        {
            SonosLibraryRoots = [lib],
            MasterLibraryMappings = [new MasterLibraryMapping { SonosPath = lib, MasterRoot = Path.Combine(_dir, "Master") }],
        };
        var rig = await StartAsync(settings, null);

        var (_, preview) = await SendAsync(rig.Port, HttpMethod.Get, "/api/library/delete?path=" + Uri.EscapeDataString(file), "123456");
        Assert.Equal(Path.GetFullPath(twin), preview.RootElement.GetProperty("masterPath").GetString(), ignoreCase: true);

        var (_, del) = await SendAsync(rig.Port, HttpMethod.Post, "/api/library/delete", "123456", Body(file));
        Assert.True(del.RootElement.GetProperty("masterDeleted").GetBoolean(), del.RootElement.ToString());
        Assert.False(File.Exists(file));
        Assert.False(File.Exists(twin));
    }

    [Fact]
    public async Task LibraryPreview_And_Delete_RejectPathOutsideLibraryRoots()
    {
        var lib = Path.Combine(_dir, "Lib");
        Directory.CreateDirectory(lib);
        var outside = MakeFile("Other", "keep.mp3");
        var rig = await StartAsync(new AppSettings { SonosLibraryRoots = [lib] }, null);

        var (_, preview) = await SendAsync(rig.Port, HttpMethod.Get, "/api/library/delete?path=" + Uri.EscapeDataString(outside), "123456");
        Assert.False(preview.RootElement.GetProperty("canDelete").GetBoolean());

        var (_, del) = await SendAsync(rig.Port, HttpMethod.Post, "/api/library/delete", "123456", Body(outside));
        Assert.False(del.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public async Task DeleteRoutes_RequirePin()
    {
        var lib = Path.Combine(_dir, "Lib");
        var file = MakeFile("Lib", "Pinned.mp3");
        var rig = await StartAsync(new AppSettings { SonosLibraryRoots = [lib] }, new NowPlaying { Title = "Pinned", TrackUri = ToCifs(file) });

        foreach (var (method, path, json) in new (HttpMethod, string, string?)[]
        {
            (HttpMethod.Get, "/api/now/delete", null),
            (HttpMethod.Post, "/api/now/delete", Body(file)),
            (HttpMethod.Get, "/api/library/delete?path=" + Uri.EscapeDataString(file), null),
            (HttpMethod.Post, "/api/library/delete", Body(file)),
        })
        {
            var (status, _) = await SendAsync(rig.Port, method, path, pin: null, json);
            Assert.Equal(HttpStatusCode.Unauthorized, status);
            var (wrong, _) = await SendAsync(rig.Port, method, path, pin: "000000", json);
            Assert.Equal(HttpStatusCode.Unauthorized, wrong);
        }

        Assert.True(File.Exists(file));
        Assert.Empty(rig.Actions);
    }
}
