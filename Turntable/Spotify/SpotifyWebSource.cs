using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Turntable.Playback;

namespace Turntable.Spotify;

public sealed record SpotifyPlaylist(string Name, string Uri, string Owner);
public sealed record SpotifyTrack(string Name, string Uri, string Artists, string Album, TimeSpan Duration);
public sealed record SpotifyDevice(string Id, string Name, string Type, bool IsActive, int? Volume);

/// <summary>Polls the Spotify Web API player endpoint and exposes library features (playlists, search, devices).</summary>
internal sealed class SpotifyWebSource : IPlaybackSource
{
    private static readonly TimeSpan FastPoll = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan SlowPoll = TimeSpan.FromSeconds(5);

    private readonly Configuration config;
    private readonly HttpClient imageHttp = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly SemaphoreSlim wake = new(0);
    private readonly CancellationTokenSource cts = new();
    private readonly Task loop;
    private volatile PlaybackState? state;
    private bool profileRequested;

    public SpotifyWebSource(Configuration config)
    {
        this.config = config;
        Client = new SpotifyClient(config);
        loop = Task.Run(() => RunAsync(cts.Token));
    }

    public SpotifyClient Client { get; }
    public string Name => "Spotify Web API";
    public PlaybackState? State => state;

    /// <summary>Set by the UI each frame; polls faster while the player is visible.</summary>
    public bool FastPolling { get; set; }

    public string? LastPollError { get; private set; }

    private bool Enabled => Client.IsAuthenticated && config.SourceMode != SourceMode.MediaSessionOnly;

    #region Polling

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var delay = FastPolling ? FastPoll : SlowPoll;
            if (!Enabled)
            {
                state = null;
                profileRequested = false;
            }
            else if (DateTime.UtcNow < Client.RateLimitedUntilUtc)
            {
                delay = Client.RateLimitedUntilUtc - DateTime.UtcNow;
            }
            else
            {
                try
                {
                    if (!profileRequested)
                    {
                        profileRequested = true;
                        await Client.LoadProfileAsync(ct);
                    }

                    await RefreshAsync(ct);
                    LastPollError = null;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Plugin.Log.Debug(ex, "Spotify poll failed");
                    LastPollError = ex.Message;
                    state = null;
                    delay = SlowPoll;
                }
            }

