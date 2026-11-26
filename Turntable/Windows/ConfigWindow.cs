using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Utility;
using Turntable.Playback;

namespace Turntable.Windows;

public sealed class ConfigWindow : Window, IDisposable
{
    private static readonly Vector4 Dim = new(0.65f, 0.65f, 0.65f, 1f);
    private static readonly Vector4 Good = new(0.114f, 0.725f, 0.329f, 1f);

    private readonly Configuration config;
    private readonly PlayerController player;

    internal ConfigWindow(Plugin plugin, PlayerController player) : base("Turntable Settings###TurntableConfig")
    {
        config = plugin.Configuration;
        this.player = player;
        Size = new Vector2(460, 520);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public void Dispose() { }

    public override void Draw()
    {
        DrawSource();
        ImGui.Spacing();
        DrawSpotifyAccount();
        ImGui.Spacing();
        DrawDisplay();
    }

    private void DrawSource()
    {
        ImGui.TextColored(Good, "Playback source");
        ImGui.Separator();

        var mode = config.SourceMode;
        var labels = new[] { "Auto (recommended)", "Windows media controls only", "Spotify Web API only" };
        ImGui.SetNextItemWidth(260 * ImGuiHelpers.GlobalScale);
        using (var combo = ImRaii.Combo("Source", labels[(int)mode]))
        {
            if (combo.Success)
            {
                for (var i = 0; i < labels.Length; i++)
                {
                    if (ImGui.Selectable(labels[i], i == (int)mode))
                    {
                        config.SourceMode = (SourceMode)i;
                        config.Save();
                    }
                }
            }
        }

        Wrapped(Dim, "Auto uses the Spotify Web API when your account is connected, and falls back to Windows media controls " +
                     "(no setup needed: play/pause, skip, seek, and volume via the Windows mixer).");

        var spotifyOnly = config.SpotifyOnly;
        if (ImGui.Checkbox("Only control Spotify (ignore browsers and other players)", ref spotifyOnly))
        {
            config.SpotifyOnly = spotifyOnly;
            config.Save();
        }
    }

    private void DrawSpotifyAccount()
    {
        var client = player.Web.Client;
        ImGui.TextColored(Good, "Spotify account (optional)");
        ImGui.Separator();
        Wrapped(Dim, "Connecting adds playlists, search, queueing, device switching and works for any device. " +
                     "Spotify only allows playback control through the Web API with Premium.");

        if (client.IsAuthenticated)
        {
            ImGui.TextUnformatted("Status:");
            ImGui.SameLine();
            ImGui.TextColored(Good, client.UserName != null ? $"Connected as {client.UserName}" : "Connected");
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Unlink, "Disconnect"))
                client.Disconnect();
            if (player.Web.LastPollError is { } err)
                Wrapped(new Vector4(1f, 0.45f, 0.4f, 1f), err);
            return;
        }

        if (ImGui.CollapsingHeader("Setup steps", ImGuiTreeNodeFlags.DefaultOpen))
        {
            ImGui.TextUnformatted("1.");
            ImGui.SameLine();
            if (ImGui.SmallButton("Open the Spotify developer dashboard"))
                Util.OpenLink("https://developer.spotify.com/dashboard");
            ImGui.SameLine();
            ImGui.TextUnformatted("and click Create app.");
            Wrapped(null, "2. Any name/description is fine. Under Redirect URIs add exactly:");
            ImGui.Indent();
            ImGui.TextColored(Good, client.RedirectUri);
            ImGui.SameLine();
            if (ImGuiComponents.IconButton("##copyRedirect", FontAwesomeIcon.Copy))
                ImGui.SetClipboardText(client.RedirectUri);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Copy");
            ImGui.Unindent();
            Wrapped(null, "3. Tick \"Web API\", save, then open the app's Settings and copy its Client ID here.");
        }

