using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

namespace VolKnob;

/// <summary>
/// Moves the volume slider inside Spotify itself via the Spotify Web API
/// (PUT /v1/me/player/volume). Requires Spotify Premium and a Client ID from
/// developer.spotify.com. Authorization uses PKCE, so no client secret is needed.
/// </summary>
internal sealed class SpotifyClient
{
    public const int Port = 47823;
    public static readonly string RedirectUri = $"http://127.0.0.1:{Port}/callback";
    private const string Scopes = "user-read-playback-state user-modify-playback-state user-read-private";
    private const long VolumeCacheMs = 4000;
    private const int MinRequestGapMs = 120;

    private const long CooldownMs = 60_000;            // after a network/API error
    private const long CountryCooldownMs = 10 * 60_000; // after "unavailable in this country"
    private const long NoDeviceCooldownMs = 15_000;     // API sees no active player

    private HttpClient _http;
    private long _unavailableUntil;

    private readonly Settings _settings;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTime _accessExpiresUtc;
    private int? _volume;
    private long _volumeAt;
    private int _pendingDelta;

    /// <summary>Called (on a worker thread) when the API can't be used right now.</summary>
    public Action<int>? Fallback;

    public bool PremiumRequired { get; private set; }
    public bool IsConnected => !string.IsNullOrWhiteSpace(_settings.ClientId) && !string.IsNullOrEmpty(_settings.RefreshToken);
    public bool CanUse => IsConnected && !PremiumRequired && !TemporarilyUnavailable;

    /// <summary>True for a while after an API error, so knob turns go straight to the mixer.</summary>
    public bool TemporarilyUnavailable => Environment.TickCount64 < Interlocked.Read(ref _unavailableUntil);

    /// <summary>True if the last API error was Spotify's "unavailable in this country".</summary>
    public bool CountryBlocked { get; private set; }

    public SpotifyClient(Settings settings)
    {
        _settings = settings;
        _http = CreateHttp(settings.Proxy);
        _ = Task.Run(WorkerAsync);
    }

    /// <summary>
    /// Proxy for Spotify API requests: empty = Windows system proxy (default),
    /// otherwise e.g. "http://127.0.0.1:10809" or "socks5://127.0.0.1:10808".
    /// </summary>
    public static HttpClient CreateHttp(string? proxy)
    {
        HttpMessageHandler handler = string.IsNullOrWhiteSpace(proxy)
            ? new SocketsHttpHandler()
            : new SocketsHttpHandler { Proxy = new WebProxy(new Uri(proxy.Trim())), UseProxy = true };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
    }

    public void ApplyProxy()
    {
        _http = CreateHttp(_settings.Proxy);
        ResetAvailability();
    }

    public void ResetAvailability()
    {
        Interlocked.Exchange(ref _unavailableUntil, 0);
        CountryBlocked = false;
        _volume = null;
    }

    /// <summary>No active Spotify device visible to the API: retry the API after a short pause.</summary>
    private void MarkNoDevice()
    {
        CountryBlocked = false;
        Interlocked.Exchange(ref _unavailableUntil, Environment.TickCount64 + NoDeviceCooldownMs);
    }

    private void MarkUnavailable(Exception ex)
    {
        bool country = ex is CountryBlockedException;
        CountryBlocked = country;
        Interlocked.Exchange(ref _unavailableUntil, Environment.TickCount64 + (country ? CountryCooldownMs : CooldownMs));
    }

    /// <summary>Queue a relative volume change. Fast knob spins are merged into fewer requests.</summary>
    public void Nudge(int deltaPercent)
    {
        lock (_lock) _pendingDelta += deltaPercent;
        _signal.Release();
    }

    /// <summary>
    /// Web API has no mute, so mute = volume 0 and the previous volume is remembered.
    /// Pressing again restores it.
    /// </summary>
    public void ToggleMute()
    {
        lock (_lock) _muteRequests++;
        _signal.Release();
    }

