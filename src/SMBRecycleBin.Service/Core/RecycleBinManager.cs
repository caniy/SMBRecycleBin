using Microsoft.Extensions.Logging;
using SMBRecycleBin.Service.Models;

namespace SMBRecycleBin.Service.Core;

/// <summary>
/// 回收站管理器:容量控制、过期清理、恢复文件
/// </summary>
public class RecycleBinManager
{
    private readonly ShareConfig _config;
    private readonly ILogger<RecycleBinManager> _logger;
    private readonly long _maxCapacityBytes;

    /// <summary>
    /// 从回收站文件名解析删除时间, 失败回退 LastWriteTime。
    /// CreationTime 是硬链接创建时间(影子建立时), 不是删除时间, 不能用于保留期判定。
    /// 【v2.50】解析统一走 RecycleNaming, 不再在本类里维护第二份正则。
    /// </summary>
    private static DateTime ParseDeletedAt(string recycleFileName, FileInfo fallback)
    {
        return RecycleNaming.TryParseFileName(recycleFileName, out _, out var deletedAt)
            ? deletedAt
            : fallback.LastWriteTime;
    }

    public RecycleBinManager(ShareConfig config, ILogger<RecycleBinManager> logger)
    {
        _config = config;
        _logger = logger;
        // 0 = 无限;否则换算成字节
        _maxCapacityBytes = config.MaxCapacityGB > 0
            ? (long)config.MaxCapacityGB * 1024L * 1024L * 1024L
            : 0;
    }

    /// <summary>
    /// 自动清理:过期文件 + 超容量文件(最旧优先)
    /// RetentionDays/MaxCapacityGB <= 0 表示对应策略关闭(永久保留/无限容量)
    /// </summary>
    /// <returns>清理的文件数</returns>
    public int AutoCleanup()
    {
        int cleaned = 0;

        try
        {
            if (!Directory.Exists(_config.RecycleRoot))
                return 0;

            // 收集所有回收站文件
            var entries = GetRecycleEntries().OrderBy(e => e.DeletedAt).ToList();

            // 清理过期文件 (RetentionDays <= 0 = 永久保留, 跳过)
            List<RecycleEntry> expired = new();
            if (_config.RetentionDays > 0)
            {
                expired = entries
                    .Where(e => e.DeletedAt < DateTime.Now.AddDays(-_config.RetentionDays))
                    .ToList();

                foreach (var entry in expired)
                {
                    DeleteRecycleFile(entry);
                    cleaned++;
                }
            }

            // 容量检查 (MaxCapacityGB <= 0 = 无限, 跳过):超出则删最旧的
            if (_maxCapacityBytes > 0)
            {
                var remaining = entries
                    .Except(expired)
                    .OrderBy(e => e.DeletedAt)
                    .ToList();

                var totalSize = remaining.Sum(e => e.FileSize);
                while (totalSize > _maxCapacityBytes && remaining.Count > 0)
                {
                    var oldest = remaining[0];
                    totalSize -= oldest.FileSize;
                    DeleteRecycleFile(oldest);
                    remaining.RemoveAt(0);
                    cleaned++;
                }
            }

            if (cleaned > 0)
                _logger.LogInformation("自动清理了 {Count} 个回收站文件", cleaned);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "自动清理回收站时出错");
        }

