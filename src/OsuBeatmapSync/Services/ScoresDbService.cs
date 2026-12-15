namespace OsuBeatmapSync.Services;

public sealed class BeatmapScoreSummary
{
    public string BeatmapMd5 { get; init; } = "";
    public int MatchedScoreCount { get; set; }
    public long LatestTimestampTicks { get; set; }
    public byte GradeStd { get; set; } = ScoresDbService.GradeN;
    public byte GradeTaiko { get; set; } = ScoresDbService.GradeN;
    public byte GradeCtb { get; set; } = ScoresDbService.GradeN;
    public byte GradeMania { get; set; } = ScoresDbService.GradeN;

    public byte GetBestGradeForMode(int mode) => mode switch
    {
        0 => GradeStd,
        1 => GradeTaiko,
        2 => GradeCtb,
        3 => GradeMania,
        _ => ScoresDbService.GradeN
    };

    public void RecordScore(byte mode, long timestampTicks, byte grade)
    {
        MatchedScoreCount++;
        if (timestampTicks > LatestTimestampTicks)
        {
            LatestTimestampTicks = timestampTicks;
        }

        switch (mode)
        {
            case 0:
                if (ScoresDbService.IsBetterGrade(grade, GradeStd)) GradeStd = grade;
                break;
            case 1:
                if (ScoresDbService.IsBetterGrade(grade, GradeTaiko)) GradeTaiko = grade;
                break;
            case 2:
                if (ScoresDbService.IsBetterGrade(grade, GradeCtb)) GradeCtb = grade;
                break;
            case 3:
                if (ScoresDbService.IsBetterGrade(grade, GradeMania)) GradeMania = grade;
                break;
        }
    }
}

