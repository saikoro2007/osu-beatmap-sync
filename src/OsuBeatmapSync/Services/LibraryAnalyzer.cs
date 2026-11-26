using OsuBeatmapSync.Models;

namespace OsuBeatmapSync.Services;

public static class LibraryAnalyzer
{
    public static LibraryAnalysisResult Analyze(IReadOnlyList<BeatmapSetEntry> sortedCatalog, string dbPath)
    {
        var (catalogSetIds, diffIdToSetId, md5ToSetId) = OsuDbService.BuildLookupMaps(sortedCatalog);
        var scan = OsuDbService.ScanOsuDb(dbPath, diffIdToSetId, md5ToSetId, catalogSetIds);

        var ownedSetIds = new HashSet<int>();
        var setMaxTicks = new Dictionary<int, long>();

        foreach (var r in scan.Records)
        {
            if (r.ResolvedSetId > 0)
            {
                ownedSetIds.Add(r.ResolvedSetId);
                if (!setMaxTicks.TryGetValue(r.ResolvedSetId, out var cur) || r.LastModTicks > cur)
                {
                    setMaxTicks[r.ResolvedSetId] = r.LastModTicks;
                }
            }
        }

        var missing = new List<BeatmapSetEntry>();
        foreach (var e in sortedCatalog)
        {
            if (!ownedSetIds.Contains(e.Id))
            {
                missing.Add(e);
            }
        }

        int outOfOrder = 0;
        long prevTicks = long.MinValue;
        foreach (var e in sortedCatalog)
        {
            if (ownedSetIds.Contains(e.Id))
            {
                long t = setMaxTicks[e.Id];
                if (t < prevTicks)
                {
                    outOfOrder++;
                }
                else
                {
                    prevTicks = t;
                }
            }
        }

        return new LibraryAnalysisResult
        {
            TotalCatalogSets = sortedCatalog.Count,
            TotalDbRecords = scan.Records.Count,
            OwnedSetsCount = ownedSetIds.Count,
            OutOfOrderCount = outOfOrder,
            MissingSets = missing
        };
    }
}
