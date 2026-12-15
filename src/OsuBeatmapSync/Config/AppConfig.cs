using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OsuBeatmapSync.Utils;

namespace OsuBeatmapSync.Config;

public sealed class AppConfig
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    [JsonPropertyName("language")]
    public string Language { get; set; } = "auto";

    [JsonPropertyName("osuDirectory")]
    public string OsuDirectory { get; set; } = "";

    [JsonPropertyName("songsDirectory")]
    public string SongsDirectory { get; set; } = "";

    [JsonPropertyName("osuDbPath")]
    public string OsuDbPath { get; set; } = "";

    [JsonPropertyName("clientId")]
    public string ClientId { get; set; } = "";

    [JsonPropertyName("clientSecret")]
    public string ClientSecret { get; set; } = "";

    [JsonPropertyName("modes")]
    public List<string> Modes { get; set; } = new() { "osu" };

    [JsonPropertyName("statuses")]
    public List<string> Statuses { get; set; } = new() { "ranked", "approved", "loved" };

    [JsonPropertyName("noVideo")]
    public bool NoVideo { get; set; } = true;

    [JsonPropertyName("maxConcurrency")]
    public int MaxConcurrency { get; set; } = 3;

    [JsonPropertyName("backupRetentionCount")]
    public int BackupRetentionCount { get; set; } = 5;

    [JsonPropertyName("updateDiskTimestamps")]
    public bool UpdateDiskTimestamps { get; set; } = true;

    [JsonPropertyName("removeExistingFolderOnRepair")]
    public bool RemoveExistingFolderOnRepair { get; set; } = false;

    public static AppConfig Load(string configPath)
    {
        AppConfig config;
        if (File.Exists(configPath))
        {
            var json = File.ReadAllText(configPath, Encoding.UTF8);
            config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
        }
        else
        {
            config = new AppConfig();
        }

        // Allow environment variable overrides for credentials
        var envClientId = Environment.GetEnvironmentVariable("OSU_CLIENT_ID");
        if (!string.IsNullOrWhiteSpace(envClientId))
        {
            config.ClientId = envClientId.Trim();
        }

        var envClientSecret = Environment.GetEnvironmentVariable("OSU_CLIENT_SECRET");
        if (!string.IsNullOrWhiteSpace(envClientSecret))
        {
            config.ClientSecret = envClientSecret.Trim();
        }

        config.Normalize();
        return config;
    }

    public void Save(string configPath)
    {
        Normalize();
        var dir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(configPath, json + Environment.NewLine, new UTF8Encoding(false));
    }

    public void Normalize()
    {
        Language = Loc.NormalizeLanguageSetting(Language);
        OsuDirectory = (OsuDirectory ?? "").Trim();
        SongsDirectory = (SongsDirectory ?? "").Trim();
        OsuDbPath = (OsuDbPath ?? "").Trim();
        ClientId = (ClientId ?? "").Trim();
        ClientSecret = (ClientSecret ?? "").Trim();

        MaxConcurrency = Math.Clamp(MaxConcurrency, 1, 4);
        BackupRetentionCount = Math.Clamp(BackupRetentionCount, 1, 50);

        if (Modes is null || Modes.Count == 0)
        {
            Modes = new List<string> { "osu" };
        }
        else
        {
            Modes = Modes
                .Select(NormalizeModeName)
                .Where(m => m is not null)
                .Select(m => m!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (Modes.Count == 0)
            {
                Modes.Add("osu");
            }
        }

        if (Statuses is null || Statuses.Count == 0)
        {
            Statuses = new List<string> { "ranked", "approved", "loved" };
        }
        else
        {
            Statuses = Statuses
                .Select(s => (s ?? "").Trim().ToLowerInvariant())
                .Where(s => s is "ranked" or "approved" or "loved")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (Statuses.Count == 0)
            {
                Statuses = new List<string> { "ranked", "approved", "loved" };
            }
        }
    }

    public static string? NormalizeModeName(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            return null;
        }

        return mode.Trim().ToLowerInvariant() switch
        {
            "0" or "osu" or "std" or "standard" or "osu!standard" => "osu",
            "1" or "taiko" or "osu!taiko" => "taiko",
            "2" or "fruits" or "catch" or "ctb" or "osu!catch" => "fruits",
            "3" or "mania" or "osu!mania" => "mania",
            _ => null
        };
    }

    public HashSet<int> GetTargetModeInts()
    {
        var set = new HashSet<int>();
        foreach (var mode in Modes)
        {
            switch (NormalizeModeName(mode))
            {
                case "osu": set.Add(0); break;
                case "taiko": set.Add(1); break;
                case "fruits": set.Add(2); break;
                case "mania": set.Add(3); break;
            }
        }

        if (set.Count == 0)
        {
            set.Add(0);
        }

        return set;
    }

    public HashSet<string> GetTargetStatuses()
    {
        return new HashSet<string>(Statuses, StringComparer.OrdinalIgnoreCase);
    }

    public string ResolveOsuDbPath()
    {
        if (!string.IsNullOrWhiteSpace(OsuDbPath))
        {
            return OsuDbPath;
        }

        return string.IsNullOrWhiteSpace(OsuDirectory)
            ? ""
            : Path.Combine(OsuDirectory, "osu!.db");
    }

    public string ResolveScoresDbPath()
    {
        if (!string.IsNullOrWhiteSpace(OsuDbPath))
        {
            var dir = Path.GetDirectoryName(OsuDbPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                return Path.Combine(dir, "scores.db");
            }
        }

        return string.IsNullOrWhiteSpace(OsuDirectory)
            ? ""
            : Path.Combine(OsuDirectory, "scores.db");
    }

    public string ResolveSongsDirectory()
    {
        if (!string.IsNullOrWhiteSpace(SongsDirectory))
        {
            return SongsDirectory;
        }

        if (string.IsNullOrWhiteSpace(OsuDirectory))
        {
            return "";
        }

        var fromCfg = OsuPathDetector.ReadBeatmapDirectoryFromCfg(OsuDirectory);
        if (!string.IsNullOrWhiteSpace(fromCfg))
        {
            return fromCfg;
        }

        return Path.Combine(OsuDirectory, "Songs");
    }

    public bool HasValidCredentials()
    {
        return !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);
    }

    public bool HasValidOsuPaths(out string errorMessage)
    {
        var dbPath = ResolveOsuDbPath();
        var songsDir = ResolveSongsDirectory();

        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
        {
            var disp = string.IsNullOrWhiteSpace(dbPath) ? Loc.T("(not configured)", "(未設定)") : dbPath;
            errorMessage = Loc.T(
                $"osu!.db was not found at: {disp}",
                $"osu!.db が見つかりませんでした: {disp}");
            return false;
        }

        if (string.IsNullOrWhiteSpace(songsDir) || !Directory.Exists(songsDir))
        {
            var disp = string.IsNullOrWhiteSpace(songsDir) ? Loc.T("(not configured)", "(未設定)") : songsDir;
            errorMessage = Loc.T(
                $"Songs directory was not found at: {disp}",
                $"Songs フォルダが見つかりませんでした: {disp}");
            return false;
        }

        errorMessage = "";
        return true;
    }
}
