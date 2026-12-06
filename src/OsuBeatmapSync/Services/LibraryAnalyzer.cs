using OsuBeatmapSync.Models;

namespace OsuBeatmapSync.Services;

public static class LibraryAnalyzer
{
    public static LibraryAnalysisResult Analyze(
        IReadOnlyList<BeatmapSetEntry> sortedCatalog,
        string dbPath,
        HashSet<int>? targetModes = null,
        HashSet<string>? targetStatuses = null)
    {
        var (catalogSetIds, diffIdToSetId, md5ToSetId) = OsuDbService.BuildLookupMaps(sortedCatalog);
        var scan = OsuDbService.ScanOsuDb(dbPath, diffIdToSetId, md5ToSetId, catalogSetIds);

        var ownedSetIds = new HashSet<int>();
        var setMaxTicks = new Dictionary<int, long>();
        var allLocalMd5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var foldersBySetId = new Dictionary<int, HashSet<string>>();
        var recordsByFolder = new Dictionary<string, List<DbBeatmapRecord>>(StringComparer.OrdinalIgnoreCase);

        foreach (var r in scan.Records)
        {
            if (!string.IsNullOrEmpty(r.Md5Hash))
            {
                allLocalMd5s.Add(r.Md5Hash);
            }

            if (!string.IsNullOrWhiteSpace(r.FolderName))
            {
                if (!recordsByFolder.TryGetValue(r.FolderName, out var folderRecs))
                {
                    folderRecs = new List<DbBeatmapRecord>();
                    recordsByFolder[r.FolderName] = folderRecs;
                }
                folderRecs.Add(r);
            }

            if (r.ResolvedSetId > 0)
            {
                ownedSetIds.Add(r.ResolvedSetId);
                if (!setMaxTicks.TryGetValue(r.ResolvedSetId, out var cur) || r.LastModTicks > cur)
                {
                    setMaxTicks[r.ResolvedSetId] = r.LastModTicks;
                }

                if (!string.IsNullOrWhiteSpace(r.FolderName))
                {
                    if (!foldersBySetId.TryGetValue(r.ResolvedSetId, out var setFolders))
                    {
                        setFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foldersBySetId[r.ResolvedSetId] = setFolders;
                    }
                    setFolders.Add(r.FolderName);
                }
            }
        }

        var missing = new List<BeatmapSetEntry>();
        var outdated = new List<OutdatedBeatmapSet>();

        foreach (var e in sortedCatalog)
        {
            if (!ownedSetIds.Contains(e.Id))
            {
                missing.Add(e);
                continue;
            }

            var requiredDiffs = e.GetTargetDiffs(targetModes, targetStatuses)
                .Where(d => !string.IsNullOrEmpty(d.Checksum))
                .ToList();

            if (requiredDiffs.Count == 0)
            {
                continue;
            }

            int matched = 0;
            foreach (var diff in requiredDiffs)
            {
                if (allLocalMd5s.Contains(diff.Checksum))
                {
                    matched++;
                }
            }

            if (matched < requiredDiffs.Count)
            {
                var existingFolders = foldersBySetId.TryGetValue(e.Id, out var folderSet)
                    ? folderSet.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
                    : new List<string>();

                var folderDbRecords = new List<DbBeatmapRecord>();
                foreach (var folder in existingFolders)
                {
                    if (recordsByFolder.TryGetValue(folder, out var recs))
                    {
                        folderDbRecords.AddRange(recs);
                    }
                }

                outdated.Add(new OutdatedBeatmapSet
                {
                    Set = e,
                    MatchedTargetDiffs = matched,
                    TotalTargetDiffs = requiredDiffs.Count,
                    ExistingFolders = existingFolders,
                    FolderDbRecords = folderDbRecords
                });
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
            MissingSets = missing,
            OutdatedSets = outdated
        };
    }
}
