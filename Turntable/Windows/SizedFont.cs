using System;
using Dalamud.Interface.ManagedFontAtlas;

namespace Turntable.Windows;

/// <summary>
/// The Dalamud default font (with FontAwesome icons merged in) built at a configurable pixel size.
/// Changing the size rebuilds the font in the background; the previous size keeps being used until
/// the new one is ready, and rebuilds are debounced so dragging a slider doesn't rebuild every frame.
/// </summary>
internal sealed class SizedFont : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(250);

    private IFontHandle? current;
    private IFontHandle? pending;
    private float pendingSize;
    private float wantedSize;
    private DateTime wantedSinceUtc;

    /// <summary>Call every frame with the desired size; pushes the font if one is available.</summary>
    public IDisposable? Push(float sizePx)
    {
        Update(sizePx);
        return current is { Available: true } font ? font.Push() : null;
    }

    private void Update(float sizePx)
    {
        if (sizePx != wantedSize)
        {
            wantedSize = sizePx;
            wantedSinceUtc = DateTime.UtcNow;
        }

        if (pending != null && wantedSize == BuiltSize)
        {
            // Went back to the size we already have; drop the in-flight build.
            pending.Dispose();
            pending = null;
        }

        var building = pending != null ? pendingSize : (float?)null;
        var hasCurrent = current != null;
        if (building != wantedSize && (!hasCurrent || DateTime.UtcNow - wantedSinceUtc >= Debounce) && BuiltSize != wantedSize)
        {
            pending?.Dispose();
            pending = Create(wantedSize);
            pendingSize = wantedSize;
        }

        if (pending is { Available: true })
        {
            current?.Dispose();
            current = pending;
            BuiltSize = pendingSize;
            pending = null;
        }
        else if (pending?.LoadException is { } ex)
        {
            Plugin.Log.Warning(ex, $"Failed to build lyrics font at {pendingSize}px");
            pending.Dispose();
            pending = null;
            BuiltSize = pendingSize; // don't retry the same broken size every frame
        }
    }

    private float BuiltSize { get; set; } = -1;

    private static IFontHandle Create(float sizePx)
        => Plugin.PluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
        {
            var font = tk.AddDalamudDefaultFont(sizePx);
            tk.AddFontAwesomeIconFont(new SafeFontConfig { SizePx = sizePx, MergeFont = font });
        }));

    public void Dispose()
    {
        pending?.Dispose();
        current?.Dispose();
        pending = current = null;
    }
}
