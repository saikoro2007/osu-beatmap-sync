# osu-beatmap-sync（日本語ガイド）

[English Documentation (README.md)](README.md)

**osu!stable** 向けのスタンドアロン CLI ツールです。以下の4つの機能を提供します。

1. **未所持の Ranked / Approved / Loved 譜面の自動ダウンロード ＆ MD5 検証・自動修復**
   - 選択したゲームモード（`osu!standard` / `osu!taiko` / `osu!catch` / `osu!mania`）の未所持譜面を検出し、ミラーサーバーから一括ダウンロード＆公式 MD5 ハッシュ検証を行って `Songs` フォルダに配置します。
2. **更新がある所持譜面の一括最新化（自作・練習用差分の自動保護）**
   - 所持済みの Ranked / Approved / Loved 譜面を公式最新 MD5 と照合し、古い譜面や新難易度追加のある譜面を一括で最新化します。
   - 既存フォルダ内にある **自作の練習用 `.osu` 差分・レート変更音声（例: `osu! trainer`）・サーバ側で削除された旧難易度** は削除せず、自動的に新しい `.osz` へマージして保護します（念のため `backups/preserved_osu/` にもコピーを保存）。
3. **ゲーム内の「Date Added（追加日時順）」を公式の Ranked 日時順に 100% 一致させる整列**
   - `osu!.db` のタイムスタンプを安全に書き換え（書き換え前に自動バックアップを作成）、ゲーム内の並び順を公式の Ranked 順に整列します。
4. **プレイ済み／未プレイ（オレンジ／ピンク）表示とランク表示の一括修復・リセット**
   - `scores.db` 内の自分のローカルスコアおよび `osu!.db` に記録済みのランクと全譜面を照合し、プレイ済みなのにピンク表示になっている譜面をオレンジ表示・最終プレイ日時・ランク表示ごと一括修復します（`fix-unplayed`）。
   - 逆に、スコアもランクも残っていないのにオレンジ表示になっている譜面を未プレイ（ピンク）へ戻すリセット機能も備えています（`reset-unscored`）。

---

## 主な特徴

- **単一 `.exe`・外部ツール不要・日本語/英語 自動対応**: `OsuBeatmapSync.exe` をダブルクリックするだけで対話式メニューが使えます（OS 言語に応じて日本語／英語を自動切替。CLI サブコマンドにも対応）。
- **osu! フォルダ自動検出**: レジストリや標準インストール先から `osu!stable` を自動検出し、`osu!.<ユーザー名>.cfg` 内のカスタム `BeatmapDirectory`（別ドライブの `Songs` フォルダ等）も自動認識します。
- **モード・ステータス・動画有無を設定可能**: 対象モード（`osu` / `taiko` / `fruits` / `mania`）、`loved` を含めるか、動画なし（`noVideo`）でダウンロードするか等を自由に設定できます。
- **公式 MD5 チェック＆自動修復**: ミラーから取得した `.osz` の全対象難易度が公式最新版と一致するか自動検証します。古い譜面だった場合は公式の `/osu/{id}` から自動パッチ、または別ミラーから自動再取得します。
- **安全な `osu!.db` 書き換え**:
  - 書き換え前に `osu!.db` の末尾までのバイナリ整合性を検証し、非対応フォーマットを検知した場合は1バイトも書き換えずに停止します。
  - 書き換え前に必ず `backups/` フォルダへ自動バックアップを作成します。
  - アプリ内メニューの `[8] Restore osu!.db from backup` からいつでも復元できます。
  - Unsubmitted / Graveyard / Pending や対象外モードの譜面には一切手を加えません。

---

## クイックスタート

