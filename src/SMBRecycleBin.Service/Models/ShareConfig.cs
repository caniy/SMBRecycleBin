namespace SMBRecycleBin.Service.Models;

/// <summary>
/// 单个共享目录的配置
/// </summary>
public class ShareConfig
{
    /// <summary>共享名称(仅用于日志和标识)</summary>
    public string Name { get; set; } = "Default";

    /// <summary>共享根目录(必须和 ShadowRoot/RecycleRoot 在同一 NTFS 卷)</summary>
    public string ShareRoot { get; set; } = string.Empty;

    /// <summary>硬链接影子目录(同一分区,隐藏目录)</summary>
    public string ShadowRoot { get; set; } = string.Empty;

    /// <summary>回收站根目录(同一分区)</summary>
    public string RecycleRoot { get; set; } = string.Empty;

    /// <summary>排除的文件模式(如 "*.tmp", "~$*")</summary>
    public string[] ExcludePatterns { get; set; } = [];

    /// <summary>排除的目录名(如 "$RECYCLE.BIN", "System Volume Information")</summary>
    public string[] ExcludeDirectories { get; set; } = ["$RECYCLE.BIN", "System Volume Information", ".ShadowIndex"];

    /// <summary>单个文件大小上限(MB),0=无限(默认),超过的不进回收站</summary>
    public int MaxFileSizeMB { get; set; } = 0;

    /// <summary>文件保留天数,0=永久保留(默认),仅当用户主动清空才删除</summary>
    public int RetentionDays { get; set; } = 0;

    /// <summary>回收站容量上限(GB),0=无限(默认),超过则删最旧的</summary>
    public int MaxCapacityGB { get; set; } = 0;

    /// <summary>是否启用此共享监控</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>验证配置合法性</summary>
    public List<string> Validate()
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(ShareRoot))
            errors.Add($"[{Name}] ShareRoot 不能为空");
        if (string.IsNullOrWhiteSpace(ShadowRoot))
            errors.Add($"[{Name}] ShadowRoot 不能为空");
        if (string.IsNullOrWhiteSpace(RecycleRoot))
            errors.Add($"[{Name}] RecycleRoot 不能为空");

        if (errors.Count == 0)
        {
            // 确保在同分区
            var shareDrive = Path.GetPathRoot(ShareRoot);
            var shadowDrive = Path.GetPathRoot(ShadowRoot);
            var recycleDrive = Path.GetPathRoot(RecycleRoot);

            if (!string.Equals(shareDrive, shadowDrive, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(shareDrive, recycleDrive, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"[{Name}] ShareRoot、ShadowRoot、RecycleRoot 必须在同一 NTFS 分区");
            }

            // 死循环防护: ShadowRoot/RecycleRoot 不能是 ShareRoot 的子目录
            // 但盘根共享(如 D:\) 除外 —— 任何路径都在盘根下, 通过排除目录机制防护
            // 修正: 加尾部分隔符做精确子目录判断, 盘根直接跳过
            var isDriveRoot = ShareRoot.Length <= 3 && ShareRoot.EndsWith(Path.DirectorySeparatorChar);
            if (!isDriveRoot)
            {
                var normalizedShare = ShareRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (ShadowRoot.StartsWith(normalizedShare, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"[{Name}] ShadowRoot 不能在 ShareRoot 内部(避免死循环)");
                if (RecycleRoot.StartsWith(normalizedShare, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"[{Name}] RecycleRoot 不能在 ShareRoot 内部(避免死循环)");
            }
        }

        return errors;
    }
}
