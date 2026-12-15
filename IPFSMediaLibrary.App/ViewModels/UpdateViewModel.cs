using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPFSMediaLibrary.Node;
using IPFSMediaLibrary.Services;

namespace IPFSMediaLibrary.ViewModels;

/// <summary>
/// 设置页“软件更新”状态与命令：展示当前/最新版本、检查、下载后安装并打开 Update 目录。
/// 自动检查与下载由 <see cref="UpdateScheduler"/> 负责，本类只跟随 <see cref="UpdateService"/> 状态刷新。
/// </summary>
public partial class UpdateViewModel : ObservableObject, IDisposable
{
    readonly UpdateService update;
    readonly IpfsNodeService node;
    readonly IStatusLogService log;
    readonly IDialogService dialogs;

    bool disposed;

    /// <summary>当前程序版本</summary>
    public string CurrentVersionText => $"当前版本：{update.CurrentVersion}";

    [ObservableProperty]
    private string latestVersionText = "最新版本：—";

    /// <summary>更新说明（清单 notes）</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotes))]
    private string notes = string.Empty;

    [ObservableProperty]
    private string statusText = "尚未检查更新";

    [ObservableProperty]
    private string updateMessage = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyUpdateCommand))]
    private bool isBusy;

    /// <summary>更新包已下载且校验通过</summary>
    [ObservableProperty]
    private bool canApply;

    public bool HasNotes => !string.IsNullOrWhiteSpace(Notes);

    public UpdateViewModel(PageContext context, UpdateService update, IpfsNodeService node)
    {
        this.update = update;
        this.node = node;
        log = context.Log;
        dialogs = context.Dialogs;

        update.StateChanged += OnUpdateStateChanged;
        Refresh();
    }

    /// <summary>状态变化可能来自后台检查线程，统一封送到界面线程刷新</summary>
    void OnUpdateStateChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(Refresh);

    /// <summary>把更新服务状态同步到界面</summary>
    void Refresh()
    {
        LatestVersionText = update.Latest == null
            ? "最新版本：—"
            : $"最新版本：{update.Latest.Version}";
        StatusText = update.StatusText;
        Notes = update.Latest?.Notes ?? string.Empty;
        CanApply = update.IsDownloaded && update.Latest != null;
        ApplyUpdateCommand.NotifyCanExecuteChanged();
    }

    /// <summary>手动检查更新：发现新版本时自动下载</summary>
    [RelayCommand(CanExecute = nameof(CanCheckUpdate))]
    async Task CheckUpdateAsync()
    {
        if (!node.IsReady)
        {
            UpdateMessage = "节点未就绪，暂时无法检查更新。";
            return;
        }

        IsBusy = true;
        UpdateMessage = string.Empty;
        try
        {
            var result = await update.CheckAsync(autoDownload: true, log.Progress);
            UpdateMessage = result.Message;
            if (result.HasUpdate) log.Append(result.Message);
            else log.SetStatus(result.Message);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "检查更新失败");
            UpdateMessage = $"检查更新失败：{e.Message}";
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    bool CanCheckUpdate() => !IsBusy;

    /// <summary>应用更新：写入计划、启动更新器，随后主程序只退出</summary>
    [RelayCommand(CanExecute = nameof(CanApplyUpdate))]
    async Task ApplyUpdateAsync()
    {
        var version = update.Latest?.Version ?? "新版本";
        if (!await dialogs.ConfirmAsync("应用更新",
                $"程序将退出并替换文件，用户数据（数据库、订阅、设置、日志、备份）保留。\n" +
                $"建议先结束正在进行的上传或下载。\n\n是否更新到 {version}？"))
            return;

        IsBusy = true;
        try
        {
            var prepared = await update.PrepareApplyAsync();
            if (prepared.UpdaterExe == null || prepared.PlanPath == null)
            {
                UpdateMessage = prepared.Error ?? "更新器不可用，请手动解压更新包。";
                log.Append(UpdateMessage);
                return;
            }

            Process.Start(new ProcessStartInfo(prepared.UpdaterExe, $"\"{prepared.PlanPath}\"")
            {
                UseShellExecute = true,
                WorkingDirectory = UpdateService.UpdateFolder
            });
            UpdateMessage = "已启动更新器，程序即将退出…";
            log.Append(UpdateMessage);
            //给更新器一点启动时间，主程序退出后它会等待 PID 并接管文件替换
            await Task.Delay(300);
            App.ExitForUpdate();
        }
        catch (Exception e)
        {
            AppLog.Error(e, "启动更新器失败");
            UpdateMessage = $"启动更新器失败：{e.Message}";
            log.Append(UpdateMessage);
        }
        finally
        {
            IsBusy = false;
        }
    }

    bool CanApplyUpdate() => CanApply && !IsBusy;

    /// <summary>打开 Update 工作目录</summary>
    [RelayCommand]
    void OpenUpdateFolder()
    {
        try
        {
            var folder = UpdateService.UpdateFolder;
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception e)
        {
            AppLog.Error(e, "打开更新目录失败");
            UpdateMessage = $"打开更新目录失败：{e.Message}";
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        update.StateChanged -= OnUpdateStateChanged;
    }
}
