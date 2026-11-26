using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Turntable.Playback;

namespace Turntable.Lyrics;

public enum LyricsStatus
{
    Loading,
    Synced,
    PlainOnly,
    Instrumental,
    NotFound,
    Error,
}

public sealed record LyricLine(TimeSpan Time, string Text);

public sealed record LyricsResult(LyricsStatus Status, IReadOnlyList<LyricLine> Lines, string? Message = null)
{
    public static readonly LyricsResult Loading = new(LyricsStatus.Loading, []);

    /// <summary>Index of the line being sung at <paramref name="position"/>, or -1 before the first line.</summary>
    public int IndexAt(TimeSpan position)
    {
        if (Status != LyricsStatus.Synced)
            return -1;
        int lo = 0, hi = Lines.Count - 1, found = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (Lines[mid].Time <= position)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return found;
    }
}

/// <summary>Fetches lyrics from LRCLIB (https://lrclib.net), a free open lyrics database with time-synced lyrics.</summary>
internal sealed partial class LyricsService : IDisposable
{
    private const string ApiBase = "https://lrclib.net/api/";
    private const int CacheLimit = 64;

    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly ConcurrentDictionary<string, LyricsResult> cache = new();
    private readonly ConcurrentQueue<string> cacheOrder = new();

    public LyricsService()
    {
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Turntable-Dalamud/0.1");
    }

    /// <summary>Returns the lyrics for <paramref name="state"/>, starting a background lookup on first request.</summary>
    public LyricsResult Get(PlaybackState state)
    {
        var key = state.TrackKey;
        if (cache.TryGetValue(key, out var result))
            return result;

        if (cache.TryAdd(key, LyricsResult.Loading))
        {
            cacheOrder.Enqueue(key);
            while (cacheOrder.Count > CacheLimit && cacheOrder.TryDequeue(out var old))
                cache.TryRemove(old, out _);
            _ = Task.Run(() => LoadAsync(key, state));
        }

        return LyricsResult.Loading;
    }

    /// <summary>Forget a cached result (e.g. to retry after an error).</summary>
    public void Invalidate(PlaybackState state) => cache.TryRemove(state.TrackKey, out _);

    private async Task LoadAsync(string key, PlaybackState state)
    {
        LyricsResult result;
        try
        {
            result = await LookupAsync(state);
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug(ex, "Lyrics lookup failed");
            result = new LyricsResult(LyricsStatus.Error, [], $"Couldn't load lyrics: {ex.Message}");
        }

        // Only store if the entry wasn't evicted/invalidated in the meantime.
        if (cache.TryGetValue(key, out var existing) && existing.Status == LyricsStatus.Loading)
            cache[key] = result;
    }

    private async Task<LyricsResult> LookupAsync(PlaybackState state)
    {
        var title = state.Title.Trim();
        var artist = PrimaryArtist(state.Artist);
        if (title.Length == 0)
            return new LyricsResult(LyricsStatus.NotFound, []);

        // 1) Exact match on title/artist/album/duration (LRCLIB tolerates ±2s on duration).
        if (state.Duration > TimeSpan.Zero && artist.Length > 0)
        {
            var url = $"get?track_name={Esc(title)}&artist_name={Esc(artist)}&album_name={Esc(state.Album)}" +
                      $"&duration={(int)Math.Round(state.Duration.TotalSeconds)}";
            using var response = await http.GetAsync(ApiBase + url);
            if (response.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var exact = FromRecord(doc.RootElement);
                if (exact.Status is LyricsStatus.Synced or LyricsStatus.Instrumental)
                    return exact;
            }
            else if (response.StatusCode != HttpStatusCode.NotFound)
            {
                response.EnsureSuccessStatusCode();
            }
        }

        // 2) Fuzzy search, preferring synced lyrics with the closest duration.
        var searchUrl = artist.Length > 0
            ? $"search?track_name={Esc(CleanTitle(title))}&artist_name={Esc(artist)}"
            : $"search?q={Esc(CleanTitle(title))}";
        using (var response = await http.GetAsync(ApiBase + searchUrl))
        {
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return new LyricsResult(LyricsStatus.NotFound, []);

            var candidates = doc.RootElement.EnumerateArray()
                .Select(e => (Element: e, Delta: DurationDelta(e, state.Duration)))
                .Where(c => state.Duration <= TimeSpan.Zero || c.Delta <= 5)
                .OrderByDescending(c => HasString(c.Element, "syncedLyrics"))
                .ThenBy(c => c.Delta)
                .ToList();

            return candidates.Count == 0 ? new LyricsResult(LyricsStatus.NotFound, []) : FromRecord(candidates[0].Element);
        }
    }

