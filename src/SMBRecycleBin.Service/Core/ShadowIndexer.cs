using Microsoft.Extensions.Logging;
using SMBRecycleBin.Service.Models;
using System.Runtime.InteropServices;

namespace SMBRecycleBin.Service.Core;

/// <summary>
/// 硬链接影子索引器:在 ShadowRoot 中为 ShareRoot 的每个文件建立硬链接,
/// 原文件被删除后,数据通过硬链接存活,可移入回收站。
/// </summary>
public class ShadowIndexer
{
    private readonly ShareConfig _config;
    private readonly ILogger<ShadowIndexer> _logger;

    // P/Invoke: kernel32 CreateHardLink (兼容性最好,避免 File.CreateHardLink 平台兼容问题)
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateHardLinkW")]
    private static extern bool CreateHardLink(
        string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    // P/Invoke: 取文件唯一标识(NTFS FileId). 硬链接的每个路径都指向同一 MFT 记录,
    // 因此"影子是不是当前这个文件"可以用 FileId 精确判定。
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(
        IntPtr hFile, out ByHandleFileInformation lpFileInformation);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    /// <summary>
    /// 取路径对应的 FileId(卷序列号 + 文件索引)。硬链接共享同一 FileId。
    /// 失败返回 null(文件被独占锁定/权限不足/非 NTFS)。
    /// </summary>
    private static (uint Volume, ulong Index)? TryGetFileId(string path)
    {
        try
        {
            // 用最大共享权限打开, 避免因为别的进程正在读写而拿不到句柄
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (!GetFileInformationByHandle(fs.SafeFileHandle.DangerousGetHandle(),
                    out var info))
                return null;

            var index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            return (info.VolumeSerialNumber, index);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 影子路径上已有的文件是否就是 sourcePath 这个文件(同一 FileId)。
    /// 判定不了时返回 null。
    /// </summary>
    private static bool? IsSameFile(string shadowPath, string sourcePath)
    {
        var a = TryGetFileId(shadowPath);
        var b = TryGetFileId(sourcePath);
        if (a == null || b == null) return null;
        return a.Value.Volume == b.Value.Volume && a.Value.Index == b.Value.Index;
    }

    public ShadowIndexer(ShareConfig config, ILogger<ShadowIndexer> logger)
    {
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// 为指定文件创建硬链接影子(幂等:已存在则跳过)
    /// </summary>
    /// <returns>true=创建成功或已存在; false=失败</returns>
    public bool CreateShadow(string filePath) => CreateShadow(filePath, out _);

    /// <summary>
    /// 同上; newlyCreated 仅表示"本轮真的新建或重建了硬链接", 供对账器精确统计补建数。
    /// 稳态下影子已存在且 FileId 一致时返回 true 但 newlyCreated=false。
    /// </summary>
    public bool CreateShadow(string filePath, out bool newlyCreated)
    {
        bool createdNow = false;
        try
        {
            // 排除自身影子目录和回收站目录
            if (IsInProtectedZone(filePath))
            {
                newlyCreated = createdNow;
                return true;
            }

            // 排外规则
            var fileName = Path.GetFileName(filePath);
            if (PathHelper.IsExcluded(fileName, _config.ExcludePatterns))
            {
                newlyCreated = createdNow;
                return true;
            }

            var shadowPath = PathHelper.GetShadowPath(_config.ShareRoot, _config.ShadowRoot, filePath);

            // 确保影子目录存在
            var shadowDir = Path.GetDirectoryName(shadowPath);
            if (!string.IsNullOrEmpty(shadowDir) && !Directory.Exists(shadowDir))
            {
                Directory.CreateDirectory(shadowDir);
                _logger.LogDebug("创建影子目录: {ShadowDir}", PathHelper.FromLongPath(shadowDir));
            }

            // 硬链接创建
            // 幂等判断不能只看"影子路径是否存在": 旧文件被删(尤其整个目录被删)后影子会
            // 掉落为孤儿, 要等周期同步才回收; 这期间用户在原位置新建同名文件时, 若直接
            // 跳过, 新文件就没有自己的影子 —— 它被删除时会把【旧数据的影子】搬进回收站,
            // 新内容永久丢失。所以必须比对 FileId, 确认影子确实是当前这个文件。
            if (File.Exists(shadowPath))
            {
                var same = IsSameFile(shadowPath, filePath);
                if (same == true)
                {
                    _logger.LogTrace("影子已存在且指向同一文件,跳过: {Path}",
                        PathHelper.FromLongPath(filePath));
                    newlyCreated = createdNow;
                    return true;
                }

                // 不同文件(或判定不了) → 清掉旧影子重建, 宁可重建也不留错误保护
                try
                {
                    File.Delete(shadowPath);
                    _logger.LogDebug("影子指向已失效的旧文件,重建: {Path}",
                        PathHelper.FromLongPath(filePath));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "清理失效影子失败,无法为新文件建立保护: {Shadow}",
                        PathHelper.FromLongPath(shadowPath));
                    newlyCreated = false;
                    return false;
                }
            }

            // 检查原文件是否仍在(可能在 Created 事件到达前已被删除)
            if (!File.Exists(filePath))
            {
                _logger.LogTrace("原文件已不存在,跳过: {Path}", PathHelper.FromLongPath(filePath));
                newlyCreated = createdNow;
                return true;
            }

            // 检查文件大小 (MaxFileSizeMB <= 0 = 不限)
            var fileInfo = new FileInfo(filePath);
            if (_config.MaxFileSizeMB > 0 && fileInfo.Length > _config.MaxFileSizeMB * 1024L * 1024L)
            {
                _logger.LogTrace("文件过大({Size}MB),跳过: {Path}",
                    fileInfo.Length / 1024 / 1024, PathHelper.FromLongPath(filePath));
                newlyCreated = createdNow;
                return true;
            }

            // 创建硬链接 (P/Invoke kernel32)
            //
            // 必须套 \\?\ 长路径前缀: CreateHardLinkW 是裸 Win32 调用, 不认识 .NET 的长路径支持。
            // 进程 manifest 默认不含 longPathAware, 所以注册表 LongPathsEnabled=1 对它也无效。
            // 实测 327 字符路径直接调返回 Win32=3 (ERROR_PATH_NOT_FOUND), 套前缀后成功。
            // 不套的话: 长路径文件永远建不了影子 → 删除即永久丢失, 而日志只有一条 Warning。
            if (!CreateHardLink(
                    PathHelper.ToLongPath(shadowPath),
                    PathHelper.ToLongPath(filePath),
                    IntPtr.Zero))
            {
                var win32Error = Marshal.GetLastWin32Error();
                _logger.LogWarning("硬链接创建失败(Win32={Error}): {Source} → {Shadow}",
                    win32Error, PathHelper.FromLongPath(filePath), PathHelper.FromLongPath(shadowPath));
                newlyCreated = false;
                return false;
            }

            createdNow = true;
            _logger.LogDebug("硬链接创建: {Source} → {Shadow}",
                PathHelper.FromLongPath(filePath), PathHelper.FromLongPath(shadowPath));

            newlyCreated = createdNow;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "创建硬链接失败: {Path}", PathHelper.FromLongPath(filePath));
            newlyCreated = false;
            return false;
        }
    }

    /// <summary>
    /// 将文件对应的影子硬链接移到回收站
    /// </summary>
    /// <returns>RecycleEntry 或 null(失败/跳过)</returns>
    public RecycleEntry? MoveToRecycle(string deletedFilePath)
    {
        try
        {
            var shadowPath = PathHelper.GetShadowPath(
                _config.ShareRoot, _config.ShadowRoot, deletedFilePath);

            // 影子文件是否还在(可能在 SyncScanner 清理中被移走,也可能根本不存在)
            if (!File.Exists(shadowPath))
            {
                _logger.LogDebug("影子文件不存在,可能已被处理: {Path}",
                    PathHelper.FromLongPath(shadowPath));
                return null;
            }

            // 构建回收站路径(保留原始相对路径 + 时间戳防冲突)
            var relativePath = PathHelper.GetRelativePath(_config.ShareRoot, deletedFilePath);
            var timestamp = PathHelper.GetTimestamp();
            var recycleFileName = PathHelper.GetRecycleFileName(relativePath, timestamp);
            var recyclePath = Path.Combine(_config.RecycleRoot, recycleFileName);

            // 确保回收站目录存在
            var recycleDir = Path.GetDirectoryName(recyclePath);
            if (!string.IsNullOrEmpty(recycleDir) && !Directory.Exists(recycleDir))
            {
                Directory.CreateDirectory(recycleDir);
            }

            // 如果目标已存在(极小概率的同时删除),加序号
            recyclePath = EnsureUniquePath(recyclePath);

            // 获取原始文件信息 — FileInfo 是惰性加载, 必须在 Move 之前读取,
            // 否则 Move 后首次访问属性会因源路径不存在抛 FileNotFoundException
            var fileInfo = new FileInfo(shadowPath);
            var fileSize = fileInfo.Length;
            var lastWriteTime = fileInfo.LastWriteTime;

            // 移到回收站(同分区内移动很快)
            File.Move(shadowPath, recyclePath);

            var entry = new RecycleEntry
            {
                RecyclePath = recyclePath,
                OriginalPath = deletedFilePath,
                OriginalRelativePath = relativePath,
                FileSize = fileSize,
                DeletedAt = DateTime.Now,
                OriginalLastWriteTime = lastWriteTime,
                IsDirectory = false,
                ShareName = _config.Name
            };

            _logger.LogInformation("已回收: {OriginalPath} → {RecyclePath} ({Size} bytes)",
                PathHelper.FromLongPath(deletedFilePath),
                PathHelper.FromLongPath(recyclePath),
                fileSize);   // 用已固化的局部变量, 不要再碰 fileInfo (Move 后访问会抛)

            return entry;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "移入回收站失败: {Path}",
                PathHelper.FromLongPath(deletedFilePath));
            return null;
        }
    }

    /// <summary>
    /// 清理影子目录里的空目录(原文件/原目录已删除, 影子文件已被回收后留下的空壳)。
    ///
    /// 【v2.50 重要变更】原实现叫 CleanOrphanShadows, 逻辑是"原文件不存在的影子就 File.Delete"。
    /// 这是数据销毁器:
    ///   1. 全量同步先跑 RecoverOrphanedDeletes (把影子移进回收站);
    ///   2. 回收失败(磁盘满/权限/目标被占用)时影子原封不动留在影子目录;
    ///   3. 紧接着 CleanOrphanShadows 看到"原文件不存在"→ 直接 File.Delete → 唯一存活副本被永久删除。
    /// 实测: 把 RecycleRoot 配成不可写路径, MoveToRecycle 返回 null, 随后 CleanOrphanShadows
    /// 返回 1 且影子消失 —— 回收站工具自己把数据删了, 而且不发一条日志。
    ///
    /// 现在只删空目录, 绝不删任何影子文件: 回收失败留下的影子必须留着等下一轮重试。
    /// </summary>
    public int CleanEmptyShadowDirectories()
    {
        int removed = 0;
        try
        {
            if (!Directory.Exists(_config.ShadowRoot))
                return 0;

            // 深度优先从叶子往上删, 一次 Directory.Delete 只对空目录生效
            foreach (var dir in Directory.EnumerateDirectories(
                         _config.ShadowRoot, "*", SearchOption.AllDirectories)
                         .OrderByDescending(d => d.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir, recursive: false);
                        removed++;
                    }
                }
                catch { /* 非空/被占用/权限不足 → 跳过 */ }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "清理空影子目录时出错");
        }
        return removed;
    }

    /// <summary>
    /// 确保路径唯一(如果存在则加序号)
    /// 序号加在时间戳之前(name_(1).yyyyMMdd_HHmmss.ext),
    /// 保证 GUI 文件名正则 ^name.ts.ext$ 仍能解析, 文件不会在列表中隐形
    /// </summary>
    private static string EnsureUniquePath(string path)
    {
        if (!File.Exists(path))
            return path;

        var dir = Path.GetDirectoryName(path) ?? ".";
        var nameWithoutExt = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);

        // nameWithoutExt 形如 "report.20260728_120000" → 拆出基础名和时间戳
        var baseName = nameWithoutExt;
        var tsSuffix = "";
        var tsMatch = System.Text.RegularExpressions.Regex.Match(
            nameWithoutExt, @"^(?<base>.+?)(?<ts>\.\d{8}_\d{6})$");
        if (tsMatch.Success)
        {
            baseName = tsMatch.Groups["base"].Value;
            tsSuffix = tsMatch.Groups["ts"].Value;
        }

        var counter = 1;
        string newPath;
        do
        {
            newPath = Path.Combine(dir, $"{baseName}_({counter}){tsSuffix}{ext}");
            counter++;
        } while (File.Exists(newPath));

        return newPath;
    }

    /// <summary>
    /// 检查路径是否在保护区内(影子目录/回收站/排除目录)
    /// </summary>
    private bool IsInProtectedZone(string path)
    {
        // 用严格的"是否在其下"判断, 而非 StartsWith:
        // D:\ShadowIndex2 不应被误判为在 D:\ShadowIndex 内
        if (PathHelper.IsUnderPath(path, _config.ShadowRoot) ||
            PathHelper.IsUnderPath(path, _config.RecycleRoot))
            return true;

        var normalized = PathHelper.NormalizePath(path);

        // 【v2.52】排除项只在【共享根之内】的相对路径上匹配, 且只对目录段生效:
        //  1) 不能命中文件名段 —— 否则名为 Temp(无扩展名)的普通文件被静默排除;
        //  2) 不能匹配 ShareRoot 之外的祖先目录 —— 否则把共享根放在
        //     D:\Temp\Share 这类路径下时, 整个共享都会被判进排除区, 一个影子都不建。
        // 这个祖先误伤从 v2.45 引入段匹配时就存在, 本轮回归测试(临时目录位于
        // AppData\Local\Temp)把它暴露了出来。
        string directoryPart;
        try
        {
            var rel = PathHelper.GetRelativePath(_config.ShareRoot, normalized);
            // rel 为空(path == ShareRoot)时 GetDirectoryName("") 会抛 ArgumentException,
            // 短路掉, 别拿异常当控制流。
            directoryPart = string.IsNullOrEmpty(rel) ? "" : (Path.GetDirectoryName(rel) ?? "");
        }
        catch
        {
            directoryPart = "";     // 不在共享根下 → 排除项不适用
        }

        foreach (var excludeDir in _config.ExcludeDirectories)
        {
            // 按【路径段】匹配, 不做子串匹配:
            // 否则目录名恰好等于排除项的业务目录(如把系统目录备份进共享)会被静默剥离保护,
            // 而且 CreateShadow 仍然返回 true, 调用方毫无察觉。
            if (PathHasSegmentSequence(directoryPart, excludeDir))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 判断路径的段序列中是否出现 excludeDir 的段序列(完整的目录层级匹配)
    /// 支持排除项写成单段("Temp")或多段("\Temp\Cache")
    /// </summary>
    private static bool PathHasSegmentSequence(string normalizedPath, string excludeDir)
    {
        if (string.IsNullOrWhiteSpace(excludeDir)) return false;

        var pathSegments = normalizedPath.Split(
            Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var excludeSegments = excludeDir
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

        if (excludeSegments.Length == 0 || excludeSegments.Length > pathSegments.Length)
            return false;

        for (int start = 0; start + excludeSegments.Length <= pathSegments.Length; start++)
        {
            var matched = true;
            for (int offset = 0; offset < excludeSegments.Length; offset++)
            {
                if (!string.Equals(pathSegments[start + offset], excludeSegments[offset],
                        StringComparison.OrdinalIgnoreCase))
                {
                    matched = false;
                    break;
                }
            }
            if (matched) return true;
        }

        return false;
    }
}