        return cleaned;
    }

    /// <summary>
    /// 获取回收站中所有条目的列表
    /// </summary>
    public List<RecycleEntry> GetRecycleEntries()
    {
        var entries = new List<RecycleEntry>();

        try
        {
            if (!Directory.Exists(_config.RecycleRoot))
                return entries;

            var files = Directory.GetFiles(
                _config.RecycleRoot, "*", SearchOption.AllDirectories);

            foreach (var file in files)
            {
                // 逐个文件 try/catch: 回收站里某个文件正被 GUI 恢复/删除时,
                // 一条异常不该让整次列举中断(原来会直接跳出 foreach, 返回半截结果)
                try
                {
                    var relativePath = PathHelper.GetRelativePath(_config.RecycleRoot, file);
                    var originalRelative = RecycleNaming.RestoreRelativePath(relativePath);
                    var fileInfo = new FileInfo(file);

                    entries.Add(new RecycleEntry
                    {
                        RecyclePath = file,
                        OriginalRelativePath = originalRelative.Replace('\\', '/'),
                        OriginalPath = Path.Combine(_config.ShareRoot, originalRelative),
                        FileSize = fileInfo.Length,
                        DeletedAt = ParseDeletedAt(Path.GetFileName(file), fileInfo),
                        OriginalLastWriteTime = fileInfo.LastWriteTime,
                        IsDirectory = false,
                        ShareName = _config.Name
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "跳过无法读取的回收站条目: {Path}",
                        PathHelper.FromLongPath(file));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "列举回收站条目时出错");
        }

        return entries;
    }

    /// <summary>
    /// 恢复指定文件到原路径(或新路径)
    /// </summary>
    public bool Restore(string recyclePath, string? targetPath = null)
    {
        try
        {
            if (!File.Exists(recyclePath))
            {
                _logger.LogWarning("回收站文件不存在: {Path}", PathHelper.FromLongPath(recyclePath));
                return false;
            }

            var destPath = targetPath ?? ParseOriginalPath(recyclePath);

            // 确保目标目录存在
            var destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            // 目标已存在时加恢复标记(与服务端 GUI 侧保持一致, 原来是 _Restored_ 两套写法)
            if (File.Exists(destPath))
            {
                var name = Path.GetFileNameWithoutExtension(destPath);
                var ext = Path.GetExtension(destPath);
                var dir = Path.GetDirectoryName(destPath) ?? ".";
                destPath = Path.Combine(dir, $"{name}_已恢复_{PathHelper.GetTimestamp()}{ext}");
            }

            File.Move(recyclePath, destPath);

            _logger.LogInformation("已恢复: {RecyclePath} → {DestPath}",
                PathHelper.FromLongPath(recyclePath), PathHelper.FromLongPath(destPath));

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "恢复文件失败: {Path}", PathHelper.FromLongPath(recyclePath));
            return false;
        }
    }

    /// <summary>
    /// 按时间戳匹配恢复文件(CLI 用)
    /// </summary>
    public bool RestoreByTime(string relativePath, string timestamp, string? targetPath = null)
    {
        var entry = GetRecycleEntries()
            .FirstOrDefault(e =>
                e.OriginalRelativePath == relativePath &&
                e.DeletedAt.ToString("yyyyMMdd_HHmmss") == timestamp);

        if (entry == null)
            return false;

        return Restore(entry.RecyclePath, targetPath);
    }

    /// <summary>
    /// 清空回收站
    /// </summary>
    public int Empty()
    {
        int count = 0;
        try
        {
            if (!Directory.Exists(_config.RecycleRoot))
                return 0;

            var entries = GetRecycleEntries();
            foreach (var entry in entries)
            {
                DeleteRecycleFile(entry);
                count++;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "清空回收站时出错");
        }
        return count;
    }

    private void DeleteRecycleFile(RecycleEntry entry)
    {
        try
        {
            if (File.Exists(entry.RecyclePath))
                File.Delete(entry.RecyclePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "删除回收站文件失败: {Path}",
                PathHelper.FromLongPath(entry.RecyclePath));
        }
    }

    /// <summary>
    /// 从回收站路径推断原始路径。
    ///
    /// 【v2.50】原实现是 Path.Combine(ShareRoot, 回收站内相对路径) —— 而回收站里的文件名是
    /// "报告.20260101_101010.docx", 于是恢复出来的文件就叫这个名字, 时间戳被写进了文件名。
    /// 批量恢复时引用关系/快捷方式/脚本路径全断, 和 v2.44 报告里 GUI 侧 P1-1 是同一个毛病,
    /// 当时只修了 GUI, 服务端这条一直留着(它是死代码, 谁接上 CLI 谁踩)。
    /// 现在统一走 RecycleNaming 剥掉时间戳。
    /// </summary>
    private string ParseOriginalPath(string recyclePath)
    {
        var relativePath = PathHelper.GetRelativePath(_config.RecycleRoot, recyclePath);
        var originalRelative = RecycleNaming.RestoreRelativePath(relativePath);
        return Path.Combine(_config.ShareRoot, originalRelative);
    }
}
