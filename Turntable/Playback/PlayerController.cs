using System;
using System.Threading.Tasks;
using Turntable.Spotify;

namespace Turntable.Playback;

/// <summary>Chooses which source drives the player and runs commands against it without blocking the game.</summary>
internal sealed class PlayerController : IDisposable
{
    private readonly Configuration config;

    public PlayerController(Configuration config)
    {
        this.config = config;
        MediaSession = new MediaSessionSource(config);
        Web = new SpotifyWebSource(config);
    }

    public MediaSessionSource MediaSession { get; }
    public SpotifyWebSource Web { get; }

    public string? LastError { get; private set; }
    public DateTime LastErrorUtc { get; private set; }

    /// <summary>The source currently shown in the player, and its state (null when nothing is playing).</summary>
    public (IPlaybackSource Source, PlaybackState? State) Current
    {
        get
        {
            var web = config.SourceMode != SourceMode.MediaSessionOnly ? Web.State : null;
            var local = config.SourceMode != SourceMode.WebApiOnly ? MediaSession.State : null;

            // Prefer the Web API (more features), unless it's paused and something else is actually playing.
            if (web != null && (web.IsPlaying || local is not { IsPlaying: true }))
                return (Web, web);
            if (local != null)
                return (MediaSession, local);

            IPlaybackSource fallback = config.SourceMode == SourceMode.MediaSessionOnly || !Web.Client.IsAuthenticated ? MediaSession : Web;
            return (fallback, null);
        }
    }

    public PlaybackState? State => Current.State;

    /// <summary>Fire-and-forget a command; failures show up in <see cref="LastError"/>.</summary>
    public void Run(Func<IPlaybackSource, Task> action) => RunOn(Current.Source, action);

    public void RunWeb(Func<SpotifyWebSource, Task> action) => RunOn(Web, action);

    private void RunOn<T>(T source, Func<T, Task> action) where T : IPlaybackSource
    {
        Task.Run(async () =>
        {
            try
            {
                await action(source);
                LastError = null;
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, $"Command failed on {source.Name}");
                LastError = ex.Message;
                LastErrorUtc = DateTime.UtcNow;
            }
        });
    }

    public void TogglePlayPause() => Run(s => s.State?.IsPlaying == true ? s.PauseAsync() : s.PlayAsync());
    public void Play() => Run(s => s.PlayAsync());
    public void Pause() => Run(s => s.PauseAsync());
    public void Next() => Run(s => s.NextAsync());
    public void Previous() => Run(s => s.PreviousAsync());
    public void Seek(TimeSpan position) => Run(s => s.SeekAsync(position));
    public void SetVolume(int percent) => Run(s => s.SetVolumeAsync(Math.Clamp(percent, 0, 100)));
    public void SetShuffle(bool enabled) => Run(s => s.SetShuffleAsync(enabled));
    public void SetRepeat(RepeatMode mode) => Run(s => s.SetRepeatAsync(mode));

    public void CycleRepeat()
        => SetRepeat(State?.Repeat switch
        {
            RepeatMode.Off or null => RepeatMode.Context,
            RepeatMode.Context => RepeatMode.Track,
            _ => RepeatMode.Off,
        });

    public void Dispose()
    {
        MediaSession.Dispose();
        Web.Dispose();
    }
}
