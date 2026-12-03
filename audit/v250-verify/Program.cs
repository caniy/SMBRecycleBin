// v2.50 改动验证：长路径 / 回收失败不删影子 / 按目录对账 / 断点续扫
using Microsoft.Extensions.Logging;
using SMBRecycleBin.Service.Core;
using SMBRecycleBin.Service.Models;

var work = Environment.GetEnvironmentVariable("SMBVERIFY_DIR")
           ?? Path.Combine(Path.GetTempPath(), "SMBRecycleBin_v250_verify");
int pass = 0, fail = 0;

void Check(string name, bool ok, string detail = "")
{
    if (ok) { pass++; Console.WriteLine($"  [PASS] {name}"); }
    else { fail++; Console.WriteLine($"  [FAIL] {name}"); }
    if (!string.IsNullOrEmpty(detail)) Console.WriteLine($"         {detail}");
}

static string Fresh(string work, string tag)
{
    var d = Path.Combine(work, tag + "_" + Guid.NewGuid().ToString("N")[..6]);
    Directory.CreateDirectory(d);
    return d;
}

static ShareConfig MakeCfg(string baseDir)
{
    var cfg = new ShareConfig
    {
        Name = "T" + Guid.NewGuid().ToString("N")[..4],
        ShareRoot = Path.Combine(baseDir, "Share"),
        ShadowRoot = Path.Combine(baseDir, "Shadow"),
        RecycleRoot = Path.Combine(baseDir, "Recycle"),
        ExcludeDirectories = ["$RECYCLE.BIN", "System Volume Information", ".ShadowIndex"]
    };
    Directory.CreateDirectory(cfg.ShareRoot);
    Directory.CreateDirectory(cfg.ShadowRoot);
    Directory.CreateDirectory(cfg.RecycleRoot);
    return cfg;
}

// ================= 1. 长路径 =================
Console.WriteLine("=== 1. P0-A 长路径硬链接（修复后应成功） ===");
{
    var baseDir = Fresh(work, "lp");
    var cfg = MakeCfg(baseDir);
    var deep = cfg.ShareRoot;
    while (deep.Length < 300) deep = Path.Combine(deep, new string('x', 30));
    Directory.CreateDirectory(deep);

    var idx = new ShadowIndexer(cfg, Logger<ShadowIndexer>.Null);
    var f = Path.Combine(deep, "deepfile.txt");
    File.WriteAllText(f, "长路径数据");
    Console.WriteLine($"  文件路径长度 = {f.Length}");

    var ok = idx.CreateShadow(f);
    var shadow = Path.Combine(cfg.ShadowRoot, Path.GetRelativePath(cfg.ShareRoot, f));
    Check("长路径建影子成功", ok && File.Exists(shadow), $"CreateShadow={ok}, 影子存在={File.Exists(shadow)}");

    File.Delete(f);
    var e = idx.MoveToRecycle(f);
    Check("长路径文件删除后可回收", e != null, $"MoveToRecycle={(e == null ? "null" : Path.GetFileName(e.RecyclePath))}");
}

// ================= 2. 回收失败不再删影子 =================
Console.WriteLine();
Console.WriteLine("=== 2. P0-B 回收失败后影子必须保留（修复前会被 CleanOrphanShadows 永久删除） ===");
{
    var baseDir = Fresh(work, "cl");
    var share = Path.Combine(baseDir, "Share");
    var shadow = Path.Combine(baseDir, "Shadow");
    Directory.CreateDirectory(share);
    Directory.CreateDirectory(shadow);
    var blocker = Path.Combine(baseDir, "IAmAFile");
    File.WriteAllText(blocker, "占位");

    var cfg = new ShareConfig
    {
        Name = "CL" + Guid.NewGuid().ToString("N")[..4],
        ShareRoot = share, ShadowRoot = shadow,
        RecycleRoot = blocker          // 非法: 回收站根是个文件 → 必然回收失败
    };
    var idx = new ShadowIndexer(cfg, Logger<ShadowIndexer>.Null);

    var f = Path.Combine(share, "important.doc");
    File.WriteAllText(f, "唯一的数据副本");
    idx.CreateShadow(f);
    File.Delete(f);

    var recovered = idx.MoveToRecycle(f);
    var shadowPath = Path.Combine(shadow, "important.doc");
    Check("制造回收失败", recovered == null && File.Exists(shadowPath),
        $"MoveToRecycle=null?, 影子仍在={File.Exists(shadowPath)}");

    var cleaned = idx.CleanEmptyShadowDirectories();
    Check("清理空目录不碰影子文件", File.Exists(shadowPath),
        $"CleanEmptyShadowDirectories={cleaned}, 影子仍在={File.Exists(shadowPath)}");
}

