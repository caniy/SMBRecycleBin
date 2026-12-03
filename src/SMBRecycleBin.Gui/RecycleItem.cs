using SMBRecycleBin.Service.Core;

namespace SMBRecycleBin.Gui;

/// <summary>
/// 回收站条目的解析信息。
/// 【v2.50】文件名格式的解析统一交给 Service 侧的 RecycleNaming —— 原来 GUI 一份正则、
/// Service 一份正则, 两边语义一旦不一致就出事(服务端 Restore 把时间戳写进文件名就是这么来的)。
/// </summary>
public class RecycleItem
{
    public string RecyclePath { get; set; } = "";
    public string OriginalName { get; set; } = "";
    public string OriginalRelativePath { get; set; } = "";
    public string DeleteTime { get; set; } = "";
    public long FileSize { get; set; }
    public string FileSizeDisplay => FormatSize(FileSize);
    public string ShareName { get; set; } = "";

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    /// <summary>
    /// 仅从文件名解析删除日期,无磁盘 I/O (用于日期筛选预检)
    /// </summary>
    public static DateTime? TryGetDeleteDate(string recyclePath)
    {
        try
        {
            var fileName = Path.GetFileName(recyclePath);
            return RecycleNaming.TryParseFileName(fileName, out _, out var deletedAt)
                ? deletedAt.Date
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 从回收站文件名解析信息
    /// 格式: {原文件名}.{yyyyMMdd_HHmmss}{扩展名}
    /// </summary>
    public static RecycleItem? Parse(string recyclePath, string recycleRoot, string shareRoot, string shareName)
    {
        try
        {
            var relativePath = Path.GetRelativePath(recycleRoot, recyclePath);
            var fileName = Path.GetFileName(relativePath);
            var dirPart = Path.GetDirectoryName(relativePath) ?? "";

            // 不符合协议的文件(手工放进去的、旧版本遗留)直接跳过, 避免恢复出错误路径
            if (!RecycleNaming.TryParseFileName(fileName, out var originalFileName, out var deletedAt))
                return null;

            var originalRelative = string.IsNullOrEmpty(dirPart)
                ? originalFileName
                : Path.Combine(dirPart, originalFileName).Replace('\\', '/');

            var fileInfo = new FileInfo(recyclePath);

            return new RecycleItem
            {
                RecyclePath = recyclePath,
                OriginalName = originalFileName,
                OriginalRelativePath = originalRelative,
                DeleteTime = deletedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                FileSize = fileInfo.Length,
                ShareName = shareName
            };
        }
        catch
        {
            return null;
        }
    }
}
