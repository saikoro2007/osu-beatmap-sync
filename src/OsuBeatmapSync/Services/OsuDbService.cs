using System.Diagnostics;
using System.Text.RegularExpressions;
using OsuBeatmapSync.Models;
using OsuBeatmapSync.Utils;

namespace OsuBeatmapSync.Services;

public static partial class OsuDbService
{
    private const int MinSupportedDbVersion = 20140609;
    private const int EntrySizeRemovedVersion = 20191106;

    [GeneratedRegex(@"^(\d+)\b")]
    private static partial Regex FolderPrefixRegex();

    public static bool IsOsuRunning()
    {
        try
        {
            var procs = Process.GetProcessesByName("osu!");
            return procs.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static string ReadOsuString(BinaryReader reader)
    {
        byte indicator = reader.ReadByte();
        if (indicator == 0x0b)
        {
            return reader.ReadString();
        }

        if (indicator == 0x00)
        {
            return "";
        }

        throw new InvalidDataException(
            $"Unexpected osu! string indicator byte 0x{indicator:X2} at offset {reader.BaseStream.Position - 1}.");
    }

    public static OsuDbScanResult ScanOsuDb(
        string dbPath,
        IReadOnlyDictionary<int, int>? diffIdToSetId = null,
        IReadOnlyDictionary<string, int>? md5ToSetId = null,
        IReadOnlySet<int>? catalogSetIds = null)
    {
        if (!File.Exists(dbPath))
        {
            throw new FileNotFoundException($"osu!.db not found at: {dbPath}");
        }

        var records = new List<DbBeatmapRecord>();
        var folderRegex = FolderPrefixRegex();

        using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);
        using var br = new BinaryReader(fs);

        int version = br.ReadInt32();
        if (version < MinSupportedDbVersion)
        {
            throw new NotSupportedException(
                $"osu!.db version {version} is older than the minimum supported version ({MinSupportedDbVersion}).");
        }

        int folderCount = br.ReadInt32();
        br.ReadBoolean(); // AccountUnlocked
        br.ReadInt64();   // DateAccountUnlocked
        string playerName = ReadOsuString(br);
        int numBeatmaps = br.ReadInt32();

        if (numBeatmaps < 0 || numBeatmaps > 5_000_000)
        {
            throw new InvalidDataException($"Unexpected beatmap count ({numBeatmaps}) in osu!.db.");
        }

        records.Capacity = numBeatmaps;

        for (int i = 0; i < numBeatmaps; i++)
        {
            if (version < EntrySizeRemovedVersion)
            {
                br.ReadInt32(); // Entry size in bytes
            }

            // Artist, ArtistUnicode, Title, TitleUnicode, Creator, Difficulty, AudioFile
            for (int s = 0; s < 7; s++) ReadOsuString(br);
            string md5Hash = ReadOsuString(br);
            string osuFile = ReadOsuString(br);

            byte rankedStatus = br.ReadByte();
            br.ReadUInt16(); // HitCircles
            br.ReadUInt16(); // Sliders
            br.ReadUInt16(); // Spinners

            long ticksOffset = fs.Position;
            long lastModTicks = br.ReadInt64();

            br.ReadSingle(); // AR
            br.ReadSingle(); // CS
            br.ReadSingle(); // HP
            br.ReadSingle(); // OD
            br.ReadDouble(); // SliderVelocity

            // Star ratings per mode (4 modes)
            for (int m = 0; m < 4; m++)
            {
                int cnt = br.ReadInt32();
                if (cnt < 0 || cnt > 10000)
                {
                    throw new InvalidDataException(
                        $"Corrupt or unsupported star rating dictionary count ({cnt}) at beatmap index {i} (version {version}).");
                }

                for (int j = 0; j < cnt; j++)
                {
                    byte keyType = br.ReadByte();
                    if (keyType != 0x08)
                    {
                        throw new InvalidDataException(
                            $"Unexpected star rating key type 0x{keyType:X2} at beatmap index {i} (version {version}).");
                    }

                    br.ReadInt32();
                    byte valType = br.ReadByte();
                    if (valType == 0x0c)
                    {
                        br.ReadSingle();
                    }
                    else if (valType == 0x0d)
                    {
                        br.ReadDouble();
                    }
                    else
                    {
                        throw new InvalidDataException(
                            $"Unexpected star rating value type 0x{valType:X2} at beatmap index {i} (version {version}).");
                    }
                }
            }

            br.ReadInt32(); // DrainTime
            br.ReadInt32(); // TotalTime
            br.ReadInt32(); // PreviewTime

            int tpCount = br.ReadInt32();
            if (tpCount < 0 || fs.Position + tpCount * 17L > fs.Length)
            {
                throw new InvalidDataException(
                    $"Invalid timing point count ({tpCount}) at beatmap index {i} (version {version}).");
            }
            fs.Position += tpCount * 17L;

            int diffId = br.ReadInt32();
            int setId = br.ReadInt32();
            br.ReadInt32(); // ThreadId
            br.ReadByte(); br.ReadByte(); br.ReadByte(); br.ReadByte(); // Grades (std, taiko, ctb, mania)
            br.ReadInt16(); // LocalOffset
            br.ReadSingle(); // StackLeniency
            byte mode = br.ReadByte();
            ReadOsuString(br); // SongSource
            ReadOsuString(br); // SongTags
            br.ReadInt16(); // OnlineOffset
            ReadOsuString(br); // Font
            br.ReadBoolean(); // IsUnplayed
            br.ReadInt64(); // LastPlayed
            br.ReadBoolean(); // IsOsz2
            string folderName = ReadOsuString(br);
            br.ReadInt64(); // LastCheckedAgainstRepo
            br.ReadBoolean(); // IgnoreSound
            br.ReadBoolean(); // IgnoreSkin
            br.ReadBoolean(); // DisableStoryboard
            br.ReadBoolean(); // DisableVideo
            br.ReadBoolean(); // VisualOverride
            br.ReadInt32(); // LastModTimeInt
            br.ReadByte(); // ManiaScrollSpeed

            int resolvedSetId = ResolveSetId(setId, diffId, md5Hash, folderName, diffIdToSetId, md5ToSetId, catalogSetIds, folderRegex);

            records.Add(new DbBeatmapRecord
            {
                Index = i,
                SetId = setId,
                DiffId = diffId,
                Md5Hash = md5Hash,
                RankedStatus = rankedStatus,
                Mode = mode,
                LastModTicksOffset = ticksOffset,
                LastModTicks = lastModTicks,
                FolderName = folderName,
                OsuFileName = osuFile,
                ResolvedSetId = resolvedSetId
            });
        }

        // Integrity check: osu!.db must end with exactly 4 bytes (Int32 UserPermissions)
        long trailingBytes = fs.Length - fs.Position;
        if (trailingBytes != 4)
        {
            throw new InvalidDataException(
                $"osu!.db integrity check failed for version {version}: expected 4 trailing bytes (UserPermissions) after {numBeatmaps} beatmaps, " +
                $"but found {trailingBytes} bytes. Refusing to modify osu!.db to prevent corruption.");
        }

        return new OsuDbScanResult
        {
            Version = version,
            FolderCount = folderCount,
            PlayerName = playerName,
            FileLength = fs.Length,
            Records = records
        };
    }

    private static int ResolveSetId(
        int setId,
        int diffId,
        string md5Hash,
        string folderName,
        IReadOnlyDictionary<int, int>? diffIdToSetId,
        IReadOnlyDictionary<string, int>? md5ToSetId,
        IReadOnlySet<int>? catalogSetIds,
        Regex folderRegex)
    {
        if (catalogSetIds is null)
        {
            return setId > 0 ? setId : -1;
        }

        if (setId > 0 && catalogSetIds.Contains(setId))
        {
            return setId;
        }

        if (diffId > 0 && diffIdToSetId is not null && diffIdToSetId.TryGetValue(diffId, out var fromDiff))
        {
            return fromDiff;
        }

        if (!string.IsNullOrEmpty(md5Hash) && md5ToSetId is not null && md5ToSetId.TryGetValue(md5Hash, out var fromMd5))
        {
            return fromMd5;
        }

        var match = folderRegex.Match(folderName);
        if (match.Success &&
            int.TryParse(match.Groups[1].Value, out var folderSetId) &&
            catalogSetIds.Contains(folderSetId))
        {
            return folderSetId;
        }

        return -1;
    }

    public static string CreateBackup(string dbPath, string backupsDir, int retentionCount)
    {
        Directory.CreateDirectory(backupsDir);
        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var backupPath = Path.Combine(backupsDir, $"osu!.db.{timestamp}.bak");

        int suffix = 1;
        while (File.Exists(backupPath))
        {
            backupPath = Path.Combine(backupsDir, $"osu!.db.{timestamp}_{suffix++}.bak");
        }

        File.Copy(dbPath, backupPath, overwrite: false);

        var origLen = new FileInfo(dbPath).Length;
        var bakLen = new FileInfo(backupPath).Length;
        if (origLen != bakLen)
        {
            throw new IOException($"Backup verification failed: original={origLen} bytes, backup={bakLen} bytes.");
        }

        // Prune older backups beyond retentionCount
        var allBackups = Directory.GetFiles(backupsDir, "osu!.db.*.bak")
            .Select(p => new FileInfo(p))
            .OrderByDescending(f => f.CreationTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.Ordinal)
            .ToList();

        for (int i = retentionCount; i < allBackups.Count; i++)
        {
            try
            {
                allBackups[i].Delete();
            }
            catch
            {
                // Ignore cleanup error
            }
        }

        return backupPath;
    }

    public static List<FileInfo> ListBackups(string backupsDir)
    {
        if (!Directory.Exists(backupsDir))
        {
            return new List<FileInfo>();
        }

        return Directory.GetFiles(backupsDir, "osu!.db.*.bak")
            .Select(p => new FileInfo(p))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.Ordinal)
            .ToList();
    }

