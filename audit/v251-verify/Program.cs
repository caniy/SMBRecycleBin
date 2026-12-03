// v2.51 合并回归：守住交叉复核发现的两个 P0，以及合并过程中发现的两处回归风险。
// 复跑：cd audit/v251-verify && dotnet run -c Release
//
// 本文件直接引用交接包内的 src/（ProjectReference），不依赖任何绝对路径。

using Microsoft.Extensions.Logging.Abstractions;
using SMBRecycleBin.Service.Core;
using SMBRecycleBin.Service.Models;
using SMBRecycleBin.Gui;

static class Program
{
    static int pass, fail;

    static void Check(string name, bool ok, string detail = "")
    {
        if (ok) { pass++; Console.WriteLine($"  [PASS] {name}"); }
        else { fail++; Console.WriteLine($"  [FAIL] {name}"); }
        if (!string.IsNullOrEmpty(detail)) Console.WriteLine($"         {detail}");
    }

    static (ShareConfig cfg, ShadowIndexer idx, PeriodicSyncScanner scan, string root, string share, string shadow, string recycle)
        Make(string tag)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("SMBVERIFY_DIR") ?? Path.GetTempPath(), "v251_" + tag + "_" + Guid.NewGuid().ToString("N")[..8]);
        var share = Path.Combine(root, "Share");
        var shadow = Path.Combine(root, "Shadow");
        var recycle = Path.Combine(root, "Recycle");
        Directory.CreateDirectory(share);
        Directory.CreateDirectory(shadow);
        Directory.CreateDirectory(recycle);
        var cfg = new ShareConfig
        {
            Name = "T", ShareRoot = share, ShadowRoot = shadow, RecycleRoot = recycle
        };
        var idx = new ShadowIndexer(cfg, NullLogger<ShadowIndexer>.Instance);
        var scan = new PeriodicSyncScanner(cfg, idx, NullLogger<PeriodicSyncScanner>.Instance,
            Path.Combine(root, "status.json"));
        return (cfg, idx, scan, root, share, shadow, recycle);
    }

    [STAThread]
    static void Main()
    {
        Console.WriteLine("=== 1. 同名重建：新旧文件长度/时间戳完全相同时，对账必须发现 ===");
        {
            var (cfg, idx, scan, root, share, shadow, recycle) = Make("rebuild");
            var f = Path.Combine(share, "same.txt");
            var ts = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

            File.WriteAllText(f, "AAAA");
            File.SetLastWriteTimeUtc(f, ts);
            idx.CreateShadow(f);
            File.Delete(f);                       // 影子掉落为孤儿
            File.WriteAllText(f, "BBBB");         // 同名新文件，长度同为 4
            File.SetLastWriteTimeUtc(f, ts);      // 时间戳强制相同

            var r = scan.SyncOnce();
            Check("对账补建数 = 1", r.Created == 1, $"实际 Created={r.Created}");
            var entry = idx.MoveToRecycle(f);
            var content = entry != null && File.Exists(entry.RecyclePath)
                ? File.ReadAllText(entry.RecyclePath) : "<未回收>";
            Check("删除新文件后回收的是新内容", content == "BBBB", $"回收站内容=\"{content}\"");
            TryDelete(root);
        }

        Console.WriteLine();
        Console.WriteLine("=== 2. 稳态：影子已存在时补建数不能虚高 ===");
        {
            var (cfg, idx, scan, root, share, shadow, recycle) = Make("steady");
            for (int i = 0; i < 3; i++)
            {
                var f = Path.Combine(share, $"f{i}.txt");
                File.WriteAllText(f, "data" + i);
                idx.CreateShadow(f);
            }
            var r = scan.SyncOnce();
            Check("稳态补建数 = 0", r.Created == 0, $"实际 Created={r.Created}");
            Check("稳态回收数 = 0", r.Recovered == 0, $"实际 Recovered={r.Recovered}");
            TryDelete(root);
        }

        Console.WriteLine();
        Console.WriteLine("=== 3. P0-A：>260 字符路径必须能建影子 ===");
        {
            var (cfg, idx, scan, root, share, shadow, recycle) = Make("longpath");
            var dir = share;
            for (int i = 0; i < 8; i++)
                dir = Path.Combine(dir, "VeryLongDirectoryName_" + new string('x', 24) + i);
            Directory.CreateDirectory(dir);
            var f = Path.Combine(dir, "deep.txt");
            File.WriteAllText(f, "LONG");
            Check("文件路径超过 260 字符", f.Length > 260, $"长度={f.Length}");
            var ok = idx.CreateShadow(f);
            var shadowPath = PathHelper.GetShadowPath(share, shadow, f);
            Check("长路径建影子成功", ok && File.Exists(shadowPath), $"CreateShadow={ok}");
            TryDelete(root);
        }

        Console.WriteLine();
        Console.WriteLine("=== 4. P0-B：回收失败后，唯一存活的影子绝不能被删除 ===");
        {
            var (cfg, idx, scan, root, share, shadow, recycle) = Make("recoverfail");
            var f = Path.Combine(share, "keep.txt");
            File.WriteAllText(f, "PRECIOUS");
            idx.CreateShadow(f);

            // 制造回收失败：把 RecycleRoot 换成一个已存在的普通文件，
            // MoveToRecycle 里 Directory.CreateDirectory 会抛 → 返回 null
            File.Delete(Path.Combine(recycle, ".keep"));
            Directory.Delete(recycle, true);
            File.WriteAllText(recycle, "block");       // recycle 现在是文件，不是目录
            cfg.RecycleRoot = recycle;

            File.Delete(f);                            // 删除原件，影子成为孤儿
            var r = scan.SyncOnce();
            var shadowPath = PathHelper.GetShadowPath(share, shadow, f);
            Check("对账后影子仍在（留待下轮重试）", File.Exists(shadowPath),
                $"Created={r.Created}, Recovered={r.Recovered}, Cleaned={r.Cleaned}");
            if (File.Exists(shadowPath))
                Check("影子内容完好", File.ReadAllText(shadowPath) == "PRECIOUS");
            TryDelete(root);
        }

        Console.WriteLine();
        Console.WriteLine(new string('=', 60));
        Console.WriteLine($"结果: {pass} 通过, {fail} 失败");
        Console.WriteLine(new string('=', 60));
        Environment.ExitCode = fail > 0 ? 1 : 0;
    }

    static void TryDelete(string root)
    {
        try { Directory.Delete(root, true); } catch { }
    }
}