        var clientId = config.SpotifyClientId;
        ImGui.SetNextItemWidth(300 * ImGuiHelpers.GlobalScale);
        if (ImGui.InputTextWithHint("Client ID", "32-character Client ID", ref clientId, 64))
        {
            config.SpotifyClientId = clientId.Trim();
            config.Save();
        }

        var port = config.SpotifyRedirectPort;
        ImGui.SetNextItemWidth(120 * ImGuiHelpers.GlobalScale);
        if (ImGui.InputInt("Redirect port", ref port, 0) && port is > 1024 and < 65536)
        {
            config.SpotifyRedirectPort = port;
            config.Save();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Only change this if the port is taken. The redirect URI in your Spotify app must match.");

        if (client.IsAuthorizing)
        {
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Times, "Cancel login"))
                client.CancelAuthorization();
        }
        else
        {
            using (ImRaii.Disabled(config.SpotifyClientId.Length == 0))
            {
                if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Link, "Connect Spotify"))
                    client.BeginAuthorization();
            }
        }

        if (client.Status is { } status)
            Wrapped(Dim, status);
    }

    private void DrawDisplay()
    {
        ImGui.TextColored(Good, "Display");
        ImGui.Separator();

        var showArt = config.ShowAlbumArt;
        if (ImGui.Checkbox("Show album art", ref showArt))
        {
            config.ShowAlbumArt = showArt;
            config.Save();
        }

        var compact = config.CompactMode;
        if (ImGui.Checkbox("Compact player", ref compact))
        {
            config.CompactMode = compact;
            config.Save();
        }

        var openOnStartup = config.OpenOnStartup;
        if (ImGui.Checkbox("Open the player when the plugin loads", ref openOnStartup))
        {
            config.OpenOnStartup = openOnStartup;
            config.Save();
        }

        var notification = (int)config.TrackNotification;
        ImGui.TextUnformatted("Announce new tracks:");
        ImGui.SameLine();
        var changed = ImGui.RadioButton("Off", ref notification, (int)TrackNotification.None);
        ImGui.SameLine();
        changed |= ImGui.RadioButton("Toast", ref notification, (int)TrackNotification.Toast);
        ImGui.SameLine();
        changed |= ImGui.RadioButton("Chat", ref notification, (int)TrackNotification.Chat);
        if (changed)
        {
            config.TrackNotification = (TrackNotification)notification;
            config.Save();
        }

        ImGui.Spacing();
        ImGui.TextColored(Good, "Lyrics");
        ImGui.Separator();
        var fontSize = config.LyricsFontSize;
        ImGui.SetNextItemWidth(140 * ImGuiHelpers.GlobalScale);
        if (ImGui.SliderInt("Font size (px)", ref fontSize, Configuration.MinLyricsFontSize, Configuration.MaxLyricsFontSize))
        {
            config.LyricsFontSize = fontSize;
            config.Save();
        }

        var offset = config.LyricsOffsetMs;
        ImGui.SetNextItemWidth(140 * ImGuiHelpers.GlobalScale);
        if (ImGui.InputInt("Sync offset (ms)", ref offset, 100, 500))
        {
            config.LyricsOffsetMs = Math.Clamp(offset, -10000, 10000);
            config.Save();
        }

        Wrapped(Dim, "Positive values show lines later. You can also nudge it with the -/+ buttons on the lyrics window's title bar. " +
                     "Lyrics come from LRCLIB (lrclib.net): while the lyrics window is open, the current track's title, artist, album " +
                     "and length are sent there to look them up.");

        ImGui.Spacing();
        Wrapped(Dim, "Commands: /tt (toggle player), /tt play | pause | toggle | next | prev | vol <0-100|+n|-n> | " +
                     "shuffle | repeat | now | lyrics | mini | config. These work in macros too.");
    }

    private static void Wrapped(Vector4? color, string text)
    {
        ImGui.PushTextWrapPos(0);
        if (color is { } c)
            ImGui.TextColored(c, text);
        else
            ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }
}
