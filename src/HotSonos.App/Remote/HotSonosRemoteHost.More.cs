using HotSonos.App.Infrastructure;
using HotSonos.App.Library;
using HotSonos.App.Mcp;
using HotSonos.App.Models;
using HotSonos.App.Services;
using HotSonos.Core;
using HotSonos.Core.Models;
using HotSonos.Remote.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace HotSonos.App.Remote;

public sealed partial class HotSonosRemoteHost
{
    /// <summary>
    /// Full-control routes. Each one calls the same Sonos manager, library service,
    /// or <see cref="HotSonosMcpState.ExecuteActionAsync"/> gate the tray and MCP use.
    /// </summary>
    private void MapMoreRoutes(WebApplication app, HotSonosMcpState state, RemoteHooks hooks)
    {
        app.MapPost("/api/transport/fresh-start", Transport(state, HotsonosAction.FreshStart));
        app.MapPost("/api/diagnostics/failure", Transport(state, HotsonosAction.FailureDiagnostic));

        app.MapPost("/api/shuffle/resume", async (HttpContext ctx) =>
        {
            if (state.ResumeShuffleAsync is null)
                return BadJson();
            return await RunToast(async () => await state.ResumeShuffleAsync(ctx.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
        });

        app.MapPost("/api/shuffle/start", async (HttpContext ctx) =>
        {
            return await RunToast(() => StartControlShuffleAsync(state, ctx.RequestAborted)).ConfigureAwait(false);
        });

        app.MapPost("/api/shuffle/source", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteNameBody>(ctx).ConfigureAwait(false);
            var token = body?.Name?.Trim();
            if (!RemoteSettingsRules.IsShuffleSource(token))
                return BadJson();
            var settings = state.Settings().EnsureShape();
            if (token!.StartsWith("folder:", StringComparison.OrdinalIgnoreCase))
            {
                var path = token["folder:".Length..].Trim().TrimEnd('\\', '/');
                var known = settings.SonosLibraryRoots.Any(r =>
                    string.Equals(r.Trim().TrimEnd('\\', '/'), path, StringComparison.OrdinalIgnoreCase));
                if (!known)
                    return Results.Json(new RemoteCommandResponse(false, null, "Folder is not a library root."), RemoteApi.Json, statusCode: StatusCodes.Status400BadRequest);
            }

            settings.ControlShuffleSource = token;
            SaveSettings(state);
            return Results.Json(new RemoteCommandResponse(true, DescribeShuffleSource(settings, token), null), RemoteApi.Json);
        });

        app.MapPost("/api/tracks/replace", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteTrackBody>(ctx).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body?.Path) || state.ReplaceQueueWithTrackAsync is null)
                return BadJson();
            return await RunToast(async () => await state.ReplaceQueueWithTrackAsync(body.Path.Trim(), body.Title, body.Artist, ctx.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
        });

        app.MapGet("/api/volumes", async (HttpContext ctx) =>
        {
            try
            {
                var rows = await state.Sonos.GetSpeakerVolumesAsync(ctx.RequestAborted).ConfigureAwait(false);
                var speakers = rows.Select(s => new RemoteSpeakerVolumeDto(s.RoomName, s.IpAddress, s.Volume, s.Muted, s.Reachable)).ToList();
                return Results.Json(new RemoteVolumesResponse(true, state.Sonos.HouseLogicalVolume, state.Sonos.HouseMuted, speakers, null), RemoteApi.Json);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Remote volumes failed", ex);
                return Results.Json(new RemoteVolumesResponse(false, state.Sonos.HouseLogicalVolume, state.Sonos.HouseMuted, [], ex.Message), RemoteApi.Json);
            }
        });

        app.MapPost("/api/volumes/room", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteRoomVolumeBody>(ctx).ConfigureAwait(false);
            if (body is null || (body.Percent is null && body.Muted is null))
                return BadJson();
            var zone = FindZone(state, body.Room, body.Ip);
            if (zone is null)
                return Results.Json(new RemoteCommandResponse(false, null, "Room not found."), RemoteApi.Json, statusCode: StatusCodes.Status404NotFound);
            try
            {
                if (body.Percent is int percent)
                    await state.Sonos.SetSpeakerVolumeAsync(zone.Value.Ip, Math.Clamp(percent, 0, 100), ctx.RequestAborted).ConfigureAwait(false);
                if (body.Muted is bool muted)
                    await state.Sonos.SetSpeakerMuteAsync(zone.Value.Ip, muted, ctx.RequestAborted).ConfigureAwait(false);
                return Results.Json(new RemoteCommandResponse(true, zone.Value.Room, null), RemoteApi.Json);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Remote room volume failed: {ex.Message}");
                return Results.Json(new RemoteCommandResponse(false, null, ex.Message), RemoteApi.Json);
            }
        });

        app.MapGet("/api/favorites", async (HttpContext ctx) =>
        {
            try
            {
                var rows = await state.Sonos.GetFavoritesAsync(ctx.RequestAborted).ConfigureAwait(false);
                var list = rows.Select(f => new RemoteFavoriteDto(f.Title, f.Kind.ToString())).ToList();
                return Results.Json(new RemoteFavoritesResponse(true, list, null), RemoteApi.Json);
            }
            catch (Exception ex)
            {
                return Results.Json(new RemoteFavoritesResponse(false, [], ex.Message), RemoteApi.Json);
            }
        });