    /// <summary>Called (on a worker thread) when a mute toggle can't go through the API.</summary>
    public Action? MuteFallback;

    private int _muteRequests;
    private int? _volumeBeforeMute;

    private async Task HandleMuteAsync()
    {
        // Spotify returns the old volume for a second or two after a change, so trust our
        // own recent value and our own "muted by VolKnob" state over a fresh GET.
        int current = _volume is int cached && Environment.TickCount64 - _volumeAt <= VolumeCacheMs
            ? cached
            : await GetVolumeAsync().ConfigureAwait(false)
              ?? throw new InvalidOperationException("no active device with volume control");
        int target;
        if (_volumeBeforeMute is int saved)
        {
            target = saved;               // we muted it: restore
            _volumeBeforeMute = null;
        }
        else if (current > 0)
        {
            _volumeBeforeMute = current;  // mute
            target = 0;
        }
        else
        {
            target = 30;                  // was already at 0 before VolKnob: pick something audible
        }
        await SetVolumeAsync(target).ConfigureAwait(false);
        _volume = target;
        _volumeAt = Environment.TickCount64;
        Log.Write($"Spotify API: mute toggle {current}% -> {target}%");
    }

    public void Disconnect()
    {
        _settings.RefreshToken = null;
        _settings.Save();
        _accessToken = null;
        _volume = null;
        PremiumRequired = false;
    }

    private async Task WorkerAsync()
    {
        while (true)
        {
            await _signal.WaitAsync().ConfigureAwait(false);
            int delta, mutes;
            lock (_lock)
            {
                delta = _pendingDelta; _pendingDelta = 0;
                mutes = _muteRequests; _muteRequests = 0;
            }

            for (int m = 0; m < mutes % 2; m++) // two quick presses cancel out
            {
                try { await HandleMuteAsync().ConfigureAwait(false); }
                catch (Exception ex)
                {
                    Log.Write("Spotify API mute: " + ex.Message);
                    _volume = null;
                    MarkUnavailable(ex);
                    try { MuteFallback?.Invoke(); }
                    catch (Exception fx) { Log.Write("Mute fallback error: " + fx.Message); }
                }
            }
            if (delta == 0) continue;

            try
            {
                if (_volume is null || Environment.TickCount64 - _volumeAt > VolumeCacheMs)
                {
                    _volume = await GetVolumeAsync().ConfigureAwait(false);
                    if (_volume is null)
                    {
                        Log.Write("Spotify API: no active device with volume control, using mixer for 15 s");
                        MarkNoDevice();
                        RunFallback(delta);
                        continue;
                    }
                    Log.Write($"Spotify API: current volume {_volume}%");
                }

                int target = Math.Clamp(_volume.Value + delta, 0, 100);
                if (target != _volume.Value) await SetVolumeAsync(target).ConfigureAwait(false);
                if (target > 0) _volumeBeforeMute = null; // turning the knob up ends "muted" state
                _volume = target;
                _volumeAt = Environment.TickCount64;
                await Task.Delay(MinRequestGapMs).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Write("Spotify API: " + ex.Message);
                _volume = null;
                MarkUnavailable(ex);
                RunFallback(delta);
            }
        }
    }

    private void RunFallback(int delta)
    {
        try { Fallback?.Invoke(delta); }
        catch (Exception ex) { Log.Write("Fallback error: " + ex.Message); }
    }

    private async Task<int?> GetVolumeAsync()
    {
        using var response = await SendAsync(HttpMethod.Get, "https://api.spotify.com/v1/me/player").ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        await EnsureOkAsync(response).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        if (!doc.RootElement.TryGetProperty("device", out var device) || device.ValueKind != JsonValueKind.Object) return null;
        if (device.TryGetProperty("supports_volume", out var supports) && supports.ValueKind == JsonValueKind.False) return null;
        if (device.TryGetProperty("volume_percent", out var percent) && percent.ValueKind == JsonValueKind.Number)
            return percent.GetInt32();
        return null;
    }