// ================= 3. 按目录对账 =================
Console.WriteLine();
Console.WriteLine("=== 3. 按目录对账：补建 + 回收 一次遍历完成 ===");
{
    var baseDir = Fresh(work, "recon");
    var cfg = MakeCfg(baseDir);
    var idx = new ShadowIndexer(cfg, Logger<ShadowIndexer>.Null);
    var scanner = new PeriodicSyncScanner(cfg, idx, Logger<PeriodicSyncScanner>.Null,
        Path.Combine(baseDir, "status", "sync_status.json"));

    // 50 个文件，分布 5 个目录
    var files = new List<string>();
    for (int d = 0; d < 5; d++)
    {
        var dir = Path.Combine(cfg.ShareRoot, "d" + d, "sub");
        Directory.CreateDirectory(dir);
        for (int i = 0; i < 10; i++)
        {
            var p = Path.Combine(dir, $"f{i}.txt");
            File.WriteAllText(p, $"content {d}-{i}");
            files.Add(p);
        }
    }

    var r1 = scanner.SyncOnce();
    int shadows = files.Count(f => File.Exists(Path.Combine(cfg.ShadowRoot, Path.GetRelativePath(cfg.ShareRoot, f))));
    Check("首轮全部补建影子", shadows == files.Count, $"补建={r1.Created}, 实际影子={shadows}/{files.Count}");

    // 删除 10 个文件 → 再对账
    var victims = files.Take(10).ToList();
    foreach (var v in victims) File.Delete(v);
    var r2 = scanner.SyncOnce();
    int inRecycle = Directory.GetFiles(cfg.RecycleRoot, "*", SearchOption.AllDirectories).Length;
    Check("二轮回收被删文件", inRecycle == victims.Count,
        $"回收={r2.Recovered}, 回收站文件数={inRecycle}/{victims.Count}");

    // 稳态重扫不应重复建链
    var r3 = scanner.SyncOnce();
    Check("稳态重扫不重复建链", r3.Created == 0 && r3.Recovered == 0,
        $"第三轮 补建={r3.Created}, 回收={r3.Recovered}");

    // 覆盖写（同 FileId，硬链接自动跟随）→ 属性变化应触发 CreateShadow，但不报错
    var one = files.Last();
    File.WriteAllText(one, "changed content much longer than before");
    var r4 = scanner.SyncOnce();
    Check("覆盖写后不误报为删除", File.Exists(one), $"第四轮 回收={r4.Recovered} (应为 0)");

    // 空目录清理
    Directory.CreateDirectory(Path.Combine(cfg.ShadowRoot, "empty", "deeper"));
    var cleaned = idx.CleanEmptyShadowDirectories();
    Check("清理空影子目录", cleaned >= 2 && !Directory.Exists(Path.Combine(cfg.ShadowRoot, "empty")),
        $"清理={cleaned}");
}

