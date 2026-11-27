using System.IO.Compression;
using System.Text;
using OsuBeatmapSync.Config;
using OsuBeatmapSync.Models;
using OsuBeatmapSync.Services;
using OsuBeatmapSync.Utils;

namespace OsuBeatmapSync.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    public static int Main()
    {
        Console.WriteLine("Running OsuBeatmapSync unit tests...\n");

        RunTest("AppConfig normalizes modes, statuses, and clamps limits", TestAppConfigNormalization);
        RunTest("CatalogService computes strictly monotonic timestamps", TestTargetTimestampsMonotonic);
        RunTest("BeatmapSetEntry filters modes and statuses accurately", TestModeAndStatusFiltering);
        RunTest("OsuPathDetector parses custom BeatmapDirectory from cfg", TestCfgBeatmapDirectoryParsing);
        RunTest("OsuDbService parses 20250107 & 20240101 & legacy 20180101 formats", TestOsuDbVersions);
        RunTest("OsuDbService aborts on trailing-byte integrity mismatch", TestOsuDbIntegrityCheck);
        RunTest("OsuDbService aligns in-place with backup, dry-run, and restore", TestOsuDbAlignBackupRestore);
        RunTest("LibraryAnalyzer resolves sets via SetId, DiffId, MD5, and folder prefix", TestLibraryAnalyzerResolution);
        RunTest("OszVerifierService verifies valid and mismatched .osz archives", TestOszVerification);
        RunTest("MirrorDownloader respects noVideo setting", TestMirrorUrls);
        RunTest("OsuPathDetector prefers larger active osu!.db over stale empty DB", TestOsuPathRanking);
        RunTest("Sync batch choice parser handles cancel, all, limits, and invalid inputs", TestSyncBatchChoiceParser);
        RunTest("Localization switches cleanly between English and Japanese", TestLocalization);

        Console.WriteLine($"\nTest Summary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void RunTest(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"  [PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"  [FAIL] {name}");
            Console.WriteLine($"         {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception("Assertion failed: " + message);
        }
    }

    private static void TestAppConfigNormalization()
    {
        var cfg = new AppConfig
        {
            Modes = new List<string> { "std", "TAIKO", "ctb", "invalid", "osu" },
            Statuses = new List<string> { "RANKED", "graveyard", "loved" },
            MaxConcurrency = 99,
            BackupRetentionCount = 0
        };
        cfg.Normalize();

        Assert(cfg.Modes.SequenceEqual(new[] { "osu", "taiko", "fruits" }), "Modes should be normalized and deduplicated.");
        Assert(cfg.Statuses.SequenceEqual(new[] { "ranked", "loved" }), "Statuses should only keep valid leaderboard statuses.");
        Assert(cfg.MaxConcurrency == 4, "MaxConcurrency should clamp to 4.");
        Assert(cfg.BackupRetentionCount == 1, "BackupRetentionCount should clamp to 1.");
    }

    private static void TestTargetTimestampsMonotonic()
    {
        var catalog = new List<BeatmapSetEntry>
        {
            new() { Id = 100, RankedDate = "2020-01-01T00:00:00Z" },
            new() { Id = 101, RankedDate = "2020-01-01T00:00:00Z" },
            new() { Id = 102, RankedDate = "2020-01-01T00:00:01Z" },
            new() { Id = 103, RankedDate = "2020-01-02T12:30:00Z" }
        };

        var ticks = CatalogService.ComputeTargetTimestampsTicks(catalog);
        Assert(ticks[100] < ticks[101], "Tied timestamps must strictly increase.");
        Assert(ticks[101] < ticks[102], "Subsequent overlapping timestamp must advance.");
        Assert(ticks[102] < ticks[103], "Later date must be strictly greater.");
    }

    private static void TestModeAndStatusFiltering()
    {
        var stdRanked = new BeatmapSetEntry
        {
            Id = 1,
            Status = "ranked",
            Modes = new List<int> { 0 },
            Beatmaps = new List<BeatmapDiffEntry>
            {
                new() { Id = 10, ModeInt = 0, Status = "ranked", Checksum = "aaa" }
            }
        };

        // A Loved Mania set that happens to include an unranked (graveyard) std bonus diff
        var maniaLovedWithUnrankedStd = new BeatmapSetEntry
        {
            Id = 2,
            Status = "loved",
            Modes = new List<int> { 0, 3 },
            Beatmaps = new List<BeatmapDiffEntry>
            {
                new() { Id = 20, ModeInt = 3, Status = "loved", Checksum = "bbb" },
                new() { Id = 21, ModeInt = 0, Status = "graveyard", Checksum = "ccc" }
            }
        };

        var osuModes = new HashSet<int> { 0 };
        var allStatuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ranked", "approved", "loved" };
        var rankedOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ranked", "approved" };

        Assert(stdRanked.MatchesFilter(osuModes, allStatuses), "Std ranked set should match osu filter.");
        Assert(!maniaLovedWithUnrankedStd.MatchesFilter(osuModes, allStatuses),
            "Loved Mania set with only a graveyard std diff should NOT match osu filter.");
        Assert(maniaLovedWithUnrankedStd.MatchesFilter(new HashSet<int> { 3 }, allStatuses),
            "Loved Mania set should match mania filter.");
        Assert(!maniaLovedWithUnrankedStd.MatchesFilter(new HashSet<int> { 3 }, rankedOnly),
            "Loved set should not match ranked-only filter.");
    }

    private static void TestCfgBeatmapDirectoryParsing()
    {
        var tempDir = CreateTempDir();
        try
        {
            var customSongs = Path.Combine(tempDir, "CustomSongs");
            Directory.CreateDirectory(customSongs);
            File.WriteAllText(
                Path.Combine(tempDir, $"osu!.{Environment.UserName}.cfg"),
                $"# osu! config\nBeatmapDirectory = {customSongs}\n",
                Encoding.UTF8);

            var detected = OsuPathDetector.ReadBeatmapDirectoryFromCfg(tempDir);
            Assert(string.Equals(detected, customSongs, StringComparison.OrdinalIgnoreCase),
                $"Expected '{customSongs}', got '{detected}'.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestOsuDbVersions()
    {
        var tempDir = CreateTempDir();
        try
        {
            foreach (int version in new[] { 20250107, 20240101, 20180101 })
            {
                var dbPath = Path.Combine(tempDir, $"osu_{version}.db");
                WriteSyntheticOsuDb(dbPath, version, new[]
                {
                    new SyntheticBeatmap(100, 1001, "md5_1001", 630000000000000000L, "100 Artist - Song", "diff.osu")
                });

                var scan = OsuDbService.ScanOsuDb(dbPath);
                Assert(scan.Version == version, $"Expected version {version}, got {scan.Version}.");
                Assert(scan.Records.Count == 1, $"Expected 1 record for version {version}.");
                Assert(scan.Records[0].SetId == 100 && scan.Records[0].Md5Hash == "md5_1001", "Parsed beatmap fields mismatch.");
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestOsuDbIntegrityCheck()
    {
        var tempDir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(tempDir, "corrupt.db");
            WriteSyntheticOsuDb(dbPath, 20250107, new[]
            {
                new SyntheticBeatmap(100, 1001, "md5_1001", 630000000000000000L, "100 Artist - Song", "diff.osu")
            }, extraTrailingBytes: 3);

            bool threw = false;
            try
            {
                OsuDbService.ScanOsuDb(dbPath);
            }
            catch (InvalidDataException)
            {
                threw = true;
            }

            Assert(threw, "ScanOsuDb must throw InvalidDataException when trailing byte count is invalid.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestOsuDbAlignBackupRestore()
    {
        var tempDir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(tempDir, "osu!.db");
            var songsDir = Path.Combine(tempDir, "Songs");
            var backupsDir = Path.Combine(tempDir, "backups");

            var folder1 = Path.Combine(songsDir, "100 Artist - Older");
            var folder2 = Path.Combine(songsDir, "200 Artist - Newer");
            var unrankedFolder = Path.Combine(songsDir, "unranked_map");
            Directory.CreateDirectory(folder1);
            Directory.CreateDirectory(folder2);
            Directory.CreateDirectory(unrankedFolder);
            File.WriteAllText(Path.Combine(folder1, "a.osu"), "test");
            File.WriteAllText(Path.Combine(folder2, "b.osu"), "test");
            File.WriteAllText(Path.Combine(unrankedFolder, "u.osu"), "test");

            long origTicks1 = new DateTime(2025, 5, 1, 0, 0, 0, DateTimeKind.Utc).Ticks; // Out of order (newer than set 200)
            long origTicks2 = new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
            long unrankedTicks = new DateTime(2023, 6, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

            WriteSyntheticOsuDb(dbPath, 20250107, new[]
            {
                new SyntheticBeatmap(100, 1001, "md5_1", origTicks1, "100 Artist - Older", "a.osu"),
                new SyntheticBeatmap(200, 2001, "md5_2", origTicks2, "200 Artist - Newer", "b.osu"),
                new SyntheticBeatmap(-1, -1, "md5_unranked", unrankedTicks, "unranked_map", "u.osu")
            });

            var catalog = new List<BeatmapSetEntry>
            {
                new() { Id = 100, RankedDate = "2018-01-01T00:00:00Z", BeatmapIds = new List<int> { 1001 } },
                new() { Id = 200, RankedDate = "2020-01-01T00:00:00Z", BeatmapIds = new List<int> { 2001 } }
            };

            // 1. Dry run must not touch file or create backup
            int dryCount = OsuDbService.AlignAllInPlace(catalog, dbPath, songsDir, backupsDir, 5, true, dryRun: true);
            Assert(dryCount == 2, $"Dry run expected 2 records to patch, got {dryCount}.");
            Assert(OsuDbService.ListBackups(backupsDir).Count == 0, "Dry run must not create backups.");

            // 2. Real alignment
            int patched = OsuDbService.AlignAllInPlace(catalog, dbPath, songsDir, backupsDir, 5, true, dryRun: false);
            Assert(patched == 2, $"Expected 2 records patched, got {patched}.");

            var backups = OsuDbService.ListBackups(backupsDir);
            Assert(backups.Count == 1, "Alignment must create exactly 1 automatic backup.");

            var afterScan = OsuDbService.ScanOsuDb(dbPath);
            Assert(afterScan.Records[0].LastModTicks == new DateTime(2018, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks,
                "Set 100 timestamp should match Ranked date.");
            Assert(afterScan.Records[1].LastModTicks == new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks,
                "Set 200 timestamp should match Ranked date.");
            Assert(afterScan.Records[2].LastModTicks == unrankedTicks,
                "Non-catalog unranked beatmap timestamp must remain completely untouched.");

            // 3. Restore backup
            OsuDbService.RestoreBackup(backups[0].FullName, dbPath, backupsDir, 5);
            var restoredScan = OsuDbService.ScanOsuDb(dbPath);
            Assert(restoredScan.Records[0].LastModTicks == origTicks1, "Restored osu!.db must match original timestamps.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestLibraryAnalyzerResolution()
    {
        var tempDir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(tempDir, "osu!.db");
            WriteSyntheticOsuDb(dbPath, 20250107, new[]
            {
                // Resolved by SetId
                new SyntheticBeatmap(10, 100, "m1", 1000, "whatever1", "a.osu"),
                // Resolved by DiffId even when SetId == -1
                new SyntheticBeatmap(-1, 200, "m2", 2000, "whatever2", "b.osu"),
                // Resolved by MD5 even when SetId == -1, DiffId == -1, and folder has no numeric prefix!
                new SyntheticBeatmap(-1, -1, "special_md5_300", 3000, "Some Artist - Custom Folder Name", "c.osu"),
                // Resolved by Folder Prefix
                new SyntheticBeatmap(-1, -1, "unknown_md5", 2500, "400 Artist - Title", "d.osu")
            });

            var catalog = new List<BeatmapSetEntry>
            {
                new() { Id = 10, RankedDate = "2010-01-01T00:00:00Z", BeatmapIds = new List<int> { 100 } },
                new() { Id = 20, RankedDate = "2011-01-01T00:00:00Z", BeatmapIds = new List<int> { 200 } },
                new()
                {
                    Id = 30,
                    RankedDate = "2012-01-01T00:00:00Z",
                    Beatmaps = new List<BeatmapDiffEntry> { new() { Id = 300, ModeInt = 0, Status = "ranked", Checksum = "special_md5_300" } }
                },
                new() { Id = 400, RankedDate = "2013-01-01T00:00:00Z" },
                new() { Id = 500, RankedDate = "2014-01-01T00:00:00Z" } // Missing!
            };

            var analysis = LibraryAnalyzer.Analyze(catalog, dbPath);
            Assert(analysis.OwnedSetsCount == 4, $"Expected 4 owned sets, got {analysis.OwnedSetsCount}.");
            Assert(analysis.MissingSets.Count == 1 && analysis.MissingSets[0].Id == 500, "Expected only set 500 to be missing.");
            Assert(analysis.OutOfOrderCount == 1, $"Expected 1 out-of-order set (400 < 30), got {analysis.OutOfOrderCount}.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestOszVerification()
    {
        var tempDir = CreateTempDir();
        try
        {
            var oszPath = Path.Combine(tempDir, "123 Artist - Song.osz");
            var osuContent = Encoding.UTF8.GetBytes("osu file format v14\n[General]\nAudioFilename: audio.mp3\n" + new string('x', 600));
            var expectedMd5 = FileUtils.ComputeMd5Hex(osuContent);

            using (var fs = File.Create(oszPath))
            using (var za = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var entry = za.CreateEntry("Artist - Song [Hard].osu");
                using (var es = entry.Open())
                {
                    es.Write(osuContent, 0, osuContent.Length);
                }

                // Add dummy incompressible audio payload so archive size exceeds 512 bytes like real .osz files
                var audioBytes = new byte[1024];
                new Random(42).NextBytes(audioBytes);
                var audioEntry = za.CreateEntry("audio.mp3", CompressionLevel.NoCompression);
                using (var aes = audioEntry.Open())
                {
                    aes.Write(audioBytes, 0, audioBytes.Length);
                }
            }

            var matchingSet = new BeatmapSetEntry
            {
                Id = 123,
                Status = "ranked",
                Beatmaps = new List<BeatmapDiffEntry>
                {
                    new() { Id = 1, ModeInt = 0, Status = "ranked", Checksum = expectedMd5 }
                }
            };

            var mismatchSet = new BeatmapSetEntry
            {
                Id = 123,
                Status = "ranked",
                Beatmaps = new List<BeatmapDiffEntry>
                {
                    new() { Id = 1, ModeInt = 0, Status = "ranked", Checksum = "00000000000000000000000000000000" }
                }
            };

            Assert(OszVerifierService.VerifyOszAgainstOfficial(oszPath, matchingSet, out int m1, out int t1) && m1 == 1 && t1 == 1,
                "Matching .osz should pass MD5 verification.");
            Assert(!OszVerifierService.VerifyOszAgainstOfficial(oszPath, mismatchSet, out int m2, out int t2) && m2 == 0 && t2 == 1,
                "Mismatched .osz should fail MD5 verification.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestMirrorUrls()
    {
        var noVid = MirrorDownloader.BuildMirrorList(12345, noVideo: true, preferNerinyanFirst: false);
        Assert(noVid[0].Url == "https://catboy.best/d/12345n", "noVideo primary Mino URL mismatch.");
        Assert(noVid.Any(m => m.Url.Contains("noVideo=1")), "noVideo Nerinyan/osu.direct query missing.");

        var withVid = MirrorDownloader.BuildMirrorList(12345, noVideo: false, preferNerinyanFirst: false);
        Assert(withVid[0].Url == "https://catboy.best/d/12345", "Full video Mino URL mismatch.");
        Assert(withVid.All(m => !m.Url.Contains("noVideo=1")), "Full video mode should not append noVideo=1.");
    }

    private static void TestOsuPathRanking()
    {
        var tempDir = CreateTempDir();
        try
        {
            var staleDir = Path.Combine(tempDir, "stale_osu");
            var activeDir = Path.Combine(tempDir, "active_osu");
            Directory.CreateDirectory(staleDir);
            Directory.CreateDirectory(activeDir);

            File.WriteAllBytes(Path.Combine(staleDir, "osu!.db"), new byte[27]);
            File.WriteAllBytes(Path.Combine(activeDir, "osu!.db"), new byte[50000]);

            var ranked = OsuPathDetector.InspectAndRankCandidates(new[] { staleDir, activeDir });
            Assert(ranked.Count == 2, $"Expected 2 candidates, got {ranked.Count}.");
            Assert(string.Equals(ranked[0].DirectoryPath, activeDir, StringComparison.OrdinalIgnoreCase),
                $"Expected activeDir to rank first, got '{ranked[0].DirectoryPath}'.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestSyncBatchChoiceParser()
    {
        Assert(OsuBeatmapSync.Program.ParseSyncBatchChoice("", 1000, defaultToCancel: true) == 0,
            "Empty input on large batch should cancel.");
        Assert(OsuBeatmapSync.Program.ParseSyncBatchChoice("", 25, defaultToCancel: false) == 25,
            "Empty input on small batch should download all missing.");
        Assert(OsuBeatmapSync.Program.ParseSyncBatchChoice("n", 1000, defaultToCancel: false) == 0,
            "'n' must cancel download.");
        Assert(OsuBeatmapSync.Program.ParseSyncBatchChoice("cancel", 1000, defaultToCancel: false) == 0,
            "'cancel' must cancel download.");
        Assert(OsuBeatmapSync.Program.ParseSyncBatchChoice("all", 1000, defaultToCancel: true) == 1000,
            "'all' should return totalMissing.");
        Assert(OsuBeatmapSync.Program.ParseSyncBatchChoice("100", 1000, defaultToCancel: true) == 100,
            "Numeric limit should be respected.");
        Assert(OsuBeatmapSync.Program.ParseSyncBatchChoice("invalid_text", 1000, defaultToCancel: true) is null,
            "Invalid text must return null so caller re-prompts instead of downloading.");
    }

    private static void TestLocalization()
    {
        Loc.ApplyLanguage("en");
        Assert(!Loc.IsJapanese && Loc.T("Hello", "こんにちは") == "Hello", "English mode should return English text.");

        Loc.ApplyLanguage("ja");
        Assert(Loc.IsJapanese && Loc.T("Hello", "こんにちは") == "こんにちは", "Japanese mode should return Japanese text.");

        var (lang1, rest1) = OsuBeatmapSync.Program.ExtractLangOption(new[] { "--lang", "ja", "align", "--dry-run" });
        Assert(lang1 == "ja" && rest1.SequenceEqual(new[] { "align", "--dry-run" }), "--lang ja should be extracted cleanly.");

        var (lang2, rest2) = OsuBeatmapSync.Program.ExtractLangOption(new[] { "sync", "--lang=en", "--limit", "10" });
        Assert(lang2 == "en" && rest2.SequenceEqual(new[] { "sync", "--limit", "10" }), "--lang=en should be extracted cleanly.");

        Loc.ApplyLanguage("en");
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "osu_beatmap_sync_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private readonly record struct SyntheticBeatmap(
        int SetId,
        int DiffId,
        string Md5,
        long LastModTicks,
        string FolderName,
        string OsuFileName);

    private static void WriteSyntheticOsuDb(string path, int version, SyntheticBeatmap[] beatmaps, int extraTrailingBytes = 0)
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.UTF8);

        bw.Write(version);
        bw.Write(beatmaps.Length); // folderCount
        bw.Write(true);            // accountUnlocked
        bw.Write(0L);              // unlockDate
        WriteOsuString(bw, "TestPlayer");
        bw.Write(beatmaps.Length);

        foreach (var b in beatmaps)
        {
            using var entryMs = new MemoryStream();
            using (var ebw = new BinaryWriter(entryMs, Encoding.UTF8, leaveOpen: true))
            {
                for (int s = 0; s < 7; s++) WriteOsuString(ebw, "meta");
                WriteOsuString(ebw, b.Md5);
                WriteOsuString(ebw, b.OsuFileName);
                ebw.Write((byte)4); // Ranked
                ebw.Write((ushort)100);
                ebw.Write((ushort)50);
                ebw.Write((ushort)1);
                ebw.Write(b.LastModTicks);
                ebw.Write(9.0f); ebw.Write(4.0f); ebw.Write(6.0f); ebw.Write(8.0f);
                ebw.Write(1.4d);

                // 4 mode star-rating dictionaries (1 entry in std)
                for (int m = 0; m < 4; m++)
                {
                    if (m == 0)
                    {
                        ebw.Write(1);
                        ebw.Write((byte)0x08);
                        ebw.Write(0);
                        if (version >= 20250107)
                        {
                            ebw.Write((byte)0x0c);
                            ebw.Write(5.25f);
                        }
                        else
                        {
                            ebw.Write((byte)0x0d);
                            ebw.Write(5.25d);
                        }
                    }
                    else
                    {
                        ebw.Write(0);
                    }
                }

                ebw.Write(120); ebw.Write(125000); ebw.Write(30000);
                ebw.Write(1); // 1 timing point (17 bytes)
                ebw.Write(500.0d); ebw.Write(0.0d); ebw.Write(true);

                ebw.Write(b.DiffId);
                ebw.Write(b.SetId);
                ebw.Write(0); // threadId
                ebw.Write((byte)9); ebw.Write((byte)9); ebw.Write((byte)9); ebw.Write((byte)9);
                ebw.Write((short)0);
                ebw.Write(0.7f);
                ebw.Write((byte)0);
                WriteOsuString(ebw, "");
                WriteOsuString(ebw, "");
                ebw.Write((short)0);
                WriteOsuString(ebw, "");
                ebw.Write(false);
                ebw.Write(0L);
                ebw.Write(false);
                WriteOsuString(ebw, b.FolderName);
                ebw.Write(0L);
                ebw.Write(false); ebw.Write(false); ebw.Write(false); ebw.Write(false); ebw.Write(false);
                ebw.Write(0);
                ebw.Write((byte)0);
            }

            var entryBytes = entryMs.ToArray();
            if (version < 20191106)
            {
                bw.Write(entryBytes.Length);
            }
            bw.Write(entryBytes);
        }

        bw.Write(4); // UserPermissions (4 bytes)
        for (int i = 0; i < extraTrailingBytes; i++)
        {
            bw.Write((byte)0xFF);
        }
    }

    private static void WriteOsuString(BinaryWriter bw, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            bw.Write((byte)0x00);
        }
        else
        {
            bw.Write((byte)0x0b);
            bw.Write(value);
        }
    }
}
