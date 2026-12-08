using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using OsuBeatmapSync.Models;
using OsuBeatmapSync.Utils;

namespace OsuBeatmapSync.Services;

public sealed class OsuApiClient : IDisposable
{
    private readonly string _clientId;
    private readonly string _clientSecret;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public OsuApiClient(string clientId, string clientSecret)
    {
        _clientId = clientId;
        _clientSecret = clientSecret;
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("OsuBeatmapSync/1.0");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<string> EnsureAccessTokenAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh &&
            !string.IsNullOrEmpty(_accessToken) &&
            DateTimeOffset.UtcNow < _tokenExpiresAt)
        {
            return _accessToken;
        }

        await _tokenLock.WaitAsync(ct);
        try
        {
            if (!forceRefresh &&
                !string.IsNullOrEmpty(_accessToken) &&
                DateTimeOffset.UtcNow < _tokenExpiresAt)
            {
                return _accessToken;
            }

            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = _clientId,
                ["client_secret"] = _clientSecret,
                ["grant_type"] = "client_credentials",
                ["scope"] = "public"
            });

            using var resp = await _http.PostAsync("https://osu.ppy.sh/oauth/token", content, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(Loc.T(
                    $"Failed to obtain osu! API v2 OAuth2 token (HTTP {(int)resp.StatusCode}). Please verify your Client ID and Client Secret in config.json.",
                    $"osu! API v2 の OAuth2 トークン取得に失敗しました (HTTP {(int)resp.StatusCode})。config.json の Client ID / Client Secret を確認してください。"));
            }

            using var doc = JsonDocument.Parse(body);
            _accessToken = doc.RootElement.GetProperty("access_token").GetString()
                ?? throw new InvalidOperationException("OAuth2 response did not contain access_token.");

            var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var expEl)
                ? expEl.GetInt32()
                : 3600;

            _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn - 60));
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public static string BuildSearchLeaderboardUrl(string sort, string? cursorString)
    {
        var url = $"https://osu.ppy.sh/api/v2/beatmapsets/search?s=leaderboard&sort={Uri.EscapeDataString(sort)}&nsfw=true";
        if (!string.IsNullOrEmpty(cursorString))
        {
            url += "&cursor_string=" + Uri.EscapeDataString(cursorString);
        }

        return url;
    }

    public async Task<JsonDocument> SearchLeaderboardPageAsync(string? cursorString, CancellationToken ct = default)
    {
        return await GetJsonWithRetryAsync(BuildSearchLeaderboardUrl("ranked_desc", cursorString), ct);
    }

    public async Task<JsonDocument> SearchLeaderboardUpdatedPageAsync(string? cursorString, CancellationToken ct = default)
    {
        return await GetJsonWithRetryAsync(BuildSearchLeaderboardUrl("updated_desc", cursorString), ct);
    }

    public async Task<BeatmapSetEntry?> GetBeatmapSetAsync(int setId, CancellationToken ct = default)
    {
        var (entry, _) = await TryGetBeatmapSetAsync(setId, ct);
        return entry;
    }

    public async Task<(BeatmapSetEntry? Entry, string UnresolvedReason)> TryGetBeatmapSetAsync(int setId, CancellationToken ct = default)
    {
        var url = $"https://osu.ppy.sh/api/v2/beatmapsets/{setId}";
        using var doc = await GetJsonOrNullOnNotFoundAsync(url, ct);
        if (doc is null)
        {
            return (null, "not_found");
        }

        var entry = ParseBeatmapSet(doc.RootElement);
        if (entry is null)
        {
            var status = GetString(doc.RootElement, "status");
            return (null, string.IsNullOrEmpty(status) ? "unparseable" : $"status:{status}");
        }

        return (entry, "");
    }

    public async Task<int?> TryResolveSetIdByBeatmapIdAsync(int beatmapId, CancellationToken ct = default)
    {
        var url = $"https://osu.ppy.sh/api/v2/beatmaps/{beatmapId}";
        using var doc = await GetJsonOrNullOnNotFoundAsync(url, ct);
        if (doc is null)
        {
            return null;
        }

        if (doc.RootElement.TryGetProperty("beatmapset_id", out var sidEl) && sidEl.ValueKind == JsonValueKind.Number)
        {
            var sid = sidEl.GetInt32();
            if (sid > 0)
            {
                return sid;
            }
        }

        return null;
    }

    public async Task<byte[]?> DownloadOfficialOsuFileAsync(int beatmapId, CancellationToken ct = default)
    {
        var url = $"https://osu.ppy.sh/osu/{beatmapId}";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            return await resp.Content.ReadAsByteArrayAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<JsonDocument> GetJsonWithRetryAsync(string url, CancellationToken ct)
    {
        return await GetJsonInternalAsync(url, allowNotFound: false, ct)
            ?? throw new HttpRequestException($"Unexpected null response from {url}");
    }

    private async Task<JsonDocument?> GetJsonOrNullOnNotFoundAsync(string url, CancellationToken ct)
    {
        return await GetJsonInternalAsync(url, allowNotFound: true, ct);
    }

    private async Task<JsonDocument?> GetJsonInternalAsync(string url, bool allowNotFound, CancellationToken ct)
    {
        const int maxRetries = 8;
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var token = await EnsureAccessTokenAsync(forceRefresh: false, ct);

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

                using var resp = await _http.SendAsync(req, ct);
                if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt <= 3)
                {
                    await EnsureAccessTokenAsync(forceRefresh: true, ct);
                    continue;
                }

                if (allowNotFound && (resp.StatusCode == HttpStatusCode.NotFound || resp.StatusCode == HttpStatusCode.Gone))
                {
                    return null;
                }

                if (resp.StatusCode == HttpStatusCode.TooManyRequests || (int)resp.StatusCode >= 500)
                {
                    if (attempt >= maxRetries)
                    {
                        resp.EnsureSuccessStatusCode();
                    }

                    var waitSeconds = Math.Min(30, attempt * 3);
                    if (resp.Headers.RetryAfter?.Delta is { } delta)
                    {
                        waitSeconds = Math.Clamp((int)Math.Ceiling(delta.TotalSeconds), 2, 60);
                    }

                    Console.WriteLine($"      [Warn] HTTP {(int)resp.StatusCode} from osu! API (retry {attempt}/{maxRetries} in {waitSeconds}s)...");
                    await Task.Delay(TimeSpan.FromSeconds(waitSeconds), ct);
                    continue;
                }

                resp.EnsureSuccessStatusCode();
                var json = await resp.Content.ReadAsStringAsync(ct);
                return JsonDocument.Parse(json);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < maxRetries && ex is HttpRequestException or TaskCanceledException)
            {
                var waitSeconds = Math.Min(20, attempt * 3);
                Console.WriteLine($"      [Warn] Network error calling osu! API (retry {attempt}/{maxRetries} in {waitSeconds}s): {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(waitSeconds), ct);
            }
        }
    }

    public static BeatmapSetEntry? ParseBeatmapSet(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var idEl))
        {
            return null;
        }

        var status = GetString(item, "status");
        if (status is not ("ranked" or "approved" or "loved"))
        {
            return null;
        }

        var modes = new List<int>();
        var beatmapIds = new List<int>();
        var beatmaps = new List<BeatmapDiffEntry>();

        if (item.TryGetProperty("beatmaps", out var bmapsEl) && bmapsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in bmapsEl.EnumerateArray())
            {
                if (b.ValueKind != JsonValueKind.Object || !b.TryGetProperty("id", out var bidEl))
                {
                    continue;
                }

                var bid = bidEl.GetInt32();
                var modeInt = b.TryGetProperty("mode_int", out var mEl) ? mEl.GetInt32() : 0;
                beatmapIds.Add(bid);
                if (!modes.Contains(modeInt))
                {
                    modes.Add(modeInt);
                }

                beatmaps.Add(new BeatmapDiffEntry
                {
                    Id = bid,
                    ModeInt = modeInt,
                    Status = GetString(b, "status"),
                    Checksum = GetString(b, "checksum"),
                    Version = GetString(b, "version")
                });
            }
        }

        bool nsfw = item.TryGetProperty("nsfw", out var nsfwEl) && nsfwEl.ValueKind == JsonValueKind.True;
        bool availabilityRestricted = false;
        if (item.TryGetProperty("availability", out var availEl) && availEl.ValueKind == JsonValueKind.Object)
        {
            bool dlDisabled = availEl.TryGetProperty("download_disabled", out var dlEl) && dlEl.ValueKind == JsonValueKind.True;
            string moreInfo = GetString(availEl, "more_information");
            availabilityRestricted = dlDisabled || !string.IsNullOrWhiteSpace(moreInfo);
        }

        return new BeatmapSetEntry
        {
            Id = idEl.GetInt32(),
            Artist = GetString(item, "artist"),
            Title = GetString(item, "title"),
            Creator = GetString(item, "creator"),
            Status = status,
            RankedDate = GetString(item, "ranked_date"),
            LastUpdated = GetString(item, "last_updated"),
            Video = item.TryGetProperty("video", out var vidEl) && vidEl.ValueKind == JsonValueKind.True,
            Nsfw = nsfw,
            AvailabilityRestricted = availabilityRestricted,
            Modes = modes,
            BeatmapIds = beatmapIds,
            Beatmaps = beatmaps
        };
    }

    private static string GetString(JsonElement el, string prop)
    {
        return el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString() ?? ""
            : "";
    }

    public void Dispose()
    {
        _http.Dispose();
        _tokenLock.Dispose();
    }
}
