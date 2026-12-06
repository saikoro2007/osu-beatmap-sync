using System.IO.Compression;
using System.Text;
using OsuBeatmapSync.Models;
using OsuBeatmapSync.Utils;

namespace OsuBeatmapSync.Services;

public sealed class OsuFileMetadata
{
    public int? BeatmapId { get; init; }
    public int? BeatmapSetId { get; init; }
    public string Version { get; init; } = "";
    public string AudioFilename { get; init; } = "";
    public HashSet<string> ReferencedMediaFiles { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class LocalFileEntry
{
    public string FullPath { get; init; } = "";
    public string RelativePath { get; init; } = "";
    public string FileName { get; init; } = "";
}

public sealed class LocalFolderPreservationPlan
{
    public string FolderPath { get; init; } = "";
    public List<LocalFileEntry> PreservedOsuFiles { get; init; } = new();
    public List<LocalFileEntry> ReplacedOfficialOsuFiles { get; init; } = new();
    public List<LocalFileEntry> PreservedAssetFiles { get; init; } = new();
    public List<LocalFileEntry> SkippedVideoFiles { get; init; } = new();
}

public readonly record struct UpdateBatchSummary(
    int UpdatedSets,
    int FailedSets,
    int SetsWithPreservedFiles,
    int TotalPreservedOsuFiles,
    int TotalPreservedAssetFiles);

public static class BeatmapUpdaterService
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".avi", ".flv", ".mkv", ".wmv", ".mov", ".webm", ".m4v", ".mpg", ".mpeg"
    };