    private async Task SetVolumeAsync(int percent)
    {
        using var response = await SendAsync(HttpMethod.Put,
            $"https://api.spotify.com/v1/me/player/volume?volume_percent={percent}").ConfigureAwait(false);
        await EnsureOkAsync(response).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url)
    {
        for (int attempt = 0; ; attempt++)
        {
            string token = await GetAccessTokenAsync(force: attempt > 0).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (method == HttpMethod.Put) request.Content = new ByteArrayContent(Array.Empty<byte>());
            var response = await _http.SendAsync(request).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                continue; // token expired early: refresh once and retry
            }
            return response;
        }
    }

    private async Task EnsureOkAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        string reason = "", message = body;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                if (error.TryGetProperty("reason", out var r)) reason = r.GetString() ?? "";
                if (error.TryGetProperty("message", out var m)) message = m.GetString() ?? body;
            }
        }
        catch (JsonException) { }

        if (response.StatusCode == HttpStatusCode.Forbidden && reason == "PREMIUM_REQUIRED")
            PremiumRequired = true;
        if (response.StatusCode == HttpStatusCode.Forbidden &&
            message.Contains("unavailable in this country", StringComparison.OrdinalIgnoreCase))
            throw new CountryBlockedException(message);
        throw new InvalidOperationException($"HTTP {(int)response.StatusCode} {reason} {message}".Trim());
    }

    private async Task<string> GetAccessTokenAsync(bool force)
    {
        await _tokenLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!force && _accessToken != null && DateTime.UtcNow < _accessExpiresUtc) return _accessToken;
            string refresh = _settings.RefreshToken ?? throw new InvalidOperationException(L.T("Spotify is not connected", "Spotify не подключён"));
            var json = await PostTokenAsync(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refresh,
                ["client_id"] = _settings.ClientId ?? "",
            }).ConfigureAwait(false);
            ApplyToken(json);
            return _accessToken!;
        }
        finally { _tokenLock.Release(); }
    }

    private async Task<JsonDocument> PostTokenAsync(Dictionary<string, string> form)
    {
        using var response = await _http.PostAsync("https://accounts.spotify.com/api/token",
            new FormUrlEncodedContent(form)).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            if (body.Contains("invalid_grant") && form["grant_type"] == "refresh_token")
            {
                _settings.RefreshToken = null; // revoked or expired: user must connect again
                _settings.Save();
            }
            throw new InvalidOperationException($"Token error HTTP {(int)response.StatusCode}: {body}");
        }
        return JsonDocument.Parse(body);
    }

    private void ApplyToken(JsonDocument json)
    {
        using (json)
        {
            var root = json.RootElement;
            _accessToken = root.GetProperty("access_token").GetString();
            int expiresIn = root.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 3600;
            _accessExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 60));
            if (root.TryGetProperty("refresh_token", out var r) && r.GetString() is { Length: > 0 } refresh)
            {
                _settings.RefreshToken = refresh;
                _settings.Save();
            }
        }
    }

    /// <summary>Opens the browser for Spotify login and waits for the redirect back to 127.0.0.1.</summary>
    public async Task<(string Name, bool Premium, bool CountryBlocked)> ConnectAsync()
    {
        string clientId = _settings.ClientId?.Trim() ?? throw new InvalidOperationException(L.T("Client ID is not set", "Не указан Client ID"));
        string verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        string state = Base64Url(RandomNumberGenerator.GetBytes(16));

        var listener = new TcpListener(IPAddress.Loopback, Port);
        try { listener.Start(); }
        catch (SocketException) { throw new InvalidOperationException(L.T($"Port {Port} is used by another program.", $"Порт {Port} занят другой программой.")); }

        try
        {
            var query = new Dictionary<string, string>
            {
                ["response_type"] = "code",
                ["client_id"] = clientId,
                ["scope"] = Scopes,
                ["redirect_uri"] = RedirectUri,
                ["code_challenge_method"] = "S256",
                ["code_challenge"] = challenge,
                ["state"] = state,
            };
            string url = "https://accounts.spotify.com/authorize?" +
                string.Join("&", query.Select(kv => kv.Key + "=" + Uri.EscapeDataString(kv.Value)));
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            string code;
            try { code = await WaitForCodeAsync(listener, state, timeout.Token); }
            catch (OperationCanceledException) { throw new InvalidOperationException(L.T("Spotify login timed out (5 minutes).", "Не дождался входа в Spotify (5 минут).")); }

            var json = await PostTokenAsync(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = RedirectUri,
                ["client_id"] = clientId,
                ["code_verifier"] = verifier,
            });
            ApplyToken(json);
        }
        finally { listener.Stop(); }

        PremiumRequired = false;
        ResetAvailability();

        using var response = await SendAsync(HttpMethod.Get, "https://api.spotify.com/v1/me");
        try { await EnsureOkAsync(response); }
        catch (CountryBlockedException ex)
        {
            // Login worked (the token is saved) but the API refuses requests from this IP.
            // Keep the connection: it starts working once requests go through a VPN or proxy.
            Log.Write("Spotify connected, but API is blocked for this country: " + ex.Message);
            MarkUnavailable(ex);
            return ("", true, true);
        }
        using var me = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        string name = me.RootElement.TryGetProperty("display_name", out var dn) && dn.GetString() is { Length: > 0 } n
            ? n : me.RootElement.GetProperty("id").GetString() ?? "?";
        // Apps in Spotify's development mode may not receive the "product" field at all,
        // so only a definite non-premium value counts. The API itself reports
        // PREMIUM_REQUIRED if volume control is not allowed.
        string? product = me.RootElement.TryGetProperty("product", out var p) ? p.GetString() : null;
        bool premium = product is null || product == "premium";
        PremiumRequired = !premium;
        Log.Write($"Spotify connected: {name}, product={product ?? "(not provided)"}");
        return (name, premium, false);
    }

    private static async Task<string> WaitForCodeAsync(TcpListener listener, string state, CancellationToken ct)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
            string? requestLine = await reader.ReadLineAsync(ct);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(ct))) { } // skip headers

            string[] parts = requestLine?.Split(' ') ?? Array.Empty<string>();
            if (parts.Length < 2 || !parts[1].StartsWith("/callback", StringComparison.Ordinal))
            {
                await RespondAsync(stream, 404, "Not found");
                continue;
            }

            var q = HttpUtility.ParseQueryString(new Uri("http://127.0.0.1" + parts[1]).Query);
            if (q["error"] is string error)
            {
                await RespondAsync(stream, 200, Page(L.T("Spotify did not grant access: ", "Spotify не выдал доступ: ") + WebUtility.HtmlEncode(error)));
                throw new InvalidOperationException("Spotify: " + error);
            }
            if (q["state"] != state || q["code"] is not string code)
            {
                await RespondAsync(stream, 400, Page(L.T("Invalid response. Please try connecting again.", "Неверный ответ. Попробуйте подключиться ещё раз.")));
                continue;
            }

            await RespondAsync(stream, 200, Page(L.T("Done! VolKnob is connected to Spotify. You can close this tab.",
                "Готово! VolKnob подключён к Spotify. Эту вкладку можно закрыть.")));
            return code;
        }
    }

    private static string Page(string text) =>
        "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>VolKnob</title></head>" +
        "<body style=\"font-family:system-ui;background:#121212;color:#eee;display:grid;place-items:center;height:90vh\">" +
        $"<p style=\"font-size:20px\">{text}</p></body></html>";

    private static async Task RespondAsync(Stream stream, int status, string html)
    {
        byte[] body = Encoding.UTF8.GetBytes(html);
        byte[] head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head);
        await stream.WriteAsync(body);
    }

    private static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Spotify refuses Web API requests from the caller's IP country.</summary>
internal sealed class CountryBlockedException(string message) : Exception(message);