            try { await wake.WaitAsync(delay, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Refresh soon, giving Spotify a moment to apply the command we just sent.</summary>
    private void RefreshSoon()
    {
        _ = Task.Delay(350).ContinueWith(_ =>
        {
            try { wake.Release(); } catch (ObjectDisposedException) { }
        }, TaskScheduler.Default);
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        using var doc = await Client.GetJsonAsync("me/player?additional_types=episode", ct);
        if (doc == null)
        {
            state = null; // 204: nothing playing on any device.
            return;
        }

        var root = doc.RootElement;
        var device = root.TryGetProperty("device", out var d) && d.ValueKind == JsonValueKind.Object ? d : default;
        var item = root.TryGetProperty("item", out var i) && i.ValueKind == JsonValueKind.Object ? i : default;

        string title, artist = string.Empty, album = string.Empty;
        string? artUrl = null;
        var duration = TimeSpan.Zero;

        if (item.ValueKind == JsonValueKind.Object)
        {
            title = Str(item, "name");
            duration = TimeSpan.FromMilliseconds(Num(item, "duration_ms") ?? 0);
            if (item.TryGetProperty("artists", out var artists) && artists.ValueKind == JsonValueKind.Array)
            {
                artist = JoinArtists(artists);
                if (item.TryGetProperty("album", out var alb) && alb.ValueKind == JsonValueKind.Object)
                {
                    album = Str(alb, "name");
                    artUrl = PickImage(alb);
                }
            }
            else if (item.TryGetProperty("show", out var show) && show.ValueKind == JsonValueKind.Object)
            {
                artist = Str(show, "publisher");
                album = Str(show, "name");
                artUrl = PickImage(item) ?? PickImage(show);
            }
        }
        else
        {
            title = Str(root, "currently_playing_type") == "ad" ? "Advertisement" : "Unknown track";
        }

        var caps = PlaybackCapabilities.PlayPause | PlaybackCapabilities.Next | PlaybackCapabilities.Previous |
                   PlaybackCapabilities.Seek | PlaybackCapabilities.Shuffle | PlaybackCapabilities.Repeat;
        int? volume = null;
        if (device.ValueKind == JsonValueKind.Object)
        {
            volume = Num(device, "volume_percent") is { } v ? (int)v : null;
            var supportsVolume = !device.TryGetProperty("supports_volume", out var sv) || sv.ValueKind != JsonValueKind.False;
            if (volume != null && supportsVolume)
                caps |= PlaybackCapabilities.Volume;
        }

        if (root.TryGetProperty("actions", out var actions) &&
            actions.TryGetProperty("disallows", out var disallows) && disallows.ValueKind == JsonValueKind.Object)
        {
            if (Flag(disallows, "skipping_next")) caps &= ~PlaybackCapabilities.Next;
            if (Flag(disallows, "skipping_prev")) caps &= ~PlaybackCapabilities.Previous;
            if (Flag(disallows, "seeking")) caps &= ~PlaybackCapabilities.Seek;
            if (Flag(disallows, "toggling_shuffle")) caps &= ~PlaybackCapabilities.Shuffle;
            if (Flag(disallows, "toggling_repeat_context") && Flag(disallows, "toggling_repeat_track")) caps &= ~PlaybackCapabilities.Repeat;
        }

        state = new PlaybackState
        {
            Title = title,
            Artist = artist,
            Album = album,
            IsPlaying = root.TryGetProperty("is_playing", out var p) && p.ValueKind == JsonValueKind.True,
            Position = TimeSpan.FromMilliseconds(Num(root, "progress_ms") ?? 0),
            Duration = duration,
            SampledAtUtc = DateTime.UtcNow,
            Volume = volume,
            Shuffle = root.TryGetProperty("shuffle_state", out var sh) ? sh.ValueKind == JsonValueKind.True : null,
            Repeat = Str(root, "repeat_state") switch
            {
                "track" => RepeatMode.Track,
                "context" => RepeatMode.Context,
                "off" => RepeatMode.Off,
                _ => null,
            },
            ArtworkKey = artUrl,
            Device = device.ValueKind == JsonValueKind.Object ? Str(device, "name") : null,
            Capabilities = caps,
        };
    }

    #endregion

    #region Playback commands

    private void Optimistic(Func<PlaybackState, PlaybackState> update)
    {
        if (state is { } s)
            state = update(s);
    }

    private async Task Command(HttpMethod method, string path, object? body = null)
    {
        try
        {
            await Client.SendCommandAsync(method, path, body);
        }
        finally
        {
            RefreshSoon();
        }
    }

    public Task PlayAsync() => PlayInternalAsync(null);
    public Task PlayContextAsync(string contextUri) => PlayInternalAsync(new { context_uri = contextUri });
    public Task PlayTracksAsync(IEnumerable<string> uris) => PlayInternalAsync(new { uris = uris.ToArray() });

    private async Task PlayInternalAsync(object? body)
    {
        try
        {
            await Command(HttpMethod.Put, "me/player/play", body);
        }
        catch (SpotifyApiException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            // No active device: wake one up (prefer this computer) and retry there.
            var device = (await GetDevicesAsync()).OrderByDescending(x => x.Type == "Computer").FirstOrDefault()
                         ?? throw new InvalidOperationException("No Spotify device found. Open the Spotify app first.");
            await Command(HttpMethod.Put, $"me/player/play?device_id={Uri.EscapeDataString(device.Id)}", body);
        }

        Optimistic(s => s with { IsPlaying = true, SampledAtUtc = DateTime.UtcNow });
    }

    public async Task PauseAsync()
    {
        await Command(HttpMethod.Put, "me/player/pause");
        Optimistic(s => s with { IsPlaying = false, Position = s.CurrentPosition, SampledAtUtc = DateTime.UtcNow });
    }

    public Task NextAsync() => Command(HttpMethod.Post, "me/player/next");
    public Task PreviousAsync() => Command(HttpMethod.Post, "me/player/previous");

    public async Task SeekAsync(TimeSpan position)
    {
        await Command(HttpMethod.Put, $"me/player/seek?position_ms={(long)position.TotalMilliseconds}");
        Optimistic(s => s with { Position = position, SampledAtUtc = DateTime.UtcNow });
    }

    public async Task SetVolumeAsync(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        Optimistic(s => s with { Volume = percent });
        await Command(HttpMethod.Put, $"me/player/volume?volume_percent={percent}");
    }

    public async Task SetShuffleAsync(bool enabled)
    {
        Optimistic(s => s with { Shuffle = enabled });
        await Command(HttpMethod.Put, $"me/player/shuffle?state={(enabled ? "true" : "false")}");
    }

    public async Task SetRepeatAsync(RepeatMode mode)
    {
        Optimistic(s => s with { Repeat = mode });
        await Command(HttpMethod.Put, $"me/player/repeat?state={mode.ToString().ToLowerInvariant()}");
    }

    public Task QueueAsync(string uri) => Command(HttpMethod.Post, $"me/player/queue?uri={Uri.EscapeDataString(uri)}");

    public Task TransferAsync(string deviceId)
        => Command(HttpMethod.Put, "me/player", new { device_ids = new[] { deviceId }, play = state?.IsPlaying ?? true });

    #endregion

    #region Library

    public async Task<IReadOnlyList<SpotifyPlaylist>> GetPlaylistsAsync()
    {
        var result = new List<SpotifyPlaylist>();
        string? path = "me/playlists?limit=50";
        while (path != null && result.Count < 500)
        {
            using var doc = await Client.GetJsonAsync(path);
            if (doc == null)
                break;
            foreach (var p in Items(doc.RootElement))
            {
                var owner = p.TryGetProperty("owner", out var o) && o.ValueKind == JsonValueKind.Object ? Str(o, "display_name") : string.Empty;
                result.Add(new SpotifyPlaylist(Str(p, "name"), Str(p, "uri"), owner));
            }

            path = doc.RootElement.TryGetProperty("next", out var next) && next.GetString() is { } url && url.StartsWith("https://api.spotify.com/v1/")
                ? url["https://api.spotify.com/v1/".Length..]
                : null;
        }

        return result;
    }

    public async Task<IReadOnlyList<SpotifyTrack>> SearchTracksAsync(string query)
    {
        using var doc = await Client.GetJsonAsync($"search?type=track&limit=20&q={Uri.EscapeDataString(query)}");
        if (doc == null || !doc.RootElement.TryGetProperty("tracks", out var tracks))
            return [];

        return Items(tracks).Select(t => new SpotifyTrack(
            Str(t, "name"),
            Str(t, "uri"),
            t.TryGetProperty("artists", out var a) ? JoinArtists(a) : string.Empty,
            t.TryGetProperty("album", out var alb) && alb.ValueKind == JsonValueKind.Object ? Str(alb, "name") : string.Empty,
            TimeSpan.FromMilliseconds(Num(t, "duration_ms") ?? 0))).ToList();
    }

    public async Task<IReadOnlyList<SpotifyDevice>> GetDevicesAsync()
    {
        using var doc = await Client.GetJsonAsync("me/player/devices");
        if (doc == null || !doc.RootElement.TryGetProperty("devices", out var devices) || devices.ValueKind != JsonValueKind.Array)
            return [];

        return devices.EnumerateArray()
            .Where(x => x.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            .Select(x => new SpotifyDevice(Str(x, "id"), Str(x, "name"), Str(x, "type"),
                x.TryGetProperty("is_active", out var a) && a.ValueKind == JsonValueKind.True,
                Num(x, "volume_percent") is { } v ? (int)v : null))
            .ToList();
    }

    #endregion

    public async Task<byte[]?> FetchArtworkAsync(PlaybackState forState, CancellationToken ct)
    {
        if (forState.ArtworkKey is not { } url || !url.StartsWith("https://", StringComparison.Ordinal))
            return null;
        return await imageHttp.GetByteArrayAsync(url, ct);
    }

    #region JSON helpers

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static double? Num(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static bool Flag(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static string JoinArtists(JsonElement artists)
        => artists.ValueKind == JsonValueKind.Array
            ? string.Join(", ", artists.EnumerateArray().Select(a => Str(a, "name")).Where(n => n.Length > 0))
            : string.Empty;

    private static IEnumerable<JsonElement> Items(JsonElement page)
        => page.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object)
            : [];

    /// <summary>Picks the smallest image that is still at least 200px, which is plenty for the player.</summary>
    private static string? PickImage(JsonElement e)
    {
        if (!e.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array)
            return null;
        var list = images.EnumerateArray()
            .Select(img => (Url: Str(img, "url"), Size: Num(img, "width") ?? 0))
            .Where(x => x.Url.Length > 0)
            .ToList();
        if (list.Count == 0)
            return null;
        return (list.Where(x => x.Size >= 200).OrderBy(x => x.Size).FirstOrDefault() is { Url.Length: > 0 } best ? best : list[0]).Url;
    }

    #endregion

    public void Dispose()
    {
        cts.Cancel();
        try { loop.Wait(TimeSpan.FromSeconds(2)); } catch { /* shutting down */ }
        Client.Dispose();
        imageHttp.Dispose();
        wake.Dispose();
        cts.Dispose();
    }
}