    public static void RestoreBackup(string backupPath, string dbPath, string backupsDir, int retentionCount, bool skipOsuRunningCheck = false)
    {
        if (!skipOsuRunningCheck && IsOsuRunning())
        {
            throw new InvalidOperationException(Loc.T(
                "osu! is currently running. Please close osu! before restoring osu!.db.",
                "osu! が起動中です。osu!.db を復元する前に osu! を終了してください。"));
        }

        if (!File.Exists(backupPath))
        {
            throw new FileNotFoundException(Loc.T(
                $"Backup file not found: {backupPath}",
                $"バックアップファイルが見つかりません: {backupPath}"));
        }

        // Validate backup readability & integrity before overwriting live osu!.db
        ScanOsuDb(backupPath);

        if (File.Exists(dbPath))
        {
            var safetyBak = CreateBackup(dbPath, backupsDir, retentionCount + 1);
            Console.WriteLine(Loc.T(
                $"Saved current osu!.db as safety backup: {Path.GetFileName(safetyBak)}",
                $"現在の osu!.db を安全バックアップとして保存しました: {Path.GetFileName(safetyBak)}"));
        }

        File.Copy(backupPath, dbPath, overwrite: true);
    }

    public static int AlignAllInPlace(
        IReadOnlyList<BeatmapSetEntry> sortedCatalog,
        string dbPath,
        string songsDir,
        string backupsDir,
        int backupRetentionCount,
        bool updateDiskTimestamps,
        bool dryRun = false,
        bool skipOsuRunningCheck = false)
    {
        if (!dryRun && !skipOsuRunningCheck && IsOsuRunning())
        {
            throw new InvalidOperationException(Loc.T(
                "osu! is currently running! osu! overwrites osu!.db on exit, so please close osu! before aligning.",
                "osu! が起動中です！osu! 終了時に osu!.db が上書きされてしまうため、先に osu! を終了してから実行してください。"));
        }

        Console.WriteLine(Loc.T(
            "[1/4] Preparing target Ranked timestamps from catalog...",
            "[1/4] カタログから Ranked 日時順のタイムスタンプを計算しています..."));
        var targetTicksBySetId = CatalogService.ComputeTargetTimestampsTicks(sortedCatalog);
        var (catalogSetIds, diffIdToSetId, md5ToSetId) = BuildLookupMaps(sortedCatalog);

        Console.WriteLine(Loc.T(
            "[2/4] Scanning and verifying osu!.db integrity...",
            "[2/4] osu!.db をスキャンし整合性を検証しています..."));
        var scan = ScanOsuDb(dbPath, diffIdToSetId, md5ToSetId, catalogSetIds);
        Console.WriteLine(Loc.T(
            $"      osu!.db version: {scan.Version}, beatmaps: {scan.Records.Count:N0} (integrity verified OK)",
            $"      osu!.db バージョン: {scan.Version}, 登録譜面数: {scan.Records.Count:N0} (整合性チェック OK)"));

        var toPatch = new List<DbBeatmapRecord>();
        foreach (var r in scan.Records)
        {
            if (r.ResolvedSetId > 0 && targetTicksBySetId.TryGetValue(r.ResolvedSetId, out var desiredTicks))
            {
                if (r.LastModTicks != desiredTicks)
                {
                    toPatch.Add(r);
                }
            }
        }

        Console.WriteLine(Loc.T(
            $"      Target beatmaps needing timestamp alignment: {toPatch.Count:N0}",
            $"      タイムスタンプの更新が必要な譜面数: {toPatch.Count:N0}"));

        if (toPatch.Count == 0)
        {
            Console.WriteLine(Loc.T(
                "      All target beatmaps in osu!.db are already aligned in exact Ranked order!",
                "      対象譜面はすでにすべて正確な Ranked 日時順に整列されています！"));
            return 0;
        }

        if (dryRun)
        {
            Console.WriteLine(Loc.T(
                $"      [Dry Run] Would update {toPatch.Count:N0} beatmap timestamps in osu!.db. No files were modified.",
                $"      [Dry Run] osu!.db 内の {toPatch.Count:N0} 件を更新予定です（ファイルは変更していません）。"));
            return toPatch.Count;
        }

        Console.WriteLine(Loc.T(
            "[3/4] Creating automatic backup of osu!.db...",
            "[3/4] osu!.db の自動バックアップを作成しています..."));
        var backupPath = CreateBackup(dbPath, backupsDir, backupRetentionCount);
        Console.WriteLine(Loc.T(
            $"      Backup created: {backupPath}",
            $"      バックアップ保存先: {backupPath}"));

        long originalLen = new FileInfo(dbPath).Length;
        Console.WriteLine(Loc.T(
            $"[4/4] Patching {toPatch.Count:N0} timestamps in-place in osu!.db...",
            $"[4/4] osu!.db 内の {toPatch.Count:N0} 件のタイムスタンプを更新しています..."));
        using (var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 65536))
        using (var bw = new BinaryWriter(fs))
        {
            foreach (var r in toPatch)
            {
                long desiredTicks = targetTicksBySetId[r.ResolvedSetId];
                fs.Position = r.LastModTicksOffset;
                bw.Write(desiredTicks);
            }

            bw.Flush();
        }

