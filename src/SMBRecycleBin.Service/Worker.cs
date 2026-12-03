using Microsoft.Extensions.Options;
using SMBRecycleBin.Service.Core;
using SMBRecycleBin.Service.Models;
using System.Collections.Concurrent;

namespace SMBRecycleBin.Service;

/// <summary>
/// 回收站服务主控器:协调 FileMonitor + ShadowIndexer + PeriodicSyncScanner + RecycleBinManager
/// 通过 IOptionsMonitor 自动感知配置文件变更, 无需 IPC 热加载
/// </summary>
public class Worker : BackgroundService
{
    private List<ShareConfig> _shares;
    private readonly MonitorConfig _monitorConfig;
    private readonly ILogger<Worker> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IOptionsMonitor<List<ShareConfig>> _sharesMonitor;
    private IDisposable? _changeSub;

    private readonly ConcurrentDictionary<string, FileMonitor> _monitors = new();
    private readonly ConcurrentDictionary<string, ShadowIndexer> _indexers = new();
    private readonly ConcurrentDictionary<string, PeriodicSyncScanner> _scanners = new();
    private readonly ConcurrentDictionary<string, RecycleBinManager> _recycleManagers = new();

    private readonly object _reloadLock = new();
    private bool _isReloading;

    /// <summary>后台同步(首次扫描/周期扫描)是否正在运行, 防止重入 (0=空闲 1=运行中)</summary>
    /// <remarks>
    /// 【v2.50】原来是 volatile bool + "先判断后赋值", 这是非原子 check-then-set:
    /// 主循环的 15 分钟定时和 HotReload 里的 Task.Run 同时看到 false 就会跑两轮,
    /// 同一影子被两个线程 MoveToRecycle → 一个成功一个抛 IOException, 回收站里还会多出 _ (1) 序列。
    /// 改用 Interlocked.CompareExchange。
    /// </remarks>
    private int _syncRunning;

    // 共享根目录缺失/监听启动失败的共享(硬盘轮换、盘符变更场景)
    // 由主循环每分钟重试, 目录恢复后自动重启监听, 不影响其他共享
    //
    // 【v2.50】原来是 HashSet<string>。主循环线程在遍历它(ToArray)时, 配置热加载线程
    // 会在 StopAllMonitors 里 Clear() —— HashSet 非线程安全, 并发 Clear + 枚举会抛
    // InvalidOperationException("Collection was modified") 或读到损坏内部数组。
    // 这个异常会冒到 ExecuteAsync 的 catch → 整个主循环退出, 服务"在跑"但什么都不做。
    private readonly ConcurrentDictionary<string, byte> _offlineShares =
        new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastOfflineRetry = DateTime.MinValue;

