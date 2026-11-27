using System.Text;
using System.Text.Json;
using OsuBeatmapSync.Models;
using OsuBeatmapSync.Utils;

namespace OsuBeatmapSync.Services;

public static class CatalogService
{
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string GetCatalogPath(string dataDir) => Path.Combine(dataDir, "catalog.jsonl");
    public static string GetStatePath(string dataDir) => Path.Combine(dataDir, "fetch_state.json");

    public static async Task<int> UpdateCatalogAsync(
        OsuApiClient api,
        string dataDir,
        bool forceFullRebuild = false,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(dataDir);
        var catalogPath = GetCatalogPath(dataDir);
        var statePath = GetStatePath(dataDir);

        FetchState? state = null;
        if (!forceFullRebuild && File.Exists(statePath))
        {
            try
            {
                state = JsonSerializer.Deserialize<FetchState>(File.ReadAllText(statePath, Encoding.UTF8), PrettyJson);
            }
            catch
            {
                state = null;
            }
        }

        var needsFullFetch = forceFullRebuild || !File.Exists(catalogPath) || state is not { FullFetchCompleted: true };
        if (needsFullFetch)
        {
            return await FetchFullCatalogAsync(api, dataDir, forceFullRebuild, ct);
        }

        return await FetchIncrementalAsync(api, dataDir, ct);
    }

    private static async Task<int> FetchFullCatalogAsync(
        OsuApiClient api,
        string dataDir,
        bool forceFullRebuild,
        CancellationToken ct)
    {
        var catalogPath = GetCatalogPath(dataDir);
        var statePath = GetStatePath(dataDir);
        var rebuildPath = Path.Combine(dataDir, "catalog.rebuild.jsonl");
        var targetWritePath = forceFullRebuild && File.Exists(catalogPath) ? rebuildPath : catalogPath;

        if (forceFullRebuild)
        {
            if (File.Exists(rebuildPath)) File.Delete(rebuildPath);
            if (File.Exists(statePath)) File.Delete(statePath);
        }

        Console.WriteLine(Loc.T(
            "[1/2] Requesting OAuth2 token from osu! API v2...",
            "[1/2] osu! API v2 の認証トークンを取得しています..."));
        await api.EnsureAccessTokenAsync(false, ct);
        Console.WriteLine(Loc.T("      Authenticated successfully.", "      認証に成功しました。"));

        var seenIds = new HashSet<int>();
        if (File.Exists(targetWritePath))
        {
            foreach (var line in File.ReadLines(targetWritePath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var entry = JsonSerializer.Deserialize<BeatmapSetEntry>(line, CompactJson);
                if (entry is not null && entry.Id > 0) seenIds.Add(entry.Id);
            }

            Console.WriteLine(Loc.T(
                $"      Loaded {seenIds.Count:N0} existing sets from catalog.",
                $"      既存のカタログから {seenIds.Count:N0} セットを読み込みました。"));
        }

        string? cursorString = null;
        int pageCount = 0;

        if (File.Exists(statePath))
        {
            try
            {
                var st = JsonSerializer.Deserialize<FetchState>(File.ReadAllText(statePath, Encoding.UTF8), PrettyJson);
                if (st is not null && !st.FullFetchCompleted && !string.IsNullOrEmpty(st.CursorString))
                {
                    cursorString = st.CursorString;
                    pageCount = st.PageCount;
                    Console.WriteLine(Loc.T(
                        $"      Resuming full catalog fetch from page {pageCount} (date: {st.LastRankedDate})...",
                        $"      全カタログ取得をページ {pageCount} から再開します (日時: {st.LastRankedDate})..."));
                }
            }
            catch
            {
                // Start cleanly if state file is corrupted.
            }
        }

        Console.WriteLine(Loc.T(
            "[2/2] Fetching full Ranked/Approved/Loved catalog (all modes, resumable on Ctrl+C)...",
            "[2/2] 全 Ranked/Approved/Loved カタログを取得中（全モード対象・Ctrl+C で中断再開可能）..."));
        int newlySaved = 0;
        int rawScanned = 0;

        using (var sw = new StreamWriter(targetWritePath, append: true, new UTF8Encoding(false)))
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                using var doc = await api.SearchLeaderboardPageAsync(cursorString, ct);
                var root = doc.RootElement;
                pageCount++;

                if (!root.TryGetProperty("beatmapsets", out var setsEl) ||
                    setsEl.ValueKind != JsonValueKind.Array ||
                    setsEl.GetArrayLength() == 0)
                {
                    Console.WriteLine($"      Reached end of search results at page {pageCount}.");
                    break;
                }

                string lastRankedDate = "";
                foreach (var item in setsEl.EnumerateArray())
                {
                    rawScanned++;
                    var entry = OsuApiClient.ParseBeatmapSet(item);
                    if (entry is null) continue;
                    lastRankedDate = entry.RankedDate;

                    if (seenIds.Add(entry.Id))
                    {
                        await sw.WriteLineAsync(JsonSerializer.Serialize(entry, CompactJson));
                        newlySaved++;
                    }
                }

                await sw.FlushAsync(ct);

                cursorString = root.TryGetProperty("cursor_string", out var curEl) && curEl.ValueKind == JsonValueKind.String
                    ? curEl.GetString()
                    : null;

                var completed = string.IsNullOrEmpty(cursorString);
                SaveState(statePath, new FetchState
                {
                    FullFetchCompleted = completed,
                    CursorString = cursorString ?? "",
                    PageCount = pageCount,
                    LastRankedDate = lastRankedDate,
                    UpdatedAtUtc = DateTime.UtcNow.ToString("O")
                });

                if (pageCount == 1 || pageCount % 25 == 0 || completed)
                {
                    var totalApi = root.TryGetProperty("total", out var totEl) && totEl.ValueKind == JsonValueKind.Number
                        ? totEl.GetInt32()
                        : -1;
                    // osu! API v2 caps search `total` at 10,000 (Elasticsearch limit), so omit the denominator when capped
                    var scannedInfo = (totalApi > 0 && totalApi < 10000)
                        ? $"scanned={rawScanned:N0}/{totalApi:N0}"
                        : $"scanned={rawScanned:N0}";
                    var dateShort = lastRankedDate.Length >= 10 ? lastRankedDate[..10] : lastRankedDate;
                    Console.WriteLine(
                        $"      Page {pageCount}: Saved {seenIds.Count:N0} sets ({scannedInfo}, date={dateShort})");
                }

                if (completed)
                {
                    break;
                }

                // Gentle rate limit (~200ms between search pages)
                await Task.Delay(200, ct);
            }
        }

