using System.Security.Cryptography;
using System.Text;

namespace OsuBeatmapSync.Utils;

public static class FileUtils
{
    public static string GetAppBaseDirectory()
    {
        return AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static string SanitizeFileName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "unknown";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (Array.IndexOf(invalid, c) >= 0 || c < 0x20)
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString().Trim().TrimEnd('.');
    }

    public static string BuildOszFileName(int setId, string artist, string title)
    {
        var baseName = SanitizeFileName($"{setId} {artist} - {title}");
        if (baseName.Length > 120)
        {
            baseName = baseName[..120].Trim().TrimEnd('.');
        }

        return baseName + ".osz";
    }

    public static bool IsValidOsz(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var fi = new FileInfo(path);
            if (fi.Length < 512)
            {
                return false;
            }

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> magic = stackalloc byte[4];
            if (fs.Read(magic) != 4)
            {
                return false;
            }

            // Standard ZIP local file header signature: PK\x03\x04
            return magic[0] == 0x50 && magic[1] == 0x4B && magic[2] == 0x03 && magic[3] == 0x04;
        }
        catch
        {
            return false;
        }
    }

    public static string ComputeMd5Hex(byte[] data)
    {
        var hash = MD5.HashData(data);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string ComputeMd5Hex(Stream stream)
    {
        var hash = MD5.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static void SafeDeleteFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch
        {
            // Ignore best-effort temp cleanup failures.
        }
    }
}
