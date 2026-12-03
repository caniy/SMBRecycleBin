using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SMBRecycleBin.Service.Core;

/// <summary>
/// 用一次目录枚举把每个文件的 64-bit FileId 一起带回来。
///
/// 【为什么需要它】
/// 全量对账要判断"影子是不是当前这个文件的"。属性（Length/LastWriteTime）判断不了 ——
/// 硬链接影子与原件共享 MFT，属性天然同步；而"同名重建"时新文件属于另一个 MFT，
/// 只要新旧文件长度和时间戳碰巧相同（解压、同步、整批复制时很常见），属性启发式就会误判，
/// 删掉新文件后回收到的是旧数据（v2.45 P0-1 回归，v2.51 已实测复现）。
///
/// 唯一可靠的办法是比 FileId。但逐文件调 GetFileInformationByHandle 要打开两次句柄
/// （影子 + 原件），1 亿文件就是 2 亿次随机 open，机械阵列上以天计。
///
/// FILE_ID_BOTH_DIR_INFO 的设计用途正是这个：枚举目录时内核顺带把 FileId、大小、
/// 时间戳一起返回。所以**每个目录 2 个句柄就能拿到全部 FileId**，且比的是精确身份，
/// 不需要牺牲正确性换取 IO。
///
/// 实测（本机 NTFS，5 万文件单目录）：0.02s、1 个目录句柄、98 个缓冲批次；
/// 枚举得到的 FileId 与逐文件 GetFileInformationByHandle 的 nFileIndexHigh/Low
/// 组合逐项一致；同一路径重建的新旧文件 FileId 不同，可区分。
///
/// 非 NTFS / 网络路径 / 权限不足时返回 false，调用方应回退到保守路径，绝不可当成"目录为空"。
/// </summary>
internal static class DirectoryFileIdEnumerator
{
    /// <summary>目录项：文件名、64-bit FileId（NTFS file reference）、大小</summary>
    public readonly record struct Entry(string Name, ulong FileId, long Size);

    private const uint FILE_LIST_DIRECTORY = 0x0001;
    private const uint FILE_SHARE_ALL = 0x0007;          // READ | WRITE | DELETE
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;

    /// <summary>FILE_INFO_BY_HANDLE_CLASS.FileIdBothDirectoryInfo</summary>
    private const int FileIdBothDirectoryInfo = 10;
    private const int ERROR_NO_MORE_FILES = 18;

    private const int BufferSize = 64 * 1024;
    private const int MaxBatches = 1_000_000;            // 防御性上限，防止异常时死循环

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(
        IntPtr hFile, int fileInformationClass, IntPtr lpBuffer, uint dwBufferSize);

    /// <summary>
    /// 枚举目录下的一层文件（不含子目录、不含递归）。
    /// 返回 false 表示"读不出来"——调用方必须回退，不能当作空目录。
    /// </summary>
    public static bool TryEnumerateFiles(string dirPath, out List<Entry> entries)
    {
        entries = new List<Entry>(64);

        using var handle = CreateFile(dirPath, FILE_LIST_DIRECTORY, FILE_SHARE_ALL,
            IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (handle.IsInvalid)
            return false;

        var buffer = Marshal.AllocHGlobal(BufferSize);
        try
        {
            for (int batch = 0; batch < MaxBatches; batch++)
            {
                if (!GetFileInformationByHandleEx(handle.DangerousGetHandle(),
                        FileIdBothDirectoryInfo, buffer, BufferSize))
                {
                    // 正常结束：内核已经没有更多条目
                    return Marshal.GetLastWin32Error() == ERROR_NO_MORE_FILES;
                }

                int offset = 0;
                while (true)
                {
                    // 布局（x64，FILE_ID_BOTH_DIR_INFO）:
                    //   0 NextEntryOffset / 24 LastWriteTime / 40 EndOfFile
                    //  56 FileAttributes / 60 FileNameLength / 96 FileId / 104 FileName
                    uint nextOffset = (uint)Marshal.ReadInt32(buffer, offset);
                    long lastWriteTime = Marshal.ReadInt64(buffer, offset + 24);
                    long size = Marshal.ReadInt64(buffer, offset + 40);
                    uint attributes = (uint)Marshal.ReadInt32(buffer, offset + 56);
                    uint nameLength = (uint)Marshal.ReadInt32(buffer, offset + 60);
                    ulong fileId = (ulong)Marshal.ReadInt64(buffer, offset + 96);

                    string? name = Marshal.PtrToStringUni(buffer + offset + 104, (int)(nameLength / 2));

                    if (!string.IsNullOrEmpty(name)
                        && name != "."
                        && name != ".."
                        && (attributes & FILE_ATTRIBUTE_DIRECTORY) == 0)
                    {
                        entries.Add(new Entry(name, fileId, size));
                    }

                    if (nextOffset == 0) break;
                    offset += (int)nextOffset;
                }
            }

            return false;   // 批次上限用尽，视为不可信
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
