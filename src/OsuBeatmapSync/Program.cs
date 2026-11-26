using System.Reflection;
using System.Text;
using OsuBeatmapSync.Config;
using OsuBeatmapSync.Models;
using OsuBeatmapSync.Services;
using OsuBeatmapSync.Utils;

namespace OsuBeatmapSync;

public static class Program
{
    private static readonly string AppVersion =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        var baseDir = FileUtils.GetAppBaseDirectory();
        var configPath = Path.Combine(baseDir, "config.json");
        var dataDir = Path.Combine(baseDir, "data");
        var downloadsDir = Path.Combine(baseDir, "downloads");
        var backupsDir = Path.Combine(baseDir, "backups");
        var logsDir = Path.Combine(baseDir, "logs");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            if (!cts.IsCancellationRequested)
            {
                e.Cancel = true;
                ConsoleUi.Warn("\nCancellation requested (Ctrl+C). Stopping safely...");
                cts.Cancel();
            }
        };

        try
        {
            if (args.Length > 0)
            {
                return await RunCliAsync(args, configPath, dataDir, downloadsDir, backupsDir, logsDir, cts.Token);
            }

            await RunInteractiveMenuAsync(configPath, dataDir, downloadsDir, backupsDir, logsDir, cts.Token);
            return 0;
        }
        catch (OperationCanceledException)
        {
            ConsoleUi.Warn("Operation cancelled by user.");
            return 130;
        }
        catch (Exception ex)
        {
            ConsoleUi.Error($"\n[Error] {ex.Message}");
            if (args.Length == 0)
            {
                ConsoleUi.PauseIfInteractive(true);
            }

            return 1;
        }
    }

    private static async Task<int> RunCliAsync(
        string[] args,
        string configPath,
        string dataDir,
        string downloadsDir,
        string backupsDir,
        string logsDir,
        CancellationToken ct)
    {
        var cmd = args[0].Trim().ToLowerInvariant();
        var flags = args.Skip(1).ToArray();

        switch (cmd)
        {
            case "-h":
            case "--help":
            case "help":
                PrintHelp();
                return 0;

            case "-v":
            case "--version":
            case "version":
                Console.WriteLine($"OsuBeatmapSync v{AppVersion}");
                return 0;

            case "setup":
            {
                var existing = AppConfig.Load(configPath);
                RunSetupWizard(existing, configPath);
                return 0;
            }

            case "update-catalog":
            {
                var config = LoadAndValidateConfig(configPath, requireOsuPaths: false, requireCredentials: true);
                bool full = flags.Any(f => f.Equals("--full", StringComparison.OrdinalIgnoreCase));
                using var api = new OsuApiClient(config.ClientId, config.ClientSecret);
                await CatalogService.UpdateCatalogAsync(api, dataDir, forceFullRebuild: full, ct);
                return 0;
            }

            case "analyze":
            {
                var config = LoadAndValidateConfig(configPath, requireOsuPaths: true, requireCredentials: false);
                bool skipCatalog = flags.Any(f => f.Equals("--skip-catalog", StringComparison.OrdinalIgnoreCase));
                await RunAnalyzeAsync(config, dataDir, skipCatalog, ct);
                return 0;
            }

            case "align":
            {
                var config = LoadAndValidateConfig(configPath, requireOsuPaths: true, requireCredentials: false);
                bool dryRun = flags.Any(f => f.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
                bool noDiskSync = flags.Any(f => f.Equals("--no-disk-sync", StringComparison.OrdinalIgnoreCase));
                bool skipCatalog = flags.Any(f => f.Equals("--skip-catalog", StringComparison.OrdinalIgnoreCase));
                await RunAlignAsync(config, dataDir, backupsDir, dryRun, noDiskSync, skipCatalog, ct);
                return 0;
            }

            case "sync":
            {
                var config = LoadAndValidateConfig(configPath, requireOsuPaths: true, requireCredentials: true);
                bool skipCatalog = flags.Any(f => f.Equals("--skip-catalog", StringComparison.OrdinalIgnoreCase));
                bool autoYes = flags.Any(f => f.Equals("--yes", StringComparison.OrdinalIgnoreCase) || f.Equals("-y", StringComparison.OrdinalIgnoreCase));
                int? limit = ParseIntOption(flags, "--limit");
                await RunSyncAsync(config, dataDir, downloadsDir, backupsDir, logsDir, skipCatalog, limit, isInteractive: !autoYes, ct);
                return 0;
            }

            case "restore":
            {
                var config = LoadAndValidateConfig(configPath, requireOsuPaths: false, requireCredentials: false);
                RunRestoreInteractive(config, backupsDir);
                return 0;
            }

            default:
                ConsoleUi.Error($"Unknown command: {cmd}");
                PrintHelp();
                return 1;
        }
    }

    private static async Task RunInteractiveMenuAsync(
        string configPath,
        string dataDir,
        string downloadsDir,
        string backupsDir,
        string logsDir,
        CancellationToken ct)
    {
        var config = AppConfig.Load(configPath);
        if (!File.Exists(configPath) || !config.HasValidOsuPaths(out _) || !config.HasValidCredentials())
        {
            ConsoleUi.Header($"osu! Beatmap Sync & Order Aligner v{AppVersion} - First-Time Setup");
            RunSetupWizard(config, configPath);
        }

        while (!ct.IsCancellationRequested)
        {
            config = AppConfig.Load(configPath);
            ConsoleUi.Header($"osu! Beatmap Sync & Order Aligner (v{AppVersion})");
            Console.WriteLine($"  osu! folder : {config.OsuDirectory}");
            Console.WriteLine($"  Songs dir   : {config.ResolveSongsDirectory()}");
            Console.WriteLine($"  Modes       : {string.Join(", ", config.Modes)}");
            Console.WriteLine($"  Statuses    : {string.Join(", ", config.Statuses)}");
            Console.WriteLine($"  No-Video    : {(config.NoVideo ? "Yes" : "No")} | Concurrency: {config.MaxConcurrency}");
            Console.WriteLine("----------------------------------------------------------");
            Console.WriteLine("  [1] Align beatmap order (Date Added -> Ranked Date)");
            Console.WriteLine("  [2] Download missing / new beatmaps");
            Console.WriteLine("  [3] Analyze library status (owned / missing / out-of-order)");
            Console.WriteLine("  [4] Update / rebuild beatmap catalog");
            Console.WriteLine("  [5] Restore osu!.db from backup");
            Console.WriteLine("  [6] Settings / Re-run setup wizard");
            Console.WriteLine("  [0] Exit");
            Console.WriteLine();
            Console.Write("Select an option: ");

            var choice = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(choice))
            {
                continue;
            }

            try
            {
                switch (choice)
                {
                    case "1":
                        await RunAlignAsync(config, dataDir, backupsDir, dryRun: false, noDiskSync: false, skipCatalog: false, ct);
                        ConsoleUi.PauseIfInteractive(true);
                        break;

                    case "2":
                        await RunSyncAsync(config, dataDir, downloadsDir, backupsDir, logsDir, skipCatalog: false, limit: null, isInteractive: true, ct);
                        ConsoleUi.PauseIfInteractive(true);
                        break;

                    case "3":
                        await RunAnalyzeAsync(config, dataDir, skipCatalog: false, ct);
                        ConsoleUi.PauseIfInteractive(true);
                        break;

                    case "4":
                    {
                        bool full = ConsoleUi.PromptYesNo("Rebuild the entire catalog from scratch? (No = fast incremental update)", defaultYes: false);
                        EnsureCredentials(config);
                        using var api = new OsuApiClient(config.ClientId, config.ClientSecret);
                        await CatalogService.UpdateCatalogAsync(api, dataDir, forceFullRebuild: full, ct);
                        ConsoleUi.Success("Catalog update finished.");
                        ConsoleUi.PauseIfInteractive(true);
                        break;
                    }

                    case "5":
                        RunRestoreInteractive(config, backupsDir);
                        ConsoleUi.PauseIfInteractive(true);
                        break;

                    case "6":
                        RunSetupWizard(config, configPath);
                        ConsoleUi.PauseIfInteractive(true);
                        break;

                    case "0":
                    case "q":
                    case "exit":
                        return;

                    default:
                        ConsoleUi.Warn("Invalid choice. Please enter a number from 0 to 6.");
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                ConsoleUi.Warn("\nAction cancelled.");
                return;
            }
            catch (Exception ex)
            {
                ConsoleUi.Error($"\n[Error] {ex.Message}");
                ConsoleUi.PauseIfInteractive(true);
            }
        }
    }

    private static async Task RunAlignAsync(
        AppConfig config,
        string dataDir,
        string backupsDir,
        bool dryRun,
        bool noDiskSync,
        bool skipCatalog,
        CancellationToken ct)
    {
        EnsureOsuPaths(config);
        await EnsureCatalogReadyAsync(config, dataDir, skipCatalog, ct);

        ConsoleUi.Section("Aligning Beatmap Order (Date Added -> Official Ranked Date)");
        var catalogPath = CatalogService.GetCatalogPath(dataDir);
        var sortedCatalog = CatalogService.LoadSortedCatalog(
            catalogPath,
            config.GetTargetModeInts(),
            config.GetTargetStatuses());

        Console.WriteLine($"Target catalog sets ({string.Join(", ", config.Modes)} | {string.Join(", ", config.Statuses)}): {sortedCatalog.Count:N0}");

        int updated = OsuDbService.AlignAllInPlace(
            sortedCatalog,
            config.ResolveOsuDbPath(),
            config.ResolveSongsDirectory(),
            backupsDir,
            config.BackupRetentionCount,
            updateDiskTimestamps: config.UpdateDiskTimestamps && !noDiskSync,
            dryRun: dryRun);

        if (!dryRun)
        {
            ConsoleUi.Success(updated > 0
                ? $"\nDone! Aligned {updated:N0} beatmap entries in osu!.db. Launch osu! (do NOT press F5) to see the updated order."
                : "\nDone! Your library is already aligned in chronological Ranked order.");
        }
    }

    private static async Task RunAnalyzeAsync(AppConfig config, string dataDir, bool skipCatalog, CancellationToken ct)
    {
        EnsureOsuPaths(config);
        await EnsureCatalogReadyAsync(config, dataDir, skipCatalog, ct);

        ConsoleUi.Section("Analyzing Local osu! Library");
        var catalogPath = CatalogService.GetCatalogPath(dataDir);
        var sortedCatalog = CatalogService.LoadSortedCatalog(
            catalogPath,
            config.GetTargetModeInts(),
            config.GetTargetStatuses());

        var result = LibraryAnalyzer.Analyze(sortedCatalog, config.ResolveOsuDbPath());

        Console.WriteLine("==========================================================");
        Console.WriteLine($"  Target modes / statuses : {string.Join(", ", config.Modes)} / {string.Join(", ", config.Statuses)}");
        Console.WriteLine($"  Catalog beatmapsets     : {result.TotalCatalogSets:N0}");
        Console.WriteLine($"  Owned beatmapsets       : {result.OwnedSetsCount:N0}");
        Console.WriteLine($"  Missing beatmapsets     : {result.MissingSets.Count:N0}");
        Console.WriteLine($"  Out-of-order owned sets : {result.OutOfOrderCount:N0}");
        Console.WriteLine($"  Total diffs in osu!.db  : {result.TotalDbRecords:N0}");
        Console.WriteLine("==========================================================");

        if (result.MissingSets.Count > 0)
        {
            var previewCount = Math.Min(10, result.MissingSets.Count);
            Console.WriteLine($"\nMost recent {previewCount} missing beatmapsets:");
            foreach (var m in result.MissingSets.TakeLast(previewCount).Reverse())
            {
                Console.WriteLine($"  [{m.Status}] Set {m.Id} ({m.RankedDate}): {m.Artist} - {m.Title}");
            }
        }
    }

    private static async Task RunSyncAsync(
        AppConfig config,
        string dataDir,
        string downloadsDir,
        string backupsDir,
        string logsDir,
        bool skipCatalog,
        int? limit,
        bool isInteractive,
        CancellationToken ct)
    {
        EnsureOsuPaths(config);
        EnsureCredentials(config);

        using var api = new OsuApiClient(config.ClientId, config.ClientSecret);

        if (!skipCatalog || !File.Exists(CatalogService.GetCatalogPath(dataDir)))
        {
            ConsoleUi.Section("Step 1/4: Updating Official Beatmap Catalog");
            await CatalogService.UpdateCatalogAsync(api, dataDir, forceFullRebuild: false, ct);
        }

        ConsoleUi.Section("Step 2/4: Scanning osu!.db for Missing Beatmapsets");
        var catalogPath = CatalogService.GetCatalogPath(dataDir);
        var sortedCatalog = CatalogService.LoadSortedCatalog(
            catalogPath,
            config.GetTargetModeInts(),
            config.GetTargetStatuses());

        var analysis = LibraryAnalyzer.Analyze(sortedCatalog, config.ResolveOsuDbPath());
        Console.WriteLine($"Owned: {analysis.OwnedSetsCount:N0} / {analysis.TotalCatalogSets:N0} | Missing: {analysis.MissingSets.Count:N0} | Out-of-order: {analysis.OutOfOrderCount:N0}");

        if (analysis.MissingSets.Count == 0)
        {
            ConsoleUi.Success("\nNo missing beatmapsets found! You own every target beatmapset.");
            if (analysis.OutOfOrderCount > 0)
            {
                if (!OsuDbService.IsOsuRunning())
                {
                    if (!isInteractive || ConsoleUi.PromptYesNo("Some sets are out of Ranked order. Align osu!.db now?", defaultYes: true))
                    {
                        OsuDbService.AlignAllInPlace(
                            sortedCatalog,
                            config.ResolveOsuDbPath(),
                            config.ResolveSongsDirectory(),
                            backupsDir,
                            config.BackupRetentionCount,
                            config.UpdateDiskTimestamps);
                    }
                }
                else
                {
                    ConsoleUi.Warn("osu! is currently running. Close osu! and run 'align' to fix the ordering.");
                }
            }

            return;
        }

        var targets = analysis.MissingSets;
        if (limit.HasValue && limit.Value > 0 && limit.Value < targets.Count)
        {
            targets = targets.Take(limit.Value).ToList();
            ConsoleUi.Info($"Limiting this batch to {targets.Count:N0} beatmapsets (--limit).");
        }
        else if (isInteractive && targets.Count > 50)
        {
            ConsoleUi.Warn($"\nFound {targets.Count:N0} missing beatmapsets.");
            Console.WriteLine("Downloading thousands of beatmaps can take significant disk space and mirror bandwidth.");
            var input = ConsoleUi.Prompt(
                "Enter how many sets to download now (Enter = all, 0 = cancel, or a number like 100)",
                targets.Count.ToString());

            if (int.TryParse(input, out var chosen))
            {
                if (chosen <= 0)
                {
                    ConsoleUi.Info("Download cancelled.");
                    return;
                }

                if (chosen < targets.Count)
                {
                    targets = targets.Take(chosen).ToList();
                }
            }
        }

        ConsoleUi.Section($"Step 3/4: Downloading {targets.Count:N0} Missing Beatmapsets");
        using var downloader = new MirrorDownloader();
        await downloader.DownloadAllAsync(
            targets,
            downloadsDir,
            logsDir,
            config.NoVideo,
            config.MaxConcurrency,
            ct);

        ConsoleUi.Section("Step 4/4: Verifying Official MD5 Checksums & Staging into Songs");
        var targetTicks = CatalogService.ComputeTargetTimestampsTicks(sortedCatalog);
        var (staged, _, _, failed) = await OszVerifierService.VerifyRepairAndStageAllAsync(
            targets,
            targetTicks,
            downloadsDir,
            config.ResolveSongsDirectory(),
            api,
            downloader,
            config.NoVideo,
            config.RemoveExistingFolderOnRepair,
            ct);

        // Clean up temporary .osz files that were successfully staged into Songs
        var songsDir = config.ResolveSongsDirectory();
        foreach (var set in targets)
        {
            var fname = FileUtils.BuildOszFileName(set.Id, set.Artist, set.Title);
            if (File.Exists(Path.Combine(songsDir, fname)))
            {
                FileUtils.SafeDeleteFile(Path.Combine(downloadsDir, fname));
            }
        }

        ConsoleUi.Success($"\nStaged {staged:N0} verified .osz beatmapsets into: {songsDir}");
        if (failed > 0)
        {
            ConsoleUi.Warn($"Failed sets: {failed:N0} (check logs/download.log and logs/failed_sets.txt).");
        }

        ConsoleUi.Warn("\nNext steps:");
        Console.WriteLine("  1. Launch osu! and enter Song Select so osu! extracts and imports the new .osz files.");
        Console.WriteLine("  2. Close osu! and run [1] Align beatmap order (or 'OsuBeatmapSync align').");
    }

    private static async Task EnsureCatalogReadyAsync(AppConfig config, string dataDir, bool skipCatalog, CancellationToken ct)
    {
        var catalogPath = CatalogService.GetCatalogPath(dataDir);
        var catalogExists = File.Exists(catalogPath);

        if (skipCatalog && catalogExists)
        {
            return;
        }

        if (!config.HasValidCredentials())
        {
            if (catalogExists)
            {
                ConsoleUi.Warn("No osu! API credentials configured; using existing local catalog.jsonl.");
                return;
            }

            throw new InvalidOperationException(
                "No local catalog found and osu! API v2 credentials are not configured. Run 'setup' first.");
        }

        ConsoleUi.Section("Updating Official Beatmap Catalog");
        using var api = new OsuApiClient(config.ClientId, config.ClientSecret);
        await CatalogService.UpdateCatalogAsync(api, dataDir, forceFullRebuild: false, ct);
    }

    private static void RunRestoreInteractive(AppConfig config, string backupsDir)
    {
        ConsoleUi.Section("Restore osu!.db from Backup");
        var backups = OsuDbService.ListBackups(backupsDir);
        if (backups.Count == 0)
        {
            ConsoleUi.Warn($"No backup files found in: {backupsDir}");
            return;
        }

        for (int i = 0; i < backups.Count; i++)
        {
            var b = backups[i];
            Console.WriteLine($"  [{i + 1}] {b.Name}  ({b.Length / 1048576.0:N2} MB, {b.LastWriteTime:yyyy-MM-dd HH:mm:ss})");
        }

        Console.WriteLine("  [0] Cancel");
        var input = ConsoleUi.Prompt("Select backup number to restore", "0");
        if (!int.TryParse(input, out var idx) || idx < 1 || idx > backups.Count)
        {
            ConsoleUi.Info("Restore cancelled.");
            return;
        }

        var selected = backups[idx - 1];
        var dbPath = config.ResolveOsuDbPath();
        if (string.IsNullOrWhiteSpace(dbPath))
        {
            throw new InvalidOperationException("osu!.db path is not configured. Run setup first.");
        }

        if (!ConsoleUi.PromptYesNo($"Overwrite {dbPath} with {selected.Name}?", defaultYes: false))
        {
            ConsoleUi.Info("Restore cancelled.");
            return;
        }

        OsuDbService.RestoreBackup(selected.FullName, dbPath, backupsDir, config.BackupRetentionCount);
        ConsoleUi.Success($"Successfully restored osu!.db from {selected.Name}!");
    }

    private static void RunSetupWizard(AppConfig config, string configPath)
    {
        Console.WriteLine("This wizard will configure your osu! folder, API credentials, and sync preferences.");
        Console.WriteLine("All settings are saved locally to config.json (never uploaded anywhere).\n");

        // 1. osu! directory
        var detectedOsu = !string.IsNullOrWhiteSpace(config.OsuDirectory)
            ? config.OsuDirectory
            : OsuPathDetector.DetectOsuDirectory() ?? "";

        if (!string.IsNullOrEmpty(detectedOsu))
        {
            ConsoleUi.Success($"Auto-detected osu! folder: {detectedOsu}");
        }

        while (true)
        {
            var osuDir = ConsoleUi.Prompt("osu!stable installation folder (containing osu!.db)", detectedOsu);
            osuDir = osuDir.Trim('"');
            if (OsuPathDetector.IsValidOsuDirectory(osuDir))
            {
                config.OsuDirectory = osuDir;
                break;
            }

            ConsoleUi.Warn($"Could not find osu!.db inside '{osuDir}'. Please enter a valid osu! folder.");
        }

        // Optional custom Songs folder
        var detectedSongs = !string.IsNullOrWhiteSpace(config.SongsDirectory)
            ? config.SongsDirectory
            : OsuPathDetector.ReadBeatmapDirectoryFromCfg(config.OsuDirectory)
              ?? Path.Combine(config.OsuDirectory, "Songs");

        var songsInput = ConsoleUi.Prompt("Songs folder (press Enter to use detected path)", detectedSongs).Trim('"');
        if (!string.Equals(songsInput, Path.Combine(config.OsuDirectory, "Songs"), StringComparison.OrdinalIgnoreCase))
        {
            config.SongsDirectory = songsInput;
        }
        else
        {
            config.SongsDirectory = "";
        }

        // 2. osu! API v2 OAuth2 credentials
        Console.WriteLine();
        ConsoleUi.Info("osu! API v2 OAuth2 Credentials (required to fetch Ranked dates & official checksums):");
        Console.WriteLine("  1. Open https://osu.ppy.sh/home/account/edit");
        Console.WriteLine("  2. Scroll down to 'OAuth' -> click 'New OAuth Application'");
        Console.WriteLine("  3. Enter any Application Name (leave Callback URL blank) -> Register");
        Console.WriteLine("  4. Copy the Client ID and Client Secret below.\n");

        config.ClientId = ConsoleUi.Prompt("osu! OAuth Client ID", config.ClientId);
        config.ClientSecret = ConsoleUi.Prompt("osu! OAuth Client Secret", config.ClientSecret);

        // 3. Modes & Statuses
        Console.WriteLine();
        var defaultModes = string.Join(",", config.Modes);
        var modesInput = ConsoleUi.Prompt(
            "Target game modes (comma-separated: osu, taiko, fruits, mania)",
            defaultModes);
        config.Modes = modesInput
            .Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .ToList();

        bool includeLoved = ConsoleUi.PromptYesNo(
            "Include Loved beatmaps in addition to Ranked & Approved?",
            defaultYes: config.Statuses.Contains("loved", StringComparer.OrdinalIgnoreCase));
        config.Statuses = includeLoved
            ? new List<string> { "ranked", "approved", "loved" }
            : new List<string> { "ranked", "approved" };

        // 4. Download options
        config.NoVideo = ConsoleUi.PromptYesNo("Download beatmaps WITHOUT video (saves bandwidth & disk space)?", config.NoVideo);

        var concStr = ConsoleUi.Prompt("Parallel download workers (1-4)", config.MaxConcurrency.ToString());
        if (int.TryParse(concStr, out var conc))
        {
            config.MaxConcurrency = Math.Clamp(conc, 1, 4);
        }

        config.Save(configPath);
        ConsoleUi.Success($"\nConfiguration saved to: {configPath}");
    }

    private static AppConfig LoadAndValidateConfig(string configPath, bool requireOsuPaths, bool requireCredentials)
    {
        var config = AppConfig.Load(configPath);
        if (requireOsuPaths) EnsureOsuPaths(config);
        if (requireCredentials) EnsureCredentials(config);
        return config;
    }

    private static void EnsureOsuPaths(AppConfig config)
    {
        if (!config.HasValidOsuPaths(out var err))
        {
            throw new InvalidOperationException($"{err} Run 'OsuBeatmapSync setup' to configure your osu! paths.");
        }
    }

    private static void EnsureCredentials(AppConfig config)
    {
        if (!config.HasValidCredentials())
        {
            throw new InvalidOperationException(
                "osu! API v2 Client ID / Client Secret are not configured. Run 'OsuBeatmapSync setup' or set OSU_CLIENT_ID / OSU_CLIENT_SECRET.");
        }
    }

    private static int? ParseIntOption(string[] flags, string name)
    {
        for (int i = 0; i < flags.Length; i++)
        {
            if (flags[i].Equals(name, StringComparison.OrdinalIgnoreCase) && i + 1 < flags.Length)
            {
                if (int.TryParse(flags[i + 1], out var val))
                {
                    return val;
                }
            }
            else if (flags[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(flags[i][(name.Length + 1)..], out var val))
                {
                    return val;
                }
            }
        }

        return null;
    }

    private static void PrintHelp()
    {
        Console.WriteLine($"OsuBeatmapSync v{AppVersion} - osu! Beatmap Downloader & Ranked Order Aligner");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  OsuBeatmapSync                     Launch interactive menu (recommended)");
        Console.WriteLine("  OsuBeatmapSync setup               Run interactive configuration wizard");
        Console.WriteLine("  OsuBeatmapSync align [options]     Align Date Added order in osu!.db to official Ranked dates");
        Console.WriteLine("  OsuBeatmapSync sync [options]      Download, MD5-verify, and stage missing beatmaps into Songs");
        Console.WriteLine("  OsuBeatmapSync analyze [options]   Check owned, missing, and out-of-order beatmapset counts");
        Console.WriteLine("  OsuBeatmapSync update-catalog      Update local beatmap catalog from osu! API v2");
        Console.WriteLine("  OsuBeatmapSync restore             Restore osu!.db from an automatic backup");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --dry-run          (align) Preview changes without modifying osu!.db");
        Console.WriteLine("  --no-disk-sync     (align) Update osu!.db only; skip updating .osu/folder timestamps on disk");
        Console.WriteLine("  --limit N          (sync) Download at most N missing beatmapsets in this run");
        Console.WriteLine("  --yes, -y          (sync) Skip interactive confirmation prompts");
        Console.WriteLine("  --skip-catalog     (align/sync/analyze) Skip osu! API catalog update and use local catalog.jsonl");
        Console.WriteLine("  --full             (update-catalog) Force a complete catalog rebuild from scratch");
    }
}
