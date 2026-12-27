using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPFSMediaLibrary.Node;
using IPFSMediaLibrary.Services;

namespace IPFSMediaLibrary.ViewModels;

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
    readonly SubscriptionService subscriptions;
    readonly SubscriptionUpdateScheduler updateScheduler;
    readonly IPFSNodeService node;
    readonly BackupService backup;

    /// <summary>软件更新卡片的状态与命令</summary>
    public UpdateViewModel Update { get; }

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
    private string rootFolderName;

    [ObservableProperty]
    private string apiTestResult = "未测试";

    [ObservableProperty]
    private string gatewayTestResult = "未测试";

    [ObservableProperty]
    private string saveMessage = string.Empty;

    /// <summary>分享署名：写入发布 manifest.json 的 author 字段，留空表示不署名</summary>
    [ObservableProperty]
    private string authorName = string.Empty;

    [ObservableProperty]
    private string authorMessage = string.Empty;

    /// <summary>内置节点模式下 API/网关由仓库 config 提供，输入框禁用</summary>
    public bool IsApiEditable => !AppConfig.IsEndpointFromRepository;

    /// <summary>当前地址来源说明</summary>
    public string EndpointSourceNote => AppConfig.IsEndpointFromRepository
        ? "当前地址由仓库 config 提供，修改请到节点维护页；设置页地址仅在外部节点模式生效。"
        : "仅外部节点模式生效；内置节点模式以仓库 config 为准。";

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

    /// <summary>密钥列表来源标记：内置节点 / 外部节点 / 节点未运行</summary>
    [ObservableProperty]
    private string ipnsSourceText = "节点未运行";

    /// <summary>来源说明与操作指引</summary>
    [ObservableProperty]
    private string ipnsSourceNote = string.Empty;

    /// <summary>按节点状态更新来源标记与说明；密钥管理只在节点维护页进行</summary>
    void UpdateIpnsSource()
    {
        switch (node.State)
        {
            case IpfsNodeState.RunningManaged:
                IpnsSourceText = "来源：内置节点 · 只读";
                IpnsSourceNote = "新建/删除请到「节点维护 → 内置节点 IPNS 密钥」；发布目标请在上方本地库列表中切换。";
                break;
            case IpfsNodeState.RunningExternal:
                IpnsSourceText = "来源：外部节点 · 只读";
                IpnsSourceNote = "本程序不会修改外部节点的密钥；一个密钥只能绑定一个本地库。";
                break;
            case IpfsNodeState.Starting:
                IpnsSourceText = "节点启动中";
                IpnsSourceNote = "节点就绪后会自动加载 IPNS 密钥。";
                break;
            case IpfsNodeState.Stopping:
                IpnsSourceText = "节点停止中";
                IpnsSourceNote = "停止完成后可重新启动节点查看 IPNS 密钥。";
                break;
            default:
                IpnsSourceText = "节点未运行";
                IpnsSourceNote = "启动节点后可查看 IPNS 密钥；发布目标仍可在上方本地库列表中切换。";
                break;
        }
    }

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

    public SettingsViewModel(PageContext context, ServiceHub hub) : base(context)
    {
        libraries = hub.Get<LibraryService>(this);
        subscriptions = hub.Get<SubscriptionService>(this);
        updateScheduler = hub.Get<SubscriptionUpdateScheduler>(this);
        node = hub.Get<IPFSNodeService>(this);
        backup = hub.Get<BackupService>(this);
        Update = new UpdateViewModel(context, hub.Get<UpdateService>(this), node);
        startupRootFolder = AppConfig.RootFolder;

        initializing = true;
        apiBaseUrl = AppConfig.ApiBaseUrl;
        gatewayBaseUrl = AppConfig.GatewayBaseUrl;
        rootFolderName = AppConfig.RootFolderName;
        authorName = AppConfig.AuthorName;
        autoUpdateEnabled = AppConfig.AutoUpdateEnabled;
        selectedAutoUpdateOption = AutoUpdateOptions.FirstOrDefault(
            option => option.Minutes == AppConfig.AutoUpdateIntervalMinutes) ?? AutoUpdateOptions[2];
        initializing = false;

        //先放入各库当前密钥：节点未连接或 key/list 尚未返回时下拉框也要有值可显示
        foreach (var name in Libraries.Select(lib => lib.PublishKeyName).Distinct(StringComparer.OrdinalIgnoreCase))
            LibraryKeyOptions.Add(name);

        //订阅集合变化时刷新"更新全部订阅"的可用性
        Subscriptions.CollectionChanged += OnSubscriptionsCollectionChanged;
        subscriptions.SubscribeFinished += OnSubscribeFinished;
        foreach (var sub in Subscriptions)
            sub.PropertyChanged += OnSubscriptionPropertyChanged;
        Libraries.CollectionChanged += OnLibrariesCollectionChanged;
        libraries.LibrariesChanged += OnLibrariesChanged;
        node.StateChanged += OnNodeStateChanged;
        node.KeysChanged += OnNodeKeysChanged;
    }

    /// <summary>页面释放：解除对共享服务事件的订阅，避免每次进入设置页累积处理器</summary>
    public override void Dispose()
    {
        if (disposed) return;
        foreach (var sub in Subscriptions)
            sub.PropertyChanged -= OnSubscriptionPropertyChanged;
        subscriptions.SubscribeFinished -= OnSubscribeFinished;
        Subscriptions.CollectionChanged -= OnSubscriptionsCollectionChanged;
        Libraries.CollectionChanged -= OnLibrariesCollectionChanged;
        libraries.LibrariesChanged -= OnLibrariesChanged;
        node.StateChanged -= OnNodeStateChanged;
        node.KeysChanged -= OnNodeKeysChanged;
        Update.Dispose();
        base.Dispose();
    }

    void OnSubscriptionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdateAllSubscriptionsCommand.NotifyCanExecuteChanged();

        //订阅增删时同步挂/摘状态监听，用于把后台结果写回底部提示
        if (e.OldItems != null)
            foreach (IpnsSubscription sub in e.OldItems)
                sub.PropertyChanged -= OnSubscriptionPropertyChanged;
        if (e.NewItems != null)
            foreach (IpnsSubscription sub in e.NewItems)
                sub.PropertyChanged += OnSubscriptionPropertyChanged;
    }

    /// <summary>订阅请求结束后回写底部提示：重复订阅等拒绝原因也能显示出来</summary>
    void OnSubscribeFinished(object? sender, SubscriptionNotice notice) =>
        Dispatcher.UIThread.Post(() => SubscriptionMessage = notice.Message);

    /// <summary>订阅状态变化时更新底部提示，避免一直停留在“正在解析”</summary>
    void OnSubscriptionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(IpnsSubscription.Status)) return;
        if (sender is not IpnsSubscription sub) return;
        SubscriptionMessage = sub.Status switch
        {
            IpnsSubscription.StatusSuccess => $"订阅成功：{sub.Name}",
            IpnsSubscription.StatusResolveFailed => $"解析失败：{sub.LastMessage ?? "原因见运行日志"}",
            IpnsSubscription.StatusFailed => $"更新失败：{sub.LastMessage ?? "原因见运行日志"}",
            _ => SubscriptionMessage
        };
    }

    void OnLibrariesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        OnPropertyChanged(nameof(CanDeleteLibrary));

    /// <summary>库增删改后刷新密钥绑定关系</summary>
    void OnLibrariesChanged(object? sender, EventArgs e) => RefreshIpnsBindings();

    /// <summary>节点状态变化：刷新来源标记；就绪后重新读取密钥</summary>
    void OnNodeStateChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            UpdateIpnsSource();
            if (node.IsReady)
                _ = RefreshIpnsAsync();
            else
            {
                loadedKeys = [];
                RefreshIpnsBindings();
                IpnsMessage = node.State == IpfsNodeState.Starting
                    ? "节点启动中，就绪后会自动加载密钥。"
                    : "节点未运行，无法读取 IPNS 密钥。";
            }
        });

    /// <summary>节点页新建/删除密钥后同步刷新设置页列表</summary>
    void OnNodeKeysChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (node.IsReady) _ = RefreshIpnsAsync();
        });

    /// <summary>进入页面时自动加载 IPNS 密钥列表</summary>
    public override async Task InitializeAsync()
    {
        OnPropertyChanged(nameof(IsApiEditable));
        OnPropertyChanged(nameof(EndpointSourceNote));
        UpdateIpnsSource();
        RefreshBackupStatus();
        await RefreshIpnsAsync();
    }

    #region IPNS 密钥命令

    [RelayCommand(CanExecute = nameof(CanRefreshIpns))]
    async Task RefreshIpnsAsync()
    {
        IsLoadingIpns = true;
        IpnsMessage = "加载中…";
        try
        {
            UpdateIpnsSource();
            var (keys, error) = await node.ListKeysAsync();
            if (keys == null)
            {
                //节点未运行属于正常状态，不记为错误，只清空列表并给出原因
                loadedKeys = [];
                RefreshIpnsBindings();
                IpnsMessage = error ?? "节点未运行，无法读取 IPNS 密钥。";
                return;
            }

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

            RefreshIpnsBindings();
            IpnsMessage = $"共 {keys.Count} 个 IPNS 密钥。";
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
        if (!node.IsReady)
        {
            Log.Append("节点未就绪，请等待启动完成后再修改发布密钥。");
            return false;
        }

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

    /// <summary>把指定库的数据库加入后台发布队列并立即返回</summary>
    public async Task PublishLibraryAsync(LocalLibrary library)
    {
        try
        {
            await libraries.GetInitializedAsync(library, Log.Progress);
            libraries.RequestPublish(library);
            Log.Append($"本地库[{library.Name}]已加入后台发布队列。");
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "发布本地库失败");
            Log.Append($"发布本地库[{library.Name}]失败：{ex.Message}");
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
        SubscriptionMessage = "已加入列表，正在解析…";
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
        //别名变化可能让自动名与其他订阅重复，统一重算显示名
        subscriptions.RefreshNames();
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

    #region 备份

    /// <summary>备份位置（只读展示，通过「浏览…」修改）</summary>
    [ObservableProperty]
    private string backupFolderInput = AppConfig.BackupFolder;

    [ObservableProperty]
    private string backupMessage = string.Empty;

    /// <summary>最近一次快照的时间与来源</summary>
    [ObservableProperty]
    private string latestBackupText = "最近备份：暂无备份";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BackupNowCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreFromBackupCommand))]
    private bool isBackingUp;

    /// <summary>刷新备份位置与最近快照信息</summary>
    void RefreshBackupStatus()
    {
        BackupFolderInput = AppConfig.BackupFolder;
        var latest = backup.RefreshLatest();
        LatestBackupText = latest == null
            ? "最近备份：暂无备份"
            : $"最近备份：{latest.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}（{(latest.IsManual ? "手动" : "自动")}）";
    }

    /// <summary>选择备份目录并校验可写</summary>
    [RelayCommand]
    async Task BrowseBackupFolderAsync()
    {
        var folder = await Dialogs.PickFolderAsync("选择备份位置", AppConfig.BackupFolder);
        if (string.IsNullOrWhiteSpace(folder)) return;

        var error = AppConfig.TrySaveBackupFolder(folder);
        if (error != null)
        {
            BackupMessage = error;
            Log.Append(error);
            return;
        }

        RefreshBackupStatus();
        BackupMessage = $"备份位置已设为 {AppConfig.BackupFolder}。";
        Log.Append(BackupMessage);
    }

    /// <summary>立即手动备份：可选是否包含日志</summary>
    [RelayCommand(CanExecute = nameof(CanBackupNow))]
    async Task BackupNowAsync()
    {
        var options = await Dialogs.PromptSnapshotOptionsAsync(
            "立即备份",
            "将备份本地库数据库、订阅数据库与设置。\n日志默认不包含，可勾选一并备份。");
        if (options == null) return;

        IsBackingUp = true;
        BackupMessage = "正在备份…";
        try
        {
            var path = await backup.CreateSnapshotAsync(options.IncludeLogs, "手动");
            BackupMessage = path == null
                ? "备份失败，详见运行日志。"
                : $"已创建备份：{Path.GetFileName(path)}";
        }
        finally
        {
            IsBackingUp = false;
            RefreshBackupStatus();
        }
        Log.Append(BackupMessage);
    }

    bool CanBackupNow() => !IsBackingUp;

    /// <summary>从备份包恢复：校验 → 解压到临时目录 → 写标记 → 重启后应用</summary>
    [RelayCommand(CanExecute = nameof(CanRestoreFromBackup))]
    async Task RestoreFromBackupAsync()
    {
        var zip = await Dialogs.PickFileAsync("选择备份文件", "备份包", ["*.zip"], backup.BackupFolder);
        if (string.IsNullOrWhiteSpace(zip)) return;

        var plan = BackupService.ValidatePackage(zip, out var error);
        if (plan == null)
        {
            BackupMessage = error ?? "备份包校验失败。";
            Log.Append(BackupMessage);
            return;
        }

        if (!await Dialogs.ConfirmAsync("从备份恢复",
                $"将用备份包[{Path.GetFileName(zip)}]覆盖当前 Data{(plan.IncludeLogs ? " 与 Log" : string.Empty)}。\n" +
                "恢复需要重启程序，当前数据会被替换，操作不可撤销。\n\n是否继续？"))
            return;

        IsBackingUp = true;
        try
        {
            var tmp = Path.Combine(backup.BackupFolder, "restore-tmp");
            plan.ExtractTo(tmp);
            RestorePlan.WritePendingRestore(AppContext.BaseDirectory, tmp, zip);
            BackupMessage = "已准备恢复，需要重启程序完成。";
            Log.Append(BackupMessage);

            if (await Dialogs.ConfirmAsync("需要重启",
                    "恢复将在程序重启后、打开数据库之前执行。\n是否立即重启程序？"))
                App.RestartApplication();
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "准备恢复失败");
            BackupMessage = $"准备恢复失败：{ex.Message}";
            Log.Append(BackupMessage);
        }
        finally
        {
            IsBackingUp = false;
        }
    }

    bool CanRestoreFromBackup() => !IsBackingUp;

    /// <summary>打开备份所在目录</summary>
    [RelayCommand]
    void OpenBackupFolder()
    {
        try
        {
            var folder = backup.BackupFolder;
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "打开备份目录失败");
            BackupMessage = $"打开备份目录失败：{ex.Message}";
            Log.Append(BackupMessage);
        }
    }

    #endregion

    #region 配置读写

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

    /// <summary>校验并保存分享署名；下次发布时写入 manifest.json</summary>
    [RelayCommand]
    void SaveAuthorName()
    {
        var error = AppConfig.TrySaveAuthorName(AuthorName);
        if (error != null)
        {
            AuthorMessage = error;
            Log.Append(error);
            return;
        }

        AuthorName = AppConfig.AuthorName;
        AuthorMessage = string.IsNullOrEmpty(AppConfig.AuthorName)
            ? "已清空分享署名，下次发布时生效。"
            : $"分享署名已保存为「{AppConfig.AuthorName}」，下次发布时生效。";
        Log.Append(AuthorMessage);
    }

    /// <summary>恢复默认配置并同步到界面（本地库涉及磁盘数据，不在重置范围内）</summary>
    [RelayCommand]
    void ResetDefaults()
    {
        AppConfig.ResetToDefaults();
        ApiBaseUrl = AppConfig.ApiBaseUrl;
        GatewayBaseUrl = AppConfig.GatewayBaseUrl;
        RootFolderName = AppConfig.RootFolderName;
        AuthorName = AppConfig.AuthorName;
        AuthorMessage = string.Empty;
        RefreshBackupStatus();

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

    /// <summary>版权声明：GPLv3 第 5(d) 条 Appropriate Legal Notices 的首项</summary>
    public string CopyrightText { get; } = "Copyright (C) 2026 幻想";

    /// <summary>GPLv3 第 5(d) 条要求界面告知无担保、可再分发与许可查看途径</summary>
    public string LicenseNoticeText { get; } =
        "本程序不提供任何担保。你可以在 GPL-3.0 条款下自由复制、修改与再分发，许可证全文见程序目录下的 LICENSE 文件。";

    /// <summary>授权状态：当前为社区版，所有功能均不受限制</summary>
    public string AuthorizationStateText { get; } = "社区版 · 功能无任何限制";

    /// <summary>授权说明：强调不设功能限制</summary>
    public string AuthorizationHintText { get; } = "所有功能均可免费使用，感谢你的支持。";

    /// <summary>在资源管理器中打开日志所在目录</summary>
    [RelayCommand]
    void OpenLogFolder()
    {
        try
        {
            var folder = AppConfig.LogDirectory;
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception e)
        {
            AppLog.Error(e, "打开日志目录失败");
            Log.Append($"打开日志目录失败：{e.Message}");
        }
    }

    /// <summary>用记事本打开随包分发的 LICENSE 文件</summary>
    [RelayCommand]
    void OpenLicense() => OpenTextFile("LICENSE", "许可证文件");

    /// <summary>用记事本打开随包分发的第三方组件声明</summary>
    [RelayCommand]
    void OpenThirdPartyNotices() => OpenTextFile("THIRD-PARTY-NOTICES.md", "第三方声明文件");

    /// <summary>用记事本打开程序目录下的文本文件，缺失时写入状态栏</summary>
    void OpenTextFile(string fileName, string displayName)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, fileName);
            if (!File.Exists(path))
            {
                Log.Append($"未找到{displayName} {fileName}。");
                return;
            }
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception e)
        {
            AppLog.Error(e, $"打开{displayName}失败");
            Log.Append($"打开{displayName}失败：{e.Message}");
        }
    }

    /// <summary>显示微信赞赏码</summary>
    [RelayCommand]
    Task ShowRewardCodeAsync() => Dialogs.ShowRewardCodeAsync();

    #endregion
}
