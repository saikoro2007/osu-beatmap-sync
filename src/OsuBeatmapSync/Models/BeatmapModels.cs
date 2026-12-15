using System.Globalization;
using System.Text.Json.Serialization;

namespace OsuBeatmapSync.Models;

public sealed class BeatmapDiffEntry
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("mode_int")]
    public int ModeInt { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = "";

    [JsonPropertyName("checksum")]
    public string Checksum { get; set; } = "";

    [JsonPropertyName("version")]
    public string Version { get; set; } = "";
}

public sealed class BeatmapSetEntry
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("artist")]
    public string Artist { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("creator")]
    public string Creator { get; set; } = "";

    [JsonPropertyName("status")]
    public string Status { get; set; } = "";

    [JsonPropertyName("ranked_date")]
    public string RankedDate { get; set; } = "";

    [JsonPropertyName("last_updated")]
    public string LastUpdated { get; set; } = "";

    [JsonPropertyName("video")]
    public bool Video { get; set; }

    [JsonPropertyName("nsfw")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Nsfw { get; set; }

    [JsonPropertyName("availability_restricted")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AvailabilityRestricted { get; set; }

    [JsonPropertyName("modes")]
    public List<int> Modes { get; set; } = new();

    [JsonPropertyName("beatmap_ids")]
    public List<int> BeatmapIds { get; set; } = new();

    [JsonPropertyName("beatmaps")]
    public List<BeatmapDiffEntry> Beatmaps { get; set; } = new();

    public DateTime GetRankedUtc()
    {
        if (!string.IsNullOrWhiteSpace(RankedDate) &&
            DateTimeOffset.TryParse(
                RankedDate,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var dto))
        {
            return dto.UtcDateTime;
        }

        return new DateTime(2007, 10, 1, 0, 0, 0, DateTimeKind.Utc);
    }

    public DateTime GetLastUpdatedUtc()
    {
        if (!string.IsNullOrWhiteSpace(LastUpdated) &&
            DateTimeOffset.TryParse(
                LastUpdated,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var dto))
        {
            return dto.UtcDateTime;
        }

        return DateTime.MinValue;
    }

    public bool MatchesFilter(HashSet<int> targetModes, HashSet<string> targetStatuses)
    {
        if (!targetStatuses.Contains(Status))
        {
            return false;
        }

        if (Beatmaps is { Count: > 0 })
        {
            return Beatmaps.Any(b =>
                targetModes.Contains(b.ModeInt) &&
                (string.IsNullOrEmpty(b.Status) || targetStatuses.Contains(b.Status)));
        }

        return Modes is { Count: > 0 } && Modes.Any(targetModes.Contains);
    }

    public IEnumerable<BeatmapDiffEntry> GetTargetDiffs(HashSet<int>? targetModes, HashSet<string>? targetStatuses)
    {
        if (Beatmaps is null)
        {
            yield break;
        }

        foreach (var diff in Beatmaps)
        {
            if (targetModes is not null && !targetModes.Contains(diff.ModeInt))
            {
                continue;
            }

            if (targetStatuses is not null)
            {
                var effectiveStatus = string.IsNullOrEmpty(diff.Status) ? Status : diff.Status;
                if (!targetStatuses.Contains(effectiveStatus))
                {
                    continue;
                }
            }
            else
            {
                if (!string.Equals(diff.Status, "ranked", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(diff.Status, "approved", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(diff.Status, "loved", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            yield return diff;
        }
    }

    public bool HasMetadataOrChecksumChanges(BeatmapSetEntry? previous)
    {
        if (previous is null)
        {
            return true;
        }

        if (!string.Equals(Status, previous.Status, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(RankedDate, previous.RankedDate, StringComparison.Ordinal) ||
            (!string.IsNullOrEmpty(LastUpdated) && !string.Equals(LastUpdated, previous.LastUpdated, StringComparison.Ordinal)))
        {
            return true;
        }

        if (previous.Beatmaps.Count != Beatmaps.Count)
        {
            return true;
        }

        var prevById = previous.Beatmaps.ToDictionary(b => b.Id);
        foreach (var diff in Beatmaps)
        {
            if (!prevById.TryGetValue(diff.Id, out var prevDiff))
            {
                return true;
            }

            if (prevDiff.ModeInt != diff.ModeInt ||
                !string.Equals(prevDiff.Status, diff.Status, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(prevDiff.Checksum, diff.Checksum, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(prevDiff.Version, diff.Version, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public IEnumerable<BeatmapDiffEntry> GetLeaderboardDiffs()
    {
        if (Beatmaps is null)
        {
            yield break;
        }

        foreach (var diff in Beatmaps)
        {
            if (string.Equals(diff.Status, "ranked", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(diff.Status, "approved", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(diff.Status, "loved", StringComparison.OrdinalIgnoreCase))
            {
                yield return diff;
            }
        }
    }
}

public sealed class FetchState
{
    [JsonPropertyName("full_fetch_completed")]
    public bool FullFetchCompleted { get; set; }

    [JsonPropertyName("cursor_string")]
    public string CursorString { get; set; } = "";

    [JsonPropertyName("page_count")]
    public int PageCount { get; set; }

    [JsonPropertyName("last_ranked_date")]
    public string LastRankedDate { get; set; } = "";

    [JsonPropertyName("updated_at_utc")]
    public string UpdatedAtUtc { get; set; } = "";

    [JsonPropertyName("last_updated_check_utc")]
    public string LastUpdatedCheckUtc { get; set; } = "";

    [JsonPropertyName("includes_nsfw")]
    public bool IncludesNsfw { get; set; }
}

public sealed class UnresolvableSetRecord
{
    [JsonPropertyName("reason")]
    public string Reason { get; set; } = "";

    [JsonPropertyName("checked_at_utc")]
    public string CheckedAtUtc { get; set; } = "";
}

public sealed class DbBeatmapRecord
{
    public int Index { get; init; }
    public int SetId { get; init; }
    public int DiffId { get; init; }
    public string Md5Hash { get; init; } = "";
    public byte RankedStatus { get; init; }
    public byte Mode { get; init; }
    public long LastModTicksOffset { get; init; }
    public long LastModTicks { get; init; }
    public long GradesOffset { get; init; }
    public byte GradeStd { get; init; } = 9;
    public byte GradeTaiko { get; init; } = 9;
    public byte GradeCtb { get; init; } = 9;
    public byte GradeMania { get; init; } = 9;
    public long IsUnplayedOffset { get; init; }
    public bool IsUnplayed { get; init; }
    public long LastPlayedOffset { get; init; }
    public long LastPlayedTicks { get; init; }
    public string FolderName { get; init; } = "";
    public string OsuFileName { get; init; } = "";
    public int ResolvedSetId { get; set; } = -1;

    public byte GetGradeForMode(int mode) => mode switch
    {
        0 => GradeStd,
        1 => GradeTaiko,
        2 => GradeCtb,
        3 => GradeMania,
        _ => 9
    };

    public bool HasAnyPassingGrade() =>
        GradeStd <= 7 || GradeTaiko <= 7 || GradeCtb <= 7 || GradeMania <= 7;
}

public sealed class UnplayedFixResult
{
    public int TotalDbRecords { get; init; }
    public int TotalScoresScanned { get; init; }
    public int MatchedPlayerScores { get; init; }
    public int SkippedOtherPlayerScores { get; init; }
    public int MatchedBeatmapHashes { get; init; }
    public int BeatmapsUpdated { get; init; }
    public int UnplayedFixedCount { get; init; }
    public int UnplayedFixedFromScoresDbCount { get; init; }
    public int UnplayedFixedFromExistingGradeCount { get; init; }
    public int LastPlayedUpdatedCount { get; init; }
    public int GradesRestoredCount { get; init; }
    public string? BackupPath { get; init; }
    public IReadOnlyList<string> TargetPlayerNames { get; init; } = Array.Empty<string>();
}

public sealed class ResetUnscoredResult
{
    public int TotalDbRecords { get; init; }
    public int TotalPlayedRecords { get; init; }
    public int MatchedPlayerScores { get; init; }
    public int BeatmapsReset { get; init; }
    public int LastPlayedClearedCount { get; init; }
    public string? BackupPath { get; init; }
    public IReadOnlyList<string> TargetPlayerNames { get; init; } = Array.Empty<string>();
}

public sealed class OsuDbScanResult
{
    public int Version { get; init; }
    public int FolderCount { get; init; }
    public string PlayerName { get; init; } = "";
    public long FileLength { get; init; }
    public List<DbBeatmapRecord> Records { get; init; } = new();
}

public sealed class OutdatedBeatmapSet
{
    public BeatmapSetEntry Set { get; init; } = null!;
    public int MatchedTargetDiffs { get; init; }
    public int TotalTargetDiffs { get; init; }
    public List<string> ExistingFolders { get; init; } = new();
    public List<DbBeatmapRecord> FolderDbRecords { get; init; } = new();
}

public sealed class LibraryAnalysisResult
{
    public int TotalCatalogSets { get; init; }
    public int TotalDbRecords { get; init; }
    public int OwnedSetsCount { get; init; }
    public int OutOfOrderCount { get; init; }
    public List<BeatmapSetEntry> MissingSets { get; init; } = new();
    public List<OutdatedBeatmapSet> OutdatedSets { get; init; } = new();
}
