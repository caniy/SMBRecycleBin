using Microsoft.Extensions.Logging;
using SMBRecycleBin.Service.Models;
using System.Collections.Concurrent;

namespace SMBRecycleBin.Service.Core;

/// <summary>
/// 文件系统事件类型
/// </summary>
public enum FileEventType
{
    Created,
    Deleted,
    Renamed,
    Changed
}

/// <summary>
/// 文件系统事件
/// </summary>
public record FileEvent(
    FileEventType Type,
    string FullPath,
    string? OldFullPath = null  // Renamed 时用到旧路径
);

/// <summary>
/// 文件系统实时监听器(基于 FileSystemWatcher)
/// 已知缺陷:高负载下缓冲区溢出可能丢事件 → 由 PeriodicSyncScanner 补缺
/// </summary>
public class FileMonitor : IDisposable
{
    private readonly ShareConfig _config;
    private readonly ILogger<FileMonitor> _logger;
    private readonly int _bufferSizeKB;
    private FileSystemWatcher? _watcher;

    /// <summary>高优先级事件队列(实时事件优先处理)</summary>
    private readonly ConcurrentQueue<FileEvent> _eventQueue = new();

    /// <summary>已处理路径的去重表: key → 去重到期时间(Environment.TickCount64)</summary>
    private readonly ConcurrentDictionary<string, long> _recentEvents = new();

    /// <summary>同类事件去重窗口(毫秒)</summary>
    private const int DedupWindowMs = 2000;

    /// <summary>去重表超过该条目数时触发一次过期清扫</summary>
    private const int DedupPurgeThreshold = 8192;

    /// <summary>触发事件数(统计)</summary>
    private long _eventCount;
    public long EventCount => _eventCount;

    public FileMonitor(ShareConfig config, ILogger<FileMonitor> logger, int bufferSizeKB = 4096)
    {
        _config = config;
        _logger = logger;
        _bufferSizeKB = bufferSizeKB;
    }

    /// <summary>启动监听</summary>
    public void Start()
    {
        // 清理可能存在的半初始化 watcher(上次 Start 抛异常后重试)
        if (_watcher != null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }

        _watcher = new FileSystemWatcher(_config.ShareRoot)
        {
            IncludeSubdirectories = true,
            // 只监听改名/新建/删除。LastWrite/Size 会让每次写入都产生 Changed 事件,
            // 而 Changed 在业务上完全不用 —— 白白占用队列处理配额, 还会挤掉真实的删除事件。
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
            InternalBufferSize = _bufferSizeKB * 1024,
            EnableRaisingEvents = false
        };

        _watcher.Created += OnCreated;
        _watcher.Deleted += OnDeleted;
        _watcher.Renamed += OnRenamed;
        _watcher.Changed += OnChanged;
        _watcher.Error += OnError;

        _watcher.EnableRaisingEvents = true;

        // 启动成功才记日志(离线重试每分钟一次, 避免刷日志)
        _logger.LogInformation("启动文件监听: {ShareRoot}", _config.ShareRoot);
    }

    /// <summary>停止监听</summary>
    public void Stop()
    {
        if (_watcher != null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }
        _logger.LogInformation("文件监听已停止: {ShareRoot}", _config.ShareRoot);
    }

    /// <summary>出队一个事件(非阻塞)</summary>
    public bool TryDequeue(out FileEvent? fileEvent)
    {
        return _eventQueue.TryDequeue(out fileEvent);
    }

    /// <summary>当前队列积压数</summary>
    public int QueueCount => _eventQueue.Count;

    private void OnCreated(object sender, FileSystemEventArgs e)
    {
        EnqueueEvent(new FileEvent(FileEventType.Created, e.FullPath));
    }

    private void OnDeleted(object sender, FileSystemEventArgs e)
    {
        EnqueueEvent(new FileEvent(FileEventType.Deleted, e.FullPath));
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        EnqueueEvent(new FileEvent(FileEventType.Renamed, e.FullPath, e.OldFullPath));
    }

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        EnqueueEvent(new FileEvent(FileEventType.Changed, e.FullPath));
    }

    private void OnError(object sender, ErrorEventArgs e)
    {
        var ex = e.GetException();
        _logger.LogWarning(ex, "FileSystemWatcher 错误: {ShareRoot}", _config.ShareRoot);
    }

    private void EnqueueEvent(FileEvent fileEvent)
    {
        // 去重:同一路径的同类事件在 2 秒内忽略
        // Deleted 不去重 — 同一路径可能被「删除→恢复→再删除」, 吞掉就意味着文件丢失
        if (fileEvent.Type != FileEventType.Deleted)
        {
            var key = $"{fileEvent.Type}:{fileEvent.FullPath}";
            var now = Environment.TickCount64;
            var expireAt = now + DedupWindowMs;

            if (_recentEvents.TryGetValue(key, out var existing))
            {
                if (existing > now)
                    return;                 // 窗口内重复事件, 丢弃

                _recentEvents[key] = expireAt;   // 已过期, 续期后放行
            }
            else if (!_recentEvents.TryAdd(key, expireAt))
            {
                return;                     // 并发下别的线程刚加入
            }

            // 惰性清扫: 替代"每事件起一个 Task 等待 2 秒"的旧实现
            // (旧做法在批量删除时会产生与事件数同量级的 Task 和定时器, 压垮线程池)
            if (_recentEvents.Count > DedupPurgeThreshold)
            {
                foreach (var kvp in _recentEvents)
                {
                    if (kvp.Value <= now)
                        _recentEvents.TryRemove(kvp.Key, out _);
                }
            }
        }

        _eventQueue.Enqueue(fileEvent);
        Interlocked.Increment(ref _eventCount);
    }

    public void Dispose()
    {
        Stop();
    }
}
