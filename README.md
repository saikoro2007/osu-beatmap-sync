# osu-beatmap-sync

[日本語の説明書はこちら (README.ja.md)](README.ja.md)

A standalone CLI tool for **osu!stable** that:
1. **Automatically downloads missing Ranked / Approved / Loved beatmaps** for your chosen game modes (`osu!standard`, `osu!taiko`, `osu!catch`, `osu!mania`) with official MD5 verification & automatic repair.
2. **Updates outdated owned Ranked / Approved / Loved beatmaps** to the latest official versions while automatically preserving locally created practice diffs, rate-changed audio (e.g. `osu! trainer`), and server-removed historical diffs.
3. **Aligns your in-game "Date Added" sort order to match official Ranked chronology 100%** — safely patching timestamps in `osu!.db` (with automatic backups) and optionally on disk.
4. **Repairs played/unplayed (orange/pink) status & grade badges** — restores orange played display, `LastPlayed`, and grades from `scores.db` + existing `osu!.db` grades (`fix-unplayed`), and optionally resets unscored orange beatmaps back to pink (`reset-unscored`).

---

## Features

- **Single Executable, Zero External Dependencies**: Just double-click `OsuBeatmapSync.exe` for an interactive menu (auto-detects English / Japanese UI from your OS), or use CLI subcommands for scripting.
- **Automatic osu! Path Detection**: Automatically detects your `osu!stable` folder (including custom `BeatmapDirectory` configured in `osu!.<user>.cfg`).
- **Configurable Modes & Statuses**: Choose any combination of `osu`, `taiko`, `fruits` (catch), `mania`, and whether to include `loved` beatmaps.
- **Official MD5 Verification & Auto-Repair**: Checks every downloaded `.osz` against official osu! API v2 difficulty checksums. If a mirror serves an outdated beatmap, it automatically patches `.osu` files from `osu.ppy.sh` or tries fallback mirrors.
- **No-Video Option**: Download beatmaps without video (`noVideo: true`) by default to save bandwidth and disk space.
- **Safe `osu!.db` Alignment**:
  - Verifies full binary integrity of `osu!.db` before modifying a single byte.
  - Automatically creates timestamped backups in `backups/` before every write.
  - Built-in one-click backup restore (`restore`).
  - Never touches unsubmitted, Graveyard/Pending, or non-target beatmaps.

---

## Quick Start