        if (targetWritePath == rebuildPath && File.Exists(rebuildPath))
        {
            File.Move(rebuildPath, catalogPath, overwrite: true);
        }

        Console.WriteLine(Loc.T(
            $"      Full catalog fetch completed! Total sets in catalog: {seenIds.Count:N0} (newly saved: {newlySaved:N0})",
            $"      全カタログ取得が完了しました！ 合計: {seenIds.Count:N0} セット (新規追加: {newlySaved:N0})"));
        return newlySaved;
    }

    private static async Task<int> FetchIncrementalAsync(
        OsuApiClient api,
        string dataDir,
        CancellationToken ct)
    {
        var catalogPath = GetCatalogPath(dataDir);
        var statePath = GetStatePath(dataDir);

        Console.WriteLine(Loc.T(
            "[1/2] Requesting OAuth2 token from osu! API v2...",
            "[1/2] osu! API v2 の認証トークンを取得しています..."));
        await api.EnsureAccessTokenAsync(false, ct);

        var existingById = new Dictionary<int, BeatmapSetEntry>();
        DateTime maxExistingDate = DateTime.MinValue;

        foreach (var line in File.ReadLines(catalogPath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var entry = JsonSerializer.Deserialize<BeatmapSetEntry>(line, CompactJson);
            if (entry is null || entry.Id <= 0) continue;

            existingById[entry.Id] = entry;
            var dt = entry.GetRankedUtc();
            if (dt > maxExistingDate) maxExistingDate = dt;
        }

        Console.WriteLine(Loc.T(
            $"      Loaded {existingById.Count:N0} catalog sets (latest ranked_date: {maxExistingDate:yyyy-MM-ddTHH:mm:ssZ})",
            $"      既存カタログ {existingById.Count:N0} セットを読み込みました (最新 Ranked 日時: {maxExistingDate:yyyy-MM-ddTHH:mm:ssZ})"));
        Console.WriteLine(Loc.T(
            "[2/2] Checking osu! API v2 for newly Ranked/Approved/Loved beatmapsets...",
            "[2/2] 新着の Ranked/Approved/Loved 譜面を osu! API v2 から確認中..."));

        string? cursorString = null;
        int newlyAdded = 0;
        DateTime cutoffDate = maxExistingDate == DateTime.MinValue ? DateTime.MinValue : maxExistingDate.AddDays(-3);

        using (var sw = new StreamWriter(catalogPath, append: true, new UTF8Encoding(false)))
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                using var doc = await api.SearchLeaderboardPageAsync(cursorString, ct);
                var root = doc.RootElement;

                if (!root.TryGetProperty("beatmapsets", out var setsEl) ||
                    setsEl.ValueKind != JsonValueKind.Array ||
                    setsEl.GetArrayLength() == 0)
                {
                    break;
                }

                bool reachedCutoff = false;
                int newOnThisPage = 0;

                foreach (var item in setsEl.EnumerateArray())
                {
                    var entry = OsuApiClient.ParseBeatmapSet(item);
                    if (entry is null) continue;

                    var itemDt = entry.GetRankedUtc();
                    if (cutoffDate > DateTime.MinValue && itemDt < cutoffDate)
                    {
                        reachedCutoff = true;
                    }

                    if (!existingById.TryGetValue(entry.Id, out var prev) ||
                        prev.Beatmaps.Count == 0 ||
                        !string.Equals(prev.Status, entry.Status, StringComparison.OrdinalIgnoreCase))
                    {
                        bool isBrandNew = prev is null;
                        existingById[entry.Id] = entry;
                        await sw.WriteLineAsync(JsonSerializer.Serialize(entry, CompactJson));
                        if (isBrandNew)
                        {
                            newlyAdded++;
                            newOnThisPage++;
                        }
                    }
                }

                await sw.FlushAsync(ct);

                cursorString = root.TryGetProperty("cursor_string", out var curEl) && curEl.ValueKind == JsonValueKind.String
                    ? curEl.GetString()
                    : null;

                if ((reachedCutoff && newOnThisPage == 0) || string.IsNullOrEmpty(cursorString))
                {
                    break;
                }

                await Task.Delay(200, ct);
            }
        }

        SaveState(statePath, new FetchState
        {
            FullFetchCompleted = true,
            CursorString = "",
            PageCount = 0,
            LastRankedDate = maxExistingDate.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            UpdatedAtUtc = DateTime.UtcNow.ToString("O")
        });

        Console.WriteLine(Loc.T(
            $"      Incremental update complete. Newly added sets: {newlyAdded:N0} (total catalog: {existingById.Count:N0})",
            $"      差分更新が完了しました。新規追加: {newlyAdded:N0} セット (カタログ合計: {existingById.Count:N0})"));
        return newlyAdded;
    }

    public static List<BeatmapSetEntry> LoadSortedCatalog(
        string catalogPath,
        HashSet<int>? targetModes = null,
        HashSet<string>? targetStatuses = null)
    {
        if (!File.Exists(catalogPath))
        {
            throw new FileNotFoundException($"Beatmap catalog not found at: {catalogPath}");
        }

        var byId = new Dictionary<int, BeatmapSetEntry>();
        foreach (var line in File.ReadLines(catalogPath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var entry = JsonSerializer.Deserialize<BeatmapSetEntry>(line, CompactJson);
            if (entry is not null && entry.Id > 0)
            {
                byId[entry.Id] = entry;
            }
        }

        IEnumerable<BeatmapSetEntry> query = byId.Values;
        if (targetModes is not null && targetStatuses is not null)
        {
            query = query.Where(e => e.MatchesFilter(targetModes, targetStatuses));
        }

        return query
            .OrderBy(e => e.GetRankedUtc())
            .ThenBy(e => e.Id)
            .ToList();
    }

    public static Dictionary<int, long> ComputeTargetTimestampsTicks(IReadOnlyList<BeatmapSetEntry> sortedCatalog)
    {
        // Assign strictly increasing whole-second UTC timestamps matching official Ranked order.
        // If two sets share the exact same second, advance by +1 second to guarantee deterministic ordering.
        var result = new Dictionary<int, long>(sortedCatalog.Count);
        long prevTicks = 0;
        const long oneSecondTicks = TimeSpan.TicksPerSecond;

        foreach (var entry in sortedCatalog)
        {
            long ticks = entry.GetRankedUtc().Ticks;
            ticks = (ticks / oneSecondTicks) * oneSecondTicks;
            if (ticks <= prevTicks)
            {
                ticks = prevTicks + oneSecondTicks;
            }

            result[entry.Id] = ticks;
            prevTicks = ticks;
        }

        return result;
    }

    private static void SaveState(string statePath, FetchState state)
    {
        File.WriteAllText(statePath, JsonSerializer.Serialize(state, PrettyJson), new UTF8Encoding(false));
    }
}
