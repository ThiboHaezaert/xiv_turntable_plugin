using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Turntable.Lyrics;
using Turntable.Playback;

namespace Turntable.Windows;

public sealed class LyricsWindow : Window, IDisposable
{
    private static readonly Vector4 Accent = new(0.114f, 0.725f, 0.329f, 1f);
    private static readonly Vector4 Past = new(0.55f, 0.55f, 0.55f, 1f);
    private static readonly Vector4 Upcoming = new(0.85f, 0.85f, 0.85f, 1f);
    private static readonly Vector4 Dim = new(0.6f, 0.6f, 0.6f, 1f);

    private readonly Configuration config;
    private readonly PlayerController player;
    private readonly LyricsService lyrics;

    private readonly SizedFont font = new();

    private string? lastTrackKey;
    private int lastIndex = -2;
    private DateTime manualScrollUntil;
    private bool showToolbar;
    private bool usingSizedFont;

    internal LyricsWindow(Plugin plugin, PlayerController player, LyricsService lyrics)
        : base("Lyrics###TurntableLyrics", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        config = plugin.Configuration;
        this.player = player;
        this.lyrics = lyrics;
        Size = new Vector2(380, 420);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(220, 120), MaximumSize = new Vector2(4000, 4000) };

        TitleBarButtons =
        [
            new TitleBarButton
            {
                Icon = FontAwesomeIcon.SlidersH,
                IconOffset = new Vector2(2, 1),
                Click = _ => showToolbar = !showToolbar,
                ShowTooltip = () => ImGui.SetTooltip("Font size & sync offset"),
            },
            new TitleBarButton
            {
                Icon = FontAwesomeIcon.Minus,
                IconOffset = new Vector2(2, 1),
                Click = _ => Nudge(-250),
                ShowTooltip = () => ImGui.SetTooltip($"Lyrics earlier (offset {config.LyricsOffsetMs:+0;-0;0} ms)"),
            },
            new TitleBarButton
            {
                Icon = FontAwesomeIcon.Plus,
                IconOffset = new Vector2(2, 1),
                Click = _ => Nudge(250),
                ShowTooltip = () => ImGui.SetTooltip($"Lyrics later (offset {config.LyricsOffsetMs:+0;-0;0} ms)"),
            },
        ];
    }

    private void Nudge(int ms)
    {
        config.LyricsOffsetMs = Math.Clamp(config.LyricsOffsetMs + ms, -10000, 10000);
        config.Save();
    }

    public override void Draw()
    {
        if (showToolbar)
            DrawToolbar();

        using var sized = font.Push(config.LyricsFontSize);
        usingSizedFont = sized != null;
        DrawBody();
    }

    private void DrawToolbar()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var size = config.LyricsFontSize;
        ImGui.SetNextItemWidth(130 * scale);
        if (ImGui.SliderInt("##fontSize", ref size, Configuration.MinLyricsFontSize, Configuration.MaxLyricsFontSize, "Size %dpx"))
        {
            config.LyricsFontSize = size;
            config.Save();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Lyrics font size. Ctrl+click to type a value.");

        ImGui.SameLine();
        var offset = config.LyricsOffsetMs;
        ImGui.SetNextItemWidth(130 * scale);
        if (ImGui.InputInt("##offset", ref offset, 100, 500))
        {
            config.LyricsOffsetMs = Math.Clamp(offset, -10000, 10000);
            config.Save();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Sync offset in ms. Positive shows lines later.");
        ImGui.SameLine();
        ImGui.TextColored(Dim, "ms");
        ImGui.Separator();
    }

    private void DrawBody()
    {
        var state = player.State;
        if (state == null || state.Title.Length == 0)
        {
            Centered(Dim, "Nothing playing");
            return;
        }

        if (state.TrackKey != lastTrackKey)
        {
            lastTrackKey = state.TrackKey;
            lastIndex = -2;
            manualScrollUntil = default;
        }

        var result = lyrics.Get(state);
        switch (result.Status)
        {
            case LyricsStatus.Loading:
                Centered(Dim, "Looking for lyrics...");
                return;
            case LyricsStatus.Instrumental:
                Centered(Dim, "Instrumental");
                return;
            case LyricsStatus.NotFound:
                Centered(Dim, "No lyrics found for this track.");
                return;
            case LyricsStatus.Error:
                Centered(Dim, result.Message ?? "Couldn't load lyrics.");
                ImGui.SetCursorPosX((ImGui.GetWindowWidth() - 80 * ImGuiHelpers.GlobalScale) / 2);
                if (ImGui.Button("Retry", new Vector2(80 * ImGuiHelpers.GlobalScale, 0)))
                    lyrics.Invalidate(state);
                return;
        }

        DrawLines(state, result);
    }

    private void DrawLines(PlaybackState state, LyricsResult result)
    {
        var synced = result.Status == LyricsStatus.Synced;
        var position = state.CurrentPosition - TimeSpan.FromMilliseconds(config.LyricsOffsetMs);
        var current = result.IndexAt(position);
        var canSeek = synced && state.Can(PlaybackCapabilities.Seek);

        using var child = ImRaii.Child("##lyrics", Vector2.Zero, false, ImGuiWindowFlags.NoScrollbar);
        if (!child.Success)
            return;

        var viewHeight = ImGui.GetWindowHeight();
        var width = ImGui.GetContentRegionAvail().X;
        var lineGap = ImGui.GetFontSize() * 0.35f;

        // Mouse-wheel scrolling pauses auto-follow for a few seconds.
        if (ImGui.IsWindowHovered() && ImGui.GetIO().MouseWheel != 0)
        {
            ImGui.SetScrollY(ImGui.GetScrollY() - ImGui.GetIO().MouseWheel * ImGui.GetTextLineHeightWithSpacing() * 3);
            manualScrollUntil = DateTime.UtcNow.AddSeconds(4);
        }

        if (!synced)
            ImGui.TextColored(Dim, "Unsynced lyrics");

        // Padding so the first and last lines can sit in the middle of the view.
        if (synced)
            ImGui.Dummy(new Vector2(1, viewHeight / 2));

        var currentTop = 0f;
        var currentHeight = 0f;
        for (var i = 0; i < result.Lines.Count; i++)
        {
            var line = result.Lines[i];
            var top = ImGui.GetCursorPosY();
            var color = !synced ? Upcoming : i == current ? Accent : i < current ? Past : Upcoming;

            if (line.Text.Length == 0)
            {
                // The sized font has the icons merged in; otherwise fall back to Dalamud's icon font.
                using (ImRaii.PushFont(UiBuilder.IconFont, !usingSizedFont))
                    CenteredLine(color, FontAwesomeIcon.Music.ToIconString(), width);
            }
            else
            {
                CenteredLine(color, line.Text, width);
            }

            if (canSeek && ImGui.IsItemHovered())
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                if (ImGui.IsItemClicked())
                {
                    var target = line.Time + TimeSpan.FromMilliseconds(config.LyricsOffsetMs);
                    player.Seek(target < TimeSpan.Zero ? TimeSpan.Zero : target);
                    manualScrollUntil = default;
                }
            }

            if (i == current)
            {
                currentTop = top;
                currentHeight = ImGui.GetCursorPosY() - top;
            }

            ImGui.Dummy(new Vector2(1, lineGap));
        }

        if (synced)
            ImGui.Dummy(new Vector2(1, viewHeight / 2));

        // Smoothly keep the current line centred, unless the user is scrolling.
        if (synced && DateTime.UtcNow > manualScrollUntil)
        {
            var target = current >= 0 ? currentTop + currentHeight / 2 - viewHeight / 2 : 0;
            var scroll = ImGui.GetScrollY();
            var jump = lastIndex == -2 || Math.Abs(target - scroll) > viewHeight * 2;
            var t = Math.Clamp(ImGui.GetIO().DeltaTime * 8f, 0f, 1f);
            ImGui.SetScrollY(jump ? target : scroll + (target - scroll) * t);
        }

        lastIndex = current;
    }

    /// <summary>
    /// Draws text centred horizontally. Long text is wrapped here (not by ImGui, whose wrapping is
    /// left-aligned) so every wrapped row is centred too. The rows form one group, so hover/click
    /// checks after this call cover the whole lyric line.
    /// </summary>
    private static void CenteredLine(Vector4 color, string text, float width)
    {
        using var c = ImRaii.PushColor(ImGuiCol.Text, color);
        var left = ImGui.GetCursorPosX();
        using var group = ImRaii.Group();
        foreach (var row in WrapRows(text, width))
        {
            var rowWidth = ImGui.CalcTextSize(row).X;
            ImGui.SetCursorPosX(left + Math.Max(0, (width - rowWidth) / 2));
            ImGui.TextUnformatted(row);
        }
    }

    /// <summary>Greedy word wrap; words too long for a row (or text without spaces, e.g. Japanese) are split by character.</summary>
    private static List<string> WrapRows(string text, float width)
    {
        var rows = new List<string>();
        if (ImGui.CalcTextSize(text).X <= width || width <= 0)
        {
            rows.Add(text);
            return rows;
        }

        var row = string.Empty;
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = row.Length == 0 ? word : $"{row} {word}";
            if (ImGui.CalcTextSize(candidate).X <= width)
            {
                row = candidate;
                continue;
            }

            if (row.Length > 0)
                rows.Add(row);

            // Break an over-long word into pieces that fit.
            row = string.Empty;
            foreach (var ch in word)
            {
                if (row.Length > 0 && ImGui.CalcTextSize(row + ch).X > width)
                {
                    rows.Add(row);
                    row = string.Empty;
                }

                row += ch;
            }
        }

        if (row.Length > 0)
            rows.Add(row);
        return rows;
    }

    private static void Centered(Vector4 color, string text)
    {
        var avail = ImGui.GetContentRegionAvail();
        var size = ImGui.CalcTextSize(text, false, avail.X);
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + Math.Max(0, (avail.Y - size.Y) / 2 - ImGui.GetFrameHeight()));
        CenteredLine(color, text, avail.X);
    }

    public void Dispose() => font.Dispose();
}
