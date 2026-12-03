using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SMBRecycleBin.Service.Models;

namespace SMBRecycleBin.Service.Core;

/// <summary>
/// 定期全量对账器:弥补 FileSystemWatcher 高负载丢事件的问题。
///
/// 【v2.50 重构】原实现是三次独立的递归全量遍历:
///     SyncNewFiles          遍历共享目录 → 每个文件调 CreateShadow(内含 2 次句柄打开做 FileId 校验)
///     RecoverOrphanedDeletes 遍历影子目录 → 原文件不存在的移入回收站
///     CleanOrphanShadows     再遍历影子目录 → 把"原文件不存在"的影子 File.Delete(数据销毁, 见下)
///
/// 在 1 亿文件的规模上这套写法有两个硬伤:
///   1. IO 放大: 每个文件要 1 次 stat(取 Length) + 2 次 open(FileId 校验) = 约 3 亿次随机元数据 IO,
///      机械阵列 500 IOPS 下约 7 天一轮, 而且这 7 天里实时删除事件被 IO 挤到秒级延迟。
///   2. 无断点: 一轮跑不完就重启, 下一轮从根目录重来, 树尾的目录永远轮不到建影子。
///
/// 现在改成【按目录对流式对账】:
///   - 两侧目录各自 EnumerateFiles 一次, FileInfo 的 Length/LastWriteTime 由内核枚举直接带回,
///     零额外 IO; 属性完全一致就跳过, 只有属性对不上(覆盖写/同名重建)才落到 CreateShadow 做 FileId 校验。
///   - 补建与回收在同一次目录访问里完成, 全树只走一遍。
///   - 游标落盘(sync_cursor_{共享名}.json), 重启后从上次处理的目录之后继续。
/// </summary>
public class PeriodicSyncScanner
{
    private readonly ShareConfig _config;
    private readonly ShadowIndexer _indexer;
    private readonly ILogger<PeriodicSyncScanner> _logger;
    private readonly string _progressFilePath;
    private readonly string _cursorFilePath;
    private DateTime _lastScan = DateTime.MinValue;

    /// <summary>每处理多少个目录落一次游标(崩溃/重启后最多重扫这么多目录)</summary>
    private const int CheckpointEveryDirs = 500;

    public PeriodicSyncScanner(
        ShareConfig config,
        ShadowIndexer indexer,
        ILogger<PeriodicSyncScanner> logger,
        string progressFilePath = "")
    {
        _config = config;
        _indexer = indexer;
        _logger = logger;
        _progressFilePath = string.IsNullOrEmpty(progressFilePath)
            ? SyncProgress.DefaultPath
            : progressFilePath;

        var dir = Path.GetDirectoryName(_progressFilePath);
        _cursorFilePath = Path.Combine(
            string.IsNullOrEmpty(dir) ? "." : dir,
            $"sync_cursor_{SanitizeFileName(config.Name)}.json");
    }

    /// <summary>距离上次扫描的间隔</summary>
    public TimeSpan TimeSinceLastScan => DateTime.Now - _lastScan;

