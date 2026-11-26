using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Turntable.Playback;
using Turntable.Spotify;

namespace Turntable.Windows;

public sealed class PlayerWindow : Window, IDisposable
{
    private static readonly Vector4 Accent = new(0.114f, 0.725f, 0.329f, 1f); // Spotify green
    private static readonly Vector4 Dim = new(0.65f, 0.65f, 0.65f, 1f);
    private static readonly Vector4 Dimmer = new(0.5f, 0.5f, 0.5f, 1f);
    private static readonly Vector4 ErrorColor = new(1f, 0.45f, 0.4f, 1f);

    private readonly Plugin plugin;
    private readonly PlayerController player;
    private readonly ArtworkCache artwork = new();

    private float? seekDrag;
    private int? volumeDrag;
    private bool libraryOpen;

    // Library panel state (Web API only).
    private IReadOnlyList<SpotifyPlaylist>? playlists;
    private IReadOnlyList<SpotifyTrack>? searchResults;
    private IReadOnlyList<SpotifyDevice>? devices;
    private string playlistFilter = string.Empty;
    private string searchQuery = string.Empty;
    private bool loading;
    private string? libraryError;

    internal PlayerWindow(Plugin plugin, PlayerController player)
        : base("Turntable###TurntablePlayer")
    {
        this.plugin = plugin;
        this.player = player;

        TitleBarButtons =
        [
            new TitleBarButton
            {
                Icon = FontAwesomeIcon.Microphone,
                IconOffset = new Vector2(2, 1),
                Click = _ => plugin.ToggleLyricsUi(),
                ShowTooltip = () => ImGui.SetTooltip("Lyrics"),
            },
            new TitleBarButton
            {
                Icon = FontAwesomeIcon.Cog,
                IconOffset = new Vector2(2, 1),
                Click = _ => plugin.ToggleConfigUi(),
                ShowTooltip = () => ImGui.SetTooltip("Settings"),
            },
            new TitleBarButton
            {
                Icon = FontAwesomeIcon.Compress,
                IconOffset = new Vector2(2, 1),
                Click = _ =>
                {
                    plugin.Configuration.CompactMode = !plugin.Configuration.CompactMode;
                    plugin.Configuration.Save();
                },
                ShowTooltip = () => ImGui.SetTooltip("Toggle compact mode"),
            },
        ];
    }

    private Configuration Config => plugin.Configuration;
    private static float Scale => ImGuiHelpers.GlobalScale;

    public override void PreDraw()
    {
        Flags = ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
    }

