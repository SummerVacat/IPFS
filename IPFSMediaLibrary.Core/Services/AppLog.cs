namespace IPFSMediaLibrary;

/// <summary>
/// 全局日志入口：诊断日志写入文件，用户消息通过 Notify 通知界面。
/// 日志写入程序根目录 Log 下的 app-error.log，进程异常退出后仍可追溯。
/// </summary>
public static class AppLog
{
    /// <summary>界面订阅该事件显示用户消息（回调可能来自任意线程）</summary>
    public static event Action<string>? Message;

    /// <summary>记录日志并通知界面显示一条用户可读消息</summary>
    public static void Notify(string message)
    {
        WriteFile(message);
        RaiseMessage(message);
    }

    /// <summary>记录异常详情并通知界面显示异常摘要</summary>
    public static void NotifyError(Exception ex, string? context = null)
    {
        WriteFile(FormatError(ex, context, isDetail: true));
        RaiseMessage(FormatError(ex, context, isDetail: false));
    }

    /// <summary>仅写诊断日志文件，不通知界面；界面提示由操作边界显式上报</summary>
    public static void Error(Exception ex, string? context = null, bool isDetail = false)
        => WriteFile(FormatError(ex, context, isDetail));

    static string FormatError(Exception ex, string? context, bool isDetail)
        => isDetail
            ? context is null ? ex.ToString() : $"{context}：{ex}"
            : context is null ? ex.Message : $"{context}：{ex.Message}";

    static void RaiseMessage(string message)
    {
        try
        {
            Message?.Invoke(message);
        }
        catch
        {
            //界面订阅方在应用退出阶段可能已失效，忽略
        }
    }

    static void WriteFile(string message)
    {
        try
        {
            var directory = AppConfig.LogDirectory;
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, "app-error.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch
        {
            //日志写入失败不应影响主流程
        }
    }
}