    /// <summary>
    /// 执行一轮全量对账
    /// </summary>
    /// <returns>(补建数, 回收数, 清理的空目录数)</returns>
    public (int Created, int Recovered, int Cleaned) SyncOnce()
    {
        _lastScan = DateTime.Now;
        int created = 0, recovered = 0, cleaned = 0;

        var startedAt = DateTime.Now;
        var sw = Stopwatch.StartNew();

        try
        {
            if (!Directory.Exists(_config.ShareRoot))
            {
                _logger.LogDebug("[{Share}] 共享根不存在, 跳过对账: {Root}",
                    _config.Name, _config.ShareRoot);
                return (0, 0, 0);
            }

            // 1. 取目录清单(顺序 IO, 很便宜; 但能一次拿到总目录数, 进度条才有百分比)
            WriteProgress(new SyncProgress
            {
                Phase = "scanning", ShareName = _config.Name,
                Current = 0, Total = 0, Percent = 0, Elapsed = "00:00:00", Errors = 0
            });

            var dirs = GetAllDirectories(_config.ShareRoot);
            int total = dirs.Count;

            // 2. 定位断点
            int start = 0;
            var cursor = LoadCursor();
            if (cursor != null && !string.IsNullOrEmpty(cursor.CursorDir))
            {
                var idx = dirs.FindIndex(d => PathEquals(d, cursor.CursorDir!));
                if (idx >= 0)
                {
                    start = idx + 1;   // 游标目录本身已处理完
                    _logger.LogInformation(
                        "[{Share}] 断点续扫: 共 {Total} 个目录, 从第 {Start} 个继续 ({Dir})",
                        _config.Name, total, start + 1, cursor.CursorDir);
                }
                else
                {
                    _logger.LogWarning(
                        "[{Share}] 续扫游标已失效(目录被删除/改名): {Dir} — 本轮从头开始",
                        _config.Name, cursor.CursorDir);
                    ClearCursor();
                }
            }

            if (start == 0)
                _logger.LogInformation("[{Share}] 开始全量对账: {Root} ({Dirs} 个目录)",
                    _config.Name, _config.ShareRoot, total);

            // 3. 逐目录对账
            int errors = 0;
            int checkpointAt = start;
            for (int i = start; i < total; i++)
            {
                var dir = dirs[i];
                try
                {
                    var (c, r) = ReconcileDirectory(dir);
                    created += c;
                    recovered += r;
                }
                catch (Exception ex)
                {
                    errors++;
                    _logger.LogDebug(ex, "[{Share}] 目录对账失败: {Dir}", _config.Name, dir);
                }

                // 4. 定期落游标 + 进度
                if (i - checkpointAt + 1 >= CheckpointEveryDirs || i == total - 1)
                {
                    checkpointAt = i;
                    SaveCursor(dir);
                    WriteProgress(new SyncProgress
                    {
                        Phase = "syncing",
                        ShareName = _config.Name,
                        Current = i + 1,
                        Total = total,
                        Percent = total > 0 ? Math.Round((i + 1) * 100.0 / total, 1) : 100,
                        Elapsed = FormatElapsed(DateTime.Now - startedAt),
                        Errors = errors
                    });
                }
            }

            // 5. 本轮走完整棵树 → 清游标, 下一轮从根开始
            ClearCursor();

            // 6. 只清理空目录, 不删任何影子文件
            //    (回收失败留下的影子必须留着等下一轮重试, 见 CleanEmptyShadowDirectories 注释)
            cleaned = _indexer.CleanEmptyShadowDirectories();

            sw.Stop();
            WriteProgress(new SyncProgress
            {
                Phase = "done",
                ShareName = _config.Name,
                Current = total,
                Total = total,
                Percent = 100,
                Elapsed = FormatElapsed(DateTime.Now - startedAt),
                Errors = errors
            });

            _logger.LogInformation(
                "[{Share}] 全量对账完成: 补建={Created}, 回收={Recovered}, 清理空目录={Cleaned}, 目录={Dirs}, 耗时={Elapsed}",
                _config.Name, created, recovered, cleaned, total, FormatElapsed(sw.Elapsed));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[{Share}] 全量对账出错", _config.Name);
        }

        return (created, recovered, cleaned);
    }

    /// <summary>
    /// 对一个目录做两侧对账: 该层文件的影子补齐 + 该层孤儿影子回收。
    /// 内存只与"单个目录的条目数"相关, 与全盘文件总数无关。
    /// </summary>
    private (int Created, int Recovered) ReconcileDirectory(string shareDir)
    {
        // 首选：一次目录枚举把每项的 FileId 一起带回来（每目录 2 个句柄，零 per-file 打开）。
        // 比的是精确身份，不是属性启发式 —— 既满足 v2.45 P0-1 / v2.51 用例 1，又不付
        // "每文件 2 次 OpenFile" 的随机 IO 成本。
        if (TryReconcileByFileId(shareDir, out var fast))
            return fast;

        // 回退：该目录/卷不支持 FileId 枚举（非 NTFS、权限不足、网络路径）。
        // 走名字路径，靠 CreateShadow 内部的 FileId 校验兜底 —— 慢但正确。
        return ReconcileDirectoryByNames(shareDir);
    }

