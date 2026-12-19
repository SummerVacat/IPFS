using Avalonia;
using Avalonia.Threading;

namespace IPFSMediaLibrary;

internal static class Program
{
    /// <summary>单实例互斥名：避免自启与手动双击产生两个窗口、两个节点管理实例</summary>
    const string MutexName = "IPFSMediaLibrary.SingleInstance";

    /// <summary>第二实例唤醒已有窗口的命名事件</summary>
    const string ShowEventName = "IPFSMediaLibrary.ShowWindow";

    static Mutex? singleInstance;

    [STAThread]
    public static void Main(string[] args)
    {
        //后台线程未处理异常与未观察任务异常统一记录，避免静默崩溃
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                AppLog.NotifyError(ex, "未处理异常");
            else
                AppLog.Notify($"未处理异常：{e.ExceptionObject}");
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLog.NotifyError(e.Exception, "未观察的任务异常");
            e.SetObserved();
        };

        singleInstance = new Mutex(true, MutexName, out var isFirst);
        if (!isFirst)
        {
            //已有实例：通知它显示主窗口后退出本次启动
            NotifyExistingInstance();
            return;
        }

        StartShowListener();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

        try
        {
            singleInstance.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            //互斥量已释放时忽略
        }
        singleInstance.Dispose();
    }

    /// <summary>唤醒已有实例；窗口创建前可能尚不存在事件，失败时静默退出</summary>
    static void NotifyExistingInstance()
    {
        //命名事件仅在 Windows 上可用；本程序仅面向 Windows
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var handle = EventWaitHandle.OpenExisting(ShowEventName);
            handle.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            //首实例尚未创建事件，视为启动中
        }
        catch (Exception e)
        {
            AppLog.Error(e, "通知已有实例失败");
        }
    }

    /// <summary>后台等待第二实例的通知，收到后切回 UI 线程显示主窗口</summary>
    static void StartShowListener()
    {
        if (!OperatingSystem.IsWindows()) return;
        var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var thread = new Thread(() =>
        {
            while (true)
            {
                showEvent.WaitOne();
                Dispatcher.UIThread.Post(App.ShowMainWindow);
            }
        })
        {
            IsBackground = true,
            Name = "IPFS.SingleInstance"
        };
        thread.Start();
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
