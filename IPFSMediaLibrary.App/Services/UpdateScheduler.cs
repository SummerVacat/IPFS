using Avalonia.Threading;
using IPFSMediaLibrary.Node;
using IPFSMediaLibrary.ViewModels;

namespace IPFSMediaLibrary.Services;

/// <summary>
/// 软件更新定时检查：启动约 2 分钟后首次检查，之后每 24 小时一次。
/// 节点未就绪时每 5 分钟重试，就绪后补一次；发现新版本自动下载并在状态栏提示一次。
/// </summary>
public sealed class UpdateScheduler : IDisposable
{
    readonly UpdateService update;
    readonly IpfsNodeService node;
    readonly IStatusLogService log;
    readonly DispatcherTimer timer = new();
    readonly CancellationTokenSource cts = new();

    bool checking;
    bool disposed;
    string? notifiedVersion;

    public UpdateScheduler(UpdateService update, IpfsNodeService node, IStatusLogService log)
    {
        this.update = update;
        this.node = node;
        this.log = log;
        timer.Interval = TimeSpan.FromMinutes(2);
        timer.Tick += OnTick;
        timer.Start();
    }

    async void OnTick(object? sender, EventArgs e)
    {
        if (checking) return;

        if (!node.IsReady)
        {
            //节点尚未就绪：缩短间隔稍后重试，就绪后在同一轮完成首次检查
            SetInterval(TimeSpan.FromMinutes(5));
            return;
        }

        await CheckAsync();
        //失败说明 IPNS 或网络可能还没就绪：5 分钟后再试；只有成功才恢复每日检查
        SetInterval(update.LastCheckSucceeded ? TimeSpan.FromHours(24) : TimeSpan.FromMinutes(5));
    }

    /// <summary>重新开始计时，避免运行中的计时器沿用旧间隔</summary>
    void SetInterval(TimeSpan interval)
    {
        if (disposed) return;
        timer.Stop();
        timer.Interval = interval;
        timer.Start();
    }

    async Task CheckAsync()
    {
        checking = true;
        try
        {
            //定时检查失败静默，不写错误日志
            var result = await update.CheckAsync(
                autoDownload: true, progress: null, cts.Token, quiet: true);
            if (!result.HasUpdate || !update.IsDownloaded || update.Latest == null) return;

            var version = update.Latest.Version;
            if (string.Equals(version, notifiedVersion, StringComparison.Ordinal)) return;
            notifiedVersion = version;
            log.Append($"发现新版本 {version}，已下载；可在设置页「软件更新」中安装。");
        }
        catch (OperationCanceledException)
        {
            //程序退出
        }
        catch (Exception e)
        {
            AppLog.Error(e, "自动检查更新失败");
        }
        finally
        {
            checking = false;
        }
    }

    public void Dispose()
    {
        disposed = true;
        timer.Stop();
        timer.Tick -= OnTick;
        cts.Cancel();
        cts.Dispose();
    }
}
