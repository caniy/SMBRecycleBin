namespace SMBRecycleBin.Service.Models;

/// <summary>
/// 回收站中的一条删除记录
/// </summary>
public class RecycleEntry
{
    /// <summary>回收站中的文件路径(绝对路径)</summary>
    public string RecyclePath { get; set; } = string.Empty;

    /// <summary>原始完整路径</summary>
    public string OriginalPath { get; set; } = string.Empty;

    /// <summary>原始相对路径(相对于 ShareRoot)</summary>
    public string OriginalRelativePath { get; set; } = string.Empty;

    /// <summary>文件大小(字节)</summary>
    public long FileSize { get; set; }

    /// <summary>删除时间</summary>
    public DateTime DeletedAt { get; set; }

    /// <summary>原始文件的最后修改时间</summary>
    public DateTime OriginalLastWriteTime { get; set; }

    /// <summary>是否是目录</summary>
    public bool IsDirectory { get; set; }

    /// <summary>所属共享名称</summary>
    public string ShareName { get; set; } = string.Empty;
}