// ================= 4. 断点续扫 =================
Console.WriteLine();
Console.WriteLine("=== 4. 断点续扫：游标之前的目录应被跳过 ===");
{
    var baseDir = Fresh(work, "cursor");
    var cfg = MakeCfg(baseDir);
    var idx = new ShadowIndexer(cfg, Logger<ShadowIndexer>.Null);
    var statusPath = Path.Combine(baseDir, "status", "sync_status.json");
    var scanner = new PeriodicSyncScanner(cfg, idx, Logger<PeriodicSyncScanner>.Null, statusPath);

    // 目录结构（字典序）: Share / aaa / bbb / ccc
    var dirA = Path.Combine(cfg.ShareRoot, "aaa");
    var dirB = Path.Combine(cfg.ShareRoot, "bbb");
    var dirC = Path.Combine(cfg.ShareRoot, "ccc");
    foreach (var d in new[] { dirA, dirB, dirC })
    {
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "x.txt"), "x");
    }

    // 人为伪造游标 = bbb（含义：aaa、bbb 上一轮已处理完，应从 ccc 继续）
    var cursorFile = Path.Combine(baseDir, "status", $"sync_cursor_{cfg.Name}.json");
    Directory.CreateDirectory(Path.GetDirectoryName(cursorFile));
    File.WriteAllText(cursorFile,
        "{\"ShareName\":\"" + cfg.Name + "\",\"CursorDir\":" +
        System.Text.Json.JsonSerializer.Serialize(dirB) + ",\"SavedAt\":\"x\"}");

    var r = scanner.SyncOnce();

    bool aShadow = File.Exists(Path.Combine(cfg.ShadowRoot, "aaa", "x.txt"));
    bool bShadow = File.Exists(Path.Combine(cfg.ShadowRoot, "bbb", "x.txt"));
    bool cShadow = File.Exists(Path.Combine(cfg.ShadowRoot, "ccc", "x.txt"));

    Check("游标之前的目录被跳过", !aShadow && !bShadow, $"aaa={aShadow}, bbb={bShadow} (都应为 False)");
    Check("游标之后的目录被处理", cShadow, $"ccc={cShadow} (应为 True)");
    Check("本轮走完清空游标", !File.Exists(cursorFile), $"游标文件仍存在={File.Exists(cursorFile)}");

    // 下一轮应该从头补齐
    var r2 = scanner.SyncOnce();
    Check("下一轮从头补齐断点前的目录",
        File.Exists(Path.Combine(cfg.ShadowRoot, "aaa", "x.txt")) &&
        File.Exists(Path.Combine(cfg.ShadowRoot, "bbb", "x.txt")),
        $"补建={r2.Created}");
}

// ================= 5. 服务端 Restore 的文件名还原 =================
Console.WriteLine();
Console.WriteLine("=== 5. RecycleBinManager.Restore：恢复后的文件名不能带删除时间戳 ===");
{
    var baseDir = Fresh(work, "restore");
    var cfg = MakeCfg(baseDir);
    var idx = new ShadowIndexer(cfg, Logger<ShadowIndexer>.Null);
    var rm = new RecycleBinManager(cfg, Logger<RecycleBinManager>.Null);

    var original = Path.Combine(cfg.ShareRoot, "docs", "报告.docx");
    Directory.CreateDirectory(Path.GetDirectoryName(original));
    File.WriteAllText(original, "正文内容");
    idx.CreateShadow(original);
    File.Delete(original);

    var entry = idx.MoveToRecycle(original);
    Console.WriteLine($"  回收站文件名 = {Path.GetFileName(entry.RecyclePath)}");
    Check("回收站文件名带时间戳（协议正确）",
        Path.GetFileName(entry.RecyclePath).StartsWith("报告."), Path.GetFileName(entry.RecyclePath));

    // GetRecycleEntries 的原始相对路径应已剥掉时间戳
    var list = rm.GetRecycleEntries();
    var item = list.FirstOrDefault(e => e.RecyclePath == entry.RecyclePath);
    Check("GetRecycleEntries 的 OriginalRelativePath 已剥时间戳",
        item != null && item.OriginalRelativePath == "docs/报告.docx",
        $"OriginalRelativePath={item?.OriginalRelativePath}");

    // GUI 侧 Parse 与 Service 侧命名必须一致（趁回收站文件还在，Restore 会把它移走）
    var gui = SMBRecycleBin.Gui.RecycleItem.Parse(
        entry.RecyclePath, cfg.RecycleRoot, cfg.ShareRoot, cfg.Name);
    Check("GUI Parse 与服务端命名协议一致",
        gui != null && gui.OriginalRelativePath == "docs/报告.docx",
        $"GUI OriginalRelativePath={gui?.OriginalRelativePath ?? "<null>"}");

    // Restore 无 targetPath → 应回到 ShareRoot\docs\报告.docx
    var ok = rm.Restore(entry.RecyclePath);
    var expected = Path.Combine(cfg.ShareRoot, "docs", "报告.docx");
    Check("Restore 恢复到原文件名（不带时间戳）",
        ok && File.Exists(expected), $"目标={expected}, 存在={File.Exists(expected)}");
    Check("恢复后内容正确", File.Exists(expected) && File.ReadAllText(expected) == "正文内容");

    // 目标已存在 → 加恢复标记, 且后缀与 GUI 一致（_已恢复_）
    var original2 = Path.Combine(cfg.ShareRoot, "docs", "冲突.txt");
    File.WriteAllText(original2, "第一版");
    idx.CreateShadow(original2);
    File.Delete(original2);
    var entry2 = idx.MoveToRecycle(original2);
    File.WriteAllText(original2, "占用中");        // 恢复前目标已被占用
    rm.Restore(entry2.RecyclePath);
    var marked = Directory.GetFiles(Path.Combine(cfg.ShareRoot, "docs"), "冲突_已恢复_*");
    Check("冲突时使用 _已恢复_ 后缀（与 GUI 一致）", marked.Length == 1,
        $"找到 {marked.Length} 个 冲突_已恢复_*");
}