public sealed class ScoresDbScanResult
{
    public int Version { get; init; }
    public int TotalBeatmaps { get; init; }
    public int TotalScores { get; init; }
    public int MatchedScores { get; init; }
    public int SkippedOtherPlayerScores { get; init; }
    public int SkippedAutomodScores { get; init; }
    public Dictionary<string, BeatmapScoreSummary> SummariesByMd5 { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> ScoreCountsByPlayer { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public static class ScoresDbService
{
    // osu!stable Ranks enum byte values stored in osu!.db
    public const byte GradeXH = 0; // Silver SS (HD/FL/FI)
    public const byte GradeSH = 1; // Silver S  (HD/FL/FI)
    public const byte GradeX  = 2; // Gold SS
    public const byte GradeS  = 3; // Gold S
    public const byte GradeA  = 4;
    public const byte GradeB  = 5;
    public const byte GradeC  = 6;
    public const byte GradeD  = 7;
    public const byte GradeF  = 8; // Fail
    public const byte GradeN  = 9; // Unplayed / None

    // osu!stable Mod bit flags
    public const int ModHidden         = 1 << 3;   // 8
    public const int ModRelax          = 1 << 7;   // 128
    public const int ModFlashlight     = 1 << 10;  // 1024
    public const int ModAutoplay       = 1 << 11;  // 2048
    public const int ModAutopilot      = 1 << 13;  // 8192
    public const int ModFadeIn         = 1 << 20;  // 1048576
    public const int ModCinema         = 1 << 22;  // 4194304
    public const int ModTargetPractice = 1 << 23;  // 8388608
    public const int ModScoreV2        = 1 << 29;  // 536870912

    private const int OnlineScoreId64Version = 20140721;
    private const int OnlineScoreId32Version = 20121008;

    public static bool IsAutomod(int mods)
    {
        return (mods & (ModAutoplay | ModCinema)) != 0;
    }

    public static bool IsUnrankedGradeMod(int mods)
    {
        return (mods & (ModAutoplay | ModCinema | ModRelax | ModAutopilot)) != 0;
    }

    public static int GetGradePriority(byte grade) => grade switch
    {
        GradeXH => 0,
        GradeX  => 1,
        GradeSH => 2,
        GradeS  => 3,
        GradeA  => 4,
        GradeB  => 5,
        GradeC  => 6,
        GradeD  => 7,
        _       => 9
    };

    public static bool IsBetterGrade(byte candidate, byte current)
    {
        int candidatePriority = GetGradePriority(candidate);
        if (candidatePriority >= 9)
        {
            return false;
        }

        return candidatePriority < GetGradePriority(current);
    }

    public static string FormatGrade(byte grade) => grade switch
    {
        GradeXH => "SSH",
        GradeSH => "SH",
        GradeX  => "SS",
        GradeS  => "S",
        GradeA  => "A",
        GradeB  => "B",
        GradeC  => "C",
        GradeD  => "D",
        GradeF  => "F",
        _       => "None"
    };

    public static byte CalculateGrade(
        byte mode,
        ushort count300,
        ushort count100,
        ushort count50,
        ushort countGeki,
        ushort countKatu,
        ushort countMiss,
        int mods)
    {
        if (IsUnrankedGradeMod(mods))
        {
            return GradeN;
        }

        bool isSilver = mode == 3
            ? (mods & (ModHidden | ModFlashlight | ModFadeIn)) != 0
            : (mods & (ModHidden | ModFlashlight)) != 0;

        switch (mode)
        {
            case 0: // osu!standard
            {
                int total = count300 + count100 + count50 + countMiss;
                if (total <= 0) return GradeN;

                if (count100 == 0 && count50 == 0 && countMiss == 0)
                {
                    return isSilver ? GradeXH : GradeX;
                }

                double ratio300 = (double)count300 / total;
                double ratio50 = (double)count50 / total;

                if (ratio300 > 0.9 && ratio50 <= 0.01 && countMiss == 0)
                {
                    return isSilver ? GradeSH : GradeS;
                }

                if ((ratio300 > 0.8 && countMiss == 0) || ratio300 > 0.9)
                {
                    return GradeA;
                }

                if ((ratio300 > 0.7 && countMiss == 0) || ratio300 > 0.8)
                {
                    return GradeB;
                }

                if (ratio300 > 0.6)
                {
                    return GradeC;
                }

                return GradeD;
            }

            case 1: // osu!taiko
            {
                int total = count300 + count100 + count50 + countMiss;
                if (total <= 0) return GradeN;

                if (count100 == 0 && count50 == 0 && countMiss == 0)
                {
                    return isSilver ? GradeXH : GradeX;
                }

                double ratio300 = (double)count300 / total;

                if (ratio300 > 0.9 && countMiss == 0)
                {
                    return isSilver ? GradeSH : GradeS;
                }

                if ((ratio300 > 0.8 && countMiss == 0) || ratio300 > 0.9)
                {
                    return GradeA;
                }

                if ((ratio300 > 0.7 && countMiss == 0) || ratio300 > 0.8)
                {
                    return GradeB;
                }

                if (ratio300 > 0.6)
                {
                    return GradeC;
                }

                return GradeD;
            }

            case 2: // osu!catch
            {
                int caught = count300 + count100 + count50;
                int total = caught + countKatu + countMiss;
                if (total <= 0) return GradeN;

                if (countKatu == 0 && countMiss == 0)
                {
                    return isSilver ? GradeXH : GradeX;
                }

                double accuracy = (double)caught / total;
                if (accuracy > 0.98) return isSilver ? GradeSH : GradeS;
                if (accuracy > 0.94) return GradeA;
                if (accuracy > 0.90) return GradeB;
                if (accuracy > 0.85) return GradeC;
                return GradeD;
            }

            case 3: // osu!mania
            {
                int total = countGeki + count300 + countKatu + count100 + count50 + countMiss;
                if (total <= 0) return GradeN;

                bool isScoreV2 = (mods & ModScoreV2) != 0;
                bool isSs = isScoreV2
                    ? (count300 == 0 && countKatu == 0 && count100 == 0 && count50 == 0 && countMiss == 0)
                    : (countKatu == 0 && count100 == 0 && count50 == 0 && countMiss == 0);

                if (isSs)
                {
                    return isSilver ? GradeXH : GradeX;
                }

                double accuracy = isScoreV2
                    ? (305.0 * countGeki + 300.0 * count300 + 200.0 * countKatu + 100.0 * count100 + 50.0 * count50) / (305.0 * total)
                    : (300.0 * (countGeki + count300) + 200.0 * countKatu + 100.0 * count100 + 50.0 * count50) / (300.0 * total);

                if (accuracy > 0.95) return isSilver ? GradeSH : GradeS;
                if (accuracy > 0.90) return GradeA;
                if (accuracy > 0.80) return GradeB;
                if (accuracy > 0.70) return GradeC;
                return GradeD;
            }

            default:
                return GradeN;
        }
    }

    public static ScoresDbScanResult ScanScoresDb(string scoresDbPath, IReadOnlySet<string>? allowedPlayerNames = null)
    {
        if (!File.Exists(scoresDbPath))
        {
            throw new FileNotFoundException($"scores.db not found at: {scoresDbPath}");
        }

        // Standard osu!stable scores.db writes Int64 OnlineScoreId for every score when dbVersion >= 20140721.
        // Some older/mixed databases gate OnlineScoreId width by each score's own ScoreVersion.
        // Try standard format first; fall back to scoreVersion-gated width if integrity check fails.
        Exception? primaryError = null;
        try
        {
            return ScanScoresDbInternal(scoresDbPath, allowedPlayerNames, useScoreVersionForOnlineId: false);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            primaryError = ex;
        }

        try
        {
            return ScanScoresDbInternal(scoresDbPath, allowedPlayerNames, useScoreVersionForOnlineId: true);
        }
        catch (Exception fallbackError) when (fallbackError is InvalidDataException or EndOfStreamException)
        {
            throw new InvalidDataException(
                $"scores.db integrity check failed: {primaryError.Message} (fallback parser: {fallbackError.Message})",
                primaryError);
        }
    }

    private static ScoresDbScanResult ScanScoresDbInternal(
        string scoresDbPath,
        IReadOnlySet<string>? allowedPlayerNames,
        bool useScoreVersionForOnlineId)
    {
        HashSet<string>? normalizedPlayers = null;
        if (allowedPlayerNames is not null)
        {
            normalizedPlayers = new HashSet<string>(
                allowedPlayerNames.Select(p => p.Trim()).Where(p => !string.IsNullOrEmpty(p)),
                StringComparer.OrdinalIgnoreCase);
        }

        var summaries = new Dictionary<string, BeatmapScoreSummary>(StringComparer.OrdinalIgnoreCase);
        var playerCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        int totalScores = 0;
        int matchedScores = 0;
        int skippedOtherPlayer = 0;
        int skippedAutomod = 0;

        using var fs = new FileStream(scoresDbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);
        using var br = new BinaryReader(fs);

        int version = br.ReadInt32();
        int beatmapCount = br.ReadInt32();

        if (beatmapCount < 0 || beatmapCount > 5_000_000)
        {
            throw new InvalidDataException($"Unexpected beatmap count ({beatmapCount}) in scores.db.");
        }

        for (int b = 0; b < beatmapCount; b++)
        {
            string beatmapMd5 = OsuDbService.ReadOsuString(br);
            int scoreCount = br.ReadInt32();

            if (scoreCount < 0 || scoreCount > 1_000_000)
            {
                throw new InvalidDataException(
                    $"Unexpected score count ({scoreCount}) for beatmap index {b} in scores.db.");
            }

            for (int s = 0; s < scoreCount; s++)
            {
                byte mode = br.ReadByte();
                int scoreVersion = br.ReadInt32();
                string scoreMd5 = OsuDbService.ReadOsuString(br);
                string playerName = OsuDbService.ReadOsuString(br);
                OsuDbService.ReadOsuString(br); // ReplayMd5

                ushort count300 = br.ReadUInt16();
                ushort count100 = br.ReadUInt16();
                ushort count50 = br.ReadUInt16();
                ushort countGeki = br.ReadUInt16();
                ushort countKatu = br.ReadUInt16();
                ushort countMiss = br.ReadUInt16();

                br.ReadInt32();   // TotalScore
                br.ReadUInt16();  // MaxCombo
                br.ReadBoolean(); // PerfectCombo
                int mods = br.ReadInt32();

                OsuDbService.ReadOsuString(br); // LifeBarGraph (empty in scores.db)
                long timestampTicks = br.ReadInt64();

                int replayLength = br.ReadInt32();
                if (replayLength > 0)
                {
                    if (fs.Position + replayLength > fs.Length)
                    {
                        throw new InvalidDataException(
                            $"Invalid replay byte length ({replayLength}) at beatmap index {b}, score {s} in scores.db.");
                    }

                    fs.Position += replayLength;
                }
                else if (replayLength < -1)
                {
                    throw new InvalidDataException(
                        $"Invalid negative replay byte length ({replayLength}) at beatmap index {b}, score {s} in scores.db.");
                }

                int effectiveVersion = useScoreVersionForOnlineId ? scoreVersion : version;
                if (effectiveVersion >= OnlineScoreId64Version)
                {
                    br.ReadInt64(); // OnlineScoreId (Int64)
                }
                else if (effectiveVersion >= OnlineScoreId32Version)
                {
                    br.ReadInt32(); // OnlineScoreId (Int32)
                }

                if ((mods & ModTargetPractice) != 0)
                {
                    br.ReadDouble(); // AdditionalModInfo for Target Practice
                }

                totalScores++;

                if (IsAutomod(mods))
                {
                    skippedAutomod++;
                    continue;
                }

                var trimmedPlayer = playerName.Trim();
                if (!string.IsNullOrEmpty(trimmedPlayer))
                {
                    playerCounts[trimmedPlayer] = playerCounts.TryGetValue(trimmedPlayer, out var c) ? c + 1 : 1;
                }

                if (normalizedPlayers is not null)
                {
                    if (string.IsNullOrEmpty(trimmedPlayer) || !normalizedPlayers.Contains(trimmedPlayer))
                    {
                        skippedOtherPlayer++;
                        continue;
                    }
                }

                string effectiveMd5 = !string.IsNullOrEmpty(beatmapMd5) ? beatmapMd5 : scoreMd5;
                if (string.IsNullOrEmpty(effectiveMd5))
                {
                    continue;
                }

                matchedScores++;

                byte grade = CalculateGrade(mode, count300, count100, count50, countGeki, countKatu, countMiss, mods);

                if (!summaries.TryGetValue(effectiveMd5, out var summary))
                {
                    summary = new BeatmapScoreSummary { BeatmapMd5 = effectiveMd5 };
                    summaries[effectiveMd5] = summary;
                }

                summary.RecordScore(mode, timestampTicks, grade);
            }
        }

        long trailingBytes = fs.Length - fs.Position;
        if (trailingBytes != 0)
        {
            throw new InvalidDataException(
                $"scores.db integrity check failed for version {version}: expected EOF after {beatmapCount} beatmaps, " +
                $"but found {trailingBytes} trailing bytes.");
        }

        return new ScoresDbScanResult
        {
            Version = version,
            TotalBeatmaps = beatmapCount,
            TotalScores = totalScores,
            MatchedScores = matchedScores,
            SkippedOtherPlayerScores = skippedOtherPlayer,
            SkippedAutomodScores = skippedAutomod,
            SummariesByMd5 = summaries,
            ScoreCountsByPlayer = playerCounts
        };
    }
}
