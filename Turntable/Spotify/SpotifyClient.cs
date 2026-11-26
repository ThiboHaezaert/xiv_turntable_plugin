using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Dalamud.Utility;

namespace Turntable.Spotify;

public sealed class SpotifyApiException(HttpStatusCode status, string? reason, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    public string? Reason { get; } = reason;
}

/// <summary>
/// Spotify Web API client using the Authorization Code + PKCE flow, so no client secret is needed.
/// The OAuth redirect is caught by a tiny loopback HTTP listener on 127.0.0.1.
/// </summary>
internal sealed class SpotifyClient : IDisposable
{
    private const string AccountsBase = "https://accounts.spotify.com";
    private const string ApiBase = "https://api.spotify.com/v1/";

    private static readonly string[] Scopes =
    [
        "user-read-playback-state",
        "user-modify-playback-state",
        "user-read-currently-playing",
        "playlist-read-private",
        "playlist-read-collaborative",
    ];

    private readonly Configuration config;
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly SemaphoreSlim tokenLock = new(1, 1);

    private string? accessToken;
    private DateTime accessTokenExpiresUtc;
    private CancellationTokenSource? authCts;

    public SpotifyClient(Configuration config)
    {
        this.config = config;
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Turntable-Dalamud/1.0");
    }

    public bool IsAuthenticated => !string.IsNullOrEmpty(config.SpotifyRefreshToken) && !string.IsNullOrWhiteSpace(config.SpotifyClientId);
    public bool IsAuthorizing => authCts != null;
    public string? Status { get; private set; }
    public string? UserName { get; private set; }

    /// <summary>Spotify is rate limiting us until this time; pollers should back off.</summary>
    public DateTime RateLimitedUntilUtc { get; private set; }

    public string RedirectUri => $"http://127.0.0.1:{config.SpotifyRedirectPort}/callback";

    #region Authorization

