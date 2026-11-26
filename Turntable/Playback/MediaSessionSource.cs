using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Turntable.Playback;

/// <summary>
/// Controls whatever Spotify (or another player) reports to the Windows media overlay (SMTC).
/// Needs no account or setup, but can't do playlists, search or devices.
/// </summary>
internal sealed class MediaSessionSource : IPlaybackSource
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private const int VolumePollEvery = 4;

    private readonly Configuration config;
    private readonly CancellationTokenSource cts = new();
    private readonly Task loop;

    private GlobalSystemMediaTransportControlsSessionManager? manager;
    private GlobalSystemMediaTransportControlsSession? session;
    private bool sessionIsSpotify;
    private IRandomAccessStreamReference? thumbnail;
    private int tick;
    private int? lastVolume;
    private volatile PlaybackState? state;

    public MediaSessionSource(Configuration config)
    {
        this.config = config;
        loop = Task.Run(() => RunAsync(cts.Token));
    }

    public string Name => sessionIsSpotify ? "Spotify (Windows media)" : "Windows media";
    public PlaybackState? State => state;

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (config.SourceMode == SourceMode.WebApiOnly)
                    state = null;
                else
                    await RefreshAsync();
            }
            catch (Exception ex)
            {
                Plugin.Log.Debug(ex, "Media session refresh failed");
                state = null;
                session = null;
            }

            try { await Task.Delay(PollInterval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task RefreshAsync()
    {
        manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();

        session = PickSession(manager);
        if (session == null)
        {
            state = null;
            thumbnail = null;
            return;
        }

        sessionIsSpotify = IsSpotify(session);
        var playback = session.GetPlaybackInfo();
        var timeline = session.GetTimelineProperties();
        var props = await session.TryGetMediaPropertiesAsync();
        if (playback == null || props == null)
        {
            state = null;
            return;
        }

        var controls = playback.Controls;
        var caps = PlaybackCapabilities.None;
        if (controls.IsPlayEnabled || controls.IsPauseEnabled || controls.IsPlayPauseToggleEnabled)
            caps |= PlaybackCapabilities.PlayPause;
        if (controls.IsNextEnabled) caps |= PlaybackCapabilities.Next;
        if (controls.IsPreviousEnabled) caps |= PlaybackCapabilities.Previous;
        if (controls.IsPlaybackPositionEnabled) caps |= PlaybackCapabilities.Seek;
        if (controls.IsShuffleEnabled) caps |= PlaybackCapabilities.Shuffle;
        if (controls.IsRepeatEnabled) caps |= PlaybackCapabilities.Repeat;

        // Spotify's mixer volume (Windows per-app volume) stands in for a real volume API.
        if (sessionIsSpotify)
        {
            if (tick++ % VolumePollEvery == 0)
                lastVolume = SpotifyAudioVolume.TryGetVolume();
            if (lastVolume != null)
                caps |= PlaybackCapabilities.Volume;
        }
        else
        {
            lastVolume = null;
        }

        var duration = timeline.EndTime - timeline.StartTime;
        var position = timeline.Position - timeline.StartTime;
        var sampledAt = timeline.LastUpdatedTime.UtcDateTime;
        if (sampledAt.Year < 2000 || sampledAt > DateTime.UtcNow)
            sampledAt = DateTime.UtcNow;

        thumbnail = props.Thumbnail;
        var title = props.Title ?? string.Empty;
        var artist = string.IsNullOrEmpty(props.Artist) ? props.AlbumArtist ?? string.Empty : props.Artist;
        var album = props.AlbumTitle ?? string.Empty;

        state = new PlaybackState
        {
            Title = title,
            Artist = artist,
            Album = album,
            IsPlaying = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
            Position = position < TimeSpan.Zero ? TimeSpan.Zero : position,
            Duration = duration < TimeSpan.Zero ? TimeSpan.Zero : duration,
            SampledAtUtc = sampledAt,
            Volume = lastVolume,
            Shuffle = playback.IsShuffleActive,
            Repeat = playback.AutoRepeatMode switch
            {
                MediaPlaybackAutoRepeatMode.Track => RepeatMode.Track,
                MediaPlaybackAutoRepeatMode.List => RepeatMode.Context,
                MediaPlaybackAutoRepeatMode.None => RepeatMode.Off,
                _ => null,
            },
            ArtworkKey = thumbnail == null ? null : $"smtc:{title}\u001f{artist}\u001f{album}",
            Capabilities = caps,
        };
    }

    private GlobalSystemMediaTransportControlsSession? PickSession(GlobalSystemMediaTransportControlsSessionManager mgr)
    {
        var sessions = mgr.GetSessions();
        var spotify = sessions.FirstOrDefault(IsSpotify);
        if (spotify != null || config.SpotifyOnly)
            return spotify;
        return mgr.GetCurrentSession() ?? sessions.FirstOrDefault();
    }

    private static bool IsSpotify(GlobalSystemMediaTransportControlsSession s)
        => s.SourceAppUserModelId?.Contains("spotify", StringComparison.OrdinalIgnoreCase) == true;

    public async Task<byte[]?> FetchArtworkAsync(PlaybackState forState, CancellationToken ct)
    {
        var thumb = thumbnail;
        if (thumb == null)
            return null;

        using var stream = await thumb.OpenReadAsync().AsTask(ct);
        if (stream.Size == 0 || stream.Size > 16 * 1024 * 1024)
            return null;

        using var reader = new DataReader(stream.GetInputStreamAt(0));
        var size = (uint)stream.Size;
        await reader.LoadAsync(size).AsTask(ct);
        var bytes = new byte[size];
        reader.ReadBytes(bytes);
        return bytes;
    }

    private GlobalSystemMediaTransportControlsSession Session
        => session ?? throw new InvalidOperationException("No media session is active. Start playing something in Spotify first.");

    private void Optimistic(Func<PlaybackState, PlaybackState> update)
    {
        if (state is { } s)
            state = update(s);
    }

    public async Task PlayAsync()
    {
        await Session.TryPlayAsync();
        Optimistic(s => s with { IsPlaying = true, SampledAtUtc = DateTime.UtcNow });
    }

    public async Task PauseAsync()
    {
        await Session.TryPauseAsync();
        Optimistic(s => s with { IsPlaying = false, Position = s.CurrentPosition, SampledAtUtc = DateTime.UtcNow });
    }

    public async Task NextAsync() => await Session.TrySkipNextAsync();
    public async Task PreviousAsync() => await Session.TrySkipPreviousAsync();

    public async Task SeekAsync(TimeSpan position)
    {
        var s = Session;
        var start = s.GetTimelineProperties().StartTime;
        await s.TryChangePlaybackPositionAsync((start + position).Ticks);
        Optimistic(st => st with { Position = position, SampledAtUtc = DateTime.UtcNow });
    }

    public Task SetVolumeAsync(int percent)
    {
        if (!SpotifyAudioVolume.TrySetVolume(percent))
            throw new InvalidOperationException("Couldn't find Spotify in the Windows volume mixer.");
        lastVolume = percent;
        Optimistic(s => s with { Volume = percent });
        return Task.CompletedTask;
    }

    public async Task SetShuffleAsync(bool enabled)
    {
        await Session.TryChangeShuffleActiveAsync(enabled);
        Optimistic(s => s with { Shuffle = enabled });
    }

    public async Task SetRepeatAsync(RepeatMode mode)
    {
        await Session.TryChangeAutoRepeatModeAsync(mode switch
        {
            RepeatMode.Track => MediaPlaybackAutoRepeatMode.Track,
            RepeatMode.Context => MediaPlaybackAutoRepeatMode.List,
            _ => MediaPlaybackAutoRepeatMode.None,
        });
        Optimistic(s => s with { Repeat = mode });
    }

    public void Dispose()
    {
        cts.Cancel();
        try { loop.Wait(TimeSpan.FromSeconds(2)); } catch { /* shutting down */ }
        cts.Dispose();
    }
}
