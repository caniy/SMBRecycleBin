// 排除目录匹配的边界验证
// 同一份代码分别对着「未修复(v2.51/v2.52 我的版本)」与「已修复(作者 v2.52)」两个程序集跑
using Microsoft.Extensions.Logging.Abstractions;
using SMBRecycleBin.Service.Core;
using SMBRecycleBin.Service.Models;

var work = Environment.GetEnvironmentVariable("SMBVERIFY_DIR")
           ?? Path.Combine(Path.GetTempPath(), "SMBRecycleBin_exclude_probe");
var baseDir = Path.Combine(work, "excl_" + Guid.NewGuid().ToString("N")[..6]);
Directory.CreateDirectory(baseDir);

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail = "")
{
    if (ok) { pass++; Console.WriteLine($"  [PASS] {name}"); }
    else { fail++; Console.WriteLine($"  [FAIL] {name}"); }
    if (!string.IsNullOrEmpty(detail)) Console.WriteLine($"         {detail}");
}

Console.WriteLine($"程序集: {typeof(ShadowIndexer).Assembly.GetName().Version}");
Console.WriteLine($"排除项: Temp");
Console.WriteLine();

// 建一个影子目录，调用 CreateShadow 后看影子是否真的落到影子盘
static bool ShadowExists(ShareConfig cfg, string filePath)
{
    var shadow = Path.Combine(cfg.ShadowRoot, Path.GetRelativePath(cfg.ShareRoot, filePath));
    return File.Exists(shadow);
}

static ShareConfig Make(string baseDir, string tag, string shareRoot, string[] excludes)
{
    var cfg = new ShareConfig
    {
        Name = tag,
        ShareRoot = shareRoot,
        ShadowRoot = Path.Combine(baseDir, tag + "_Shadow"),
        RecycleRoot = Path.Combine(baseDir, tag + "_Recycle"),
        ExcludeDirectories = excludes
    };
    Directory.CreateDirectory(cfg.ShadowRoot);
    Directory.CreateDirectory(cfg.RecycleRoot);
    return cfg;
}

// ---------- 1. 祖先目录同名：这个是从 v2.45 就存在的静默失败 ----------
Console.WriteLine("=== 1. 共享根位于名为 Temp 的祖先目录下（祖先误伤） ===");
{
    var share = Path.Combine(baseDir, "anc", "Temp", "Share");
    Directory.CreateDirectory(share);
    var cfg = Make(baseDir, "anc", share, ["Temp"]);
    var f = Path.Combine(share, "a.txt");
    File.WriteAllText(f, "data");
    new ShadowIndexer(cfg, NullLogger<ShadowIndexer>.Instance).CreateShadow(f);
    Check("祖先目录叫 Temp 时，共享内文件仍应建影子", ShadowExists(cfg, f),
        $"共享根={share} → 影子存在={ShadowExists(cfg, f)}");
}

// ---------- 2. 共享根本身同名 ----------
Console.WriteLine();
Console.WriteLine("=== 2. 共享根自己的目录名就叫 Temp（不应把整个共享排除） ===");
{
    var share = Path.Combine(baseDir, "self", "Temp");
    Directory.CreateDirectory(share);
    var cfg = Make(baseDir, "self", share, ["Temp"]);
    var f = Path.Combine(share, "b.txt");
    File.WriteAllText(f, "data");
    new ShadowIndexer(cfg, NullLogger<ShadowIndexer>.Instance).CreateShadow(f);
    Check("共享根名为 Temp 时仍应建影子", ShadowExists(cfg, f),
        $"共享根={share} → 影子存在={ShadowExists(cfg, f)}");
}

// ---------- 3. 共享根内的 Temp 目录：排除必须仍然生效 ----------
Console.WriteLine();
Console.WriteLine("=== 3. 共享根【之内】的 Temp 目录（排除应生效） ===");
{
    var share = Path.Combine(baseDir, "inner", "Share");
    var tempDir = Path.Combine(share, "Temp");
    Directory.CreateDirectory(tempDir);
    var cfg = Make(baseDir, "inner", share, ["Temp"]);
    var f = Path.Combine(tempDir, "c.txt");
    File.WriteAllText(f, "data");
    new ShadowIndexer(cfg, NullLogger<ShadowIndexer>.Instance).CreateShadow(f);
    Check("共享根内的 Temp 目录应被排除（不建影子）", !ShadowExists(cfg, f),
        $"影子存在={ShadowExists(cfg, f)} (期望 False)");
}

