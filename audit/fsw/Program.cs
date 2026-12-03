// 验证 FileSystemWatcher.InternalBufferSize 在实际系统上的可用上限
// 项目默认配置 MonitorConfig.BufferSizeKB = 65536 (即 64MB)

var testDir = Path.Combine(Path.GetTempPath(), "fsw_buf_test_" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(testDir);
Console.WriteLine($"测试目录: {testDir}");
Console.WriteLine($"OS: {Environment.OSVersion}");
Console.WriteLine(new string('-', 70));

int[] sizesKB = { 4, 8, 64, 256, 1024, 4096, 8192, 16384, 32768, 65536 };

foreach (var kb in sizesKB)
{
    try
    {
        using var w = new FileSystemWatcher(testDir)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = kb * 1024,
            EnableRaisingEvents = false
        };
        // 关键: 属性设上去不报错不代表内核接受, 开启事件才会真正调用 ReadDirectoryChangesW
        w.EnableRaisingEvents = true;
        Console.WriteLine($"  {kb,6} KB ({kb / 1024.0,6:F1} MB) : 启动成功");
        w.EnableRaisingEvents = false;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  {kb,6} KB ({kb / 1024.0,6:F1} MB) : 失败 -> {ex.GetType().Name}: {ex.Message}");
    }
}

try { Directory.Delete(testDir, true); } catch { }
