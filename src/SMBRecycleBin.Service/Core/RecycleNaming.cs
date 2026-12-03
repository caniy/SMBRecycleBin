using System.Globalization;
using System.Text.RegularExpressions;

namespace SMBRecycleBin.Service.Core;

/// <summary>
/// 回收站文件名协议 —— 服务端与 GUI 共用的唯一实现。
///
/// 编码格式: {原文件名去扩展名}.{yyyyMMdd_HHmmss}{扩展名}
/// 同名同秒冲突时序号放在时间戳【之前】: {name}_(1).{ts}.{ext}
///   (序号放时间戳之后会让 GUI 正则解析失败 → 文件在列表里隐形, v2.41 踩过这个坑)
///
/// 【v2.50】这套格式原来在两端各写一份正则: Service 一份、GUI 一份, 语义稍有差异就出事故。
/// 最典型的是服务端 RecycleBinManager.Restore() —— 它直接把回收站里的相对路径拼回 ShareRoot,
/// 恢复出来的文件名带着 ".20260101_101010" 后缀, 批量恢复时引用关系、快捷方式、脚本路径全断。
/// 现在统一走这个类, 两端不会再分叉。
/// </summary>
public static class RecycleNaming
{
    /// <summary>删除时间戳格式(写入文件名)</summary>
    public const string TimestampFormat = "yyyyMMdd_HHmmss";

    /// <summary>
    /// 完整锚定: 名字 + 时间戳 + 可选扩展名。
    /// name 组用非贪婪, 保证 "报告.20260101_101010.docx" 解析出 name="报告" 而不是 "报告.20260101_101010"。
    /// </summary>
    private static readonly Regex Pattern = new(
        @"^(?<name>.+?)\.(?<ts>\d{8}_\d{6})(?<ext>\.[^.]+)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>把原始文件名编码为回收站文件名(仅文件名, 不含目录)</summary>
    public static string EncodeFileName(string originalFileName, string timestamp)
    {
        var nameWithoutExt = Path.GetFileNameWithoutExtension(originalFileName);
        var ext = Path.GetExtension(originalFileName);
        return $"{nameWithoutExt}.{timestamp}{ext}";
    }

    /// <summary>
    /// 解析回收站文件名。成功时 originalFileName 是剥掉时间戳后的原名。
    /// 不符合协议(手工放进来的文件、旧版本遗留格式)返回 false, 调用方应保守处理。
    /// </summary>
    public static bool TryParseFileName(
        string recycleFileName, out string originalFileName, out DateTime deletedAt)
    {
        originalFileName = recycleFileName;
        deletedAt = default;

        var m = Pattern.Match(recycleFileName);
        if (!m.Success) return false;

        if (!DateTime.TryParseExact(m.Groups["ts"].Value, TimestampFormat,
                CultureInfo.InvariantCulture, DateTimeStyles.None, out deletedAt))
            return false;

        originalFileName = m.Groups["name"].Value + m.Groups["ext"].Value;
        return true;
    }

    /// <summary>
    /// 解析回收站【相对路径】→ 原始【相对路径】。
    /// 解析失败时原样返回: 宁可恢复出一个带时间戳的名字, 也不能因为格式不认识就拒绝恢复。
    /// </summary>
    public static string RestoreRelativePath(string recycleRelativePath)
    {
        var dir = Path.GetDirectoryName(recycleRelativePath) ?? string.Empty;
        var file = Path.GetFileName(recycleRelativePath);

        if (!TryParseFileName(file, out var originalName, out _))
            return recycleRelativePath;

        return string.IsNullOrEmpty(dir) ? originalName : Path.Combine(dir, originalName);
    }
}
