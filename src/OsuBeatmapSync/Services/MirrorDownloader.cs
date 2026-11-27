using System.Diagnostics;
using System.Net;
using System.Text;
using OsuBeatmapSync.Models;
using OsuBeatmapSync.Utils;

namespace OsuBeatmapSync.Services;

public sealed class MirrorDownloader : IDisposable
{
    private readonly HttpClient _http;
    private readonly object _logLock = new();
    private volatile int _sharedRateRemaining = 1000;

    public MirrorDownloader()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(180)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("OsuBeatmapSync/1.0");
    }

    public async Task<(bool Success, int StatusCode, int RateRemaining)> TryDownloadFileAsync(
        string url,
        string outPartPath,
        CancellationToken ct)
    {
        FileUtils.SafeDeleteFile(outPartPath);

        try
        {
            using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            int statusCode = (int)resp.StatusCode;
            int rateRemaining = -1;

            if (resp.Headers.TryGetValues("X-Ratelimit-Remaining", out var remVals))
            {
                var first = remVals.FirstOrDefault();
                if (int.TryParse(first, out var parsedRem))
                {
                    rateRemaining = parsedRem;
                }
            }

            if (!resp.IsSuccessStatusCode)
            {
                return (false, statusCode, rateRemaining);
            }

            await using (var netStream = await resp.Content.ReadAsStreamAsync(ct))
            await using (var fileStream = new FileStream(outPartPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await netStream.CopyToAsync(fileStream, ct);
            }

            if (FileUtils.IsValidOsz(outPartPath))
            {
                return (true, statusCode, rateRemaining);
            }

            FileUtils.SafeDeleteFile(outPartPath);
            return (false, statusCode, rateRemaining);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            FileUtils.SafeDeleteFile(outPartPath);
            throw;
        }
        catch
        {
            FileUtils.SafeDeleteFile(outPartPath);
            return (false, 0, -1);
        }
    }

    public async Task<(int Succeeded, int Failed)> DownloadAllAsync(
        IReadOnlyList<BeatmapSetEntry> targets,
        string downloadsDir,
        string logsDir,
        bool noVideo,
        int maxConcurrency,
        CancellationToken ct)
    {
        Directory.CreateDirectory(downloadsDir);
        Directory.CreateDirectory(logsDir);

        // Clean up leftover .part files from any previously interrupted run
        foreach (var tmp in Directory.GetFiles(downloadsDir, "*.part"))
        {
            FileUtils.SafeDeleteFile(tmp);
        }

        var existingBySetId = new HashSet<int>();
        foreach (var file in Directory.GetFiles(downloadsDir, "*.osz"))
        {
            var fname = Path.GetFileNameWithoutExtension(file);
            var firstToken = fname.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (int.TryParse(firstToken, out var sid) && FileUtils.IsValidOsz(file))
            {
                existingBySetId.Add(sid);
            }
        }

        if (existingBySetId.Count > 0)
        {
            Console.WriteLine(Loc.T(
                $"      Found {existingBySetId.Count:N0} valid .osz files already cached in downloads/.",
                $"      downloads/ 内に既存の有効な .osz ファイルが {existingBySetId.Count:N0} 件見つかりました（再利用します）。"));
        }

        var detailLogPath = Path.Combine(logsDir, "download.log");
        var failedLogPath = Path.Combine(logsDir, "failed_sets.txt");

        int totalCount = targets.Count;
        int successCount = targets.Count(t => existingBySetId.Contains(t.Id));
        int failCount = 0;
        int nextIndex = -1;
        var swClock = Stopwatch.StartNew();

        int workerCount = Math.Clamp(maxConcurrency, 1, 4);
        Console.WriteLine(Loc.T(
            $"      Starting {workerCount} parallel download worker(s) (noVideo={(noVideo ? "on" : "off")})...",
            $"      {workerCount} 並列でダウンロードを開始します (動画なし={(noVideo ? "オン" : "オフ")})..."));

        var tasks = new Task[workerCount];
        for (int w = 0; w < workerCount; w++)
        {
            int workerId = w;
            tasks[w] = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    int idx = Interlocked.Increment(ref nextIndex);
                    if (idx >= totalCount) break;

                    var item = targets[idx];
                    lock (_logLock)
                    {
                        if (existingBySetId.Contains(item.Id)) continue;
                    }

                    var fileName = FileUtils.BuildOszFileName(item.Id, item.Artist, item.Title);
                    var finalPath = Path.Combine(downloadsDir, fileName);
                    var partPath = $"{finalPath}.w{workerId}.part";

                    var mirrors = BuildMirrorList(item.Id, noVideo, preferNerinyanFirst: workerId == workerCount - 1 && workerCount > 1);

                    bool downloaded = false;
                    string usedMirror = "";
                    double sizeMb = 0;

                    foreach (var (mirrorName, url) in mirrors)
                    {
                        ct.ThrowIfCancellationRequested();

                        var (ok, statusCode, rem) = await TryDownloadFileAsync(url, partPath, ct);
                        if (rem >= 0) _sharedRateRemaining = rem;

                        if (ok)
                        {
                            lock (_logLock)
                            {
                                FileUtils.SafeDeleteFile(finalPath);
                                File.Move(partPath, finalPath);
                                existingBySetId.Add(item.Id);
                            }

                            downloaded = true;
                            usedMirror = mirrorName;
                            sizeMb = new FileInfo(finalPath).Length / 1048576.0;
                            break;
                        }

                        if (statusCode == 429)
                        {
                            await Task.Delay(8000, ct);
                        }
                    }

                    if (downloaded)
                    {
                        int curSucc = Interlocked.Increment(ref successCount);
                        var logLine = $"[{idx + 1}/{totalCount}] OK ({usedMirror}, {sizeMb:N1} MB) Set {item.Id} ({item.RankedDate}): {item.Artist} - {item.Title}";

                        lock (_logLock)
                        {
                            File.AppendAllText(detailLogPath, logLine + Environment.NewLine, Encoding.UTF8);
                            if (curSucc % 10 == 0 || curSucc == totalCount || totalCount <= 25)
                            {
                                Console.WriteLine(
                                    $"      [Progress {curSucc:N0}/{totalCount:N0}] Failed={failCount}, Elapsed={swClock.Elapsed.TotalMinutes:N1}m | Latest: Set {item.Id} ({usedMirror})");
                            }
                        }
                    }
                    else
                    {
                        Interlocked.Increment(ref failCount);
                        var failLine = $"[{idx + 1}/{totalCount}] FAILED all mirrors for Set {item.Id} ({item.RankedDate}): {item.Artist} - {item.Title}";
                        lock (_logLock)
                        {
                            Console.WriteLine("      " + failLine);
                            File.AppendAllText(detailLogPath, failLine + Environment.NewLine, Encoding.UTF8);
                            File.AppendAllText(
                                failedLogPath,
                                $"{item.Id}\t{item.RankedDate}\t{item.Artist} - {item.Title}{Environment.NewLine}",
                                Encoding.UTF8);
                        }
                    }

                    // Adaptive polite pacing based on mirror rate-limit headers
                    int curQuota = _sharedRateRemaining;
                    int delayMs = curQuota < 150 ? 10000 : curQuota < 400 ? 800 : 200;
                    await Task.Delay(delayMs, ct);
                }
            }, ct);
        }

        await Task.WhenAll(tasks);

        Console.WriteLine(Loc.T(
            $"      Download pass complete: {successCount:N0} / {totalCount:N0} succeeded, {failCount:N0} failed.",
            $"      ダウンロード完了: {successCount:N0} / {totalCount:N0} 件成功, {failCount:N0} 件失敗。"));
        return (successCount, failCount);
    }

    public static List<(string Name, string Url)> BuildMirrorList(int setId, bool noVideo, bool preferNerinyanFirst)
    {
        var minoPrimary = noVideo
            ? ("Mino(noVideo)", $"https://catboy.best/d/{setId}n")
            : ("Mino", $"https://catboy.best/d/{setId}");
        var nerinyan = noVideo
            ? ("Nerinyan(noVideo)", $"https://api.nerinyan.moe/d/{setId}?noVideo=1")
            : ("Nerinyan", $"https://api.nerinyan.moe/d/{setId}");
        var osuDirect = noVideo
            ? ("osu.direct(noVideo)", $"https://osu.direct/api/d/{setId}?noVideo=1")
            : ("osu.direct", $"https://osu.direct/api/d/{setId}");

        var list = new List<(string, string)>(4);
        if (preferNerinyanFirst)
        {
            list.Add(nerinyan);
            list.Add(minoPrimary);
            list.Add(osuDirect);
        }
        else
        {
            list.Add(minoPrimary);
            list.Add(nerinyan);
            list.Add(osuDirect);
        }

        if (noVideo)
        {
            list.Add(("Mino(full)", $"https://catboy.best/d/{setId}"));
        }

        return list;
    }

    public static List<(string Name, string Url)> BuildRepairMirrorList(int setId, bool noVideo)
    {
        var suffixQuery = noVideo ? "?noVideo=1" : "";
        var beatconnectQuery = noVideo ? "?novideo=1" : "";
        var sayobotPath = noVideo ? "novideo" : "full";

        return new List<(string, string)>
        {
            ("Nerinyan", $"https://api.nerinyan.moe/d/{setId}{suffixQuery}"),
            ("osu.direct", $"https://osu.direct/api/d/{setId}{suffixQuery}"),
            ("Mino(full)", $"https://catboy.best/d/{setId}"),
            ("Beatconnect", $"https://beatconnect.io/b/{setId}/{beatconnectQuery}"),
            ("Sayobot", $"https://txy1.sayobot.cn/beatmaps/download/{sayobotPath}/{setId}")
        };
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
