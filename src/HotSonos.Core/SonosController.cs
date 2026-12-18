using System.Xml.Linq;
using HotSonos.Core.Models;

namespace HotSonos.Core;

/// <summary>
/// High-level control of one Sonos group, addressed by its <b>coordinator</b> IP.
/// All transport commands (play/pause/next/previous) and favorite playback are
/// sent here. Construct a new controller when the target group/room changes.
/// </summary>
public sealed class SonosController
{
    private readonly SonosSoapClient _soap;

    /// <summary>IP of the group coordinator this controller drives.</summary>
    public string CoordinatorIp { get; }

    /// <summary>UUID of the group coordinator (needed to address its local queue).</summary>
    public string CoordinatorUuid { get; }

    public SonosController(string coordinatorIp, string coordinatorUuid, SonosSoapClient? soap = null)
    {
        CoordinatorIp = coordinatorIp;
        CoordinatorUuid = coordinatorUuid;
        _soap = soap ?? new SonosSoapClient();
    }

    /// <summary>Convenience: build a controller targeting a zone's group coordinator.</summary>
    public static SonosController ForZone(SonosZone zone, SonosSoapClient? soap = null) =>
        new(zone.CoordinatorIpAddress, zone.CoordinatorUuid, soap);

    // ---- Transport ---------------------------------------------------------

    public Task PlayAsync(CancellationToken ct = default) =>
        InvokeAvTransport("Play", ct, ("InstanceID", "0"), ("Speed", "1"));

    public Task PauseAsync(CancellationToken ct = default) =>
        InvokeAvTransport("Pause", ct, ("InstanceID", "0"));

    public Task StopAsync(CancellationToken ct = default) =>
        InvokeAvTransport("Stop", ct, ("InstanceID", "0"));

    public Task SeekToTrackAsync(int trackNumber, CancellationToken ct = default) =>
        InvokeAvTransport("Seek", ct,
            ("InstanceID", "0"),
            ("Unit", "TRACK_NR"),
            ("Target", Math.Max(1, trackNumber).ToString()));

    public Task NextAsync(CancellationToken ct = default) =>
        InvokeAvTransport("Next", ct, ("InstanceID", "0"));

    public Task PreviousAsync(CancellationToken ct = default) =>
        InvokeAvTransport("Previous", ct, ("InstanceID", "0"));

    /// <summary>Reads the coordinator's current transport state.</summary>
    public async Task<SonosTransportState> GetTransportStateAsync(CancellationToken ct = default)
    {
        var response = await _soap.InvokeAsync(
            CoordinatorIp, SonosService.AvTransport, "GetTransportInfo",
            [new("InstanceID", "0")], ct).ConfigureAwait(false);
        return SonosTransportStateParser.Parse(SonosSoapClient.ReadValue(response, "CurrentTransportState"));
    }

    /// <summary>
    /// Current track URI from <c>GetPositionInfo</c> (poll). Prefer this when
    /// recording a skip — GENA may lag or miss a track that barely started.
    /// </summary>
    public async Task<string?> GetCurrentTrackUriAsync(CancellationToken ct = default)
    {
        var response = await _soap.InvokeAsync(
            CoordinatorIp, SonosService.AvTransport, "GetPositionInfo",
            [new("InstanceID", "0")], ct).ConfigureAwait(false);
        var uri = SonosSoapClient.ReadValue(response, "TrackURI");
        return string.IsNullOrWhiteSpace(uri) ? null : uri.Trim();
    }

    /// <summary>
    /// Poll-based now-playing snapshot (no GENA). Used when event subscriptions are disabled
    /// for stability.
    /// </summary>
    public async Task<NowPlaying> GetNowPlayingSnapshotAsync(CancellationToken ct = default)
    {
        var transport = await _soap.InvokeAsync(
            CoordinatorIp, SonosService.AvTransport, "GetTransportInfo",
            [new("InstanceID", "0")], ct).ConfigureAwait(false);
        var state = SonosTransportStateParser.Parse(
            SonosSoapClient.ReadValue(transport, "CurrentTransportState"));
        var status = SonosSoapClient.ReadValue(transport, "CurrentTransportStatus");

        var pos = await _soap.InvokeAsync(
            CoordinatorIp, SonosService.AvTransport, "GetPositionInfo",
            [new("InstanceID", "0")], ct).ConfigureAwait(false);
        var uri = SonosSoapClient.ReadValue(pos, "TrackURI");
        if (!string.IsNullOrWhiteSpace(uri))
            uri = uri.Trim();
        var position = NowPlaying.ParseSonosTime(SonosSoapClient.ReadValue(pos, "RelTime"));
        var duration = NowPlaying.ParseSonosTime(SonosSoapClient.ReadValue(pos, "TrackDuration"));

        int? currentTrack = null;
        if (int.TryParse(SonosSoapClient.ReadValue(pos, "Track"), out var t) && t > 0)
            currentTrack = t;

        string? title = null;
        string? artist = null;
        string? album = null;
        string? art = null;
        var meta = SonosSoapClient.ReadValue(pos, "TrackMetaData");
        if (!string.IsNullOrWhiteSpace(meta))
        {
            // TrackMetaData is DIDL-Lite (often XML-escaped once).
            var didl = System.Net.WebUtility.HtmlDecode(meta);
            title = ExtractDidlTag(didl, "dc:title");
            artist = ExtractDidlTag(didl, "dc:creator") ?? ExtractDidlTag(didl, "upnp:artist");
            album = ExtractDidlTag(didl, "upnp:album");
            art = ExtractDidlTag(didl, "upnp:albumArtURI");
            if (!string.IsNullOrEmpty(art)
                && !art.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                art = art.StartsWith('/')
                    ? $"http://{CoordinatorIp}:1400{art}"
                    : $"http://{CoordinatorIp}:1400/{art}";
            }
        }

        if (string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(uri))
        {
            try
            {
                var path = Uri.UnescapeDataString(uri);
                title = System.IO.Path.GetFileNameWithoutExtension(path.Replace('\\', '/'));
            }
            catch { /* ignore */ }
        }

        return new NowPlaying
        {
            State = state,
            TransportStatus = status,
            TrackUri = uri,
            Title = title,
            Artist = artist,
            Album = album,
            AlbumArtUri = art,
            CurrentTrack = currentTrack,
            Position = position,
            Duration = duration,
        };
    }

