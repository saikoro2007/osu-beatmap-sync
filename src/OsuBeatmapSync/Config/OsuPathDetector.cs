using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace OsuBeatmapSync.Config;

public sealed record DetectedOsuInstall(
    string DirectoryPath,
    string DbPath,
    long DbSizeBytes,
    DateTime DbLastWriteTimeLocal);

public static class OsuPathDetector
{
    public static string? DetectOsuDirectory()
    {
        return DetectAllOsuDirectories().FirstOrDefault()?.DirectoryPath;
    }

    public static List<DetectedOsuInstall> DetectAllOsuDirectories()
    {
        var candidateDirs = new List<string>();

        // 1. Windows Registry (osu! URL handler)
        if (OperatingSystem.IsWindows())
        {
            var fromRegistry = TryDetectFromWindowsRegistry();
            if (!string.IsNullOrWhiteSpace(fromRegistry))
            {
                candidateDirs.Add(fromRegistry);
            }
        }

        // 2. Common installation locations
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            candidateDirs.Add(Path.Combine(localAppData, "osu!"));
        }

        if (OperatingSystem.IsWindows())
        {
            candidateDirs.Add(@"C:\osu!");
            candidateDirs.Add(@"C:\Program Files (x86)\osu!");
            candidateDirs.Add(@"C:\Program Files\osu!");
            candidateDirs.Add(@"D:\osu!");
            candidateDirs.Add(@"D:\Program Files (x86)\osu!");
            candidateDirs.Add(@"D:\Program Files\osu!");
            candidateDirs.Add(@"E:\osu!");
            candidateDirs.Add(@"E:\Program Files (x86)\osu!");
        }

        return InspectAndRankCandidates(candidateDirs);
    }

    public static List<DetectedOsuInstall> InspectAndRankCandidates(IEnumerable<string> candidateDirectories)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found = new List<DetectedOsuInstall>();

        foreach (var rawDir in candidateDirectories)
        {
            if (string.IsNullOrWhiteSpace(rawDir)) continue;

            string fullDir;
            try
            {
                fullDir = Path.GetFullPath(rawDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                continue;
            }

            if (!seen.Add(fullDir) || !IsValidOsuDirectory(fullDir))
            {
                continue;
            }

            try
            {
                var dbPath = Path.Combine(fullDir, "osu!.db");
                var fi = new FileInfo(dbPath);
                found.Add(new DetectedOsuInstall(fullDir, dbPath, fi.Length, fi.LastWriteTime));
            }
            catch
            {
                // Skip unreadable paths
            }
        }

        // Prefer the active osu! installation: largest osu!.db first (avoids picking empty/stale 27-byte leftovers),
        // then most recently updated.
        return found
            .OrderByDescending(c => c.DbSizeBytes)
            .ThenByDescending(c => c.DbLastWriteTimeLocal)
            .ToList();
    }

    public static bool IsValidOsuDirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return false;
        }

        return File.Exists(Path.Combine(dir, "osu!.db"));
    }

    public static string? ReadBeatmapDirectoryFromCfg(string osuDirectory)
    {
        if (string.IsNullOrWhiteSpace(osuDirectory) || !Directory.Exists(osuDirectory))
        {
            return null;
        }

        try
        {
            var candidates = new List<string>();
            var userCfg = Path.Combine(osuDirectory, $"osu!.{Environment.UserName}.cfg");
            if (File.Exists(userCfg))
            {
                candidates.Add(userCfg);
            }

            foreach (var file in Directory.GetFiles(osuDirectory, "osu!.*.cfg"))
            {
                if (!candidates.Contains(file, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(file);
                }
            }

            foreach (var cfgPath in candidates)
            {
                foreach (var rawLine in File.ReadLines(cfgPath, Encoding.UTF8))
                {
                    var line = rawLine.Trim();
                    if (line.StartsWith("BeatmapDirectory", StringComparison.OrdinalIgnoreCase))
                    {
                        var eqIdx = line.IndexOf('=');
                        if (eqIdx > 0)
                        {
                            var value = line[(eqIdx + 1)..].Trim();
                            if (!string.IsNullOrWhiteSpace(value))
                            {
                                var resolved = Path.IsPathRooted(value)
                                    ? value
                                    : Path.GetFullPath(Path.Combine(osuDirectory, value));
                                if (Directory.Exists(resolved))
                                {
                                    return resolved;
                                }
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore unreadable config files and fall back to default Songs path.
        }

        return null;
    }

    private static string? TryDetectFromWindowsRegistry()
    {
        string[] registryKeys =
        {
            @"HKCU\Software\Classes\osu!\shell\open\command",
            @"HKCR\osu!\shell\open\command"
        };

        foreach (var key in registryKeys)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "reg.exe",
                    Arguments = $"query \"{key}\" /ve",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var proc = Process.Start(psi);
                if (proc is null)
                {
                    continue;
                }

                var output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(3000);

                var match = Regex.Match(output, @"""([^""]+osu!\.exe)""", RegexOptions.IgnoreCase);
                if (!match.Success)
                {
                    match = Regex.Match(output, @"([A-Za-z]:\\[^\r\n]+?osu!\.exe)", RegexOptions.IgnoreCase);
                }

                if (match.Success)
                {
                    var exePath = match.Groups[1].Value.Trim();
                    var dir = Path.GetDirectoryName(exePath);
                    if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                    {
                        return dir;
                    }
                }
            }
            catch
            {
                // Ignore registry query failures.
            }
        }

        return null;
    }
}