    public override void Draw()
    {
        var (source, state) = player.Current;
        if (Config.CompactMode)
            DrawCompact(state);
        else
            DrawFull(source, state);

        if (player.LastError is { } error && DateTime.UtcNow - player.LastErrorUtc < TimeSpan.FromSeconds(8))
        {
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + ContentWidth);
            ImGui.TextColored(ErrorColor, error);
            ImGui.PopTextWrapPos();
        }
    }

    private float ContentWidth => (Config.CompactMode ? 300 : 360) * Scale;

    #region Full layout

    private void DrawFull(IPlaybackSource source, PlaybackState? state)
    {
        var width = ContentWidth;
        var artSize = 88 * Scale;
        var textX = 0f;

        if (Config.ShowAlbumArt)
        {
            DrawArtwork(source, state, new Vector2(artSize));
            ImGui.SameLine();
            textX = artSize + ImGui.GetStyle().ItemSpacing.X;
        }

        using (ImRaii.Group())
        {
            var textWidth = width - textX;
            if (state == null)
            {
                ImGui.Dummy(new Vector2(textWidth, 4 * Scale));
                ImGui.TextUnformatted("Nothing playing");
                ImGui.TextColored(Dim, Fit(NothingPlayingHint(), textWidth));
            }
            else
            {
                ImGui.Dummy(new Vector2(textWidth, 2 * Scale));
                ImGui.TextUnformatted(Fit(state.Title, textWidth));
                ImGui.TextColored(Dim, Fit(state.Artist, textWidth));
                if (state.Album.Length > 0)
                    ImGui.TextColored(Dimmer, Fit(state.Album, textWidth));
                var via = state.Device is { Length: > 0 } device ? $"{device} · {source.Name}" : source.Name;
                ImGui.TextColored(Dimmer, Fit(via, textWidth));
            }
        }

        DrawProgress(state, width);
        DrawControls(state, width);

        if (libraryOpen)
            DrawLibrary(width);
    }

    private string NothingPlayingHint()
    {
        if (Config.SourceMode == SourceMode.WebApiOnly && !player.Web.Client.IsAuthenticated)
            return "Connect your Spotify account in settings.";
        if (player.Web.LastPollError is { } err && Config.SourceMode == SourceMode.WebApiOnly)
            return err;
        return "Start something in Spotify, or press play.";
    }

    private void DrawArtwork(IPlaybackSource source, PlaybackState? state, Vector2 size)
    {
        var tex = artwork.Get(source, state);
        if (tex != null)
        {
            ImGui.Image(tex.Handle, size);
            return;
        }

        var drawList = ImGui.GetWindowDrawList();
        var min = ImGui.GetCursorScreenPos();
        drawList.AddRectFilled(min, min + size, ImGui.GetColorU32(new Vector4(1, 1, 1, 0.06f)), 4 * Scale);
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            var icon = FontAwesomeIcon.Music.ToIconString();
            var iconSize = ImGui.CalcTextSize(icon);
            drawList.AddText(min + (size - iconSize) / 2, ImGui.GetColorU32(Dimmer), icon);
        }

        ImGui.Dummy(size);
    }

    private void DrawProgress(PlaybackState? state, float width)
    {
        var duration = (float)(state?.Duration.TotalSeconds ?? 0);
        var position = seekDrag ?? (float)(state?.CurrentPosition.TotalSeconds ?? 0);
        var canSeek = state != null && duration > 0 && state.Can(PlaybackCapabilities.Seek);

        var left = FormatTime(position);
        var right = duration > 0 ? FormatTime(duration) : "--:--";
        var timeWidth = ImGui.CalcTextSize("00:00").X;
        var spacing = ImGui.GetStyle().ItemSpacing.X;

        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Dim, left.PadLeft(5));
        ImGui.SameLine();

        ImGui.SetNextItemWidth(width - 2 * (timeWidth + spacing));
        using (ImRaii.Disabled(!canSeek))
        using (ImRaii.PushStyle(ImGuiStyleVar.GrabMinSize, 6 * Scale))
        using (ImRaii.PushColor(ImGuiCol.SliderGrab, Accent))
        using (ImRaii.PushColor(ImGuiCol.SliderGrabActive, Accent))
        {
            var value = Math.Min(position, Math.Max(duration, 0.01f));
            ImGui.SliderFloat("##seek", ref value, 0, Math.Max(duration, 0.01f), string.Empty);
            if (ImGui.IsItemActive())
                seekDrag = value;
            if (ImGui.IsItemDeactivated())
            {
                if (seekDrag is { } target && canSeek)
                    player.Seek(TimeSpan.FromSeconds(target));
                seekDrag = null;
            }
        }

        ImGui.SameLine();
        ImGui.TextColored(Dim, right);
    }

    private void DrawControls(PlaybackState? state, float width)
    {
        var small = new Vector2(30 * Scale);
        var big = new Vector2(38 * Scale);
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var rowY = ImGui.GetCursorPosY();
        var smallY = rowY + (big.Y - small.Y) / 2;
        var startX = ImGui.GetCursorPosX();

        // Transport buttons on the left.
        IconToggle(FontAwesomeIcon.Random, small, smallY, state?.Shuffle == true, state?.Can(PlaybackCapabilities.Shuffle) == true,
            "Shuffle", () => player.SetShuffle(state?.Shuffle != true));
        ImGui.SameLine();
        Icon(FontAwesomeIcon.StepBackward, small, smallY, state?.Can(PlaybackCapabilities.Previous) ?? false, "Previous", player.Previous);
        ImGui.SameLine();
        ImGui.SetCursorPosY(rowY);
        using (ImRaii.PushColor(ImGuiCol.Button, Accent))
        using (ImRaii.PushColor(ImGuiCol.ButtonHovered, Accent * new Vector4(1.15f, 1.15f, 1.15f, 1)))
        using (ImRaii.PushColor(ImGuiCol.ButtonActive, Accent * new Vector4(0.85f, 0.85f, 0.85f, 1)))
        using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(0, 0, 0, 1)))
        using (ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, big.Y / 2))
        {
            var playing = state?.IsPlaying == true;
            if (ImGuiComponents.IconButton("##playpause", playing ? FontAwesomeIcon.Pause : FontAwesomeIcon.Play, big))
                player.TogglePlayPause();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(state?.IsPlaying == true ? "Pause" : "Play");
        ImGui.SameLine();
        Icon(FontAwesomeIcon.StepForward, small, smallY, state?.Can(PlaybackCapabilities.Next) ?? false, "Next", player.Next);
        ImGui.SameLine();
        var repeat = state?.Repeat ?? RepeatMode.Off;
        IconToggle(FontAwesomeIcon.Redo, small, smallY, repeat != RepeatMode.Off, state?.Can(PlaybackCapabilities.Repeat) == true,
            repeat switch { RepeatMode.Track => "Repeat: track", RepeatMode.Context => "Repeat: on", _ => "Repeat: off" },
            player.CycleRepeat);
        if (repeat == RepeatMode.Track)
        {
            // Little "1" badge for repeat-one.
            var max = ImGui.GetItemRectMax();
            ImGui.GetWindowDrawList().AddText(max - new Vector2(9, 15) * Scale, ImGui.GetColorU32(Accent), "1");
        }

        // Volume + library on the right.
        var libraryWidth = small.X;
        var volumeIconWidth = small.X;
        var transportEnd = ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X;
        var volumeWidth = Math.Max(60 * Scale, startX + width - transportEnd - libraryWidth - volumeIconWidth - 4 * spacing);

        ImGui.SameLine(startX + width - libraryWidth - volumeWidth - volumeIconWidth - 2 * spacing);
        var canVolume = state?.Can(PlaybackCapabilities.Volume) == true;
        var volume = volumeDrag ?? state?.Volume ?? 0;
        var volumeIcon = volume == 0 ? FontAwesomeIcon.VolumeMute : volume < 50 ? FontAwesomeIcon.VolumeDown : FontAwesomeIcon.VolumeUp;
        Icon(volumeIcon, small, smallY, canVolume, canVolume ? "Mute / unmute" : VolumeUnavailableReason(state), () => ToggleMute(volume));

        ImGui.SameLine();
        ImGui.SetCursorPosY(smallY + (small.Y - ImGui.GetFrameHeight()) / 2);
        ImGui.SetNextItemWidth(volumeWidth);
        using (ImRaii.Disabled(!canVolume))
        using (ImRaii.PushColor(ImGuiCol.SliderGrab, Accent))
        using (ImRaii.PushColor(ImGuiCol.SliderGrabActive, Accent))
        {
            ImGui.SliderInt("##volume", ref volume, 0, 100, "%d%%");
            if (ImGui.IsItemActive())
                volumeDrag = volume;
            if (ImGui.IsItemDeactivated())
            {
                if (volumeDrag is { } v && canVolume)
                    player.SetVolume(v);
                volumeDrag = null;
            }
            else if (canVolume && ImGui.IsItemHovered() && ImGui.GetIO().MouseWheel is var wheel and not 0)
            {
                player.SetVolume(volume + (int)Math.Round(wheel * 5));
            }
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && !canVolume)
            ImGui.SetTooltip(VolumeUnavailableReason(state));

        ImGui.SameLine(startX + width - libraryWidth);
        IconToggle(FontAwesomeIcon.ListUl, small, smallY, libraryOpen, true, "Playlists, search & devices", () =>
        {
            libraryOpen = !libraryOpen;
            if (libraryOpen && playlists == null && player.Web.Client.IsAuthenticated)
                LoadPlaylists();
        });

        ImGui.SetCursorPosY(rowY + big.Y + ImGui.GetStyle().ItemSpacing.Y);
    }

    private int lastVolumeBeforeMute = 50;

    private void ToggleMute(int current)
    {
        if (current > 0)
        {
            lastVolumeBeforeMute = current;
            player.SetVolume(0);
        }
        else
        {
            player.SetVolume(lastVolumeBeforeMute);
        }
    }

    private static string VolumeUnavailableReason(PlaybackState? state)
        => state == null ? "Nothing playing" : "Volume isn't available for this player/device";

    #endregion

    #region Compact layout

    private void DrawCompact(PlaybackState? state)
    {
        var width = ContentWidth;
        var size = new Vector2(ImGui.GetFrameHeight());
        var y = ImGui.GetCursorPosY();

        Icon(FontAwesomeIcon.StepBackward, size, y, state?.Can(PlaybackCapabilities.Previous) ?? false, "Previous", player.Previous);
        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Text, Accent))
        {
            if (ImGuiComponents.IconButton("##playpause", state?.IsPlaying == true ? FontAwesomeIcon.Pause : FontAwesomeIcon.Play, size))
                player.TogglePlayPause();
        }

        ImGui.SameLine();
        Icon(FontAwesomeIcon.StepForward, size, y, state?.Can(PlaybackCapabilities.Next) ?? false, "Next", player.Next);
        ImGui.SameLine();

        var textWidth = width - ImGui.GetCursorPosX() + ImGui.GetStyle().WindowPadding.X;
        ImGui.AlignTextToFramePadding();
        if (state == null)
        {
            ImGui.TextColored(Dim, "Nothing playing");
        }
        else
        {
            var text = state.Artist.Length > 0 ? $"{state.Title} — {state.Artist}" : state.Title;
            ImGui.TextUnformatted(Fit(text, textWidth));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"{state.Title}\n{state.Artist}\n{state.Album}");
        }

        // Thin progress line under the row.
        var fraction = state is { Duration.TotalSeconds: > 0 }
            ? (float)Math.Clamp(state.CurrentPosition.TotalSeconds / state.Duration.TotalSeconds, 0, 1)
            : 0f;
        using (ImRaii.PushColor(ImGuiCol.PlotHistogram, Accent))
            ImGui.ProgressBar(fraction, new Vector2(width, 3 * Scale), string.Empty);
    }

    #endregion

    #region Library

    private void DrawLibrary(float width)
    {
        ImGui.Separator();
        var web = player.Web;
        if (!web.Client.IsAuthenticated || Config.SourceMode == SourceMode.MediaSessionOnly)
        {
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width);
            ImGui.TextColored(Dim, "Playlists, search and device switching need the Spotify Web API (Premium). Connect your account in settings.");
            ImGui.PopTextWrapPos();
            if (ImGui.Button("Open settings"))
                plugin.ToggleConfigUi();
            return;
        }

        using var tabs = ImRaii.TabBar("##library");
        if (!tabs.Success)
            return;

        using (var tab = ImRaii.TabItem("Playlists"))
        {
            if (tab.Success)
                DrawPlaylists(width);
        }

        using (var tab = ImRaii.TabItem("Search"))
        {
            if (tab.Success)
                DrawSearch(width);
        }

        using (var tab = ImRaii.TabItem("Devices"))
        {
            if (tab.Success)
            {
                if (devices == null && !loading && libraryError == null)
                    LoadDevices();
                DrawDevices(width);
            }
        }
    }

    private Vector2 ListSize(float width) => new(width, 220 * Scale);

    private void DrawPlaylists(float width)
    {
        ImGui.SetNextItemWidth(width - ImGui.GetFrameHeight() - ImGui.GetStyle().ItemSpacing.X);
        ImGui.InputTextWithHint("##playlistFilter", "Filter playlists", ref playlistFilter, 100);
        ImGui.SameLine();
        if (ImGuiComponents.IconButton("##reloadPlaylists", FontAwesomeIcon.SyncAlt))
            LoadPlaylists();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Reload");

        DrawLibraryStatus();
        using var child = ImRaii.Child("##playlists", ListSize(width), true);
        if (!child.Success || playlists == null)
            return;

        var filtered = playlists.Where(p => playlistFilter.Length == 0 || p.Name.Contains(playlistFilter, StringComparison.OrdinalIgnoreCase));
        var i = 0;
        foreach (var playlist in filtered)
        {
            using var id = ImRaii.PushId(i++);
            if (ImGuiComponents.IconButton("##play", FontAwesomeIcon.Play))
                player.RunWeb(w => w.PlayContextAsync(playlist.Uri));
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(playlist.Name);
            if (playlist.Owner.Length > 0)
            {
                ImGui.SameLine();
                ImGui.TextColored(Dimmer, playlist.Owner);
            }
        }

        if (i == 0)
            ImGui.TextColored(Dim, "No playlists.");
    }

    private void DrawSearch(float width)
    {
        ImGui.SetNextItemWidth(width - ImGui.GetFrameHeight() - ImGui.GetStyle().ItemSpacing.X);
        var submit = ImGui.InputTextWithHint("##search", "Search songs (Enter)", ref searchQuery, 200, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        submit |= ImGuiComponents.IconButton("##doSearch", FontAwesomeIcon.Search);
        if (submit && searchQuery.Trim().Length > 0)
        {
            var query = searchQuery.Trim();
            LoadAsync(async () => searchResults = await player.Web.SearchTracksAsync(query));
        }

        DrawLibraryStatus();
        using var child = ImRaii.Child("##results", ListSize(width), true);
        if (!child.Success || searchResults == null)
            return;

        if (searchResults.Count == 0)
            ImGui.TextColored(Dim, "No results.");

        var textWidth = width - 2 * (ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X) - 3 * ImGui.GetStyle().WindowPadding.X;
        for (var i = 0; i < searchResults.Count; i++)
        {
            var track = searchResults[i];
            using var id = ImRaii.PushId(i);
            if (ImGuiComponents.IconButton("##play", FontAwesomeIcon.Play))
                player.RunWeb(w => w.PlayTracksAsync([track.Uri]));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Play now");
            ImGui.SameLine();
            if (ImGuiComponents.IconButton("##queue", FontAwesomeIcon.Plus))
                player.RunWeb(w => w.QueueAsync(track.Uri));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Add to queue");
            ImGui.SameLine();
            using (ImRaii.Group())
            {
                ImGui.TextUnformatted(Fit(track.Name, textWidth));
                ImGui.TextColored(Dimmer, Fit($"{track.Artists} · {FormatTime((float)track.Duration.TotalSeconds)}", textWidth));
            }
        }
    }

    private void DrawDevices(float width)
    {
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.SyncAlt, "Refresh"))
            LoadDevices();
        DrawLibraryStatus();

        using var child = ImRaii.Child("##devices", ListSize(width), true);
        if (!child.Success || devices == null)
            return;

        if (devices.Count == 0)
            ImGui.TextColored(Dim, "No devices found. Open Spotify on a device first.");

        foreach (var device in devices)
        {
            using var id = ImRaii.PushId(device.Id);
            var icon = device.Type switch
            {
                "Computer" => FontAwesomeIcon.Desktop,
                "Smartphone" => FontAwesomeIcon.MobileAlt,
                "Speaker" => FontAwesomeIcon.VolumeUp,
                "TV" => FontAwesomeIcon.Tv,
                _ => FontAwesomeIcon.Headphones,
            };
            using (ImRaii.PushColor(ImGuiCol.Text, Accent, device.IsActive))
            {
                if (ImGuiComponents.IconButton("##transfer", icon))
                {
                    player.RunWeb(w => w.TransferAsync(device.Id));
                    LoadAsync(async () =>
                    {
                        await Task.Delay(1000);
                        devices = await player.Web.GetDevicesAsync();
                    });
                }
            }

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(device.IsActive ? "Currently playing here" : "Play on this device");
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(device.Name);
            ImGui.SameLine();
            ImGui.TextColored(Dimmer, device.IsActive ? $"{device.Type} · active" : device.Type);
        }
    }

    private void DrawLibraryStatus()
    {
        if (loading)
            ImGui.TextColored(Dim, "Loading...");
        else if (libraryError != null)
            ImGui.TextColored(ErrorColor, libraryError);
    }

    private void LoadPlaylists() => LoadAsync(async () => playlists = await player.Web.GetPlaylistsAsync());
    private void LoadDevices() => LoadAsync(async () => devices = await player.Web.GetDevicesAsync());

    private void LoadAsync(Func<Task> load)
    {
        if (loading)
            return;
        loading = true;
        libraryError = null;
        Task.Run(async () =>
        {
            try
            {
                await load();
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, "Spotify library request failed");
                libraryError = ex.Message;
            }
            finally
            {
                loading = false;
            }
        });
    }

    #endregion

    #region Helpers

    private static void Icon(FontAwesomeIcon icon, Vector2 size, float y, bool enabled, string tooltip, Action onClick)
    {
        ImGui.SetCursorPosY(y);
        using (ImRaii.Disabled(!enabled))
        {
            if (ImGuiComponents.IconButton($"##{icon}", icon, size))
                onClick();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(tooltip);
    }

    private static void IconToggle(FontAwesomeIcon icon, Vector2 size, float y, bool active, bool enabled, string tooltip, Action onClick)
    {
        using (ImRaii.PushColor(ImGuiCol.Text, Accent, active))
            Icon(icon, size, y, enabled, tooltip, onClick);
    }

    /// <summary>Truncates text with an ellipsis so it fits in <paramref name="width"/> pixels.</summary>
    private static string Fit(string text, float width)
    {
        if (ImGui.CalcTextSize(text).X <= width)
            return text;

        const string ellipsis = "...";
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (ImGui.CalcTextSize(text[..mid] + ellipsis).X <= width)
                lo = mid;
            else
                hi = mid - 1;
        }

        return text[..lo].TrimEnd() + ellipsis;
    }

    private static string FormatTime(float seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
    }

    #endregion

    public void Dispose() => artwork.Dispose();
}