    /// <summary>
    /// FileId 优先的对账。返回 false 表示"环境不支持"，调用方应回退。
    /// 两侧各一次目录枚举，比对 FileId 即可精确判定"影子是不是当前这个文件"。
    /// </summary>
    private bool TryReconcileByFileId(string shareDir, out (int Created, int Recovered) result)
    {
        result = (0, 0);

        string shadowDir;
        try
        {
            var rel = PathHelper.GetRelativePath(_config.ShareRoot, shareDir);
            shadowDir = string.IsNullOrEmpty(rel)
                ? _config.ShadowRoot
                : Path.Combine(_config.ShadowRoot, rel);
        }
        catch
        {
            return true;   // 路径算不出来 → 本目录无事可做
        }

        // 共享侧：读不出来就回退（绝不当作"空目录"，否则会把整层影子误判为孤儿）
        if (!DirectoryFileIdEnumerator.TryEnumerateFiles(shareDir, out var shareEntries))
            return false;

        List<DirectoryFileIdEnumerator.Entry> shadowEntries;
        if (Directory.Exists(shadowDir))
        {
            if (!DirectoryFileIdEnumerator.TryEnumerateFiles(shadowDir, out shadowEntries))
                return false;
        }
        else
        {
            shadowEntries = new List<DirectoryFileIdEnumerator.Entry>();
        }

        var shadowIds = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in shadowEntries)
            shadowIds[e.Name] = e.FileId;

        var shareNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int created = 0, recovered = 0;

        // —— 补建 ——
        foreach (var e in shareEntries)
        {
            if (PathHelper.IsExcluded(e.Name, _config.ExcludePatterns)) continue;
            shareNames.Add(e.Name);

            // 影子存在且 FileId 与原件相同 → 它就是这个文件的硬链接，跳过（零句柄）
            if (shadowIds.TryGetValue(e.Name, out var sid) && sid == e.FileId)
                continue;

            // FileId 不同（同名重建）或影子不存在 → 交给 CreateShadow 做精确校验/重建
            var path = Path.Combine(shareDir, e.Name);
            try
            {
                if (_indexer.CreateShadow(path, out var newlyCreated) && newlyCreated)
                    created++;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[{Share}] 建链失败: {Path}", _config.Name, path);
            }
        }

