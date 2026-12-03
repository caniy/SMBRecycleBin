using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SMBRecycleBin.Service.Models;

namespace SMBRecycleBin.Gui;

/// <summary>
/// appsettings.json 的读写与版本迁移。
///
/// 【v2.50 两个修复】
/// 1) 迁移没有版本标记。原来 LoadConfig 里写的是:
///        if (s.RetentionDays == 30) s.RetentionDays = 0;
///    它没有条件, 每次启动都执行 —— 用户哪天把保留期设成 30 天(很自然的取值),
///    保存后重开 GUI 就被改回"永久保留", 而且只弹一条状态栏提示。
///    现在用 ConfigVersion 标记, 迁移只跑一次。
/// 2) 保存会抹掉其他配置节。原来 SaveConfig 直接
///        JsonSerializer.Serialize(new AppConfig { Shares = _shares })
///    整个文件被 {"Shares":[...]} 覆盖, Monitor / RecycleBin / 将来新增的节全部消失。
///    现在先读原 JSON, 只替换 Shares 与 ConfigVersion, 其余节点原样保留。
/// </summary>
public static class ConfigStore
{
    /// <summary>
    /// 当前配置格式版本。
    ///   0 / 缺失 = v2.31 及更早(RetentionDays 默认 30、MaxFileSizeMB 默认 500)
    ///   2       = v2.32 起的"0 = 永久/无限"语义
    /// 以后再加迁移就往上加数字, 并把对应步骤写进 Load 的迁移段。
    /// </summary>
    public const int CurrentVersion = 2;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    /// <summary>配置文件的顶层结构(只关心这两项, 其余节点由 Save 原样保留)</summary>
    public sealed class AppConfig
    {
        [JsonPropertyName("ConfigVersion")]
        public int ConfigVersion { get; set; }

        [JsonPropertyName("Shares")]
        public List<ShareConfig> Shares { get; set; } = [];
    }

    /// <summary>
    /// 读取配置。返回 (共享列表, 是否执行过迁移)。
    /// 迁移结果会立刻写回文件, 所以下次启动不会再跑一遍。
    /// </summary>
    public static (List<ShareConfig> Shares, bool Migrated) Load(string path)
    {
        var shares = new List<ShareConfig>();

        JsonObject? root;
        try
        {
            if (!File.Exists(path)) return (shares, false);
            root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch
        {
            // JSON 损坏: 当作空配置, 不覆盖用户文件(交给人工处理)
            return (shares, false);
        }

        if (root == null) return (shares, false);

        var version = 0;
        if (root.TryGetPropertyValue("ConfigVersion", out var vNode)
            && vNode is JsonValue vValue
            && vValue.TryGetValue<int>(out var parsed))
        {
            version = parsed;
        }

        if (root["Shares"] is JsonArray sharesArray)
        {
            try
            {
                shares = sharesArray.Deserialize<List<ShareConfig>>() ?? [];
            }
            catch
            {
                shares = [];
            }
        }

        var migrated = false;

        if (version < CurrentVersion)
        {
            // v2.32 迁移: 旧默认值(30 天保留 / 500MB 上限)会导致自动删文件,
            // 新语义统一改成 0 = 永久保留 / 不限大小。
            // 这一段只在配置版本落后时执行一次。
            foreach (var s in shares)
            {
                if (s.RetentionDays == 30) { s.RetentionDays = 0; migrated = true; }
                if (s.MaxFileSizeMB == 500) { s.MaxFileSizeMB = 0; migrated = true; }
            }

            // 无论值有没有变, 都要写回版本号 —— 否则下次启动还会重复进来一遍。
            try
            {
                Save(path, shares);
            }
            catch
            {
                // 写不进去(权限不足)时不影响本次使用, 下次启动会再试
            }
        }

        // 返回值只表示"值被改过", 供界面提示用; 单纯的版本号升级不打扰用户
        return (shares, migrated);
    }

    /// <summary>
    /// 保存配置: 只替换 Shares 与 ConfigVersion, 其余节(Monitor、RecycleBin 等)原样保留。
    /// </summary>
    public static void Save(string path, IEnumerable<ShareConfig> shares)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        JsonObject root;
        try
        {
            root = File.Exists(path)
                ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject()
                : new JsonObject();
        }
        catch
        {
            root = new JsonObject();
        }

        root["ConfigVersion"] = CurrentVersion;
        root["Shares"] = JsonSerializer.SerializeToNode(shares.ToList(), JsonOpts);

        File.WriteAllText(path, root.ToJsonString(JsonOpts));
    }
}
