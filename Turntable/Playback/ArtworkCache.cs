using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Interface.Textures.TextureWraps;

namespace Turntable.Playback;

/// <summary>Holds the texture for the current track's artwork, loading new art in the background as tracks change.</summary>
internal sealed class ArtworkCache : IDisposable
{
    private readonly object gate = new();
    private string? key;
    private IDalamudTextureWrap? texture;
    private CancellationTokenSource? loadCts;

    public IDalamudTextureWrap? Get(IPlaybackSource source, PlaybackState? state)
    {
        var newKey = state?.ArtworkKey;
        lock (gate)
        {
            if (newKey == key)
                return texture;

            key = newKey;
            loadCts?.Cancel();
            loadCts = null;

            if (newKey == null)
            {
                texture?.Dispose();
                texture = null;
                return null;
            }

            // Keep showing the previous art until the new one arrives, to avoid flicker.
            var cts = new CancellationTokenSource();
            loadCts = cts;
            _ = LoadAsync(source, state!, newKey, cts.Token);
            return texture;
        }
    }

    private async Task LoadAsync(IPlaybackSource source, PlaybackState state, string forKey, CancellationToken ct)
    {
        IDalamudTextureWrap? wrap = null;
        try
        {
            var bytes = await source.FetchArtworkAsync(state, ct);
            if (bytes is { Length: > 0 })
                wrap = await Plugin.TextureProvider.CreateFromImageAsync(bytes, "Turntable artwork", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Plugin.Log.Debug(ex, "Failed to load artwork");
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (gate)
        {
            if (key != forKey || ct.IsCancellationRequested)
            {
                wrap?.Dispose();
                return;
            }

            texture?.Dispose();
            texture = wrap;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            loadCts?.Cancel();
            texture?.Dispose();
            texture = null;
            key = null;
        }
    }
}
