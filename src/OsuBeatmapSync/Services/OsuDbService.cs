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
            long gradesOffset = fs.Position;
            byte gradeStd = br.ReadByte();
            byte gradeTaiko = br.ReadByte();
            byte gradeCtb = br.ReadByte();
            byte gradeMania = br.ReadByte();
            br.ReadInt16(); // LocalOffset
            br.ReadSingle(); // StackLeniency
            byte mode = br.ReadByte();
            ReadOsuString(br); // SongSource
            ReadOsuString(br); // SongTags
            br.ReadInt16(); // OnlineOffset
            ReadOsuString(br); // Font
            long isUnplayedOffset = fs.Position;
            bool isUnplayed = br.ReadBoolean(); // IsUnplayed
            long lastPlayedOffset = fs.Position;
            long lastPlayedTicks = br.ReadInt64(); // LastPlayed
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
                GradesOffset = gradesOffset,
                GradeStd = gradeStd,
                GradeTaiko = gradeTaiko,
                GradeCtb = gradeCtb,
                GradeMania = gradeMania,
                IsUnplayedOffset = isUnplayedOffset,
                IsUnplayed = isUnplayed,
                LastPlayedOffset = lastPlayedOffset,
                LastPlayedTicks = lastPlayedTicks,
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

    private readonly record struct UnplayedPatchItem(
        DbBeatmapRecord Record,
        bool FixUnplayed,
        bool FixLastPlayed,
        long NewLastPlayedTicks,
        bool FixGradeStd,
        byte NewGradeStd,
        bool FixGradeTaiko,
        byte NewGradeTaiko,
        bool FixGradeCtb,
        byte NewGradeCtb,
        bool FixGradeMania,
        byte NewGradeMania);

    private static (HashSet<string> PlayerSet, List<string> SortedPlayers) ResolveTargetPlayers(
        OsuDbScanResult scan,
        IReadOnlyCollection<string>? playerNamesOverride)
    {
        var targetPlayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (playerNamesOverride is not null)
        {
            foreach (var name in playerNamesOverride)
            {
                var trimmed = (name ?? "").Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    targetPlayers.Add(trimmed);
                }
            }
        }

        if (targetPlayers.Count == 0 && !string.IsNullOrWhiteSpace(scan.PlayerName))
        {
            targetPlayers.Add(scan.PlayerName.Trim());
        }

        if (targetPlayers.Count == 0)
        {
            throw new InvalidOperationException(Loc.T(
                "Could not determine your osu! player name from osu!.db. Please log in to osu! once or specify --player <username>.",
                "osu!.db からプレイヤー名を取得できませんでした。一度 osu! にログインするか、--player <ユーザー名> を指定してください。"));
        }

        return (targetPlayers, targetPlayers.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList());
    }

    public static UnplayedFixResult FixUnplayedFromScoresInPlace(
        string dbPath,
        string scoresDbPath,
        string backupsDir,
        int backupRetentionCount,
        IReadOnlyCollection<string>? playerNamesOverride = null,
        bool dryRun = false,
        bool skipOsuRunningCheck = false)
    {
        if (!dryRun && !skipOsuRunningCheck && IsOsuRunning())
        {
            throw new InvalidOperationException(Loc.T(
                "osu! is currently running! osu! overwrites osu!.db on exit, so please close osu! before repairing osu!.db.",
                "osu! が起動中です！osu! 終了時に osu!.db が上書きされてしまうため、先に osu! を終了してから実行してください。"));
        }

        if (!File.Exists(scoresDbPath))
        {
            throw new FileNotFoundException(Loc.T(
                $"scores.db was not found at: {scoresDbPath}",
                $"scores.db が見つかりませんでした: {scoresDbPath}"));
        }

        Console.WriteLine(Loc.T(
            "[1/4] Scanning and verifying osu!.db integrity...",
            "[1/4] osu!.db をスキャンし整合性を検証しています..."));
        var scan = ScanOsuDb(dbPath);
        Console.WriteLine(Loc.T(
            $"      osu!.db version: {scan.Version}, player: {(string.IsNullOrWhiteSpace(scan.PlayerName) ? "(none)" : scan.PlayerName)}, beatmaps: {scan.Records.Count:N0} (integrity verified OK)",
            $"      osu!.db バージョン: {scan.Version}, プレイヤー: {(string.IsNullOrWhiteSpace(scan.PlayerName) ? "(未設定)" : scan.PlayerName)}, 登録譜面数: {scan.Records.Count:N0} (整合性チェック OK)"));

        var (targetPlayers, targetPlayerList) = ResolveTargetPlayers(scan, playerNamesOverride);

        Console.WriteLine(Loc.T(
            $"[2/4] Scanning scores.db for player(s): {string.Join(", ", targetPlayerList)}...",
            $"[2/4] scores.db をスキャンしています（対象プレイヤー: {string.Join(", ", targetPlayerList)}）..."));
        var scoresScan = ScoresDbService.ScanScoresDb(scoresDbPath, targetPlayers);
        Console.WriteLine(Loc.T(
            $"      scores.db version: {scoresScan.Version}, total scores: {scoresScan.TotalScores:N0}, matched: {scoresScan.MatchedScores:N0} ({scoresScan.SummariesByMd5.Count:N0} beatmaps), skipped other players: {scoresScan.SkippedOtherPlayerScores:N0}",
            $"      scores.db バージョン: {scoresScan.Version}, 総スコア数: {scoresScan.TotalScores:N0}, 本人スコア: {scoresScan.MatchedScores:N0} ({scoresScan.SummariesByMd5.Count:N0} 譜面), 他プレイヤー除外: {scoresScan.SkippedOtherPlayerScores:N0}"));

        if (scoresScan.SkippedOtherPlayerScores > 0 && (playerNamesOverride is null || playerNamesOverride.Count == 0))
        {
            Console.WriteLine(Loc.T(
                "      Tip: If you changed your osu! username in the past, you can include old name(s) via '--player OldName,NewName'.",
                "      ヒント: 過去に osu! のユーザー名を変更した場合は '--player 旧名前,新名前' で過去の名前も一緒に指定できます。"));
        }

        var patches = new List<UnplayedPatchItem>();
        int unplayedFixed = 0;
        int unplayedFixedFromScoresDb = 0;
        int unplayedFixedFromExistingGrade = 0;
        int lastPlayedUpdated = 0;
        int gradesRestored = 0;

        foreach (var r in scan.Records)
        {
            BeatmapScoreSummary? summary = null;
            bool hasScoreSummary = !string.IsNullOrEmpty(r.Md5Hash) &&
                                   scoresScan.SummariesByMd5.TryGetValue(r.Md5Hash, out summary);
            bool hasExistingGrade = r.HasAnyPassingGrade();

            if (!hasScoreSummary && !hasExistingGrade)
            {
                continue;
            }

            bool fixUnplayed = r.IsUnplayed;
            bool fixLastPlayed = hasScoreSummary &&
                                 summary!.LatestTimestampTicks > 0 &&
                                 summary.LatestTimestampTicks > r.LastPlayedTicks;
            long newLastPlayed = fixLastPlayed ? summary!.LatestTimestampTicks : r.LastPlayedTicks;

            bool fixGradeStd = hasScoreSummary && ScoresDbService.IsBetterGrade(summary!.GradeStd, r.GradeStd);
            bool fixGradeTaiko = hasScoreSummary && ScoresDbService.IsBetterGrade(summary!.GradeTaiko, r.GradeTaiko);
            bool fixGradeCtb = hasScoreSummary && ScoresDbService.IsBetterGrade(summary!.GradeCtb, r.GradeCtb);
            bool fixGradeMania = hasScoreSummary && ScoresDbService.IsBetterGrade(summary!.GradeMania, r.GradeMania);

            if (!fixUnplayed && !fixLastPlayed && !fixGradeStd && !fixGradeTaiko && !fixGradeCtb && !fixGradeMania)
            {
                continue;
            }

            if (fixUnplayed)
            {
                unplayedFixed++;
                if (hasScoreSummary) unplayedFixedFromScoresDb++;
                else unplayedFixedFromExistingGrade++;
            }

            if (fixLastPlayed) lastPlayedUpdated++;
            if (fixGradeStd) gradesRestored++;
            if (fixGradeTaiko) gradesRestored++;
            if (fixGradeCtb) gradesRestored++;
            if (fixGradeMania) gradesRestored++;

            patches.Add(new UnplayedPatchItem(
                r,
                fixUnplayed,
                fixLastPlayed,
                newLastPlayed,
                fixGradeStd,
                hasScoreSummary ? summary!.GradeStd : r.GradeStd,
                fixGradeTaiko,
                hasScoreSummary ? summary!.GradeTaiko : r.GradeTaiko,
                fixGradeCtb,
                hasScoreSummary ? summary!.GradeCtb : r.GradeCtb,
                fixGradeMania,
                hasScoreSummary ? summary!.GradeMania : r.GradeMania));
        }

        Console.WriteLine(Loc.T(
            $"      Beatmaps needing repair: {patches.Count:N0} (Unplayed -> Played: {unplayedFixed:N0} [scores.db: {unplayedFixedFromScoresDb:N0}, existing osu!.db grade: {unplayedFixedFromExistingGrade:N0}], LastPlayed: {lastPlayedUpdated:N0}, Grades: {gradesRestored:N0})",
            $"      修復が必要な譜面数: {patches.Count:N0} 件（未プレイ→プレイ済み: {unplayedFixed:N0} [scores.db 由来: {unplayedFixedFromScoresDb:N0}, osu!.db 既存ランク由来: {unplayedFixedFromExistingGrade:N0}] / 最終プレイ日時: {lastPlayedUpdated:N0} / ランク表示: {gradesRestored:N0}）"));

        if (patches.Count == 0)
        {
            Console.WriteLine(Loc.T(
                "      All beatmaps with scores or grades already have up-to-date played status, LastPlayed, and grades!",
                "      スコアまたはランク記録が存在する譜面は、すでにプレイ済み状態・最終プレイ日時・ランク表示がすべて最新です！"));
            return new UnplayedFixResult
            {
                TotalDbRecords = scan.Records.Count,
                TotalScoresScanned = scoresScan.TotalScores,
                MatchedPlayerScores = scoresScan.MatchedScores,
                SkippedOtherPlayerScores = scoresScan.SkippedOtherPlayerScores,
                MatchedBeatmapHashes = scoresScan.SummariesByMd5.Count,
                BeatmapsUpdated = 0,
                UnplayedFixedCount = 0,
                UnplayedFixedFromScoresDbCount = 0,
                UnplayedFixedFromExistingGradeCount = 0,
                LastPlayedUpdatedCount = 0,
                GradesRestoredCount = 0,
                BackupPath = null,
                TargetPlayerNames = targetPlayerList
            };
        }

        if (dryRun)
        {
            Console.WriteLine(Loc.T(
                $"      [Dry Run] Would repair {patches.Count:N0} beatmap(s) in osu!.db. No files were modified.",
                $"      [Dry Run] osu!.db 内の {patches.Count:N0} 件を修復予定です（ファイルは変更していません）。"));
            return new UnplayedFixResult
            {
                TotalDbRecords = scan.Records.Count,
                TotalScoresScanned = scoresScan.TotalScores,
                MatchedPlayerScores = scoresScan.MatchedScores,
                SkippedOtherPlayerScores = scoresScan.SkippedOtherPlayerScores,
                MatchedBeatmapHashes = scoresScan.SummariesByMd5.Count,
                BeatmapsUpdated = patches.Count,
                UnplayedFixedCount = unplayedFixed,
                UnplayedFixedFromScoresDbCount = unplayedFixedFromScoresDb,
                UnplayedFixedFromExistingGradeCount = unplayedFixedFromExistingGrade,
                LastPlayedUpdatedCount = lastPlayedUpdated,
                GradesRestoredCount = gradesRestored,
                BackupPath = null,
                TargetPlayerNames = targetPlayerList
            };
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
            $"[4/4] Patching {patches.Count:N0} beatmap record(s) in-place in osu!.db...",
            $"[4/4] osu!.db 内の {patches.Count:N0} 件の譜面レコードを修復しています..."));
        using (var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 65536))
        using (var bw = new BinaryWriter(fs))
        {
            foreach (var p in patches)
            {
                if (p.FixGradeStd)
                {
                    fs.Position = p.Record.GradesOffset;
                    bw.Write(p.NewGradeStd);
                }

                if (p.FixGradeTaiko)
                {
                    fs.Position = p.Record.GradesOffset + 1;
                    bw.Write(p.NewGradeTaiko);
                }

                if (p.FixGradeCtb)
                {
                    fs.Position = p.Record.GradesOffset + 2;
                    bw.Write(p.NewGradeCtb);
                }

                if (p.FixGradeMania)
                {
                    fs.Position = p.Record.GradesOffset + 3;
                    bw.Write(p.NewGradeMania);
                }

                if (p.FixUnplayed)
                {
                    fs.Position = p.Record.IsUnplayedOffset;
                    bw.Write(false);
                }

                if (p.FixLastPlayed)
                {
                    fs.Position = p.Record.LastPlayedOffset;
                    bw.Write(p.NewLastPlayedTicks);
                }
            }

            bw.Flush();
        }

        long afterLen = new FileInfo(dbPath).Length;
        if (originalLen != afterLen)
        {
            throw new IOException($"Unexpected osu!.db file size change after patching ({originalLen} -> {afterLen} bytes).");
        }

        Console.WriteLine(Loc.T(
            $"      Successfully repaired osu!.db in-place (size verified: {afterLen:N0} bytes).",
            $"      osu!.db の修復が完了しました (ファイルサイズ検証 OK: {afterLen:N0} バイト)。"));

        return new UnplayedFixResult
        {
            TotalDbRecords = scan.Records.Count,
            TotalScoresScanned = scoresScan.TotalScores,
            MatchedPlayerScores = scoresScan.MatchedScores,
            SkippedOtherPlayerScores = scoresScan.SkippedOtherPlayerScores,
            MatchedBeatmapHashes = scoresScan.SummariesByMd5.Count,
            BeatmapsUpdated = patches.Count,
            UnplayedFixedCount = unplayedFixed,
            UnplayedFixedFromScoresDbCount = unplayedFixedFromScoresDb,
            UnplayedFixedFromExistingGradeCount = unplayedFixedFromExistingGrade,
            LastPlayedUpdatedCount = lastPlayedUpdated,
            GradesRestoredCount = gradesRestored,
            BackupPath = backupPath,
            TargetPlayerNames = targetPlayerList
        };
    }

    public static ResetUnscoredResult ResetUnscoredPlayedInPlace(
        string dbPath,
        string scoresDbPath,
        string backupsDir,
        int backupRetentionCount,
        IReadOnlyCollection<string>? playerNamesOverride = null,
        bool dryRun = false,
        bool skipOsuRunningCheck = false,
        Func<int, bool>? confirmCallback = null)
    {
        if (!dryRun && !skipOsuRunningCheck && IsOsuRunning())
        {
            throw new InvalidOperationException(Loc.T(
                "osu! is currently running! osu! overwrites osu!.db on exit, so please close osu! before modifying osu!.db.",
                "osu! が起動中です！osu! 終了時に osu!.db が上書きされてしまうため、先に osu! を終了してから実行してください。"));
        }

        if (!File.Exists(scoresDbPath))
        {
            throw new FileNotFoundException(Loc.T(
                $"scores.db was not found at: {scoresDbPath}",
                $"scores.db が見つかりませんでした: {scoresDbPath}"));
        }

        Console.WriteLine(Loc.T(
            "[1/4] Scanning and verifying osu!.db integrity...",
            "[1/4] osu!.db をスキャンし整合性を検証しています..."));
        var scan = ScanOsuDb(dbPath);
        Console.WriteLine(Loc.T(
            $"      osu!.db version: {scan.Version}, player: {(string.IsNullOrWhiteSpace(scan.PlayerName) ? "(none)" : scan.PlayerName)}, beatmaps: {scan.Records.Count:N0} (integrity verified OK)",
            $"      osu!.db バージョン: {scan.Version}, プレイヤー: {(string.IsNullOrWhiteSpace(scan.PlayerName) ? "(未設定)" : scan.PlayerName)}, 登録譜面数: {scan.Records.Count:N0} (整合性チェック OK)"));

        var (targetPlayers, targetPlayerList) = ResolveTargetPlayers(scan, playerNamesOverride);

        Console.WriteLine(Loc.T(
            $"[2/4] Scanning scores.db for player(s): {string.Join(", ", targetPlayerList)}...",
            $"[2/4] scores.db をスキャンしています（対象プレイヤー: {string.Join(", ", targetPlayerList)}）..."));
        var scoresScan = ScoresDbService.ScanScoresDb(scoresDbPath, targetPlayers);
        Console.WriteLine(Loc.T(
            $"      scores.db version: {scoresScan.Version}, matched scores: {scoresScan.MatchedScores:N0} ({scoresScan.SummariesByMd5.Count:N0} beatmaps)",
            $"      scores.db バージョン: {scoresScan.Version}, 本人スコア: {scoresScan.MatchedScores:N0} ({scoresScan.SummariesByMd5.Count:N0} 譜面)"));

        int totalPlayed = 0;
        var toReset = new List<DbBeatmapRecord>();
        int lastPlayedToClear = 0;

        foreach (var r in scan.Records)
        {
            if (r.IsUnplayed)
            {
                continue;
            }

            totalPlayed++;

            // Keep orange if the beatmap has any passing grade in osu!.db OR any local score by this player in scores.db
            if (r.HasAnyPassingGrade())
            {
                continue;
            }

            if (!string.IsNullOrEmpty(r.Md5Hash) && scoresScan.SummariesByMd5.ContainsKey(r.Md5Hash))
            {
                continue;
            }

            toReset.Add(r);
            if (r.LastPlayedTicks != 0)
            {
                lastPlayedToClear++;
            }
        }

        Console.WriteLine(Loc.T(
            $"      Played (orange) beatmaps: {totalPlayed:N0} | Without local score or grade (reset candidates): {toReset.Count:N0}",
            $"      プレイ済み（オレンジ）譜面数: {totalPlayed:N0} 件 | スコア・ランク記録なし（ピンクに戻す対象）: {toReset.Count:N0} 件"));

        if (toReset.Count == 0)
        {
            Console.WriteLine(Loc.T(
                "      No played (orange) beatmaps without scores or grades were found!",
                "      スコア・ランク記録がないのにオレンジ表示になっている譜面は見つかりませんでした！"));
            return new ResetUnscoredResult
            {
                TotalDbRecords = scan.Records.Count,
                TotalPlayedRecords = totalPlayed,
                MatchedPlayerScores = scoresScan.MatchedScores,
                BeatmapsReset = 0,
                LastPlayedClearedCount = 0,
                BackupPath = null,
                TargetPlayerNames = targetPlayerList
            };
        }

        if (dryRun)
        {
            Console.WriteLine(Loc.T(
                $"      [Dry Run] Would reset {toReset.Count:N0} beatmap(s) back to unplayed (pink) in osu!.db. No files were modified.",
                $"      [Dry Run] osu!.db 内の {toReset.Count:N0} 件を未プレイ（ピンク）に戻す予定です（ファイルは変更していません）。"));
            return new ResetUnscoredResult
            {
                TotalDbRecords = scan.Records.Count,
                TotalPlayedRecords = totalPlayed,
                MatchedPlayerScores = scoresScan.MatchedScores,
                BeatmapsReset = toReset.Count,
                LastPlayedClearedCount = lastPlayedToClear,
                BackupPath = null,
                TargetPlayerNames = targetPlayerList
            };
        }

        if (confirmCallback is not null && !confirmCallback(toReset.Count))
        {
            Console.WriteLine(Loc.T(
                "      Reset cancelled by user. No files were modified.",
                "      リセットをキャンセルしました（ファイルは変更していません）。"));
            return new ResetUnscoredResult
            {
                TotalDbRecords = scan.Records.Count,
                TotalPlayedRecords = totalPlayed,
                MatchedPlayerScores = scoresScan.MatchedScores,
                BeatmapsReset = 0,
                LastPlayedClearedCount = 0,
                BackupPath = null,
                TargetPlayerNames = targetPlayerList
            };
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
            $"[4/4] Resetting {toReset.Count:N0} unscored beatmap(s) to unplayed (pink) in-place in osu!.db...",
            $"[4/4] osu!.db 内の {toReset.Count:N0} 件を未プレイ（ピンク）状態に戻しています..."));
        using (var fs = new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 65536))
        using (var bw = new BinaryWriter(fs))
        {
            foreach (var r in toReset)
            {
                fs.Position = r.IsUnplayedOffset;
                bw.Write(true);

                if (r.LastPlayedTicks != 0)
                {
                    fs.Position = r.LastPlayedOffset;
                    bw.Write(0L);
                }
            }

            bw.Flush();
        }

        long afterLen = new FileInfo(dbPath).Length;
        if (originalLen != afterLen)
        {
            throw new IOException($"Unexpected osu!.db file size change after patching ({originalLen} -> {afterLen} bytes).");
        }

        Console.WriteLine(Loc.T(
            $"      Successfully reset {toReset.Count:N0} beatmap(s) to unplayed in-place (size verified: {afterLen:N0} bytes).",
            $"      osu!.db のリセットが完了しました（{toReset.Count:N0} 件 / ファイルサイズ検証 OK: {afterLen:N0} バイト）。"));

        return new ResetUnscoredResult
        {
            TotalDbRecords = scan.Records.Count,
            TotalPlayedRecords = totalPlayed,
            MatchedPlayerScores = scoresScan.MatchedScores,
            BeatmapsReset = toReset.Count,
            LastPlayedClearedCount = lastPlayedToClear,
            BackupPath = backupPath,
            TargetPlayerNames = targetPlayerList
        };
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