    public void BeginAuthorization()
    {
        CancelAuthorization();
        if (string.IsNullOrWhiteSpace(config.SpotifyClientId))
        {
            Status = "Enter your Spotify app's Client ID first.";
            return;
        }

        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        authCts = cts;
        Status = "Waiting for you to log in through your browser...";
        _ = Task.Run(async () =>
        {
            try
            {
                await AuthorizeAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                Status = "Login cancelled or timed out.";
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, "Spotify authorization failed");
                Status = $"Login failed: {ex.Message}";
            }
            finally
            {
                if (authCts == cts)
                    authCts = null;
                cts.Dispose();
            }
        });
    }

    public void CancelAuthorization()
    {
        var cts = authCts;
        authCts = null;
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Disconnect()
    {
        CancelAuthorization();
        accessToken = null;
        UserName = null;
        config.SpotifyRefreshToken = null;
        SaveConfig();
        Status = "Disconnected.";
    }

    private async Task AuthorizeAsync(CancellationToken ct)
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));
        var clientId = config.SpotifyClientId.Trim();
        var redirectUri = RedirectUri;

        var listener = new TcpListener(IPAddress.Loopback, config.SpotifyRedirectPort);
        try
        {
            listener.Start();
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException($"Port {config.SpotifyRedirectPort} is in use. Pick another redirect port in settings (and update it in your Spotify app).", ex);
        }

        using var stopListener = ct.Register(listener.Stop);
        try
        {
            var authorizeUrl = $"{AccountsBase}/authorize?" + Query(new()
            {
                ["client_id"] = clientId,
                ["response_type"] = "code",
                ["redirect_uri"] = redirectUri,
                ["code_challenge_method"] = "S256",
                ["code_challenge"] = challenge,
                ["scope"] = string.Join(' ', Scopes),
                ["state"] = state,
            });
            Util.OpenLink(authorizeUrl);

            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                await using var stream = client.GetStream();
                var target = await ReadRequestTargetAsync(stream, ct);
                if (target == null || !target.StartsWith("/callback", StringComparison.Ordinal))
                {
                    await WriteResponseAsync(stream, "404 Not Found", "Not found.", ct);
                    continue;
                }

                var query = HttpUtility.ParseQueryString(target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : string.Empty);
                if (query["state"] != state)
                {
                    await WriteResponseAsync(stream, "400 Bad Request", "Login state mismatch. Please try again from the game.", ct);
                    continue;
                }

                if (query["error"] is { } error)
                {
                    await WriteResponseAsync(stream, "200 OK", $"Spotify login was not completed ({error}). You can close this tab.", ct);
                    Status = $"Login was not completed: {error}";
                    return;
                }

                var code = query["code"];
                if (string.IsNullOrEmpty(code))
                {
                    await WriteResponseAsync(stream, "400 Bad Request", "Missing authorization code.", ct);
                    continue;
                }

                await WriteResponseAsync(stream, "200 OK", "Turntable is connected to Spotify. You can close this tab and return to the game.", ct);

                await RequestTokenAsync(new()
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["redirect_uri"] = redirectUri,
                    ["client_id"] = clientId,
                    ["code_verifier"] = verifier,
                }, ct);

                await LoadProfileAsync(ct);
                Status = UserName != null ? $"Connected as {UserName}." : "Connected.";
                return;
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task<string?> ReadRequestTargetAsync(Stream stream, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
        var requestLine = await reader.ReadLineAsync(ct);
        // Drain the headers so the browser doesn't see a reset before our response.
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(ct))) { }

        var parts = requestLine?.Split(' ');
        return parts is { Length: >= 2 } && parts[0] == "GET" ? parts[1] : null;
    }

    private static async Task WriteResponseAsync(Stream stream, string status, string message, CancellationToken ct)
    {
        var html = $"<!doctype html><html><head><meta charset=\"utf-8\"><title>Turntable</title></head>" +
                   $"<body style=\"font-family:system-ui,sans-serif;background:#121212;color:#eee;display:grid;place-items:center;height:100vh;margin:0\">" +
                   $"<p style=\"font-size:1.2rem\">{WebUtility.HtmlEncode(message)}</p></body></html>";
        var body = Encoding.UTF8.GetBytes(html);
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    private async Task RequestTokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var response = await http.PostAsync($"{AccountsBase}/api/token", new FormUrlEncodedContent(form), ct);
        var json = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        var root = doc.RootElement;

        if (!response.IsSuccessStatusCode)
        {
            var error = root.TryGetProperty("error", out var e) ? e.ToString() : response.StatusCode.ToString();
            var description = root.TryGetProperty("error_description", out var d) ? d.GetString() : null;
            if (error == "invalid_grant" && form["grant_type"] == "refresh_token")
            {
                // The refresh token was revoked or expired; the user has to log in again.
                config.SpotifyRefreshToken = null;
                SaveConfig();
                Status = "Spotify session expired. Please connect again.";
            }

            throw new SpotifyApiException(response.StatusCode, error, $"Spotify token request failed: {description ?? error}");
        }

        accessToken = root.GetProperty("access_token").GetString();
        accessTokenExpiresUtc = DateTime.UtcNow.AddSeconds(root.GetProperty("expires_in").GetInt32());
        if (root.TryGetProperty("refresh_token", out var refresh) && refresh.GetString() is { Length: > 0 } newRefresh)
        {
            config.SpotifyRefreshToken = newRefresh;
            SaveConfig();
        }
    }

    private async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        await tokenLock.WaitAsync(ct);
        try
        {
            if (!forceRefresh && accessToken != null && DateTime.UtcNow < accessTokenExpiresUtc.AddSeconds(-60))
                return accessToken;

            var refreshToken = config.SpotifyRefreshToken ?? throw new InvalidOperationException("Not connected to Spotify.");
            await RequestTokenAsync(new()
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["client_id"] = config.SpotifyClientId.Trim(),
            }, ct);
            return accessToken!;
        }
        finally
        {
            tokenLock.Release();
        }
    }

    public async Task LoadProfileAsync(CancellationToken ct = default)
    {
        using var doc = await GetJsonAsync("me", ct);
        var root = doc?.RootElement;
        UserName = root?.TryGetProperty("display_name", out var n) == true && n.GetString() is { Length: > 0 } name
            ? name
            : root?.TryGetProperty("id", out var id) == true ? id.GetString() : null;
    }

    #endregion

    #region Requests

    /// <summary>Sends an API request, refreshing the access token once on 401. Throws <see cref="SpotifyApiException"/> on failure.</summary>
    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetAccessTokenAsync(forceRefresh: attempt > 0, ct);
            using var request = new HttpRequestMessage(method, ApiBase + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body != null)
                request.Content = JsonContent.Create(body);
            else if (method != HttpMethod.Get)
                request.Content = new ByteArrayContent([]); // Spotify wants Content-Length on body-less PUT/POST.

            var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                continue;
            }

            if (response.IsSuccessStatusCode)
                return response;

            using (response)
                throw await ToExceptionAsync(response, ct);
        }
    }

    public async Task<JsonDocument?> GetJsonAsync(string path, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, ct);
        if (response.StatusCode == HttpStatusCode.NoContent)
            return null;
        var json = await response.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(json) ? null : JsonDocument.Parse(json);
    }

    public async Task SendCommandAsync(HttpMethod method, string path, object? body = null, CancellationToken ct = default)
    {
        using var _ = await SendAsync(method, path, body, ct);
    }

    private async Task<SpotifyApiException> ToExceptionAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retry = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5);
            RateLimitedUntilUtc = DateTime.UtcNow + retry;
        }

        string? message = null, reason = null;
        try
        {
            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                message = error.TryGetProperty("message", out var m) ? m.GetString() : null;
                reason = error.TryGetProperty("reason", out var r) ? r.GetString() : null;
            }
        }
        catch (JsonException) { }

        message = reason switch
        {
            "PREMIUM_REQUIRED" => "Spotify Premium is required to control playback through the Web API.",
            "NO_ACTIVE_DEVICE" => "No active Spotify device. Open Spotify somewhere and play something.",
            _ => message ?? $"Spotify returned {(int)response.StatusCode} {response.ReasonPhrase}",
        };
        return new SpotifyApiException(response.StatusCode, reason, message);
    }

    #endregion

    private void SaveConfig() => Plugin.Framework.RunOnFrameworkThread(config.Save);

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Query(Dictionary<string, string> values)
        => string.Join('&', values.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

    public void Dispose()
    {
        CancelAuthorization();
        http.Dispose();
        tokenLock.Dispose();
    }
}
