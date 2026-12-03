namespace SMBRecycleBin.Service.Models;

public class MonitorConfig
{
    /// <summary>
    /// FileSystemWatcher 内核缓冲区大小(KB), 默认 65536 = 64MB。
    /// 注意: 官方文档写的是"4KB 起、不超过 64KB", 本地 NTFS 实测更大也能启动,
    /// 但网络路径(UNC)上 ReadDirectoryChangesW 超过 64KB 会 ERROR_INVALID_PARAMETER,
    /// 监听起不来 → 该共享被标记离线, 每分钟重试仍失败。若把 ShareRoot 指向 UNC 路径, 请降到 64。
    /// </summary>
    public int BufferSizeKB { get; set; } = 65536;

    /// <summary>
    /// 两轮全量对账之间的间隔(分钟), 默认 15。
    /// 【v2.50】原来这个配置项写在 appsettings.json 里但没有任何字段绑定它,
    /// Worker 里硬编码 TimeSpan.FromMinutes(15) —— 改配置不生效。
    /// </summary>
    public int SyncIntervalMinutes { get; set; } = 15;
}
