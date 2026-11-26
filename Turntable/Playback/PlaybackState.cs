using System;
using System.Threading;
using System.Threading.Tasks;

namespace Turntable.Playback;

[Flags]
public enum PlaybackCapabilities
{
    None = 0,
    PlayPause = 1 << 0,
    Next = 1 << 1,
    Previous = 1 << 2,
    Seek = 1 << 3,
    Volume = 1 << 4,
    Shuffle = 1 << 5,
    Repeat = 1 << 6,
}

public enum RepeatMode
{
    Off,
    Context,
    Track,
}

/// <summary>An immutable snapshot of what is playing. Sources replace it wholesale on every refresh.</summary>
public sealed record PlaybackState
{
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string Album { get; init; } = string.Empty;
    public bool IsPlaying { get; init; }

    public TimeSpan Position { get; init; }
    public TimeSpan Duration { get; init; }

    /// <summary>When <see cref="Position"/> was measured, so the UI can extrapolate between refreshes.</summary>
    public DateTime SampledAtUtc { get; init; } = DateTime.UtcNow;

    public int? Volume { get; init; }
    public bool? Shuffle { get; init; }
    public RepeatMode? Repeat { get; init; }

    /// <summary>Changes whenever the artwork changes; null when there is none.</summary>
    public string? ArtworkKey { get; init; }

    public string? Device { get; init; }
    public PlaybackCapabilities Capabilities { get; init; }

    public string TrackKey => $"{Title}\u001f{Artist}\u001f{Album}";

    public TimeSpan CurrentPosition
    {
        get
        {
            if (!IsPlaying)
                return Position;
            var pos = Position + (DateTime.UtcNow - SampledAtUtc);
            return Duration > TimeSpan.Zero && pos > Duration ? Duration : pos;
        }
    }

    public bool Can(PlaybackCapabilities caps) => (Capabilities & caps) == caps;
}

public interface IPlaybackSource : IDisposable
{
    string Name { get; }
    PlaybackState? State { get; }

    Task PlayAsync();
    Task PauseAsync();
    Task NextAsync();
    Task PreviousAsync();
    Task SeekAsync(TimeSpan position);
    Task SetVolumeAsync(int percent);
    Task SetShuffleAsync(bool enabled);
    Task SetRepeatAsync(RepeatMode mode);

    /// <summary>Loads encoded image bytes (png/jpg) for <paramref name="state"/>'s artwork.</summary>
    Task<byte[]?> FetchArtworkAsync(PlaybackState state, CancellationToken ct);
}