### 1. ダウンロード（またはソースからビルド）
- **配布版を使う場合（おすすめ）**: [GitHub Releases](https://github.com/saikoro2007/osu-beatmap-sync/releases) から最新の `osu-beatmap-sync-win-x64.zip` をダウンロードし、任意のフォルダに展開します。
- **ソースからビルドする場合**: [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) 以上が必要です。
  ```bash
  git clone https://github.com/saikoro2007/osu-beatmap-sync.git
  cd osu-beatmap-sync
  dotnet publish src/OsuBeatmapSync/OsuBeatmapSync.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
  ```

### 2. osu! API v2 OAuth アプリの作成（無料・1分で完了）
Ranked 日時や公式 MD5 ハッシュの取得に osu! 公式 API v2 を使用します。
1. [osu! アカウント設定](https://osu.ppy.sh/home/account/edit) を開き、最下部の **OAuth** セクションへ進みます。
2. **New OAuth Application** をクリックします。
3. **Application Name** に任意の名前（例：`osu-beatmap-sync`）を入力し、**Application Callback URL** は空欄のまま **Register Application** をクリックします。
4. 発行された **Client ID** と **Client Secret** を控えます。

> 認証情報はローカルの `config.json` にのみ保存され、`https://osu.ppy.sh/oauth/token` 以外へ送信されることはありません。

### 3. `OsuBeatmapSync.exe` を実行
`OsuBeatmapSync.exe` をダブルクリックすると、初回のみセットアップウィザードが起動します。案内に沿って `osu!` フォルダ・API キー・対象モード等を設定してください。

---

## 基本的な使い方

### ケース 1：譜面の並び順（Date Added）だけを Ranked 順に整列したい時
（古い譜面を `Update to latest version` した時や、手動で `.osz` を追加した後など）

1. **osu! を終了します**（※起動中だと osu! 終了時に `osu!.db` が上書きされてしまいます）。
2. `OsuBeatmapSync.exe` を起動し、**`[1] Align beatmap order`** を選択します。
3. 完了したら osu! を起動します（**`F5` は押さないでください**）。そのまま「追加日時順（Date Added）」が Ranked 日時順になります。

### ケース 2：未所持・新着の Ranked / Loved 譜面をまとめてダウンロードしたい時
1. `OsuBeatmapSync.exe` を起動し、**`[2] Download missing / new beatmaps`** を選択します。
   - 初回のみ全譜面カタログ（`data/catalog.jsonl`）を構築します（`Ctrl+C` で中断しても次回途中から再開できます）。
   - 未所持譜面が大量にある場合は、一度にダウンロードする上限件数を指定できます。
   - ダウンロード完了後、公式 MD5 検証・自動修復を経て `Songs` フォルダへ `.osz` が配置されます。
2. **osu! を起動して「Play（Song Select）」画面に入ります。**
   - `Songs` に配置された `.osz` ファイルが自動で展開・登録されます。
3. 展開が終わったら **osu! を終了** し、再度 **`[1] Align beatmap order`** を実行すると、追加された譜面も含めて正確な Ranked 順に整列されます。

### ケース 3：ダウンロード済みの譜面で更新があるものをまとめて最新にしたい時
1. **osu! を終了します**。
2. `OsuBeatmapSync.exe` を起動し、**`[3] Update outdated owned beatmaps`** を選択します。
   - 公式カタログの差分更新（事後更新チェック含む）を行い、`osu!.db` と公式最新 MD5 を照合して更新が必要な譜面を検出します。
   - 既存フォルダに自作の練習用 `.osu` や独自音声（`osu! trainer` 等）が入っている場合は自動的に新しい `.osz` にマージ保護され、`backups/preserved_osu/` にも安全コピーが保存されます。
3. **osu! を起動して「Play（Song Select）」画面に入り**、更新版 `.osz` を展開・登録させます。
4. 展開が終わったら **osu! を終了** し、**`[1] Align beatmap order`** を実行すると Ranked 順が維持されます。

### ケース 4：プレイ済み・スコア／ランクありなのにピンク（未プレイ）表示になってしまった譜面を一括修復したい時
（譜面の更新やフォルダの手動編集・再読み込み等でプレイ済み表示やランク表示が消えた場合など）

1. **osu! を終了します**。
2. `OsuBeatmapSync.exe` を起動し、**`[4] プレイ済み譜面の未プレイ(ピンク)表示・ランクを修復する`** を選択します（CLI の場合は `OsuBeatmapSync fix-unplayed`）。
   - `osu!.db` 内の全譜面（Unranked・自作差分含む）について、`scores.db` の自分のローカルスコア **および** `osu!.db` にすでに読み込まれているクリアランク（`SSH`〜`D`）の両方を照合します。
   - `scores.db` に現在のプレイヤー以外の名前（名前変更前やカスタムサーバー用名義・他人のリプレイ等）が含まれる場合は、対話メニュー上で候補一覧を表示して対象を選択できます（Enter で現在のプレイヤーのみ / 例: `1,2` で複数選択 / CLI では `--player 旧名前,新名前` で指定可能）。
   - 自動バックアップを作成したうえで、未プレイ（ピンク）→プレイ済み（オレンジ）表示・最終プレイ日時（`LastPlayed`）・最高ランクバッジ（`SSH`/`SS`/`SH`/`S`/`A`/`B`/`C`/`D`）を一括修復します。
3. 完了したら osu! を起動します（**`F5` は押さないでください**）。そのままオレンジ表示とランク表示が復元されます。

### ケース 5：スコア・ランクが残っていないのにオレンジ表示になっている譜面をピンク（未プレイ）に戻したい時
（途中抜け・Failed 等で記録が残っていない譜面のオレンジ表示をリセットしたい場合など）

1. **osu! を終了します**。
2. `OsuBeatmapSync.exe` を起動し、**`[5] スコア・ランクがないオレンジ譜面を未プレイ(ピンク)に戻す`** を選択します（CLI の場合は `OsuBeatmapSync reset-unscored`）。
   - オレンジ表示になっている譜面のうち、`scores.db` に自分のスコアが存在せず、かつ `osu!.db` にもクリアランク（`SSH`〜`D`）が記録されていない譜面だけを抽出し、確認後に自動バックアップを作成して未プレイ（ピンク、`LastPlayed = 0`）へ戻します。
3. 完了したら osu! を起動します（**`F5` は押さないでください**）。

---

## コマンドライン実行（上級者向け）

```text
OsuBeatmapSync                       対話式メニューを起動
OsuBeatmapSync setup                 設定ウィザードを実行
OsuBeatmapSync align [options]       osu!.db の並び順を Ranked 日時順に整列
OsuBeatmapSync sync [options]        未所持譜面のダウンロード・MD5検証・Songs配置
OsuBeatmapSync update [options]      更新がある所持譜面を最新化（ローカル・練習用差分を自動保護）
OsuBeatmapSync fix-unplayed [opts]   scores.db・既存ランクからプレイ済み(オレンジ)表示・最終プレイ日時・ランクを修復
OsuBeatmapSync reset-unscored [opts] スコア・ランク記録がないオレンジ譜面を未プレイ(ピンク)に戻す
OsuBeatmapSync analyze [options]     所持数・未所持数・更新あり・順序ズレの確認のみ実行
OsuBeatmapSync update-catalog        公式カタログ（data/catalog.jsonl）を更新
OsuBeatmapSync restore               バックアップから osu!.db を復元
```

**主なオプション**:
- `--lang <auto|en|ja>`：表示言語を指定（既定：`auto`＝OS 言語から自動判定）
- `--base-dir <path>`：`config.json`・`data/`・`backups/`・`downloads/`・`logs/` の基準フォルダを指定
- `--dry-run`（`align` / `update` / `fix-unplayed` / `reset-unscored`）：ファイルを変更・ダウンロードせずに予定件数だけ確認
- `--player <name,...>`（`fix-unplayed` / `reset-unscored`）：対象プレイヤー名を指定（カンマ区切り可・既定：`osu!.db` のログイン名）
- `--no-disk-sync`（`align`）：`osu!.db` のみ更新し、ディスク上の `.osu` / フォルダの日時は変更しない
- `--limit N`（`sync` / `update`）：1回の実行で処理する譜面セット数を最大 `N` 件に制限
- `--yes` / `-y`（`sync` / `update` / `reset-unscored`）：確認プロンプトをスキップ
- `--skip-catalog`（`align` / `sync` / `update` / `analyze`）：API への問い合わせをスキップし既存の `data/catalog.jsonl` を使用
- `--full`（`update-catalog`）：カタログを最初から作り直す

---

## 設定ファイル（`config.json`）

サンプルは [`config.example.json`](config.example.json) を参照してください。

| 項目 | 初期値 | 説明 |
| :--- | :--- | :--- |
| `language` | `"auto"` | 表示言語（`"auto"`＝OS自動判定 / `"ja"`＝日本語 / `"en"`＝英語） |
| `osuDirectory` | 自動検出 | `osu!stable` のフォルダ（`osu!.db` がある場所） |
| `songsDirectory` | 自動検出 | `Songs` フォルダを明示指定したい場合のみ設定 |
| `osuDbPath` | 自動検出 | `osu!.db` を明示指定したい場合のみ設定 |
| `clientId` | `""` | osu! API v2 OAuth Client ID（環境変数 `OSU_CLIENT_ID` でも上書き可） |
| `clientSecret` | `""` | osu! API v2 OAuth Client Secret（環境変数 `OSU_CLIENT_SECRET` でも上書き可） |
| `modes` | `["osu"]` | 対象モード（`osu`, `taiko`, `fruits`, `mania`） |
| `statuses` | `["ranked", "approved", "loved"]` | 対象ステータス |
| `noVideo` | `true` | 動画なしでダウンロードする（帯域・容量節約） |
| `maxConcurrency` | `3` | 並列ダウンロード数（ミラー保護のため `1`〜`4` に制限） |
| `backupRetentionCount` | `5` | `backups/` に保持する `osu!.db` バックアップ世代数 |
| `updateDiskTimestamps` | `true` | 整列時にディスク上の `.osu` / フォルダ日時も同期する |
| `removeExistingFolderOnRepair` | `false` | `true` にすると修復配置時に既存の `Songs/<setId> *` フォルダを削除 |

---

## 注意事項

- **整列後にゲーム内で `F5`（全譜面再読み込み）を押さないでください**：`osu!.db` を直接更新しているため、再起動するだけで即時反映されます。
- **コミュニティミラーへの配慮**：譜面のダウンロードにはコミュニティ運営のミラーサーバー（Mino / Nerinyan / osu.direct / Beatconnect / Sayobot）を利用しています。サーバー保護のため並列数は最大 4 に制限されています。数万譜面を一度に取得する場合は `--limit` 等で分割実行することを推奨します。
- **対象クライアント**：`osu!stable` 専用です（`osu!lazer` には非対応）。

---

## ライセンス

[MIT License](LICENSE)
