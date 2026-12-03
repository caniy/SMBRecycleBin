using Microsoft.Extensions.Hosting.WindowsServices;
using Serilog;
using SMBRecycleBin.Service.Models;
using System.Reflection;

namespace SMBRecycleBin.Service;

public static class ServiceRunner
{
    /// <summary>
    /// 版本号唯一来源: csproj 的 InformationalVersion。
    /// 【v2.50】原来服务日志、GUI 标题、两个 csproj 的四个属性各写一遍, 靠人工"三处同步",
    /// 迟早有一天对不上 —— 而对不上时, 排障会拿错版本的日志去分析。
    /// </summary>
    public static string Version =>
        typeof(ServiceRunner).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "0.0";

    public static async Task<int> RunAsync(string[] args)
    {
        // 工作目录设为 exe 所在目录
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);

        // 配置和数据路径
        var appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "SMBRecycleBin");
        if (!Directory.Exists(appDataDir))
            Directory.CreateDirectory(appDataDir);

        var logDir = Path.Combine(appDataDir, "logs");
        if (!Directory.Exists(logDir))
            Directory.CreateDirectory(logDir);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
            .WriteTo.Async(a => a.File(
                Path.Combine(logDir, "smbrecyclebin-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 30,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}"))
            .WriteTo.Async(a => a.Console(
                outputTemplate: "{Timestamp:HH:mm:ss} [{Level:u3}] {Message:lj}{NewLine}{Exception}"))
            .CreateLogger();

        try
        {
            Log.Information("===== SMB 共享回收站服务 v{Version} =====", Version);
            Log.Information("启动时间: {Time}", DateTime.Now);
            Log.Information("工作目录: {Dir}", AppContext.BaseDirectory);
            Log.Information("数据目录: {Dir}", appDataDir);

            var configPath = Path.Combine(appDataDir, "appsettings.json");
            Log.Information("配置路径: {Path}", configPath);

            var builder = Host.CreateDefaultBuilder(args);
            builder.UseSerilog();

            builder.ConfigureAppConfiguration((context, config) =>
            {
                config.Sources.Clear();
                config.AddJsonFile(configPath, optional: true, reloadOnChange: true);
                config.AddEnvironmentVariables();
            });

            builder.UseWindowsService(options =>
            {
                options.ServiceName = "SMBRecycleBin";
            });

            builder.ConfigureServices((context, services) =>
            {
                services.Configure<List<ShareConfig>>(
                    context.Configuration.GetSection("Shares"));
                services.Configure<MonitorConfig>(
                    context.Configuration.GetSection("Monitor"));
                services.AddHostedService<Worker>();
            });

            var host = builder.Build();
            Log.Information("服务构建完成,开始运行...");
            await host.RunAsync();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "服务启动失败");
            return 1;
        }
        finally
        {
            Log.Information("服务已退出");
            Log.CloseAndFlush();
        }
    }
}