    private static LyricsResult FromRecord(JsonElement e)
    {
        if (e.TryGetProperty("instrumental", out var inst) && inst.ValueKind == JsonValueKind.True)
            return new LyricsResult(LyricsStatus.Instrumental, []);

        if (e.TryGetProperty("syncedLyrics", out var synced) && synced.GetString() is { Length: > 0 } lrc)
        {
            var lines = ParseLrc(lrc);
            if (lines.Count > 0)
                return new LyricsResult(LyricsStatus.Synced, lines);
        }

        if (e.TryGetProperty("plainLyrics", out var plain) && plain.GetString() is { Length: > 0 } text)
            return new LyricsResult(LyricsStatus.PlainOnly,
                text.Split('\n').Select(l => new LyricLine(TimeSpan.Zero, l.TrimEnd('\r'))).ToList());

        return new LyricsResult(LyricsStatus.NotFound, []);
    }

    [GeneratedRegex(@"\[(\d+):(\d+(?:[.:]\d+)?)\]")]
    private static partial Regex TimestampRegex();

    public static List<LyricLine> ParseLrc(string lrc)
    {
        var lines = new List<LyricLine>();
        foreach (var raw in lrc.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var matches = TimestampRegex().Matches(line);
            if (matches.Count == 0)
                continue; // metadata tags like [ar:...] or junk

            var text = line[(matches[^1].Index + matches[^1].Length)..].Trim();
            foreach (Match m in matches)
            {
                var minutes = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                var seconds = double.Parse(m.Groups[2].Value.Replace(':', '.'), CultureInfo.InvariantCulture);
                lines.Add(new LyricLine(TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds), text));
            }
        }

        lines.Sort((a, b) => a.Time.CompareTo(b.Time));
        return lines;
    }

    /// <summary>"Artist A, Artist B" -> "Artist A". LRCLIB matches best on the main artist.</summary>
    private static string PrimaryArtist(string artist)
    {
        var comma = artist.IndexOf(", ", StringComparison.Ordinal);
        return (comma > 0 ? artist[..comma] : artist).Trim();
    }

    /// <summary>Strips "- Remastered 2011", "(feat. X)" etc. for fuzzy search.</summary>
    private static string CleanTitle(string title)
    {
        var cleaned = Regex.Replace(title, @"\s*[\(\[](feat\.?|ft\.?|with|remaster|live|mono|stereo)[^\)\]]*[\)\]]", string.Empty, RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"\s+-\s+(\d{4}\s+)?(remaster|live|mono|stereo|single|radio edit|version)[^-]*$", string.Empty, RegexOptions.IgnoreCase);
        return cleaned.Trim().Length > 0 ? cleaned.Trim() : title;
    }

    private static double DurationDelta(JsonElement e, TimeSpan duration)
        => e.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number && duration > TimeSpan.Zero
            ? Math.Abs(d.GetDouble() - duration.TotalSeconds)
            : 0;

    private static bool HasString(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Length > 0;

    private static string Esc(string s) => Uri.EscapeDataString(s);

    public void Dispose() => http.Dispose();
}
