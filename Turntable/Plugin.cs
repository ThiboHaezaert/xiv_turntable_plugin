using System;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Turntable.Lyrics;
using Turntable.Playback;
using Turntable.Windows;

namespace Turntable;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IToastGui ToastGui { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private static readonly string[] Commands = ["/turntable", "/tt"];

    private readonly PlayerController player;
    private readonly WindowSystem windowSystem = new("Turntable");
    private readonly PlayerWindow playerWindow;
    private readonly ConfigWindow configWindow;
    private readonly LyricsService lyrics = new();
    private readonly LyricsWindow lyricsWindow;
    private string? lastTrackKey;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        player = new PlayerController(Configuration);
        playerWindow = new PlayerWindow(this, player) { IsOpen = Configuration.OpenOnStartup };
        configWindow = new ConfigWindow(this, player);
        windowSystem.AddWindow(playerWindow);
        lyricsWindow = new LyricsWindow(this, player, lyrics);
        windowSystem.AddWindow(configWindow);
        windowSystem.AddWindow(lyricsWindow);

        foreach (var command in Commands)
        {
            CommandManager.AddHandler(command, new CommandInfo(OnCommand)
            {
                HelpMessage = "Toggle the Spotify player. Subcommands: play, pause, toggle, next, prev, vol <0-100|+n|-n>, shuffle, repeat, now, lyrics, mini, config.",
                ShowInHelp = command == Commands[0],
            });
        }

        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
        Framework.Update += OnFrameworkUpdate;
    }

    public Configuration Configuration { get; }

    public void ToggleConfigUi() => configWindow.Toggle();
    public void ToggleMainUi() => playerWindow.Toggle();
    public void ToggleLyricsUi() => lyricsWindow.Toggle();
    public bool LyricsOpen => lyricsWindow.IsOpen;

    private void OnFrameworkUpdate(IFramework framework)
    {
        player.Web.FastPolling = playerWindow.IsOpen || lyricsWindow.IsOpen;

        var state = player.State;
        if (state == null || string.IsNullOrEmpty(state.Title))
            return;

        var key = state.TrackKey;
        if (key == lastTrackKey)
            return;

        var first = lastTrackKey == null;
        lastTrackKey = key;
        if (first || !state.IsPlaying)
            return;

        var text = state.Artist.Length > 0 ? $"{state.Title} - {state.Artist}" : state.Title;
        switch (Configuration.TrackNotification)
        {
            case TrackNotification.Toast:
                ToastGui.ShowNormal($"Now playing: {text}");
                break;
            case TrackNotification.Chat:
                ChatGui.Print($"Now playing: {text}", "Turntable");
                break;
        }
    }

    private void OnCommand(string command, string args)
    {
        var parts = args.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var sub = parts.Length > 0 ? parts[0].ToLowerInvariant() : string.Empty;
        var arg = parts.Length > 1 ? parts[1].ToLowerInvariant() : string.Empty;

        switch (sub)
        {
            case "":
                playerWindow.Toggle();
                break;
            case "play":
                player.Play();
                break;
            case "pause":
                player.Pause();
                break;
            case "toggle" or "pp" or "playpause":
                player.TogglePlayPause();
                break;
            case "next" or "skip" or "n":
                player.Next();
                break;
            case "prev" or "previous" or "back" or "p":
                player.Previous();
                break;
            case "vol" or "volume" or "v":
                SetVolume(arg);
                break;
            case "shuffle":
                player.SetShuffle(arg switch { "on" => true, "off" => false, _ => player.State?.Shuffle != true });
                break;
            case "repeat":
                if (arg is "off" or "context" or "on" or "track" or "one")
                    player.SetRepeat(arg switch { "off" => RepeatMode.Off, "track" or "one" => RepeatMode.Track, _ => RepeatMode.Context });
                else
                    player.CycleRepeat();
                break;
            case "now" or "np":
                PrintNowPlaying();
                break;
            case "mini" or "compact":
                Configuration.CompactMode = !Configuration.CompactMode;
                Configuration.Save();
                playerWindow.IsOpen = true;
                break;
            case "lyrics" or "lyric" or "l":
                lyricsWindow.Toggle();
                break;
            case "config" or "settings":
                configWindow.Toggle();
                break;
            default:
                ChatGui.PrintError($"Unknown command \"{sub}\". Try: play, pause, toggle, next, prev, vol <n>, shuffle, repeat, now, lyrics, mini, config.", "Turntable");
                break;
        }
    }

    private void SetVolume(string arg)
    {
        var current = player.State?.Volume;
        if (arg.Length == 0)
        {
            ChatGui.Print(current is { } v ? $"Volume: {v}%" : "Volume isn't available right now.", "Turntable");
            return;
        }

        var relative = arg[0] is '+' or '-';
        if (!int.TryParse(arg.TrimEnd('%'), out var value))
        {
            ChatGui.PrintError("Usage: /tt vol 50, /tt vol +10 or /tt vol -10", "Turntable");
            return;
        }

        if (relative && current == null)
        {
            ChatGui.PrintError("Current volume is unknown, use an absolute value like /tt vol 50.", "Turntable");
            return;
        }

        player.SetVolume(relative ? current!.Value + value : value);
    }

    private void PrintNowPlaying()
    {
        var (source, state) = player.Current;
        if (state == null)
        {
            ChatGui.Print("Nothing is playing.", "Turntable");
            return;
        }

        var position = $"{(int)state.CurrentPosition.TotalMinutes}:{state.CurrentPosition.Seconds:00}";
        var duration = $"{(int)state.Duration.TotalMinutes}:{state.Duration.Seconds:00}";
        var paused = state.IsPlaying ? string.Empty : " (paused)";
        ChatGui.Print($"{state.Title} - {state.Artist} [{position}/{duration}]{paused} via {source.Name}", "Turntable");
    }

    public void Dispose()
    {
        Framework.Update -= OnFrameworkUpdate;
        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        foreach (var command in Commands)
            CommandManager.RemoveHandler(command);

        windowSystem.RemoveAllWindows();
        playerWindow.Dispose();
        configWindow.Dispose();
        lyricsWindow.Dispose();
        lyrics.Dispose();
        player.Dispose();
    }
}