        // —— 回收 ——
        foreach (var e in shadowEntries)
        {
            if (shareNames.Contains(e.Name)) continue;

            var originalPath = Path.Combine(shareDir, e.Name);

            // 二次确认：枚举可能因瞬时锁竞争漏掉某个文件，不能只凭"没出现在列表里"判死
            try
            {
                if (File.Exists(originalPath)) continue;
            }
            catch
            {
                continue;
            }

            try
            {
                if (_indexer.MoveToRecycle(originalPath) != null)
                    recovered++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[{Share}] 回收失败(下一轮重试): {Path}",
                    _config.Name, PathHelper.FromLongPath(originalPath));
            }
        }

        result = (created, recovered);
        return true;
    }

    private (int Created, int Recovered) ReconcileDirectoryByNames(string shareDir)
    {
        int created = 0, recovered = 0;

        string shadowDir;
        try
        {
            var rel = PathHelper.GetRelativePath(_config.ShareRoot, shareDir);
            shadowDir = string.IsNullOrEmpty(rel)
                ? _config.ShadowRoot
                : Path.Combine(_config.ShadowRoot, rel);
        }
        catch
        {
            return (0, 0);
        }

        // 共享侧文件: FileInfo 的 Length/LastWriteTimeUtc 来自枚举时内核返回的数据, 不额外发 IO
        var shareFiles = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var fi in new DirectoryInfo(shareDir).EnumerateFiles())
            {
                if (PathHelper.IsExcluded(fi.Name, _config.ExcludePatterns)) continue;
                shareFiles[fi.Name] = fi;
            }
        }
        catch (UnauthorizedAccessException) { return (0, 0); }
        catch (DirectoryNotFoundException) { return (0, 0); }
        catch (IOException) { return (0, 0); }

        // 影子侧文件
        var shadowFiles = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(shadowDir))
        {
            try
            {
                foreach (var fi in new DirectoryInfo(shadowDir).EnumerateFiles())
                    shadowFiles[fi.Name] = fi;
            }
            catch { /* 影子目录不可读 → 这一层不回收, 也不误删 */ }
        }

        // —— 补建: 共享侧有文件 ——
        // 【v2.51 修正】不能用 Length / LastWriteTime 一致来跳过 FileId 校验。
        // 硬链接影子与原件共享 MFT, 属性天然同步; 而"同名重建"时新文件属于另一个 MFT。
        // 若新旧文件长度相同、时间戳相同(解压 / 同步 / 复制整批文件时很常见), 属性启发式
        // 会误判"影子有效" → 删除新文件后回收的是旧数据, 即 v2.45 P0-1 回归。
        // 实测复现见 audit/v251-verify。正确性优先, 一律走 CreateShadow 的 FileId 精确校验。
        // v2.50 的 IO 收益仍保留: 属性由目录枚举直接带回(零额外 stat), 三次全量遍历合并为一次,
        // 且新重载让稳态"已存在"不再被误计为补建数。
        foreach (var kv in shareFiles)
        {
            try
            {
                if (_indexer.CreateShadow(kv.Value.FullName, out var newlyCreated) && newlyCreated)
                    created++;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[{Share}] 建链失败: {Path}", _config.Name, kv.Value.FullName);
            }
        }

        // —— 回收: 影子侧有、共享侧没有 → 原文件已删(事件丢失/目录整体删除) ——
        foreach (var kv in shadowFiles)
        {
            if (shareFiles.ContainsKey(kv.Key)) continue;

            var originalPath = Path.Combine(shareDir, kv.Key);

            // 二次确认: 枚举可能因瞬时权限/锁竞争漏掉某个文件, 不能只凭"没出现在列表里"
            // 就断定原文件已删除 —— 那会把仍然有效的影子误搬进回收站。
            // 只有对候选孤儿才多做这一次 stat, 稳态下几乎不产生额外 IO。
            try
            {
                if (File.Exists(originalPath)) continue;
            }
            catch
            {
                continue;
            }

            try
            {
                if (_indexer.MoveToRecycle(originalPath) != null)
                    recovered++;
            }
            catch (Exception ex)
            {
                // 回收失败必须留痕: 影子会被下一轮重试, 绝不能被静默删除
                _logger.LogWarning(ex, "[{Share}] 回收失败(下一轮重试): {Path}",
                    _config.Name, PathHelper.FromLongPath(originalPath));
            }
        }

        return (created, recovered);
    }

    /// <summary>
    /// 前序(父在子前)深度优先列出整棵目录树。显式栈, 不递归, 不怕深目录。
    /// 跳过 ShadowRoot / RecycleRoot 子树(盘根共享时它们就在 ShareRoot 里面)。
    /// </summary>
    private List<string> GetAllDirectories(string root)
    {
        var result = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            result.Add(dir);

            string[] subs;
            try { subs = Directory.GetDirectories(dir); }
            catch { continue; }

            // 逆序入栈 → 出栈顺序保持字典序, 让断点游标的行为可预期
            for (int i = subs.Length - 1; i >= 0; i--)
            {
                var sub = subs[i];
                if (IsProtectedDir(sub)) continue;
                stack.Push(sub);
            }
        }

        return result;
    }

    private bool IsProtectedDir(string dir)
    {
        return PathHelper.IsUnderPath(dir, _config.ShadowRoot)
            || PathHelper.IsUnderPath(dir, _config.RecycleRoot);
    }

    private static bool PathEquals(string a, string b)
        => string.Equals(PathHelper.NormalizePath(a), PathHelper.NormalizePath(b),
            StringComparison.OrdinalIgnoreCase);

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }

    #region 游标(断点续扫)

    private sealed class SyncCursor
    {
        public string ShareName { get; set; } = "";
        public string? CursorDir { get; set; }
        public string SavedAt { get; set; } = "";
    }

    private SyncCursor? LoadCursor()
    {
        try
        {
            if (!File.Exists(_cursorFilePath)) return null;
            var json = File.ReadAllText(_cursorFilePath);
            var c = JsonSerializer.Deserialize<SyncCursor>(json);
            return c != null && string.Equals(c.ShareName, _config.Name, StringComparison.Ordinal)
                ? c
                : null;
        }
        catch
        {
            return null;
        }
    }

    private void SaveCursor(string? dir)
    {
        try
        {
            var d = Path.GetDirectoryName(_cursorFilePath);
            if (!string.IsNullOrEmpty(d) && !Directory.Exists(d))
                Directory.CreateDirectory(d);

            var json = JsonSerializer.Serialize(new SyncCursor
            {
                ShareName = _config.Name,
                CursorDir = dir,
                SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            });
            File.WriteAllText(_cursorFilePath, json);
        }
        catch
        {
            // 游标写失败不影响对账, 只是退化成"下轮从头开始"
        }
    }

    private void ClearCursor()
    {
        try { if (File.Exists(_cursorFilePath)) File.Delete(_cursorFilePath); }
        catch { }
    }

    #endregion

    private void WriteProgress(SyncProgress progress)
    {
        try
        {
            var dir = Path.GetDirectoryName(_progressFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(progress);
            File.WriteAllText(_progressFilePath, json);
        }
        catch
        {
            // 写入进度文件失败不影响主流程
        }
    }

    private static string FormatElapsed(TimeSpan ts)
    {
        return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
    }
}