### 1. Download or Build
- **Option A (Recommended)**: Download the latest `osu-beatmap-sync-win-x64.zip` from [GitHub Releases](https://github.com/saikoro2007/osu-beatmap-sync/releases) and extract it to any folder.
- **Option B (Build from source)**: Requires [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) or newer:
  ```bash
  git clone https://github.com/saikoro2007/osu-beatmap-sync.git
  cd osu-beatmap-sync
  dotnet publish src/OsuBeatmapSync/OsuBeatmapSync.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
  ```

### 2. Create an osu! API v2 OAuth Application (Free, 1 Minute)
This tool uses the official osu! API v2 to fetch Ranked dates and official MD5 checksums.
1. Go to [osu! Account Settings](https://osu.ppy.sh/home/account/edit) and scroll to the **OAuth** section at the bottom.
2. Click **New OAuth Application**.
3. Enter any **Application Name** (e.g. `osu-beatmap-sync`), leave **Application Callback URL** blank, and click **Register Application**.
4. Copy the generated **Client ID** and **Client Secret**.

> Your credentials are saved **only** to your local `config.json` and are sent **only** to `https://osu.ppy.sh/oauth/token`.

### 3. Run `OsuBeatmapSync.exe`
Double-click `OsuBeatmapSync.exe`. On first launch, the setup wizard will guide you through:
- Confirming your `osu!` and `Songs` directories
- Entering your osu! OAuth Client ID and Client Secret
- Choosing target game modes (`osu`, `taiko`, `fruits`, `mania`), statuses (`ranked`/`approved`/`loved`), and `noVideo`

---

## Typical Workflows

### Case 1: Fix "Date Added" order after updating or manually adding maps
1. **Close osu!** (osu! overwrites `osu!.db` when it exits).
2. Run `OsuBeatmapSync.exe` and choose **`[1] Align beatmap order`**.
3. Launch osu! — your **Date Added** sort will immediately reflect official Ranked chronology. **Do not press `F5`.**

### Case 2: Catch up on newly Ranked / Loved beatmaps
1. Run `OsuBeatmapSync.exe` and choose **`[2] Download missing / new beatmaps`**.
   - On first run, it builds the official beatmap catalog (`data/catalog.jsonl`, resumable if interrupted with Ctrl+C).
   - Missing beatmapsets are downloaded from community mirrors, MD5-verified against official checksums, and staged as `.osz` files into your `Songs` folder.
2. **Launch osu! and open Song Select** so osu! extracts and imports the new `.osz` files.
3. **Close osu!**, then run **`[1] Align beatmap order`** to place the newly imported beatmaps into exact Ranked chronological order.

### Case 3: Update outdated owned beatmaps (preserving practice / local diffs)
1. **Close osu!**.
2. Run `OsuBeatmapSync.exe` and choose **`[3] Update outdated owned beatmaps`**.
   - Checks osu! API v2 for both new and recently updated Ranked/Approved/Loved beatmaps, then detects owned sets whose local MD5s do not match the latest official versions.
   - Downloads & verifies the latest `.osz` archives, automatically merges any locally created practice `.osu` diffs / custom assets from your existing folders into the updated `.osz` (plus saves safety copies of preserved `.osu` files under `backups/preserved_osu/`), and stages them into `Songs`.
3. **Launch osu! and open Song Select** so osu! extracts and imports the updated `.osz` files.
4. **Close osu!**, then run **`[1] Align beatmap order`** to keep exact Ranked chronological order.

### Case 4: Fix played beatmaps that reverted to pink (unplayed) after updates or reloads
1. **Close osu!**.
2. Run `OsuBeatmapSync.exe` and choose **`[4] Fix unplayed (pink) status & grades`** (or run `OsuBeatmapSync fix-unplayed`).
   - Checks all beatmaps in `osu!.db` against both your own local scores in `scores.db` **and** passing grades already recorded in `osu!.db` (e.g. online scores synced without a local replay).
   - If `scores.db` contains scores under multiple player names (e.g. previous username, private server name, or imported replays), interactive mode lists them so you can press Enter for your current player only or pick multiple (e.g. `1,2`); in CLI mode, use `--player OldName,NewName`.
   - Creates an automatic backup of `osu!.db`, then safely restores played (orange) status, `LastPlayed` timestamps, and best grade badges (`SSH`/`SS`/`SH`/`S`/`A`/`B`/`C`/`D`) in-place.
3. Launch osu! (**do not press `F5`**) — your played beatmaps will immediately display in orange with restored grades.

### Case 5: Reset unscored orange beatmaps back to pink (unplayed)
1. **Close osu!**.
2. Run `OsuBeatmapSync.exe` and choose **`[5] Reset unscored played (orange) beatmaps back to unplayed (pink)`** (or run `OsuBeatmapSync reset-unscored`).
   - Finds beatmaps marked as played (orange) that have **neither** a local score by you in `scores.db` **nor** any passing grade in `osu!.db` (e.g. maps you quit/failed without saving a record).
   - Creates an automatic backup of `osu!.db` and resets `IsUnplayed = true` and `LastPlayed = 0` so they return to pink.
3. Launch osu! (**do not press `F5`**).

---

## CLI Usage

```text
OsuBeatmapSync                       Launch interactive menu
OsuBeatmapSync setup                 Run interactive configuration wizard
OsuBeatmapSync align [options]       Align Date Added order in osu!.db to official Ranked dates
OsuBeatmapSync sync [options]        Download, MD5-verify, and stage missing beatmaps into Songs
OsuBeatmapSync update [options]      Update outdated owned beatmaps while preserving local/practice diffs
OsuBeatmapSync fix-unplayed [opts]   Restore played (orange) status, LastPlayed & grades from scores.db/osu!.db
OsuBeatmapSync reset-unscored [opts] Reset played (orange) beatmaps with no score/grade back to unplayed (pink)
OsuBeatmapSync analyze [options]     Show owned, missing, outdated, and out-of-order beatmapset counts
OsuBeatmapSync update-catalog        Update local beatmap catalog from osu! API v2
OsuBeatmapSync restore               Restore osu!.db from an automatic backup
```

**Options**:
- `--lang <auto|en|ja>`: Override display language (default: auto-detect from OS)
- `--base-dir <path>`: Override base directory for `config.json`, `data/`, `backups/`, `downloads/`, and `logs/`
- `--dry-run` (`align`, `update`, `fix-unplayed`, `reset-unscored`): Preview how many entries/sets would be processed without downloading or modifying files
- `--player <name,...>` (`fix-unplayed`, `reset-unscored`): Override target osu! username(s) (comma-separated; defaults to logged-in player in `osu!.db`)
- `--no-disk-sync` (`align`): Update `osu!.db` only without changing `.osu`/folder disk timestamps
- `--limit N` (`sync`, `update`): Process at most `N` beatmapsets in one batch
- `--yes` / `-y` (`sync`, `update`, `reset-unscored`): Skip confirmation prompts
- `--skip-catalog` (`align`, `sync`, `update`, `analyze`): Use existing local `data/catalog.jsonl` without querying osu! API
- `--full` (`update-catalog`): Rebuild `data/catalog.jsonl` from scratch

---

## Configuration (`config.json`)

See [`config.example.json`](config.example.json):

| Key | Default | Description |
| :--- | :--- | :--- |
| `language` | `"auto"` | UI language: `"auto"` (OS language), `"en"`, or `"ja"` |
| `osuDirectory` | Auto-detected | Path to your `osu!stable` folder (containing `osu!.db`) |
| `songsDirectory` | Auto-detected | Optional custom `Songs` directory override |
| `osuDbPath` | Auto-detected | Optional custom `osu!.db` path override |
| `clientId` | `""` | osu! API v2 OAuth Client ID (or set env var `OSU_CLIENT_ID`) |
| `clientSecret` | `""` | osu! API v2 OAuth Client Secret (or set env var `OSU_CLIENT_SECRET`) |
| `modes` | `["osu"]` | Target modes: `osu`, `taiko`, `fruits`, `mania` |
| `statuses` | `["ranked", "approved", "loved"]` | Target leaderboard statuses |
| `noVideo` | `true` | Download beatmaps without video files |
| `maxConcurrency` | `3` | Parallel mirror download workers (`1`–`4`) |
| `backupRetentionCount` | `5` | Number of `osu!.db` backups to retain in `backups/` |
| `updateDiskTimestamps` | `true` | Sync `.osu` and folder timestamps on disk during alignment |
| `removeExistingFolderOnRepair` | `false` | If `true`, deletes an existing `Songs/<setId> *` folder before staging a repaired `.osz` |

---

## Important Notes & Etiquette

- **Do not press `F5` in osu!** after aligning — this tool updates `osu!.db` timestamps directly (and optionally disk timestamps), so changes appear immediately on next launch.
- **Be respectful to community mirrors**: Beatmap downloads use third-party community mirrors (Mino / catboy.best, Nerinyan, osu.direct, Beatconnect, Sayobot). Concurrency is intentionally capped at `4` with automatic rate-limit throttling. If you are missing tens of thousands of beatmaps, consider using `--limit` to download in smaller batches.
- **osu!lazer is not supported**: This tool is built specifically for `osu!stable` (`osu!.db` and `.osz` staging in `Songs/`).

---

## License

[MIT License](LICENSE)
