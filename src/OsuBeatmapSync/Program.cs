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
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.3.0";

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        // Extract optional global --lang <auto|en|ja> and --base-dir <dir> flags before dispatching commands
        var (langOverride, baseDirOverride, remainingArgs) = ExtractGlobalOptions(args);
        var baseDir = !string.IsNullOrWhiteSpace(baseDirOverride)
            ? Path.GetFullPath(baseDirOverride.Trim().Trim('"')).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : FileUtils.GetAppBaseDirectory();
        var configPath = Path.Combine(baseDir, "config.json");
        var dataDir = Path.Combine(baseDir, "data");
        var downloadsDir = Path.Combine(baseDir, "downloads");
        var backupsDir = Path.Combine(baseDir, "backups");
        var logsDir = Path.Combine(baseDir, "logs");

        var initialConfig = AppConfig.Load(configPath);
        Loc.ApplyLanguage(!string.IsNullOrWhiteSpace(langOverride) ? langOverride : initialConfig.Language);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            if (!cts.IsCancellationRequested)
            {
                e.Cancel = true;
                ConsoleUi.Warn(Loc.T(
                    "\nCancellation requested (Ctrl+C). Stopping safely...",
                    "\n中断が要求されました (Ctrl+C)。安全に停止しています..."));
                cts.Cancel();
            }
        };

        try
        {
            if (remainingArgs.Length > 0)
            {
                return await RunCliAsync(remainingArgs, configPath, dataDir, downloadsDir, backupsDir, logsDir, cts.Token);
            }

            await RunInteractiveMenuAsync(configPath, dataDir, downloadsDir, backupsDir, logsDir, cts.Token);
            return 0;
        }
        catch (OperationCanceledException)
        {
            ConsoleUi.Warn(Loc.T("Operation cancelled by user.", "処理をキャンセルしました。"));
            return 130;
        }
        catch (Exception ex)
        {
            ConsoleUi.Error($"\n[Error] {ex.Message}");
            if (remainingArgs.Length == 0)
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
                if (config.HasValidOsuPaths(out _))
                {
                    await CatalogService.BackfillMissingSetsFromDbAsync(
                        api,
                        dataDir,
                        config.ResolveOsuDbPath(),
                        config.GetTargetModeInts(),
                        config.GetTargetStatuses(),
                        ct);
                }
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

            case "update":
            {
                var config = LoadAndValidateConfig(configPath, requireOsuPaths: true, requireCredentials: true);
                bool skipCatalog = flags.Any(f => f.Equals("--skip-catalog", StringComparison.OrdinalIgnoreCase));
                bool dryRun = flags.Any(f => f.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
                bool autoYes = flags.Any(f => f.Equals("--yes", StringComparison.OrdinalIgnoreCase) || f.Equals("-y", StringComparison.OrdinalIgnoreCase));
                int? limit = ParseIntOption(flags, "--limit");
                await RunUpdateOutdatedAsync(config, dataDir, downloadsDir, backupsDir, logsDir, skipCatalog, dryRun, limit, isInteractive: !autoYes, ct);
                return 0;
            }

            case "fix-unplayed":
            {
                var config = LoadAndValidateConfig(configPath, requireOsuPaths: true, requireCredentials: false);
                bool dryRun = flags.Any(f => f.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
                var playerOverrides = ParseStringListOption(flags, "--player");
                RunFixUnplayed(config, backupsDir, dryRun, playerOverrides, isInteractive: false);
                return 0;
            }

            case "reset-unscored":
            {
                var config = LoadAndValidateConfig(configPath, requireOsuPaths: true, requireCredentials: false);
                bool dryRun = flags.Any(f => f.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
                bool autoYes = flags.Any(f => f.Equals("--yes", StringComparison.OrdinalIgnoreCase) || f.Equals("-y", StringComparison.OrdinalIgnoreCase));
                var playerOverrides = ParseStringListOption(flags, "--player");
                RunResetUnscored(config, backupsDir, dryRun, playerOverrides, isInteractive: !autoYes);
                return 0;
            }

            case "restore":
            {
                var config = LoadAndValidateConfig(configPath, requireOsuPaths: false, requireCredentials: false);
                RunRestoreInteractive(config, backupsDir);
                return 0;
            }

            default:
                ConsoleUi.Error(Loc.T($"Unknown command: {cmd}", $"不明なコマンドです: {cmd}"));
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
            ConsoleUi.Header(Loc.T(
                $"osu! Beatmap Sync & Order Aligner v{AppVersion} - First-Time Setup",
                $"osu! 譜面同期・Ranked順整列ツール v{AppVersion} - 初回セットアップ"));
            RunSetupWizard(config, configPath);
        }

        while (!ct.IsCancellationRequested)
        {
            config = AppConfig.Load(configPath);
            var dbPathInfo = config.ResolveOsuDbPath();
            var dbSizeLabel = File.Exists(dbPathInfo)
                ? FormatFileSize(new FileInfo(dbPathInfo).Length)
                : Loc.T("NOT FOUND", "見つかりません");

            ConsoleUi.Header(Loc.T(
                $"osu! Beatmap Sync & Order Aligner (v{AppVersion})",
                $"osu! 譜面同期・Ranked順整列ツール (v{AppVersion})"));
            Console.WriteLine(Loc.T($"  osu! folder : {config.OsuDirectory}", $"  osu! フォルダ : {config.OsuDirectory}"));
            Console.WriteLine(Loc.T($"  osu!.db     : {dbPathInfo} ({dbSizeLabel})", $"  osu!.db       : {dbPathInfo} ({dbSizeLabel})"));
            Console.WriteLine(Loc.T($"  Songs dir   : {config.ResolveSongsDirectory()}", $"  Songs フォルダ: {config.ResolveSongsDirectory()}"));
            Console.WriteLine(Loc.T($"  Modes       : {string.Join(", ", config.Modes)}", $"  対象モード    : {string.Join(", ", config.Modes)}"));
            Console.WriteLine(Loc.T($"  Statuses    : {string.Join(", ", config.Statuses)}", $"  対象ステータス: {string.Join(", ", config.Statuses)}"));
            Console.WriteLine(Loc.T(
                $"  No-Video    : {(config.NoVideo ? "Yes" : "No")} | Concurrency: {config.MaxConcurrency} | Lang: {config.Language}",
                $"  動画なしDL    : {(config.NoVideo ? "はい" : "いいえ")} | 並列数: {config.MaxConcurrency} | 言語: {config.Language}"));

            if (File.Exists(dbPathInfo) && new FileInfo(dbPathInfo).Length < 1024)
            {
                ConsoleUi.Warn(Loc.T(
                    "  [Warning] osu!.db is unusually small (< 1 KB). Check [9] Settings if your osu! is installed elsewhere!",
                    "  [警告] osu!.db が極端に小さい (< 1 KB) です。別フォルダに osu! がある場合は [9] 設定を確認してください！"));
            }

            Console.WriteLine("----------------------------------------------------------");
            Console.WriteLine(Loc.T("  [1] Align beatmap order (Date Added -> Ranked Date)", "  [1] 並び順を整列する（Date Added → 公式 Ranked 日時順）"));
            Console.WriteLine(Loc.T("  [2] Download missing / new beatmaps", "  [2] 未所持・新着譜面をダウンロードする"));
            Console.WriteLine(Loc.T("  [3] Update outdated owned beatmaps (keeps local/practice diffs)", "  [3] 更新がある所持譜面を最新にする（自作・練習用差分は保護）"));
            Console.WriteLine(Loc.T("  [4] Fix unplayed (pink) status & grades (scores.db + existing grades)", "  [4] プレイ済み譜面の未プレイ(ピンク)表示・ランクを修復する（scores.db＋既存ランク）"));
            Console.WriteLine(Loc.T("  [5] Reset unscored played (orange) beatmaps back to unplayed (pink)", "  [5] スコア・ランクがないオレンジ譜面を未プレイ(ピンク)に戻す"));
            Console.WriteLine(Loc.T("  [6] Analyze library status (owned / missing / outdated / out-of-order)", "  [6] 所持状況を確認する（所持数・未所持数・更新あり・順序ズレ）"));
            Console.WriteLine(Loc.T("  [7] Update / rebuild beatmap catalog", "  [7] 公式譜面カタログを更新・再構築する"));
            Console.WriteLine(Loc.T("  [8] Restore osu!.db from backup", "  [8] バックアップから osu!.db を復元する"));
            Console.WriteLine(Loc.T("  [9] Settings / Re-run setup wizard", "  [9] 設定を変更する（セットアップ再実行）"));
            Console.WriteLine(Loc.T("  [0] Exit", "  [0] 終了"));
            Console.WriteLine();
            Console.Write(Loc.T("Select an option: ", "番号を選択してください: "));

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
                        await RunUpdateOutdatedAsync(config, dataDir, downloadsDir, backupsDir, logsDir, skipCatalog: false, dryRun: false, limit: null, isInteractive: true, ct);
                        ConsoleUi.PauseIfInteractive(true);
                        break;

                    case "4":
                        RunFixUnplayed(config, backupsDir, dryRun: false, playerOverrides: null, isInteractive: true);
                        ConsoleUi.PauseIfInteractive(true);
                        break;

                    case "5":
                        RunResetUnscored(config, backupsDir, dryRun: false, playerOverrides: null, isInteractive: true);
                        ConsoleUi.PauseIfInteractive(true);
                        break;

                    case "6":
                        await RunAnalyzeAsync(config, dataDir, skipCatalog: false, ct);
                        ConsoleUi.PauseIfInteractive(true);
                        break;

                    case "7":
                    {
                        bool full = ConsoleUi.PromptYesNo(
                            Loc.T(
                                "Rebuild the entire catalog from scratch? (No = fast incremental update)",
                                "カタログを最初から全件作り直しますか？（No = 高速な差分更新）"),
                            defaultYes: false);
                        EnsureCredentials(config);
                        using var api = new OsuApiClient(config.ClientId, config.ClientSecret);
                        await CatalogService.UpdateCatalogAsync(api, dataDir, forceFullRebuild: full, ct);
                        if (config.HasValidOsuPaths(out _))
                        {
                            await CatalogService.BackfillMissingSetsFromDbAsync(
                                api,
                                dataDir,
                                config.ResolveOsuDbPath(),
                                config.GetTargetModeInts(),
                                config.GetTargetStatuses(),
                                ct);
                        }
                        ConsoleUi.Success(Loc.T("Catalog update finished.", "カタログの更新が完了しました。"));
                        ConsoleUi.PauseIfInteractive(true);
                        break;
                    }

                    case "8":
                        RunRestoreInteractive(config, backupsDir);
                        ConsoleUi.PauseIfInteractive(true);
                        break;

                    case "9":
                        RunSetupWizard(config, configPath);
                        ConsoleUi.PauseIfInteractive(true);
                        break;

                    case "0":
                    case "q":
                    case "exit":
                        return;

                    default:
                        ConsoleUi.Warn(Loc.T(
                            "Invalid choice. Please enter a number from 0 to 9.",
                            "無効な入力です。0〜9 の番号を入力してください。"));
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                ConsoleUi.Warn(Loc.T("\nAction cancelled.", "\n処理をキャンセルしました。"));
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

        ConsoleUi.Section(Loc.T(
            "Aligning Beatmap Order (Date Added -> Official Ranked Date)",
            "譜面の並び順を整列しています（Date Added → 公式 Ranked 日時順）"));
        var catalogPath = CatalogService.GetCatalogPath(dataDir);
        var sortedCatalog = CatalogService.LoadSortedCatalog(
            catalogPath,
            config.GetTargetModeInts(),
            config.GetTargetStatuses());

        Console.WriteLine(Loc.T(
            $"Target catalog sets ({string.Join(", ", config.Modes)} | {string.Join(", ", config.Statuses)}): {sortedCatalog.Count:N0}",
            $"対象カタログ譜面数 ({string.Join(", ", config.Modes)} | {string.Join(", ", config.Statuses)}): {sortedCatalog.Count:N0} セット"));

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
                ? Loc.T(
                    $"\nDone! Aligned {updated:N0} beatmap entries in osu!.db. Launch osu! (do NOT press F5) to see the updated order.",
                    $"\n完了しました！osu!.db の {updated:N0} 件を整列しました。osu! を起動するとそのまま反映されます（※F5 は押さないでください）。")
                : Loc.T(
                    "\nDone! Your library is already aligned in chronological Ranked order.",
                    "\n完了しました！すべての対象譜面はすでに正確な Ranked 日時順に整列されています。"));
        }
    }

    private static (bool Cancelled, IReadOnlyCollection<string>? Players) ResolveInteractivePlayerOverride(
        string dbPath,
        string scoresDbPath,
        IReadOnlyCollection<string>? playerOverrides,
        bool allowPrompt)
    {
        if (!allowPrompt || (playerOverrides is not null && playerOverrides.Count > 0) || !File.Exists(scoresDbPath))
        {
            return (false, playerOverrides);
        }

        var quickScan = OsuDbService.ScanOsuDb(dbPath);
        var currentPlayer = (quickScan.PlayerName ?? "").Trim();
        var scoreCounts = ScoresDbService.ScanScoresDb(scoresDbPath, allowedPlayerNames: null).ScoreCountsByPlayer;

        var otherPlayers = scoreCounts
            .Where(kv => string.IsNullOrEmpty(currentPlayer) ||
                         !kv.Key.Equals(currentPlayer, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // If we have a logged-in player and NO other player names exist in scores.db, proceed without prompting.
        if (!string.IsNullOrEmpty(currentPlayer) && otherPlayers.Count == 0)
        {
            return (false, playerOverrides);
        }

        const int maxDisplayed = 10;
        var indexedPlayers = new List<string>();
        var allPlayerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(currentPlayer))
        {
            indexedPlayers.Add(currentPlayer);
            allPlayerNames.Add(currentPlayer);
            ConsoleUi.Info(Loc.T(
                $"Found scores from other player name(s) in scores.db besides '{currentPlayer}':",
                $"scores.db 内に現在のプレイヤー ({currentPlayer}) 以外のスコアが見つかりました:"));

            int currentCount = scoreCounts
                .Where(kv => kv.Key.Equals(currentPlayer, StringComparison.OrdinalIgnoreCase))
                .Sum(kv => kv.Value);
            Console.WriteLine(Loc.T(
                $"  [1] {currentPlayer} ({currentCount:N0} scores) [Current player]",
                $"  [1] {currentPlayer} ({currentCount:N0} scores) [現在のプレイヤー]"));
        }
        else
        {
            ConsoleUi.Warn(Loc.T(
                "osu!.db does not contain a logged-in player name.",
                "osu!.db にログイン済みプレイヤー名が記録されていません。"));
            if (otherPlayers.Count > 0)
            {
                Console.WriteLine(Loc.T(
                    "Player name(s) found in scores.db:",
                    "scores.db 内で見つかったプレイヤー名:"));
            }
        }

        foreach (var kv in otherPlayers)
        {
            allPlayerNames.Add(kv.Key);
            if (indexedPlayers.Count < maxDisplayed)
            {
                indexedPlayers.Add(kv.Key);
                Console.WriteLine($"  [{indexedPlayers.Count}] {kv.Key} ({kv.Value:N0} scores)");
            }
        }

        int hiddenCount = otherPlayers.Count - (indexedPlayers.Count - (string.IsNullOrEmpty(currentPlayer) ? 0 : 1));
        if (hiddenCount > 0)
        {
            Console.WriteLine(Loc.T(
                $"  ... and {hiddenCount:N0} more player name(s)",
                $"  ... 他 {hiddenCount:N0} 件のプレイヤー名"));
        }

        var defaultPlayers = !string.IsNullOrEmpty(currentPlayer)
            ? new List<string> { currentPlayer }
            : (indexedPlayers.Count > 0 ? new List<string> { indexedPlayers[0] } : new List<string>());
        var defaultDisplay = defaultPlayers.Count > 0 ? "1" : "";

        while (true)
        {
            var promptLabel = !string.IsNullOrEmpty(currentPlayer)
                ? Loc.T(
                    $"Select player(s) to include (Enter = {currentPlayer} only / numbers or names comma-separated e.g. 1,2 / 'all' / 0 = cancel)",
                    $"対象にするプレイヤーを選択してください (Enter = {currentPlayer} のみ / 番号または名前をカンマ区切り 例: 1,2 / 'all' = 全員 / 0 = 中止)")
                : Loc.T(
                    "Select player(s) to include (number(s) or name(s) comma-separated / 'all' / 0 = cancel)",
                    "対象にするプレイヤーを選択してください (番号または名前をカンマ区切り / 'all' = 全員 / 0 = 中止)");

            var raw = ConsoleUi.Prompt(promptLabel, defaultDisplay);
            var (cancelled, selected) = ParsePlayerSelectionChoice(raw, indexedPlayers, defaultPlayers, allPlayerNames);
            if (cancelled)
            {
                return (true, null);
            }

            if (selected is { Count: > 0 })
            {
                return (false, selected);
            }

            ConsoleUi.Warn(Loc.T(
                $"Invalid selection. Enter numbers between 1 and {indexedPlayers.Count}, player name(s), 'all', or 0 to cancel.",
                $"無効な入力です。1〜{indexedPlayers.Count} の番号、プレイヤー名、'all'、または中止する場合は 0 を入力してください。"));
        }
    }

    private static void RunFixUnplayed(
        AppConfig config,
        string backupsDir,
        bool dryRun,
        IReadOnlyCollection<string>? playerOverrides,
        bool isInteractive)
    {
        EnsureOsuPaths(config);
        if (!dryRun && OsuDbService.IsOsuRunning())
        {
            throw new InvalidOperationException(Loc.T(
                "osu! is currently running! osu! overwrites osu!.db on exit, so please close osu! before repairing osu!.db.",
                "osu! が起動中です！osu! 終了時に osu!.db が上書きされてしまうため、先に osu! を終了してから実行してください。"));
        }

        var dbPath = config.ResolveOsuDbPath();
        var scoresDbPath = config.ResolveScoresDbPath();

        ConsoleUi.Section(Loc.T(
            "Repairing Played Status, LastPlayed & Grades (scores.db + existing osu!.db grades)",
            "scores.db と osu!.db 既存ランクからプレイ済み表示（オレンジ化）・最終プレイ日時・ランクを修復しています"));

        var (cancelled, effectivePlayers) = ResolveInteractivePlayerOverride(
            dbPath,
            scoresDbPath,
            playerOverrides,
            allowPrompt: isInteractive && !dryRun);
        if (cancelled)
        {
            ConsoleUi.Info(Loc.T("Repair cancelled.", "修復をキャンセルしました。"));
            return;
        }

        var result = OsuDbService.FixUnplayedFromScoresInPlace(
            dbPath,
            scoresDbPath,
            backupsDir,
            config.BackupRetentionCount,
            playerNamesOverride: effectivePlayers,
            dryRun: dryRun);

        if (!dryRun)
        {
            ConsoleUi.Success(result.BeatmapsUpdated > 0
                ? Loc.T(
                    $"\nDone! Repaired {result.BeatmapsUpdated:N0} beatmap(s) in osu!.db (Unplayed -> Played: {result.UnplayedFixedCount:N0} [scores.db: {result.UnplayedFixedFromScoresDbCount:N0}, existing grade: {result.UnplayedFixedFromExistingGradeCount:N0}], LastPlayed: {result.LastPlayedUpdatedCount:N0}, Grades: {result.GradesRestoredCount:N0}). Launch osu! (do NOT press F5) to see the restored status.",
                    $"\n完了しました！osu!.db の {result.BeatmapsUpdated:N0} 件を修復しました（未プレイ→プレイ済み: {result.UnplayedFixedCount:N0} [scores.db 由来: {result.UnplayedFixedFromScoresDbCount:N0}, 既存ランク由来: {result.UnplayedFixedFromExistingGradeCount:N0}] / 最終プレイ日時: {result.LastPlayedUpdatedCount:N0} / ランク表示: {result.GradesRestoredCount:N0}）。osu! を起動するとそのまま反映されます（※F5 は押さないでください）。")
                : Loc.T(
                    "\nDone! All beatmaps with scores or grades are already marked as played with up-to-date grades.",
                    "\n完了しました！スコアまたはランク記録がある譜面はすでにすべてプレイ済み・最新ランク状態です。"));
        }
    }

    private static void RunResetUnscored(
        AppConfig config,
        string backupsDir,
        bool dryRun,
        IReadOnlyCollection<string>? playerOverrides,
        bool isInteractive)
    {
        EnsureOsuPaths(config);
        if (!dryRun && OsuDbService.IsOsuRunning())
        {
            throw new InvalidOperationException(Loc.T(
                "osu! is currently running! osu! overwrites osu!.db on exit, so please close osu! before modifying osu!.db.",
                "osu! が起動中です！osu! 終了時に osu!.db が上書きされてしまうため、先に osu! を終了してから実行してください。"));
        }

        var dbPath = config.ResolveOsuDbPath();
        var scoresDbPath = config.ResolveScoresDbPath();

        ConsoleUi.Section(Loc.T(
            "Resetting Unscored Played (Orange) Beatmaps Back to Unplayed (Pink)",
            "スコア・ランク記録がないオレンジ譜面を未プレイ（ピンク）状態へ戻しています"));

        var (cancelled, effectivePlayers) = ResolveInteractivePlayerOverride(
            dbPath,
            scoresDbPath,
            playerOverrides,
            allowPrompt: isInteractive && !dryRun);
        if (cancelled)
        {
            ConsoleUi.Info(Loc.T("Reset cancelled.", "リセットをキャンセルしました。"));
            return;
        }

        Func<int, bool>? confirmCallback = isInteractive
            ? count => ConsoleUi.PromptYesNo(
                Loc.T(
                    $"Reset {count:N0} orange beatmap(s) that have NO local score and NO grade back to unplayed (pink)?",
                    $"ローカルスコアもランク記録もないオレンジ譜面 {count:N0} 件を未プレイ（ピンク）に戻しますか？"),
                defaultYes: false)
            : null;

        var result = OsuDbService.ResetUnscoredPlayedInPlace(
            dbPath,
            scoresDbPath,
            backupsDir,
            config.BackupRetentionCount,
            playerNamesOverride: effectivePlayers,
            dryRun: dryRun,
            confirmCallback: confirmCallback);

        if (!dryRun && result.BeatmapsReset > 0)
        {
            ConsoleUi.Success(Loc.T(
                $"\nDone! Reset {result.BeatmapsReset:N0} unscored beatmap(s) back to unplayed (pink) in osu!.db. Launch osu! (do NOT press F5) to see the changes.",
                $"\n完了しました！スコア・ランク記録のない {result.BeatmapsReset:N0} 件を未プレイ（ピンク）に戻しました。osu! を起動するとそのまま反映されます（※F5 は押さないでください）。"));
        }
    }

    private static async Task RunAnalyzeAsync(AppConfig config, string dataDir, bool skipCatalog, CancellationToken ct)
    {
        EnsureOsuPaths(config);
        await EnsureCatalogReadyAsync(config, dataDir, skipCatalog, ct);

        ConsoleUi.Section(Loc.T("Analyzing Local osu! Library", "ローカル osu! ライブラリを解析しています"));
        var catalogPath = CatalogService.GetCatalogPath(dataDir);
        var targetModes = config.GetTargetModeInts();
        var targetStatuses = config.GetTargetStatuses();
        var sortedCatalog = CatalogService.LoadSortedCatalog(
            catalogPath,
            targetModes,
            targetStatuses);

        var result = LibraryAnalyzer.Analyze(sortedCatalog, config.ResolveOsuDbPath(), targetModes, targetStatuses);

        Console.WriteLine("==========================================================");
        Console.WriteLine(Loc.T(
            $"  Target modes / statuses : {string.Join(", ", config.Modes)} / {string.Join(", ", config.Statuses)}",
            $"  対象モード / ステータス : {string.Join(", ", config.Modes)} / {string.Join(", ", config.Statuses)}"));
        Console.WriteLine(Loc.T($"  Catalog beatmapsets     : {result.TotalCatalogSets:N0}", $"  カタログ総セット数      : {result.TotalCatalogSets:N0}"));
        Console.WriteLine(Loc.T($"  Owned beatmapsets       : {result.OwnedSetsCount:N0}", $"  所持済みセット数        : {result.OwnedSetsCount:N0}"));
        Console.WriteLine(Loc.T($"  Missing beatmapsets     : {result.MissingSets.Count:N0}", $"  未所持セット数          : {result.MissingSets.Count:N0}"));
        Console.WriteLine(Loc.T($"  Outdated owned sets     : {result.OutdatedSets.Count:N0}", $"  更新ありの所持セット数  : {result.OutdatedSets.Count:N0}"));
        Console.WriteLine(Loc.T($"  Out-of-order owned sets : {result.OutOfOrderCount:N0}", $"  並び順ズレのあるセット数: {result.OutOfOrderCount:N0}"));
        Console.WriteLine(Loc.T($"  Total diffs in osu!.db  : {result.TotalDbRecords:N0}", $"  osu!.db 内の総難易度数  : {result.TotalDbRecords:N0}"));
        Console.WriteLine("==========================================================");

        if (result.MissingSets.Count > 0)
        {
            var previewCount = Math.Min(10, result.MissingSets.Count);
            Console.WriteLine(Loc.T(
                $"\nMost recent {previewCount} missing beatmapsets:",
                $"\n直近の未所持譜面（最新 {previewCount} 件）:"));
            foreach (var m in result.MissingSets.TakeLast(previewCount).Reverse())
            {
                Console.WriteLine($"  [{m.Status}] Set {m.Id} ({m.RankedDate}): {m.Artist} - {m.Title}");
            }
        }

        if (result.OutdatedSets.Count > 0)
        {
            var previewCount = Math.Min(10, result.OutdatedSets.Count);
            Console.WriteLine(Loc.T(
                $"\nMost recent {previewCount} outdated owned beatmapsets (run [3] Update to refresh):",
                $"\n直近の更新あり所持譜面（最新 {previewCount} 件 / [3] で最新化できます）:"));
            foreach (var o in result.OutdatedSets.TakeLast(previewCount).Reverse())
            {
                Console.WriteLine($"  [{o.Set.Status}] Set {o.Set.Id} ({o.MatchedTargetDiffs}/{o.TotalTargetDiffs} diffs up-to-date): {o.Set.Artist} - {o.Set.Title}");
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
            ConsoleUi.Section(Loc.T(
                "Step 1/4: Updating Official Beatmap Catalog",
                "Step 1/4: 公式譜面カタログを更新しています"));
            await CatalogService.UpdateCatalogAsync(api, dataDir, forceFullRebuild: false, ct);
            await CatalogService.BackfillMissingSetsFromDbAsync(
                api,
                dataDir,
                config.ResolveOsuDbPath(),
                config.GetTargetModeInts(),
                config.GetTargetStatuses(),
                ct);
        }

        ConsoleUi.Section(Loc.T(
            "Step 2/4: Scanning osu!.db for Missing Beatmapsets",
            "Step 2/4: osu!.db をスキャンして未所持譜面を検出しています"));
        var catalogPath = CatalogService.GetCatalogPath(dataDir);
        var targetModes = config.GetTargetModeInts();
        var targetStatuses = config.GetTargetStatuses();
        var sortedCatalog = CatalogService.LoadSortedCatalog(
            catalogPath,
            targetModes,
            targetStatuses);

        var dbPath = config.ResolveOsuDbPath();
        var songsDirCheck = config.ResolveSongsDirectory();
        var analysis = LibraryAnalyzer.Analyze(sortedCatalog, dbPath, targetModes, targetStatuses);
        Console.WriteLine(Loc.T(
            $"osu!.db : {dbPath} ({analysis.TotalDbRecords:N0} diffs)",
            $"osu!.db : {dbPath} ({analysis.TotalDbRecords:N0} 難易度)"));
        Console.WriteLine(Loc.T(
            $"Owned   : {analysis.OwnedSetsCount:N0} / {analysis.TotalCatalogSets:N0} | Missing: {analysis.MissingSets.Count:N0} | Outdated: {analysis.OutdatedSets.Count:N0} | Out-of-order: {analysis.OutOfOrderCount:N0}",
            $"所持済み: {analysis.OwnedSetsCount:N0} / {analysis.TotalCatalogSets:N0} | 未所持: {analysis.MissingSets.Count:N0} | 更新あり: {analysis.OutdatedSets.Count:N0} | 順序ズレ: {analysis.OutOfOrderCount:N0}"));

        if (analysis.OwnedSetsCount == 0 &&
            Directory.Exists(songsDirCheck) &&
            Directory.EnumerateDirectories(songsDirCheck).Any())
        {
            ConsoleUi.Warn(Loc.T(
                "\n[Warning] 0 owned beatmapsets matched in osu!.db, but your Songs folder is NOT empty!\n" +
                "          Your config.json may be pointing to an old or empty osu!.db.\n" +
                "          Please check [9] Settings and confirm the correct osu! folder before downloading.",
                "\n[警告] osu!.db から所持済み譜面が 0 件と判定されましたが、Songs フォルダには譜面が存在します！\n" +
                "       古い・空の osu!.db を参照している可能性があります。\n" +
                "       ダウンロードする前に [9] 設定 で正しい osu! フォルダを確認してください。"));
        }

        if (analysis.MissingSets.Count == 0)
        {
            ConsoleUi.Success(Loc.T(
                "\nNo missing beatmapsets found! You own every target beatmapset.",
                "\n未所持譜面はありません！対象譜面はすべて所持しています。"));
            if (analysis.OutOfOrderCount > 0)
            {
                if (!OsuDbService.IsOsuRunning())
                {
                    if (!isInteractive || ConsoleUi.PromptYesNo(
                            Loc.T(
                                "Some sets are out of Ranked order. Align osu!.db now?",
                                "並び順にズレがある譜面が見つかりました。今すぐ osu!.db を整列しますか？"),
                            defaultYes: true))
                    {
                        OsuDbService.AlignAllInPlace(
                            sortedCatalog,
                            dbPath,
                            songsDirCheck,
                            backupsDir,
                            config.BackupRetentionCount,
                            config.UpdateDiskTimestamps);
                    }
                }
                else
                {
                    ConsoleUi.Warn(Loc.T(
                        "osu! is currently running. Close osu! and run 'align' to fix the ordering.",
                        "osu! が起動中です。osu! を終了してから [1] 並び順を整列する を実行してください。"));
                }
            }

            return;
        }

        var targets = analysis.MissingSets;
        var previewCount = Math.Min(5, targets.Count);
        Console.WriteLine(Loc.T(
            $"\nMost recent {previewCount} missing beatmapset(s):",
            $"\n直近の未所持譜面（最新 {previewCount} 件）:"));
        foreach (var m in targets.TakeLast(previewCount).Reverse())
        {
            Console.WriteLine($"  [{m.Status}] Set {m.Id} ({m.RankedDate}): {m.Artist} - {m.Title}");
        }

        if (limit.HasValue && limit.Value > 0 && limit.Value < targets.Count)
        {
            targets = targets.Take(limit.Value).ToList();
            ConsoleUi.Info(Loc.T(
                $"\nLimiting this batch to {targets.Count:N0} missing beatmapset(s) (--limit).",
                $"\n今回のダウンロード上限を {targets.Count:N0} セットに制限します (--limit)。"));
        }
        else if (isInteractive)
        {
            bool defaultToCancel = targets.Count >= 500;
            Console.WriteLine();
            if (defaultToCancel)
            {
                ConsoleUi.Warn(Loc.T(
                    $"Found {targets.Count:N0} missing beatmapsets.",
                    $"未所持譜面が {targets.Count:N0} セット見つかりました。"));
                Console.WriteLine(Loc.T(
                    "Downloading this many beatmaps will use significant disk space and mirror bandwidth.",
                    "大量の譜面ダウンロードには大きなディスク容量と時間がかかります。"));
                Console.WriteLine(Loc.T(
                    "Enter a batch limit (e.g. 100), 'all' to download all missing sets, or 0/n/Enter to cancel.",
                    "件数指定（例: 100）、全未所持DLなら 'all'、中止するなら 0 / n / Enter を入力してください。"));
            }
            else
            {
                ConsoleUi.Info(Loc.T(
                    $"Found {targets.Count:N0} missing beatmapset(s) to download.",
                    $"ダウンロード対象の未所持譜面が {targets.Count:N0} セット見つかりました。"));
            }

            while (true)
            {
                var promptLabel = defaultToCancel
                    ? Loc.T(
                        "How many missing sets to download? (number / 'all' / 0 or Enter = cancel)",
                        "何セットダウンロードしますか？ (件数 / 'all' / 0 または Enter で中止)")
                    : Loc.T(
                        $"How many missing sets to download? (Enter = all {targets.Count:N0} missing, 0/n = cancel, or a number)",
                        $"何セットダウンロードしますか？ (Enter = 未所持 {targets.Count:N0} 件すべて, 0/n = 中止, または件数指定)");
                var defaultVal = defaultToCancel ? "0" : targets.Count.ToString();
                var input = ConsoleUi.Prompt(promptLabel, defaultVal);

                var parsed = ParseSyncBatchChoice(input, targets.Count, defaultToCancel);
                if (parsed is null)
                {
                    ConsoleUi.Warn(Loc.T(
                        "Invalid input. Enter a positive number, 'all', or '0' / 'n' to cancel.",
                        "無効な入力です。正の整数、'all'、または中止する場合は '0' / 'n' を入力してください。"));
                    continue;
                }

                if (parsed.Value <= 0)
                {
                    ConsoleUi.Info(Loc.T("Download cancelled.", "ダウンロードをキャンセルしました。"));
                    return;
                }

                if (parsed.Value < targets.Count)
                {
                    targets = targets.Take(parsed.Value).ToList();
                }

                break;
            }
        }

        ConsoleUi.Section(Loc.T(
            $"Step 3/4: Downloading {targets.Count:N0} Missing Beatmapsets",
            $"Step 3/4: 未所持譜面 {targets.Count:N0} セットをダウンロードしています"));
        using var downloader = new MirrorDownloader();
        await downloader.DownloadAllAsync(
            targets,
            downloadsDir,
            logsDir,
            config.NoVideo,
            config.MaxConcurrency,
            ct);

        ConsoleUi.Section(Loc.T(
            "Step 4/4: Verifying Official MD5 Checksums & Staging into Songs",
            "Step 4/4: 公式 MD5 チェックサム検証・修復および Songs への配置"));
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

        ConsoleUi.Success(Loc.T(
            $"\nStaged {staged:N0} verified .osz beatmapsets into: {songsDir}",
            $"\n検証済みの {staged:N0} セットの .osz を配置しました: {songsDir}"));
        if (failed > 0)
        {
            ConsoleUi.Warn(Loc.T(
                $"Failed sets: {failed:N0} (check logs/download.log and logs/failed_sets.txt).",
                $"失敗したセット: {failed:N0} 件（logs/download.log と logs/failed_sets.txt を確認してください）。"));
        }

        ConsoleUi.Warn(Loc.T("\nNext steps:", "\n次の手順:"));
        Console.WriteLine(Loc.T(
            "  1. Launch osu! and enter Song Select so osu! extracts and imports the new .osz files.",
            "  1. osu! を起動して Song Select（Play）画面を開き、新しい .osz を展開・登録させます。"));
        Console.WriteLine(Loc.T(
            "  2. Close osu! and run [1] Align beatmap order (or 'OsuBeatmapSync align').",
            "  2. 展開が終わったら osu! を終了し、[1] 並び順を整列する を実行してください。"));
    }

    private static async Task RunUpdateOutdatedAsync(
        AppConfig config,
        string dataDir,
        string downloadsDir,
        string backupsDir,
        string logsDir,
        bool skipCatalog,
        bool dryRun,
        int? limit,
        bool isInteractive,
        CancellationToken ct)
    {
        EnsureOsuPaths(config);
        if (!dryRun)
        {
            EnsureCredentials(config);
            if (OsuDbService.IsOsuRunning())
            {
                throw new InvalidOperationException(Loc.T(
                    "osu! is currently running! Please close osu! before updating existing beatmaps so Songs folders can be safely replaced.",
                    "osu! が起動中です！既存譜面フォルダを安全に更新するため、先に osu! を終了してから実行してください。"));
            }
        }

        using var api = config.HasValidCredentials()
            ? new OsuApiClient(config.ClientId, config.ClientSecret)
            : null;

        if (!skipCatalog || !File.Exists(CatalogService.GetCatalogPath(dataDir)))
        {
            if (api is null)
            {
                if (!File.Exists(CatalogService.GetCatalogPath(dataDir)))
                {
                    EnsureCredentials(config);
                }
            }
            else
            {
                ConsoleUi.Section(Loc.T(
                    "Step 1/4: Updating Official Beatmap Catalog (including post-rank updates)",
                    "Step 1/4: 公式譜面カタログを更新しています（事後更新チェック含む）"));
                await CatalogService.UpdateCatalogAsync(api, dataDir, forceFullRebuild: false, ct);
                await CatalogService.BackfillMissingSetsFromDbAsync(
                    api,
                    dataDir,
                    config.ResolveOsuDbPath(),
                    config.GetTargetModeInts(),
                    config.GetTargetStatuses(),
                    ct);
            }
        }

        ConsoleUi.Section(Loc.T(
            "Step 2/4: Scanning osu!.db for Outdated Owned Beatmapsets",
            "Step 2/4: osu!.db をスキャンして更新がある所持譜面を検出しています"));
        var catalogPath = CatalogService.GetCatalogPath(dataDir);
        var targetModes = config.GetTargetModeInts();
        var targetStatuses = config.GetTargetStatuses();
        var sortedCatalog = CatalogService.LoadSortedCatalog(catalogPath, targetModes, targetStatuses);

        var dbPath = config.ResolveOsuDbPath();
        var songsDir = config.ResolveSongsDirectory();
        var analysis = LibraryAnalyzer.Analyze(sortedCatalog, dbPath, targetModes, targetStatuses);

        Console.WriteLine(Loc.T(
            $"osu!.db  : {dbPath} ({analysis.TotalDbRecords:N0} diffs)",
            $"osu!.db  : {dbPath} ({analysis.TotalDbRecords:N0} 難易度)"));
        Console.WriteLine(Loc.T(
            $"Owned    : {analysis.OwnedSetsCount:N0} / {analysis.TotalCatalogSets:N0} | Outdated: {analysis.OutdatedSets.Count:N0} | Missing: {analysis.MissingSets.Count:N0}",
            $"所持済み : {analysis.OwnedSetsCount:N0} / {analysis.TotalCatalogSets:N0} | 更新あり: {analysis.OutdatedSets.Count:N0} | 未所持: {analysis.MissingSets.Count:N0}"));

        if (analysis.OutdatedSets.Count == 0)
        {
            ConsoleUi.Success(Loc.T(
                "\nAll owned target beatmapsets are already up-to-date with the official catalog!",
                "\n所持している対象譜面はすべて公式カタログの最新状態です！"));
            ConsoleUi.Info(Loc.T(
                "Tip: If your local catalog.jsonl was built a long time ago, run [7] Rebuild catalog (--full) once to refresh all historical checksums.",
                "ヒント: 既存の catalog.jsonl をかなり前に作成した場合は、[7] カタログ再構築（--full）を一度実行すると過去の事後更新も漏れなく検出できます。"));
            return;
        }

        var targets = analysis.OutdatedSets;
        var previewCount = Math.Min(10, targets.Count);
        Console.WriteLine(Loc.T(
            $"\nMost recent {previewCount} outdated owned beatmapset(s):",
            $"\n直近の更新対象譜面（最新 {previewCount} 件）:"));
        foreach (var o in targets.TakeLast(previewCount).Reverse())
        {
            Console.WriteLine($"  [{o.Set.Status}] Set {o.Set.Id} ({o.MatchedTargetDiffs}/{o.TotalTargetDiffs} diffs up-to-date): {o.Set.Artist} - {o.Set.Title}");
        }

        if (dryRun)
        {
            ConsoleUi.Info(Loc.T(
                $"\n[Dry Run] Found {targets.Count:N0} outdated beatmapset(s). No files were downloaded or modified.",
                $"\n[Dry Run] 更新が必要な譜面が {targets.Count:N0} セット見つかりました（ファイルのダウンロード・変更は行っていません）。"));
            return;
        }

        if (limit.HasValue && limit.Value > 0 && limit.Value < targets.Count)
        {
            targets = targets.Take(limit.Value).ToList();
            ConsoleUi.Info(Loc.T(
                $"\nLimiting this batch to {targets.Count:N0} outdated beatmapset(s) (--limit).",
                $"\n今回の更新上限を {targets.Count:N0} セットに制限します (--limit)。"));
        }
        else if (isInteractive)
        {
            bool defaultToCancel = targets.Count >= 500;
            Console.WriteLine();
            ConsoleUi.Info(Loc.T(
                "Local / practice .osu diffs and extra local assets in existing folders are automatically preserved.",
                "※ 既存フォルダ内の自作・練習用 .osu 差分や独自音声などのローカル追加ファイルは自動的に新 .osz へ引き継ぎ保護されます。"));

            if (defaultToCancel)
            {
                ConsoleUi.Warn(Loc.T(
                    $"Found {targets.Count:N0} outdated beatmapsets.",
                    $"更新が必要な譜面が {targets.Count:N0} セット見つかりました。"));
                Console.WriteLine(Loc.T(
                    "Enter a batch limit (e.g. 100), 'all' to update all outdated sets, or 0/n/Enter to cancel.",
                    "件数指定（例: 100）、全件更新なら 'all'、中止するなら 0 / n / Enter を入力してください。"));
            }
            else
            {
                ConsoleUi.Info(Loc.T(
                    $"Found {targets.Count:N0} outdated beatmapset(s) to update.",
                    $"更新対象の譜面が {targets.Count:N0} セット見つかりました。"));
            }

            while (true)
            {
                var promptLabel = defaultToCancel
                    ? Loc.T(
                        "How many outdated sets to update? (number / 'all' / 0 or Enter = cancel)",
                        "何セット更新しますか？ (件数 / 'all' / 0 または Enter で中止)")
                    : Loc.T(
                        $"How many outdated sets to update? (Enter = all {targets.Count:N0}, 0/n = cancel, or a number)",
                        $"何セット更新しますか？ (Enter = 更新あり {targets.Count:N0} 件すべて, 0/n = 中止, または件数指定)");
                var defaultVal = defaultToCancel ? "0" : targets.Count.ToString();
                var input = ConsoleUi.Prompt(promptLabel, defaultVal);

                var parsed = ParseSyncBatchChoice(input, targets.Count, defaultToCancel);
                if (parsed is null)
                {
                    ConsoleUi.Warn(Loc.T(
                        "Invalid input. Enter a positive number, 'all', or '0' / 'n' to cancel.",
                        "無効な入力です。正の整数、'all'、または中止する場合は '0' / 'n' を入力してください。"));
                    continue;
                }

                if (parsed.Value <= 0)
                {
                    ConsoleUi.Info(Loc.T("Update cancelled.", "更新をキャンセルしました。"));
                    return;
                }

                if (parsed.Value < targets.Count)
                {
                    targets = targets.Take(parsed.Value).ToList();
                }

                break;
            }
        }

        ConsoleUi.Section(Loc.T(
            $"Step 3/4: Downloading Latest Archives for {targets.Count:N0} Outdated Beatmapset(s)",
            $"Step 3/4: 更新対象 {targets.Count:N0} セットの最新アーカイブをダウンロードしています"));
        using var downloader = new MirrorDownloader();
        await downloader.DownloadAllAsync(
            targets.Select(t => t.Set).ToList(),
            downloadsDir,
            logsDir,
            config.NoVideo,
            config.MaxConcurrency,
            ct);

        ConsoleUi.Section(Loc.T(
            "Step 4/4: Verifying Official MD5, Preserving Local Diffs & Staging into Songs",
            "Step 4/4: 公式 MD5 検証・ローカル差分保護マージおよび Songs への配置"));
        var targetTicks = CatalogService.ComputeTargetTimestampsTicks(sortedCatalog);
        var summary = await BeatmapUpdaterService.UpdateOutdatedSetsAsync(
            targets,
            targetTicks,
            downloadsDir,
            songsDir,
            backupsDir,
            api!,
            downloader,
            config.NoVideo,
            ct);

        ConsoleUi.Success(Loc.T(
            $"\nUpdated {summary.UpdatedSets:N0} beatmapset(s) in: {songsDir}",
            $"\n{summary.UpdatedSets:N0} セットの更新版 .osz を配置しました: {songsDir}"));
        if (summary.SetsWithPreservedFiles > 0)
        {
            ConsoleUi.Info(Loc.T(
                $"Preserved local files in {summary.SetsWithPreservedFiles:N0} set(s): {summary.TotalPreservedOsuFiles:N0} .osu diff(s), {summary.TotalPreservedAssetFiles:N0} asset(s). Safety .osu backups saved under backups/preserved_osu/.",
                $"{summary.SetsWithPreservedFiles:N0} セットでローカル追加ファイルを保護・マージしました（.osu: {summary.TotalPreservedOsuFiles:N0} 件 / 素材: {summary.TotalPreservedAssetFiles:N0} 件）。念のため backups/preserved_osu/ にもコピーを保存しています。"));
        }

        if (summary.FailedSets > 0)
        {
            ConsoleUi.Warn(Loc.T(
                $"Failed sets: {summary.FailedSets:N0} (existing folders for failed sets were left untouched).",
                $"失敗したセット: {summary.FailedSets:N0} 件（失敗したセットの既存フォルダは変更せずそのまま残しています）。"));
        }

        ConsoleUi.Warn(Loc.T("\nNext steps:", "\n次の手順:"));
        Console.WriteLine(Loc.T(
            "  1. Launch osu! and enter Song Select so osu! extracts and imports the updated .osz files.",
            "  1. osu! を起動して Song Select（Play）画面を開き、更新された .osz を展開・登録させます。"));
        Console.WriteLine(Loc.T(
            "  2. Close osu! and run [1] Align beatmap order (or 'OsuBeatmapSync align') to keep Ranked order.",
            "  2. 展開が終わったら osu! を終了し、[1] 並び順を整列する を実行して Ranked 順を維持してください。"));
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
                ConsoleUi.Warn(Loc.T(
                    "No osu! API credentials configured; using existing local catalog.jsonl.",
                    "osu! API の認証情報が未設定のため、既存のローカル catalog.jsonl を使用します。"));
                return;
            }

            throw new InvalidOperationException(Loc.T(
                "No local catalog found and osu! API v2 credentials are not configured. Run 'setup' first.",
                "ローカルカタログが存在せず、osu! API v2 の認証情報も未設定です。先に設定（setup）を行ってください。"));
        }

        ConsoleUi.Section(Loc.T("Updating Official Beatmap Catalog", "公式譜面カタログを更新しています"));
        using var api = new OsuApiClient(config.ClientId, config.ClientSecret);
        await CatalogService.UpdateCatalogAsync(api, dataDir, forceFullRebuild: false, ct);
        if (config.HasValidOsuPaths(out _))
        {
            await CatalogService.BackfillMissingSetsFromDbAsync(
                api,
                dataDir,
                config.ResolveOsuDbPath(),
                config.GetTargetModeInts(),
                config.GetTargetStatuses(),
                ct);
        }
    }

    private static void RunRestoreInteractive(AppConfig config, string backupsDir)
    {
        ConsoleUi.Section(Loc.T("Restore osu!.db from Backup", "バックアップから osu!.db を復元"));
        var backups = OsuDbService.ListBackups(backupsDir);
        if (backups.Count == 0)
        {
            ConsoleUi.Warn(Loc.T(
                $"No backup files found in: {backupsDir}",
                $"バックアップファイルが見つかりませんでした: {backupsDir}"));
            return;
        }

        for (int i = 0; i < backups.Count; i++)
        {
            var b = backups[i];
            Console.WriteLine($"  [{i + 1}] {b.Name}  ({b.Length / 1048576.0:N2} MB, {b.LastWriteTime:yyyy-MM-dd HH:mm:ss})");
        }

        Console.WriteLine(Loc.T("  [0] Cancel", "  [0] キャンセル"));
        var input = ConsoleUi.Prompt(Loc.T("Select backup number to restore", "復元するバックアップ番号を選択"), "0");
        if (!int.TryParse(input, out var idx) || idx < 1 || idx > backups.Count)
        {
            ConsoleUi.Info(Loc.T("Restore cancelled.", "復元をキャンセルしました。"));
            return;
        }

        var selected = backups[idx - 1];
        var dbPath = config.ResolveOsuDbPath();
        if (string.IsNullOrWhiteSpace(dbPath))
        {
            throw new InvalidOperationException(Loc.T(
                "osu!.db path is not configured. Run setup first.",
                "osu!.db のパスが未設定です。先にセットアップを実行してください。"));
        }

        if (!ConsoleUi.PromptYesNo(
                Loc.T($"Overwrite {dbPath} with {selected.Name}?", $"{dbPath} を {selected.Name} で上書き復元しますか？"),
                defaultYes: false))
        {
            ConsoleUi.Info(Loc.T("Restore cancelled.", "復元をキャンセルしました。"));
            return;
        }

        OsuDbService.RestoreBackup(selected.FullName, dbPath, backupsDir, config.BackupRetentionCount);
        ConsoleUi.Success(Loc.T(
            $"Successfully restored osu!.db from {selected.Name}!",
            $"{selected.Name} から osu!.db を復元しました！"));
    }

    private static void RunSetupWizard(AppConfig config, string configPath)
    {
        // 0. Display Language
        var langInput = ConsoleUi.Prompt(
            Loc.T(
                "Display language (auto / en / ja)",
                "表示言語 (auto=自動 / ja=日本語 / en=英語)"),
            config.Language);
        config.Language = Loc.NormalizeLanguageSetting(langInput);
        Loc.ApplyLanguage(config.Language);

        Console.WriteLine();
        Console.WriteLine(Loc.T(
            "This wizard will configure your osu! folder, API credentials, and sync preferences.",
            "このウィザードでは osu! フォルダ、API 認証情報、ダウンロード設定を行います。"));
        Console.WriteLine(Loc.T(
            "All settings are saved locally to config.json (never uploaded anywhere).\n",
            "すべての設定はローカルの config.json にのみ保存されます（外部へ送信されません）。\n"));

        // 1. osu! directory (rank all detected installations by osu!.db size so stale/empty DBs don't win)
        var detectedInstalls = OsuPathDetector.DetectAllOsuDirectories();
        var defaultOsu = !string.IsNullOrWhiteSpace(config.OsuDirectory)
            ? config.OsuDirectory
            : detectedInstalls.FirstOrDefault()?.DirectoryPath ?? "";

        if (detectedInstalls.Count > 1)
        {
            ConsoleUi.Info(Loc.T(
                "Detected multiple osu! installations on this PC:",
                "この PC 内で複数の osu! フォルダが見つかりました:"));
            for (int i = 0; i < detectedInstalls.Count; i++)
            {
                var inst = detectedInstalls[i];
                var tag = i == 0 ? Loc.T(" [Recommended]", " [推奨]") : "";
                Console.WriteLine(Loc.T(
                    $"  [{i + 1}] {inst.DirectoryPath}  (osu!.db: {FormatFileSize(inst.DbSizeBytes)}, updated {inst.DbLastWriteTimeLocal:yyyy-MM-dd}){tag}",
                    $"  [{i + 1}] {inst.DirectoryPath}  (osu!.db: {FormatFileSize(inst.DbSizeBytes)}, 更新日 {inst.DbLastWriteTimeLocal:yyyy-MM-dd}){tag}"));
            }

            Console.WriteLine(Loc.T(
                $"You can enter a number (1-{detectedInstalls.Count}) or paste any folder path.",
                $"番号 (1〜{detectedInstalls.Count}) を入力するか、任意のフォルダパスを入力してください。"));
        }
        else if (detectedInstalls.Count == 1)
        {
            var inst = detectedInstalls[0];
            ConsoleUi.Success(Loc.T(
                $"Auto-detected osu! folder: {inst.DirectoryPath} (osu!.db: {FormatFileSize(inst.DbSizeBytes)})",
                $"osu! フォルダを自動検出しました: {inst.DirectoryPath} (osu!.db: {FormatFileSize(inst.DbSizeBytes)})"));
        }

        while (true)
        {
            var rawInput = ConsoleUi.Prompt(
                Loc.T(
                    "osu!stable installation folder (containing osu!.db)",
                    "osu!stable のインストールフォルダ（osu!.db がある場所）"),
                defaultOsu).Trim('"');
            string osuDir = rawInput;
            if (int.TryParse(rawInput, out var pickIdx) && pickIdx >= 1 && pickIdx <= detectedInstalls.Count)
            {
                osuDir = detectedInstalls[pickIdx - 1].DirectoryPath;
            }

            if (OsuPathDetector.IsValidOsuDirectory(osuDir))
            {
                var dbLen = new FileInfo(Path.Combine(osuDir, "osu!.db")).Length;
                if (dbLen < 1024 && detectedInstalls.Any(d => d.DbSizeBytes >= 1024))
                {
                    ConsoleUi.Warn(Loc.T(
                        $"Note: '{osuDir}\\osu!.db' is very small ({FormatFileSize(dbLen)}). Make sure this is your active osu! folder!",
                        $"注意: '{osuDir}\\osu!.db' は非常に小さい ({FormatFileSize(dbLen)}) です。普段使っている osu! フォルダか確認してください！"));
                }

                config.OsuDirectory = osuDir;
                break;
            }

            ConsoleUi.Warn(Loc.T(
                $"Could not find osu!.db inside '{osuDir}'. Please enter a valid osu! folder.",
                $"'{osuDir}' の中に osu!.db が見つかりませんでした。正しい osu! フォルダを入力してください。"));
        }

        // Optional custom Songs folder
        var detectedSongs = !string.IsNullOrWhiteSpace(config.SongsDirectory)
            ? config.SongsDirectory
            : OsuPathDetector.ReadBeatmapDirectoryFromCfg(config.OsuDirectory)
              ?? Path.Combine(config.OsuDirectory, "Songs");

        var songsInput = ConsoleUi.Prompt(
            Loc.T("Songs folder (press Enter to use detected path)", "Songs フォルダ（Enter で自動検出パスを使用）"),
            detectedSongs).Trim('"');

        // Cross-check: if the user pointed Songs to another osu! folder whose parent has a larger osu!.db, offer to switch osuDirectory too!
        var songsParent = Path.GetDirectoryName(songsInput.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!string.IsNullOrWhiteSpace(songsParent) &&
            !string.Equals(songsParent, config.OsuDirectory, StringComparison.OrdinalIgnoreCase) &&
            OsuPathDetector.IsValidOsuDirectory(songsParent))
        {
            var currentDbLen = new FileInfo(Path.Combine(config.OsuDirectory, "osu!.db")).Length;
            var parentDbLen = new FileInfo(Path.Combine(songsParent, "osu!.db")).Length;
            if (parentDbLen > currentDbLen)
            {
                ConsoleUi.Warn(Loc.T(
                    $"\nNotice: '{songsParent}' contains a larger osu!.db ({FormatFileSize(parentDbLen)}) than '{config.OsuDirectory}' ({FormatFileSize(currentDbLen)}).",
                    $"\n確認: '{songsParent}' により大きい osu!.db ({FormatFileSize(parentDbLen)}) が見つかりました（現在: {FormatFileSize(currentDbLen)}）。"));
                if (ConsoleUi.PromptYesNo(
                        Loc.T(
                            $"Also switch osu! installation folder to '{songsParent}'?",
                            $"osu! フォルダも '{songsParent}' に切り替えますか？"),
                        defaultYes: true))
                {
                    config.OsuDirectory = songsParent;
                }
            }
        }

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
        ConsoleUi.Info(Loc.T(
            "osu! API v2 OAuth2 Credentials (required to fetch Ranked dates & official checksums):",
            "osu! API v2 OAuth2 認証情報（Ranked 日時と公式 MD5 ハッシュ取得に必要です）:"));
        Console.WriteLine(Loc.T(
            "  1. Open https://osu.ppy.sh/home/account/edit",
            "  1. https://osu.ppy.sh/home/account/edit をブラウザで開く"));
        Console.WriteLine(Loc.T(
            "  2. Scroll down to 'OAuth' -> click 'New OAuth Application'",
            "  2. ページ下部の「OAuth」→「New OAuth Application」をクリック"));
        Console.WriteLine(Loc.T(
            "  3. Enter any Application Name (leave Callback URL blank) -> Register",
            "  3. Application Name に任意の名前を入力（Callback URL は空欄）→ 登録"));
        Console.WriteLine(Loc.T(
            "  4. Copy the Client ID and Client Secret below.\n",
            "  4. 発行された Client ID と Client Secret を下に入力してください。\n"));

        config.ClientId = ConsoleUi.Prompt("osu! OAuth Client ID", config.ClientId);
        config.ClientSecret = ConsoleUi.Prompt("osu! OAuth Client Secret", config.ClientSecret);

        // 3. Modes & Statuses
        Console.WriteLine();
        var defaultModes = string.Join(",", config.Modes);
        var modesInput = ConsoleUi.Prompt(
            Loc.T(
                "Target game modes (comma-separated: osu, taiko, fruits, mania)",
                "対象ゲームモード（カンマ区切り: osu, taiko, fruits, mania）"),
            defaultModes);
        config.Modes = modesInput
            .Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .ToList();

        bool includeLoved = ConsoleUi.PromptYesNo(
            Loc.T(
                "Include Loved beatmaps in addition to Ranked & Approved?",
                "Ranked / Approved に加えて Loved 譜面も対象に含めますか？"),
            defaultYes: config.Statuses.Contains("loved", StringComparer.OrdinalIgnoreCase));
        config.Statuses = includeLoved
            ? new List<string> { "ranked", "approved", "loved" }
            : new List<string> { "ranked", "approved" };

        // 4. Download options
        config.NoVideo = ConsoleUi.PromptYesNo(
            Loc.T(
                "Download beatmaps WITHOUT video (saves bandwidth & disk space)?",
                "動画なし (noVideo) でダウンロードしますか？（通信量・容量を節約できます）"),
            config.NoVideo);

        var concStr = ConsoleUi.Prompt(
            Loc.T("Parallel download workers (1-4)", "同時ダウンロード並列数 (1〜4)"),
            config.MaxConcurrency.ToString());
        if (int.TryParse(concStr, out var conc))
        {
            config.MaxConcurrency = Math.Clamp(conc, 1, 4);
        }

        config.Save(configPath);
        Loc.ApplyLanguage(config.Language);
        ConsoleUi.Success(Loc.T(
            $"\nConfiguration saved to: {configPath}",
            $"\n設定を保存しました: {configPath}"));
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
            throw new InvalidOperationException(Loc.T(
                $"{err} Run 'OsuBeatmapSync setup' to configure your osu! paths.",
                $"{err} 設定（[9] または 'OsuBeatmapSync setup'）から osu! のパスを設定してください。"));
        }
    }

    private static void EnsureCredentials(AppConfig config)
    {
        if (!config.HasValidCredentials())
        {
            throw new InvalidOperationException(Loc.T(
                "osu! API v2 Client ID / Client Secret are not configured. Run 'OsuBeatmapSync setup' or set OSU_CLIENT_ID / OSU_CLIENT_SECRET.",
                "osu! API v2 の Client ID / Client Secret が未設定です。設定（setup）を行うか環境変数 OSU_CLIENT_ID / OSU_CLIENT_SECRET を設定してください。"));
        }
    }

    public static (string? Lang, string[] RemainingArgs) ExtractLangOption(string[] args)
    {
        var (lang, _, rest) = ExtractGlobalOptions(args);
        return (lang, rest);
    }

    public static (string? Lang, string? BaseDir, string[] RemainingArgs) ExtractGlobalOptions(string[] args)
    {
        string? lang = null;
        string? baseDir = null;
        var rest = new List<string>(args.Length);

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--lang", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                lang = args[++i];
            }
            else if (args[i].StartsWith("--lang=", StringComparison.OrdinalIgnoreCase))
            {
                lang = args[i]["--lang=".Length..];
            }
            else if (args[i].Equals("--base-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                baseDir = args[++i];
            }
            else if (args[i].StartsWith("--base-dir=", StringComparison.OrdinalIgnoreCase))
            {
                baseDir = args[i]["--base-dir=".Length..];
            }
            else
            {
                rest.Add(args[i]);
            }
        }

        return (lang, baseDir, rest.ToArray());
    }

    public static int? ParseSyncBatchChoice(string? rawInput, int totalMissing, bool defaultToCancel)
    {
        var input = (rawInput ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(input))
        {
            return defaultToCancel ? 0 : totalMissing;
        }

        if (input is "0" or "n" or "no" or "q" or "quit" or "cancel" or "いいえ" or "中止")
        {
            return 0;
        }

        if (input is "all" or "a" or "y" or "yes" or "はい")
        {
            return totalMissing;
        }

        if (int.TryParse(input, out var count))
        {
            if (count <= 0) return 0;
            return Math.Min(count, totalMissing);
        }

        return null;
    }

    public static (bool Cancelled, List<string>? SelectedPlayers) ParsePlayerSelectionChoice(
        string? rawInput,
        IReadOnlyList<string> indexedPlayers,
        IReadOnlyList<string> defaultPlayers,
        IReadOnlyCollection<string>? allPlayers = null)
    {
        var input = (rawInput ?? "").Trim();
        if (string.IsNullOrEmpty(input))
        {
            return defaultPlayers.Count > 0
                ? (false, defaultPlayers.ToList())
                : (true, null);
        }

        var lower = input.ToLowerInvariant();
        if (lower is "0" or "q" or "quit" or "cancel" or "n" or "no" or "中止" or "キャンセル")
        {
            return (true, null);
        }

        if (lower is "all" or "*" or "全員")
        {
            var pool = allPlayers is { Count: > 0 }
                ? allPlayers.ToList()
                : indexedPlayers.ToList();
            return pool.Count > 0 ? (false, pool) : (false, null);
        }

        var knownSet = allPlayers is not null
            ? new HashSet<string>(allPlayers, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(indexedPlayers, StringComparer.OrdinalIgnoreCase);

        var selected = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in input.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, out var index))
            {
                if (index >= 1 && index <= indexedPlayers.Count)
                {
                    var name = indexedPlayers[index - 1];
                    if (seen.Add(name)) selected.Add(name);
                }
                else if (knownSet.Contains(part))
                {
                    if (seen.Add(part)) selected.Add(part);
                }
                else
                {
                    return (false, null);
                }
            }
            else if (!string.IsNullOrWhiteSpace(part))
            {
                if (seen.Add(part)) selected.Add(part);
            }
        }

        return selected.Count > 0 ? (false, selected) : (false, null);
    }

    private static string FormatFileSize(long bytes)
    {
        if (bytes >= 1024L * 1024L)
        {
            return $"{bytes / (1024.0 * 1024.0):N1} MB";
        }

        if (bytes >= 1024L)
        {
            return $"{bytes / 1024.0:N1} KB";
        }

        return $"{bytes} B";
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

    private static List<string>? ParseStringListOption(string[] flags, string name)
    {
        var values = new List<string>();
        for (int i = 0; i < flags.Length; i++)
        {
            string? raw = null;
            if (flags[i].Equals(name, StringComparison.OrdinalIgnoreCase) && i + 1 < flags.Length)
            {
                raw = flags[++i];
            }
            else if (flags[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                raw = flags[i][(name.Length + 1)..];
            }

            if (!string.IsNullOrWhiteSpace(raw))
            {
                foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!string.IsNullOrEmpty(part))
                    {
                        values.Add(part);
                    }
                }
            }
        }

        return values.Count > 0 ? values : null;
    }

    private static void PrintHelp()
    {
        Console.WriteLine(Loc.T(
            $"OsuBeatmapSync v{AppVersion} - osu! Beatmap Downloader & Ranked Order Aligner",
            $"OsuBeatmapSync v{AppVersion} - osu! 譜面自動ダウンロード ＆ Ranked日時順整列ツール"));
        Console.WriteLine();
        Console.WriteLine(Loc.T("Usage:", "使い方:"));
        Console.WriteLine(Loc.T("  OsuBeatmapSync                       Launch interactive menu (recommended)", "  OsuBeatmapSync                       対話式メニューを起動（推奨）"));
        Console.WriteLine(Loc.T("  OsuBeatmapSync setup                 Run interactive configuration wizard", "  OsuBeatmapSync setup                 対話式セットアップを実行"));
        Console.WriteLine(Loc.T("  OsuBeatmapSync align [options]       Align Date Added order in osu!.db to official Ranked dates", "  OsuBeatmapSync align [options]       osu!.db の並び順を公式 Ranked 日時順に整列"));
        Console.WriteLine(Loc.T("  OsuBeatmapSync sync [options]        Download, MD5-verify, and stage missing beatmaps into Songs", "  OsuBeatmapSync sync [options]        未所持譜面のDL・MD5検証・Songs配置を実行"));
        Console.WriteLine(Loc.T("  OsuBeatmapSync update [options]      Update outdated owned beatmaps while preserving local/practice diffs", "  OsuBeatmapSync update [options]      更新がある所持譜面を最新化（自作・練習用差分を保護）"));
        Console.WriteLine(Loc.T("  OsuBeatmapSync fix-unplayed [opts]   Restore played (orange) status, LastPlayed & grades from scores.db/osu!.db", "  OsuBeatmapSync fix-unplayed [opts]   scores.db・既存ランクからプレイ済み(オレンジ)表示・最終プレイ日時・ランクを修復"));
        Console.WriteLine(Loc.T("  OsuBeatmapSync reset-unscored [opts] Reset played (orange) beatmaps with no score/grade back to unplayed (pink)", "  OsuBeatmapSync reset-unscored [opts] スコア・ランク記録がないオレンジ譜面を未プレイ(ピンク)に戻す"));
        Console.WriteLine(Loc.T("  OsuBeatmapSync analyze [options]     Check owned, missing, outdated, and out-of-order beatmapset counts", "  OsuBeatmapSync analyze [options]     所持数・未所持数・更新あり・順序ズレの確認のみ実行"));
        Console.WriteLine(Loc.T("  OsuBeatmapSync update-catalog        Update local beatmap catalog from osu! API v2", "  OsuBeatmapSync update-catalog        公式カタログを osu! API v2 から更新"));
        Console.WriteLine(Loc.T("  OsuBeatmapSync restore               Restore osu!.db from an automatic backup", "  OsuBeatmapSync restore               自動バックアップから osu!.db を復元"));
        Console.WriteLine();
        Console.WriteLine(Loc.T("Options:", "オプション:"));
        Console.WriteLine(Loc.T("  --lang <auto|en|ja>  Override display language (default: auto-detect from OS)", "  --lang <auto|en|ja>  表示言語を指定（既定: OS 言語から自動判定）"));
        Console.WriteLine(Loc.T("  --base-dir <path>    Override base directory for config.json, data/, backups/, downloads/, logs/", "  --base-dir <path>    config.json や data/・backups/ 等の保存先ディレクトリを指定"));
        Console.WriteLine(Loc.T("  --dry-run            (align/update/fix-unplayed/reset-unscored) Preview changes without modifying files", "  --dry-run            (align/update/fix-unplayed/reset-unscored) ファイルを変更・DLせずに予定件数を確認"));
        Console.WriteLine(Loc.T("  --player <name,...>  (fix-unplayed/reset-unscored) Override target osu! username(s) (default: osu!.db player)", "  --player <name,...>  (fix-unplayed/reset-unscored) 対象プレイヤー名を指定（カンマ区切り可・既定: osu!.db のログイン名）"));
        Console.WriteLine(Loc.T("  --no-disk-sync       (align) Update osu!.db only; skip updating .osu/folder timestamps on disk", "  --no-disk-sync       (align) osu!.db のみ更新（ディスク日時同期をスキップ）"));
        Console.WriteLine(Loc.T("  --limit N            (sync/update) Process at most N beatmapsets in this run", "  --limit N            (sync/update) 今回の処理上限を N セットに制限"));
        Console.WriteLine(Loc.T("  --yes, -y            (sync/update/reset-unscored) Skip interactive confirmation prompts", "  --yes, -y            (sync/update/reset-unscored) 確認プロンプトをスキップ"));
        Console.WriteLine(Loc.T("  --skip-catalog       (align/sync/update/analyze) Skip osu! API catalog update and use local catalog.jsonl", "  --skip-catalog       (align/sync/update/analyze) カタログ更新をスキップし既存ファイルを使用"));
        Console.WriteLine(Loc.T("  --full               (update-catalog) Force a complete catalog rebuild from scratch", "  --full               (update-catalog) カタログを最初から全件再構築"));
    }
}
