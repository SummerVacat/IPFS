using IPFSMediaLibrary.Node;
using IPFSMediaLibrary.ViewModels;

namespace IPFSMediaLibrary.Services;

/// <summary>
/// 轻量服务容器：集中注册、按类型解析并统一释放应用服务。
/// 页面构造函数通过 Get&lt;T&gt;(this) 显式写出依赖，未注册时异常可定位引用方。
/// </summary>
public sealed class ServiceHub : IDisposable
{
    readonly Dictionary<Type, object> services = new();
    readonly List<object> disposalOrder = [];
    readonly HashSet<object> registeredInstances = new(ReferenceEqualityComparer.Instance);
    bool disposed;

    // 功能分区属性：便于阅读，实际实例均来自注册表
    public AlbumMetadataService AlbumMetadata => Get<AlbumMetadataService>();
    public LibraryService Libraries => Get<LibraryService>();
    public RepositoryService Repository => Get<RepositoryService>();
    public UploadQueueService UploadQueue => Get<UploadQueueService>();
    public SubscriptionService Subscriptions => Get<SubscriptionService>();
    public SubscriptionUpdateScheduler SubscriptionScheduler => Get<SubscriptionUpdateScheduler>();
    public IPFSNodeService Node => Get<IPFSNodeService>();
    public NodeBackupService KeyBackup => Get<NodeBackupService>();
    public BackupService Backup => Get<BackupService>();
    public UpdateService Updates => Get<UpdateService>();
    public UpdateScheduler UpdateScheduler => Get<UpdateScheduler>();
    public NavigationService Navigation => Get<NavigationService>();
    public IPlaybackService Playback => Get<IPlaybackService>();

    /// <summary>详情页工厂委托，由 AppServices 注入；ServiceHub 不持有页面实例，避免循环依赖</summary>
    public Func<Album, DetailViewModel> CreateDetail { get; set; } =
        _ => throw new InvalidOperationException("详情页工厂尚未注册。");

    /// <summary>注册服务；重复注册同一类型视为配置错误，启动阶段直接抛出</summary>
    public void Register<T>(T service) where T : class
    {
        ArgumentNullException.ThrowIfNull(service);
        var type = typeof(T);
        if (!services.TryAdd(type, service))
            throw new InvalidOperationException($"服务 {type.Name} 重复注册。");
        if (registeredInstances.Add(service))
            disposalOrder.Add(service);
    }

    /// <summary>注册接口别名，映射到同一实例；释放时不会重复 Dispose</summary>
    public void RegisterAlias<TInterface>(TInterface service) where TInterface : class
    {
        ArgumentNullException.ThrowIfNull(service);
        var type = typeof(TInterface);
        if (!services.TryAdd(type, service))
            throw new InvalidOperationException($"服务 {type.Name} 重复注册。");
        if (registeredInstances.Add(service))
            disposalOrder.Add(service);
    }

    /// <summary>
    /// 按类型获取服务；requester 传入引用方实例（构造函数中传 this），
    /// 未注册时异常信息包含引用方类型名，便于定位是哪个页面引用了哪个服务。
    /// </summary>
    public T Get<T>(object? requester = null) where T : class
    {
        if (services.TryGetValue(typeof(T), out var service))
            return (T)service;
        var owner = requester?.GetType().Name ?? "未知调用方";
        throw new InvalidOperationException($"服务 {typeof(T).Name} 未注册（引用方：{owner}）。");
    }

    /// <summary>一次性释放全部已注册服务：逆序释放、幂等、单个释放失败不影响其余服务</summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;

        for (int i = disposalOrder.Count - 1; i >= 0; i--)
        {
            var service = disposalOrder[i];
            if (service is not IDisposable disposable) continue;
            try
            {
                disposable.Dispose();
            }
            catch (Exception e)
            {
                AppLog.Error(e, $"释放服务 {service.GetType().Name} 失败");
            }
        }

        disposalOrder.Clear();
        registeredInstances.Clear();
        services.Clear();
    }
}
