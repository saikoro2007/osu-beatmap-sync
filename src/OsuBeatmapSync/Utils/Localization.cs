using System.Globalization;

namespace OsuBeatmapSync.Utils;

public static class Loc
{
    public static bool IsJapanese { get; private set; } = DetectSystemJapanese();

    public static bool DetectSystemJapanese()
    {
        return string.Equals(
            CultureInfo.CurrentUICulture.TwoLetterISOLanguageName,
            "ja",
            StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeLanguageSetting(string? setting)
    {
        return (setting ?? "").Trim().ToLowerInvariant() switch
        {
            "ja" or "jp" or "jpn" or "japanese" or "日本語" => "ja",
            "en" or "eng" or "english" => "en",
            _ => "auto"
        };
    }

    public static void ApplyLanguage(string? setting)
    {
        var normalized = NormalizeLanguageSetting(setting);
        IsJapanese = normalized switch
        {
            "ja" => true,
            "en" => false,
            _ => DetectSystemJapanese()
        };
    }

    public static string T(string en, string ja) => IsJapanese ? ja : en;
}
