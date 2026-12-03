// v2.52 回归：验证 FileId 目录枚举的正确性，以及合并时顺带修的两处。
// 复跑：cd audit/v252-verify && dotnet run -c Release

using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using SMBRecycleBin.Service.Core;
using SMBRecycleBin.Service.Models;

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
        Make(string tag, params string[] excludeDirs)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("SMBVERIFY_DIR") ?? Path.GetTempPath(), "v252_" + tag + "_" + Guid.NewGuid().ToString("N")[..8]);
        var share = Path.Combine(root, "Share");
        var shadow = Path.Combine(root, "Shadow");
        var recycle = Path.Combine(root, "Recycle");
        Directory.CreateDirectory(share); Directory.CreateDirectory(shadow); Directory.CreateDirectory(recycle);
        var cfg = new ShareConfig
        {
            Name = "T", ShareRoot = share, ShadowRoot = shadow, RecycleRoot = recycle,
            ExcludeDirectories = excludeDirs.Length > 0 ? excludeDirs : ["Temp"]
        };
        var idx = new ShadowIndexer(cfg, NullLogger<ShadowIndexer>.Instance);
        var scan = new PeriodicSyncScanner(cfg, idx, NullLogger<PeriodicSyncScanner>.Instance,
            Path.Combine(root, "status.json"));
        return (cfg, idx, scan, root, share, shadow, recycle);
    }

    static void Main()
    {
        Console.WriteLine("=== 1. 排除项不得命中文件名段（v2.52 修复 P3-6）===");
        {
            var (cfg, idx, scan, root, share, shadow, recycle) = Make("exclude", "Temp");
            var f = Path.Combine(share, "Temp");           // 无扩展名，名字恰好等于排除项
            File.WriteAllText(f, "IMPORTANT");
            var ok = idx.CreateShadow(f);
            var shadowPath = PathHelper.GetShadowPath(share, shadow, f);
            Check("名为 Temp 的文件仍能建影子", ok && File.Exists(shadowPath),
                $"CreateShadow={ok}, 影子存在={File.Exists(shadowPath)}");

            // 另建一个真正的 Temp 目录验证排除仍生效
            var dir = Path.Combine(share, "Cache", "Temp");
            Directory.CreateDirectory(dir);
            var g = Path.Combine(dir, "inside.txt");
            File.WriteAllText(g, "x");
            var ok2 = idx.CreateShadow(g);
            var gp = PathHelper.GetShadowPath(share, shadow, g);
            Check("Temp 目录下的文件仍被排除", ok2 && !File.Exists(gp),
                $"CreateShadow={ok2}, 影子存在={File.Exists(gp)}");
            TryDelete(root);
        }

        Console.WriteLine();
        Console.WriteLine("=== 2. FILE_ID_BOTH_DIR_INFO 解析：与系统 API 逐项一致 ===");
        {
            var dir = Path.Combine(Environment.GetEnvironmentVariable("SMBVERIFY_DIR") ?? Path.GetTempPath(), "v252fid_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            var names = new List<string> { "中文文件测试.txt", "报告_2026年12月.docx", new string('L', 180) + ".txt" };
            for (int i = 0; i < 700; i++) names.Add($"批量文件_{i:D4}_名称加长一点.txt");
            foreach (var n in names) File.WriteAllText(Path.Combine(dir, n), "x");

            var asm = typeof(ShadowIndexer).Assembly;
            var et = asm.GetType("SMBRecycleBin.Service.Core.DirectoryFileIdEnumerator");
            Check("枚举器类型存在", et != null);
            if (et != null)
            {
                var mi = et.GetMethod("TryEnumerateFiles", BindingFlags.Public | BindingFlags.Static);
                object[] invokeArgs = { dir, null };
                bool ok = (bool)mi.Invoke(null, invokeArgs);
                Check("TryEnumerateFiles 成功", ok);

                var got = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in (System.Collections.IEnumerable)invokeArgs[1])
                {
                    var t = e.GetType();
                    got[(string)t.GetProperty("Name").GetValue(e)] =
                        (ulong)t.GetProperty("FileId").GetValue(e);
                }
                Check("条目数正确（含中文/长名/多批次）", got.Count == names.Count,
                    $"期望 {names.Count}, 实际 {got.Count}");

                int match = 0, mismatch = 0;
                foreach (var n in names)
                    if (got.TryGetValue(n, out var id) && id == Native.TrueFileId(Path.Combine(dir, n))) match++;
                    else mismatch++;
                Check("FileId 与 GetFileInformationByHandle 全一致", mismatch == 0,
                    $"一致 {match}, 不一致 {mismatch}");
            }
            TryDelete(dir);
        }

        Console.WriteLine();
        Console.WriteLine("=== 3. 同名重建（属性完全相同）在 FileId 快路径下仍能被发现 ===");
        {
            var (cfg, idx, scan, root, share, shadow, recycle) = Make("rebuild");
            var f = Path.Combine(share, "same.txt");
            var ts = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(f, "AAAA"); File.SetLastWriteTimeUtc(f, ts); idx.CreateShadow(f);
            File.Delete(f);
            File.WriteAllText(f, "BBBB"); File.SetLastWriteTimeUtc(f, ts);
            var r = scan.SyncOnce();
            Check("对账补建数 = 1", r.Created == 1, $"实际 {r.Created}");
            var entry = idx.MoveToRecycle(f);
            var content = entry != null && File.Exists(entry.RecyclePath)
                ? File.ReadAllText(entry.RecyclePath) : "<未回收>";
            Check("回收的是新文件内容", content == "BBBB", $"内容=\"{content}\"");
            TryDelete(root);
        }

        Console.WriteLine();
        Console.WriteLine("=== 4. 稳态：FileId 快路径下补建数不虚高 ===");
        {
            var (cfg, idx, scan, root, share, shadow, recycle) = Make("steady");
            for (int i = 0; i < 5; i++)
            {
                var f = Path.Combine(share, $"f{i}.txt");
                File.WriteAllText(f, "data" + i); idx.CreateShadow(f);
            }
            var r = scan.SyncOnce();
            Check("稳态补建 = 0 且回收 = 0", r.Created == 0 && r.Recovered == 0,
                $"Created={r.Created}, Recovered={r.Recovered}");
            TryDelete(root);
        }

        Console.WriteLine();
        Console.WriteLine("=== 5. 排除项匹配的三个位置维度（祖先 / 共享根自身 / 共享根之内）===");
        {
            var root = Path.Combine(Environment.GetEnvironmentVariable("SMBVERIFY_DIR") ?? Path.GetTempPath(), "v252anc_" + Guid.NewGuid().ToString("N")[..8]);
            // 祖先目录恰好叫 Temp，共享根在它之下
            var share = Path.Combine(root, "Temp", "Share");
            var shadow = Path.Combine(root, "Shadow");
            var recycle = Path.Combine(root, "Recycle");
            Directory.CreateDirectory(share); Directory.CreateDirectory(shadow); Directory.CreateDirectory(recycle);
            var cfg = new ShareConfig
            {
                Name = "T", ShareRoot = share, ShadowRoot = shadow, RecycleRoot = recycle,
                ExcludeDirectories = ["Temp"]
            };
            var idx = new ShadowIndexer(cfg, NullLogger<ShadowIndexer>.Instance);

            // (a) 祖先段不影响共享根内的普通文件
            var a = Path.Combine(share, "normal.txt");
            File.WriteAllText(a, "A");
            idx.CreateShadow(a);
            Check("祖先目录叫 Temp 时，共享根内普通文件仍受保护",
                File.Exists(PathHelper.GetShadowPath(share, shadow, a)));

            // (b) 共享根自身叫 Temp 时也不该自我排除
            var share2 = Path.Combine(root, "Branch", "Temp");
            var shadow2 = Path.Combine(root, "Shadow2");
            Directory.CreateDirectory(share2); Directory.CreateDirectory(shadow2);
            var cfg2 = new ShareConfig
            {
                Name = "T2", ShareRoot = share2, ShadowRoot = shadow2, RecycleRoot = recycle,
                ExcludeDirectories = ["Temp"]
            };
            var idx2 = new ShadowIndexer(cfg2, NullLogger<ShadowIndexer>.Instance);
            var b = Path.Combine(share2, "self.txt");
            File.WriteAllText(b, "B");
            idx2.CreateShadow(b);
            Check("共享根自身叫 Temp 时，根下文件仍受保护",
                File.Exists(PathHelper.GetShadowPath(share2, shadow2, b)));

            // (c) 共享根之内的 Temp 目录仍应排除
            var inner = Path.Combine(share, "Temp");
            Directory.CreateDirectory(inner);
            var c = Path.Combine(inner, "inside.txt");
            File.WriteAllText(c, "C");
            idx.CreateShadow(c);
            Check("共享根之内的 Temp 目录仍被排除",
                !File.Exists(PathHelper.GetShadowPath(share, shadow, c)));

            TryDelete(root);
        }

        Console.WriteLine();
        Console.WriteLine(new string('=', 60));
        Console.WriteLine($"结果: {pass} 通过, {fail} 失败");
        Console.WriteLine(new string('=', 60));
        Environment.ExitCode = fail > 0 ? 1 : 0;
    }

    static void TryDelete(string p) { try { Directory.Delete(p, true); } catch { } }

    [StructLayout(LayoutKind.Sequential)]
    struct BHFI
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    static class Native
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(IntPtr h, out BHFI info);

        public static ulong TrueFileId(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (!GetFileInformationByHandle(fs.SafeFileHandle.DangerousGetHandle(), out var i)) return 0;
            return ((ulong)i.FileIndexHigh << 32) | i.FileIndexLow;
        }
    }
}