    private static readonly HashSet<string> PrecompressedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".ogg", ".opus", ".aac", ".m4a", ".flac",
        ".jpg", ".jpeg", ".png", ".webp", ".gif",
        ".mp4", ".avi", ".flv", ".mkv", ".wmv", ".mov", ".webm", ".zip"
    };

    public static OsuFileMetadata ParseOsuFileMetadata(string osuFilePath)
    {
        int? beatmapId = null;
        int? beatmapSetId = null;
        string version = "";
        string audioFilename = "";
        var mediaFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string currentSection = "";
        foreach (var rawLine in File.ReadLines(osuFilePath, Encoding.UTF8))
        {
            var line = rawLine.Trim().TrimStart('\uFEFF');
            if (string.IsNullOrEmpty(line) || line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                currentSection = line[1..^1].Trim();
                // Stop scanning once we reach TimingPoints/HitObjects (no media or metadata there)
                if (currentSection.Equals("TimingPoints", StringComparison.OrdinalIgnoreCase) ||
                    currentSection.Equals("HitObjects", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                continue;
            }

            if (currentSection.Equals("General", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseKeyValue(line, "AudioFilename", out var val) && !string.IsNullOrWhiteSpace(val))
                {
                    audioFilename = NormalizeRelativePath(val);
                    mediaFiles.Add(audioFilename);
                }
            }
            else if (currentSection.Equals("Metadata", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseKeyValue(line, "Version", out var ver))
                {
                    version = ver;
                }
                else if (TryParseKeyValue(line, "BeatmapID", out var bidStr) && int.TryParse(bidStr, out var bid))
                {
                    beatmapId = bid;
                }
                else if (TryParseKeyValue(line, "BeatmapSetID", out var bsidStr) && int.TryParse(bsidStr, out var bsid))
                {
                    beatmapSetId = bsid;
                }
            }
            else if (currentSection.Equals("Events", StringComparison.OrdinalIgnoreCase))
            {
                ExtractEventMediaPaths(line, mediaFiles);
            }
        }

        return new OsuFileMetadata
        {
            BeatmapId = beatmapId,
            BeatmapSetId = beatmapSetId,
            Version = version,
            AudioFilename = audioFilename,
            ReferencedMediaFiles = mediaFiles
        };
    }

    public static (HashSet<string> EntryPaths, HashSet<string> OsuMd5s) InspectOszContents(string oszPath)
    {
        var entryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var osuMd5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var fs = File.OpenRead(oszPath);
        using var za = new ZipArchive(fs, ZipArchiveMode.Read);

        foreach (var entry in za.Entries)
        {
            var normalized = NormalizeRelativePath(entry.FullName);
            if (string.IsNullOrEmpty(normalized) || normalized.EndsWith('/'))
            {
                continue;
            }

            entryPaths.Add(normalized);
            if (normalized.EndsWith(".osu", StringComparison.OrdinalIgnoreCase))
            {
                using var es = entry.Open();
                osuMd5s.Add(FileUtils.ComputeMd5Hex(es));
            }
        }

        return (entryPaths, osuMd5s);
    }

    /// <summary>
    /// Classifies files in an existing local beatmap folder so that:
    /// - Outdated official .osu difficulties are cleanly replaced by the new official .osz
    /// - Locally created / practice .osu diffs, server-deleted historical diffs, and extra local assets
    ///   (e.g. osu! trainer rate-changed .mp3 files) are safely preserved.
    /// When in doubt, files are always preserved (never deleted).
    /// </summary>
    public static LocalFolderPreservationPlan ClassifyExistingFolderFiles(
        string folderPath,
        BeatmapSetEntry officialSet,
        IReadOnlyList<DbBeatmapRecord> folderDbRecords,
        IReadOnlySet<string> officialOszEntryPaths,
        IReadOnlySet<string> officialOszOsuMd5s,
        bool noVideo)
    {
        var plan = new LocalFolderPreservationPlan { FolderPath = folderPath };
        if (!Directory.Exists(folderPath))
        {
            return plan;
        }

        var officialDiffById = new Dictionary<int, BeatmapDiffEntry>();
        var officialChecksums = new HashSet<string>(officialOszOsuMd5s, StringComparer.OrdinalIgnoreCase);
        foreach (var diff in officialSet.Beatmaps)
        {
            officialDiffById[diff.Id] = diff;
            if (!string.IsNullOrEmpty(diff.Checksum))
            {
                officialChecksums.Add(diff.Checksum);
            }
        }

        var dbByFileName = new Dictionary<string, DbBeatmapRecord>(StringComparer.OrdinalIgnoreCase);
        var dbByMd5 = new Dictionary<string, DbBeatmapRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var rec in folderDbRecords)
        {
            if (!string.IsNullOrEmpty(rec.OsuFileName))
            {
                dbByFileName[rec.OsuFileName] = rec;
            }
            if (!string.IsNullOrEmpty(rec.Md5Hash))
            {
                dbByMd5[rec.Md5Hash] = rec;
            }
        }

        var allFiles = Directory.EnumerateFiles(folderPath, "*", SearchOption.AllDirectories)
            .Select(full =>
            {
                var rel = NormalizeRelativePath(Path.GetRelativePath(folderPath, full));
                return new LocalFileEntry
                {
                    FullPath = full,
                    RelativePath = rel,
                    FileName = Path.GetFileName(full)
                };
            })
            .ToList();

        var localOsuCandidates = new List<(LocalFileEntry File, OsuFileMetadata Meta, string Md5, DbBeatmapRecord? DbRec, int? EffectiveDiffId)>();
        var nonOsuFiles = new List<LocalFileEntry>();

        foreach (var file in allFiles)
        {
            if (file.FileName.EndsWith(".osu", StringComparison.OrdinalIgnoreCase))
            {
                string md5;
                using (var fs = File.OpenRead(file.FullPath))
                {
                    md5 = FileUtils.ComputeMd5Hex(fs);
                }

                var meta = ParseOsuFileMetadata(file.FullPath);
                dbByFileName.TryGetValue(file.FileName, out var dbRec);
                if (dbRec is null)
                {
                    dbByMd5.TryGetValue(md5, out dbRec);
                }

                int? effectiveDiffId = meta.BeatmapId is > 0
                    ? meta.BeatmapId
                    : (dbRec is { DiffId: > 0 } ? dbRec.DiffId : null);

                localOsuCandidates.Add((file, meta, md5, dbRec, effectiveDiffId));
            }
            else
            {
                nonOsuFiles.Add(file);
            }
        }

        var diffIdCounts = new Dictionary<int, int>();
        var diffIdVersionCounts = new Dictionary<(int Id, string Version), int>();
        foreach (var c in localOsuCandidates)
        {
            if (c.EffectiveDiffId is { } id)
            {
                diffIdCounts[id] = diffIdCounts.GetValueOrDefault(id) + 1;
                var key = (id, c.Meta.Version.Trim().ToLowerInvariant());
                diffIdVersionCounts[key] = diffIdVersionCounts.GetValueOrDefault(key) + 1;
            }
        }

        var requiredMediaByPreservedOsu = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in localOsuCandidates)
        {
            // Case 1: Already exact MD5 match with the latest official .osu (will be provided by new .osz)
            if (officialChecksums.Contains(c.Md5))
            {
                plan.ReplacedOfficialOsuFiles.Add(c.File);
                continue;
            }

            bool isReplaceableOfficial = false;
            if (c.EffectiveDiffId is { } diffId && officialDiffById.TryGetValue(diffId, out var officialDiff))
            {
                bool versionMatches = !string.IsNullOrWhiteSpace(c.Meta.Version) &&
                                      !string.IsNullOrWhiteSpace(officialDiff.Version) &&
                                      string.Equals(c.Meta.Version.Trim(), officialDiff.Version.Trim(), StringComparison.OrdinalIgnoreCase);

                if (versionMatches)
                {
                    // If there are duplicate files with the exact same (BeatmapID, Version), protect any Unsubmitted copy.
                    var pairKey = (diffId, c.Meta.Version.Trim().ToLowerInvariant());
                    bool hasDuplicatePair = diffIdVersionCounts.GetValueOrDefault(pairKey) > 1;
                    bool isExplicitlyUnsubmitted = c.DbRec is { RankedStatus: 1 };
                    if (!(hasDuplicatePair && isExplicitlyUnsubmitted))
                    {
                        isReplaceableOfficial = true;
                    }
                }
                else
                {
                    // Version name changed: only replace if this is the sole file with that official BeatmapID
                    // AND osu!.db already recognized it as Ranked (4), Approved (5), or Loved (7).
                    // Otherwise treat as a local practice/edited diff and preserve it!
                    bool isSoleWithId = diffIdCounts.GetValueOrDefault(diffId) == 1;
                    bool isDbLeaderboardStatus = c.DbRec is { RankedStatus: 4 or 5 or 7 };
                    if (isSoleWithId && isDbLeaderboardStatus)
                    {
                        isReplaceableOfficial = true;
                    }
                }
            }

            if (isReplaceableOfficial)
            {
                plan.ReplacedOfficialOsuFiles.Add(c.File);
            }
            else
            {
                plan.PreservedOsuFiles.Add(c.File);
                foreach (var media in c.Meta.ReferencedMediaFiles)
                {
                    requiredMediaByPreservedOsu.Add(media);
                    requiredMediaByPreservedOsu.Add(Path.GetFileName(media));
                }
            }
        }

        foreach (var asset in nonOsuFiles)
        {
            // If the official updated .osz already contains this exact relative path, prefer the updated official file.
            if (officialOszEntryPaths.Contains(asset.RelativePath))
            {
                continue;
            }

            var ext = Path.GetExtension(asset.FileName);
            bool isVideo = VideoExtensions.Contains(ext);
            bool referencedByPreserved = requiredMediaByPreservedOsu.Contains(asset.RelativePath) ||
                                         requiredMediaByPreservedOsu.Contains(asset.FileName);

            if (isVideo && noVideo && !referencedByPreserved)
            {
                plan.SkippedVideoFiles.Add(asset);
                continue;
            }

            plan.PreservedAssetFiles.Add(asset);
        }

        return plan;
    }

    public static (int MergedOsuCount, int MergedAssetCount) MergePreservedFilesIntoOsz(
        string oszPath,
        BeatmapSetEntry officialSet,
        IReadOnlyList<LocalFolderPreservationPlan> plans,
        string? preservedBackupDir)
    {
        var preservedOsus = plans.SelectMany(p => p.PreservedOsuFiles).ToList();
        var preservedAssets = plans.SelectMany(p => p.PreservedAssetFiles).ToList();

        if (preservedOsus.Count == 0 && preservedAssets.Count == 0)
        {
            return (0, 0);
        }

        // Save lightweight safety backup copies of preserved local .osu files
        if (preservedOsus.Count > 0 && !string.IsNullOrWhiteSpace(preservedBackupDir))
        {
            Directory.CreateDirectory(preservedBackupDir);
            var usedBackupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var osu in preservedOsus)
            {
                try
                {
                    var destName = osu.FileName;
                    int suffix = 2;
                    while (!usedBackupNames.Add(destName))
                    {
                        var stem = Path.GetFileNameWithoutExtension(osu.FileName);
                        destName = $"{stem} ({suffix++}).osu";
                    }
                    File.Copy(osu.FullPath, Path.Combine(preservedBackupDir, destName), overwrite: true);
                }
                catch
                {
                    // Best-effort safety copy; merge verification below is authoritative.
                }
            }
        }

        var mergeCopyPath = oszPath + ".merge.osz";
        FileUtils.SafeDeleteFile(mergeCopyPath);

        int mergedOsu = 0;
        int mergedAssets = 0;

        try
        {
            File.Copy(oszPath, mergeCopyPath, overwrite: true);

            using (var fs = new FileStream(mergeCopyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var za = new ZipArchive(fs, ZipArchiveMode.Update))
            {
                var existingEntries = new HashSet<string>(
                    za.Entries.Select(e => NormalizeRelativePath(e.FullName)),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var osu in preservedOsus)
                {
                    var entryPath = MakeUniqueEntryPath(existingEntries, osu.RelativePath, " (local preserved)");
                    existingEntries.Add(entryPath);

                    var entry = za.CreateEntry(entryPath, CompressionLevel.Optimal);
                    using var src = File.OpenRead(osu.FullPath);
                    using var dst = entry.Open();
                    src.CopyTo(dst);
                    mergedOsu++;
                }

                foreach (var asset in preservedAssets)
                {
                    if (existingEntries.Contains(asset.RelativePath))
                    {
                        continue;
                    }

                    existingEntries.Add(asset.RelativePath);
                    var level = PrecompressedExtensions.Contains(Path.GetExtension(asset.FileName))
                        ? CompressionLevel.NoCompression
                        : CompressionLevel.Optimal;

                    var entry = za.CreateEntry(asset.RelativePath, level);
                    using var src = File.OpenRead(asset.FullPath);
                    using var dst = entry.Open();
                    src.CopyTo(dst);
                    mergedAssets++;
                }
            }

            if (!OszVerifierService.VerifyOszAgainstOfficial(mergeCopyPath, officialSet, out _, out _))
            {
                throw new InvalidOperationException(
                    $"Post-merge MD5 verification failed for beatmapset {officialSet.Id}. Aborting merge to keep archive intact.");
            }

            File.Move(mergeCopyPath, oszPath, overwrite: true);
            return (mergedOsu, mergedAssets);
        }
        finally
        {
            FileUtils.SafeDeleteFile(mergeCopyPath);
        }
    }

    public static async Task<UpdateBatchSummary> UpdateOutdatedSetsAsync(
        IReadOnlyList<OutdatedBeatmapSet> targets,
        IReadOnlyDictionary<int, long> targetTimestampsTicks,
        string downloadsDir,
        string songsDir,
        string backupsDir,
        OsuApiClient api,
        MirrorDownloader downloader,
        bool noVideo,
        CancellationToken ct)
    {
        if (OsuDbService.IsOsuRunning())
        {
            throw new InvalidOperationException(Loc.T(
                "osu! is currently running! Please close osu! before updating existing beatmap folders.",
                "osu! が起動中です！既存譜面フォルダを安全に更新するため、先に osu! を終了してから実行してください。"));
        }

        Directory.CreateDirectory(songsDir);
        foreach (var leftover in Directory.GetFiles(downloadsDir, "*.cand_*"))
        {
            FileUtils.SafeDeleteFile(leftover);
        }
        foreach (var leftover in Directory.GetFiles(downloadsDir, "*.merge.osz"))
        {
            FileUtils.SafeDeleteFile(leftover);
        }

        int updatedSets = 0;
        int failedSets = 0;
        int setsWithPreserved = 0;
        int totalPreservedOsu = 0;
        int totalPreservedAssets = 0;

        for (int i = 0; i < targets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            var item = targets[i];
            var set = item.Set;
            var fileName = FileUtils.BuildOszFileName(set.Id, set.Artist, set.Title);
            var finalOszPath = Path.Combine(downloadsDir, fileName);

            var repair = await OszVerifierService.VerifyAndRepairSingleOszAsync(set, finalOszPath, api, downloader, noVideo, ct);
            set = repair.EffectiveSet;

            if (!repair.Success)
            {
                failedSets++;
                Console.WriteLine(
                    $"      [{i + 1}/{targets.Count}] UPDATE FAILED ({repair.MatchedDiffs}/{repair.TotalRequiredDiffs} diffs) Set {set.Id}: {set.Artist} - {set.Title}");
                continue;
            }

            var (officialEntries, officialMd5s) = InspectOszContents(finalOszPath);

            var existingFullDirs = new List<string>();
            var plans = new List<LocalFolderPreservationPlan>();

            foreach (var folderName in item.ExistingFolders)
            {
                var candidateDir = Path.Combine(songsDir, folderName);
                if (IsDirectSubdirectoryOf(songsDir, candidateDir) && Directory.Exists(candidateDir))
                {
                    existingFullDirs.Add(candidateDir);
                    var folderRecords = item.FolderDbRecords
                        .Where(r => string.Equals(r.FolderName, folderName, StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    plans.Add(ClassifyExistingFolderFiles(
                        candidateDir,
                        set,
                        folderRecords,
                        officialEntries,
                        officialMd5s,
                        noVideo));
                }
            }

            int mergedOsu = 0;
            int mergedAssets = 0;
            if (plans.Count > 0)
            {
                var preservedBackupDir = Path.Combine(backupsDir, "preserved_osu", set.Id.ToString());
                try
                {
                    (mergedOsu, mergedAssets) = MergePreservedFilesIntoOsz(finalOszPath, set, plans, preservedBackupDir);
                }
                catch (Exception ex)
                {
                    failedSets++;
                    ConsoleUi.Warn(
                        $"      [{i + 1}/{targets.Count}] MERGE FAILED Set {set.Id}: {ex.Message} (existing folder left untouched)");
                    continue;
                }
            }

            var dstOsz = Path.Combine(songsDir, Path.GetFileName(finalOszPath));
            File.Copy(finalOszPath, dstOsz, overwrite: true);

            // Verify staged .osz exists and matches size before removing old folders
            var srcLen = new FileInfo(finalOszPath).Length;
            var dstLen = File.Exists(dstOsz) ? new FileInfo(dstOsz).Length : -1;
            if (dstLen != srcLen || !FileUtils.IsValidOsz(dstOsz))
            {
                failedSets++;
                ConsoleUi.Warn(
                    $"      [{i + 1}/{targets.Count}] STAGE VERIFY FAILED Set {set.Id} (existing folder left untouched)");
                continue;
            }

            if (targetTimestampsTicks.TryGetValue(set.Id, out var ticks))
            {
                var dtUtc = new DateTime(ticks, DateTimeKind.Utc);
                try
                {
                    File.SetCreationTimeUtc(dstOsz, dtUtc);
                    File.SetLastWriteTimeUtc(dstOsz, dtUtc);
                }
                catch
                {
                    // Ignore timestamp set errors
                }
            }

            // Now safely remove replaced old folders so osu! extracts the updated .osz cleanly without duplicates
            foreach (var oldDir in existingFullDirs)
            {
                try
                {
                    Directory.Delete(oldDir, recursive: true);
                }
                catch (Exception ex)
                {
                    ConsoleUi.Warn(Loc.T(
                        $"      [Warn] Could not delete old folder '{Path.GetFileName(oldDir)}' (in use?): {ex.Message}",
                        $"      [警告] 旧フォルダ '{Path.GetFileName(oldDir)}' を削除できませんでした（使用中？）: {ex.Message}"));
                }
            }

            // Clean up temp .osz from downloads/
            FileUtils.SafeDeleteFile(finalOszPath);

            updatedSets++;
            if (mergedOsu > 0 || mergedAssets > 0)
            {
                setsWithPreserved++;
                totalPreservedOsu += mergedOsu;
                totalPreservedAssets += mergedAssets;
                Console.WriteLine(Loc.T(
                    $"      [{i + 1}/{targets.Count}] UPDATED Set {set.Id} ({repair.Method}) + preserved {mergedOsu} local .osu & {mergedAssets} asset(s): {set.Artist} - {set.Title}",
                    $"      [{i + 1}/{targets.Count}] 更新完了 Set {set.Id} ({repair.Method}) + ローカル保護 (.osu {mergedOsu}件 / 素材 {mergedAssets}件): {set.Artist} - {set.Title}"));
            }
            else if (repair.Method != "Verified" || targets.Count <= 30 || (i + 1) % 10 == 0 || i + 1 == targets.Count)
            {
                Console.WriteLine(
                    $"      [{i + 1}/{targets.Count}] UPDATED Set {set.Id} ({repair.Method}, {repair.MatchedDiffs}/{repair.TotalRequiredDiffs} diffs): {set.Artist} - {set.Title}");
            }
        }

        Console.WriteLine(Loc.T(
            $"      Update summary: Updated={updatedSets:N0}, Failed={failedSets:N0}, Sets with preserved local files={setsWithPreserved:N0} (.osu={totalPreservedOsu:N0}, assets={totalPreservedAssets:N0})",
            $"      更新結果: 更新完了={updatedSets:N0} セット, 失敗={failedSets:N0} セット, ローカル保護あり={setsWithPreserved:N0} セット (.osu={totalPreservedOsu:N0}件, 素材={totalPreservedAssets:N0}件)"));

        return new UpdateBatchSummary(
            updatedSets,
            failedSets,
            setsWithPreserved,
            totalPreservedOsu,
            totalPreservedAssets);
    }

    public static bool IsDirectSubdirectoryOf(string parentDir, string candidateDir)
    {
        try
        {
            var fullParent = Path.GetFullPath(parentDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullCandidate = Path.GetFullPath(candidateDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var candidateParent = Path.GetDirectoryName(fullCandidate);
            return !string.IsNullOrEmpty(candidateParent) &&
                   string.Equals(candidateParent, fullParent, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string MakeUniqueEntryPath(HashSet<string> existingEntries, string desiredPath, string suffixTag)
    {
        if (!existingEntries.Contains(desiredPath))
        {
            return desiredPath;
        }

        var dir = Path.GetDirectoryName(desiredPath)?.Replace('\\', '/') ?? "";
        var stem = Path.GetFileNameWithoutExtension(desiredPath);
        var ext = Path.GetExtension(desiredPath);

        string Build(string tag)
        {
            var name = $"{stem}{tag}{ext}";
            return string.IsNullOrEmpty(dir) ? name : $"{dir}/{name}";
        }

        var candidate = Build(suffixTag);
        int idx = 2;
        while (existingEntries.Contains(candidate))
        {
            candidate = Build($"{suffixTag} {idx++}");
        }

        return candidate;
    }

    private static bool TryParseKeyValue(string line, string key, out string value)
    {
        if (line.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase))
        {
            value = line[(key.Length + 1)..].Trim();
            return true;
        }

        value = "";
        return false;
    }

    private static void ExtractEventMediaPaths(string line, HashSet<string> target)
    {
        // First capture any quoted filenames, e.g.:
        // 0,0,"bg.jpg",0,0
        // Video,0,"video.mp4"
        // Sprite,Background,Centre,"sb/img.png",320,240
        int firstQuote = line.IndexOf('"');
        if (firstQuote >= 0)
        {
            int secondQuote = line.IndexOf('"', firstQuote + 1);
            if (secondQuote > firstQuote + 1)
            {
                var quoted = NormalizeRelativePath(line[(firstQuote + 1)..secondQuote]);
                if (!string.IsNullOrWhiteSpace(quoted))
                {
                    target.Add(quoted);
                }
                return;
            }
        }

        // Unquoted background/video syntax: 0,0,bg.jpg or Video,0,video.mp4
        var parts = line.Split(',');
        if (parts.Length >= 3)
        {
            var eventType = parts[0].Trim();
            if (eventType is "0" or "1" ||
                eventType.Equals("Video", StringComparison.OrdinalIgnoreCase))
            {
                var candidate = NormalizeRelativePath(parts[2].Trim().Trim('"'));
                if (!string.IsNullOrWhiteSpace(candidate) && candidate.Contains('.'))
                {
                    target.Add(candidate);
                }
            }
        }
    }

    private static string NormalizeRelativePath(string path)
    {
        return path.Replace('\\', '/').Trim().TrimStart('/');
    }
}