    public Worker(
        IOptionsMonitor<List<ShareConfig>> shares,
        IOptions<MonitorConfig> monitorOptions,
        ILogger<Worker> logger,
        ILoggerFactory loggerFactory)
    {
        _sharesMonitor = shares;
        _monitorConfig = monitorOptions.Value;
        _shares = shares.CurrentValue.Where(s => s.Enabled).ToList();
        _logger = logger;
        _loggerFactory = loggerFactory;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("SMB 共享回收站服务启动中...");

        try
        {
            StartAllMonitors();
            _logger.LogInformation("服务已就绪, 监控 {Count} 个共享, 配置文件变更自动热加载", _shares.Count);

            // 订阅配置文件变更 (IOptionsMonitor 内置 reloadOnChange)
            _changeSub = _sharesMonitor.OnChange((newShares, _) =>
            {
                _logger.LogInformation("检测到配置文件变更, 触发热加载...");
                HotReload(newShares);
            });

            // 首次全量扫描: 必须放后台执行。
            // 放在启动路径里同步跑会让服务在 SCM 看来"30 秒内没起来"(大共享扫描可达数十分钟),
            // 被判为启动失败; 同时这期间实时事件也得不到处理。
            _ = Task.Run(() => RunSyncPass(initial: true), CancellationToken.None);

            // 主循环:处理事件队列 + 定期同步
            // 【v2.50】间隔从配置读(原来硬编码 15 分钟, 而 appsettings 里的
            // Monitor.SyncIntervalMinutes 根本没人绑定 → 改配置不生效)
            var syncMinutes = _monitorConfig.SyncIntervalMinutes > 0
                ? _monitorConfig.SyncIntervalMinutes
                : 15;
            var syncInterval = TimeSpan.FromMinutes(syncMinutes);
            var lastSync = DateTime.Now;
            _logger.LogInformation("全量对账间隔: {Minutes} 分钟", syncMinutes);

            while (!stoppingToken.IsCancellationRequested)
            {
                ProcessEvents();

                if (Volatile.Read(ref _syncRunning) == 0 && DateTime.Now - lastSync > syncInterval)
                {
                    lastSync = DateTime.Now;
                    _ = Task.Run(() => RunSyncPass(initial: false), CancellationToken.None);
                }

                await Task.Delay(100, stoppingToken);

                // 离线共享重试: 目录恢复后自动重启监听(硬盘轮换/盘后插入场景)
                if (!_offlineShares.IsEmpty && DateTime.Now - _lastOfflineRetry > TimeSpan.FromMinutes(1))
                {
                    _lastOfflineRetry = DateTime.Now;
                    foreach (var name in _offlineShares.Keys.ToList())
                    {
                        var share = _shares.FirstOrDefault(s => s.Name == name);
                        if (share != null && _monitors.TryGetValue(name, out var monitor))
                        {
                            TryStartMonitor(share, monitor, isRetry: true);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "服务运行出错");
            // 【v2.50】不能只 StopApplication: .NET 6+ 的 BackgroundService 异常默认是
            // StopHost, 宿主"干净地"停下、退出码 0, SCM 认为正常退出 → 不触发
            // sc failure 里配的 restart。结果是服务挂了、保护停了、没人知道。
            // 必须用非零退出码才会触发 SCM 的恢复动作。
            // 【v2.51】退出前必须先 flush。
            // Serilog 配的是 WriteTo.Async(a => a.File(...)), 而 Log.CloseAndFlush() 写在
            // ServiceRunner 的 finally 里 —— Environment.Exit 不走 finally, 异步队列来不及落盘。
            // 实测: 直接 Exit 时崩溃日志 0 字节; 先 CloseAndFlush 才有完整堆栈。
            // 否则服务确实会被 SCM 重启, 但"为什么挂"永远查不到, 与 P1-1 的初衷相悖。
            // 【v2.52】CloseAndFlush 自己也可能抛(磁盘满 / 日志文件被占用 / 句柄失效)。
            // 一旦抛出, 后面的 Exit 就不执行 —— 服务卡在异常上, SCM 等超时,
            // 既不重启也不退出, 比原问题更糟。日志写不出去也必须退。
            try { Serilog.Log.CloseAndFlush(); } catch { }
            Environment.Exit(1);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("SMB 共享回收站服务正在停止...");
        _changeSub?.Dispose();
        StopAllMonitors();
        _logger.LogInformation("服务已停止");
        await base.StopAsync(cancellationToken);
    }

    #region 配置热加载 (IOptionsMonitor)

    private void HotReload(IList<ShareConfig> newShares)
    {
        lock (_reloadLock)
        {
            if (_isReloading)
            {
                _logger.LogInformation("热加载已在执行,跳过");
                return;
            }
            _isReloading = true;
        }

        try
        {
            var enabled = newShares.Where(s => s.Enabled).ToList();
            _logger.LogInformation("热加载: {Count} 个启用共享 (共 {Total} 个配置)",
                enabled.Count, newShares.Count);

            // 停止旧监控
            StopAllMonitors();

            // 应用新配置
            _shares = enabled;

            // 启动新监控 (StopAllMonitors 已清空各字典与离线集合)
            StartAllMonitors();

            // 新增共享需要建链路, 同样放后台, 避免热加载把事件处理卡住
            _ = Task.Run(() => RunSyncPass(initial: true), CancellationToken.None);

            _logger.LogInformation("热加载完成: {Count} 个共享已启用", _shares.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "配置热加载失败");
        }
        finally
        {
            lock (_reloadLock) { _isReloading = false; }
        }
    }

    #endregion

    #region 监控启停

    private void StartAllMonitors()
    {
        _logger.LogInformation("启用 {Count} 个共享监控: {Shares}",
            _shares.Count,
            string.Join(", ", _shares.Select(s => s.Name)));

        var allErrors = new List<string>();
        foreach (var share in _shares)
        {
            allErrors.AddRange(share.Validate());
        }
        if (allErrors.Count > 0)
        {
            foreach (var error in allErrors)
                _logger.LogError("配置错误: {Error}", error);
            return;
        }

        foreach (var share in _shares)
        {
            InitializeShare(share);
        }

        // 先启动实时监听, 再交给后台做全量扫描。
        // 顺序很重要: 若先扫描后监听, 扫描期间(可能几十分钟)发生的删除完全收不到事件,
        // 只能等下一轮周期扫描才发现; 反之监听先进队列, 扫描补完历史影子后再统一消费,
        // 能覆盖"文件已建影子 → 扫描尚未结束 → 该文件被删"这段窗口。
        foreach (var share in _shares)
        {
            if (_monitors.TryGetValue(share.Name, out var monitor))
            {
                TryStartMonitor(share, monitor, isRetry: false);
            }
        }

        if (_offlineShares.Count > 0)
            _logger.LogWarning("以下 {Count} 个共享离线(目录不存在), 将每分钟自动重试: {Shares}",
                _offlineShares.Count, string.Join(", ", _offlineShares));
        else
            _logger.LogInformation("所有共享监控已启动");
    }

    /// <summary>
    /// 尝试启动单个共享的文件监听。目录缺失/启动失败时标记为离线, 不抛异常,
    /// 由主循环每分钟重试 — 硬盘轮换、盘符变更、盘后插入场景下服务保持存活
    /// </summary>
    private void TryStartMonitor(ShareConfig share, FileMonitor monitor, bool isRetry)
    {
        try
        {
            monitor.Start();
            if (_offlineShares.TryRemove(share.Name, out _) || isRetry)
                _logger.LogInformation("[{Share}] 共享已上线, 监听已启动: {Root}", share.Name, share.ShareRoot);
        }
        catch (Exception ex)
        {
            if (_offlineShares.TryAdd(share.Name, 0))
                _logger.LogWarning(ex, "[{Share}] 共享离线, 监听未启动: {Root} (每分钟自动重试)",
                    share.Name, share.ShareRoot);
        }
    }

    /// <summary>
    /// 执行一轮同步(全量扫描 + 自动清理)。始终在后台线程运行, 不阻塞事件处理。
    /// </summary>
    private void RunSyncPass(bool initial)
    {
        // 原子抢占: 两个线程同时进来只有一个能跑
        if (Interlocked.CompareExchange(ref _syncRunning, 1, 0) != 0)
        {
            _logger.LogDebug("上一轮同步尚未结束, 跳过本轮");
            return;
        }

        try
        {
            // 用快照: 热加载可能在中途替换 _shares
            var shares = _shares.ToList();
            if (initial)
                _logger.LogInformation("开始首次全量扫描 ({Count} 个共享)...", shares.Count);
            foreach (var share in shares)
            {
                if (_scanners.TryGetValue(share.Name, out var scanner))
                {
                    try
                    {
                        var result = scanner.SyncOnce();
                        _logger.LogInformation(
                            "[{Share}] 扫描完成: 补建={Created}, 回收={Recovered}, 清理={Cleaned}",
                            share.Name, result.Created, result.Recovered, result.Cleaned);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[{Share}] 全量扫描失败", share.Name);
                    }
                }

                if (_recycleManagers.TryGetValue(share.Name, out var rm))
                {
                    try
                    {
                        rm.AutoCleanup();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[{Share}] 自动清理失败", share.Name);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "后台同步出错");
        }
        finally
        {
            Volatile.Write(ref _syncRunning, 0);
        }
    }

    private void StopAllMonitors()
    {
        foreach (var kvp in _monitors)
        {
            try { kvp.Value.Stop(); } catch { }
            try { kvp.Value.Dispose(); } catch { }
        }
        _monitors.Clear();
        _indexers.Clear();
        _scanners.Clear();
        _recycleManagers.Clear();
        _offlineShares.Clear();
    }

    #endregion

    private void InitializeShare(ShareConfig share)
    {
        _logger.LogInformation("初始化共享: {Name} ({Root})", share.Name, share.ShareRoot);

        // 复用 DI 的 ILoggerFactory(接入 Serilog, 不再每共享新建/泄漏)
        var indexer = new ShadowIndexer(share, _loggerFactory.CreateLogger<ShadowIndexer>());
        var monitor = new FileMonitor(share, _loggerFactory.CreateLogger<FileMonitor>(), _monitorConfig.BufferSizeKB);
        var scanner = new PeriodicSyncScanner(share, indexer, _loggerFactory.CreateLogger<PeriodicSyncScanner>(), SyncProgress.DefaultPath);
        var recycle = new RecycleBinManager(share, _loggerFactory.CreateLogger<RecycleBinManager>());

        _indexers[share.Name] = indexer;
        _monitors[share.Name] = monitor;
        _scanners[share.Name] = scanner;
        _recycleManagers[share.Name] = recycle;
    }

    /// <summary>单轮内每个共享最多处理的事件数(防止一个共享饿死其他共享)</summary>
    private const int EventsPerSharePerRound = 200;

    /// <summary>单轮处理的时间片上限(毫秒), 到点就先返回主循环, 保证停止信号能被及时响应</summary>
    private const int ProcessTimeSliceMs = 250;

    private void ProcessEvents()
    {
        // 旧实现是"每 500ms 最多 50 条", 即硬上限 100 事件/秒:
        // 删除一个上万文件的目录要几十分钟才能消化完, 期间删除延迟极高。
        // 改为时间片驱动, 吞吐由实际处理速度决定。
        var deadline = Environment.TickCount64 + ProcessTimeSliceMs;

        foreach (var share in _shares)
        {
            if (!_monitors.TryGetValue(share.Name, out var monitor))
                continue;
            if (!_indexers.TryGetValue(share.Name, out var indexer))
                continue;

            var processed = 0;
            var sliceOver = false;
            while (processed < EventsPerSharePerRound
                   && monitor.TryDequeue(out var fileEvent) && fileEvent != null)
            {
                HandleEvent(fileEvent, share, indexer);
                processed++;

                if (Environment.TickCount64 >= deadline)
                {
                    sliceOver = true;
                    break;
                }
            }

            // 【v2.50】原来这里直接 return。_shares 的顺序是固定的, 于是"慢共享"每轮都在
            // 自己的 while 里撞 deadline 然后整体返回, 排在它后面的共享永远轮不到处理 ——
            // 注释写的是"防止一个共享饿死其他共享", 实际行为正好相反。
            // 改 break 出内层, 让后面的共享仍然拿到至少一轮处理机会。
            if (sliceOver)
                break;
        }
    }

    private void HandleEvent(FileEvent fileEvent, ShareConfig share, ShadowIndexer indexer)
    {
        try
        {
            // 跳过 ShadowRoot 和 RecycleRoot 内部的事件 (避免死循环, 盘根共享尤其重要)
            if (PathHelper.IsUnderPath(fileEvent.FullPath, share.ShadowRoot) ||
                PathHelper.IsUnderPath(fileEvent.FullPath, share.RecycleRoot))
                return;

            switch (fileEvent.Type)
            {
                case FileEventType.Created:
                    if (File.Exists(fileEvent.FullPath))
                        indexer.CreateShadow(fileEvent.FullPath);
                    else if (Directory.Exists(fileEvent.FullPath))
                    {
                        var shadowPath = PathHelper.GetShadowPath(
                            share.ShareRoot, share.ShadowRoot, fileEvent.FullPath);
                        if (!Directory.Exists(shadowPath))
                            Directory.CreateDirectory(shadowPath);
                    }
                    break;

                case FileEventType.Changed:
                    break;

                case FileEventType.Deleted:
                    indexer.MoveToRecycle(fileEvent.FullPath);
                    break;

                case FileEventType.Renamed:
                    if (fileEvent.OldFullPath != null)
                    {
                        var oldShadowPath = PathHelper.GetShadowPath(
                            share.ShareRoot, share.ShadowRoot, fileEvent.OldFullPath);
                        var newShadowPath = PathHelper.GetShadowPath(
                            share.ShareRoot, share.ShadowRoot, fileEvent.FullPath);

                        if (File.Exists(oldShadowPath))
                        {
                            // 文件改名: 移动对应影子
                            var newShadowDir = Path.GetDirectoryName(newShadowPath);
                            if (!string.IsNullOrEmpty(newShadowDir) && !Directory.Exists(newShadowDir))
                                Directory.CreateDirectory(newShadowDir);
                            File.Move(oldShadowPath, newShadowPath);
                        }
                        else if (Directory.Exists(oldShadowPath))
                        {
                            // 目录改名: 整棵影子子树一起移动, 否则旧名变孤儿被清理 → 数据丢失
                            var newShadowParent = Path.GetDirectoryName(newShadowPath);
                            if (!string.IsNullOrEmpty(newShadowParent) && !Directory.Exists(newShadowParent))
                                Directory.CreateDirectory(newShadowParent);
                            Directory.Move(oldShadowPath, newShadowPath);
                        }
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            // 【v2.50】原来用 LogDebug: Serilog 最低级别是 Information, 这条日志永远不落盘。
            // 而这里失败意味着"这个文件这次没进回收站" —— 数据保护类软件最不能静默的场合。
            // 升到 Warning, 并按 5 秒一次限流, 避免磁盘满/权限问题刷屏。
            var now = Environment.TickCount64;
            if (now - Volatile.Read(ref _lastErrorLogAt) > 5000)
            {
                Volatile.Write(ref _lastErrorLogAt, now);
                var suppressed = Interlocked.Exchange(ref _suppressedErrors, 0);
                _logger.LogWarning(ex, "处理事件出错: {Type} {Path} (此前 {Suppressed} 条同类错误已省略)",
                    fileEvent.Type, PathHelper.FromLongPath(fileEvent.FullPath), suppressed);
            }
            else
            {
                Interlocked.Increment(ref _suppressedErrors);
            }
        }
    }

    private long _lastErrorLogAt;
    private int _suppressedErrors;
}