        long afterLen = new FileInfo(dbPath).Length;
        if (originalLen != afterLen)
        {
            throw new IOException($"Unexpected osu!.db file size change after patching ({originalLen} -> {afterLen} bytes).");
        }

        Console.WriteLine(Loc.T(
            $"      Successfully updated osu!.db in-place (size verified: {afterLen:N0} bytes).",
            $"      osu!.db の更新が完了しました (ファイルサイズ検証 OK: {afterLen:N0} バイト)。"));

        if (updateDiskTimestamps && Directory.Exists(songsDir))
        {
            SyncDiskTimestamps(toPatch, targetTicksBySetId, songsDir);
        }

        return toPatch.Count;
    }

    public static (HashSet<int> SetIds, Dictionary<int, int> DiffToSet, Dictionary<string, int> Md5ToSet)
        BuildLookupMaps(IReadOnlyList<BeatmapSetEntry> catalog)
    {
        var setIds = new HashSet<int>(catalog.Count);
        var diffToSet = new Dictionary<int, int>();
        var md5ToSet = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in catalog)
        {
            setIds.Add(e.Id);
            foreach (var bid in e.BeatmapIds)
            {
                diffToSet[bid] = e.Id;
            }

            foreach (var diff in e.Beatmaps)
            {
                diffToSet[diff.Id] = e.Id;
                if (!string.IsNullOrEmpty(diff.Checksum))
                {
                    md5ToSet[diff.Checksum] = e.Id;
                }
            }
        }

        return (setIds, diffToSet, md5ToSet);
    }

    private static void SyncDiskTimestamps(
        List<DbBeatmapRecord> updatedRecords,
        Dictionary<int, long> targetTicksBySetId,
        string songsDir)
    {
        Console.WriteLine(Loc.T(
            "      Synchronizing .osu file and folder timestamps on disk...",
            "      ディスク上の .osu ファイルおよびフォルダの日時を同期しています..."));
        int filesUpdated = 0;
        int processed = 0;
        int total = updatedRecords.Count;

        Parallel.ForEach(updatedRecords, new ParallelOptions { MaxDegreeOfParallelism = 8 }, r =>
        {
            var dtUtc = new DateTime(targetTicksBySetId[r.ResolvedSetId], DateTimeKind.Utc);
            var osuFilePath = Path.Combine(songsDir, r.FolderName, r.OsuFileName);

            try
            {
                if (File.Exists(osuFilePath))
                {
                    File.SetLastWriteTimeUtc(osuFilePath, dtUtc);
                    File.SetCreationTimeUtc(osuFilePath, dtUtc);
                    Interlocked.Increment(ref filesUpdated);
                }
            }
            catch
            {
                // Ignore read-only / locked file errors
            }

            int cur = Interlocked.Increment(ref processed);
            if (cur % 25000 == 0 || cur == total)
            {
                Console.WriteLine($"      Disk .osu timestamp sync progress: {cur:N0} / {total:N0}");
            }
        });

        var folderTicks = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in updatedRecords)
        {
            var folderPath = Path.Combine(songsDir, r.FolderName);
            folderTicks[folderPath] = targetTicksBySetId[r.ResolvedSetId];
        }

        int foldersUpdated = 0;
        Parallel.ForEach(folderTicks, new ParallelOptions { MaxDegreeOfParallelism = 8 }, kv =>
        {
            try
            {
                if (Directory.Exists(kv.Key))
                {
                    var dtUtc = new DateTime(kv.Value, DateTimeKind.Utc);
                    Directory.SetLastWriteTimeUtc(kv.Key, dtUtc);
                    Directory.SetCreationTimeUtc(kv.Key, dtUtc);
                    Interlocked.Increment(ref foldersUpdated);
                }
            }
            catch
            {
                // Ignore locked folder errors
            }
        });

        Console.WriteLine(Loc.T(
            $"      Updated {filesUpdated:N0} .osu files and {foldersUpdated:N0} folders on disk.",
            $"      ディスク上の {filesUpdated:N0} 個の .osu ファイルと {foldersUpdated:N0} 個のフォルダ日時を更新しました。"));
    }
}
