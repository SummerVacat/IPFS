using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPFS.Services;

namespace IPFS.ViewModels;

/// <summary>定时更新间隔选项</summary>
public sealed record AutoUpdateOption(int Minutes, string Text);

/// <summary>本机正在固定的专辑：名称、来源（本地/订阅）与根 CID</summary>
public sealed record SharedAlbumItem(string Name, string Source, string Cid)
{
    public string CidShort => Cid.Length <= 16 ? Cid : Cid[..12] + "…";
}

/// <summary>不属于任何本地专辑或订阅的递归固定项（通常是远端已删除专辑留下的孤立 pin）</summary>
/// <param name="Cid">根 CID</param>
/// <param name="SizeText">格式化后的占用大小</param>
/// <param name="Hint">内容线索：首项名称及条目数</param>
public sealed record OrphanPinItem(string Cid, string SizeText, string Hint);

/// <summary>设置页 IPNS 密钥行：密钥名、IPNS 地址与当前绑定的本地库名</summary>
/// <param name="Name">节点上的密钥名</param>
/// <param name="Id">IPNS 地址</param>
/// <param name="BoundLibrary">绑定该密钥的本地库名；未绑定或冲突时为提示文本</param>
public sealed record IpnsKeyItem(string Name, string Id, string BoundLibrary);

/// <summary>
/// 设置页视图模型：管理 API/网关/数据库位置、数据仓库名称、IPNS 订阅与定时更新，
/// 并提供连接测试、CID 查询、运行日志等诊断工具。
/// </summary>
public partial class SettingsViewModel : PageViewModelBase
{
    /// <summary>测试连接的超时时间，避免节点无响应时一直等待</summary>
    static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    /// <summary>本次启动的数据根目录，用于判断保存后是否需要重启</summary>
    readonly string startupRootFolder;

    readonly LibraryService libraries;
    readonly RepositoryService repository;
    readonly SubscriptionService subscriptions;
    readonly SubscriptionUpdateScheduler updateScheduler;

    /// <summary>构造期间不触发配置保存（避免把默认值写回文件）</summary>
    bool initializing;

    /// <summary>HTTP API 地址（保存后立即生效）</summary>
    [ObservableProperty]
    private string apiBaseUrl;

    /// <summary>视频网关地址（保存后立即生效）</summary>
    [ObservableProperty]
    private string gatewayBaseUrl;

    /// <summary>数据根目录：本地库、订阅缓存与发布暂存都放在这里，支持相对或绝对路径</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DataRootPath))]
    private string rootFolderName;

    [ObservableProperty]
    private string apiTestResult = "未测试";

    [ObservableProperty]
    private string gatewayTestResult = "未测试";

    [ObservableProperty]
    private string saveMessage = string.Empty;

    /// <summary>数据根目录完整路径，随输入实时变化</summary>
    public string DataRootPath
    {
        get
        {
            try
            {
                return Path.GetFullPath(RootFolderName, AppContext.BaseDirectory);
            }
            catch (Exception e)
            {
                AppLog.Error(e, "计算数据根目录失败");
                return RootFolderName;
            }
        }
    }

    [ObservableProperty]
    private string cidQuery = string.Empty;

    [ObservableProperty]
    private string queryResult = string.Empty;

    [ObservableProperty]
    private bool isQuerying;

    #region IPNS 密钥状态

    /// <summary>IPFS 节点上的 IPNS 密钥列表（含绑定的本地库，只读展示）</summary>
    public ObservableCollection<IpnsKeyItem> IpnsKeys { get; } = [];

    [ObservableProperty]
    private string ipnsMessage = string.Empty;

