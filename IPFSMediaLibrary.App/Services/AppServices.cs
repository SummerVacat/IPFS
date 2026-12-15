using Avalonia.Controls;
using Avalonia.Threading;
using IPFSMediaLibrary.Node;
using IPFSMediaLibrary.ViewModels;

namespace IPFSMediaLibrary.Services;

/// <summary>
/// 组合根：集中创建全部服务与页面视图模型，并统一释放。
/// 页面工厂用方法组传入，调用时才创建页面，避免初始化成环。
/// </summary>
public sealed class AppServices : IDisposable
{
    readonly StatusLogService statusLog;
    readonly PageContext pageContext;
    readonly SubscriptionUpdateScheduler updateScheduler;
    readonly UpdateScheduler appUpdateScheduler;

    public NavigationService Navigation { get; }
    public IPlaybackService Playback { get; }
    public IDialogService Dialogs { get; }
    public LibraryService Libraries { get; }
    public RepositoryService Repository { get; }
    public SubscriptionService Subscriptions { get; }
    public IpfsNodeService Node { get; }

    /// <summary>软件更新服务：检查、下载与更新计划都由它负责</summary>
    public UpdateService Updates { get; }
    public BackupService Backup { get; }
    public NodeBackupService KeyBackup { get; }
    public HomeViewModel Home { get; }

    public AppServices(TopLevel owner)
    {
        //HTTP 客户端全局配置集中在此：默认超时保持 300 秒
        IPFSHttpAPI.Configure();
        Navigation = new NavigationService();
        Playback = new VlcPlaybackService();
        Dialogs = new DialogService(owner);
        //库管理器负责老库迁移与按库懒创建 IPFSService；仓库维护全库共享
        Libraries = new LibraryService();
        Repository = new RepositoryService(Libraries);
        //节点管理：读写 Node\node.json、探测与启停内置节点；不依赖 UI
        Node = new IpfsNodeService();
        //状态与日志服务：所有更新封送到 UI 线程，页面直接绑定它
        statusLog = new StatusLogService(action => Dispatcher.UIThread.Post(action));

        Subscriptions = new SubscriptionService(statusLog.Append, action => Dispatcher.UIThread.Post(action), Libraries, Repository);
        updateScheduler = new SubscriptionUpdateScheduler(Subscriptions, statusLog);

        //软件更新：启动时恢复上次下载状态并清理已完成更新的残留，随后开始定时检查
        Updates = new UpdateService();
        Updates.Initialize();
        appUpdateScheduler = new UpdateScheduler(Updates, Node, statusLog);

        //数据快照与密钥备份：快照只依赖 Data/Log，密钥备份依赖节点配置中的仓库路径
        Backup = new BackupService(AppContext.BaseDirectory, AppConfig.RootFolder, AppConfig.LogDirectory,
            () => AppConfig.BackupFolder);
        KeyBackup = new NodeBackupService(Node, () => AppConfig.BackupFolder);

        //任一库的后台 IPNS 发布完成后把结果写到页面状态行（StatusLogService 内部会封送到 UI 线程）
        Libraries.IpnsPublished += OnIpnsPublished;
        Libraries.LibrariesChanged += OnLibrariesChanged;
        Subscriptions.Updated += OnSubscriptionUpdated;

        AppLog.Message += statusLog.Append;
        //页面共享依赖只创建一次，页面构造函数因此只声明自己特有的依赖
        pageContext = new PageContext(statusLog, Dialogs);

        Home = new HomeViewModel(pageContext, Libraries, Repository, Subscriptions, Navigation, Node, CreateDetail);
    }

    /// <summary>创建专辑详情页</summary>
    public DetailViewModel CreateDetail(Album album) => new(pageContext, album, Playback);

    /// <summary>创建设置页</summary>
    public SettingsViewModel CreateSettings() => new(pageContext, Libraries, Subscriptions, updateScheduler, Node, Backup, Updates);

    /// <summary>创建节点维护页</summary>
    public NodeViewModel CreateNode() => new(pageContext, Node, Libraries, Repository, Subscriptions, KeyBackup);

    /// <summary>程序启动后在后台探测并自动启动节点；不阻塞首页加载</summary>
    public async Task InitializeNodeAsync()
    {
        await Node.AutoStartAsync();
        //节点就绪后自动重试上次解析失败的订阅；仍失败保持状态，用户可手动更新
        if (Node.IsReady)
            await Subscriptions.RetryFailedAsync(statusLog.Progress);
    }

    /// <summary>启动后的备份：当天首份快照与首次密钥备份，全部在后台执行</summary>
    public async Task InitializeBackupAsync()
    {
        try
        {
            await Backup.EnsureDailySnapshotAsync("启动");
            await KeyBackup.EnsureInitialBackupAsync();
        }
        catch (Exception e)
        {
            AppLog.Error(e, "启动备份失败");
        }
    }

    /// <summary>后台发布结束：成功与失败都只更新状态栏，不打断当前页面操作</summary>
    void OnIpnsPublished(object? sender, IpnsPublishedEventArgs e)
    {
        var result = e.Result;
        if (result.Error == null)
        {
            statusLog.Append($"数据库[{result.LibraryName}]已发布到 IPNS[{result.KeyName}]。");
            _ = Backup.NotifyAutoSnapshotAsync("发布");
        }
        else
        {
            statusLog.Append($"IPNS 后台发布失败：{result.Error.Message}");
        }
    }

    /// <summary>库增删改后触发一次自动快照（服务内部按 2 分钟节流）</summary>
    void OnLibrariesChanged(object? sender, EventArgs e) => _ = Backup.NotifyAutoSnapshotAsync("库变更");

    /// <summary>订阅更新成功后触发一次自动快照</summary>
    void OnSubscriptionUpdated(object? sender, IpnsSubscription e) => _ = Backup.NotifyAutoSnapshotAsync("订阅更新");

    public void Dispose()
    {
        //先释放导航中的页面（详情页会停止播放并释放位图），再释放共享服务；
        //首页会被 DisposePages 一并释放，因此不再单独调用 Home.Dispose()
        Navigation.DisposePages();
        //先停节点再释放其余服务，避免退出时连接已失效
        Node.Dispose();
        updateScheduler.Dispose();
        appUpdateScheduler.Dispose();
        Playback.Dispose();
        AppLog.Message -= statusLog.Append;
        Libraries.IpnsPublished -= OnIpnsPublished;
        Libraries.LibrariesChanged -= OnLibrariesChanged;
        Subscriptions.Updated -= OnSubscriptionUpdated;
        Subscriptions.Dispose();
        Libraries.Dispose();
    }
}
