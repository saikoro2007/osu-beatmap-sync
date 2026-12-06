using System.IO.Compression;
using System.Text;
using OsuBeatmapSync.Models;
using OsuBeatmapSync.Utils;

namespace OsuBeatmapSync.Services;

public static class OszVerifierService
{
    public static bool VerifyOszAgainstOfficial(
        string oszPath,
        BeatmapSetEntry officialSet,
        out int matchedDiffs,
        out int totalRequiredDiffs)
    {
        matchedDiffs = 0;
        var requiredMd5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var diff in officialSet.GetLeaderboardDiffs())
        {
            if (!string.IsNullOrEmpty(diff.Checksum))
            {
                requiredMd5s.Add(diff.Checksum);
            }
        }

        totalRequiredDiffs = requiredMd5s.Count;
        if (!FileUtils.IsValidOsz(oszPath))
        {
            return false;
        }

        // If no checksums exist in metadata, fall back to structural .osz validation
        if (totalRequiredDiffs == 0)
        {
            return true;
        }

        try
        {
            var foundMd5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var fs = File.OpenRead(oszPath);
            using var za = new ZipArchive(fs, ZipArchiveMode.Read);

            foreach (var entry in za.Entries)
            {
                if (entry.Name.EndsWith(".osu", StringComparison.OrdinalIgnoreCase))
                {
                    using var es = entry.Open();
                    foundMd5s.Add(FileUtils.ComputeMd5Hex(es));
                }
            }

            foreach (var req in requiredMd5s)
            {
                if (foundMd5s.Contains(req))
                {
                    matchedDiffs++;
                }
            }

            return matchedDiffs == totalRequiredDiffs;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> TryPatchOszWithOfficialOsuFilesAsync(
        string oszPath,
        BeatmapSetEntry officialSet,
        OsuApiClient api,
        CancellationToken ct)
    {
        if (!FileUtils.IsValidOsz(oszPath))
        {
            return false;
        }

        try
        {
            var newOsuFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var diff in officialSet.GetLeaderboardDiffs())
            {
                ct.ThrowIfCancellationRequested();

                var bytes = await api.DownloadOfficialOsuFileAsync(diff.Id, ct);
                if (bytes is null || bytes.Length == 0)
                {
                    return false;
                }

                if (!string.IsNullOrEmpty(diff.Checksum))
                {
                    var computed = FileUtils.ComputeMd5Hex(bytes);
                    if (!string.Equals(computed, diff.Checksum, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }

                var safeDiffName = FileUtils.SanitizeFileName(
                    $"{officialSet.Artist} - {officialSet.Title} ({officialSet.Creator}) [{diff.Version} ({diff.Id})].osu");
                newOsuFiles[safeDiffName] = bytes;
                await Task.Delay(100, ct);
            }

            if (newOsuFiles.Count == 0)
            {
                return false;
            }

            using var fs = new FileStream(oszPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var za = new ZipArchive(fs, ZipArchiveMode.Update);

            var existingFiles = new HashSet<string>(za.Entries.Select(e => e.Name), StringComparer.OrdinalIgnoreCase);

            // Verify AudioFilename referenced by official .osu files exists in this .osz archive
            foreach (var kv in newOsuFiles)
            {
                var text = Encoding.UTF8.GetString(kv.Value);
                foreach (var rawLine in text.Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (line.StartsWith("AudioFilename:", StringComparison.OrdinalIgnoreCase))
                    {
                        var audioName = line["AudioFilename:".Length..].Trim();
                        if (!string.IsNullOrEmpty(audioName) && !existingFiles.Contains(audioName))
                        {
                            return false;
                        }
                    }
                }
            }

            var oldOsuEntries = za.Entries
                .Where(e => e.Name.EndsWith(".osu", StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var old in oldOsuEntries)
            {
                old.Delete();
            }

            foreach (var kv in newOsuFiles)
            {
                var entry = za.CreateEntry(kv.Key, CompressionLevel.Optimal);
                using var es = entry.Open();
                es.Write(kv.Value, 0, kv.Value.Length);
            }

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public readonly record struct SingleOszRepairResult(
        bool Success,
        string Method,
        int MatchedDiffs,
        int TotalRequiredDiffs,
        BeatmapSetEntry EffectiveSet);

    public static async Task<SingleOszRepairResult> VerifyAndRepairSingleOszAsync(
        BeatmapSetEntry set,
        string finalOszPath,
        OsuApiClient api,
        MirrorDownloader downloader,
        bool noVideo,
        CancellationToken ct)
    {
        if (set.Beatmaps.Count == 0 || set.Beatmaps.All(b => string.IsNullOrEmpty(b.Checksum)))
        {
            // Fallback for legacy catalog entries missing per-difficulty checksums
            var fresh = await api.GetBeatmapSetAsync(set.Id, ct);
            if (fresh is not null)
            {
                set = fresh;
            }
        }

        bool ok = VerifyOszAgainstOfficial(finalOszPath, set, out int matched, out int total);
        string method = "Verified";

        if (!ok)
        {
            // Step 1: Patch existing .osz with official .osu files directly from osu.ppy.sh/osu/{id}
            if (File.Exists(finalOszPath))
            {
                var patchCopy = finalOszPath + ".cand_patch.osz";
                try
                {
                    File.Copy(finalOszPath, patchCopy, overwrite: true);
                    if (await TryPatchOszWithOfficialOsuFilesAsync(patchCopy, set, api, ct) &&
                        VerifyOszAgainstOfficial(patchCopy, set, out matched, out total))
                    {
                        File.Move(patchCopy, finalOszPath, overwrite: true);
                        ok = true;
                        method = "OfficialOsuPatch";
                    }
                }
                finally
                {
                    FileUtils.SafeDeleteFile(patchCopy);
                }
            }

            // Step 2: Try alternate mirrors if patching failed or .osz was missing/corrupt
            if (!ok)
            {
                var repairMirrors = MirrorDownloader.BuildRepairMirrorList(set.Id, noVideo);
                for (int m = 0; m < repairMirrors.Count; m++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (mirrorName, url) = repairMirrors[m];
                    var candPath = $"{finalOszPath}.cand_{m}.osz";

                    try
                    {
                        var (dlOk, _, _) = await downloader.TryDownloadFileAsync(url, candPath, ct);
                        if (!dlOk) continue;

                        if (VerifyOszAgainstOfficial(candPath, set, out matched, out total))
                        {
                            File.Move(candPath, finalOszPath, overwrite: true);
                            ok = true;
                            method = mirrorName;
                            break;
                        }

                        if (await TryPatchOszWithOfficialOsuFilesAsync(candPath, set, api, ct) &&
                            VerifyOszAgainstOfficial(candPath, set, out matched, out total))
                        {
                            File.Move(candPath, finalOszPath, overwrite: true);
                            ok = true;
                            method = mirrorName + "+OfficialOsuPatch";
                            break;
                        }
                    }
                    finally
                    {
                        FileUtils.SafeDeleteFile(candPath);
                    }
                }
            }
        }

        return new SingleOszRepairResult(ok, method, matched, total, set);
    }

    public static async Task<(int Staged, int Patched, int MirrorFixed, int Failed)> VerifyRepairAndStageAllAsync(
        IReadOnlyList<BeatmapSetEntry> targets,
        IReadOnlyDictionary<int, long> targetTimestampsTicks,
        string downloadsDir,
        string songsDir,
        OsuApiClient api,
        MirrorDownloader downloader,
        bool noVideo,
        bool removeExistingFolderOnRepair,
        CancellationToken ct)
    {
        Directory.CreateDirectory(songsDir);

        foreach (var leftover in Directory.GetFiles(downloadsDir, "*.cand_*"))
        {
            FileUtils.SafeDeleteFile(leftover);
        }

        int alreadyValid = 0;
        int patchedCount = 0;
        int mirrorFixedCount = 0;
        int failedCount = 0;

        for (int i = 0; i < targets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            var set = targets[i];
            var fileName = FileUtils.BuildOszFileName(set.Id, set.Artist, set.Title);
            var finalOszPath = Path.Combine(downloadsDir, fileName);

            var repair = await VerifyAndRepairSingleOszAsync(set, finalOszPath, api, downloader, noVideo, ct);
            set = repair.EffectiveSet;

            if (repair.Success)
            {
                if (repair.Method == "Verified")
                {
                    alreadyValid++;
                }
                else if (repair.Method.Contains("OfficialOsuPatch", StringComparison.Ordinal))
                {
                    patchedCount++;
                }
                else
                {
                    mirrorFixedCount++;
                }

                if (removeExistingFolderOnRepair)
                {
                    foreach (var oldDir in Directory.GetDirectories(songsDir, $"{set.Id} *"))
                    {
                        try { Directory.Delete(oldDir, recursive: true); } catch { }
                    }
                }

                var dstOsz = Path.Combine(songsDir, Path.GetFileName(finalOszPath));
                File.Copy(finalOszPath, dstOsz, overwrite: true);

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

                if (repair.Method != "Verified")
                {
                    Console.WriteLine(
                        $"      [{i + 1}/{targets.Count}] REPAIRED ({repair.Method}, {repair.MatchedDiffs}/{repair.TotalRequiredDiffs} diffs) Set {set.Id}: {set.Artist} - {set.Title}");
                }
            }
            else
            {
                failedCount++;
                Console.WriteLine(
                    $"      [{i + 1}/{targets.Count}] VERIFY FAILED ({repair.MatchedDiffs}/{repair.TotalRequiredDiffs} diffs) Set {set.Id}: {set.Artist} - {set.Title}");
            }
        }

        int stagedTotal = alreadyValid + patchedCount + mirrorFixedCount;
        Console.WriteLine(Loc.T(
            $"      Verification summary: Staged={stagedTotal:N0} (Verified={alreadyValid:N0}, Patched={patchedCount:N0}, MirrorFixed={mirrorFixedCount:N0}), Failed={failedCount:N0}",
            $"      検証結果: Songs配置={stagedTotal:N0} (正常={alreadyValid:N0}, 公式パッチ修復={patchedCount:N0}, 別ミラー修復={mirrorFixedCount:N0}), 失敗={failedCount:N0}"));
        return (stagedTotal, patchedCount, mirrorFixedCount, failedCount);
    }
}