    /// <summary>最近一次成功读取的密钥原始数据，用于绑定关系变化时本地重建列表</summary>
    List<IPNSData> loadedKeys = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshIpnsCommand))]
    private bool isLoadingIpns;

    #endregion

    #region 本地库状态

    /// <summary>本地库列表，直接绑定库管理器的集合</summary>
    public ObservableCollection<LocalLibrary> Libraries => libraries.Libraries;

    /// <summary>库发布目标下拉选项（节点密钥名）</summary>
    public ObservableCollection<string> LibraryKeyOptions { get; } = [];

    /// <summary>至少保留一个本地库，只剩一个时禁用删除</summary>
    public bool CanDeleteLibrary => Libraries.Count > 1;

    #endregion

    #region 订阅状态

    /// <summary>已保存的订阅，列表直接绑定</summary>
    public ObservableCollection<IpnsSubscription> Subscriptions => subscriptions.Subscriptions;

    /// <summary>待订阅的 IPNS 名称或地址</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubscribeCommand))]
    private string newSubscriptionIpns = string.Empty;

    /// <summary>待订阅的别名，可留空（默认使用数据仓库名称）</summary>
    [ObservableProperty]
    private string newSubscriptionAlias = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpdateAllSubscriptionsCommand))]
    private bool isSubscribing;

    [ObservableProperty]
    private string subscriptionMessage = string.Empty;

    #endregion

    #region 定时更新状态

    /// <summary>可选的定时更新间隔</summary>
    public ObservableCollection<AutoUpdateOption> AutoUpdateOptions { get; } =
    [
        new(10, "10 分钟"),
        new(30, "30 分钟"),
        new(60, "1 小时"),
        new(360, "6 小时"),
        new(1440, "24 小时")
    ];

    [ObservableProperty]
    private bool autoUpdateEnabled;

    [ObservableProperty]
    private AutoUpdateOption? selectedAutoUpdateOption;

    #endregion

    public SettingsViewModel(PageContext context, LibraryService libraries, RepositoryService repository,
        SubscriptionService subscriptions, SubscriptionUpdateScheduler updateScheduler) : base(context)
    {
        this.libraries = libraries;
        this.repository = repository;
        this.subscriptions = subscriptions;
        this.updateScheduler = updateScheduler;
        startupRootFolder = AppConfig.RootFolder;

        initializing = true;
        apiBaseUrl = AppConfig.ApiBaseUrl;
        gatewayBaseUrl = AppConfig.GatewayBaseUrl;
        rootFolderName = AppConfig.RootFolderName;
        autoUpdateEnabled = AppConfig.AutoUpdateEnabled;
        selectedAutoUpdateOption = AutoUpdateOptions.FirstOrDefault(
            option => option.Minutes == AppConfig.AutoUpdateIntervalMinutes) ?? AutoUpdateOptions[2];
        initializing = false;

        //先放入各库当前密钥：节点未连接或 key/list 尚未返回时下拉框也要有值可显示
        foreach (var name in Libraries.Select(lib => lib.PublishKeyName).Distinct(StringComparer.OrdinalIgnoreCase))
            LibraryKeyOptions.Add(name);

        //订阅集合变化时刷新"更新全部订阅"的可用性
        Subscriptions.CollectionChanged += OnSubscriptionsCollectionChanged;
        Libraries.CollectionChanged += OnLibrariesCollectionChanged;
        libraries.LibrariesChanged += OnLibrariesChanged;
    }

    /// <summary>页面释放：解除对共享服务事件的订阅，避免每次进入设置页累积处理器</summary>
    public override void Dispose()
    {
        if (disposed) return;
        Subscriptions.CollectionChanged -= OnSubscriptionsCollectionChanged;
        Libraries.CollectionChanged -= OnLibrariesCollectionChanged;
        libraries.LibrariesChanged -= OnLibrariesChanged;
        base.Dispose();
    }

    void OnSubscriptionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        UpdateAllSubscriptionsCommand.NotifyCanExecuteChanged();

    void OnLibrariesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        OnPropertyChanged(nameof(CanDeleteLibrary));

    /// <summary>库增删改后刷新密钥绑定关系</summary>
    void OnLibrariesChanged(object? sender, EventArgs e) => RefreshIpnsBindings();

    /// <summary>进入页面时自动加载 IPNS 列表与本机分享状态</summary>
    public override async Task InitializeAsync()
        => await Task.WhenAll(RefreshIpnsAsync(), RefreshShareStatusAsync());

    #region IPNS 密钥命令

    [RelayCommand(CanExecute = nameof(CanRefreshIpns))]
    async Task RefreshIpnsAsync()
    {
        IsLoadingIpns = true;
        IpnsMessage = "加载中…";
        try
        {
            var keys = await IPFSHttpAPI.GetIPNSAsync();
            loadedKeys = keys;

            //下拉选项来自 key/list；库当前绑定的密钥即使节点上不存在也保留，避免选项丢失。
            //原地增删而不是整体清空，避免已绑定的 SelectedItem 被清成空白。
            var names = keys.Select(key => key.Name)
                .Concat(Libraries.Select(lib => lib.PublishKeyName))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var existing in LibraryKeyOptions.ToList())
            {
                if (!names.Any(name => string.Equals(name, existing, StringComparison.OrdinalIgnoreCase)))
                    LibraryKeyOptions.Remove(existing);
            }
            foreach (var name in names)
            {
                if (!LibraryKeyOptions.Any(existing => string.Equals(existing, name, StringComparison.OrdinalIgnoreCase)))
                    LibraryKeyOptions.Add(name);
            }

            RefreshIpnsBindings();            IpnsMessage = $"共 {keys.Count} 个 IPNS 密钥。";
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "加载IPNS密钥失败");
            RefreshIpnsBindings();
            IpnsMessage = $"加载失败：{ex.Message}";
            Log.Append($"IPNS 加载失败：{ex.Message}");
        }
        finally
        {
            IsLoadingIpns = false;
        }
    }

    bool CanRefreshIpns() => !IsLoadingIpns;

    [RelayCommand]
    async Task CopyIpnsAsync(IpnsKeyItem? key)
    {
        if (key == null) return;
        await Dialogs.CopyToClipboardAsync(key.Id);
        IpnsMessage = $"已复制 [{key.Name}] 的 IPNS ID 到剪贴板。";
    }

    /// <summary>按当前库绑定关系重建密钥列表（不访问网络），改名、改发布目标、删库后调用</summary>
    void RefreshIpnsBindings()
    {
        IpnsKeys.Clear();
        foreach (var key in loadedKeys)
        {
            var bound = Libraries
                .Where(lib => string.Equals(lib.PublishKeyName, key.Name, StringComparison.OrdinalIgnoreCase))
                .Select(lib => lib.Name)
                .ToList();
            var text = bound.Count switch
            {
                0 => "未绑定",
                1 => bound[0],
                _ => $"多库冲突：{string.Join("、", bound)}"
            };
            IpnsKeys.Add(new IpnsKeyItem(key.Name, key.Id, text));
        }
    }

    #endregion

    #region 本地库命令

    /// <summary>设置页点击库名改名（与左栏右键改名等价）</summary>
    [RelayCommand]
    async Task RenameLibraryAsync(LocalLibrary? library)
    {
        if (library == null) return;

        var result = await Dialogs.EditLibraryAsync(
            $"重命名本地库[{library.Name}]",
            library.Name,
            null,
            [],
            name => LibraryService.ValidateName(name, library.Id));
        if (result == null) return;

        var error = libraries.Rename(library, result.Name);
        if (error != null)
        {
            Log.Append(error);
            return;
        }
        RefreshIpnsBindings();
        Log.Append($"本地库已重命名为[{library.Name}]。");
    }

    /// <summary>
    /// 切换某库的发布目标（设置页行内下拉与左栏右键等价）。
    /// 返回 false 时界面应把下拉框恢复为库的当前值。
    /// </summary>
    public async Task<bool> ChangeLibraryKeyAsync(LocalLibrary? library, string? keyName)
    {
        if (library == null || string.IsNullOrWhiteSpace(keyName)) return false;

        var error = await libraries.SetPublishKeyAsync(library, keyName);
        if (error != null)
        {
            Log.Append(error);
            return false;
        }

        if (!LibraryKeyOptions.Contains(library.PublishKeyName))
            LibraryKeyOptions.Add(library.PublishKeyName);
        RefreshIpnsBindings();

        if (await Dialogs.ConfirmAsync("发布到 IPNS",
                $"是否立即把本地库[{library.Name}]的数据库发布到 IPNS[{library.PublishKeyName}]？"))
            await PublishLibraryAsync(library);
        return true;
    }

    /// <summary>立即发布指定库</summary>
    public async Task PublishLibraryAsync(LocalLibrary library)
    {
        IsBusy = true;
        try
        {
            await libraries.GetInitializedAsync(library, Log.Progress);
            await libraries.GetService(library).PublishDatabaseAsync(library.Name, Log.Progress);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "发布本地库失败");
            Log.Append($"发布本地库[{library.Name}]失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>删除本地库（至少保留一个；删除前确认专辑数量与善后说明）</summary>
    [RelayCommand]
    async Task DeleteLibraryAsync(LocalLibrary? library)
    {
        if (library == null) return;
        if (!CanDeleteLibrary)
        {
            Log.Append("至少保留一个本地库，无法删除。");
            return;
        }

        var albumCount = await libraries.GetAlbumCountAsync(library);
        if (!await Dialogs.ConfirmAsync("删除本地库",
                $"确定删除本地库「{library.Name}」？\n" +
                $"库内 {albumCount} 个专辑的本地记录与数据库文件将被删除，操作不可撤销。\n" +
                "将解除该库发布目录的固定；已发布内容在其他节点上仍可访问，但本机不再为其提供内容。"))
            return;

        IsBusy = true;
        try
        {
            var (_, message) = await libraries.DeleteAsync(library, Log.Progress);
            Log.Append(message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>打开本地库目录</summary>
    [RelayCommand]
    void OpenLibraryFolder(LocalLibrary? library)
    {
        if (library == null) return;
        try
        {
            Directory.CreateDirectory(library.DirectoryPath);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{library.DirectoryPath}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "打开本地库目录失败");
            Log.Append($"打开目录失败：{ex.Message}");
        }
    }

    /// <summary>复制最近一次发布的库目录 CID</summary>
    [RelayCommand]
    async Task CopyLibraryCidAsync(LocalLibrary? library)
    {
        if (library == null || string.IsNullOrWhiteSpace(library.LastPublishedCid)) return;
        await Dialogs.CopyToClipboardAsync(library.LastPublishedCid);
        IpnsMessage = $"已复制本地库[{library.Name}]的发布 CID。";
    }

    #endregion

    #region 订阅命令

    [RelayCommand(CanExecute = nameof(CanSubscribe))]
    void Subscribe()
    {
        //订阅耗时，改为入队后立即返回；结果由服务写入运行日志
        if (!subscriptions.EnqueueSubscribe(NewSubscriptionIpns, NewSubscriptionAlias))
        {
            SubscriptionMessage = "订阅队列已满，请稍后重试。";
            Log.Append(SubscriptionMessage);
            return;
        }

        NewSubscriptionIpns = string.Empty;
        NewSubscriptionAlias = string.Empty;
        SubscriptionMessage = "已加入订阅队列。";
        Log.Append(SubscriptionMessage);
    }

    bool CanSubscribe() => !string.IsNullOrWhiteSpace(NewSubscriptionIpns);

    partial void OnNewSubscriptionIpnsChanged(string value) => SubscribeCommand.NotifyCanExecuteChanged();

    /// <summary>更新单条订阅</summary>
    [RelayCommand]
    async Task UpdateSubscriptionAsync(IpnsSubscription? sub)
    {
        if (sub == null || IsSubscribing) return;
        IsSubscribing = true;
        try
        {
            Log.SetStatus($"更新订阅 {sub.Name} …");
            var result = await subscriptions.UpdateAsync(sub, Log.Progress);
            SubscriptionMessage = $"[{sub.Name}] {result.Message}";
        }
        finally
        {
            IsSubscribing = false;
        }
    }

    /// <summary>逐条更新全部订阅；快照订阅不跟随更新，直接跳过</summary>
    [RelayCommand(CanExecute = nameof(CanUpdateAll))]
    async Task UpdateAllSubscriptionsAsync()
    {
        IsSubscribing = true;
        try
        {
            var updated = 0;
            var skipped = 0;
            foreach (var sub in Subscriptions.ToList())
            {
                if (sub.IsSnapshot)
                {
                    skipped++;
                    continue;
                }

                Log.SetStatus($"更新订阅 {sub.Name} …");
                await subscriptions.UpdateAsync(sub, Log.Progress);
                updated++;
            }

            SubscriptionMessage = skipped == 0
                ? "已更新全部订阅。"
                : $"已更新 {updated} 条订阅，跳过 {skipped} 条快照订阅。";
        }
        finally
        {
            IsSubscribing = false;
        }
    }

    bool CanUpdateAll() => !IsSubscribing && Subscriptions.Count > 0;

    /// <summary>恢复到上一版本（会标记为"已恢复（非最新）"）</summary>
    [RelayCommand]
    async Task RestoreSubscriptionAsync(IpnsSubscription? sub)
    {
        if (sub == null || IsSubscribing) return;
        var confirmed = await Dialogs.ConfirmAsync("恢复上一版本",
            $"将[{sub.Name}]切换到上一版本数据库？\n当前版本会保留为备份，可再次恢复。");
        if (!confirmed) return;

        IsSubscribing = true;
        try
        {
            var result = await subscriptions.RestorePreviousAsync(sub);
            SubscriptionMessage = $"[{sub.Name}] {result.Message}";
        }
        finally
        {
            IsSubscribing = false;
        }
    }

    /// <summary>取消订阅：删除本地下载的数据库</summary>
    [RelayCommand]
    async Task RemoveSubscriptionAsync(IpnsSubscription? sub)
    {
        if (sub == null || IsSubscribing) return;
        var confirmed = await Dialogs.ConfirmAsync("取消订阅",
            $"确定取消订阅[{sub.Name}]？\n本地已下载的数据库与备份将被删除。\n" +
            "取消后本机将不再为这些专辑提供内容；被其他订阅或本地数据引用的专辑会保留。\n\n" +
            $"{sub.SourceLabel}：{sub.IpnsId}");
        if (!confirmed) return;

        await subscriptions.RemoveAsync(sub);
        SubscriptionMessage = $"已取消订阅[{sub.Name}]。";
        await RefreshShareStatusAsync();
    }

    /// <summary>复制订阅的 IPNS 标识或快照 CID</summary>
    [RelayCommand]
    async Task CopySubscriptionIpnsAsync(IpnsSubscription? sub)
    {
        if (sub == null) return;
        await Dialogs.CopyToClipboardAsync(sub.IpnsId);
        SubscriptionMessage = $"已复制 {sub.SourceLabel}：{sub.IpnsId}";
    }

    /// <summary>复制订阅当前版本的库 CID</summary>
    [RelayCommand]
    async Task CopySubscriptionCidAsync(IpnsSubscription? sub)
    {
        if (sub == null || string.IsNullOrEmpty(sub.LastCid)) return;
        await Dialogs.CopyToClipboardAsync(sub.LastCid);
        SubscriptionMessage = $"已复制库 CID：{sub.LastCid}";
    }

    /// <summary>别名输入框失焦时保存：清空表示跟随数据仓库名称</summary>
    public void CommitAlias(IpnsSubscription sub)
    {
        sub.RefreshName();
        subscriptions.Persist();
        SubscriptionMessage = $"订阅显示名已更新为[{sub.Name}]。";
    }

    #endregion

    #region 定时更新命令

    partial void OnAutoUpdateEnabledChanged(bool value) => SaveAutoUpdate();

    partial void OnSelectedAutoUpdateOptionChanged(AutoUpdateOption? value) => SaveAutoUpdate();

    void SaveAutoUpdate()
    {
        if (initializing) return;
        AppConfig.SaveAutoUpdate(AutoUpdateEnabled, SelectedAutoUpdateOption?.Minutes ?? AppConfig.AutoUpdateIntervalMinutes);
        updateScheduler.Reconfigure();
        SubscriptionMessage = AutoUpdateEnabled
            ? $"已启用定时更新，每 {SelectedAutoUpdateOption?.Text ?? "1 小时"}执行一次。"
            : "已关闭定时更新。";
    }

    #endregion

    #region 仓库维护

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CleanupRepoButtonText))]
    [NotifyCanExecuteChangedFor(nameof(CleanupRepoCommand))]
    private bool isCleaning;

    [ObservableProperty]
    private string repoMessage = string.Empty;

    public string CleanupRepoButtonText => IsCleaning ? "正在清理…" : "清理未固定数据";

    /// <summary>
    /// 只由用户手动触发的仓库清理：删除全部未固定数据块，带确认框说明影响范围。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCleanupRepo))]
    async Task CleanupRepoAsync()
    {
        var confirmed = await Dialogs.ConfirmAsync("清理未固定数据",
            "将删除仓库中所有未固定的数据块，包括预览缓存和已解除固定的远程专辑缓存。" +
            "已固定的本地专辑不会受影响。清理后这些内容本机不再提供，除非重新缓存。" +
            "清理可能耗时，期间请勿关闭程序。是否继续？");
        if (!confirmed) return;

        IsCleaning = true;
        RepoMessage = "正在清理未固定数据…";
        var succeeded = false;
        try
        {
            Log.SetStatus("正在清理未固定数据…");
            succeeded = await repository.CleanupRepositoryAsync(Log.Progress);
            RepoMessage = succeeded ? "清理完成，详见运行日志。" : "清理失败，详见运行日志。";
        }
        finally
        {
            IsCleaning = false;
        }

        if (succeeded) await RefreshShareStatusAsync();
    }

    bool CanCleanupRepo() => !IsCleaning;

    #endregion

    #region 分享与连通性

    /// <summary>连通性查询的超时时间，避免节点无响应时一直等待</summary>
    static readonly TimeSpan ShareStatusTimeout = TimeSpan.FromSeconds(5);

    /// <summary>本机已固定的专辑（供分享清单展示）</summary>
    public ObservableCollection<SharedAlbumItem> SharedAlbums { get; } = [];

    [ObservableProperty]
    private bool hasSharedAlbums;

    /// <summary>可手动解除的孤立固定项</summary>
    public ObservableCollection<OrphanPinItem> OrphanPins { get; } = [];

    [ObservableProperty]
    private bool hasOrphanPins;

    /// <summary>固定汇总：总数、本地/缓存数量与其他固定项</summary>
    [ObservableProperty]
    private string sharedSummary = "尚未查询";

    /// <summary>仓库已用容量与上限</summary>
    [ObservableProperty]
    private string repoSummary = string.Empty;

    [ObservableProperty]
    private string nodeIdText = "尚未查询";

    /// <summary>对等连接数与直连/中继拆分</summary>
    [ObservableProperty]
    private string peerSummary = string.Empty;

    /// <summary>可达性结论（只读展示，不改变配置）</summary>
    [ObservableProperty]
    private string networkSummary = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshShareStatusCommand))]
    private bool isRefreshingStatus;

    [ObservableProperty]
    private string shareStatusMessage = string.Empty;

    /// <summary>刷新本机分享清单与网络连通性</summary>
    [RelayCommand(CanExecute = nameof(CanRefreshShareStatus))]
    async Task RefreshShareStatusAsync()
    {
        IsRefreshingStatus = true;
        ShareStatusMessage = "正在读取本机分享状态…";
        try
        {
            await LoadSharedAlbumsAsync();
            await LoadConnectivityAsync();
            ShareStatusMessage = "已更新。";
        }
        catch (Exception e)
        {
            AppLog.Error(e, "读取分享状态失败");
            ShareStatusMessage = $"读取失败：{e.Message}";
        }
        finally
        {
            IsRefreshingStatus = false;
        }
    }

    bool CanRefreshShareStatus() => !IsRefreshingStatus;

    /// <summary>复制节点 ID；尚未查询或查询失败时不写入剪贴板</summary>
    [RelayCommand]
    async Task CopyNodeIdAsync()
    {
        if (string.IsNullOrWhiteSpace(NodeIdText) || NodeIdText.StartsWith('尚') || NodeIdText.StartsWith('（')) return;
        await Dialogs.CopyToClipboardAsync(NodeIdText);
        ShareStatusMessage = "已复制节点 ID。";
    }

    /// <summary>手动解除孤立固定项；只解除固定，空间在清理仓库后释放</summary>
    [RelayCommand]
    async Task UnpinOrphanAsync(OrphanPinItem? item)
    {
        if (item == null) return;

        var confirmed = await Dialogs.ConfirmAsync("解除固定",
            $"确定解除以下固定项？\n{item.Cid}\n\n" +
            "解除后本机将不再长期提供该内容，磁盘空间需在「清理未固定数据」后释放。");
        if (!confirmed) return;

        try
        {
            await IPFSHttpAPI.PinRemoveAsync(item.Cid);
            OrphanPins.Remove(item);
            HasOrphanPins = OrphanPins.Count > 0;
            ShareStatusMessage = "已解除固定，可在清理仓库后释放空间。";
        }
        catch (Exception e)
        {
            AppLog.Error(e, "解除固定项失败");
            ShareStatusMessage = $"解除失败：{e.Message}";
        }
    }

    /// <summary>读取 CID 根目录结构；非目录、块缺失或节点拒绝时返回 null（不提供解除入口）</summary>
    static async Task<FolderData?> ReadFolderAsync(string cid)
    {
        try
        {
            //用 ls 读根目录，而不是 cat 子文件：缺少 manifest.json 时 cat 会返回 500，无法区分原因
            return await IPFSHttpAPI.GetFolderAsync(cid, "15s");
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "判断固定项类型失败");
            return null;
        }
    }

    /// <summary>汇总本地与全部订阅中仍处于递归固定的专辑</summary>
    async Task LoadSharedAlbumsAsync()
    {
        var pins = await IPFSHttpAPI.RecursivePinSetAsync();

        //按 CID 汇总来源：同一专辑可能同时来自本地和多个订阅
        var sources = new Dictionary<string, (string Name, List<string> From)>(StringComparer.Ordinal);
        void Add(Album album, string from)
        {
            if (string.IsNullOrWhiteSpace(album.Hash) || !pins.Contains(album.Hash)) return;
            if (!sources.TryGetValue(album.Hash, out var entry))
                sources[album.Hash] = entry = (album.Name, []);
            if (!entry.From.Contains(from)) entry.From.Add(from);
        }

        //全部本地库（不只激活库）：删除课程等工作只影响本机，不代表其他库没有固定
        var localAlbums = await libraries.GetAllLocalAlbumsAsync();
        foreach (var (library, album) in localAlbums)
            Add(album, $"本地/{library.Name}");

        //数据库根 CID 也是固定项，但不属于任何专辑，不能出现在可解除列表里
        var knownRoots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, album) in localAlbums)
            if (!string.IsNullOrWhiteSpace(album.Hash)) knownRoots.Add(album.Hash);

        foreach (var sub in subscriptions.Subscriptions.ToList())
        {
            if (!string.IsNullOrWhiteSpace(sub.LastCid)) knownRoots.Add(sub.LastCid);
            if (!string.IsNullOrWhiteSpace(sub.PreviousCid)) knownRoots.Add(sub.PreviousCid);

            if (File.Exists(sub.GetCurrentPath(subscriptions.RootDirectory)))
            {
                try
                {
                    foreach (var album in (await subscriptions.LoadAlbumsAsync(sub)).Values)
                    {
                        knownRoots.Add(album.Hash);
                        Add(album, sub.Name);
                    }
                }
                catch (Exception e)
                {
                    //单个订阅库损坏不影响其他来源的统计
                    AppLog.Error(e, $"读取订阅[{sub.Name}]失败");
                }
            }

            try
            {
                //上一版本中的专辑同样处于固定状态，也计入分享清单
                foreach (var album in (await subscriptions.LoadPreviousAlbumsAsync(sub)).Values)
                {
                    knownRoots.Add(album.Hash);
                    Add(album, sub.Name + "（上一版）");
                }
            }
            catch (Exception e)
            {
                AppLog.Error(e, $"读取订阅[{sub.Name}]上一版本失败");
            }
        }

        SharedAlbums.Clear();
        foreach (var (cid, entry) in sources
                     .OrderBy(x => x.Value.From.Contains("本地") ? 0 : 1)
                     .ThenBy(x => x.Value.Name, StringComparer.CurrentCulture))
            SharedAlbums.Add(new SharedAlbumItem(entry.Name, string.Join("、", entry.From), cid));

        var local = sources.Count(x => x.Value.From.Contains("本地"));
        var cached = sources.Count - local;
        HasSharedAlbums = SharedAlbums.Count > 0;

        //剩余固定项：排除专辑与数据库根后，可能是远端已删除专辑留下的孤立 pin
        OrphanPins.Clear();
        foreach (var cid in pins.Where(cid => !knownRoots.Contains(cid)).Order(StringComparer.Ordinal))
        {
            var folder = await ReadFolderAsync(cid);
            if (folder == null) continue;
            if (folder.Files.Any(file =>
                    string.Equals(file.Name, DatabaseManifest.FileName, StringComparison.Ordinal)))
                continue;

            var names = folder.Files.Select(file => file.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name)).ToList();
            var hint = names.Count switch
            {
                0 => "空目录",
                1 => names[0],
                _ => $"{names[0]} 等 {names.Count} 项"
            };
            OrphanPins.Add(new OrphanPinItem(cid, FormatSize(folder.Files.Sum(file => file.Size)), hint));
        }
        HasOrphanPins = OrphanPins.Count > 0;

        SharedSummary = $"已固定 {sources.Count} 个专辑（本地 {local} / 缓存 {cached}）" +
                        (OrphanPins.Count > 0 ? $" · 其他固定项 {OrphanPins.Count} 个" : string.Empty);

        try
        {
            var stat = await IPFSHttpAPI.RepoStatAsync();
            RepoSummary = stat == null || stat.StorageMax <= 0
                ? string.Empty
                : $"仓库 {FormatSize(stat.RepoSize)} / {FormatSize(stat.StorageMax)}（{stat.RepoSize * 100.0 / stat.StorageMax:F1}%）";
        }
        catch (Exception e)
        {
            AppLog.Error(e, "读取仓库容量失败");
            RepoSummary = string.Empty;
        }
    }

    /// <summary>读取节点 ID、对等连接与公网地址，生成只读结论</summary>
    async Task LoadConnectivityAsync()
    {
        using var cts = new CancellationTokenSource(ShareStatusTimeout);
        try
        {
            var node = await IPFSHttpAPI.GetNodeIdAsync(cts.Token);
            if (node == null)
            {
                NodeIdText = "（节点未返回 ID）";
                PeerSummary = string.Empty;
                NetworkSummary = "无法读取节点信息，请检查节点是否运行。";
                return;
            }

            NodeIdText = node.Id;
            var hasPublic = node.Addresses.Any(IsPublicMultiaddr);

            var peers = await IPFSHttpAPI.GetSwarmPeersAsync(cts.Token);
            var relayed = peers.Count(p => p.Addr.Contains("/p2p-circuit", StringComparison.OrdinalIgnoreCase));
            var direct = peers.Count - relayed;
            PeerSummary = $"连接 {peers.Count} 个（直连 {direct} / 中继 {relayed}）";

            var lines = new List<string>
            {
                hasPublic ? "检测到公网地址，其他节点可直接连接。" : "未检测到公网地址，本机可能位于 NAT 后。"
            };
            if (peers.Count == 0)
                lines.Add("当前无对等连接，可能无法获取或提供内容。");
            else if (relayed > 0)
                lines.Add($"其中 {relayed} 个经中继，吞吐可能受限。");
            NetworkSummary = string.Join(" ", lines);
        }
        catch (OperationCanceledException)
        {
            PeerSummary = string.Empty;
            NetworkSummary = "查询超时：节点响应过慢或未运行。";
        }
        catch (Exception e)
        {
            AppLog.Error(e, "读取网络连通性失败");
            PeerSummary = string.Empty;
            NetworkSummary = $"查询失败：{e.Message}";
        }
    }

    /// <summary>多地址中是否存在非私有 IP（中继地址不算公网）</summary>
    static bool IsPublicMultiaddr(string address)
    {
        if (address.Contains("/p2p-circuit", StringComparison.OrdinalIgnoreCase)) return false;

        var parts = address.Split('/');
        for (var i = 0; i + 1 < parts.Length; i++)
        {
            if (parts[i] is "ip4" or "ip6")
                return !IsPrivateAddress(parts[i + 1]);
        }
        return false;
    }

    /// <summary>回环、私有网段、链路本地与 CGNAT 均按非公网处理</summary>
    static bool IsPrivateAddress(string value)
    {
        if (!IPAddress.TryParse(value, out var ip)) return true;
        if (IPAddress.IsLoopback(ip)) return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 0
                || b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal) return true;
            var b = ip.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC;// fc00::/7
        }

        return true;
    }

    static string FormatSize(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / 1024.0 / 1024.0 / 1024.0:F1} GB"
        : bytes >= 1024 * 1024
            ? $"{bytes / 1024.0 / 1024.0:F1} MB"
            : $"{bytes / 1024.0:F0} KB";

    #endregion

    #region 配置读写

    /// <summary>在资源管理器中打开数据根目录（按输入框当前值解析，不存在时自动创建）</summary>
    [RelayCommand]
    void OpenRootFolder()
    {
        try
        {
            var folder = DataRootPath;
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception e)
        {
            AppLog.Error(e, "打开数据根目录失败");
            Log.Append($"打开数据根目录失败：{e.Message}");
        }
    }

    /// <summary>校验并保存配置；API 与网关立即生效，数据根目录需重启</summary>
    [RelayCommand]
    void Save()
    {
        var error = AppConfig.TrySave(ApiBaseUrl, GatewayBaseUrl, RootFolderName);
        if (error != null)
        {
            SaveMessage = error;
            return;
        }

        //回填规范化后的地址（去空格、去末尾斜杠）
        ApiBaseUrl = AppConfig.ApiBaseUrl;
        GatewayBaseUrl = AppConfig.GatewayBaseUrl;
        RootFolderName = AppConfig.RootFolderName;

        SaveMessage = string.Equals(startupRootFolder, AppConfig.RootFolder, StringComparison.OrdinalIgnoreCase)
            ? "设置已保存，API 与网关已立即生效。"
            : "设置已保存；数据根目录将在重启程序后生效。";
        Log.Append(SaveMessage);
    }

    /// <summary>恢复默认配置并同步到界面（本地库涉及磁盘数据，不在重置范围内）</summary>
    [RelayCommand]
    void ResetDefaults()
    {
        AppConfig.ResetToDefaults();
        ApiBaseUrl = AppConfig.ApiBaseUrl;
        GatewayBaseUrl = AppConfig.GatewayBaseUrl;
        RootFolderName = AppConfig.RootFolderName;

        //订阅已清空：同步界面集合，首页左栏会随之刷新
        Subscriptions.Clear();

        initializing = true;
        AutoUpdateEnabled = AppConfig.AutoUpdateEnabled;
        SelectedAutoUpdateOption = AutoUpdateOptions.FirstOrDefault(
            option => option.Minutes == AppConfig.AutoUpdateIntervalMinutes) ?? AutoUpdateOptions[2];
        initializing = false;
        updateScheduler.Reconfigure();

        SaveMessage = "已恢复默认设置（本地库保持不变）。";
        Log.Append(SaveMessage);
    }

    #endregion

    #region 连通性测试

    /// <summary>用输入框中的地址测试 API，未保存也能先验证</summary>
    [RelayCommand(CanExecute = nameof(CanTest))]
    async Task TestApiAsync()
    {
        IsBusy = true;
        ApiTestResult = "测试中…";
        try
        {
            if (!AppConfig.TryNormalizeUrl(ApiBaseUrl, out var api))
            {
                ApiTestResult = "地址无效，需以 http:// 或 https:// 开头。";
                return;
            }

            var json = await IPFSHttpAPI
                .DoCommandAsync(new Uri(new Uri(api), "/api/v0/version"))
                .WaitAsync(TestTimeout);
            ApiTestResult = $"连接成功，节点版本 {ReadVersion(json)}。";
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "API连接测试失败");
            ApiTestResult = $"连接失败：{ex.Message}";
            Log.Append($"API 连接测试失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>网关可达性测试：能收到任意 HTTP 响应即视为可达</summary>
    [RelayCommand(CanExecute = nameof(CanTest))]
    async Task TestGatewayAsync()
    {
        IsBusy = true;
        GatewayTestResult = "测试中…";
        try
        {
            if (!AppConfig.TryNormalizeUrl(GatewayBaseUrl, out var gateway))
            {
                GatewayTestResult = "地址无效，需以 http:// 或 https:// 开头。";
                return;
            }

            using var client = new HttpClient { Timeout = TestTimeout };
            using var response = await client.GetAsync(new Uri(new Uri(gateway), "/ipfs/"));
            GatewayTestResult = $"网关可达（HTTP {(int)response.StatusCode}）。";
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "网关连接测试失败");
            GatewayTestResult = $"连接失败：{ex.Message}";
            Log.Append($"网关连接测试失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    bool CanTest() => !IsBusy;

    protected override void OnBusyChanged(bool isBusy)
    {
        TestApiCommand.NotifyCanExecuteChanged();
        TestGatewayCommand.NotifyCanExecuteChanged();
    }

    /// <summary>从 kubo 的 version 响应中取版本号，解析失败时原样返回</summary>
    static string ReadVersion(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("Version", out var version)
                ? version.GetString() ?? "未知"
                : "未知";
        }
        catch (Exception e)
        {
            AppLog.Error(e, "解析版本信息失败");
            return json;
        }
    }

    #endregion

    #region 诊断命令

    [RelayCommand(CanExecute = nameof(CanQuery))]
    async Task QueryCidAsync()
    {
        IsQuerying = true;
        //kubo 端 30 秒超时；本地再兜底 40 秒，避免网络查找提供者时界面长时间停在"查询中"。
        //内容不在本机且来源节点离线时，ipfs ls 会一直等待提供者，必须主动中断。
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        try
        {
            QueryResult = "查询中…";
            var folder = await IPFSHttpAPI.GetFolderAsync(CidQuery.Trim(), "30s", cts.Token);
            QueryResult = folder.Show();
        }
        catch (OperationCanceledException)
        {
            QueryResult = "查询超时：30 秒内没有返回结果。该 CID 的内容可能不在本机，且提供者节点离线。";
            Log.Append(QueryResult);
        }
        catch (HttpRequestException ex) when (IsTimeout(ex))
        {
            AppLog.Error(ex, "查询CID超时");
            QueryResult = "查询超时：30 秒内没有返回结果。该 CID 的内容可能不在本机，且提供者节点离线。";
            Log.Append(QueryResult);
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "CID查询失败");
            QueryResult = $"查询失败：{ex.Message}";
            Log.Append($"CID 查询失败：{ex.Message}");
        }
        finally
        {
            IsQuerying = false;
        }
    }

    /// <summary>kubo 超时错误正文中含 deadline/timeout，据此给出可读提示</summary>
    static bool IsTimeout(HttpRequestException ex)
        => ex.Message.Contains("deadline", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase);

    bool CanQuery() => !IsQuerying && !string.IsNullOrWhiteSpace(CidQuery);

    partial void OnIsQueryingChanged(bool value) => QueryCidCommand.NotifyCanExecuteChanged();

    partial void OnCidQueryChanged(string value) => QueryCidCommand.NotifyCanExecuteChanged();

    /// <summary>复制全部运行日志到剪贴板，便于粘贴给他人排查</summary>
    [RelayCommand]
    async Task CopyLogAsync()
    {
        await Dialogs.CopyToClipboardAsync(Log.AllText);
        Log.SetStatus($"已复制 {Log.LogEntries.Count} 行日志");
    }

    /// <summary>程序版本，显示在设置页「关于」区域</summary>
    public string AppVersionText { get; } =
        $"IPFS 媒体库  v{Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0"}";

    /// <summary>在资源管理器中打开日志所在目录</summary>
    [RelayCommand]
    void OpenLogFolder()
    {
        try
        {
            Directory.CreateDirectory(AppConfig.RootFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppConfig.RootFolder}\"") { UseShellExecute = true });
        }
        catch (Exception e)
        {
            AppLog.Error(e, "打开日志目录失败");
            Log.Append($"打开日志目录失败：{e.Message}");
        }
    }

    #endregion
}
