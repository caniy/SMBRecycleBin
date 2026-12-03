using System.Text.Json.Serialization;

namespace SMBRecycleBin.Service.Models;

/// <summary>
/// 同步进度模型 — 服务端写入, GUI 端轮询读取
/// </summary>
public class SyncProgress
{
    /// <summary>扫描阶段: scanning(枚举中) | syncing(建链中) | done(完成) | idle(空闲)</summary>
    [JsonPropertyName("phase")]
    public string Phase { get; set; } = "idle";

    /// <summary>当前共享名称</summary>
    [JsonPropertyName("shareName")]
    public string ShareName { get; set; } = "";

    /// <summary>已处理文件数</summary>
    [JsonPropertyName("current")]
    public int Current { get; set; }

    /// <summary>总文件数 (枚举完成前为 0)</summary>
    [JsonPropertyName("total")]
    public int Total { get; set; }

    /// <summary>进度百分比 (0-100)</summary>
    [JsonPropertyName("percent")]
    public double Percent { get; set; }

    /// <summary>已用时间 (HH:mm:ss)</summary>
    [JsonPropertyName("elapsed")]
    public string Elapsed { get; set; } = "00:00:00";

    /// <summary>出错次数</summary>
    [JsonPropertyName("errors")]
    public int Errors { get; set; }

    /// <summary>进度文件路径</summary>
    public static string DefaultPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "SMBRecycleBin",
            "sync_status.json");
}