// ================= 6. 配置版本迁移 =================
Console.WriteLine();
Console.WriteLine("=== 6. ConfigStore：迁移只跑一次 + 不抹掉其他配置节 ===");
{
    var dir = Fresh(work, "cfg");
    var path = Path.Combine(dir, "appsettings.json");
    File.WriteAllText(path, """
{
  "Shares": [
    { "Name": "ts共享", "ShareRoot": "E:\\ts", "ShadowRoot": "E:\\ShadowIndex\\ts",
      "RecycleRoot": "E:\\RecycleBin\\ts", "RetentionDays": 30, "MaxFileSizeMB": 500, "Enabled": true }
  ],
  "Monitor": { "BufferSizeKB": 65536, "SyncIntervalMinutes": 15 },
  "RecycleBin": { "MaxTotalCapacityGB": 50 }
}
""");

    var (s1, migrated1) = SMBRecycleBin.Gui.ConfigStore.Load(path);
    Check("老配置(无版本号)首次加载触发迁移",
        migrated1 && s1.Count == 1 && s1[0].RetentionDays == 0 && s1[0].MaxFileSizeMB == 0,
        $"RetentionDays={s1[0].RetentionDays}, MaxFileSizeMB={s1[0].MaxFileSizeMB}");

    var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)).AsObject();
    Check("写回 ConfigVersion=2", (int)node["ConfigVersion"] == 2, $"ConfigVersion={node["ConfigVersion"]}");
    Check("Monitor 节未被抹掉", node["Monitor"] != null,
        node["Monitor"] == null ? "缺失" : "保留");
    Check("RecycleBin 节未被抹掉", node["RecycleBin"] != null,
        node["RecycleBin"] == null ? "缺失" : "保留");

    // 用户把保留期改回 30 天(很自然的取值)
    s1[0].RetentionDays = 30;
    SMBRecycleBin.Gui.ConfigStore.Save(path, s1);

    var (s3, migrated3) = SMBRecycleBin.Gui.ConfigStore.Load(path);
    Check("迁移过之后不再改写用户的 30 天",
        !migrated3 && s3[0].RetentionDays == 30,
        $"migrated={migrated3}, RetentionDays={s3[0].RetentionDays}");

    var node3 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)).AsObject();
    Check("GUI 保存后 Monitor 节仍在", node3["Monitor"] != null,
        node3["Monitor"] == null ? "缺失" : "保留");
}

Console.WriteLine();
Console.WriteLine(new string('=', 60));
Console.WriteLine($"结果: {pass} 通过, {fail} 失败");
Console.WriteLine(new string('=', 60));

// 极简 ILogger：v2.50 的日志只用于观察，不做断言
static class Logger<T>
{
    public static ILogger<T> Null => Microsoft.Extensions.Logging.Abstractions.NullLogger<T>.Instance;
}

