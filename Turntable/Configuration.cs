using System;
using Dalamud.Configuration;

namespace Turntable;

public enum SourceMode
{
    /// <summary>Use the Spotify Web API when connected and something is playing, otherwise Windows media controls.</summary>
    Auto,
    MediaSessionOnly,
    WebApiOnly,
}

public enum TrackNotification
{
    None,
    Toast,
    Chat,
}

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public SourceMode SourceMode { get; set; } = SourceMode.Auto;

    /// <summary>When using Windows media controls, ignore players other than Spotify.</summary>
    public bool SpotifyOnly { get; set; } = true;

    public string SpotifyClientId { get; set; } = string.Empty;
    public int SpotifyRedirectPort { get; set; } = 5543;
    public string? SpotifyRefreshToken { get; set; }

    public bool ShowAlbumArt { get; set; } = true;
    public bool CompactMode { get; set; }
    public bool OpenOnStartup { get; set; }
    public TrackNotification TrackNotification { get; set; } = TrackNotification.None;

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
