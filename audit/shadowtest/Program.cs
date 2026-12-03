// 修复验证: 逐条验证 v2.45 的改动是否真的解决了问题
// 直接调用项目真实代码(引用 Debug 产物)

using Microsoft.Extensions.Logging.Abstractions;
using SMBRecycleBin.Service.Core;
using SMBRecycleBin.Service.Models;
using SMBRecycleBin.Gui;

var baseDir = Path.Combine(Environment.GetEnvironmentVariable("SMBVERIFY_DIR") ?? Path.GetTempPath(), "smbverify_" + Guid.NewGuid().ToString("N")[..8]);
var shareRoot = Path.Combine(baseDir, "Share");
var shadowRoot = Path.Combine(baseDir, "ShadowIndex");
var recycleRoot = Path.Combine(baseDir, "RecycleBin");
Directory.CreateDirectory(shareRoot);
Directory.CreateDirectory(shadowRoot);
Directory.CreateDirectory(recycleRoot);

var cfg = new ShareConfig
{
    Name = "Test",
    ShareRoot = shareRoot,
    ShadowRoot = shadowRoot,
    RecycleRoot = recycleRoot,
    ExcludeDirectories = ["$RECYCLE.BIN", "System Volume Information", ".ShadowIndex"]
};

var indexer = new ShadowIndexer(cfg, NullLogger<ShadowIndexer>.Instance);
int pass = 0, fail = 0;

void Check(string name, bool ok, string detail)
{
    if (ok) { pass++; Console.WriteLine($"  [PASS] {name}"); }
    else { fail++; Console.WriteLine($"  [FAIL] {name}"); }
    Console.WriteLine($"         {detail}");
}

Console.WriteLine(new string('=', 78));
Console.WriteLine("P0-1  同名文件重建后, 影子身份校验是否生效");
Console.WriteLine(new string('=', 78));

var target = Path.Combine(shareRoot, "report.txt");
File.WriteAllText(target, "CONTENT-A 旧内容");
indexer.CreateShadow(target);
Console.WriteLine("  [1] 建立文件 A 与影子");

File.Delete(target);   // 模拟目录整体删除, 影子掉落为孤儿
Console.WriteLine("  [2] 直接删除 A(影子成孤儿, 未回收)");

File.WriteAllText(target, "CONTENT-B 新内容");
Console.WriteLine("  [3] 原位置新建同名文件 B");

var r = indexer.CreateShadow(target);
Console.WriteLine($"  [4] CreateShadow(B) = {r}");

var entry = indexer.MoveToRecycle(target);
var content = entry != null && File.Exists(entry.RecyclePath) ? File.ReadAllText(entry.RecyclePath) : "<未回收>";
Check("回收的是新文件 B 的内容", content.Contains("CONTENT-B"), $"回收站内容: \"{content}\"");

Console.WriteLine();
Console.WriteLine(new string('=', 78));
Console.WriteLine("P1-1  全部恢复的文件名还原(RestoreAll 新逻辑)");
Console.WriteLine(new string('=', 78));

var victim = Path.Combine(shareRoot, "docs", "report.docx");
Directory.CreateDirectory(Path.GetDirectoryName(victim)!);
File.WriteAllText(victim, "文档");
indexer.CreateShadow(victim);
var vEntry = indexer.MoveToRecycle(victim);

if (vEntry != null)
{
    // 新逻辑: 走 RecycleItem.Parse 取 OriginalRelativePath
    var parsed = RecycleItem.Parse(vEntry.RecyclePath, recycleRoot, shareRoot, "Test");
    var restored = parsed == null ? "<解析失败>" : Path.Combine(shareRoot, parsed.OriginalRelativePath.Replace('/', '\\'));
    Check("恢复目标不带删除时间戳", restored == victim, $"还原目标: {restored}");
}
else
{
    Check("回收站产物存在", false, "MoveToRecycle 返回 null");
}

Console.WriteLine();
Console.WriteLine(new string('=', 78));
Console.WriteLine("P1-4  排除目录: 系统目录被排除 vs 业务目录不被误伤");
Console.WriteLine(new string('=', 78));

var sysDir = Path.Combine(shareRoot, "Backup2026", "System Volume Information");
Directory.CreateDirectory(sysDir);
var sysFile = Path.Combine(sysDir, "critical.bak");
File.WriteAllText(sysFile, "x");
indexer.CreateShadow(sysFile);
var sysShadow = Path.Combine(shadowRoot, "Backup2026", "System Volume Information", "critical.bak");
Check("真正的 System Volume Information 目录被排除(应有此行为)",
    !File.Exists(sysShadow), $"影子生成={File.Exists(sysShadow)}");

var bizDir = Path.Combine(shareRoot, "Backup2026", "System Volume Information backup");
Directory.CreateDirectory(bizDir);
var bizFile = Path.Combine(bizDir, "important.docx");
File.WriteAllText(bizFile, "业务数据");
indexer.CreateShadow(bizFile);
var bizShadow = Path.Combine(shadowRoot, "Backup2026", "System Volume Information backup", "important.docx");
Check("名称相近的业务目录不被误伤", File.Exists(bizShadow), $"影子生成={File.Exists(bizShadow)}");

Console.WriteLine();
Console.WriteLine(new string('=', 78));
Console.WriteLine("P3-6  GetRelativePath 兄弟目录判定");
Console.WriteLine(new string('=', 78));
try
{
    var rel = PathHelper.GetRelativePath(@"C:\Share", @"C:\Share2\file.txt");
    Check("兄弟目录应抛异常", false, $"未抛异常, 返回 \"{rel}\"");
}
catch (InvalidOperationException)
{
    Check("兄弟目录应抛异常", true, "已正确抛 InvalidOperationException");
}

Console.WriteLine();
Console.WriteLine(new string('=', 78));
Console.WriteLine($"结果: {pass} 通过, {fail} 失败");
Console.WriteLine(new string('=', 78));

try { Directory.Delete(baseDir, true); } catch { }

