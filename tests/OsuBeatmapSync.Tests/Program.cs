using System.IO.Compression;
using System.Text;
using System.Text.Json;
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
        RunTest("LibraryAnalyzer detects outdated owned sets respecting target modes and statuses", TestOutdatedDetectionAndModeFilter);
        RunTest("BeatmapUpdaterService preserves practice diffs, trainer audio, and server-removed diffs during merge", TestLocalPreservationClassificationAndMerge);
        RunTest("BeatmapSetEntry detects post-rank checksum, diff, and last_updated changes", TestBeatmapMetadataChangeDetection);
        RunTest("BeatmapUpdaterService rejects non-direct subdirectory paths for deletion safety", TestDirectSubdirectorySafetyGuard);
        RunTest("OsuApiClient search URLs include nsfw=true and ParseBeatmapSet extracts nsfw/availability flags", TestNsfwAndAvailabilityParsing);
        RunTest("CatalogService detects unresolved Ranked/Approved/Loved candidates from osu!.db", TestFindUnresolvedLeaderboardCandidates);
        RunTest("ScoresDbService calculates grades accurately across all 4 modes and mod combinations", TestScoresDbGradeCalculation);
        RunTest("ScoresDbService parses standard, TargetPractice, and legacy scoreVersion scores.db with integrity checks", TestScoresDbParsingAndIntegrity);
        RunTest("OsuDbService repairs IsUnplayed, LastPlayed, and Grades in-place from scores.db and existing grades", TestFixUnplayedFromScoresInPlace);
        RunTest("OsuDbService resets unscored played (orange) beatmaps back to unplayed (pink) safely", TestResetUnscoredPlayedInPlace);
        RunTest("Player selection parser handles default, multi-index, names, all, cancel, and invalid inputs", TestPlayerSelectionChoiceParser);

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
            int patched = OsuDbService.AlignAllInPlace(catalog, dbPath, songsDir, backupsDir, 5, true, dryRun: false, skipOsuRunningCheck: true);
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
            OsuDbService.RestoreBackup(backups[0].FullName, dbPath, backupsDir, 5, skipOsuRunningCheck: true);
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

        var (lang3, baseDir3, rest3) = OsuBeatmapSync.Program.ExtractGlobalOptions(new[] { "--base-dir", @"C:\work\osu", "align", "--lang=ja", "--dry-run" });
        Assert(lang3 == "ja" && baseDir3 == @"C:\work\osu" && rest3.SequenceEqual(new[] { "align", "--dry-run" }),
            "--base-dir and --lang should be extracted cleanly together.");

        var (_, baseDir4, rest4) = OsuBeatmapSync.Program.ExtractGlobalOptions(new[] { "analyze", @"--base-dir=D:\osu_data" });
        Assert(baseDir4 == @"D:\osu_data" && rest4.SequenceEqual(new[] { "analyze" }),
            "--base-dir=<path> syntax should be extracted cleanly.");

        Loc.ApplyLanguage("en");
    }

    private static void TestOutdatedDetectionAndModeFilter()
    {
        var tempDir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(tempDir, "osu!.db");
            WriteSyntheticOsuDb(dbPath, 20250107, new[]
            {
                // Set 100: std diff matches latest MD5 (even though mania diff 1002 is missing locally)
                new SyntheticBeatmap(100, 1001, "md5_1001_latest", 1000, "100 Artist - UpToDate", "std.osu"),
                // Set 200: std diff 2001 is outdated, diff 2002 is latest; also has an unsubmitted practice diff in same folder
                new SyntheticBeatmap(200, 2001, "md5_2001_OLD", 2000, "200 Artist - Outdated", "hard.osu"),
                new SyntheticBeatmap(200, 2002, "md5_2002_latest", 2000, "200 Artist - Outdated", "insane.osu"),
                new SyntheticBeatmap(-1, -1, "md5_practice_local", 2000, "200 Artist - Outdated", "practice.osu")
            });

            var catalog = new List<BeatmapSetEntry>
            {
                new()
                {
                    Id = 100,
                    Status = "loved",
                    RankedDate = "2020-01-01T00:00:00Z",
                    Beatmaps = new List<BeatmapDiffEntry>
                    {
                        new() { Id = 1001, ModeInt = 0, Status = "loved", Checksum = "md5_1001_latest", Version = "Hard" },
                        new() { Id = 1002, ModeInt = 3, Status = "loved", Checksum = "md5_1002_mania", Version = "4K" },
                        new() { Id = 1003, ModeInt = 0, Status = "graveyard", Checksum = "md5_1003_unranked", Version = "Bonus" }
                    }
                },
                new()
                {
                    Id = 200,
                    Status = "ranked",
                    RankedDate = "2021-01-01T00:00:00Z",
                    Beatmaps = new List<BeatmapDiffEntry>
                    {
                        new() { Id = 2001, ModeInt = 0, Status = "ranked", Checksum = "md5_2001_LATEST", Version = "Hard" },
                        new() { Id = 2002, ModeInt = 0, Status = "ranked", Checksum = "md5_2002_latest", Version = "Insane" }
                    }
                }
            };

            var osuOnly = new HashSet<int> { 0 };
            var statuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ranked", "approved", "loved" };
            var analysis = LibraryAnalyzer.Analyze(catalog, dbPath, osuOnly, statuses);

            Assert(analysis.OwnedSetsCount == 2, $"Expected 2 owned sets, got {analysis.OwnedSetsCount}.");
            Assert(analysis.MissingSets.Count == 0, "Expected 0 missing sets.");
            Assert(analysis.OutdatedSets.Count == 1, $"Expected exactly 1 outdated set, got {analysis.OutdatedSets.Count}.");

            var outdated = analysis.OutdatedSets[0];
            Assert(outdated.Set.Id == 200, $"Expected Set 200 to be outdated, got Set {outdated.Set.Id}.");
            Assert(outdated.MatchedTargetDiffs == 1 && outdated.TotalTargetDiffs == 2,
                $"Expected 1/2 matched diffs, got {outdated.MatchedTargetDiffs}/{outdated.TotalTargetDiffs}.");
            Assert(outdated.ExistingFolders.Count == 1 && outdated.ExistingFolders[0] == "200 Artist - Outdated",
                "Expected ExistingFolders to identify '200 Artist - Outdated'.");
            Assert(outdated.FolderDbRecords.Count == 3,
                $"Expected all 3 folder DB records (including local practice diff), got {outdated.FolderDbRecords.Count}.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestLocalPreservationClassificationAndMerge()
    {
        var tempDir = CreateTempDir();
        try
        {
            var oldFolder = Path.Combine(tempDir, "500 Artist - Song");
            var backupDir = Path.Combine(tempDir, "backups", "preserved_osu", "500");
            Directory.CreateDirectory(oldFolder);

            // 1. Build latest official .osz with updated Hard (id=5001) and newly added Insane (id=5002)
            var newHardBytes = Encoding.UTF8.GetBytes(
                "osu file format v14\n[General]\nAudioFilename: audio.mp3\n[Metadata]\nVersion:Hard\nBeatmapID:5001\nBeatmapSetID:500\n" + new string('A', 600));
            var newInsaneBytes = Encoding.UTF8.GetBytes(
                "osu file format v14\n[General]\nAudioFilename: audio.mp3\n[Metadata]\nVersion:Insane\nBeatmapID:5002\nBeatmapSetID:500\n" + new string('B', 600));
            var newHardMd5 = FileUtils.ComputeMd5Hex(newHardBytes);
            var newInsaneMd5 = FileUtils.ComputeMd5Hex(newInsaneBytes);

            var officialOszPath = Path.Combine(tempDir, "500 Artist - Song.osz");
            using (var fs = File.Create(officialOszPath))
            using (var za = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteZipEntry(za, "Artist - Song (Mapper) [Hard].osu", newHardBytes);
                WriteZipEntry(za, "Artist - Song (Mapper) [Insane].osu", newInsaneBytes);
                WriteZipEntry(za, "audio.mp3", new byte[1024]);
                WriteZipEntry(za, "bg.jpg", new byte[512]);
            }

            var officialSet = new BeatmapSetEntry
            {
                Id = 500,
                Artist = "Artist",
                Title = "Song",
                Status = "ranked",
                Beatmaps = new List<BeatmapDiffEntry>
                {
                    new() { Id = 5001, ModeInt = 0, Status = "ranked", Checksum = newHardMd5, Version = "Hard" },
                    new() { Id = 5002, ModeInt = 0, Status = "ranked", Checksum = newInsaneMd5, Version = "Insane" }
                }
            };

            // 2. Populate existing local folder with a mix of old official + local practice + trainer + server-deleted diffs
            // (a) Old official Hard diff -> should be REPLACED
            File.WriteAllText(
                Path.Combine(oldFolder, "Artist - Song (Mapper) [Hard].osu"),
                "osu file format v14\n[General]\nAudioFilename: audio.mp3\n[Metadata]\nVersion:Hard\nBeatmapID:5001\nBeatmapSetID:500\nOLD_CONTENT");
            // (b) Editor-created practice diff (BeatmapID: 0) -> should be PRESERVED
            File.WriteAllText(
                Path.Combine(oldFolder, "Artist - Song (Mapper) [Hard - Practice].osu"),
                "osu file format v14\n[General]\nAudioFilename: audio.mp3\n[Metadata]\nVersion:Hard - Practice\nBeatmapID:0\nBeatmapSetID:500\n[Events]\nVideo,0,\"practice_vid.mp4\"\n");
            // (c) Manually copied & edited practice diff keeping original BeatmapID: 5001 but changed Version -> should be PRESERVED
            File.WriteAllText(
                Path.Combine(oldFolder, "Artist - Song (Mapper) [Hard (cut)].osu"),
                "osu file format v14\n[General]\nAudioFilename: audio.mp3\n[Metadata]\nVersion:Hard (cut)\nBeatmapID:5001\nBeatmapSetID:500\n");
            // (d) osu! trainer rate-changed diff + dedicated audio_1.2x.mp3 -> BOTH should be PRESERVED
            File.WriteAllText(
                Path.Combine(oldFolder, "Artist - Song (Mapper) [Hard 1.2x].osu"),
                "osu file format v14\n[General]\nAudioFilename: audio_1.2x.mp3\n[Metadata]\nVersion:Hard 1.2x\nBeatmapID:-1\nBeatmapSetID:500\n");
            File.WriteAllBytes(Path.Combine(oldFolder, "audio_1.2x.mp3"), new byte[] { 1, 2, 3, 4, 5 });
            // (e) Historical diff removed on server (BeatmapID: 9999 not in officialSet) -> should be PRESERVED
            File.WriteAllText(
                Path.Combine(oldFolder, "Artist - Song (Mapper) [Removed Diff].osu"),
                "osu file format v14\n[General]\nAudioFilename: audio.mp3\n[Metadata]\nVersion:Removed Diff\nBeatmapID:9999\nBeatmapSetID:500\n");
            // (f) Existing official files & videos
            File.WriteAllBytes(Path.Combine(oldFolder, "audio.mp3"), new byte[] { 9, 9, 9 });
            File.WriteAllBytes(Path.Combine(oldFolder, "unreferenced_video.mp4"), new byte[] { 8, 8, 8 }); // should be SKIPPED when noVideo=true
            File.WriteAllBytes(Path.Combine(oldFolder, "practice_vid.mp4"), new byte[] { 7, 7, 7 });       // referenced by practice diff -> PRESERVED

            var (officialEntries, officialMd5s) = BeatmapUpdaterService.InspectOszContents(officialOszPath);
            var folderDbRecords = new List<DbBeatmapRecord>
            {
                new() { SetId = 500, DiffId = 5001, RankedStatus = 4, OsuFileName = "Artist - Song (Mapper) [Hard].osu", FolderName = "500 Artist - Song" },
                new() { SetId = -1, DiffId = 0, RankedStatus = 1, OsuFileName = "Artist - Song (Mapper) [Hard - Practice].osu", FolderName = "500 Artist - Song" }
            };

            var plan = BeatmapUpdaterService.ClassifyExistingFolderFiles(
                oldFolder,
                officialSet,
                folderDbRecords,
                officialEntries,
                officialMd5s,
                noVideo: true);

            Assert(plan.ReplacedOfficialOsuFiles.Count == 1 && plan.ReplacedOfficialOsuFiles[0].FileName == "Artist - Song (Mapper) [Hard].osu",
                $"Expected only old official Hard.osu to be replaced, got {plan.ReplacedOfficialOsuFiles.Count}.");
            Assert(plan.PreservedOsuFiles.Count == 4,
                $"Expected 4 preserved local/historical .osu files, got {plan.PreservedOsuFiles.Count}.");
            Assert(plan.PreservedAssetFiles.Any(a => a.RelativePath == "audio_1.2x.mp3"),
                "Expected osu! trainer audio_1.2x.mp3 to be preserved.");
            Assert(plan.PreservedAssetFiles.Any(a => a.RelativePath == "practice_vid.mp4"),
                "Expected video explicitly referenced by preserved practice diff to be preserved.");
            Assert(plan.SkippedVideoFiles.Any(v => v.RelativePath == "unreferenced_video.mp4"),
                "Expected unreferenced video to be skipped when noVideo=true.");

            var (mergedOsu, mergedAssets) = BeatmapUpdaterService.MergePreservedFilesIntoOsz(
                officialOszPath,
                officialSet,
                new[] { plan },
                backupDir);

            Assert(mergedOsu == 4, $"Expected 4 merged .osu files, got {mergedOsu}.");
            Assert(mergedAssets == 2, $"Expected 2 merged asset files, got {mergedAssets}.");
            Assert(OszVerifierService.VerifyOszAgainstOfficial(officialOszPath, officialSet, out int m, out int t) && m == 2 && t == 2,
                "Merged .osz must still pass official MD5 verification for all latest official diffs.");
            Assert(Directory.Exists(backupDir) && Directory.GetFiles(backupDir, "*.osu").Length == 4,
                "Safety backup copies of all 4 preserved .osu files must exist in backups/preserved_osu/500.");

            var (finalEntries, _) = BeatmapUpdaterService.InspectOszContents(officialOszPath);
            Assert(finalEntries.Contains("Artist - Song (Mapper) [Hard].osu"), "Latest official Hard diff must exist.");
            Assert(finalEntries.Contains("Artist - Song (Mapper) [Insane].osu"), "Newly added server Insane diff must exist.");
            Assert(finalEntries.Contains("Artist - Song (Mapper) [Hard - Practice].osu"), "Editor practice diff must exist in merged .osz.");
            Assert(finalEntries.Contains("Artist - Song (Mapper) [Hard (cut)].osu"), "Copied practice diff must exist in merged .osz.");
            Assert(finalEntries.Contains("Artist - Song (Mapper) [Hard 1.2x].osu"), "Trainer practice diff must exist in merged .osz.");
            Assert(finalEntries.Contains("Artist - Song (Mapper) [Removed Diff].osu"), "Server-removed historical diff must exist in merged .osz.");
            Assert(finalEntries.Contains("audio_1.2x.mp3"), "Trainer audio must exist in merged .osz.");
            Assert(finalEntries.Contains("practice_vid.mp4"), "Practice-referenced video must exist in merged .osz.");
            Assert(!finalEntries.Contains("unreferenced_video.mp4"), "Unreferenced video must not be merged when noVideo=true.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestBeatmapMetadataChangeDetection()
    {
        var prev = new BeatmapSetEntry
        {
            Id = 1,
            Status = "ranked",
            RankedDate = "2020-01-01T00:00:00Z",
            LastUpdated = "2020-01-01T00:00:00Z",
            Beatmaps = new List<BeatmapDiffEntry>
            {
                new() { Id = 10, ModeInt = 0, Status = "ranked", Checksum = "aaa", Version = "Hard" }
            }
        };

        var identical = new BeatmapSetEntry
        {
            Id = 1,
            Status = "ranked",
            RankedDate = "2020-01-01T00:00:00Z",
            LastUpdated = "2020-01-01T00:00:00Z",
            Beatmaps = new List<BeatmapDiffEntry>
            {
                new() { Id = 10, ModeInt = 0, Status = "ranked", Checksum = "AAA", Version = "Hard" }
            }
        };

        var checksumChanged = new BeatmapSetEntry
        {
            Id = 1,
            Status = "ranked",
            RankedDate = "2020-01-01T00:00:00Z",
            LastUpdated = "2025-05-01T00:00:00Z",
            Beatmaps = new List<BeatmapDiffEntry>
            {
                new() { Id = 10, ModeInt = 0, Status = "ranked", Checksum = "bbb", Version = "Hard" }
            }
        };

        Assert(!identical.HasMetadataOrChecksumChanges(prev), "Identical entry should not report changes.");
        Assert(checksumChanged.HasMetadataOrChecksumChanges(prev), "Checksum/LastUpdated change must be detected.");
    }

    private static void TestDirectSubdirectorySafetyGuard()
    {
        var tempDir = CreateTempDir();
        try
        {
            var songs = Path.Combine(tempDir, "Songs");
            var validChild = Path.Combine(songs, "123 Artist - Title");
            var nestedChild = Path.Combine(validChild, "sub");
            var parentEscape = Path.Combine(songs, "..", "Other");

            Assert(BeatmapUpdaterService.IsDirectSubdirectoryOf(songs, validChild), "Direct child folder must be allowed.");
            Assert(!BeatmapUpdaterService.IsDirectSubdirectoryOf(songs, songs), "Songs root itself must be rejected.");
            Assert(!BeatmapUpdaterService.IsDirectSubdirectoryOf(songs, nestedChild), "Nested grandchild must be rejected.");
            Assert(!BeatmapUpdaterService.IsDirectSubdirectoryOf(songs, parentEscape), "Path traversal escape must be rejected.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestNsfwAndAvailabilityParsing()
    {
        var rankedUrl = OsuApiClient.BuildSearchLeaderboardUrl("ranked_desc", null);
        Assert(rankedUrl.Contains("nsfw=true", StringComparison.Ordinal), "ranked_desc search URL must include nsfw=true.");

        var updatedUrl = OsuApiClient.BuildSearchLeaderboardUrl("updated_desc", "abc123");
        Assert(updatedUrl.Contains("nsfw=true", StringComparison.Ordinal) && updatedUrl.Contains("cursor_string=abc123", StringComparison.Ordinal),
            "updated_desc search URL must include nsfw=true and cursor_string.");

        const string dmcaJson = """
        {
          "id": 264109,
          "artist": "CINDERELLA GIRLS!!",
          "title": "Onegai! Cinderella (M@STER VERSION)",
          "creator": "Star Stream",
          "status": "ranked",
          "ranked_date": "2015-02-05T16:01:22Z",
          "last_updated": "2015-02-05T15:59:00Z",
          "video": true,
          "nsfw": false,
          "availability": {
            "download_disabled": false,
            "more_information": "https://gist.github.com/peppy/b077bcef445c2312b7973c52f67b0ed0/raw"
          },
          "beatmaps": [
            { "id": 603919, "mode_int": 0, "status": "ranked", "checksum": "abc", "version": "Hard" }
          ]
        }
        """;
        using (var doc = JsonDocument.Parse(dmcaJson))
        {
            var entry = OsuApiClient.ParseBeatmapSet(doc.RootElement);
            Assert(entry is not null, "DMCA set with ranked status must parse.");
            Assert(entry!.Id == 264109 && entry.RankedDate == "2015-02-05T16:01:22Z", "DMCA set metadata mismatch.");
            Assert(!entry.Nsfw, "DMCA set should not be marked nsfw.");
            Assert(entry.AvailabilityRestricted, "Set with availability.more_information must be marked AvailabilityRestricted.");
        }

        const string explicitJson = """
        {
          "id": 1943346,
          "artist": "KORDHELL",
          "title": "MURDER PLOT",
          "creator": "Mapper",
          "status": "ranked",
          "ranked_date": "2023-07-18T06:05:35Z",
          "video": false,
          "nsfw": true,
          "availability": {
            "download_disabled": false,
            "more_information": null
          },
          "beatmaps": [
            { "id": 4020001, "mode_int": 0, "status": "ranked", "checksum": "def", "version": "Insane" }
          ]
        }
        """;
        using (var doc = JsonDocument.Parse(explicitJson))
        {
            var entry = OsuApiClient.ParseBeatmapSet(doc.RootElement);
            Assert(entry is not null && entry.Nsfw && !entry.AvailabilityRestricted,
                "Explicit set must set Nsfw=true and AvailabilityRestricted=false.");
        }
    }

    private static void TestFindUnresolvedLeaderboardCandidates()
    {
        var tempDir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(tempDir, "osu!.db");
            var catalogPath = Path.Combine(tempDir, "catalog.jsonl");

            // Catalog already has set 100 (std) and set 200 (mania)
            var cat1 = new BeatmapSetEntry { Id = 100, Status = "ranked", RankedDate = "2015-01-01T00:00:00Z", Modes = new() { 0 }, BeatmapIds = new() { 1001 } };
            var cat2 = new BeatmapSetEntry { Id = 200, Status = "ranked", RankedDate = "2016-01-01T00:00:00Z", Modes = new() { 3 }, BeatmapIds = new() { 2001 } };
            File.WriteAllLines(catalogPath, new[]
            {
                JsonSerializer.Serialize(cat1),
                JsonSerializer.Serialize(cat2)
            }, Encoding.UTF8);

            WriteSyntheticOsuDb(dbPath, 20250107, new[]
            {
                // Already in catalog -> must NOT be returned
                new SyntheticBeatmap(100, 1001, "m100", 1000, "100 Known Set", "a.osu", RankedStatus: 4, Mode: 0),
                // Missing DMCA Ranked std set -> must be returned in CandidateSetIds
                new SyntheticBeatmap(264109, 603919, "m264", 2000, "264109 Onegai Cinderella", "b.osu", RankedStatus: 4, Mode: 0),
                // Missing Loved taiko set -> must be returned if taiko+loved targeted
                new SyntheticBeatmap(300000, 700001, "m300", 3000, "300000 Taiko Loved", "c.osu", RankedStatus: 7, Mode: 1),
                // Missing Ranked mania set -> must be filtered out when targeting only std+taiko
                new SyntheticBeatmap(400000, 800001, "m400", 4000, "400000 Mania Only", "d.osu", RankedStatus: 4, Mode: 3),
                // Graveyard / unsubmitted std set -> must NOT be returned
                new SyntheticBeatmap(500000, 900001, "m500", 5000, "500000 Graveyard", "e.osu", RankedStatus: 2, Mode: 0),
                // Legacy Ranked std map with SetId <= 0, valid DiffId -> must appear in CandidateDiffIds
                new SyntheticBeatmap(-1, 55555, "m555", 6000, "Old Map No Prefix", "f.osu", RankedStatus: 4, Mode: 0),
                // Ranked std map with SetId <= 0, DiffId <= 0, strict folder prefix -> CandidateSetIds
                new SyntheticBeatmap(-1, -1, "m666", 7000, "66666 Artist - Song", "g.osu", RankedStatus: 4, Mode: 0),
                // Ranked std map with false-positive numeric folder name ("19. Artist") -> must NOT be returned
                new SyntheticBeatmap(-1, -1, "m777", 8000, "19. Artist - Song", "h.osu", RankedStatus: 4, Mode: 0)
            });

            var targetModes = new HashSet<int> { 0, 1 };
            var targetStatuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ranked", "approved", "loved" };

            var (setIds, diffIds) = CatalogService.FindUnresolvedLeaderboardCandidates(dbPath, catalogPath, targetModes, targetStatuses);
            Assert(setIds.SequenceEqual(new[] { 66666, 264109, 300000 }),
                $"Expected CandidateSetIds [66666, 264109, 300000], got [{string.Join(", ", setIds)}].");
            Assert(diffIds.SequenceEqual(new[] { 55555 }),
                $"Expected CandidateDiffIds [55555], got [{string.Join(", ", diffIds)}].");

            // Ranked/Approved only filter should exclude Loved set 300000
            var rankedOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ranked", "approved" };
            var (setIdsRankedOnly, _) = CatalogService.FindUnresolvedLeaderboardCandidates(dbPath, catalogPath, targetModes, rankedOnly);
            Assert(setIdsRankedOnly.SequenceEqual(new[] { 66666, 264109 }),
                $"Expected ranked-only CandidateSetIds [66666, 264109], got [{string.Join(", ", setIdsRankedOnly)}].");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestScoresDbGradeCalculation()
    {
        // osu!standard (mode 0)
        Assert(ScoresDbService.CalculateGrade(0, 500, 0, 0, 100, 0, 0, 0) == ScoresDbService.GradeX, "Std 100% NoMod should be X (SS).");
        Assert(ScoresDbService.CalculateGrade(0, 500, 0, 0, 100, 0, 0, ScoresDbService.ModHidden) == ScoresDbService.GradeXH, "Std 100% HD should be XH (SSH).");
        Assert(ScoresDbService.CalculateGrade(0, 95, 4, 1, 0, 0, 0, 0) == ScoresDbService.GradeS, "Std >90% 300s, <=1% 50s, 0 miss should be S.");
        Assert(ScoresDbService.CalculateGrade(0, 95, 4, 1, 0, 0, 0, ScoresDbService.ModFlashlight) == ScoresDbService.GradeSH, "Std S with FL should be SH.");
        Assert(ScoresDbService.CalculateGrade(0, 95, 3, 2, 0, 0, 0, 0) == ScoresDbService.GradeA, "Std >1% 50s should drop S to A.");
        Assert(ScoresDbService.CalculateGrade(0, 91, 8, 0, 0, 0, 1, 0) == ScoresDbService.GradeA, "Std >90% 300s with miss should be A.");
        Assert(ScoresDbService.CalculateGrade(0, 81, 19, 0, 0, 0, 0, 0) == ScoresDbService.GradeA, "Std >80% 300s with 0 miss should be A.");
        Assert(ScoresDbService.CalculateGrade(0, 81, 18, 0, 0, 0, 1, 0) == ScoresDbService.GradeB, "Std >80% 300s with miss should be B.");
        Assert(ScoresDbService.CalculateGrade(0, 71, 29, 0, 0, 0, 0, 0) == ScoresDbService.GradeB, "Std >70% 300s with 0 miss should be B.");
        Assert(ScoresDbService.CalculateGrade(0, 61, 39, 0, 0, 0, 0, 0) == ScoresDbService.GradeC, "Std >60% 300s should be C.");
        Assert(ScoresDbService.CalculateGrade(0, 50, 40, 5, 0, 0, 5, 0) == ScoresDbService.GradeD, "Std <=60% 300s should be D.");

        // osu!taiko (mode 1)
        Assert(ScoresDbService.CalculateGrade(1, 300, 0, 0, 0, 0, 0, 0) == ScoresDbService.GradeX, "Taiko 100% should be X.");
        Assert(ScoresDbService.CalculateGrade(1, 95, 5, 0, 0, 0, 0, ScoresDbService.ModHidden) == ScoresDbService.GradeSH, "Taiko >90% 300s 0 miss HD should be SH.");
        Assert(ScoresDbService.CalculateGrade(1, 85, 10, 0, 0, 0, 5, 0) == ScoresDbService.GradeB, "Taiko >80% with miss should be B.");

        // osu!catch (mode 2)
        Assert(ScoresDbService.CalculateGrade(2, 100, 50, 50, 0, 0, 0, 0) == ScoresDbService.GradeX, "Catch 100% should be X.");
        Assert(ScoresDbService.CalculateGrade(2, 99, 0, 0, 0, 1, 0, 0) == ScoresDbService.GradeS, "Catch 99% should be S.");
        Assert(ScoresDbService.CalculateGrade(2, 98, 0, 0, 0, 2, 0, 0) == ScoresDbService.GradeA, "Catch exact 98% should be A.");
        Assert(ScoresDbService.CalculateGrade(2, 91, 0, 0, 0, 5, 4, 0) == ScoresDbService.GradeB, "Catch 91% should be B.");
        Assert(ScoresDbService.CalculateGrade(2, 86, 0, 0, 0, 10, 4, 0) == ScoresDbService.GradeC, "Catch 86% should be C.");
        Assert(ScoresDbService.CalculateGrade(2, 80, 0, 0, 0, 10, 10, 0) == ScoresDbService.GradeD, "Catch 80% should be D.");

        // osu!mania (mode 3)
        Assert(ScoresDbService.CalculateGrade(3, 50, 0, 0, 50, 0, 0, 0) == ScoresDbService.GradeX, "Mania ScoreV1 all Geki+300 should be X.");
        Assert(ScoresDbService.CalculateGrade(3, 50, 0, 0, 50, 0, 0, ScoresDbService.ModFadeIn) == ScoresDbService.GradeXH, "Mania SS with FadeIn should be XH.");
        Assert(ScoresDbService.CalculateGrade(3, 50, 0, 0, 50, 0, 0, ScoresDbService.ModScoreV2) == ScoresDbService.GradeS, "Mania ScoreV2 with 300s should be S, not SS.");
        Assert(ScoresDbService.CalculateGrade(3, 0, 0, 0, 100, 0, 0, ScoresDbService.ModScoreV2) == ScoresDbService.GradeX, "Mania ScoreV2 all MAX should be X.");
        Assert(ScoresDbService.CalculateGrade(3, 81, 9, 0, 0, 10, 0, 0) == ScoresDbService.GradeA, "Mania >90% (90.67%) should be A.");
        Assert(ScoresDbService.CalculateGrade(3, 80, 10, 0, 0, 10, 0, 0) == ScoresDbService.GradeB, "Mania exact 90.0% should be B.");
        Assert(ScoresDbService.CalculateGrade(3, 65, 15, 0, 0, 20, 0, 0) == ScoresDbService.GradeB, "Mania >80% (83.33%) should be B.");
        Assert(ScoresDbService.CalculateGrade(3, 60, 20, 0, 0, 20, 0, 0) == ScoresDbService.GradeC, "Mania exact 80.0% should be C.");

        // Unranked mods must not produce passing grades
        Assert(ScoresDbService.CalculateGrade(0, 500, 0, 0, 0, 0, 0, ScoresDbService.ModRelax) == ScoresDbService.GradeN, "Relax must return GradeN.");
        Assert(ScoresDbService.CalculateGrade(0, 500, 0, 0, 0, 0, 0, ScoresDbService.ModAutoplay) == ScoresDbService.GradeN, "Autoplay must return GradeN.");

        // Grade priority: XH > X > SH > S > A > B > C > D > N
        Assert(ScoresDbService.IsBetterGrade(ScoresDbService.GradeX, ScoresDbService.GradeSH), "Gold SS (X) must outrank Silver S (SH).");
        Assert(ScoresDbService.IsBetterGrade(ScoresDbService.GradeXH, ScoresDbService.GradeX), "Silver SS (XH) must outrank Gold SS (X).");
        Assert(!ScoresDbService.IsBetterGrade(ScoresDbService.GradeS, ScoresDbService.GradeX), "S must not outrank X.");
        Assert(!ScoresDbService.IsBetterGrade(ScoresDbService.GradeN, ScoresDbService.GradeD), "None must not outrank D.");
    }

    private static void TestScoresDbParsingAndIntegrity()
    {
        var tempDir = CreateTempDir();
        try
        {
            var scoresPath = Path.Combine(tempDir, "scores.db");
            WriteSyntheticScoresDb(scoresPath, 20250107, new[]
            {
                ("md5_a", new[]
                {
                    new SyntheticScore(0, 20250107, "md5_a", "TestPlayer", 100, 0, 0, 20, 0, 0, ScoresDbService.ModTargetPractice, 638000000000000000L),
                    new SyntheticScore(0, 20250107, "md5_a", "OtherPlayer", 100, 0, 0, 20, 0, 0, 0, 638100000000000000L),
                    new SyntheticScore(0, 20250107, "md5_a", "TestPlayer", 100, 0, 0, 20, 0, 0, ScoresDbService.ModAutoplay, 638200000000000000L)
                })
            });

            var scan = ScoresDbService.ScanScoresDb(scoresPath, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "testplayer" });
            Assert(scan.TotalScores == 3, $"Expected 3 total scores, got {scan.TotalScores}.");
            Assert(scan.MatchedScores == 1, $"Expected 1 matched score (excluding OtherPlayer & Autoplay), got {scan.MatchedScores}.");
            Assert(scan.SkippedOtherPlayerScores == 1, $"Expected 1 skipped other-player score, got {scan.SkippedOtherPlayerScores}.");
            Assert(scan.SkippedAutomodScores == 1, $"Expected 1 skipped automod score, got {scan.SkippedAutomodScores}.");
            Assert(scan.ScoreCountsByPlayer["TestPlayer"] == 1, $"Automod scores must not be counted in ScoreCountsByPlayer (got {scan.ScoreCountsByPlayer["TestPlayer"]}).");
            Assert(scan.SummariesByMd5["md5_a"].LatestTimestampTicks == 638000000000000000L, "TargetPractice score timestamp mismatch.");
            Assert(scan.SummariesByMd5["md5_a"].GradeStd == ScoresDbService.GradeX, "TargetPractice SS grade mismatch.");

            // Legacy scoreVersion-gated OnlineScoreId fallback test (scoreVersion 20130101 -> 4-byte OnlineScoreId)
            var legacyPath = Path.Combine(tempDir, "scores_legacy.db");
            WriteSyntheticScoresDb(legacyPath, 20250107, new[]
            {
                ("md5_old", new[]
                {
                    new SyntheticScore(0, 20130101, "md5_old", "TestPlayer", 95, 5, 0, 10, 0, 0, 0, 635000000000000000L)
                })
            }, useScoreVersionForOnlineId: true);

            var legacyScan = ScoresDbService.ScanScoresDb(legacyPath, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "TestPlayer" });
            Assert(legacyScan.MatchedScores == 1 && legacyScan.SummariesByMd5["md5_old"].GradeStd == ScoresDbService.GradeS,
                "Legacy scoreVersion-gated scores.db fallback parser failed.");

            // Corrupt trailing bytes must throw InvalidDataException
            var corruptPath = Path.Combine(tempDir, "scores_corrupt.db");
            WriteSyntheticScoresDb(corruptPath, 20250107, new[]
            {
                ("md5_a", new[]
                {
                    new SyntheticScore(0, 20250107, "md5_a", "TestPlayer", 100, 0, 0, 0, 0, 0, 0, 638000000000000000L)
                })
            }, extraTrailingBytes: 5);

            bool threw = false;
            try
            {
                ScoresDbService.ScanScoresDb(corruptPath);
            }
            catch (InvalidDataException)
            {
                threw = true;
            }
            Assert(threw, "ScanScoresDb must throw InvalidDataException on trailing garbage bytes.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestFixUnplayedFromScoresInPlace()
    {
        var tempDir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(tempDir, "osu!.db");
            var scoresPath = Path.Combine(tempDir, "scores.db");
            var backupsDir = Path.Combine(tempDir, "backups");

            long t1 = new DateTime(2024, 5, 10, 12, 0, 0, DateTimeKind.Utc).Ticks;
            long t2 = new DateTime(2025, 1, 20, 8, 30, 0, DateTimeKind.Utc).Ticks;
            long tNewer = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

            WriteSyntheticOsuDb(dbPath, 20250107, new[]
            {
                // 0: Ranked std map wrongly marked IsUnplayed=true; player has HD SS (std) + S (taiko)
                new SyntheticBeatmap(100, 1001, "md5_fix_multi", 1000, "100 Artist - Map1", "a.osu", RankedStatus: 4, Mode: 0, IsUnplayed: true, LastPlayedTicks: 0),
                // 1: Unranked/practice mania diff wrongly marked IsUnplayed=true -> must ALSO be fixed (all beatmaps targeted)
                new SyntheticBeatmap(-1, -1, "md5_practice_mania", 2000, "Practice Folder", "p.osu", RankedStatus: 1, Mode: 3, IsUnplayed: true, LastPlayedTicks: 0),
                // 2: Only another player's replay exists -> must remain unplayed (pink)
                new SyntheticBeatmap(300, 3001, "md5_other_only", 3000, "300 Other Replay", "o.osu", RankedStatus: 4, Mode: 0, IsUnplayed: true, LastPlayedTicks: 0),
                // 3: Already played with better existing grade (XH) and newer LastPlayed -> must NOT downgrade
                new SyntheticBeatmap(400, 4001, "md5_already_better", 4000, "400 Better Map", "b.osu", RankedStatus: 4, Mode: 0, IsUnplayed: false, LastPlayedTicks: tNewer, GradeStd: ScoresDbService.GradeXH),
                // 4: Player has only a Relax score -> mark played & update LastPlayed, but keep GradeStd=9
                new SyntheticBeatmap(500, 5001, "md5_relax_only", 5000, "500 Relax Map", "r.osu", RankedStatus: 4, Mode: 0, IsUnplayed: true, LastPlayedTicks: 0),
                // 5: Played under previous username "OldPlayerName"
                new SyntheticBeatmap(600, 6001, "md5_old_name", 6000, "600 Old Name Map", "n.osu", RankedStatus: 4, Mode: 0, IsUnplayed: true, LastPlayedTicks: 0),
                // 6: Scatman-style case: IsUnplayed=true, NO entry in scores.db, but existing passing grades (C std, SS ctb) in osu!.db!
                new SyntheticBeatmap(18, 80, "md5_existing_grade_only", 7000, "Scatman John - Scatman", "scatman.osu", RankedStatus: 4, Mode: 0, IsUnplayed: true, LastPlayedTicks: t1, GradeStd: ScoresDbService.GradeC, GradeCtb: ScoresDbService.GradeX),
                // 7: IsUnplayed=true, LastPlayed>0, NO grades and NO scores.db entry -> must remain unplayed (pink)
                new SyntheticBeatmap(700, 7001, "md5_lastplayed_no_grade", 8000, "700 Quit Map", "q.osu", RankedStatus: 4, Mode: 0, IsUnplayed: true, LastPlayedTicks: t1)
            });

            WriteSyntheticScoresDb(scoresPath, 20250107, new[]
            {
                ("md5_fix_multi", new[]
                {
                    new SyntheticScore(0, 20250107, "md5_fix_multi", "TestPlayer", 200, 0, 0, 50, 0, 0, ScoresDbService.ModHidden, t1),
                    new SyntheticScore(1, 20250107, "md5_fix_multi", "TestPlayer", 95, 5, 0, 0, 0, 0, 0, t2),
                    new SyntheticScore(0, 20250107, "md5_fix_multi", "OtherGuy", 200, 0, 0, 50, 0, 0, 0, tNewer)
                }),
                ("md5_practice_mania", new[]
                {
                    new SyntheticScore(3, 20250107, "md5_practice_mania", "testplayer", 90, 0, 0, 8, 2, 0, ScoresDbService.ModFadeIn, t2)
                }),
                ("md5_other_only", new[]
                {
                    new SyntheticScore(0, 20250107, "md5_other_only", "OtherGuy", 100, 0, 0, 0, 0, 0, 0, t2)
                }),
                ("md5_already_better", new[]
                {
                    new SyntheticScore(0, 20250107, "md5_already_better", "TestPlayer", 85, 15, 0, 0, 0, 0, 0, t1)
                }),
                ("md5_relax_only", new[]
                {
                    new SyntheticScore(0, 20250107, "md5_relax_only", "TestPlayer", 200, 0, 0, 0, 0, 0, ScoresDbService.ModRelax, t1)
                }),
                ("md5_old_name", new[]
                {
                    new SyntheticScore(0, 20250107, "md5_old_name", "OldPlayerName", 100, 0, 0, 0, 0, 0, 0, t1)
                })
            });

            // 1. Dry run must not modify osu!.db or create backups
            var dryResult = OsuDbService.FixUnplayedFromScoresInPlace(dbPath, scoresPath, backupsDir, 5, dryRun: true, skipOsuRunningCheck: true);
            Assert(dryResult.BeatmapsUpdated == 4, $"Dry run expected 4 beatmaps to update, got {dryResult.BeatmapsUpdated}.");
            Assert(dryResult.UnplayedFixedCount == 4, $"Dry run expected 4 unplayed fixes, got {dryResult.UnplayedFixedCount}.");
            Assert(dryResult.UnplayedFixedFromScoresDbCount == 3, $"Dry run expected 3 fixes from scores.db, got {dryResult.UnplayedFixedFromScoresDbCount}.");
            Assert(dryResult.UnplayedFixedFromExistingGradeCount == 1, $"Dry run expected 1 fix from existing osu!.db grade, got {dryResult.UnplayedFixedFromExistingGradeCount}.");
            Assert(dryResult.LastPlayedUpdatedCount == 3, $"Dry run expected 3 LastPlayed updates, got {dryResult.LastPlayedUpdatedCount}.");
            Assert(dryResult.GradesRestoredCount == 3, $"Dry run expected 3 grade slots restored (std+taiko on #0, mania on #1), got {dryResult.GradesRestoredCount}.");
            Assert(OsuDbService.ListBackups(backupsDir).Count == 0, "Dry run must not create backups.");
            Assert(OsuDbService.ScanOsuDb(dbPath).Records[0].IsUnplayed, "Dry run must not modify osu!.db.");

            // 2. Real run (default = current player "TestPlayer" from osu!.db)
            var realResult = OsuDbService.FixUnplayedFromScoresInPlace(dbPath, scoresPath, backupsDir, 5, dryRun: false, skipOsuRunningCheck: true);
            Assert(realResult.BeatmapsUpdated == 4 && realResult.BackupPath is not null, "Real run must update 4 beatmaps and create a backup.");
            Assert(OsuDbService.ListBackups(backupsDir).Count == 1, "Expected 1 backup after repair.");

            var after = OsuDbService.ScanOsuDb(dbPath);
            // #0: repaired
            Assert(!after.Records[0].IsUnplayed, "Beatmap #0 must now be marked played (orange).");
            Assert(after.Records[0].LastPlayedTicks == t2, "Beatmap #0 LastPlayed must be max of TestPlayer's scores (not OtherGuy's).");
            Assert(after.Records[0].GradeStd == ScoresDbService.GradeXH, $"Beatmap #0 GradeStd expected XH(0), got {after.Records[0].GradeStd}.");
            Assert(after.Records[0].GradeTaiko == ScoresDbService.GradeS, $"Beatmap #0 GradeTaiko expected S(3), got {after.Records[0].GradeTaiko}.");
            Assert(after.Records[0].GradeCtb == ScoresDbService.GradeN && after.Records[0].GradeMania == ScoresDbService.GradeN, "Unplayed mode grades on #0 must remain GradeN.");

            // #1: unranked/practice mania diff repaired
            Assert(!after.Records[1].IsUnplayed, "Unranked practice diff #1 must be marked played.");
            Assert(after.Records[1].LastPlayedTicks == t2, "Beatmap #1 LastPlayed mismatch.");
            Assert(after.Records[1].GradeMania == ScoresDbService.GradeSH, $"Beatmap #1 GradeMania expected SH(1), got {after.Records[1].GradeMania}.");

            // #2: other player's replay only -> untouched
            Assert(after.Records[2].IsUnplayed && after.Records[2].LastPlayedTicks == 0 && after.Records[2].GradeStd == ScoresDbService.GradeN,
                "Beatmap #2 (other player only) must remain untouched.");

            // #3: already better grade & newer LastPlayed -> untouched
            Assert(!after.Records[3].IsUnplayed && after.Records[3].LastPlayedTicks == tNewer && after.Records[3].GradeStd == ScoresDbService.GradeXH,
                "Beatmap #3 must not downgrade existing grade or overwrite newer LastPlayed.");

            // #4: Relax score -> played + LastPlayed set, grade untouched
            Assert(!after.Records[4].IsUnplayed && after.Records[4].LastPlayedTicks == t1 && after.Records[4].GradeStd == ScoresDbService.GradeN,
                "Beatmap #4 (Relax only) should mark played/LastPlayed without setting a passing grade.");

            // #5: OldPlayerName untouched when using default player
            Assert(after.Records[5].IsUnplayed, "Beatmap #5 (OldPlayerName) should remain untouched without --player override.");

            // #6: Existing passing grade in osu!.db without local scores.db entry -> must be marked played (orange) while preserving LastPlayed & Grades
            Assert(!after.Records[6].IsUnplayed && after.Records[6].LastPlayedTicks == t1 &&
                   after.Records[6].GradeStd == ScoresDbService.GradeC && after.Records[6].GradeCtb == ScoresDbService.GradeX,
                "Beatmap #6 (existing osu!.db grade without scores.db entry) must be repaired to played (orange).");

            // #7: LastPlayed>0 without any grade or scores.db entry -> must remain unplayed (pink)
            Assert(after.Records[7].IsUnplayed, "Beatmap #7 (LastPlayed>0 with no grade and no score) must remain unplayed.");

            // 3. Second run must be idempotent (0 updates)
            var secondRun = OsuDbService.FixUnplayedFromScoresInPlace(dbPath, scoresPath, backupsDir, 5, dryRun: false, skipOsuRunningCheck: true);
            Assert(secondRun.BeatmapsUpdated == 0, $"Second run should be idempotent (0 updates), got {secondRun.BeatmapsUpdated}.");

            // 4. Explicit --player override picks up OldPlayerName too
            var overrideRun = OsuDbService.FixUnplayedFromScoresInPlace(
                dbPath,
                scoresPath,
                backupsDir,
                5,
                playerNamesOverride: new[] { "TestPlayer", "OldPlayerName" },
                dryRun: false,
                skipOsuRunningCheck: true);
            Assert(overrideRun.BeatmapsUpdated == 1, $"Override run expected 1 update (#5), got {overrideRun.BeatmapsUpdated}.");
            var afterOverride = OsuDbService.ScanOsuDb(dbPath);
            Assert(!afterOverride.Records[5].IsUnplayed && afterOverride.Records[5].GradeStd == ScoresDbService.GradeX,
                "Beatmap #5 should be repaired when OldPlayerName is included via override.");

            // 5. Restore original backup reverts everything
            OsuDbService.RestoreBackup(realResult.BackupPath!, dbPath, backupsDir, 5, skipOsuRunningCheck: true);
            var restored = OsuDbService.ScanOsuDb(dbPath);
            Assert(restored.Records[0].IsUnplayed && restored.Records[0].GradeStd == ScoresDbService.GradeN,
                "Restored osu!.db must match original unplayed state.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestResetUnscoredPlayedInPlace()
    {
        var tempDir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(tempDir, "osu!.db");
            var scoresPath = Path.Combine(tempDir, "scores.db");
            var backupsDir = Path.Combine(tempDir, "backups");
            long t1 = new DateTime(2025, 3, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

            WriteSyntheticOsuDb(dbPath, 20250107, new[]
            {
                // 0: Orange (played), NO grade, NO scores.db -> MUST reset to pink + LastPlayed=0
                new SyntheticBeatmap(10, 101, "md5_quit_only", 1000, "10 Quit Map", "a.osu", IsUnplayed: false, LastPlayedTicks: t1),
                // 1: Orange (played), NO grade, only OtherGuy in scores.db -> MUST reset to pink + LastPlayed=0
                new SyntheticBeatmap(20, 201, "md5_other_player_score", 2000, "20 Other Map", "b.osu", IsUnplayed: false, LastPlayedTicks: t1),
                // 2: Orange (played), NO grade in osu!.db yet, but TestPlayer HAS local score in scores.db -> MUST stay orange!
                new SyntheticBeatmap(30, 301, "md5_has_local_score", 3000, "30 Local Score Map", "c.osu", IsUnplayed: false, LastPlayedTicks: t1),
                // 3: Orange (played), HAS passing grade (A) in osu!.db, NO scores.db -> MUST stay orange!
                new SyntheticBeatmap(40, 401, "md5_has_online_grade", 4000, "40 Online Grade Map", "d.osu", IsUnplayed: false, LastPlayedTicks: t1, GradeStd: ScoresDbService.GradeA),
                // 4: Orange (played), only GradeF (8), NO scores.db -> MUST reset to pink + LastPlayed=0
                new SyntheticBeatmap(50, 501, "md5_fail_only", 5000, "50 Fail Map", "e.osu", IsUnplayed: false, LastPlayedTicks: t1, GradeStd: ScoresDbService.GradeF),
                // 5: Already pink (unplayed) -> ignored
                new SyntheticBeatmap(60, 601, "md5_already_pink", 6000, "60 Pink Map", "f.osu", IsUnplayed: true, LastPlayedTicks: 0)
            });

            WriteSyntheticScoresDb(scoresPath, 20250107, new[]
            {
                ("md5_other_player_score", new[]
                {
                    new SyntheticScore(0, 20250107, "md5_other_player_score", "OtherGuy", 100, 0, 0, 0, 0, 0, 0, t1)
                }),
                ("md5_has_local_score", new[]
                {
                    new SyntheticScore(0, 20250107, "md5_has_local_score", "TestPlayer", 100, 0, 0, 0, 0, 0, 0, t1)
                })
            });

            // 1. Dry run must not modify file or create backups
            var dry = OsuDbService.ResetUnscoredPlayedInPlace(dbPath, scoresPath, backupsDir, 5, dryRun: true, skipOsuRunningCheck: true);
            Assert(dry.TotalPlayedRecords == 5, $"Expected 5 played records, got {dry.TotalPlayedRecords}.");
            Assert(dry.BeatmapsReset == 3, $"Dry run expected 3 reset candidates, got {dry.BeatmapsReset}.");
            Assert(dry.LastPlayedClearedCount == 3, $"Dry run expected 3 LastPlayed clears, got {dry.LastPlayedClearedCount}.");
            Assert(OsuDbService.ListBackups(backupsDir).Count == 0, "Dry run must not create backups.");

            // 2. Cancelled via confirmCallback -> must not modify file or create backups
            var cancelled = OsuDbService.ResetUnscoredPlayedInPlace(
                dbPath, scoresPath, backupsDir, 5, dryRun: false, skipOsuRunningCheck: true, confirmCallback: _ => false);
            Assert(cancelled.BeatmapsReset == 0 && OsuDbService.ListBackups(backupsDir).Count == 0,
                "Cancelled reset must not modify osu!.db or create backups.");

            // 3. Real run
            var real = OsuDbService.ResetUnscoredPlayedInPlace(
                dbPath, scoresPath, backupsDir, 5, dryRun: false, skipOsuRunningCheck: true, confirmCallback: c => c == 3);
            Assert(real.BeatmapsReset == 3 && real.BackupPath is not null, "Real reset must update 3 beatmaps and create backup.");

            var after = OsuDbService.ScanOsuDb(dbPath);
            Assert(after.Records[0].IsUnplayed && after.Records[0].LastPlayedTicks == 0, "Beatmap #0 must be reset to pink with LastPlayed=0.");
            Assert(after.Records[1].IsUnplayed && after.Records[1].LastPlayedTicks == 0, "Beatmap #1 (other player only) must be reset to pink.");
            Assert(!after.Records[2].IsUnplayed && after.Records[2].LastPlayedTicks == t1, "Beatmap #2 (own local score) must stay orange.");
            Assert(!after.Records[3].IsUnplayed && after.Records[3].LastPlayedTicks == t1, "Beatmap #3 (existing passing grade) must stay orange.");
            Assert(after.Records[4].IsUnplayed && after.Records[4].LastPlayedTicks == 0, "Beatmap #4 (fail-only grade F) must be reset to pink.");
            Assert(after.Records[5].IsUnplayed, "Beatmap #5 must remain pink.");

            // 4. Idempotence & mutual consistency with FixUnplayedFromScoresInPlace
            var secondReset = OsuDbService.ResetUnscoredPlayedInPlace(dbPath, scoresPath, backupsDir, 5, dryRun: false, skipOsuRunningCheck: true);
            Assert(secondReset.BeatmapsReset == 0, "Second reset run must be idempotent.");

            var fixAfterReset = OsuDbService.FixUnplayedFromScoresInPlace(dbPath, scoresPath, backupsDir, 5, dryRun: true, skipOsuRunningCheck: true);
            Assert(fixAfterReset.UnplayedFixedCount == 0,
                $"fix-unplayed after reset-unscored must not flip any reset map back to orange (got {fixAfterReset.UnplayedFixedCount}).");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestPlayerSelectionChoiceParser()
    {
        var indexed = new[] { "MainUser", "AltUser", "FriendUser" };
        var defaults = new[] { "MainUser" };
        var all = new[] { "MainUser", "AltUser", "FriendUser", "HiddenUser" };

        // Empty input uses default
        var (c1, s1) = OsuBeatmapSync.Program.ParsePlayerSelectionChoice("", indexed, defaults, all);
        Assert(!c1 && s1 is not null && s1.SequenceEqual(new[] { "MainUser" }), "Empty input should select default player.");

        // Multiple indices (1,2)
        var (c2, s2) = OsuBeatmapSync.Program.ParsePlayerSelectionChoice("1, 2", indexed, defaults, all);
        Assert(!c2 && s2 is not null && s2.SequenceEqual(new[] { "MainUser", "AltUser" }), "'1, 2' should select MainUser and AltUser.");

        // Mix of index and explicit name (deduplicated)
        var (c3, s3) = OsuBeatmapSync.Program.ParsePlayerSelectionChoice("1, HiddenUser, mainuser", indexed, defaults, all);
        Assert(!c3 && s3 is not null && s3.SequenceEqual(new[] { "MainUser", "HiddenUser" }), "Mixed index + name should deduplicate cleanly.");

        // 'all' includes all known players (including non-indexed ones)
        var (c4, s4) = OsuBeatmapSync.Program.ParsePlayerSelectionChoice("all", indexed, defaults, all);
        Assert(!c4 && s4 is not null && s4.Count == 4, "'all' should select all known players.");

        // Cancel inputs
        var (c5, _) = OsuBeatmapSync.Program.ParsePlayerSelectionChoice("0", indexed, defaults, all);
        Assert(c5, "'0' must cancel.");
        var (c6, _) = OsuBeatmapSync.Program.ParsePlayerSelectionChoice("cancel", indexed, defaults, all);
        Assert(c6, "'cancel' must cancel.");

        // Out-of-range numeric index must return invalid (not cancelled, null list) so caller re-prompts
        var (c7, s7) = OsuBeatmapSync.Program.ParsePlayerSelectionChoice("99", indexed, defaults, all);
        Assert(!c7 && s7 is null, "Out-of-range number '99' must be rejected as invalid.");
    }

    private static void WriteZipEntry(ZipArchive za, string name, byte[] data)
    {
        var entry = za.CreateEntry(name, CompressionLevel.NoCompression);
        using var es = entry.Open();
        es.Write(data, 0, data.Length);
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
        string OsuFileName,
        byte RankedStatus = 4,
        byte Mode = 0,
        bool IsUnplayed = false,
        long LastPlayedTicks = 0,
        byte GradeStd = 9,
        byte GradeTaiko = 9,
        byte GradeCtb = 9,
        byte GradeMania = 9);

    private readonly record struct SyntheticScore(
        byte Mode,
        int ScoreVersion,
        string BeatmapMd5,
        string PlayerName,
        ushort Count300,
        ushort Count100,
        ushort Count50,
        ushort CountGeki,
        ushort CountKatu,
        ushort CountMiss,
        int Mods,
        long TimestampTicks);

    private static void WriteSyntheticScoresDb(
        string path,
        int dbVersion,
        (string BeatmapMd5, SyntheticScore[] Scores)[] beatmaps,
        bool useScoreVersionForOnlineId = false,
        int extraTrailingBytes = 0)
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.UTF8);

        bw.Write(dbVersion);
        bw.Write(beatmaps.Length);

        foreach (var (md5, scores) in beatmaps)
        {
            WriteOsuString(bw, md5);
            bw.Write(scores.Length);

            foreach (var s in scores)
            {
                bw.Write(s.Mode);
                bw.Write(s.ScoreVersion);
                WriteOsuString(bw, s.BeatmapMd5);
                WriteOsuString(bw, s.PlayerName);
                WriteOsuString(bw, "replay_md5");
                bw.Write(s.Count300);
                bw.Write(s.Count100);
                bw.Write(s.Count50);
                bw.Write(s.CountGeki);
                bw.Write(s.CountKatu);
                bw.Write(s.CountMiss);
                bw.Write(1000000); // TotalScore
                bw.Write((ushort)500); // MaxCombo
                bw.Write(s.CountMiss == 0); // PerfectCombo
                bw.Write(s.Mods);
                WriteOsuString(bw, ""); // LifeBarGraph
                bw.Write(s.TimestampTicks);
                bw.Write(-1); // ReplayLength (-1 in scores.db)

                int effectiveVersion = useScoreVersionForOnlineId ? s.ScoreVersion : dbVersion;
                if (effectiveVersion >= 20140721)
                {
                    bw.Write(1234567890L);
                }
                else if (effectiveVersion >= 20121008)
                {
                    bw.Write(123456);
                }

                if ((s.Mods & ScoresDbService.ModTargetPractice) != 0)
                {
                    bw.Write(12.34d);
                }
            }
        }

        for (int i = 0; i < extraTrailingBytes; i++)
        {
            bw.Write((byte)0xAA);
        }
    }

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
                ebw.Write(b.RankedStatus);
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
                ebw.Write(b.GradeStd); ebw.Write(b.GradeTaiko); ebw.Write(b.GradeCtb); ebw.Write(b.GradeMania);
                ebw.Write((short)0);
                ebw.Write(0.7f);
                ebw.Write(b.Mode);
                WriteOsuString(ebw, "");
                WriteOsuString(ebw, "");
                ebw.Write((short)0);
                WriteOsuString(ebw, "");
                ebw.Write(b.IsUnplayed);
                ebw.Write(b.LastPlayedTicks);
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
