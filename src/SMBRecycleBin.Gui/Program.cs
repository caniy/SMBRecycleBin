namespace SMBRecycleBin.Gui;

static class Program
{
    /// <summary>
    /// 入口: 无参数=GUI模式, --service=Windows服务模式
    /// </summary>
    [STAThread]
    static async Task<int> Main(string[] args)
    {
        // 框架依赖版运行时检测
        if (!IsRuntimeSupported())
        {
            MessageBox.Show(
                "This application requires .NET 8 Desktop Runtime.\n\n" +
                "Please download and install from:\n" +
                "https://dotnet.microsoft.com/download/dotnet/8.0\n\n" +
                "Select the Windows x64 \"NET Desktop Runtime 8.0\" installer.",
                "SMB Recycle Bin — Runtime Required",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        if (args.Length > 0 && args[0] == "--service")
        {
            // 作为 Windows 服务运行(SCM 以 SYSTEM 启动,无需 UAC)
            return await SMBRecycleBin.Service.ServiceRunner.RunAsync(args.Skip(1).ToArray());
        }

        // GUI 模式: 自动请求管理员权限
        if (!IsAdministrator())
        {
            // 以管理员身份重新启动自己
            var exePath = Environment.ProcessPath!;
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas" // 触发 UAC 提权对话框
            };
            try
            {
                System.Diagnostics.Process.Start(psi);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // 用户拒绝了 UAC 提权 → 不启动，直接退出
            }
            return 0;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new Form1());
        return 0;
    }

    private static bool IsAdministrator()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    /// <summary>
    /// 检查当前运行时是否支持 (>= .NET 8)
    /// 仅框架依赖版(Portable)需要; 自包含版自带运行时, 一定通过
    /// </summary>
    private static bool IsRuntimeSupported()
    {
        try
        {
            var desc = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
            if (desc.StartsWith(".NET ", StringComparison.OrdinalIgnoreCase))
            {
                var versionStr = desc.Substring(5).Split('.');
                if (versionStr.Length >= 1 && int.TryParse(versionStr[0], out var major))
                    return major >= 8;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }
}