// ---------- 4. 名为 Temp 的普通文件（我的 P3-6） ----------
Console.WriteLine();
Console.WriteLine("=== 4. 文件名恰好叫 Temp（无扩展名，不是目录） ===");
{
    var share = Path.Combine(baseDir, "fname", "Share");
    Directory.CreateDirectory(share);
    var cfg = Make(baseDir, "fname", share, ["Temp"]);
    var f = Path.Combine(share, "Temp");
    File.WriteAllText(f, "data");
    new ShadowIndexer(cfg, NullLogger<ShadowIndexer>.Instance).CreateShadow(f);
    Check("名为 Temp 的文件应建影子（不该被当目录排除）", ShadowExists(cfg, f),
        $"影子存在={ShadowExists(cfg, f)}");
}

// ---------- 5. ShareRoot 带尾部分隔符 ----------
Console.WriteLine();
Console.WriteLine("=== 5. ShareRoot 带尾部分隔符 ===");
{
    var share = Path.Combine(baseDir, "trail", "Share");
    var tempDir = Path.Combine(share, "Temp");
    Directory.CreateDirectory(tempDir);
    var cfg = Make(baseDir, "trail", share + Path.DirectorySeparatorChar, ["Temp"]);
    var inside = Path.Combine(tempDir, "d.txt");
    var outside = Path.Combine(share, "e.txt");
    File.WriteAllText(inside, "x");
    File.WriteAllText(outside, "y");
    var idx = new ShadowIndexer(cfg, NullLogger<ShadowIndexer>.Instance);
    idx.CreateShadow(inside);
    idx.CreateShadow(outside);
    Check("带尾分隔符时 Temp 目录仍被排除", !File.Exists(Path.Combine(cfg.ShadowRoot, "Temp", "d.txt")),
        "Temp\\d.txt 影子应不存在");
    Check("带尾分隔符时根下文件正常建影子", File.Exists(Path.Combine(cfg.ShadowRoot, "e.txt")),
        "e.txt 影子应存在");
}

// ---------- 6. 多段排除项 ----------
Console.WriteLine();
Console.WriteLine("=== 6. 多段排除项 \\Temp\\Cache ===");
{
    var share = Path.Combine(baseDir, "multi", "Share");
    var deep = Path.Combine(share, "Temp", "Cache");
    var shallow = Path.Combine(share, "Other", "Cache");
    Directory.CreateDirectory(deep);
    Directory.CreateDirectory(shallow);
    var cfg = Make(baseDir, "multi", share, [@"\Temp\Cache"]);
    var a = Path.Combine(deep, "x.txt");
    var b = Path.Combine(shallow, "y.txt");
    File.WriteAllText(a, "1");
    File.WriteAllText(b, "2");
    var idx = new ShadowIndexer(cfg, NullLogger<ShadowIndexer>.Instance);
    idx.CreateShadow(a);
    idx.CreateShadow(b);
    Check("Temp\\Cache\\x.txt 被排除", !ShadowExists(cfg, a), $"影子存在={ShadowExists(cfg, a)}");
    Check("Other\\Cache\\y.txt 不被误伤", ShadowExists(cfg, b), $"影子存在={ShadowExists(cfg, b)}");
}

// ---------- 7. 影子/回收站目录本身仍被保护 ----------
Console.WriteLine();
Console.WriteLine("=== 7. 影子目录/回收站目录内的路径仍被排除（死循环防护） ===");
{
    var share = Path.Combine(baseDir, "prot", "Share");
    Directory.CreateDirectory(share);
    var cfg = Make(baseDir, "prot", share, []);
    var idx = new ShadowIndexer(cfg, NullLogger<ShadowIndexer>.Instance);
    Directory.CreateDirectory(Path.Combine(cfg.ShadowRoot, "x"));
    var inShadow = Path.Combine(cfg.ShadowRoot, "x", "ghost.txt");
    File.WriteAllText(inShadow, "g");
    idx.CreateShadow(inShadow);
    Check("影子目录内的文件不建影子（避免自指）",
        !File.Exists(Path.Combine(cfg.ShadowRoot, "x", "x", "ghost.txt")),
        "影子目录内不应再生成影子");
}

Console.WriteLine();
Console.WriteLine(new string('=', 56));
Console.WriteLine($"结果: {pass} 通过, {fail} 失败");
Console.WriteLine(new string('=', 56));

try { Directory.Delete(baseDir, true); } catch { }
