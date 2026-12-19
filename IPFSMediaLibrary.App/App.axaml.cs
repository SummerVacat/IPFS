using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using IPFSMediaLibrary.Services;
using IPFSMediaLibrary.Views;
using System.Diagnostics;

namespace IPFSMediaLibrary;

public partial class App : Application
{
    static IClassicDesktopStyleApplicationLifetime? desktop;

    /// <summary>是否已进入退出流程（区分关闭到托盘与真正退出）</summary>
    public static bool IsExiting { get; private set; }

    /// <summary>主窗口；隐藏到托盘时仍然存在</summary>
    public static ShellWindow? MainWindow { get; private set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        //UI 线程未处理异常写入日志并保持运行（与旧版 WinForms 的 ThreadException 行为一致）
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            AppLog.NotifyError(e.Exception, "UI 线程未处理异常");
            e.Handled = true;
        };

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
        {
            desktop = lifetime;
            //程序改名或移动后，修正登录自启里记录的旧路径
            AutoStartService.RepairPathIfNeeded();
            //待恢复的备份必须在 AppConfig.Load 与打开数据库之前应用
            RestorePlan.ApplyPendingRestore(AppContext.BaseDirectory);
            //托盘常驻：只有显式退出才结束进程
            lifetime.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            //系统关机/注销时标记退出，避免关闭到托盘拦截系统关闭流程
            lifetime.ShutdownRequested += (_, _) => IsExiting = true;

            var window = new ShellWindow();
            MainWindow = window;

            //--tray 且设置要求隐藏时只创建托盘，不显示主窗口；其余情况正常显示
            var startHidden = lifetime.Args?.Contains("--tray") == true &&
                              window.Shell.Node.Settings.StartMinimizedToTray;
            if (startHidden)
            {
                _ = window.InitializeOnceAsync();
            }
            else
            {
                lifetime.MainWindow = window;
                window.Show();
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>显示并激活主窗口（托盘左键单击、菜单项或第二实例启动时调用）</summary>
    public static void ShowMainWindow()
    {
        var window = MainWindow;
        if (window == null) return;
        window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
    }

    /// <summary>真正退出：标记后关闭窗口，Closed 中统一释放服务并结束进程</summary>
    public static void RequestExit()
    {
        if (IsExiting) return;
        IsExiting = true;
        if (MainWindow != null)
            MainWindow.Close();
        else
            desktop?.Shutdown();
    }

    /// <summary>关闭按钮已允许关闭时提前标记，保证 Closed 走退出流程</summary>
    public static void MarkExiting() => IsExiting = true;

    /// <summary>
    /// 重启程序：先退出当前实例，再由短延迟命令拉起新实例，避免单实例互斥把新进程挡在门外。
    /// </summary>
    public static void RestartApplication()
    {
        try
        {
            var executable = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(executable))
            {
                var command = $"/c ping 127.0.0.1 -n 3 >nul & start \"\" \"{executable}\"";
                Process.Start(new ProcessStartInfo("cmd.exe", command)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
            }
        }
        catch (Exception e)
        {
            AppLog.Error(e, "重启程序失败");
        }

        RequestExit();
    }

    /// <summary>
    /// 应用更新：更新器已启动，主程序只退出，不再拉起自身（新版本由更新器启动）。
    /// </summary>
    public static void ExitForUpdate() => RequestExit();

    /// <summary>主窗口关闭后释放并结束进程；节点由 AppServices.Dispose 按配置停止</summary>
    public static void OnMainWindowClosed()
    {
        MainWindow = null;
        IsExiting = true;
        desktop?.Shutdown();
    }

    /// <summary>托盘左键单击：显示并激活主窗口</summary>
    void OnTrayClicked(object? sender, EventArgs e) => ShowMainWindow();

    void OnTrayShow(object? sender, EventArgs e) => ShowMainWindow();

    async void OnTrayStartNode(object? sender, EventArgs e)
    {
        if (MainWindow != null) await MainWindow.Shell.Node.StartAsync();
    }

    async void OnTrayStopNode(object? sender, EventArgs e)
    {
        if (MainWindow != null) await MainWindow.Shell.Node.StopAsync();
    }

    void OnTrayExit(object? sender, EventArgs e) => RequestExit();
}
