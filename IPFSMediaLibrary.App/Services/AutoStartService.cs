using System.Diagnostics;

namespace IPFSMediaLibrary.Services;

/// <summary>
/// 登录自启：读写当前用户注册表 Run 项，值为带引号的程序路径加 --tray 参数。
/// 通过 reg.exe 操作，避免引入额外的注册表依赖与平台分析器警告。
/// </summary>
public static class AutoStartService
{
    const string RunKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "IPFSMediaLibrary";

    /// <summary>当前用户是否已注册登录自启（以注册表实际值为准）</summary>
    public static bool IsEnabled()
    {
        try
        {
            var (code, _) = RunReg(["query", RunKey, "/v", ValueName], 5000);
            return code == 0;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "读取登录自启状态失败");
            return false;
        }
    }

    /// <summary>按开关写入或删除自启项；返回 null 表示成功</summary>
    public static string? Apply(bool enabled)
    {
        try
        {
            if (enabled)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exe)) return "无法确定程序路径，未能启用登录自启。";
                var (code, _) = RunReg(
                [
                    "add", RunKey, "/v", ValueName, "/t", "REG_SZ",
                    "/d", $"\"{exe}\" --tray", "/f"
                ], 5000);
                return code == 0 ? null : $"写入登录自启失败（reg.exe 返回 {code}）。";
            }

            var (deleteCode, _) = RunReg(["delete", RunKey, "/v", ValueName, "/f"], 5000);
            //删除不存在的项时 reg.exe 返回 1，视为已关闭
            return deleteCode is 0 or 1 ? null : $"关闭登录自启失败（reg.exe 返回 {deleteCode}）。";
        }
        catch (Exception e)
        {
            AppLog.Error(e, "设置登录自启失败");
            return $"设置登录自启失败：{e.Message}";
        }
    }

    /// <summary>
    /// 修正登录自启中记录的程序路径：程序改名或移动后，把旧的命令改写为当前 exe。
    /// 只在自启项已存在时处理，不改变开关状态。
    /// </summary>
    public static void RepairPathIfNeeded()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;

            var (code, output) = RunReg(["query", RunKey, "/v", ValueName], 5000);
            if (code != 0) return;//未启用登录自启

            var expected = $"\"{exe}\" --tray";
            if (output.Contains(expected, StringComparison.OrdinalIgnoreCase)) return;

            var (writeCode, _) = RunReg(
            [
                "add", RunKey, "/v", ValueName, "/t", "REG_SZ",
                "/d", expected, "/f"
            ], 5000);
            if (writeCode == 0)
                AppLog.Notify("登录自启路径已更新为当前程序位置。");
            else
                AppLog.Notify($"登录自启路径更新失败（reg.exe 返回 {writeCode}）。");
        }
        catch (Exception e)
        {
            AppLog.Error(e, "修正登录自启路径失败");
        }
    }

    static (int Code, string Output) RunReg(string[] args, int timeoutMs)
    {
        var psi = new ProcessStartInfo("reg.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi);
        if (process == null) return (-1, string.Empty);
        if (!process.WaitForExit(timeoutMs))
        {
            try
            {
                process.Kill();
            }
            catch (Exception)
            {
                //进程可能已退出
            }
            return (-1, string.Empty);
        }

        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        return (process.ExitCode, output);
    }
}