        app.MapPost("/api/favorites/play", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteNameBody>(ctx).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body?.Name))
                return BadJson();
            return await RunToast(async () => await state.Sonos.PlaySonosFavoriteByNameAsync(body.Name.Trim(), ctx.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
        });

        app.MapGet("/api/spotify", () =>
        {
            var settings = state.Settings().EnsureShape();
            var links = settings.SavedSpotifyLinks
                .Select(s => new RemoteSpotifyDto(s.Name, s.Reference))
                .ToList();
            return Results.Json(new RemoteSpotifyListResponse(true, state.Sonos.SpotifyIsLinked, links, null), RemoteApi.Json);
        });

        app.MapPost("/api/spotify/play", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteSpotifyBody>(ctx).ConfigureAwait(false);
            var reference = body?.Reference?.Trim();
            if (string.IsNullOrWhiteSpace(reference))
                reference = body?.Name?.Trim();
            if (string.IsNullOrWhiteSpace(reference))
                return BadJson();
            return await RunToast(async () => await state.Sonos.PlaySpotifyAsync(reference, ctx.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
        });

        app.MapPost("/api/spotify/save", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteSpotifyBody>(ctx).ConfigureAwait(false);
            if (!SpotifyItem.TryParse(body?.Reference, out var item) || item is null)
                return Results.Json(new RemoteCommandResponse(false, null, "Paste a Spotify link."), RemoteApi.Json, statusCode: StatusCodes.Status400BadRequest);
            var settings = state.Settings().EnsureShape();
            var name = string.IsNullOrWhiteSpace(body!.Name) ? SavedSpotifyLink.DefaultName(item) : body.Name.Trim();
            settings.SavedSpotifyLinks.RemoveAll(s =>
                string.Equals(s.Reference, item.Canonical, StringComparison.OrdinalIgnoreCase));
            settings.SavedSpotifyLinks.Add(new SavedSpotifyLink { Name = name, Reference = item.Canonical });
            SaveSettings(state);
            return Results.Json(new RemoteCommandResponse(true, name, null), RemoteApi.Json);
        });

        app.MapPost("/api/spotify/remove", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteSpotifyBody>(ctx).ConfigureAwait(false);
            var reference = body?.Reference?.Trim();
            if (string.IsNullOrWhiteSpace(reference))
                return BadJson();
            var settings = state.Settings().EnsureShape();
            var removed = settings.SavedSpotifyLinks.RemoveAll(s =>
                string.Equals(s.Reference, reference, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Name, reference, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
                return Results.Json(new RemoteCommandResponse(false, null, "Saved link not found."), RemoteApi.Json, statusCode: StatusCodes.Status404NotFound);
            SaveSettings(state);
            return Results.Json(new RemoteCommandResponse(true, "Removed", null), RemoteApi.Json);
        });

        // Block body. An expression-bodied async HttpContext lambda binds as RequestDelegate and drops the JSON (ASP0016).
        app.MapGet("/api/topology", async Task<IResult> (HttpContext ctx) =>
        {
            return Results.Json(await BuildTopologyAsync(state, ctx.RequestAborted).ConfigureAwait(false), RemoteApi.Json);
        });

        app.MapPost("/api/topology/refresh", async (HttpContext ctx) =>
        {
            return await RunToast(async () => await state.RefreshDevicesAsync().ConfigureAwait(false)).ConfigureAwait(false);
        });

        app.MapPost("/api/topology/regroup", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteRoomBody>(ctx).ConfigureAwait(false);
            var settings = state.Settings().EnsureShape();
            var room = body?.Room?.Trim();
            if (string.IsNullOrWhiteSpace(room))
                room = settings.PreferredHouseCoordinatorRoom ?? state.Sonos.ActiveRoom ?? settings.ActiveRoom;
            if (string.IsNullOrWhiteSpace(room))
                return Results.Json(new RemoteCommandResponse(false, null, "No preferred or active room."), RemoteApi.Json, statusCode: StatusCodes.Status400BadRequest);
            try
            {
                var msg = await state.Sonos.SetHouseCoordinatorAsync(room, ctx.RequestAborted).ConfigureAwait(false);
                settings.PreferredHouseCoordinatorRoom = room;
                settings.ActiveRoom = room;
                state.SetActiveRoom?.Invoke(room);
                SaveSettings(state);
                return Results.Json(new RemoteCommandResponse(true, msg, null), RemoteApi.Json);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Remote regroup failed", ex);
                return Results.Json(new RemoteCommandResponse(false, null, ex.Message), RemoteApi.Json);
            }
        });

        app.MapPost("/api/topology/reboot", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteRebootBody>(ctx).ConfigureAwait(false);
            if (body is null)
                return BadJson();
            try
            {
                if (body.All)
                    return Results.Json(new RemoteCommandResponse(true, await RebootAllAsync(state, ctx.RequestAborted).ConfigureAwait(false), null), RemoteApi.Json);

                var zone = FindZone(state, body.Room, body.Ip);
                if (zone is null)
                    return Results.Json(new RemoteCommandResponse(false, null, "Room not found."), RemoteApi.Json, statusCode: StatusCodes.Status404NotFound);
                var status = await state.Sonos.RebootPlayerAsync(zone.Value.Ip, ctx.RequestAborted).ConfigureAwait(false);
                return Results.Json(new RemoteCommandResponse(true, $"{zone.Value.Room}: {status}", null), RemoteApi.Json);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Remote reboot failed", ex);
                return Results.Json(new RemoteCommandResponse(false, null, ex.Message), RemoteApi.Json);
            }
        });

        app.MapPost("/api/house/keep-grouped", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteFlagBody>(ctx).ConfigureAwait(false);
            if (body is null)
                return BadJson();
            state.Settings().EnsureShape().KeepHouseGrouped = body.Enabled;
            SaveSettings(state);
            return Results.Json(new RemoteCommandResponse(true, body.Enabled ? "Keep house grouped on" : "Keep house grouped off", null), RemoteApi.Json);
        });

        app.MapGet("/api/daily-groups", () => Results.Json(BuildDaily(state), RemoteApi.Json));

        app.MapPost("/api/daily-groups/select", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteDailySelectBody>(ctx).ConfigureAwait(false);
            if (body is null)
                return BadJson();
            var model = CaptureDaily(state.Settings().EnsureShape());
            string? error = null;
            if (!string.IsNullOrWhiteSpace(body.Preset))
                error = DailyGroupLogic.SelectPreset(model, body.Preset, body.PresetOn);
            else if (body.All == true)
                DailyGroupLogic.SetAll(model, true, null);
            else if (body.All == false || body.Rooms is not null)
            {
                var seed = state.Settings().PreferredHouseCoordinatorRoom
                           ?? state.Settings().ActiveRoom
                           ?? state.Sonos.ActiveRoom;
                if (body.Rooms is { Count: > 0 })
                    error = DailyGroupLogic.SelectRooms(model, body.Rooms);
                else
                    DailyGroupLogic.SetAll(model, false, seed);
            }
            else
                return BadJson();

            if (error is not null)
                return Results.Json(new RemoteCommandResponse(false, null, error), RemoteApi.Json, statusCode: StatusCodes.Status400BadRequest);
            StoreDaily(state, model);
            return Results.Json(new RemoteCommandResponse(true, DailyGroupLogic.ActivePresetName(model) ?? (model.AllSpeakers ? "All speakers" : $"{model.Rooms.Count} rooms"), null), RemoteApi.Json);
        });

        app.MapPost("/api/daily-groups", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteDailySaveBody>(ctx).ConfigureAwait(false);
            if (body is null)
                return BadJson();
            var model = CaptureDaily(state.Settings().EnsureShape());
            var error = DailyGroupLogic.SavePreset(model, body.Name, body.Rooms);
            if (error is not null)
                return Results.Json(new RemoteCommandResponse(false, null, error), RemoteApi.Json, statusCode: StatusCodes.Status400BadRequest);
            StoreDaily(state, model);
            return Results.Json(new RemoteCommandResponse(true, body.Name?.Trim(), null), RemoteApi.Json);
        });

        app.MapPost("/api/daily-groups/remove", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteNameBody>(ctx).ConfigureAwait(false);
            var model = CaptureDaily(state.Settings().EnsureShape());
            var error = DailyGroupLogic.RemovePreset(model, body?.Name);
            if (error is not null)
                return Results.Json(new RemoteCommandResponse(false, null, error), RemoteApi.Json, statusCode: StatusCodes.Status400BadRequest);
            StoreDaily(state, model);
            return Results.Json(new RemoteCommandResponse(true, "Removed", null), RemoteApi.Json);
        });

        app.MapGet("/api/layouts", () => Results.Json(BuildLayouts(state), RemoteApi.Json));

        app.MapPost("/api/layouts/{id}/apply", async (string id, HttpContext ctx) =>
        {
            var result = await state.ApplyLayoutAsync(id, ctx.RequestAborted).ConfigureAwait(false);
            var toast = App.FormatLayoutToast(result);
            return Results.Json(
                new RemoteCommandResponse(result.Ok, result.Ok ? toast : null, result.Ok ? null : toast),
                RemoteApi.Json);
        });

        app.MapPost("/api/layouts", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteLayoutSaveBody>(ctx).ConfigureAwait(false);
            if (body is null || string.IsNullOrWhiteSpace(body.Name) || body.Rooms is null || body.Rooms.Count == 0)
                return BadJson();
            var snap = state.Sonos.LastTopology;
            if (snap is null || snap.Members.Count == 0)
                return Results.Json(new RemoteCommandResponse(false, null, "No topology yet."), RemoteApi.Json);

            var layout = SonosBonding.Snapshot(snap, body.Name.Trim(), body.Rooms);
            if (layout.Rooms.Count == 0)
                return Results.Json(new RemoteCommandResponse(false, null, "None of those rooms are on the network."), RemoteApi.Json);
            if (!string.IsNullOrWhiteSpace(body.SubInRoom)
                && layout.Rooms.Any(r => string.Equals(r.RoomName, body.SubInRoom, StringComparison.OrdinalIgnoreCase))
                && (layout.Rooms.Any(r => !string.IsNullOrWhiteSpace(r.SubUuid) || ChannelMaps.HasSub(r.ChannelMapSet)))
                && !string.Equals(SonosBonding.SubHostRoom(layout), body.SubInRoom, StringComparison.OrdinalIgnoreCase))
            {
                layout = SonosBonding.RelocateSub(layout, body.SubInRoom);
                layout.Name = body.Name.Trim();
            }

            var settings = state.Settings().EnsureShape();
            if (!string.IsNullOrWhiteSpace(body.Id))
            {
                layout.Id = body.Id.Trim();
                var idx = settings.SpeakerLayouts.FindIndex(l => string.Equals(l.Id, layout.Id, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                    settings.SpeakerLayouts[idx] = layout;
                else
                    settings.SpeakerLayouts.Add(layout);
            }
            else
            {
                settings.SpeakerLayouts.Add(layout);
            }

            SaveSettings(state);
            state.AfterSettingsChanged?.Invoke();
            return Results.Json(new RemoteCommandResponse(true, $"Saved {layout.Name}", null), RemoteApi.Json);
        });

        app.MapPost("/api/layouts/{id}/delete", (string id) =>
        {
            var settings = state.Settings().EnsureShape();
            var removed = settings.SpeakerLayouts.RemoveAll(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
                return Results.Json(new RemoteCommandResponse(false, null, "No such layout."), RemoteApi.Json);
            settings.LayoutHotkeys.Remove(id);
            SaveSettings(state);
            state.AfterSettingsChanged?.Invoke();
            return Results.Json(new RemoteCommandResponse(true, "Deleted", null), RemoteApi.Json);
        });

        app.MapGet("/api/library/status", () =>
        {
            var lib = state.Library;
            if (lib is null)
                return Results.Json(new RemoteLibraryStatusResponse(true, false, 0, 0, null, null, "Library is not available."), RemoteApi.Json);
            var st = lib.GetStatus();
            return Results.Json(new RemoteLibraryStatusResponse(
                true, st.IsScanning, st.TrackCount, st.SonosUnplayableCount, st.Phase, st.LastScanError, st.Note), RemoteApi.Json);
        });

        app.MapGet("/api/library/config", () => Results.Json(BuildLibraryConfig(state, null), RemoteApi.Json));

        app.MapPost("/api/library/config", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteLibraryConfigBody>(ctx).ConfigureAwait(false);
            if (body is null)
                return BadJson();
            var edits = (body.Roots ?? []).Select(r => new LibraryRootEdit(r.Path ?? "", r.InDaily));
            if (!LibraryPathRules.TryNormalize(edits, body.MasterRoot, out var roots, out var master, out var error))
                return Results.Json(BuildLibraryConfig(state, null, error), RemoteApi.Json, statusCode: StatusCodes.Status400BadRequest);

            var settings = state.Settings().EnsureShape();
            var distinct = DistinctMasters(settings);
            if (!LibraryPathRules.MasterEditAllowed(distinct, settings.MasterLibraryRoot, master))
            {
                return Results.Json(BuildLibraryConfig(
                    state,
                    null,
                    "This PC has different master folders for different library folders. Change that map on the PC."), RemoteApi.Json, statusCode: StatusCodes.Status400BadRequest);
            }

            settings.SonosLibraryRoots = roots.Select(r => r.Path).ToList();
            settings.DailyLibraryRoots = roots.Where(r => r.InDaily).Select(r => r.Path).ToList();
            settings.MasterLibraryRoot = master;
            if (distinct <= 1)
            {
                settings.MasterLibraryMappings = string.IsNullOrWhiteSpace(master)
                    ? []
                    : roots.Select(r => new MasterLibraryMapping { SonosPath = r.Path, MasterRoot = master }).ToList();
            }

            settings.EnsureShape();
            SaveSettings(state);
            return Results.Json(BuildLibraryConfig(state, "Saved library folders."), RemoteApi.Json);
        });

        app.MapPost("/api/library/discover", async (HttpContext ctx) =>
        {
            var lib = state.Library;
            if (lib is null)
                return Results.Json(BuildLibraryConfig(state, null, "Library service not available."), RemoteApi.Json);
            var (ok, message, _) = await lib.DiscoverRootsFromSonosAsync(ctx.RequestAborted).ConfigureAwait(false);
            return Results.Json(BuildLibraryConfig(state, ok ? message : null, ok ? null : message), RemoteApi.Json);
        });

        app.MapGet("/api/library/track", (HttpContext ctx) =>
        {
            var path = ctx.Request.Query["path"].ToString();
            var lib = state.Library;
            if (lib is null || string.IsNullOrWhiteSpace(path))
                return BadJson();
            var track = lib.GetTrack(path);
            if (track is null)
                return Results.Json(new RemoteCommandResponse(false, null, "Track not in cache."), RemoteApi.Json, statusCode: StatusCodes.Status404NotFound);
            var settings = state.Settings().EnsureShape();
            return Results.Json(new RemoteSearchResponse(true, 1, [ToTrack(track, settings)]), RemoteApi.Json);
        });

        app.MapPost("/api/library/rescan", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteRescanBody>(ctx).ConfigureAwait(false) ?? new RemoteRescanBody();
            var lib = state.Library;
            if (lib is null)
                return Results.Json(new RemoteCommandResponse(false, null, "Library service not available."), RemoteApi.Json);
            var (started, message) = lib.RequestRescan(body.ForceAll, body.RediscoverRoots);
            return Results.Json(new RemoteCommandResponse(started, message, started ? null : message), RemoteApi.Json);
        });

        app.MapGet("/api/tags", () =>
        {
            var settings = state.Settings().EnsureShape();
            var tags = settings.Tags
                .Where(t => !string.IsNullOrWhiteSpace(t.Key))
                .Select(t => new RemoteTagDto(t.Key, string.IsNullOrWhiteSpace(t.Label) ? t.Key : t.Label))
                .ToList();
            return Results.Json(new RemoteTagsResponse(true, tags), RemoteApi.Json);
        });

        app.MapPost("/api/tags", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteTagCreateBody>(ctx).ConfigureAwait(false);
            var settings = state.Settings().EnsureShape();
            var tag = settings.AddTag(body?.Label ?? "");
            if (tag is null)
                return Results.Json(new RemoteCommandResponse(false, null, "Label is required."), RemoteApi.Json, statusCode: StatusCodes.Status400BadRequest);
            SaveSettings(state);
            return Results.Json(new RemoteCommandResponse(true, tag.Label, null), RemoteApi.Json);
        });

        app.MapPost("/api/tags/rename", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteTagRenameBody>(ctx).ConfigureAwait(false);
            var settings = state.Settings().EnsureShape();
            if (body is null || !settings.RenameTag(body.Key ?? "", body.Label ?? ""))
                return Results.Json(new RemoteCommandResponse(false, null, "Unknown key or empty label."), RemoteApi.Json, statusCode: StatusCodes.Status400BadRequest);
            SaveSettings(state);
            return Results.Json(new RemoteCommandResponse(true, body.Label?.Trim(), null), RemoteApi.Json);
        });

        app.MapPost("/api/tags/delete", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteKeyBody>(ctx).ConfigureAwait(false);
            var key = body?.Key?.Trim();
            if (string.IsNullOrWhiteSpace(key))
                return BadJson();
            var settings = state.Settings().EnsureShape();
            var def = settings.FindTag(key);
            TagPurgeResult? purge = state.Library?.PurgeTagKey(key);
            if (!settings.RemoveTag(key) && def is null)
                return Results.Json(new RemoteCommandResponse(false, null, "Unknown tag key."), RemoteApi.Json, statusCode: StatusCodes.Status400BadRequest);
            SaveSettings(state);
            var message = purge is null ? "Deleted" : purge.Message;
            return Results.Json(new RemoteCommandResponse(purge?.Ok != false, message, purge?.Ok == false ? purge.Message : null), RemoteApi.Json);
        });

        app.MapPost("/api/tracks/tags", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteTagToggleBody>(ctx).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body?.Path) || string.IsNullOrWhiteSpace(body.Key) || state.Library is null)
                return BadJson();
            var result = state.Library.SetTagFlag(body.Path.Trim(), body.Key.Trim(), body.ForceEnable);
            return Results.Json(new RemoteCommandResponse(result.Ok, result.Message, result.Ok ? null : result.Error ?? result.Message), RemoteApi.Json);
        });

        app.MapGet("/api/now/tags", () => Results.Json(DescribeNowTags(state), RemoteApi.Json));

        app.MapPost("/api/now/tags", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteKeyBody>(ctx).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body?.Key))
                return BadJson();
            if (state.Library is null)
                return Results.Json(new RemoteCommandResponse(false, null, NowPlayingTagTarget.LibraryUnavailable), RemoteApi.Json);
            var described = DescribeNowTags(state);
            if (!described.CanTag || string.IsNullOrWhiteSpace(described.Path))
                return Results.Json(new RemoteCommandResponse(false, null, described.Message ?? NowPlayingTagTarget.NotInLibrary), RemoteApi.Json);
            var result = state.Library.SetTagFlag(described.Path, body.Key.Trim(), null);
            return Results.Json(new RemoteCommandResponse(result.Ok, result.Message, result.Ok ? null : result.Error ?? result.Message), RemoteApi.Json);
        });

        app.MapPost("/api/tracks/tags/set", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteTagSetBody>(ctx).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body?.Path) || body.TagKeys is null || state.Library is null)
                return BadJson();
            var updateMaster = state.Settings().EnsureShape().TagUpdateMasterDefault;
            var result = state.Library.SetTags(body.Path.Trim(), new TrackTagUpdate { TagKeys = body.TagKeys }, updateMaster: updateMaster);
            return Results.Json(new RemoteCommandResponse(result.Ok, result.Message, result.Ok ? null : result.Error ?? result.Message), RemoteApi.Json);
        });

        app.MapGet("/api/reports/songs", (HttpContext ctx) =>
        {
            var (limit, offset) = Page(ctx, 40, 200);
            var rows = state.Sonos.Activity.SearchSongs(ctx.Request.Query["q"].ToString(), limit + offset);
            var page = rows.Skip(offset).Take(limit).Select(r => new RemoteSongStatDto(
                r.TrackKey, r.Title, r.Artist, r.PlayCount, r.SkipCount, r.LastPlayedLocal)).ToList();
            return Results.Json(new RemoteSongsResponse(true, page), RemoteApi.Json);
        });

        app.MapGet("/api/reports/plays", (HttpContext ctx) =>
        {
            var key = ctx.Request.Query["trackKey"].ToString();
            var (limit, offset) = Page(ctx, 40, 200);
            var rows = state.Sonos.Activity.PlaysForSong(key, limit, offset);
            return Results.Json(new RemotePlaysResponse(true, rows.Select(ToPlay).ToList()), RemoteApi.Json);
        });

        app.MapGet("/api/reports/music", (HttpContext ctx) =>
        {
            var (limit, offset) = Page(ctx, 40, 200);
            DateTime? from = ParseDay(ctx.Request.Query["from"]);
            DateTime? to = ParseDay(ctx.Request.Query["to"]);
            var skipped = string.Equals(ctx.Request.Query["skippedOnly"], "true", StringComparison.OrdinalIgnoreCase);
            var report = state.Sonos.Activity.QueryMusic(from, to, skipped, limit, offset);
            return Results.Json(new RemoteMusicResponse(
                true,
                report.Plays.Select(ToPlay).ToList(),
                report.MostPlayed.Select(ToRank).ToList(),
                report.MostSkipped.Select(ToRank).ToList(),
                report.RecentlyPlayed.Select(ToRank).ToList()), RemoteApi.Json);
        });

        app.MapGet("/api/reports/events", (HttpContext ctx) =>
        {
            var (limit, offset) = Page(ctx, 40, 200);
            var category = NullIfEmpty(ctx.Request.Query["category"]);
            var kind = NullIfEmpty(ctx.Request.Query["kind"]);
            var rows = state.Sonos.Activity.QueryEvents(category, kind, limit, offset);
            var kinds = state.Sonos.Activity.EventKinds(category);
            var events = rows.Select(e => new RemoteEventDto(e.Id, e.WhenLocal, e.CategoryLabel, e.KindLabel, e.Summary, e.Zone)).ToList();
            return Results.Json(new RemoteEventsResponse(true, events, kinds.ToList()), RemoteApi.Json);
        });

        app.MapGet("/api/heard", () =>
        {
            var rows = state.Sonos.Heard.GetRecent(40).Select(t => new RemoteHeardDto(
                t.Title ?? "",
                t.Artist ?? "",
                t.Source ?? "",
                t.Plays,
                t.LastUtc.ToLocalTime().ToString("g"))).ToList();
            return Results.Json(new RemoteHeardResponse(true, rows), RemoteApi.Json);
        });

        app.MapGet("/api/logs", (HttpContext ctx) =>
        {
            var max = 80;
            if (int.TryParse(ctx.Request.Query["max"], out var parsed))
                max = Math.Clamp(parsed, 1, 200);
            var lines = AppLog.GetRecentText(max)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.TrimEnd('\r'))
                .ToList();
            return Results.Json(new RemoteLogsResponse(true, lines), RemoteApi.Json);
        });

        app.MapGet("/api/settings", () => Results.Json(BuildSettings(state), RemoteApi.Json));

        app.MapPost("/api/settings", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteSettingsBody>(ctx).ConfigureAwait(false);
            if (body is null)
                return BadJson();
            var error = RemoteSettingsRules.Validate(body);
            if (error is not null)
                return Results.Json(new RemoteCommandResponse(false, null, error), RemoteApi.Json, statusCode: StatusCodes.Status400BadRequest);
            if (body.ControlShuffleSource is not null
                && body.ControlShuffleSource.Trim().StartsWith("folder:", StringComparison.OrdinalIgnoreCase))
            {
                var path = body.ControlShuffleSource.Trim()["folder:".Length..].Trim().TrimEnd('\\', '/');
                var settingsCheck = state.Settings().EnsureShape();
                var known = settingsCheck.SonosLibraryRoots.Any(r =>
                    string.Equals(r.Trim().TrimEnd('\\', '/'), path, StringComparison.OrdinalIgnoreCase));
                if (!known)
                    return Results.Json(new RemoteCommandResponse(false, null, "Folder is not a library root."), RemoteApi.Json, statusCode: StatusCodes.Status400BadRequest);
            }

            ApplySettings(state.Settings().EnsureShape(), body);
            SaveSettings(state);
            return Results.Json(new RemoteCommandResponse(true, "Saved", null), RemoteApi.Json);
        });

        app.MapPost("/api/wake/now", async (HttpContext ctx) =>
        {
            if (state.Wake is null)
                return Results.Json(new RemoteCommandResponse(false, null, "Wake is not available."), RemoteApi.Json);
            try
            {
                await state.Wake.TriggerNowAsync().ConfigureAwait(false);
                return Results.Json(new RemoteCommandResponse(true, "Wake started", null), RemoteApi.Json);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Remote wake now failed", ex);
                return Results.Json(new RemoteCommandResponse(false, null, ex.Message), RemoteApi.Json);
            }
        });

        // Delete track from the phone. Preview lists the files; delete takes the previewed path.
        app.MapGet("/api/now/delete", async () =>
            Results.Json(await PreviewPlayingDeleteAsync(state).ConfigureAwait(false), RemoteApi.Json));

        app.MapPost("/api/now/delete", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteDeleteBody>(ctx).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body?.Path))
                return BadJson();
            return Results.Json(await DeletePlayingAsync(state, body.Path.Trim()).ConfigureAwait(false), RemoteApi.Json);
        });

        app.MapGet("/api/library/delete", (HttpContext ctx) =>
            Results.Json(PreviewLibraryDelete(state, ctx.Request.Query["path"].ToString()), RemoteApi.Json));

        app.MapPost("/api/library/delete", async (HttpContext ctx) =>
        {
            var body = await ReadJson<RemoteDeleteBody>(ctx).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body?.Path))
                return BadJson();
            return Results.Json(DeleteLibrary(state, body.Path.Trim()), RemoteApi.Json);
        });

        _ = hooks;
    }

    /// <summary>
    /// Playing track for Delete track. Live fetch first, like the PC Control trash button and hotkey,
    /// falling back to the last now-playing snapshot.
    /// </summary>
    private static async Task<NowPlaying?> PlayingForDeleteAsync(HotSonosMcpState state)
    {
        NowPlaying? np = null;
        try
        {
            var live = await state.Sonos.FetchNowPlayingAsync().ConfigureAwait(false);
            if (live is not null && !live.IsEmpty)
                np = live;
        }
        catch (Exception ex)
        {
            AppLog.Warn("Remote delete track: live now-playing fetch failed", ex);
        }

        if (np is null && state.GetLastNowPlaying() is { IsEmpty: false } cached)
            np = cached;
        return np;
    }

    private static RemoteDeletePreviewResponse CannotDelete(string message) =>
        new(true, false, null, null, null, null, message);

    private static async Task<RemoteDeletePreviewResponse> PreviewPlayingDeleteAsync(HotSonosMcpState state)
    {
        if (state.Library is null)
            return CannotDelete(DeleteTrackCopy.LibraryUnavailable);

        var np = await PlayingForDeleteAsync(state).ConfigureAwait(false);
        if (np is null || string.IsNullOrWhiteSpace(np.TrackUri))
            return CannotDelete(DeleteTrackCopy.NothingPlaying);

        var track = state.Library.ResolvePlayingLibraryTrack(np.TrackUri);
        if (string.IsNullOrWhiteSpace(track?.Path))
            return CannotDelete(DeleteTrackCopy.NotLibraryTrack);

        var preview = state.Library.PreviewDelete(track!.Path);
        if (!preview.Ok)
            return CannotDelete(preview.Error ?? DeleteTrackCopy.NotLibraryTrack);

        var title = string.IsNullOrWhiteSpace(np.Title) ? (track.Title ?? preview.Title) : np.Title;
        var artist = string.IsNullOrWhiteSpace(np.Artist) ? (track.Artist ?? preview.Artist) : np.Artist;
        return new RemoteDeletePreviewResponse(true, true, preview.Path, preview.MasterPath, title, artist, null);
    }

    private static RemoteDeletePreviewResponse PreviewLibraryDelete(HotSonosMcpState state, string? path)
    {
        if (state.Library is null)
            return CannotDelete(DeleteTrackCopy.LibraryUnavailable);
        if (string.IsNullOrWhiteSpace(path))
            return CannotDelete("path is required");

        var preview = state.Library.PreviewDelete(path);
        if (!preview.Ok)
            return CannotDelete((preview.Error ?? "x"));

        var title = string.IsNullOrWhiteSpace(preview.Title) ? System.IO.Path.GetFileName(preview.Path) : preview.Title;
        return new RemoteDeletePreviewResponse(true, true, preview.Path, preview.MasterPath, title, preview.Artist, null);
    }

    /// <summary>
    /// Delete the playing library track the phone confirmed. Refuses when the playing track changed
    /// since the preview. Skips to the next track first, then deletes, as the PC does.
    /// </summary>
    private static async Task<RemoteDeleteResponse> DeletePlayingAsync(HotSonosMcpState state, string expectedPath)
    {
        var preview = await PreviewPlayingDeleteAsync(state).ConfigureAwait(false);
        if (!preview.CanDelete || string.IsNullOrWhiteSpace(preview.Path))
            return new RemoteDeleteResponse(false, null, preview.Message ?? DeleteTrackCopy.NotLibraryTrack, null, false, false, null);

        if (!SamePath(preview.Path, expectedPath))
            return new RemoteDeleteResponse(false, null, DeleteTrackCopy.TrackChanged, preview.Path, false, false, null);

        // Skip past this track so Sonos isn't holding the file open as hard.
        try
        {
            await state.ExecuteActionAsync(HotsonosAction.Next).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Remote next before delete failed (continuing)", ex);
        }

        return ToDeleteResponse(state.Library!.DeleteTrack(preview.Path, deleteMaster: true));
    }

    /// <summary>Delete one Library track, as the PC Library tab does (no skip).</summary>
    private static RemoteDeleteResponse DeleteLibrary(HotSonosMcpState state, string path)
    {
        if (state.Library is null)
            return new RemoteDeleteResponse(false, null, DeleteTrackCopy.LibraryUnavailable, path, false, false, null);

        var preview = state.Library.PreviewDelete(path);
        if (!preview.Ok)
            return new RemoteDeleteResponse(false, null, preview.Error ?? "Not a deletable library track.", path, false, false, null);

        return ToDeleteResponse(state.Library.DeleteTrack(preview.Path, deleteMaster: true));
    }

    private static RemoteDeleteResponse ToDeleteResponse(TrackDeleteResult result) =>
        new(result.Ok, result.Message, result.Ok ? null : result.Error ?? result.Message,
            result.Path, result.SonosDeleted, result.MasterDeleted, result.MasterDeleted ? result.MasterPath : null);

    private static bool SamePath(string a, string b)
    {
        static string Norm(string p)
        {
            p = p.Trim();
            try { p = System.IO.Path.GetFullPath(p); } catch { /* keep */ }
            return p.TrimEnd('\\');
        }

        return string.Equals(Norm(a), Norm(b), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string?> StartControlShuffleAsync(HotSonosMcpState state, CancellationToken ct)
    {
        var settings = state.Settings().EnsureShape();
        var token = (settings.ControlShuffleSource ?? AppSettings.ControlShuffleAll).Trim();
        if (string.IsNullOrEmpty(token)
            || token.Equals(AppSettings.ControlShuffleAll, StringComparison.OrdinalIgnoreCase))
            return await state.ExecuteActionAsync(HotsonosAction.ShuffleLibrary).ConfigureAwait(false);

        if (AppSettings.TryParseFolderShuffleToken(token, out var folder) && state.PlayLibraryFolderAsync is not null)
            return await state.PlayLibraryFolderAsync(folder, true, ct).ConfigureAwait(false);

        if (token.StartsWith(AppSettings.ControlShuffleTagPrefix, StringComparison.OrdinalIgnoreCase)
            && state.PlayTaggedTracksAsync is not null)
            return await state.PlayTaggedTracksAsync(token[AppSettings.ControlShuffleTagPrefix.Length..].Trim(), true, ct).ConfigureAwait(false);

        if (token.StartsWith(AppSettings.ControlShuffleGenrePrefix, StringComparison.OrdinalIgnoreCase)
            && state.PlayGenreTracksAsync is not null)
            return await state.PlayGenreTracksAsync(token[AppSettings.ControlShuffleGenrePrefix.Length..].Trim(), true, ct).ConfigureAwait(false);

        return await state.ExecuteActionAsync(HotsonosAction.ShuffleLibrary).ConfigureAwait(false);
    }

    private static void ApplySettings(AppSettings settings, RemoteSettingsBody body)
    {
        if (body.VolumeStep is int step) settings.VolumeStep = step;
        if (body.LevelVolumePercent is int level) settings.LevelVolumePercent = level;
        if (body.KeepHouseGrouped is bool keep) settings.KeepHouseGrouped = keep;
        if (body.NightlyResetEnabled is bool nightly) settings.NightlyResetEnabled = nightly;
        if (body.NightlyResetMinutes is int nightlyAt) settings.NightlyResetMinutes = nightlyAt;
        if (body.NightlyResetReshuffle is bool reshuffle) settings.NightlyResetReshuffle = reshuffle;
        if (body.WakeEnabled is bool wake) settings.WakeEnabled = wake;
        if (body.WakeMinutes is int wakeAt) settings.WakeMinutes = wakeAt;
        if (body.WakeDaysMask is int days) settings.WakeDaysMask = days;
        if (body.WakeRoom is not null) settings.WakeRoom = string.IsNullOrWhiteSpace(body.WakeRoom) ? null : body.WakeRoom.Trim();
        if (body.WakeSource is not null) settings.WakeSource = RemoteSettingsRules.CanonicalWakeSource(body.WakeSource);
        if (body.WakeFavoriteName is not null) settings.WakeFavoriteName = string.IsNullOrWhiteSpace(body.WakeFavoriteName) ? null : body.WakeFavoriteName.Trim();
        if (body.WakeStartVolume is int start) settings.WakeStartVolume = start;
        if (body.WakeEndVolume is int end) settings.WakeEndVolume = end;
        if (body.WakeVolumeStep is int wstep) settings.WakeVolumeStep = wstep;
        if (body.WakeStepIntervalMinutes is int interval) settings.WakeStepIntervalMinutes = interval;
        if (body.WakeExpandToHouse is bool expand) settings.WakeExpandToHouse = expand;
        if (body.GenaEnabled is bool gena) settings.GenaEnabled = gena;
        if (body.ShowGenres is bool genres) settings.ShowGenresInPlaySources = genres;
        if (body.ShuffleExcludePlayed is bool exclude) settings.ShuffleExcludePlayed = exclude;
        if (body.ShuffleAutoTopUp is bool topUp) settings.ShuffleAutoTopUp = topUp;
        if (body.ContinueAfterSpecial is bool cont) settings.ContinueLibraryShuffleAfterSpecialPlay = cont;
        if (body.ShuffleArtistSpread is bool spread) settings.ShuffleArtistSpread = spread;
        if (body.ShuffleQueueTracks is int queue) settings.ShuffleQueueTracks = queue;
        if (body.ShuffleTopUpTracks is int top) settings.ShuffleTopUpTracks = top;
        if (body.ShuffleHistoryDays is int history) settings.ShuffleHistoryDays = history;
        if (body.ShuffleTopUpWhenRemaining is int remaining) settings.ShuffleTopUpWhenRemaining = remaining;
        if (body.TagUpdateMaster is bool master) settings.TagUpdateMasterDefault = master;
        if (body.ControlShuffleSource is not null) settings.ControlShuffleSource = body.ControlShuffleSource.Trim();
        if (body.PreferredCoordinator is not null)
            settings.PreferredHouseCoordinatorRoom = string.IsNullOrWhiteSpace(body.PreferredCoordinator) ? null : body.PreferredCoordinator.Trim();
    }

    private static int DistinctMasters(AppSettings settings) =>
        (settings.MasterLibraryMappings ?? [])
            .Select(m => m.MasterRoot)
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim().TrimEnd('\\', '/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

    private static RemoteLibraryConfigResponse BuildLibraryConfig(HotSonosMcpState state, string? note, string? error = null)
    {
        var settings = state.Settings().EnsureShape();
        var daily = settings.GetEffectiveDailyLibraryRoots();
        var roots = settings.SonosLibraryRoots.Select(path =>
        {
            var trimmed = path.Trim().TrimEnd('\\', '/');
            var inDaily = daily.Any(d => string.Equals(d.Trim().TrimEnd('\\', '/'), trimmed, StringComparison.OrdinalIgnoreCase));
            return new RemoteLibraryRootDto(trimmed, inDaily);
        }).ToList();
        var st = state.Library?.GetStatus();
        var distinct = DistinctMasters(settings);
        var mapNote = distinct > 1
            ? "This PC has different master folders per library folder. The phone shows the first. The full map stays on the PC."
            : null;
        var combined = string.Join(" ", new[] { note, mapNote }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return new RemoteLibraryConfigResponse(
            error is null,
            roots,
            settings.MasterLibraryRoot,
            distinct,
            st?.IsScanning == true,
            st?.TrackCount ?? 0,
            st?.Phase,
            st?.LastScanError,
            string.IsNullOrWhiteSpace(combined) ? null : combined,
            error);
    }

    private static RemoteSettingsResponse BuildSettings(HotSonosMcpState state)
    {
        var s = state.Settings().EnsureShape();
        var source = (s.ControlShuffleSource ?? "all").Trim();
        return new RemoteSettingsResponse(
            true,
            s.VolumeStep,
            s.LevelVolumePercent,
            s.KeepHouseGrouped,
            s.NightlyResetEnabled,
            s.NightlyResetMinutes,
            s.NightlyResetReshuffle,
            s.WakeEnabled,
            s.WakeMinutes,
            s.WakeDaysMask,
            s.WakeRoom,
            s.WakeSource,
            s.WakeFavoriteName,
            s.WakeStartVolume,
            s.WakeEndVolume,
            s.WakeVolumeStep,
            s.WakeStepIntervalMinutes,
            s.WakeExpandToHouse,
            state.Wake?.IsActive == true,
            s.GenaEnabled,
            s.ShowGenresInPlaySources,
            s.ShuffleExcludePlayed,
            s.ShuffleAutoTopUp,
            s.ContinueLibraryShuffleAfterSpecialPlay,
            s.ShuffleArtistSpread,
            s.ShuffleQueueTracks,
            s.ShuffleTopUpTracks,
            s.ShuffleHistoryDays,
            s.ShuffleTopUpWhenRemaining,
            s.TagUpdateMasterDefault,
            source,
            DescribeShuffleSource(s, source),
            s.PreferredHouseCoordinatorRoom);
    }

    private static async Task<RemoteTopologyResponse> BuildTopologyAsync(HotSonosMcpState state, CancellationToken ct)
    {
        // Rooms pull-to-refresh and a grouping change both hit this route. Read ZoneGroupState
        // first so the cards are not the snapshot left by the last heartbeat.
        await state.Sonos.PullZoneGroupStateAsync(ct, wait: true).ConfigureAwait(false);
        var settings = state.Settings().EnsureShape();
        var snap = state.Sonos.LastTopology;
        var members = snap?.Members.Select(m => new RemoteMemberDto(
            m.RoomName,
            m.IpAddress,
            m.Uuid,
            m.Invisible,
            m.ChannelRole,
            m.ProductName,
            m.IsCoordinator,
            m.GroupId)).ToList() ?? [];
        var coordinators = state.Sonos.GetCoordinatorCandidates()
            .Select(c => new RemoteCoordinatorDto(c.Room, c.Ip, c.IsLeading))
            .ToList();
        var grouping = GroupingDisplay.From(state.Sonos, settings);
        IReadOnlyDictionary<string, string> play = new Dictionary<string, string>();
        if (snap is { Members.Count: > 0 })
        {
            try
            {
                play = await state.Sonos.ReadGroupPlayStatesAsync(ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                play = new Dictionary<string, string>();
            }
        }

        return new RemoteTopologyResponse(
            true,
            state.Sonos.ActiveRoom,
            settings.PreferredHouseCoordinatorRoom,
            settings.KeepHouseGrouped,
            state.Sonos.Groups.Select(g => new RemoteGroupDto(g.CoordinatorRoom, g.DisplayName, g.MemberCount)).ToList(),
            members,
            coordinators,
            state.Sonos.OfflineSpeakers.ToList(),
            snap?.VanishedRooms.ToList() ?? [],
            snap is null ? "No topology snapshot yet." : null,
            grouping.Summary,
            grouping.PresetLabel,
            grouping.MatchesDaily,
            TopologyCards(snap, play));
    }

    private static List<RemoteTopologyGroupDto> TopologyCards(
        SonosTopologySnapshot? snap,
        IReadOnlyDictionary<string, string> play)
    {
        var inputs = snap?.Members.Select(m => new TopologyMemberInput(
            m.RoomName,
            m.GroupId,
            m.IsCoordinator,
            m.Invisible,
            m.ChannelRole,
            m.ProductName)) ?? [];
        return TopologyLayout.Map(inputs)
            .Select(card => new RemoteTopologyGroupDto(
                card.GroupId,
                card.CoordinatorRoom,
                card.Ungrouped,
                play.TryGetValue(card.GroupId, out var state) ? state : "Unknown",
                card.Rooms.Select(r => new RemoteTopologyRoomDto(r.Room, r.IsCoordinator, r.Folded)).ToList()))
            .ToList();
    }

    private static RemoteLayoutsResponse BuildLayouts(HotSonosMcpState state)
    {
        var settings = state.Settings().EnsureShape();
        var rooms = state.Sonos.LastTopology?.Members
            .Where(m => !m.Invisible)
            .Select(m => m.RoomName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
        var layouts = settings.SpeakerLayouts.Select(l => new RemoteLayoutDto(
            l.Id,
            l.Name,
            l.Rooms.Select(r => r.RoomName).ToList(),
            SonosBonding.SubHostRoom(l))).ToList();
        return new RemoteLayoutsResponse(true, layouts, rooms, null);
    }

    private static RemoteDailyGroupsResponse BuildDaily(HotSonosMcpState state)
    {
        var settings = state.Settings().EnsureShape();
        var model = CaptureDaily(settings);
        var active = DailyGroupLogic.ActivePresetName(model);
        var known = KnownRooms(state);
        var presets = model.Presets.Select(p => new RemotePresetDto(
            p.Name,
            p.Rooms,
            !model.AllSpeakers && string.Equals(p.Name, active, StringComparison.OrdinalIgnoreCase))).ToList();
        return new RemoteDailyGroupsResponse(true, model.AllSpeakers, model.Rooms, known, presets, active, null);
    }

    private static List<string> KnownRooms(HotSonosMcpState state)
    {
        var rooms = state.Sonos.GetCoordinatorCandidates()
            .Select(c => c.Room)
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (rooms.Count == 0 && state.Sonos.LastTopology is { } snap)
        {
            rooms = snap.Members
                .Where(m => !m.Invisible && !string.IsNullOrWhiteSpace(m.RoomName))
                .Select(m => m.RoomName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return rooms;
    }

    private static RemoteNowTagsResponse DescribeNowTags(HotSonosMcpState state)
    {
        var settings = state.Settings().EnsureShape();
        var np = state.GetLastNowPlaying();
        var empty = np is null || np.IsEmpty;
        var missingUri = np is null || string.IsNullOrWhiteSpace(np.TrackUri);
        string? libraryPath = null;
        if (!empty && !missingUri && state.Library is not null)
            libraryPath = state.Library.FindBySonosUri(np!.TrackUri)?.Path;

        var (canTag, path, message) = NowPlayingTagTarget.Resolve(empty, missingUri, libraryPath);
        if (state.Library is null && !empty && !missingUri)
        {
            canTag = false;
            path = null;
            message = NowPlayingTagTarget.LibraryUnavailable;
        }

        var on = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (canTag && path is not null && state.Library is not null)
        {
            var track = state.Library.GetTrack(path);
            if (track is not null)
            {
                foreach (var key in track.TagKeys)
                {
                    if (!string.IsNullOrWhiteSpace(key))
                        on.Add(key);
                }
            }
        }

        var tags = settings.Tags
            .Where(t => !string.IsNullOrWhiteSpace(t.Key))
            .Select(t => new RemoteNowTagDto(
                t.Key,
                string.IsNullOrWhiteSpace(t.Label) ? t.Key : t.Label,
                on.Contains(t.Key)))
            .ToList();
        var title = np is null || string.IsNullOrWhiteSpace(np.Title) ? null : np.Title;
        return new RemoteNowTagsResponse(true, canTag, path, title, message, tags);
    }

    private static DailyGroupModel CaptureDaily(AppSettings settings) => new()
    {
        AllSpeakers = settings.DailyGroupAllSpeakers,
        Rooms = settings.DailyGroupRooms?.ToList() ?? [],
        Presets = (settings.DailySpeakerPresets ?? [])
            .Select(p => new DailyPresetModel { Name = p.Name, Rooms = p.Rooms?.ToList() ?? [] })
            .ToList(),
    };

    private static void StoreDaily(HotSonosMcpState state, DailyGroupModel model)
    {
        var settings = state.Settings().EnsureShape();
        settings.DailyGroupAllSpeakers = model.AllSpeakers;
        settings.DailyGroupRooms = model.Rooms.ToList();
        settings.DailySpeakerPresets = model.Presets
            .Select(p => new DailySpeakerPreset { Name = p.Name, Rooms = p.Rooms.ToList() })
            .ToList();
        SaveSettings(state);
    }

    private static void SaveSettings(HotSonosMcpState state)
    {
        try { state.PersistSettings?.Invoke(); }
        catch (Exception ex) { AppLog.Warn("Remote settings save failed", ex); }
        try { state.AfterSettingsChanged?.Invoke(); }
        catch (Exception ex) { AppLog.Warn("Remote settings refresh failed", ex); }
    }

    private static (string Room, string Ip)? FindZone(HotSonosMcpState state, string? room, string? ip)
    {
        var zones = state.Sonos.GetZoneEndpoints();
        foreach (var zone in zones)
        {
            if (!string.IsNullOrWhiteSpace(ip) && string.Equals(zone.Ip, ip.Trim(), StringComparison.OrdinalIgnoreCase))
                return zone;
            if (!string.IsNullOrWhiteSpace(room) && string.Equals(zone.Room, room.Trim(), StringComparison.OrdinalIgnoreCase))
                return zone;
        }

        return null;
    }

    /// <summary>Same order as Topology → Restart all: coordinator last, one reboot per IP.</summary>
    private static async Task<string> RebootAllAsync(HotSonosMcpState state, CancellationToken ct)
    {
        var snap = state.Sonos.LastTopology;
        if (snap is null || snap.Members.Count == 0)
            return "No topology yet. Refresh devices first.";

        var players = snap.Members
            .Where(m => !string.IsNullOrWhiteSpace(m.IpAddress))
            .GroupBy(m => m.IpAddress, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(m => m.IsCoordinator && !m.Invisible)
            .ThenBy(m => m.RoomName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var ok = 0;
        var skipped = new List<string>();
        foreach (var player in players)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await state.Sonos.RebootPlayerAsync(player.IpAddress, ct).ConfigureAwait(false);
                ok++;
            }
            catch (Exception ex)
            {
                skipped.Add(player.RoomName);
                AppLog.Warn($"Remote reboot {player.RoomName} failed", ex);
            }

            await Task.Delay(600, ct).ConfigureAwait(false);
        }

        var tail = skipped.Count == 0 ? "" : " Skipped: " + string.Join(", ", skipped) + ".";
        return $"Reboot requested for {ok}/{players.Count} speaker(s).{tail}";
    }

    private static string DescribeShuffleSource(AppSettings settings, string token)
    {
        if (token.Equals(AppSettings.ControlShuffleAll, StringComparison.OrdinalIgnoreCase))
            return "All · Music Library";
        if (AppSettings.TryParseFolderShuffleToken(token, out var folder))
        {
            var name = System.IO.Path.GetFileName(folder.TrimEnd('\\', '/'));
            return "Folder · " + (string.IsNullOrWhiteSpace(name) ? folder : name);
        }

        if (token.StartsWith(AppSettings.ControlShuffleTagPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var key = token[AppSettings.ControlShuffleTagPrefix.Length..].Trim();
            return "Tag · " + settings.TagLabel(key);
        }

        if (token.StartsWith(AppSettings.ControlShuffleGenrePrefix, StringComparison.OrdinalIgnoreCase))
            return "Genre · " + token[AppSettings.ControlShuffleGenrePrefix.Length..].Trim();
        return token;
    }

    private static RemoteTrackDto ToTrack(LibraryTrack t, AppSettings settings) => new(
        t.Path, t.Title, t.Artist, t.Album, t.Genre, t.FormatTagLabels(settings.TagLabel));

    private static RemotePlayRowDto ToPlay(HotSonos.Activity.PlaySessionRow r) => new(
        r.TrackKey, r.Title, r.Artist, r.WhenLocal, r.Zone, r.OutcomeLabel, r.TriggerLabel, r.Listened, r.Length);

    private static RemoteRankDto ToRank(HotSonos.Activity.RankedSongRow r) =>
        new(r.Title, r.Artist, r.Count, r.Label);

    private static (int Limit, int Offset) Page(HttpContext ctx, int fallback, int max)
    {
        var limit = fallback;
        if (int.TryParse(ctx.Request.Query["limit"], out var parsed))
            limit = Math.Clamp(parsed, 1, max);
        var offset = 0;
        if (int.TryParse(ctx.Request.Query["offset"], out var parsedOffset) && parsedOffset > 0)
            offset = parsedOffset;
        return (limit, offset);
    }

    private static DateTime? ParseDay(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        return DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day)
            ? day.Date
            : null;
    }

    private static string? NullIfEmpty(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
