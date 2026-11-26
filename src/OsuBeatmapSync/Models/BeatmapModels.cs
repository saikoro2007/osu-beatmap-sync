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

    [JsonPropertyName("video")]
    public bool Video { get; set; }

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
    public string FolderName { get; init; } = "";
    public string OsuFileName { get; init; } = "";
    public int ResolvedSetId { get; set; } = -1;
}

public sealed class OsuDbScanResult
{
    public int Version { get; init; }
    public int FolderCount { get; init; }
    public string PlayerName { get; init; } = "";
    public long FileLength { get; init; }
    public List<DbBeatmapRecord> Records { get; init; } = new();
}

public sealed class LibraryAnalysisResult
{
    public int TotalCatalogSets { get; init; }
    public int TotalDbRecords { get; init; }
    public int OwnedSetsCount { get; init; }
    public int OutOfOrderCount { get; init; }
    public List<BeatmapSetEntry> MissingSets { get; init; } = new();
}
