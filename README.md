# Turntable

A Dalamud plugin for FINAL FANTASY XIV that lets you control Spotify without tabbing out.

- Now playing with album art, a seekable progress bar, play/pause, previous/next, shuffle, repeat and volume
- Real-time synced lyrics from [LRCLIB](https://lrclib.net). The current line is highlighted and stays centred, clicking a line seeks to it, and there's an adjustable sync offset
- Compact mini-player mode
- Optional toast or chat message when the track changes
- Slash commands that also work in macros

## Two ways to talk to Spotify

| | Windows media controls | Spotify Web API |
|---|---|---|
| Setup | None | Register a free Spotify app, paste its Client ID, log in once |
| Spotify Premium | Not needed | Required for playback control |
| Play/pause, skip, seek, track info, art | ✅ | ✅ |
| Volume | ✅ (Spotify's slider in the Windows volume mixer) | ✅ (Spotify's own volume) |
| Shuffle / repeat | ✅ if Spotify exposes them | ✅ |
| Playlists, search, queue, switching devices | ❌ | ✅ |
| Controls Spotify on other devices (phone, speaker) | ❌ | ✅ |

In **Auto** mode (the default) the plugin uses the Web API when you've connected an account and falls back to Windows media controls when you haven't.

### Connecting the Web API

1. Open the [Spotify developer dashboard](https://developer.spotify.com/dashboard) and create an app.
2. Add the redirect URI `http://127.0.0.1:5543/callback`. The settings window shows the exact value, with a copy button.
3. Tick **Web API**, save, and copy the app's **Client ID** into Turntable's settings.
4. Click **Connect Spotify** and log in through the browser tab that opens.

The login uses PKCE, so no client secret is needed. The refresh token is kept in the plugin's config file in plain text.

## Commands

| Command | |
|---|---|
| `/tt` or `/turntable` | Toggle the player |
| `/tt play`, `/tt pause`, `/tt toggle` | Playback |
| `/tt next`, `/tt prev` | Skip |
| `/tt vol 40`, `/tt vol +10`, `/tt vol -10` | Volume |
| `/tt shuffle [on\|off]`, `/tt repeat [off\|on\|track]` | Shuffle / repeat. With no argument they toggle (shuffle) or cycle (repeat) |
| `/tt now` | Print the current track in chat |
| `/tt lyrics` | Toggle the lyrics window |
| `/tt mini` | Toggle compact mode |
| `/tt config` | Settings |

## Building and loading

Requirements: the .NET 10 SDK and XIVLauncher with Dalamud, run at least once.

```
dotnet build -c Release
```

In game, go to `/xlsettings` → **Experimental** and add the full path to `Turntable\bin\x64\Release\Turntable.dll` under **Dev Plugin Locations**. Then go to `/xlplugins` → **Dev Tools** → **Installed Dev Plugins** and enable Turntable.

## Layout

- `Turntable/Playback/MediaSessionSource.cs`: Windows media session (SMTC) backend
- `Turntable/Playback/SpotifyAudioVolume.cs`: Spotify's volume in the Windows mixer (Core Audio COM)
- `Turntable/Spotify/SpotifyClient.cs`: OAuth PKCE login and HTTP for the Web API
- `Turntable/Spotify/SpotifyWebSource.cs`: Web API backend, plus playlists, search and devices
- `Turntable/Lyrics/LyricsService.cs`: LRCLIB lookup and LRC parsing
- `Turntable/Playback/PlayerController.cs`: picks the backend and runs commands off the game thread
- `Turntable/Windows/`: player and settings windows
