using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OsuBeatmapSync.Models;
using OsuBeatmapSync.Utils;

namespace OsuBeatmapSync.Services;

public static partial class CatalogService
{
    private const int UnresolvableCacheDays = 30;

    [GeneratedRegex(@"^(\d+)\s+")]
    private static partial Regex StrictFolderPrefixRegex();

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
    public static string GetUnresolvablePath(string dataDir) => Path.Combine(dataDir, "unresolvable_sets.json");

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

        var needsNsfwMigration = !forceFullRebuild && File.Exists(catalogPath) && state is { FullFetchCompleted: true, IncludesNsfw: false };
        var needsFullFetch = forceFullRebuild || !File.Exists(catalogPath) || state is not { FullFetchCompleted: true } || needsNsfwMigration;
        if (needsFullFetch)
        {
            return await FetchFullCatalogAsync(api, dataDir, forceFullRebuild, needsNsfwMigration, ct);
        }

        return await FetchIncrementalAsync(api, dataDir, state, ct);
    }

    private static async Task<int> FetchFullCatalogAsync(
        OsuApiClient api,
        string dataDir,
        bool forceFullRebuild,
        bool isNsfwMigration,
        CancellationToken ct)
    {
        var catalogPath = GetCatalogPath(dataDir);
        var statePath = GetStatePath(dataDir);
        var unresolvablePath = GetUnresolvablePath(dataDir);
        var rebuildPath = Path.Combine(dataDir, "catalog.rebuild.jsonl");
        var targetWritePath = forceFullRebuild && File.Exists(catalogPath) ? rebuildPath : catalogPath;

        var preservedRestrictedSets = new Dictionary<int, BeatmapSetEntry>();
        if (forceFullRebuild)
        {
            if (File.Exists(catalogPath))
            {
                foreach (var line in File.ReadLines(catalogPath, Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var existing = JsonSerializer.Deserialize<BeatmapSetEntry>(line, CompactJson);
                    if (existing is { Id: > 0, AvailabilityRestricted: true })
                    {
                        preservedRestrictedSets[existing.Id] = existing;
                    }
                }
            }

            if (File.Exists(rebuildPath)) File.Delete(rebuildPath);
            if (File.Exists(statePath)) File.Delete(statePath);
            if (File.Exists(unresolvablePath)) File.Delete(unresolvablePath);
        }

        if (isNsfwMigration)
        {
            ConsoleUi.Info(Loc.T(
                "Existing catalog was created without Explicit (NSFW) beatmaps. Running a one-time refresh to add them (resumable on Ctrl+C)...",
                "既存のカタログには Explicit（NSFW）譜面が含まれていないため、1回限りの補完スキャンを実行します（Ctrl+C で中断再開可能）..."));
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
                var nowIso = DateTime.UtcNow.ToString("O");
                SaveState(statePath, new FetchState
                {
                    FullFetchCompleted = completed,
                    CursorString = cursorString ?? "",
                    PageCount = pageCount,
                    LastRankedDate = lastRankedDate,
                    UpdatedAtUtc = nowIso,
                    LastUpdatedCheckUtc = completed ? nowIso : "",
                    IncludesNsfw = completed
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

            if (preservedRestrictedSets.Count > 0)
            {
                int restoredRestricted = 0;
                foreach (var kv in preservedRestrictedSets)
                {
                    if (seenIds.Add(kv.Key))
                    {
                        await sw.WriteLineAsync(JsonSerializer.Serialize(kv.Value, CompactJson));
                        restoredRestricted++;
                    }
                }

                if (restoredRestricted > 0)
                {
                    await sw.FlushAsync(ct);
                    Console.WriteLine(Loc.T(
                        $"      Preserved {restoredRestricted:N0} cached copyright/DMCA-restricted set(s) across full rebuild.",
                        $"      フル再構築に伴いキャッシュ済みの権利者制限（DMCA）譜面 {restoredRestricted:N0} セットを引き継ぎました。"));
                }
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
        FetchState? previousState,
        CancellationToken ct)
    {
        var catalogPath = GetCatalogPath(dataDir);
        var statePath = GetStatePath(dataDir);

        Console.WriteLine(Loc.T(
            "[1/3] Requesting OAuth2 token from osu! API v2...",
            "[1/3] osu! API v2 の認証トークンを取得しています..."));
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
            "[2/3] Checking osu! API v2 for newly Ranked/Approved/Loved beatmapsets...",
            "[2/3] 新着の Ranked/Approved/Loved 譜面を osu! API v2 から確認中..."));

        string? cursorString = null;
        int newlyAdded = 0;
        int updatedExisting = 0;
        DateTime cutoffDate = maxExistingDate == DateTime.MinValue ? DateTime.MinValue : maxExistingDate.AddDays(-3);

        using (var sw = new StreamWriter(catalogPath, append: true, new UTF8Encoding(false)))
        {
            // Pass 1: Newly Ranked / Approved / Loved sets (sorted by ranked_desc)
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
                int changedOnThisPage = 0;

                foreach (var item in setsEl.EnumerateArray())
                {
                    var entry = OsuApiClient.ParseBeatmapSet(item);
                    if (entry is null) continue;

                    var itemDt = entry.GetRankedUtc();
                    if (itemDt > maxExistingDate) maxExistingDate = itemDt;
                    if (cutoffDate > DateTime.MinValue && itemDt < cutoffDate)
                    {
                        reachedCutoff = true;
                    }

                    if (!existingById.TryGetValue(entry.Id, out var prev) ||
                        prev.Beatmaps.Count == 0 ||
                        entry.HasMetadataOrChecksumChanges(prev))
                    {
                        bool isBrandNew = prev is null;
                        existingById[entry.Id] = entry;
                        await sw.WriteLineAsync(JsonSerializer.Serialize(entry, CompactJson));
                        if (isBrandNew)
                        {
                            newlyAdded++;
                            changedOnThisPage++;
                        }
                        else
                        {
                            updatedExisting++;
                            changedOnThisPage++;
                        }
                    }
                }

                await sw.FlushAsync(ct);

                cursorString = root.TryGetProperty("cursor_string", out var curEl) && curEl.ValueKind == JsonValueKind.String
                    ? curEl.GetString()
                    : null;

                if ((reachedCutoff && changedOnThisPage == 0) || string.IsNullOrEmpty(cursorString))
                {
                    break;
                }

                await Task.Delay(200, ct);
            }

            // Pass 2: Recently updated Ranked / Approved / Loved sets (sorted by updated_desc)
            // Captures post-rank checksum/metadata/difficulty updates on older beatmapsets.
            Console.WriteLine(Loc.T(
                "[3/3] Checking osu! API v2 for recently updated beatmapsets...",
                "[3/3] 既存 Ranked/Approved/Loved 譜面の事後更新を osu! API v2 から確認中..."));

            var updatedCutoff = ResolveUpdatedCutoffUtc(previousState, maxExistingDate);
            string? updatedCursor = null;
            int updatedPages = 0;
            const int maxUpdatedPages = 200;

            while (updatedPages < maxUpdatedPages)
            {
                ct.ThrowIfCancellationRequested();

                using var doc = await api.SearchLeaderboardUpdatedPageAsync(updatedCursor, ct);
                var root = doc.RootElement;
                updatedPages++;

                if (!root.TryGetProperty("beatmapsets", out var setsEl) ||
                    setsEl.ValueKind != JsonValueKind.Array ||
                    setsEl.GetArrayLength() == 0)
                {
                    break;
                }

                bool reachedUpdatedCutoff = false;
                int changedOnThisPage = 0;

                foreach (var item in setsEl.EnumerateArray())
                {
                    var entry = OsuApiClient.ParseBeatmapSet(item);
                    if (entry is null) continue;

                    var itemUpdatedDt = entry.GetLastUpdatedUtc();
                    if (updatedCutoff > DateTime.MinValue && itemUpdatedDt > DateTime.MinValue && itemUpdatedDt < updatedCutoff)
                    {
                        reachedUpdatedCutoff = true;
                    }

                    if (!existingById.TryGetValue(entry.Id, out var prev) ||
                        prev.Beatmaps.Count == 0 ||
                        entry.HasMetadataOrChecksumChanges(prev))
                    {
                        bool isBrandNew = prev is null;
                        existingById[entry.Id] = entry;
                        await sw.WriteLineAsync(JsonSerializer.Serialize(entry, CompactJson));
                        if (isBrandNew)
                        {
                            newlyAdded++;
                            changedOnThisPage++;
                        }
                        else
                        {
                            updatedExisting++;
                            changedOnThisPage++;
                        }
                    }
                }

                await sw.FlushAsync(ct);

                updatedCursor = root.TryGetProperty("cursor_string", out var curEl) && curEl.ValueKind == JsonValueKind.String
                    ? curEl.GetString()
                    : null;

                if ((reachedUpdatedCutoff && changedOnThisPage == 0) || string.IsNullOrEmpty(updatedCursor))
                {
                    break;
                }

                await Task.Delay(200, ct);
            }
        }

        var nowIso = DateTime.UtcNow.ToString("O");
        SaveState(statePath, new FetchState
        {
            FullFetchCompleted = true,
            CursorString = "",
            PageCount = 0,
            LastRankedDate = maxExistingDate.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            UpdatedAtUtc = nowIso,
            LastUpdatedCheckUtc = nowIso,
            IncludesNsfw = true
        });

        Console.WriteLine(Loc.T(
            $"      Incremental update complete. Newly added: {newlyAdded:N0}, Updated existing: {updatedExisting:N0} (total catalog: {existingById.Count:N0})",
            $"      差分更新が完了しました。新規追加: {newlyAdded:N0} セット, 既存更新: {updatedExisting:N0} セット (カタログ合計: {existingById.Count:N0})"));
        return newlyAdded + updatedExisting;
    }

    private static DateTime ResolveUpdatedCutoffUtc(FetchState? state, DateTime maxExistingRankedDate)
    {
        if (state is not null)
        {
            if (DateTimeOffset.TryParse(
                    state.LastUpdatedCheckUtc,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                    out var lastCheck))
            {
                return lastCheck.UtcDateTime.AddDays(-3);
            }

            if (DateTimeOffset.TryParse(
                    state.UpdatedAtUtc,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                    out var lastUpdate))
            {
                return lastUpdate.UtcDateTime.AddDays(-7);
            }
        }

        return maxExistingRankedDate == DateTime.MinValue
            ? DateTime.UtcNow.AddDays(-14)
            : maxExistingRankedDate.AddDays(-7);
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

    public static (List<int> CandidateSetIds, List<int> CandidateDiffIds) FindUnresolvedLeaderboardCandidates(
        string dbPath,
        string catalogPath,
        HashSet<int>? targetModes = null,
        HashSet<string>? targetStatuses = null)
    {
        var fullCatalog = File.Exists(catalogPath)
            ? LoadSortedCatalog(catalogPath, targetModes: null, targetStatuses: null)
            : new List<BeatmapSetEntry>();

        var (catalogSetIds, diffIdToSetId, md5ToSetId) = OsuDbService.BuildLookupMaps(fullCatalog);
        var scan = OsuDbService.ScanOsuDb(dbPath, diffIdToSetId, md5ToSetId, catalogSetIds);

        var candidateSetIds = new HashSet<int>();
        var candidateDiffIds = new HashSet<int>();
        var folderRegex = StrictFolderPrefixRegex();

        foreach (var r in scan.Records)
        {
            if (r.ResolvedSetId > 0)
            {
                continue;
            }

            string? mappedStatus = r.RankedStatus switch
            {
                4 => "ranked",
                5 => "approved",
                7 => "loved",
                _ => null
            };
            if (mappedStatus is null)
            {
                continue;
            }

            if (targetStatuses is not null && !targetStatuses.Contains(mappedStatus))
            {
                continue;
            }

            if (targetModes is not null && !targetModes.Contains(r.Mode))
            {
                continue;
            }

            if (r.SetId > 0)
            {
                if (!catalogSetIds.Contains(r.SetId))
                {
                    candidateSetIds.Add(r.SetId);
                }
            }
            else if (r.DiffId > 0)
            {
                if (!diffIdToSetId.ContainsKey(r.DiffId))
                {
                    candidateDiffIds.Add(r.DiffId);
                }
            }
            else if (!string.IsNullOrWhiteSpace(r.FolderName))
            {
                var m = folderRegex.Match(r.FolderName);
                if (m.Success && int.TryParse(m.Groups[1].Value, out var folderSetId) && folderSetId > 0)
                {
                    if (!catalogSetIds.Contains(folderSetId))
                    {
                        candidateSetIds.Add(folderSetId);
                    }
                }
            }
        }

        var sortedSets = candidateSetIds.OrderBy(id => id).ToList();
        var sortedDiffs = candidateDiffIds.OrderBy(id => id).ToList();
        return (sortedSets, sortedDiffs);
    }

    public static async Task<int> BackfillMissingSetsFromDbAsync(
        OsuApiClient api,
        string dataDir,
        string dbPath,
        HashSet<int>? targetModes = null,
        HashSet<string>? targetStatuses = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
        {
            return 0;
        }

        Directory.CreateDirectory(dataDir);
        var catalogPath = GetCatalogPath(dataDir);
        var unresolvablePath = GetUnresolvablePath(dataDir);

        var (rawSetIds, rawDiffIds) = FindUnresolvedLeaderboardCandidates(dbPath, catalogPath, targetModes, targetStatuses);
        if (rawSetIds.Count == 0 && rawDiffIds.Count == 0)
        {
            return 0;
        }

        var unresolvable = LoadUnresolvableCache(unresolvablePath);
        var nowUtc = DateTime.UtcNow;

        bool IsFreshlyCachedUnresolvable(string key)
        {
            if (!unresolvable.TryGetValue(key, out var rec))
            {
                return false;
            }

            if (DateTimeOffset.TryParse(
                    rec.CheckedAtUtc,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out var checkedAt))
            {
                return (nowUtc - checkedAt.UtcDateTime).TotalDays < UnresolvableCacheDays;
            }

            return false;
        }

        var pendingSetIds = rawSetIds.Where(id => !IsFreshlyCachedUnresolvable($"set:{id}")).ToList();
        var pendingDiffIds = rawDiffIds.Where(id => !IsFreshlyCachedUnresolvable($"diff:{id}")).ToList();

        if (pendingSetIds.Count == 0 && pendingDiffIds.Count == 0)
        {
            return 0;
        }

        Console.WriteLine(Loc.T(
            $"      Found {pendingSetIds.Count + pendingDiffIds.Count:N0} owned Ranked/Approved/Loved beatmap(s) absent from search index (e.g. DMCA/copyright-restricted). Fetching official metadata...",
            $"      検索カタログに未収載の所持 Ranked/Approved/Loved 譜面（権利者削除・DMCA 等）を {pendingSetIds.Count + pendingDiffIds.Count:N0} 件検出しました。公式メタデータを個別取得しています..."));

        var existingCatalogIds = new HashSet<int>();
        if (File.Exists(catalogPath))
        {
            foreach (var line in File.ReadLines(catalogPath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var entry = JsonSerializer.Deserialize<BeatmapSetEntry>(line, CompactJson);
                if (entry is { Id: > 0 }) existingCatalogIds.Add(entry.Id);
            }
        }

        var resolvedSetQueue = new List<int>(pendingSetIds);
        var queuedSetIds = new HashSet<int>(pendingSetIds);
        bool unresolvableDirty = false;
        int added = 0;
        int skipped = 0;

        try
        {
            await api.EnsureAccessTokenAsync(false, ct);

            // Resolve legacy beatmaps with SetId <= 0 via /api/v2/beatmaps/{diffId}
            foreach (var diffId in pendingDiffIds)
            {
                ct.ThrowIfCancellationRequested();
                var resolvedSid = await api.TryResolveSetIdByBeatmapIdAsync(diffId, ct);
                if (resolvedSid is > 0)
                {
                    if (!existingCatalogIds.Contains(resolvedSid.Value) &&
                        !IsFreshlyCachedUnresolvable($"set:{resolvedSid.Value}") &&
                        queuedSetIds.Add(resolvedSid.Value))
                    {
                        resolvedSetQueue.Add(resolvedSid.Value);
                    }
                }
                else
                {
                    unresolvable[$"diff:{diffId}"] = new UnresolvableSetRecord
                    {
                        Reason = "not_found",
                        CheckedAtUtc = DateTime.UtcNow.ToString("O")
                    };
                    unresolvableDirty = true;
                    skipped++;
                }

                await Task.Delay(180, ct);
            }

            if (resolvedSetQueue.Count > 0)
            {
                using var sw = new StreamWriter(catalogPath, append: true, new UTF8Encoding(false));
                int processed = 0;
                int total = resolvedSetQueue.Count;

                foreach (var setId in resolvedSetQueue)
                {
                    ct.ThrowIfCancellationRequested();
                    processed++;

                    if (existingCatalogIds.Contains(setId))
                    {
                        continue;
                    }

                    var (entry, reason) = await api.TryGetBeatmapSetAsync(setId, ct);
                    if (entry is not null)
                    {
                        existingCatalogIds.Add(entry.Id);
                        await sw.WriteLineAsync(JsonSerializer.Serialize(entry, CompactJson));
                        await sw.FlushAsync(ct);
                        added++;
                    }
                    else
                    {
                        unresolvable[$"set:{setId}"] = new UnresolvableSetRecord
                        {
                            Reason = reason,
                            CheckedAtUtc = DateTime.UtcNow.ToString("O")
                        };
                        unresolvableDirty = true;
                        skipped++;
                        if (skipped % 25 == 0)
                        {
                            SaveUnresolvableCache(unresolvablePath, unresolvable);
                            unresolvableDirty = false;
                        }
                    }

                    if (processed % 25 == 0 || processed == total)
                    {
                        Console.WriteLine(Loc.T(
                            $"      Backfill progress: {processed:N0} / {total:N0} (added={added:N0}, unavailable/unranked={skipped:N0})",
                            $"      補完進捗: {processed:N0} / {total:N0} (追加={added:N0}, 取得不可/対象外={skipped:N0})"));
                    }

                    if (processed < total)
                    {
                        await Task.Delay(180, ct);
                    }
                }
            }
        }
        finally
        {
            if (unresolvableDirty)
            {
                SaveUnresolvableCache(unresolvablePath, unresolvable);
            }
        }

        Console.WriteLine(Loc.T(
            $"      Catalog backfill complete: added {added:N0} set(s), skipped {skipped:N0} unavailable/non-leaderboard item(s).",
            $"      カタログ補完完了: {added:N0} セットを追加しました（取得不可/対象外: {skipped:N0} 件）。"));
        return added;
    }

    private static Dictionary<string, UnresolvableSetRecord> LoadUnresolvableCache(string path)
    {
        if (!File.Exists(path))
        {
            return new Dictionary<string, UnresolvableSetRecord>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, UnresolvableSetRecord>>(
                File.ReadAllText(path, Encoding.UTF8),
                PrettyJson);
            return dict is not null
                ? new Dictionary<string, UnresolvableSetRecord>(dict, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, UnresolvableSetRecord>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, UnresolvableSetRecord>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void SaveUnresolvableCache(string path, Dictionary<string, UnresolvableSetRecord> cache)
    {
        File.WriteAllText(path, JsonSerializer.Serialize(cache, PrettyJson), new UTF8Encoding(false));
    }

    private static void SaveState(string statePath, FetchState state)
    {
        File.WriteAllText(statePath, JsonSerializer.Serialize(state, PrettyJson), new UTF8Encoding(false));
    }
}