    private static string? ExtractDidlTag(string xml, string tag)
    {
        try
        {
            var m = System.Text.RegularExpressions.Regex.Match(
                xml, $"<{System.Text.RegularExpressions.Regex.Escape(tag)}[^>]*>([^<]*)</{System.Text.RegularExpressions.Regex.Escape(tag)}>");
            return m.Success ? System.Net.WebUtility.HtmlDecode(m.Groups[1].Value) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Toggles play/pause based on the current state. Returns the new intended state.</summary>
    public async Task<SonosTransportState> PlayPauseAsync(CancellationToken ct = default)
    {
        var state = await GetTransportStateAsync(ct).ConfigureAwait(false);
        if (state == SonosTransportState.Playing)
        {
            await PauseAsync(ct).ConfigureAwait(false);
            return SonosTransportState.PausedPlayback;
        }

        await PlayAsync(ct).ConfigureAwait(false);
        return SonosTransportState.Playing;
    }

    // ---- Favorites ---------------------------------------------------------

    /// <summary>
    /// Lists everything the user can bind to a hotkey: Sonos Favorites ("FV:2")
    /// followed by saved Sonos Playlists ("SQ:").
    /// </summary>
    public async Task<IReadOnlyList<SonosFavorite>> GetFavoritesAsync(CancellationToken ct = default)
    {
        var favorites = await BrowseAsync("FV:2", SonosFavoriteKind.Favorite, ct).ConfigureAwait(false);
        var playlists = await BrowseAsync("SQ:", SonosFavoriteKind.Playlist, ct).ConfigureAwait(false);
        return [.. favorites, .. playlists];
    }

    private async Task<IReadOnlyList<SonosFavorite>> BrowseAsync(string objectId, SonosFavoriteKind kind, CancellationToken ct)
    {
        var favorites = new List<SonosFavorite>();
        var startingIndex = 0;

        while (true)
        {
            var response = await _soap.InvokeAsync(
                CoordinatorIp, SonosService.ContentDirectory, "Browse",
                [
                    new("ObjectID", objectId),
                    new("BrowseFlag", "BrowseDirectChildren"),
                    new("Filter", "*"),
                    new("StartingIndex", startingIndex.ToString()),
                    new("RequestedCount", "200"),
                    new("SortCriteria", ""),
                ], ct).ConfigureAwait(false);

            var didl = SonosSoapClient.ReadValue(response, "Result");
            var numberReturned = int.Parse(SonosSoapClient.ReadValue(response, "NumberReturned") ?? "0");
            var totalMatches = int.Parse(SonosSoapClient.ReadValue(response, "TotalMatches") ?? "0");

            if (!string.IsNullOrWhiteSpace(didl))
                favorites.AddRange(ParseFavorites(didl, kind));

            startingIndex += numberReturned;
            if (numberReturned == 0 || startingIndex >= totalMatches)
                break;
        }

        return favorites;
    }

    /// <summary>Plays a favorite by its (case-insensitive) title. Throws if not found.</summary>
    public async Task PlayFavoriteByNameAsync(string title, CancellationToken ct = default)
    {
        var favorites = await GetFavoritesAsync(ct).ConfigureAwait(false);
        var match = favorites.FirstOrDefault(f =>
            string.Equals(f.Title, title, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            throw new InvalidOperationException(
                $"No Sonos favorite named '{title}'. Available: {string.Join(", ", favorites.Select(f => f.Title))}");
        }

        await PlayFavoriteAsync(match, ct).ConfigureAwait(false);
    }

    /// <summary>Starts playback of a favorite or saved playlist.</summary>
    public async Task PlayFavoriteAsync(SonosFavorite favorite, CancellationToken ct = default)
    {
        if (!favorite.IsPlayable)
        {
            throw new InvalidOperationException(
                $"'{favorite.Title}' is a shortcut/container with no playable URI " +
                "(e.g. a Sonos Radio promo tile). Favorite an actual station/playlist/album in the Sonos app instead.");
        }

        if (favorite.Kind == SonosFavoriteKind.Playlist)
        {
            await PlayPlaylistAsync(favorite, ct).ConfigureAwait(false);
            return;
        }

        await _soap.InvokeAsync(
            CoordinatorIp, SonosService.AvTransport, "SetAVTransportURI",
            [
                new("InstanceID", "0"),
                new("CurrentURI", favorite.Uri),
                new("CurrentURIMetaData", favorite.Metadata),
            ], ct).ConfigureAwait(false);

        await PlayAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Plays a Spotify playlist, album, show, track, or episode on this group.
    /// A list is expanded onto the queue. SetAVTransportURI of the container
    /// itself returns UPnP 714 on this firmware.
    /// </summary>
    public async Task PlaySpotifyAsync(SpotifyItem item, int serviceType = SpotifyItem.DefaultServiceType, CancellationToken ct = default)
    {
        var playback = item.ToPlayback(serviceType);
        if (!playback.IsContainer)
        {
            await InvokeAvTransport("SetAVTransportURI", ct,
                ("InstanceID", "0"),
                ("CurrentURI", playback.Uri),
                ("CurrentURIMetaData", playback.Metadata)).ConfigureAwait(false);
            await PlayAsync(ct).ConfigureAwait(false);
            return;
        }

        await InvokeAvTransport("RemoveAllTracksFromQueue", ct, ("InstanceID", "0"));
        await InvokeAvTransport("AddURIToQueue", ct,
            ("InstanceID", "0"),
            ("EnqueuedURI", playback.Uri),
            ("EnqueuedURIMetaData", playback.Metadata),
            ("DesiredFirstTrackNumberEnqueued", "0"),
            ("EnqueueAsNext", "0")).ConfigureAwait(false);
        await InvokeAvTransport("SetAVTransportURI", ct,
            ("InstanceID", "0"),
            ("CurrentURI", $"x-rincon-queue:{CoordinatorUuid}#0"),
            ("CurrentURIMetaData", "")).ConfigureAwait(false);
        await InvokeAvTransport("SetPlayMode", ct, ("InstanceID", "0"), ("NewPlayMode", "NORMAL")).ConfigureAwait(false);
        await PlayAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Number of tracks sent per <c>AddMultipleURIsToQueue</c> call. Sonos'
    /// UPnP implementation silently truncates much larger batches, so this
    /// stays well under the commonly-cited safe limit.
    /// </summary>
    private const int EnqueueBatchSize = 16;

    /// <summary>
    /// Shuffles the local Music Library onto the group queue (client-side order).
    /// </summary>
    /// <remarks>
    /// The device's own <c>SetPlayMode SHUFFLE</c> derives its play order
    /// deterministically from the queue's content, so re-enqueuing the same
    /// "all tracks" container and flipping to SHUFFLE produces the *same*
    /// shuffled order every time. HotSonos browses <c>A:TRACKS</c>, builds a
    /// history-aware random order, enqueues a capped sample, and plays with
    /// plain NORMAL mode.
    /// </remarks>
    public Task ShuffleMusicLibraryAsync(CancellationToken ct = default) =>
        ShuffleMusicLibraryAsync(null, ct);

    public async Task<ShuffleResult> ShuffleMusicLibraryAsync(
        ShuffleOptions? options,
        CancellationToken ct = default)
    {
        options ??= new ShuffleOptions();
        var maxQueue = Math.Clamp(options.MaxQueueTracks, 20, 2000);
        var append = options.AppendToQueue;

        var tracks = (await BrowseAllTracksAsync(ct).ConfigureAwait(false)).ToList();
        if (tracks.Count == 0)
            throw new InvalidOperationException("No tracks found in the local Music Library.");

        var browsed = tracks.Count;
        var (scoped, scopeFiltered) = FilterByIncludePrefixes(tracks, options.IncludePathPrefixes);
        if (scoped.Count == 0)
        {
            throw new InvalidOperationException(
                scopeFiltered > 0
                    ? "No tracks left after applying daily library folder filter. Check Library → Daily mix folders."
                    : "No tracks found in the local Music Library.");
        }

        var excludeKeys = BuildNormalizedKeySet(options.ExcludeUris);
        var playedAt = NormalizePlayedAt(options.PlayedAtUtc);
        // Null QueuedUris = fresh shuffle. A top-up always passes a collection,
        // including an empty one, so the exhausted fallback cannot reuse waiting tracks.
        HashSet<string>? queuedKeys = options.QueuedUris is null
            ? null
            : BuildNormalizedKeySet(options.QueuedUris);
        var (ordered, excludedCount, candidateCount, slidBack) =
            BuildExclusionOrder(
                scoped,
                excludeKeys,
                playedAt,
                options.HardRecentWindow,
                maxQueue,
                options.ArtistSpread,
                queuedKeys);

        if (!append)
            await InvokeAvTransport("RemoveAllTracksFromQueue", ct, ("InstanceID", "0"));

        foreach (var batch in ordered.Chunk(EnqueueBatchSize))
        {
            await InvokeAvTransport("AddMultipleURIsToQueue", ct,
                ("InstanceID", "0"),
                ("UpdateID", "0"),
                ("NumberOfURIs", batch.Length.ToString()),
                ("EnqueuedURIs", string.Join(' ', batch.Select(t => t.Uri))),
                ("EnqueuedURIsMetaData", string.Join(' ', batch.Select(t => BuildItemMetadata(t.Item)))),
                ("ContainerURI", ""),
                ("ContainerMetaData", ""),
                ("DesiredFirstTrackNumberEnqueued", "0"),
                ("EnqueueAsNext", "0")).ConfigureAwait(false);
        }

        if (!append)
        {
            await InvokeAvTransport("SetAVTransportURI", ct,
                ("InstanceID", "0"),
                ("CurrentURI", $"x-rincon-queue:{CoordinatorUuid}#0"),
                ("CurrentURIMetaData", "")).ConfigureAwait(false);

            await InvokeAvTransport("SetPlayMode", ct, ("InstanceID", "0"), ("NewPlayMode", "NORMAL")).ConfigureAwait(false);
            await PlayAsync(ct).ConfigureAwait(false);
        }

        return new ShuffleResult
        {
            Browsed = browsed,
            Enqueued = ordered.Count,
            ExcludedCount = excludedCount,
            CandidateCount = candidateCount,
            SlidBackCount = slidBack,
            ScopeFilteredCount = scopeFiltered,
            Appended = append,
            EnqueuedUris = ordered.Select(t => t.Uri).ToList(),
        };
    }

    /// <summary>Normalize Sonos/browse URIs for history matching (decode + lower + strip scheme).</summary>
    public static string NormalizeTrackKey(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return "";
        var s = uri.Trim();
        try { s = Uri.UnescapeDataString(s); } catch { /* keep */ }
        s = s.Replace('\\', '/');
        const string prefix = "x-file-cifs://";
        if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            s = s[prefix.Length..];
        var q = s.IndexOf('?', StringComparison.Ordinal);
        if (q >= 0) s = s[..q];
        // UNC \\host\share → //host/share — strip leading slashes so keys match cifs form.
        return s.Trim().TrimStart('/').ToLowerInvariant();
    }

    /// <summary>
    /// Keep tracks whose normalized path is under any include prefix (daily folders).
    /// Empty/null prefixes = no filter.
    /// </summary>
    internal static (List<(string Uri, XElement Item)> Scoped, int FilteredOut)
        FilterByIncludePrefixes(
            List<(string Uri, XElement Item)> tracks,
            IReadOnlyCollection<string>? includePrefixes)
    {
        if (includePrefixes is null || includePrefixes.Count == 0)
            return (tracks, 0);

        var prefixes = includePrefixes
            .Select(NormalizeTrackKey)
            .Where(p => p.Length > 0)
            .Select(p => p.TrimEnd('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (prefixes.Count == 0)
            return (tracks, 0);

        var scoped = new List<(string Uri, XElement Item)>(tracks.Count);
        var filtered = 0;
        foreach (var t in tracks)
        {
            var key = NormalizeTrackKey(t.Uri);
            if (key.Length == 0)
            {
                filtered++;
                continue;
            }

            var ok = false;
            foreach (var p in prefixes)
            {
                if (key.Equals(p, StringComparison.OrdinalIgnoreCase)
                    || key.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase))
                {
                    ok = true;
                    break;
                }
            }

            if (ok)
                scoped.Add(t);
            else
                filtered++;
        }

        return (scoped, filtered);
    }

    private static HashSet<string> BuildNormalizedKeySet(IReadOnlyCollection<string>? uris)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (uris is null) return set;
        foreach (var u in uris)
        {
            var k = NormalizeTrackKey(u);
            if (k.Length > 0) set.Add(k);
        }
        return set;
    }

    /// <summary>
    /// Hard-exclude played tracks when possible, then shuffle + artist-spread, take maxQueue.
    /// If the unheard pool is short, slide in the oldest plays outside
    /// <paramref name="hardRecentWindow"/>. Last-24h tracks return only when
    /// every in-scope track was heard that recently.
    /// When <paramref name="queuedKeys"/> is non-null (top-up), those tracks are
    /// never returned. The empty-candidate fallback then replays only the
    /// remaining already-heard tracks, oldest first, or nothing when none are
    /// eligible. A null set is a fresh shuffle and still reuses the whole scope.
    /// </summary>
    internal static (List<(string Uri, XElement Item)> Ordered, int ExcludedCount, int CandidateCount, int SlidBackCount)
        BuildExclusionOrder(
            List<(string Uri, XElement Item)> tracks,
            HashSet<string> excludeKeys,
            IReadOnlyDictionary<string, DateTime> playedAt,
            TimeSpan hardRecentWindow,
            int maxQueue,
            bool artistSpread,
            HashSet<string>? queuedKeys = null)
    {
        var protectQueued = queuedKeys is not null;
        var scope = tracks;
        List<(string Uri, XElement Item)> candidates;
        var excluded = 0;
        var slidBack = 0;
        if (protectQueued && queuedKeys!.Count > 0)
        {
            scope = new List<(string Uri, XElement Item)>(tracks.Count);
            foreach (var t in tracks)
            {
                var key = NormalizeTrackKey(t.Uri);
                if (key.Length > 0 && queuedKeys.Contains(key))
                {
                    excluded++;
                    continue;
                }

                scope.Add(t);
            }
        }

        var oldestFirst = false;
        if (excludeKeys.Count == 0)
        {
            candidates = scope.ToList();
        }
        else
        {
            candidates = new List<(string Uri, XElement Item)>(scope.Count);
            foreach (var t in scope)
            {
                var key = NormalizeTrackKey(t.Uri);
                if (excludeKeys.Contains(key))
                {
                    excluded++;
                    continue;
                }
                candidates.Add(t);
            }

            if (candidates.Count < maxQueue)
            {
                var window = hardRecentWindow <= TimeSpan.Zero
                    ? TimeSpan.FromHours(24)
                    : hardRecentWindow;
                var cutoff = DateTime.UtcNow - window;
                var older = new List<(string Uri, XElement Item, DateTime Played)>();
                foreach (var t in scope)
                {
                    var key = NormalizeTrackKey(t.Uri);
                    if (!excludeKeys.Contains(key))
                        continue;
                    if (!playedAt.TryGetValue(key, out var when))
                        when = DateTime.MinValue;
                    if (when >= cutoff)
                        continue;
                    older.Add((t.Uri, t.Item, when));
                }

                older.Sort((a, b) => a.Played.CompareTo(b.Played));
                foreach (var t in older)
                {
                    if (candidates.Count >= maxQueue)
                        break;
                    candidates.Add((t.Uri, t.Item));
                    slidBack++;
                }
            }

            if (candidates.Count == 0)
            {
                if (protectQueued)
                {
                    // Already heard, oldest first. Waiting tracks were removed
                    // from scope, so an empty scope appends nothing.
                    candidates = scope
                        .Select(t =>
                        {
                            var key = NormalizeTrackKey(t.Uri);
                            var when = playedAt.TryGetValue(key, out var played)
                                ? played
                                : DateTime.MinValue;
                            return (Track: t, When: when);
                        })
                        .OrderBy(t => t.When)
                        .Select(t => t.Track)
                        .ToList();
                    oldestFirst = true;
                }
                else
                {
                    candidates = scope.ToList();
                    excluded = 0;
                    slidBack = 0;
                }
            }
        }

        if (!oldestFirst)
            Shuffle(candidates);
        var ordered = !oldestFirst && artistSpread ? SpreadArtists(candidates) : candidates;
        if (ordered.Count > maxQueue)
            ordered = ordered.Take(maxQueue).ToList();
        if (oldestFirst)
            excluded = tracks.Count - ordered.Count;
        return (ordered, excluded, candidates.Count, slidBack);
    }

    private static Dictionary<string, DateTime> NormalizePlayedAt(
        IReadOnlyDictionary<string, DateTime>? raw)
    {
        var map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        if (raw is null)
            return map;
        foreach (var kv in raw)
        {
            var key = NormalizeTrackKey(kv.Key);
            if (key.Length == 0)
                continue;
            if (!map.TryGetValue(key, out var existing) || kv.Value > existing)
                map[key] = kv.Value;
        }

        return map;
    }

    /// <summary>
    /// Greedy pass: prefer not placing the same artist twice in a row when an
    /// alternative exists nearby (small window search).
    /// </summary>
    private static List<(string Uri, XElement Item)> SpreadArtists(
        IReadOnlyList<(string Uri, XElement Item)> source)
    {
        if (source.Count < 3)
            return source.ToList();

        var remaining = source.ToList();
        var result = new List<(string Uri, XElement Item)>(remaining.Count);
        string? lastArtist = null;

        while (remaining.Count > 0)
        {
            var pick = 0;
            if (lastArtist is not null)
            {
                var window = Math.Min(12, remaining.Count);
                for (var i = 0; i < window; i++)
                {
                    var a = ExtractArtist(remaining[i].Item);
                    if (!string.Equals(a, lastArtist, StringComparison.OrdinalIgnoreCase))
                    {
                        pick = i;
                        break;
                    }
                }
            }

            var chosen = remaining[pick];
            remaining.RemoveAt(pick);
            result.Add(chosen);
            lastArtist = ExtractArtist(chosen.Item) ?? lastArtist;
        }

        return result;
    }

    private static string? ExtractArtist(XElement item)
    {
        var artist = item.Descendants()
            .FirstOrDefault(e => e.Name.LocalName is "artist" or "creator")
            ?.Value;
        return string.IsNullOrWhiteSpace(artist) ? null : artist.Trim();
    }

    /// <summary>
    /// Derives filesystem UNC roots for the local Music Library by browsing
    /// <c>A:TRACKS</c> and parsing <c>x-file-cifs://</c> track URIs (same shares
    /// Sonos indexes — no manual path entry required).
    /// </summary>
    public async Task<IReadOnlyList<string>> DiscoverMusicLibraryRootsAsync(CancellationToken ct = default)
    {
        var uncFiles = new List<string>();
        await foreach (var (uri, _) in BrowseTrackPagesAsync(ct).ConfigureAwait(false))
        {
            if (TryCifsUriToUncFile(uri, out var unc))
                uncFiles.Add(unc);
        }

        return DeriveLibraryRoots(uncFiles);
    }

    /// <summary>Browses every track under the local Music Library ("A:TRACKS"), paginating as needed.</summary>
    private async Task<IReadOnlyList<(string Uri, XElement Item)>> BrowseAllTracksAsync(CancellationToken ct)
    {
        var tracks = new List<(string Uri, XElement Item)>();
        await foreach (var pair in BrowseTrackPagesAsync(ct).ConfigureAwait(false))
            tracks.Add(pair);
        return tracks;
    }

    private async IAsyncEnumerable<(string Uri, XElement Item)> BrowseTrackPagesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var startingIndex = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var response = await _soap.InvokeAsync(
                CoordinatorIp, SonosService.ContentDirectory, "Browse",
                [
                    new("ObjectID", "A:TRACKS"),
                    new("BrowseFlag", "BrowseDirectChildren"),
                    new("Filter", "*"),
                    new("StartingIndex", startingIndex.ToString()),
                    new("RequestedCount", "200"),
                    new("SortCriteria", ""),
                ], ct).ConfigureAwait(false);

            var didl = SonosSoapClient.ReadValue(response, "Result");
            var numberReturned = int.Parse(SonosSoapClient.ReadValue(response, "NumberReturned") ?? "0");
            var totalMatches = int.Parse(SonosSoapClient.ReadValue(response, "TotalMatches") ?? "0");

            if (!string.IsNullOrWhiteSpace(didl))
            {
                var doc = XDocument.Parse(didl);
                foreach (var item in doc.Descendants().Where(e => e.Name.LocalName == "item"))
                {
                    var uri = item.Descendants().FirstOrDefault(e => e.Name.LocalName == "res")?.Value;
                    if (!string.IsNullOrEmpty(uri))
                        yield return (uri, item);
                }
            }

            startingIndex += numberReturned;
            if (numberReturned == 0 || startingIndex >= totalMatches)
                yield break;
        }
    }

    /// <summary>
    /// <c>x-file-cifs://host/share/path/file.flac</c> → <c>\\host\share\path\file.flac</c>.
    /// </summary>
    internal static bool TryCifsUriToUncFile(string uri, out string uncFile)
    {
        uncFile = "";
        const string prefix = "x-file-cifs://";
        if (string.IsNullOrWhiteSpace(uri)
            || !uri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(uri[prefix.Length..]);
        }
        catch
        {
            return false;
        }

        decoded = decoded.Replace('/', '\\').TrimStart('\\');
        if (string.IsNullOrWhiteSpace(decoded))
            return false;

        uncFile = @"\\" + decoded;
        return true;
    }

    /// <summary>
    /// Groups by <c>\\host\share</c>, then infers each Sonos Music Library folder root.
    /// Does <b>not</b> collapse multiple configured folders to the share root alone.
    /// </summary>
    /// <remarks>
    /// <c>\\nas\Music\Jazz\Artist\a.flac</c> + <c>\\nas\Music\Sonos\…</c>
    /// → <c>\\nas\Music\Jazz</c>, <c>\\nas\Music\Sonos</c>.
    /// Nested Sonos folder <c>…\Seasonal\Christmas\…</c> (only content under Christmas)
    /// → <c>…\Seasonal\Christmas</c> (matches Sonos “My Music Folders” path), not just Seasonal.
    /// Descent rule: while a folder has no tracks directly in it and exactly one child
    /// subfolder that holds all tracks, walk down (caps accidental deep collapse when
    /// many sibling artists exist under Jazz).
    /// </remarks>
    public static IReadOnlyList<string> DeriveLibraryRoots(IReadOnlyList<string> uncFiles)
    {
        if (uncFiles.Count == 0)
            return [];

        // share → list of full UNC file paths
        var byShare = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in uncFiles)
        {
            if (string.IsNullOrWhiteSpace(file))
                continue;
            var share = ShareKey(file);
            if (share is null)
                continue;
            share = share.TrimEnd('\\');
            if (!byShare.TryGetValue(share, out var list))
            {
                list = [];
                byShare[share] = list;
            }
            list.Add(file);
        }

        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (share, files) in byShare)
        {
            // Bucket by first folder under the share (or "" if files sit on the share).
            var byTop = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                var parts = file.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
                // host, shareName, [top…], fileName
                if (parts.Length < 3)
                {
                    // \\host\share only — ignore
                    continue;
                }

                if (parts.Length == 3)
                {
                    // \\host\share\file.ext
                    if (!byTop.TryGetValue("", out var flat))
                    {
                        flat = [];
                        byTop[""] = flat;
                    }
                    flat.Add(file);
                    continue;
                }

                var top = parts[2];
                if (!byTop.TryGetValue(top, out var bucket))
                {
                    bucket = [];
                    byTop[top] = bucket;
                }
                bucket.Add(file);
            }

            foreach (var (top, bucketFiles) in byTop)
            {
                if (string.IsNullOrEmpty(top))
                {
                    roots.Add(share);
                    continue;
                }

                var start = $@"{share}\{top}";
                roots.Add(DeepenLibraryRoot(start, bucketFiles));
            }
        }

        return roots
            .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// One level of single-child descent: Seasonal + only …\Seasonal\Christmas\… → …\Christmas.
    /// Stops after one step so Jazz\Artist\… does not collapse a multi-artist library root to one artist
    /// when the test set only has one artist folder (real libraries have many sibling artists).
    /// </summary>
    private static string DeepenLibraryRoot(string root, IReadOnlyList<string> filesUnderRoot)
    {
        root = root.TrimEnd('\\');
        var prefix = root + "\\";
        var nextSegments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasFileDirectlyInRoot = false;

        foreach (var file in filesUnderRoot)
        {
            var dir = System.IO.Path.GetDirectoryName(file)?.TrimEnd('\\') ?? "";
            if (string.Equals(dir, root, StringComparison.OrdinalIgnoreCase))
            {
                hasFileDirectlyInRoot = true;
                break;
            }

            if (!dir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var rest = dir[prefix.Length..];
            var next = rest.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (next.Length == 0)
            {
                hasFileDirectlyInRoot = true;
                break;
            }

            nextSegments.Add(next[0]);
        }

        // Only deepen when every track is under exactly one child folder (Sonos nested library folder).
        if (!hasFileDirectlyInRoot && nextSegments.Count == 1)
            return root + "\\" + nextSegments.First();

        return root;
    }

    private static string? ShareKey(string uncFile)
    {
        // \\host\share\...
        var parts = uncFile.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        return $@"\\{parts[0]}\{parts[1]}";
    }

    private static string LongestCommonPathPrefix(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return "";
        if (paths.Count == 1) return paths[0];

        var split = paths
            .Select(p => p.TrimEnd('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries))
            .ToList();
        var minLen = split.Min(p => p.Length);
        var common = new List<string>();
        for (var i = 0; i < minLen; i++)
        {
            var part = split[0][i];
            if (split.Any(p => !string.Equals(p[i], part, StringComparison.OrdinalIgnoreCase)))
                break;
            common.Add(part);
        }

        return common.Count == 0 ? "" : @"\\" + string.Join(@"\", common);
    }

    /// <summary>
    /// Wraps one browsed track &lt;item&gt; element in its own standalone
    /// DIDL-Lite document. <c>EnqueuedURIsMetaData</c> takes one such
    /// document per track, space-joined in the same order as the space-joined
    /// <c>EnqueuedURIs</c> list.
    /// </summary>
    private static string BuildItemMetadata(XElement item) =>
        "<DIDL-Lite xmlns:dc=\"http://purl.org/dc/elements/1.1/\" " +
        "xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\" " +
        "xmlns:r=\"urn:schemas-rinconnetworks-com:metadata-1-0/\" " +
        "xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\">" +
        item.ToString(SaveOptions.DisableFormatting) +
        "</DIDL-Lite>";

    /// <summary>Fisher-Yates shuffle in place, using a fresh random sequence each call.</summary>
    private static void Shuffle<T>(IList<T> list)
    {
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    /// <summary>
    /// Where a library song is inserted. Play now and Play next share
    /// <see cref="LibraryQueuePlace.AfterCurrent"/>; Add to queue appends.
    /// </summary>
    public enum LibraryQueuePlace
    {
        AfterCurrent,
        Append,
    }

    /// <summary>
    /// Queue index to insert after the current track (1-based). Idle/empty → 1 (top).
    /// Never 0 — Sonos treats DesiredFirstTrackNumberEnqueued=0 as append at end.
    /// </summary>
    public static int QueueInsertIndexAfterCurrent(int currentTrackNumber) =>
        currentTrackNumber > 0 ? currentTrackNumber + 1 : 1;

    /// <summary>
    /// DesiredFirstTrackNumberEnqueued for a library queue action.
    /// Append is always 0. Play now and Play next use the slot after the current track.
    /// </summary>
    public static int QueueInsertIndex(LibraryQueuePlace place, int currentTrackNumber) =>
        place == LibraryQueuePlace.Append ? 0 : QueueInsertIndexAfterCurrent(currentTrackNumber);

    /// <summary>
    /// Insert one local-library URI as the next queue item (after the current track,
    /// or at the top if idle). Does not seek, play, or clear the queue.
    /// Returns the 1-based queue index of the inserted track.
    /// </summary>
    public async Task<int> InsertLibraryUriNextAsync(
        string cifsUri,
        string? title = null,
        string? artist = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cifsUri))
            throw new ArgumentException("Track URI is required.", nameof(cifsUri));

        var uri = cifsUri.Trim();
        var meta = BuildMinimalTrackMetadata(uri, title, artist);

        var pos = await _soap.InvokeAsync(
            CoordinatorIp, SonosService.AvTransport, "GetPositionInfo",
            [new("InstanceID", "0")], ct).ConfigureAwait(false);
        var current = 0;
        if (int.TryParse(SonosSoapClient.ReadValue(pos, "Track"), out var cur) && cur > 0)
            current = cur;
        var insertAt = QueueInsertIndex(LibraryQueuePlace.AfterCurrent, current);

        // Explicit index — EnqueueAsNext=1 while STOPPED appends at the end, then
        // a Play-now seek jumps there and skips the rest of the shuffle.
        var enqueue = await _soap.InvokeAsync(
            CoordinatorIp, SonosService.AvTransport, "AddURIToQueue",
            [
                new("InstanceID", "0"),
                new("EnqueuedURI", uri),
                new("EnqueuedURIMetaData", meta),
                new("DesiredFirstTrackNumberEnqueued", insertAt.ToString()),
                new("EnqueueAsNext", "0"),
            ],
            ct).ConfigureAwait(false);

        if (int.TryParse(SonosSoapClient.ReadValue(enqueue, "FirstTrackNumberEnqueued"), out var first)
            && first > 0)
        {
            return first;
        }

        return insertAt;
    }

    /// <summary>
    /// Append one local-library URI at the end of the queue. Does not seek, play,
    /// or clear the queue. Returns the 1-based queue index of the inserted track,
    /// or 0 if Sonos did not report one.
    /// </summary>
    public async Task<int> InsertLibraryUriAppendAsync(
        string cifsUri,
        string? title = null,
        string? artist = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cifsUri))
            throw new ArgumentException("Track URI is required.", nameof(cifsUri));

        var uri = cifsUri.Trim();
        var meta = BuildMinimalTrackMetadata(uri, title, artist);
        var insertAt = QueueInsertIndex(LibraryQueuePlace.Append, currentTrackNumber: 0);

        var enqueue = await _soap.InvokeAsync(
            CoordinatorIp, SonosService.AvTransport, "AddURIToQueue",
            [
                new("InstanceID", "0"),
                new("EnqueuedURI", uri),
                new("EnqueuedURIMetaData", meta),
                new("DesiredFirstTrackNumberEnqueued", insertAt.ToString()),
                new("EnqueueAsNext", "0"),
            ],
            ct).ConfigureAwait(false);

        if (int.TryParse(SonosSoapClient.ReadValue(enqueue, "FirstTrackNumberEnqueued"), out var first)
            && first > 0)
        {
            return first;
        }

        return insertAt;
    }

    /// <summary>
    /// Insert one local-library URI after the current track, seek to it, and play —
    /// without clearing or rebuilding the queue (Library ⚡ Play now).
    /// </summary>
    public async Task InsertLibraryUriAndPlayNowAsync(
        string cifsUri,
        string? title = null,
        string? artist = null,
        CancellationToken ct = default)
    {
        var trackNr = await InsertLibraryUriNextAsync(cifsUri, title, artist, ct).ConfigureAwait(false);

        // Point at the local queue if transport is on something else (radio, stream, etc.).
        var media = await _soap.InvokeAsync(
            CoordinatorIp, SonosService.AvTransport, "GetMediaInfo",
            [new("InstanceID", "0")], ct).ConfigureAwait(false);
        var currentUri = SonosSoapClient.ReadValue(media, "CurrentURI") ?? "";
        var queueUri = $"x-rincon-queue:{CoordinatorUuid}#0";
        if (!currentUri.StartsWith("x-rincon-queue:", StringComparison.OrdinalIgnoreCase))
        {
            await InvokeAvTransport("SetAVTransportURI", ct,
                ("InstanceID", "0"),
                ("CurrentURI", queueUri),
                ("CurrentURIMetaData", "")).ConfigureAwait(false);
        }

        await InvokeAvTransport("Seek", ct,
            ("InstanceID", "0"),
            ("Unit", "TRACK_NR"),
            ("Target", trackNr.ToString())).ConfigureAwait(false);

        await PlayAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Clear the queue, enqueue one local-library URI (<c>x-file-cifs://…</c>), play it.
    /// Optional title/artist improve the queue display; empty metadata is accepted.
    /// </summary>
    public Task PlayLibraryUriAsync(
        string cifsUri,
        string? title = null,
        string? artist = null,
        CancellationToken ct = default) =>
        PlayLibraryUrisAsync([(cifsUri, title, artist)], ct);

    /// <summary>
    /// Clear the queue, enqueue many local-library URIs in order, point at queue, play.
    /// Used for one-shot tracks and “play Favs” style tag queues.
    /// </summary>
    public async Task PlayLibraryUrisAsync(
        IReadOnlyList<(string CifsUri, string? Title, string? Artist)> tracks,
        CancellationToken ct = default)
    {
        if (tracks is null || tracks.Count == 0)
            throw new ArgumentException("At least one track URI is required.", nameof(tracks));

        var prepared = tracks
            .Where(t => !string.IsNullOrWhiteSpace(t.CifsUri))
            .Select(t => (
                Uri: t.CifsUri.Trim(),
                Meta: BuildMinimalTrackMetadata(t.CifsUri.Trim(), t.Title, t.Artist)))
            .ToList();
        if (prepared.Count == 0)
            throw new ArgumentException("No valid track URIs.", nameof(tracks));

        await InvokeAvTransport("RemoveAllTracksFromQueue", ct, ("InstanceID", "0")).ConfigureAwait(false);

        foreach (var batch in prepared.Chunk(EnqueueBatchSize))
        {
            await InvokeAvTransport("AddMultipleURIsToQueue", ct,
                ("InstanceID", "0"),
                ("UpdateID", "0"),
                ("NumberOfURIs", batch.Length.ToString()),
                ("EnqueuedURIs", string.Join(' ', batch.Select(t => t.Uri))),
                ("EnqueuedURIsMetaData", string.Join(' ', batch.Select(t => t.Meta))),
                ("ContainerURI", ""),
                ("ContainerMetaData", ""),
                ("DesiredFirstTrackNumberEnqueued", "0"),
                ("EnqueueAsNext", "0")).ConfigureAwait(false);
        }

        await InvokeAvTransport("SetAVTransportURI", ct,
            ("InstanceID", "0"),
            ("CurrentURI", $"x-rincon-queue:{CoordinatorUuid}#0"),
            ("CurrentURIMetaData", "")).ConfigureAwait(false);

        await InvokeAvTransport("SetPlayMode", ct, ("InstanceID", "0"), ("NewPlayMode", "NORMAL")).ConfigureAwait(false);
        await PlayAsync(ct).ConfigureAwait(false);
    }

    private static string BuildMinimalTrackMetadata(string uri, string? title, string? artist)
    {
        static string Esc(string? s) =>
            System.Security.SecurityElement.Escape(string.IsNullOrWhiteSpace(s) ? "" : s.Trim()) ?? "";

        var t = string.IsNullOrWhiteSpace(title) ? "Track" : title.Trim();
        var a = string.IsNullOrWhiteSpace(artist) ? "" : artist.Trim();
        // Sonos is tolerant of minimal DIDL for local file URIs.
        return
            "<DIDL-Lite xmlns:dc=\"http://purl.org/dc/elements/1.1/\" " +
            "xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\" " +
            "xmlns:r=\"urn:schemas-rinconnetworks-com:metadata-1-0/\" " +
            "xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\">" +
            "<item id=\"-1\" parentID=\"-1\" restricted=\"true\">" +
            $"<res protocolInfo=\"x-file-cifs:*:*:*\">{Esc(uri)}</res>" +
            $"<dc:title>{Esc(t)}</dc:title>" +
            (a.Length > 0 ? $"<dc:creator>{Esc(a)}</dc:creator>" : "") +
            "<upnp:class>object.item.audioItem.musicTrack</upnp:class>" +
            "</item></DIDL-Lite>";
    }

    /// <summary>
    /// Plays a saved Sonos Playlist by enqueuing its container (the server
    /// expands all tracks in one call), then playing the queue.
    /// </summary>
    private async Task PlayPlaylistAsync(SonosFavorite playlist, CancellationToken ct)
    {
        await ReplaceQueueWithContainerAsync(playlist.Id, ct);
        await PlayAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Clears the queue, enqueues a content-directory container by id via the
    /// x-rincon-playlist scheme (server-side expansion), and points the
    /// coordinator at its local queue. Caller starts playback.
    /// </summary>
    private async Task ReplaceQueueWithContainerAsync(string containerId, CancellationToken ct)
    {
        await InvokeAvTransport("RemoveAllTracksFromQueue", ct, ("InstanceID", "0"));

        await InvokeAvTransport("AddURIToQueue", ct,
            ("InstanceID", "0"),
            ("EnqueuedURI", $"x-rincon-playlist:{CoordinatorUuid}#{containerId}"),
            ("EnqueuedURIMetaData", ""),
            ("DesiredFirstTrackNumberEnqueued", "0"),
            ("EnqueueAsNext", "0"));

        await InvokeAvTransport("SetAVTransportURI", ct,
            ("InstanceID", "0"),
            ("CurrentURI", $"x-rincon-queue:{CoordinatorUuid}#0"),
            ("CurrentURIMetaData", ""));
    }

    /// <summary>Seek the playhead. Sonos wants REL_TIME as H:MM:SS.</summary>
    public Task SeekToTimeAsync(TimeSpan position, CancellationToken ct = default) =>
        InvokeAvTransport("Seek", ct,
            ("InstanceID", "0"),
            ("Unit", "REL_TIME"),
            ("Target", SonosLibraryQuery.FormatRelTime(position)));

    /// <summary>First page of the coordinator queue (Q:0).</summary>
    public async Task<IReadOnlyList<SonosQueueTrack>> GetQueueAsync(int limit = 40, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 100);
        var response = await _soap.InvokeAsync(
            CoordinatorIp, SonosService.ContentDirectory, "Browse",
            [
                new("ObjectID", "Q:0"),
                new("BrowseFlag", "BrowseDirectChildren"),
                new("Filter", "*"),
                new("StartingIndex", "0"),
                new("RequestedCount", limit.ToString()),
                new("SortCriteria", ""),
            ], ct).ConfigureAwait(false);
        var didl = SonosSoapClient.ReadValue(response, "Result");
        return string.IsNullOrWhiteSpace(didl) ? [] : ParseQueue(didl);
    }

    /// <summary>
    /// Search the speaker's indexed Music Library, or return one browse window of A:TRACKS
    /// when <paramref name="query"/> is blank.
    /// </summary>
    public async Task<IReadOnlyList<SonosLibraryTrack>> SearchLibraryAsync(
        string? query, int start, int limit, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 100);
        start = Math.Max(0, start);
        var text = query?.Trim() ?? "";
        if (text.Length == 0)
        {
            var (tracks, _) = await ReadTrackWindowAsync(start, limit, ct).ConfigureAwait(false);
            return tracks;
        }

        try
        {
            var response = await _soap.InvokeAsync(
                CoordinatorIp, SonosService.ContentDirectory, "Search",
                [
                    new("ContainerID", "A:TRACKS"),
                    new("SearchCriteria", SonosLibraryQuery.Criteria(text)),
                    new("Filter", "*"),
                    new("StartingIndex", start.ToString()),
                    new("RequestedCount", limit.ToString()),
                    new("SortCriteria", ""),
                ], ct).ConfigureAwait(false);
            var didl = SonosSoapClient.ReadValue(response, "Result");
            return string.IsNullOrWhiteSpace(didl) ? [] : ParseLibraryTracks(didl);
        }
        catch (SonosSoapException) when (start == 0)
        {
            var (tracks, _) = await ReadTrackWindowAsync(0, 200, ct).ConfigureAwait(false);
            return tracks.Where(t =>
                    t.Title.Contains(text, StringComparison.OrdinalIgnoreCase)
                    || t.Artist.Contains(text, StringComparison.OrdinalIgnoreCase)
                    || t.Album.Contains(text, StringComparison.OrdinalIgnoreCase))
                .Take(limit)
                .ToList();
        }
    }

    /// <summary>
    /// Play a random sample from the speaker's Music Library. This is not HotSonos shuffle:
    /// there is no last-played history and no top-up. A library of a few hundred tracks is
    /// read whole; a larger one is sampled from a handful of browse windows.
    /// </summary>
    public async Task PlayRandomLibrarySampleAsync(int count = 40, CancellationToken ct = default)
    {
        count = Math.Clamp(count, 1, 80);
        var (_, total) = await ReadTrackWindowAsync(0, 1, ct).ConfigureAwait(false);
        if (total <= 0)
            throw new InvalidOperationException("No tracks in the speaker Music Library.");

        var pool = new List<SonosLibraryTrack>();
        if (total <= 400)
        {
            var start = 0;
            while (start < total)
            {
                var (page, _) = await ReadTrackWindowAsync(start, 200, ct).ConfigureAwait(false);
                if (page.Count == 0)
                    break;
                pool.AddRange(page);
                start += page.Count;
            }
        }
        else
        {
            foreach (var start in SonosLibraryQuery.SampleStarts(total, 25, 6, Random.Shared))
            {
                var (page, _) = await ReadTrackWindowAsync(start, 25, ct).ConfigureAwait(false);
                pool.AddRange(page);
            }
        }

        if (pool.Count == 0)
            throw new InvalidOperationException("No tracks in the speaker Music Library.");

        Shuffle(pool);
        var take = pool
            .Take(count)
            .Select(t => (t.Uri, (string?)t.Title, (string?)t.Artist))
            .ToList();
        await PlayLibraryUrisAsync(take, ct).ConfigureAwait(false);
    }

    private async Task<(IReadOnlyList<SonosLibraryTrack> Tracks, int Total)> ReadTrackWindowAsync(
        int start, int count, CancellationToken ct)
    {
        var response = await _soap.InvokeAsync(
            CoordinatorIp, SonosService.ContentDirectory, "Browse",
            [
                new("ObjectID", "A:TRACKS"),
                new("BrowseFlag", "BrowseDirectChildren"),
                new("Filter", "*"),
                new("StartingIndex", Math.Max(0, start).ToString()),
                new("RequestedCount", Math.Clamp(count, 1, 200).ToString()),
                new("SortCriteria", ""),
            ], ct).ConfigureAwait(false);
        var total = int.TryParse(SonosSoapClient.ReadValue(response, "TotalMatches"), out var n) ? n : 0;
        var didl = SonosSoapClient.ReadValue(response, "Result");
        var tracks = string.IsNullOrWhiteSpace(didl) ? [] : ParseLibraryTracks(didl);
        return (tracks, total);
    }

    // ---- Internals ---------------------------------------------------------

    private Task InvokeAvTransport(string action, CancellationToken ct, params (string Name, string Value)[] args) =>
        _soap.InvokeAsync(
            CoordinatorIp, SonosService.AvTransport, action,
            args.Select(a => new KeyValuePair<string, string>(a.Name, a.Value)), ct);

    /// <summary>Parses DIDL-Lite markup into <see cref="SonosFavorite"/> entries.</summary>
    internal static IReadOnlyList<SonosFavorite> ParseFavorites(string didl, SonosFavoriteKind kind)
    {
        var doc = XDocument.Parse(didl);
        var favorites = new List<SonosFavorite>();

        // Favorites are <item>; saved playlists are <container>.
        foreach (var entry in doc.Descendants().Where(e => e.Name.LocalName is "item" or "container"))
        {
            var id = (string?)entry.Attribute("id") ?? "";
            var title = ChildValue(entry, "title") ?? "(untitled)";

            // Direct <res> is the playback URI. Shortcut-type favorites (Sonos Radio
            // promos) leave it empty; we still list them but mark them non-playable.
            var uri = ChildValue(entry, "res") ?? "";

            // resMD holds the enclosed item's metadata; reading .Value un-escapes it once.
            var metadata = ChildValue(entry, "resMD") ?? "";

            favorites.Add(new SonosFavorite
            {
                Id = id,
                Kind = kind,
                Title = title,
                Uri = uri,
                Metadata = metadata,
            });
        }

        return favorites;
    }

    internal static IReadOnlyList<SonosLibraryTrack> ParseLibraryTracks(string didl)
    {
        var doc = XDocument.Parse(didl);
        var tracks = new List<SonosLibraryTrack>();
        foreach (var item in doc.Descendants().Where(e => e.Name.LocalName == "item"))
        {
            var uri = ChildValue(item, "res");
            if (string.IsNullOrWhiteSpace(uri))
                continue;
            tracks.Add(new SonosLibraryTrack(
                ChildValue(item, "title") ?? "Track",
                ChildValue(item, "creator") ?? "",
                ChildValue(item, "album") ?? "",
                uri));
        }

        return tracks;
    }

    internal static IReadOnlyList<SonosQueueTrack> ParseQueue(string didl)
    {
        var doc = XDocument.Parse(didl);
        var tracks = new List<SonosQueueTrack>();
        var number = 1;
        foreach (var item in doc.Descendants().Where(e => e.Name.LocalName == "item"))
        {
            tracks.Add(new SonosQueueTrack(
                number,
                ChildValue(item, "title") ?? "Track",
                ChildValue(item, "creator") ?? ""));
            number++;
        }

        return tracks;
    }

    private static string? ChildValue(XElement parent, string localName) =>
        parent.Descendants().FirstOrDefault(e => e.Name.LocalName == localName)?.Value;

    /// <summary>
    /// Asks Sonos to reindex its Music Library shares
    /// (<c>ContentDirectory#RefreshShareIndex</c>). Returns immediately; the index runs on the speaker.
    /// </summary>
    public async Task RefreshShareIndexAsync(CancellationToken ct = default) =>
        await         _soap.InvokeAsync(
            CoordinatorIp, SonosService.ContentDirectory, "RefreshShareIndex",
            [new("AlbumArtistDisplayOption", "")], ct).ConfigureAwait(false);

    /// <summary>True while Sonos is rebuilding its Music Library index (<c>ContentDirectory#GetShareIndexInProgress</c>).</summary>
    public async Task<bool> GetShareIndexInProgressAsync(CancellationToken ct = default)
    {
        var response = await _soap.InvokeAsync(
            CoordinatorIp, SonosService.ContentDirectory, "GetShareIndexInProgress",
            [], ct).ConfigureAwait(false);
        var value = SonosSoapClient.ReadValue(response, "IsIndexing")?.Trim();
        return value is "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Number of tracks in the coordinator's queue (<c>GetMediaInfo</c> NrTracks), or null when unknown.</summary>
    public async Task<int?> GetQueueTrackCountAsync(CancellationToken ct = default)
    {
        var media = await _soap.InvokeAsync(
            CoordinatorIp, SonosService.AvTransport, "GetMediaInfo",
            [new("InstanceID", "0")], ct).ConfigureAwait(false);
        return int.TryParse(SonosSoapClient.ReadValue(media, "NrTracks"), out var n) && n >= 0 ? n : null;
    }
}
