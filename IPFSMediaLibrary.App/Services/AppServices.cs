using Avalonia.Controls;
using Avalonia.Threading;
using IPFSMediaLibrary.Node;
using IPFSMediaLibrary.ViewModels;

namespace IPFSMediaLibrary.Services;

/// <summary>
/// 组合根：集中创建全部服务并注册到 <see cref="ServiceHub"/>，页面通过 ServiceHub 解析依赖；
/// 统一处理启动编排与事件订阅，释放时先解绑自身事件，再由 ServiceHub 按逆序一次性释放所有服务。
/// </summary>
public sealed class AppServices : IDisposable
{
    readonly StatusLogService statusLog;
    readonly PageContext pageContext;

    public ServiceHub Hub { get; }
    public HomeViewModel Home { get; }
    public NavigationService Navigation => Hub.Navigation;
    public IPFSNodeService Node => Hub.Node;

    public AppServices(TopLevel owner)
    {
        //HTTP 客户端全局配置集中在此：默认超时保持 300 秒
        IPFSHttpAPI.Configure();
        Hub = new ServiceHub();
        statusLog = new StatusLogService(action => Dispatcher.UIThread.Post(action));
        pageContext = new PageContext(statusLog, new DialogService(owner));

        //按依赖顺序创建并注册服务：逆序释放时保证页面先于服务、上传先于节点、节点先于订阅与本地库
        var metadata = new AlbumMetadataService();
        Hub.Register(metadata);

        var libraries = new LibraryService(metadata);
        Hub.Register(libraries);

        var repository = new RepositoryService(libraries);
        Hub.Register(repository);

        var subscriptions = new SubscriptionService(
            statusLog.Append, action => Dispatcher.UIThread.Post(action), libraries, repository);
        Hub.Register(subscriptions);

        var node = new IPFSNodeService();
        Hub.Register(node);
        Hub.RegisterAlias<INodeStatus>(node);

        var subscriptionScheduler = new SubscriptionUpdateScheduler(subscriptions, statusLog);
        Hub.Register(subscriptionScheduler);

        var updates = new UpdateService();
        updates.Initialize();
        Hub.Register(updates);

        var appUpdateScheduler = new UpdateScheduler(updates, node, statusLog);
        Hub.Register(appUpdateScheduler);

        var backup = new BackupService(AppContext.BaseDirectory, AppConfig.RootFolder, AppConfig.LogDirectory,
            () => AppConfig.BackupFolder);
        Hub.Register(backup);

        var keyBackup = new NodeBackupService(node, () => AppConfig.BackupFolder);
        Hub.Register(keyBackup);

        var playback = new VlcPlaybackService();
        Hub.Register(playback);
        Hub.RegisterAlias<IPlaybackService>(playback);

        var uploadQueue = new UploadQueueService(libraries, statusLog.Progress);
        Hub.Register(uploadQueue);

        var navigation = new NavigationService();
        Hub.Register(navigation);
        Hub.RegisterAlias<INavigationService>(navigation);

        Hub.CreateDetail = CreateDetail;

        //删除本地库前先取消该库排队/在途上传，等上传结束后再继续删除
        libraries.LibraryDeleting += uploadQueue.CancelLibraryAsync;
        //任一库的后台 IPNS 发布完成后写日志并触发自动快照
        libraries.IpnsPublished += OnIpnsPublished;
        libraries.LibrariesChanged += OnLibrariesChanged;
        subscriptions.Updated += OnSubscriptionUpdated;
        node.StateChanged += OnNodeStateChanged;
        AppLog.Message += statusLog.Append;

        Home = new HomeViewModel(pageContext, Hub);
    }

    /// <summary>创建专辑详情页（需要 Album 参数，由工厂创建而非泛型解析）</summary>
    public DetailViewModel CreateDetail(Album album) => new(pageContext, album, Hub.Playback);

    /// <summary>创建设置页</summary>
    public SettingsViewModel CreateSettings() => new(pageContext, Hub);

    /// <summary>创建节点维护页</summary>
    public NodeViewModel CreateNode() => new(pageContext, Hub);

    /// <summary>程序启动后在后台探测并自动启动节点；不阻塞首页加载</summary>
    public async Task InitializeNodeAsync()
    {
        await Hub.Node.AutoStartAsync();
        if (Hub.Node.IsReady)
        {
            //节点就绪后自动重试上次解析失败的订阅；仍失败保持状态，用户可手动更新
            await Hub.Subscriptions.RetryFailedAsync(statusLog.Progress);
            //补发上次退出前或节点离线期间未完成的 IPNS 发布
            Hub.Libraries.RetryPendingPublishes();
        }
    }

    /// <summary>启动后的备份：当天首份快照与首次密钥备份，全部在后台执行</summary>
    public async Task InitializeBackupAsync()
    {
        try
        {
            await Hub.Backup.EnsureDailySnapshotAsync("启动");
            await Hub.KeyBackup.EnsureInitialBackupAsync();
        }
        catch (Exception e)
        {
            AppLog.Error(e, "启动备份失败");
        }
    }

    /// <summary>后台发布结束：只写日志，前台空闲时同步到状态栏，不打断当前操作</summary>
    void OnIpnsPublished(object? sender, IpnsPublishedEventArgs e)
    {
        var result = e.Result;
        string message;
        if (result.Error == null)
        {
            message = $"数据库[{result.LibraryName}]已发布到 IPNS[{result.KeyName}]。";
            statusLog.AppendLog(message);
            _ = Hub.Backup.NotifyAutoSnapshotAsync("发布");
        }
        else
        {
            message = $"IPNS 后台发布失败：{result.Error.Message}";
            statusLog.AppendLog(message);
        }

        //上传/下载进行中不覆盖前台进度，只保留日志
        if (!Home.IsUploading && !Home.IsDownloading)
            statusLog.SetStatus(message);
    }

    /// <summary>库增删改后触发一次自动快照（服务内部按 2 分钟节流）</summary>
    void OnLibrariesChanged(object? sender, EventArgs e) => _ = Hub.Backup.NotifyAutoSnapshotAsync("库变更");

    /// <summary>订阅更新成功后触发一次自动快照</summary>
    void OnSubscriptionUpdated(object? sender, IpnsSubscription e) => _ = Hub.Backup.NotifyAutoSnapshotAsync("订阅更新");

    /// <summary>节点从未就绪恢复为就绪时补发待发布库</summary>
    void OnNodeStateChanged(object? sender, EventArgs e)
    {
        if (Hub.Node.IsReady)
            Hub.Libraries.RetryPendingPublishes();
    }

    public void Dispose()
    {
        //先解绑组合根自身订阅的事件，再交给 ServiceHub 逆序释放页面与全部服务
        AppLog.Message -= statusLog.Append;
        Hub.Libraries.IpnsPublished -= OnIpnsPublished;
        Hub.Libraries.LibrariesChanged -= OnLibrariesChanged;
        Hub.Libraries.LibraryDeleting -= Hub.UploadQueue.CancelLibraryAsync;
        Hub.Subscriptions.Updated -= OnSubscriptionUpdated;
        Hub.Node.StateChanged -= OnNodeStateChanged;
        Hub.Dispose();
    }
}
