using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace SMBRecycleBin.Service.Core;

/// <summary>
/// 路径工具:长路径支持、相对路径计算、通配符匹配
/// </summary>
public static class PathHelper
{
    /// <summary>转成 \\?\ 长路径格式</summary>
    public static string ToLongPath(string path)
    {
        if (path.StartsWith(@"\\?\"))
            return path;

        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // 盘根 "C:\" 去掉分隔符后是 "C:", 拼成 \\?\C: 是非法路径, 必须把分隔符加回去
        if (trimmed.Length == 2 && trimmed[1] == ':')
            return @"\\?\" + trimmed + Path.DirectorySeparatorChar;

        // UNC 路径 \\server\share 必须写成 \\?\UNC\server\share
        if (trimmed.StartsWith(@"\\"))
            return @"\\?\UNC\" + trimmed[2..];

        return @"\\?\" + trimmed;
    }

    /// <summary>去掉 \\?\ 前缀</summary>
    public static string FromLongPath(string path)
    {
        if (path.StartsWith(@"\\?\"))
        {
            var rest = path[4..];
            // 还原 UNC: \\?\UNC\server\share → \\server\share
            if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
                return @"\\" + rest[4..];
            return rest;
        }
        return path;
    }

    /// <summary>路径标准化(统一分隔符、去尾/ )</summary>
    public static string NormalizePath(string path)
    {
        return FromLongPath(path)
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .TrimEnd(Path.DirectorySeparatorChar);
    }

    /// <summary>获取相对于根目录的相对路径</summary>
    public static string GetRelativePath(string root, string fullPath)
    {
        // 必须做目录边界校验: 单纯 StartsWith 会把 C:\Share2\a.txt 算成 C:\Share 下的 "2\a.txt",
        // 静默返回错误结果而不报错 (IsUnderPath 已实现严格判断, 这里复用它)
        if (!IsUnderPath(fullPath, root))
        {
            throw new InvalidOperationException(
                $"路径 '{fullPath}' 不在根目录 '{root}' 下");
        }

        var normalizedRoot = NormalizePath(root);
        var normalizedFull = NormalizePath(fullPath);
        return normalizedFull[normalizedRoot.Length..].TrimStart(Path.DirectorySeparatorChar);
    }

    /// <summary>构建影子路径(ShareRoot → ShadowRoot 映射)</summary>
    public static string GetShadowPath(string shareRoot, string shadowRoot, string originalPath)
    {
        var rel = GetRelativePath(shareRoot, originalPath);
        return Path.Combine(shadowRoot, rel);
    }

    // 排除模式编译缓存: 建链阶段每个文件 × 每个模式都要匹配, 重复编译正则是主要开销之一
    private static readonly ConcurrentDictionary<string, Regex> PatternCache = new(StringComparer.Ordinal);

    private static Regex GetPatternRegex(string pattern)
    {
        return PatternCache.GetOrAdd(pattern, static p =>
        {
            var regex = "^" + Regex.Escape(p)
                .Replace("\\*", ".*")
                .Replace("\\?", ".") + "$";
            return new Regex(regex, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        });
    }

    /// <summary>检查文件名是否匹配排除模式(支持 * 和 ? 通配符)</summary>
    public static bool MatchesPattern(string name, string pattern)
    {
        return GetPatternRegex(pattern).IsMatch(name);
    }

    /// <summary>文件名是否命中任意排除模式</summary>
    public static bool IsExcluded(string name, string[] excludePatterns)
    {
        if (excludePatterns.Length == 0) return false;
        foreach (var p in excludePatterns)
        {
            if (MatchesPattern(name, p)) return true;
        }
        return false;
    }

    /// <summary>获取时间戳字符串(yyyyMMdd_HHmmss)</summary>
    public static string GetTimestamp()
    {
        return DateTime.Now.ToString("yyyyMMdd_HHmmss");
    }

    /// <summary>为回收站文件生成唯一文件名(避免同名冲突)</summary>
    public static string GetRecycleFileName(string originalName, string timestamp)
    {
        var dir = Path.GetDirectoryName(originalName) ?? "";
        var nameWithoutExt = Path.GetFileNameWithoutExtension(originalName);
        var ext = Path.GetExtension(originalName);

        var result = Path.Combine(dir, $"{nameWithoutExt}.{timestamp}{ext}");
        return result;
    }

    /// <summary>检查 childPath 是否在 parentDir 目录下 (含目录本身)</summary>
    public static bool IsUnderPath(string childPath, string parentDir)
    {
        if (string.IsNullOrEmpty(childPath) || string.IsNullOrEmpty(parentDir))
            return false;

        var normalized = NormalizePath(childPath);
        var normalizedParent = NormalizePath(parentDir);
        return normalized.StartsWith(normalizedParent, StringComparison.OrdinalIgnoreCase)
            && (normalized.Length == normalizedParent.Length
                || normalized[normalizedParent.Length] == Path.DirectorySeparatorChar);
    }
}
