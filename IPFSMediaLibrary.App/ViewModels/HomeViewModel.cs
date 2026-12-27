using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPFSMediaLibrary.Node;
using IPFSMediaLibrary.Services;

namespace IPFSMediaLibrary.ViewModels;

/// <summary>
/// 首页视图模型：只负责专辑网格/列表、数据源切换、上传与刷新；打开专辑时导航到详情页。
/// 本地数据可写，IPNS 订阅数据只读。
/// </summary>
public partial class HomeViewModel : PageViewModelBase
{
    #region 状态与属性
    /// <summary>窗口宽度低于该值时自动收起左栏</summary>
    public const double AutoCollapseWidth = 1000;

    readonly LibraryService libraries;
    readonly RepositoryService repository;
    readonly SubscriptionService subscriptions;
    readonly INavigationService navigation;
    readonly INodeStatus nodeStatus;
    readonly UploadQueueService uploadQueue;
    readonly Func<Album, DetailViewModel> createDetail;
    readonly AlbumMetadataService metadata;

    /// <summary>当前数据源的全部专辑卡片，Albums 只保存筛选后的可见项</summary>
    readonly List<AlbumItemViewModel> allAlbumItems = [];

    /// <summary>重建筛选选项期间暂时屏蔽筛选回调</summary>
    bool updatingFilters;

    /// <summary>当前数据源是否允许修改元数据</summary>
    bool currentCanModify = true;

    /// <summary>当前数据源没有专辑时的默认空状态提示</summary>
    string defaultEmptyMessage = "暂无专辑，点击「上传专辑」添加第一个专辑。";

    CancellationTokenSource coverCts = new();

    /// <summary>节点未就绪时封面加载被推迟；就绪后由 <see cref="INodeStatus.StateChanged"/> 补加载</summary>
    bool coversPending;

    /// <summary>上传队列占用 IsBusy 的标记，避免队列结束时误清其他操作的忙碌状态</summary>
    bool uploadBusy;

    /// <summary>当前下载的取消源，未下载时为 null</summary>
    CancellationTokenSource? downloadCts;

    /// <summary>远程数据源的递归固定根 CID，进入/刷新远程源时同步</summary>
    readonly HashSet<string> pinnedRoots = new(StringComparer.Ordinal);

    /// <summary>正在进行的缓存操作，未缓存时为 null</summary>
    CancellationTokenSource? cacheCts;

    /// <summary>当前正在缓存/取消缓存的专辑根 CID，未执行时为 null</summary>
    string? cachingAlbumHash;

    /// <summary>本地 pin 状态版本：缓存/解缓存成功时递增，用于丢弃过期的 pin/ls 快照</summary>
    int pinnedStateVersion;

    /// <summary>防止切换数据源时重复进入</summary>
    bool switchingSource;

    /// <summary>数据源切换序号：每次选择递增，旧的异步结果据此丢弃，避免覆盖新选择</summary>
    int switchVersion;

    /// <summary>左栏是否由窗口宽度自动收起（区别于手动收起）</summary>
    bool autoCollapsed;

    /// <summary>已监听 PropertyChanged 的订阅，用于在别名变化时刷新左栏名称</summary>
    readonly HashSet<IpnsSubscription> trackedSubscriptions = [];

    public ObservableCollection<AlbumItemViewModel> Albums { get; } = [];

    /// <summary>左栏数据源条目：本地数据 + 全部订阅</summary>
    public ObservableCollection<AlbumSource> Sources { get; } = [];

    /// <summary>列表为空时显示提示文案</summary>
    public bool IsEmpty => Albums.Count == 0;

    /// <summary>列表为空时的具体提示（本地空库、订阅解析中或解析失败）</summary>
    [ObservableProperty]
    private string emptyMessage = "暂无专辑，点击「上传专辑」添加第一个专辑。";

    /// <summary>首页搜索关键字，匹配专辑名、文件名、分类、年份、标签和简介</summary>
    [ObservableProperty]
    private string searchText = "";

    /// <summary>分类筛选，值为「全部分类」时不过滤</summary>
    [ObservableProperty]
    private string selectedCategory = "全部分类";

    /// <summary>年份筛选，值为「全部年份」时不过滤</summary>
    [ObservableProperty]
    private string selectedYear = "全部年份";

    /// <summary>筛选栏是否展开，默认展开，状态持久化到配置</summary>
    [ObservableProperty]
    private bool isFilterBarExpanded = AppConfig.FilterBarExpanded;

    /// <summary>当前是否存在生效的筛选条件</summary>
    public bool HasActiveFilters { get; private set; }

    /// <summary>折叠状态下显示的筛选条件摘要</summary>
    public string ActiveFilterSummary { get; private set; } = "未启用筛选条件";

    public ObservableCollection<string> CategoryOptions { get; } = ["全部分类"];
    public ObservableCollection<string> YearOptions { get; } = ["全部年份"];
    public ObservableCollection<TagFilterOption> TagOptions { get; } = [];

    partial void OnSearchTextChanged(string value) => ApplyFilters();
    partial void OnSelectedCategoryChanged(string value) => ApplyFilters();
    partial void OnSelectedYearChanged(string value) => ApplyFilters();
    partial void OnIsFilterBarExpandedChanged(bool value) => AppConfig.SaveFilterBarExpanded(value);

    [RelayCommand]
    void ToggleFilterBar() => IsFilterBarExpanded = !IsFilterBarExpanded;

    [RelayCommand]
    void ClearFilters()
    {
        updatingFilters = true;
        try
        {
            SearchText = "";
            SelectedCategory = "全部分类";
            SelectedYear = "全部年份";
            foreach (var tag in TagOptions) tag.IsSelected = false;
        }
        finally
        {
            updatingFilters = false;
        }
        ApplyFilters();
    }

    /// <summary>是否正在上传（顶栏据此显示取消按钮）</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelUploadCommand))]
    private bool isUploading;

    /// <summary>是否正在下载专辑（顶栏据此显示取消按钮）</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelDownloadCommand))]
    private bool isDownloading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewModeText))]
    private bool isGridView = true;

    /// <summary>当前选中的数据源；赋值后自动加载对应专辑</summary>
    [ObservableProperty]
    private AlbumSource? activeSource;

    /// <summary>上次已知的激活库 Id：新建/删除库导致激活库变化时，左栏应跟随切换过去</summary>
    string? lastActiveLibraryId;

    /// <summary>左栏右键菜单当前指向的数据源（菜单由 HomeView 打开时写入）</summary>
    [ObservableProperty]
    private AlbumSource? menuSource;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceBarWidth))]
    [NotifyPropertyChangedFor(nameof(SourceBarToggleText))]
    private bool isSourceBarCollapsed;

    public string ViewModeText => IsGridView ? "切换为列表" : "切换为网格";

    /// <summary>左栏展开/收起时的宽度</summary>
    public double SourceBarWidth => IsSourceBarCollapsed ? 44 : 184;

    public string SourceBarToggleText => IsSourceBarCollapsed ? "展开数据源" : "收起数据源";

    /// <summary>当前是否为本地数据源（远程模式下隐藏上传等写操作）</summary>
    public bool IsLocalSource => ActiveSource?.IsLocal ?? true;

    /// <summary>节点 API 是否已就绪（内置节点启动完成或外部节点可用）</summary>
    public bool IsNodeReady => nodeStatus.IsReady;

    /// <summary>当前数据源对应的本地库服务；远程源返回 null</summary>
    IPFSService? CurrentService =>
        ActiveSource?.Library is { } library ? libraries.GetService(library) : null;
    #endregion

    #region 构造与初始化

    public HomeViewModel(PageContext context, ServiceHub hub)
        : base(context)
    {
        libraries = hub.Get<LibraryService>(this);
        repository = hub.Get<RepositoryService>(this);
        subscriptions = hub.Get<SubscriptionService>(this);
        navigation = hub.Get<INavigationService>(this);
        nodeStatus = hub.Get<INodeStatus>(this);
        uploadQueue = hub.Get<UploadQueueService>(this);
        createDetail = hub.CreateDetail;
        metadata = hub.Get<AlbumMetadataService>(this);
        lastActiveLibraryId = libraries.ActiveLibrary.Id;

        Albums.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsEmpty));

        //先填充左栏，再按激活库确定默认数据源
        RebuildSources();

        subscriptions.Subscriptions.CollectionChanged += OnSubscriptionsChanged;
        subscriptions.Updated += OnSubscriptionVersionChanged;
        subscriptions.Restored += OnSubscriptionVersionChanged;
        libraries.LibrariesChanged += OnLibrariesChanged;
        //节点就绪后补加载此前被推迟的封面
        nodeStatus.StateChanged += OnNodeStatusChanged;
        uploadQueue.StateChanged += OnUploadQueueStateChanged;
        uploadQueue.Completed += OnUploadCompleted;
        SyncUploadState();
    }

    /// <summary>启动时初始化激活库并加载专辑列表</summary>
    public override async Task InitializeAsync()
    {
        IsBusy = true;
        try
        {
            Log.SetStatus("加载IPFS文件列表");
            await libraries.GetInitializedAsync(libraries.ActiveLibrary, Log.Progress);

            switchingSource = true;
            ActiveSource = FindLibrarySource(libraries.ActiveLibrary) ?? Sources.FirstOrDefault();
            switchingSource = false;

            RefreshAlbums();
            Log.SetStatus("加载完成。");
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "加载专辑列表失败");
            Log.Append($"加载失败：{ex.Message}");
            Log.SetStatus("加载失败");
        }
        finally
        {
            IsBusy = false;
        }
    }

    #endregion

    #region 命令

    [RelayCommand(CanExecute = nameof(CanUpload))]
    async Task UploadAsync()
    {
        await UploadToLibraryAsync(ActiveSource);
    }

    /// <summary>本地库右键「上传专辑」：上传到被右键的库，不受当前选中项影响</summary>
    [RelayCommand(CanExecute = nameof(CanUploadToLibrary))]
    async Task UploadToLibraryAsync(AlbumSource? source)
    {
        if (source?.Library is { } library)
            await UploadAlbumAsync(library);
    }

    /// <summary>上传专辑到指定本地库：多选目录批量入队，上传 worker 顺序执行，不阻塞界面</summary>
    async Task UploadAlbumAsync(LocalLibrary library)
    {
        //非上传期间的其他忙碌操作仍互斥；上传队列进行中允许继续入队
        if (IsBusy && !uploadQueue.IsUploading) return;

        if (!libraries.IsInitialized(library))
        {
            Log.SetStatus($"正在加载本地库[{library.Name}]…");
            await libraries.GetInitializedAsync(library, Log.Progress);
        }

        var folders = await Dialogs.PickFoldersAsync("选择专辑文件夹（可多选）", AppConfig.UploadFolder);
        if (folders.Count == 0) return;
        //选完目录即记录，下次上传直接定位到这里
        AppConfig.SaveUploadFolder(folders[0]);
        uploadQueue.EnqueueMany(library, folders);
    }

    /// <summary>取消当前正在上传的任务并清空待上传队列</summary>
    [RelayCommand(CanExecute = nameof(CanCancelUpload))]
    void CancelUpload()
    {
        if (!uploadQueue.IsUploading) return;
        Log.SetStatus("正在取消上传…");
        uploadQueue.CancelAll();
    }

    /// <summary>上传队列状态变化（可能在后台线程）：同步界面忙碌状态与取消按钮</summary>
    void OnUploadQueueStateChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(SyncUploadState);

    void SyncUploadState()
    {
        if (disposed) return;
        var active = uploadQueue.IsUploading;
        IsUploading = active;
        if (active && !uploadBusy)
        {
            uploadBusy = true;
            IsBusy = true;
        }
        else if (!active && uploadBusy)
        {
            uploadBusy = false;
            if (IsBusy) IsBusy = false;
        }
    }

    /// <summary>单个上传任务结束：写日志并刷新对应库的列表</summary>
    void OnUploadCompleted(object? sender, UploadCompletedEventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (disposed) return;
        var request = e.Request;
        var library = libraries.Libraries.FirstOrDefault(lib =>
            string.Equals(lib.Id, request.LibraryId, StringComparison.Ordinal));
        var libraryName = library?.Name ?? "本地库";

        if (e.Canceled)
        {
            Log.Append($"已取消上传[{request.AlbumName}]。");
            return;
        }
        if (!e.Success)
        {
            Log.Append($"上传[{request.AlbumName}]失败：{e.Error?.Message}");
            return;
        }

        Log.Append($"上传完成：{request.AlbumName}（后台发布中）");
        var isActive = string.Equals(ActiveSource?.Library?.Id, request.LibraryId, StringComparison.Ordinal);
        if (isActive)
        {
            RefreshAlbums();
            Log.Append($"列表已刷新，共 {Albums.Count} 个专辑。");
        }
        else
        {
            //非当前库上传不切换视图，只提示结果
            Log.Append($"已上传到本地库[{libraryName}]，切换到该库后可查看。");
        }
    });

    /// <summary>取消正在进行的下载；未完成的目录与 tar 会被清理</summary>
    [RelayCommand(CanExecute = nameof(CanCancelDownload))]
    void CancelDownload()
    {
        if (downloadCts == null) return;
        Log.SetStatus("正在取消下载…");
        downloadCts.Cancel();
    }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    async Task RefreshAsync()
    {
        IsBusy = true;
        try
        {
            Log.Append("刷新列表…");
            if (IsLocalSource)
            {
                var service = CurrentService;
                if (service != null)
                {
                    await service.UpdateAlbumAsync(Log.Progress);
                    RefreshAlbums();
                }
            }
            else
            {
                //远程模式只重读本地副本，不访问 IPNS
                var dict = await subscriptions.LoadAlbumsAsync(ActiveSource!.Subscription!);
                ShowAlbums(dict.Values, canModify: false);
                await SyncPinnedRootsAsync();
            }
            Log.Append($"刷新完成，共 {Albums.Count} 个专辑。");
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "刷新专辑列表失败");
            Log.Append(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>左栏订阅右键「更新订阅」：解析 IPNS 并按需下载新版本</summary>
    [RelayCommand]
    async Task UpdateSubscriptionAsync(IpnsSubscription? sub)
    {
        if (sub == null || IsBusy) return;

        IsBusy = true;
        try
        {
            Log.SetStatus($"正在更新订阅[{sub.Name}]…");
            var (ok, message) = await subscriptions.UpdateAsync(sub, Log.Progress);
            Log.Append($"[{sub.Name}] {message}");
            Log.SetStatus(ok ? "订阅更新完成" : "订阅更新失败");
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "更新订阅失败");
            Log.Append($"更新订阅[{sub.Name}]失败：{ex.Message}");
            Log.SetStatus("订阅更新失败");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    void ToggleView() => IsGridView = !IsGridView;

    /// <summary>手动折叠/展开左栏；手动操作后不再按窗口宽度自动恢复</summary>
    [RelayCommand]
    void ToggleSourceBar()
    {
        autoCollapsed = false;
        IsSourceBarCollapsed = !IsSourceBarCollapsed;
    }

    #endregion

    #region 命令可用性

    bool CanUpload() => (!IsBusy || uploadQueue.IsUploading) && IsLocalSource;

    bool CanUploadToLibrary(AlbumSource? source) =>
        (!IsBusy || uploadQueue.IsUploading) && source?.Library != null;

    bool CanRefresh() => !IsBusy;

    bool CanCancelUpload() => IsUploading;

    bool CanCancelDownload() => IsDownloading;

    protected override void OnBusyChanged(bool isBusy)
    {
        UploadCommand.NotifyCanExecuteChanged();
        UploadToLibraryCommand.NotifyCanExecuteChanged();
        RefreshCommand.NotifyCanExecuteChanged();
    }

    #endregion

    #region 窗口布局

    /// <summary>窗口宽度变化时自动收起/展开左栏（带迟滞，避免在阈值附近抖动）</summary>
    public void UpdateSourceBarForWidth(double width)
    {
        if (width < AutoCollapseWidth - 5)
        {
            if (IsSourceBarCollapsed) return;
            autoCollapsed = true;
            IsSourceBarCollapsed = true;
        }
        else if (width > AutoCollapseWidth + 5 && IsSourceBarCollapsed && autoCollapsed)
        {
            autoCollapsed = false;
            IsSourceBarCollapsed = false;
        }
    }

    #endregion

    #region 专辑操作

    void OpenAlbum(AlbumItemViewModel item)
    {
        var detail = createDetail(item.Album);
        navigation.Navigate(detail);
        _ = detail.InitializeAsync();
    }

    /// <summary>下载打包文件（get 打包为 tar 保存到所选目录）</summary>
    async Task DownloadAlbumArchiveAsync(AlbumItemViewModel item)
    {
        if (IsBusy) return;//与上传、目录下载互斥

        var path = await Dialogs.PickFolderAsync($"下载打包文件「{item.Name}」到…", AppConfig.DownloadFolder);
        if (string.IsNullOrEmpty(path)) return;

        using var cts = new CancellationTokenSource();
        downloadCts = cts;
        IsDownloading = true;
        IsBusy = true;
        try
        {
            Log.SetStatus($"正在下载打包文件 {item.Name} …");
            await IPFSHttpAPI.DownloadFolderAsync(item.Album, path, Log.Progress, cts.Token);
            AppConfig.SaveDownloadFolder(path);
            Log.Append($"专辑「{item.Name}」打包文件下载完成：{Path.Combine(path, item.Name + ".tar")}");
            Log.SetStatus("下载完成");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Log.Append("已取消下载打包文件。");
            Log.SetStatus("下载已取消");
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "下载打包文件失败");
            Log.Append($"下载打包文件失败：{ex.Message}");
            Log.SetStatus("下载打包文件失败");
        }
        finally
        {
            downloadCts = null;
            IsDownloading = false;
            OpenDownloadFolderCommand.NotifyCanExecuteChanged();
            IsBusy = false;
        }
    }

    /// <summary>下载整个专辑并解包为目录，顶层目录使用专辑名而不是 CID</summary>
    async Task DownloadAlbumFolderAsync(AlbumItemViewModel item)
    {
        if (IsBusy) return;//与上传、打包下载互斥

        var path = await Dialogs.PickFolderAsync($"下载专辑「{item.Name}」到…", AppConfig.DownloadFolder);
        if (string.IsNullOrEmpty(path)) return;

        var target = Path.Combine(path, item.Name);
        if (Directory.Exists(target) &&
            !await Dialogs.ConfirmAsync("下载专辑",
                $"目标目录已存在：\n{target}\n\n继续将替换该目录的全部内容，是否继续？"))
            return;

        using var cts = new CancellationTokenSource();
        downloadCts = cts;
        IsDownloading = true;
        IsBusy = true;
        try
        {
            Log.SetStatus($"正在下载专辑 {item.Name} …");
            var root = await IPFSHttpAPI.DownloadFolderToDirectoryAsync(item.Album, path, Log.Progress, cts.Token);
            AppConfig.SaveDownloadFolder(path);
            Log.Append($"专辑「{item.Name}」已下载到：{root}");
            Log.SetStatus("下载完成");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Log.Append("已取消下载专辑。");
            Log.SetStatus("下载已取消");
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "下载专辑失败");
            Log.Append($"下载专辑失败：{ex.Message}");
            Log.SetStatus("下载专辑失败");
        }
        finally
        {
            downloadCts = null;
            IsDownloading = false;
            OpenDownloadFolderCommand.NotifyCanExecuteChanged();
            IsBusy = false;
        }
    }

    /// <summary>复制专辑根目录 CID（可与网关注入 <cid>/ 组合打开）</summary>
    async Task CopyAlbumCidAsync(AlbumItemViewModel item)
    {
        await Dialogs.CopyToClipboardAsync(item.Album.Hash);
        Log.SetStatus("已复制 CID");
    }

    /// <summary>删除专辑：确认后解除 IPFS 固定并删除本地记录，数据库随后在后台发布</summary>
    async Task DeleteAlbumAsync(AlbumItemViewModel item)
    {
        //远程订阅只读，且上传/刷新期间不允许删除，避免与数据库写入交叉
        if (!IsLocalSource || IsBusy) return;
        var service = CurrentService;
        if (service == null) return;

        var confirmed = await Dialogs.ConfirmAsync("删除专辑",
            $"确定删除专辑「{item.Name}」？\n将解除该文件夹及 {item.Album.Files.Count} 个文件在 IPFS 上的固定，" +
            "并删除本地记录，操作不可撤销。");
        if (!confirmed) return;

        IsBusy = true;
        try
        {
            Log.SetStatus($"删除专辑 {item.Name} …");
            if (!await service.RemoveAsync(item.Album.Name, Log.Progress))
            {
                Log.SetStatus("删除专辑失败");
                return;
            }
            RefreshAlbums();
            Log.Append($"已删除专辑「{item.Name}」，数据库将在后台发布到 IPNS。");
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "删除专辑失败");
            Log.Append($"删除专辑失败：{ex.Message}");
            Log.SetStatus("删除专辑失败");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>远程专辑右键：缓存到本地 / 删除本地缓存；缓存执行中再点则取消</summary>
    async Task ToggleCacheAsync(AlbumItemViewModel item)
    {
        if (!item.IsRemoteAlbum) return;
        var album = item.Album;

        if (string.Equals(cachingAlbumHash, album.Hash, StringComparison.Ordinal))
        {
            cacheCts?.Cancel();
            Log.SetStatus("正在取消缓存…");
            return;
        }

        //缓存耗时较久，一次只处理一个专辑
        if (cachingAlbumHash != null)
        {
            Log.Append("正在缓存其他专辑，请稍候再试。");
            return;
        }
        if (IsBusy) return;

        if (item.CacheState == AlbumCacheState.RemoteCached)
        {
            var confirmed = await Dialogs.ConfirmAsync("解除缓存",
                $"确定解除[{item.Name}]的本地缓存？\n解除后本机将不再提供该专辑内容，其他节点可能无法从你这里获取。");
            if (!confirmed) return;

            IsBusy = true;
            try
            {
                if (await repository.UncacheAlbumAsync(album, Log.Progress))
                {
                    pinnedRoots.Remove(album.Hash);
                    pinnedStateVersion++;
                }
            }
            finally
            {
                RefreshCacheStateForAlbum(album.Hash);
                IsBusy = false;
            }
            return;
        }

        var cts = new CancellationTokenSource();
        cacheCts = cts;
        cachingAlbumHash = album.Hash;
        RefreshCacheStateForAlbum(album.Hash);
        IsBusy = true;
        try
        {
            if (await repository.CacheAlbumAsync(album, Log.Progress, cts.Token))
            {
                pinnedRoots.Add(album.Hash);
                pinnedStateVersion++;
            }
        }
        finally
        {
            if (ReferenceEquals(cacheCts, cts))
            {
                cacheCts = null;
                if (string.Equals(cachingAlbumHash, album.Hash, StringComparison.Ordinal))
                    cachingAlbumHash = null;
            }
            cts.Dispose();
            RefreshCacheStateForAlbum(album.Hash);
            IsBusy = false;
        }
    }

    #endregion

    #region 数据源与缓存同步

    partial void OnActiveSourceChanged(AlbumSource? value)
    {
        //静默替换选中项（初始化、左栏重建）不触发实际数据加载
        if (switchingSource) return;
        _ = SwitchSourceAsync(value);
    }

    AlbumCacheState ResolveCacheState(Album album, bool canModify)
    {
        if (canModify) return AlbumCacheState.Local;
        if (string.Equals(cachingAlbumHash, album.Hash, StringComparison.Ordinal))
            return AlbumCacheState.RemoteBusy;
        return pinnedRoots.Contains(album.Hash)
            ? AlbumCacheState.RemoteCached
            : AlbumCacheState.RemoteUncached;
    }

    /// <summary>按专辑根 CID 刷新当前列表中的匹配卡片，不依赖缓存开始时的卡片实例</summary>
    void RefreshCacheStateForAlbum(string albumHash)
    {
        foreach (var item in Albums)
        {
            if (item.IsRemoteAlbum &&
                string.Equals(item.Album.Hash, albumHash, StringComparison.Ordinal))
            {
                item.ApplyCacheState(ResolveCacheState(item.Album, canModify: false));
            }
        }
    }

    /// <summary>同步远程源的递归固定根 CID，并刷新当前卡片的缓存菜单</summary>
    async Task SyncPinnedRootsAsync(int version = -1)
    {
        var stateVersion = pinnedStateVersion;
        HashSet<string>? roots = null;
        try
        {
            roots = await IPFSHttpAPI.RecursivePinSetAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "读取缓存状态失败");
            Log.Append($"读取缓存状态失败：{ex.Message}");
        }

        //查询期间本地已完成 pin/unpin 变更，丢弃过期快照，避免覆盖新状态
        if (stateVersion != pinnedStateVersion) return;

        //查询失败按"全部未缓存"处理，避免误删；缓存仍可执行，失败时由服务写日志
        pinnedRoots.Clear();
        if (roots != null) pinnedRoots.UnionWith(roots);

        //切换已过期时不再回写旧列表，避免把新数据源的徽标改错
        if (version >= 0 && version != switchVersion) return;

        foreach (var item in Albums)
            item.ApplyCacheState(ResolveCacheState(item.Album, item.CanModify));
    }

    /// <summary>切换到指定数据源：本地直接读库，远程读已下载的副本</summary>
    async Task SwitchSourceAsync(AlbumSource? source)
    {
        if (source == null) return;

        //新选择立即生效：旧的异步切换结果按序号丢弃，不再阻塞用户
        var version = ++switchVersion;
        IsBusy = true;
        try
        {
            OnPropertyChanged(nameof(IsLocalSource));
            UploadCommand.NotifyCanExecuteChanged();

            if (source.IsLocal)
            {
                var library = source.Library!;
                if (!libraries.IsInitialized(library))
                {
                    Log.SetStatus($"正在加载本地库[{library.Name}]…");
                    await libraries.GetInitializedAsync(library, Log.Progress);
                    if (version != switchVersion) return;
                }
                libraries.SetActiveLibrary(library);
                lastActiveLibraryId = library.Id;
                RefreshAlbums();
                Log.SetStatus($"当前数据源：{library.Name}（{Albums.Count} 个专辑）");
                return;
            }

            var sub = source.Subscription!;
            Log.SetStatus($"切换数据源：{sub.Name}");

            //待解析或解析失败的订阅：停留在当前条目并显示状态，不切回本地库
            if (sub.Status == IpnsSubscription.StatusResolving)
            {
                ShowEmptyState($"订阅「{sub.Name}」正在解析，请稍候…");
                Log.Append($"订阅「{sub.Name}」正在解析，请稍候…");
                Log.SetStatus($"订阅「{sub.Name}」正在解析…");
                return;
            }
            if (sub.Status == IpnsSubscription.StatusResolveFailed)
            {
                ShowEmptyState(BuildResolveFailedMessage(sub));
                Log.Append($"订阅「{sub.Name}」尚未解析成功，请在设置页点“更新”重试。");
                Log.SetStatus($"订阅「{sub.Name}」解析失败");
                return;
            }

            var currentPath = sub.GetCurrentPath(subscriptions.RootDirectory);
            if (!File.Exists(currentPath))
            {
                if (sub.IsSnapshot)
                {
                    ShowEmptyState($"快照「{sub.Name}」尚未下载，请在设置页取消后重新订阅该 CID。");
                    Log.Append($"快照「{sub.Name}」尚未下载，请在设置页取消后重新订阅该 CID。");
                    Log.SetStatus($"快照「{sub.Name}」尚未下载");
                    return;
                }

                //不在切换流程里等待网络：停留在订阅条目，后台下载完成后自动加载
                ShowEmptyState($"订阅「{sub.Name}」尚未下载，正在后台获取，完成后将自动显示。");
                Log.Append($"订阅「{sub.Name}」尚未下载，正在后台获取，完成后将自动显示。");
                Log.SetStatus($"订阅「{sub.Name}」正在后台获取");
                _ = UpdateInBackgroundAsync(sub);
                return;
            }

            var dict = await subscriptions.LoadAlbumsAsync(sub);
            if (version != switchVersion) return;
            ShowAlbums(dict.Values, canModify: false);
            Log.SetStatus($"当前数据源：{sub.Name}（{Albums.Count} 个专辑）");
            await SyncPinnedRootsAsync(version);
        }
        catch (Exception ex)
        {
            if (version != switchVersion) return;
            AppLog.Error(ex, "切换数据源失败");
            Log.Append($"切换数据源失败：{ex.Message}");
            if (source?.Subscription is { } failedSub)
            {
                ShowEmptyState($"订阅「{failedSub.Name}」加载失败：{ex.Message}\n可在设置页更新重试。");
                Log.SetStatus($"订阅「{failedSub.Name}」加载失败");
            }
            else
            {
                RevertToLocal();
            }
        }
        finally
        {
            //只有最新一次切换负责结束忙碌状态
            if (version == switchVersion) IsBusy = false;
        }
    }

    /// <summary>切换时发现订阅尚未下载：后台获取，不占用切换流程</summary>
    async Task UpdateInBackgroundAsync(IpnsSubscription sub)
    {
        var (ok, _) = await subscriptions.UpdateAsync(sub, Log.Progress);
        if (ok)
            Log.Append($"订阅「{sub.Name}」已在后台下载完成，正在加载…");
    }

    /// <summary>远程数据不可用时退回当前激活的本地库</summary>
    void RevertToLocal()
    {
        var target = FindLibrarySource(libraries.ActiveLibrary) ?? Sources.FirstOrDefault();
        if (target == null) return;
        SetActiveSourceSilently(target);
        RefreshAlbums();
        Log.SetStatus("已切回本地库");
    }

    static string BuildResolveFailedMessage(IpnsSubscription sub)
    {
        var reason = string.IsNullOrWhiteSpace(sub.LastMessage) ? "未知原因" : sub.LastMessage;
        return $"订阅「{sub.Name}」解析失败：{reason}\n可在设置页点“更新”重试。";
    }

    /// <summary>清空当前专辑列表并显示指定空状态提示</summary>
    void ShowEmptyState(string message)
    {
        ShowAlbums([], canModify: false);
        EmptyMessage = message;
    }

    /// <summary>静默替换当前选中数据源：不触发异步加载，只更新绑定</summary>
    void SetActiveSourceSilently(AlbumSource? source)
    {
        var previous = switchingSource;
        switchingSource = true;
        try
        {
            //Sources 重建后先置空再赋新实例，确保 ListBox 选中项指向集合内的对象
            ActiveSource = null;
            ActiveSource = source;
        }
        finally
        {
            switchingSource = previous;
        }
    }

    #endregion

    #region 列表与封面

    /// <summary>整体刷新卡片集合（当前本地库）</summary>
    void RefreshAlbums() => ShowAlbums(CurrentService?.AlbumDict.Values ?? [], canModify: true);

    /// <summary>用给定专辑集合重建卡片，并重新触发封面懒加载</summary>
    void ShowAlbums(IEnumerable<Album> albums, bool canModify)
    {
        coverCts.Cancel();
        coverCts.Dispose();
        coverCts = new CancellationTokenSource();

        foreach (var item in allAlbumItems)
            item.Dispose();
        allAlbumItems.Clear();
        Albums.Clear();

        currentCanModify = canModify;
        defaultEmptyMessage = canModify
            ? "暂无专辑，点击「上传专辑」添加第一个专辑。"
            : "该订阅暂无专辑。";
        EmptyMessage = defaultEmptyMessage;

        var albumList = albums.OrderBy(album => album.Name).ToList();
        RebuildFilterOptions(albumList);

        foreach (var album in albumList)
        {
            var item = new AlbumItemViewModel(album, OpenAlbum, DownloadAlbumArchiveAsync,
                DownloadAlbumFolderAsync, CopyAlbumCidAsync,
                DeleteAlbumAsync, canModify, ToggleCacheAsync, EditAlbumAsync);
            item.ApplyCacheState(ResolveCacheState(album, canModify));
            allAlbumItems.Add(item);
        }

        ApplyFilters();
    }

    /// <summary>按当前搜索词、分类、年份和标签过滤全部专辑卡片</summary>
    void ApplyFilters()
    {
        if (updatingFilters || disposed) return;

        var keywords = (SearchText ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var category = SelectedCategory ?? "全部分类";
        var year = SelectedYear ?? "全部年份";
        var selectedTags = TagOptions.Where(tag => tag.IsSelected).Select(tag => tag.Name).ToList();

        UpdateFilterSummary(keywords, category, year, selectedTags);

        Albums.Clear();
        foreach (var item in allAlbumItems)
        {
            if (MatchesFilters(item.Album, keywords, category, year, selectedTags))
                Albums.Add(item);
        }

        if (allAlbumItems.Count == 0)
            EmptyMessage = defaultEmptyMessage;
        else if (Albums.Count == 0)
            EmptyMessage = "没有匹配筛选条件的专辑。";
        else
            EmptyMessage = defaultEmptyMessage;

        if (Albums.Count > 0)
        {
            coversPending = true;
            _ = LoadCoversAsync(coverCts.Token);
        }
    }

    /// <summary>更新折叠状态显示的筛选条件摘要</summary>
    void UpdateFilterSummary(string[] keywords, string category, string year, IReadOnlyList<string> selectedTags)
    {
        var parts = new List<string>();

        if (keywords.Length > 0)
            parts.Add($"搜索「{string.Join(" ", keywords)}」");
        if (!string.IsNullOrEmpty(category) && !string.Equals(category, "全部分类", StringComparison.Ordinal))
            parts.Add($"分类「{category}」");
        if (!string.IsNullOrEmpty(year) && !string.Equals(year, "全部年份", StringComparison.Ordinal))
            parts.Add($"年份「{year}」");
        foreach (var tag in selectedTags)
            parts.Add($"标签「{tag}」");

        HasActiveFilters = parts.Count > 0;
        ActiveFilterSummary = HasActiveFilters
            ? $"已启用 {parts.Count} 个条件：{string.Join("、", parts)}"
            : "未启用筛选条件";

        OnPropertyChanged(nameof(HasActiveFilters));
        OnPropertyChanged(nameof(ActiveFilterSummary));
    }

    /// <summary>根据当前专辑数据重建分类、年份与标签筛选选项，并尽量保留原选择</summary>
    void RebuildFilterOptions(IReadOnlyList<Album> albums)
    {
        updatingFilters = true;
        try
        {
            var previousCategory = SelectedCategory;
            var previousYear = SelectedYear;
            var selectedTags = TagOptions
                .Where(tag => tag.IsSelected)
                .Select(tag => tag.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            CategoryOptions.Clear();
            CategoryOptions.Add("全部分类");
            foreach (var category in albums
                         .Select(album => (album.Category ?? string.Empty).Trim())
                         .Where(category => category.Length > 0)
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .OrderBy(category => category, StringComparer.CurrentCultureIgnoreCase))
                CategoryOptions.Add(category);
            SelectedCategory = CategoryOptions.FirstOrDefault(option =>
                string.Equals(option, previousCategory, StringComparison.OrdinalIgnoreCase)) ?? "全部分类";

            YearOptions.Clear();
            YearOptions.Add("全部年份");
            foreach (var year in albums
                         .Where(album => album.Year.HasValue)
                         .Select(album => album.Year!.Value)
                         .Distinct()
                         .OrderByDescending(year => year))
                YearOptions.Add(year.ToString());
            SelectedYear = YearOptions.FirstOrDefault(option =>
                string.Equals(option, previousYear, StringComparison.Ordinal)) ?? "全部年份";

            TagOptions.Clear();
            foreach (var tag in albums
                         .SelectMany(album => album.Tags)
                         .Where(tag => !string.IsNullOrWhiteSpace(tag))
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .OrderBy(tag => tag, StringComparer.CurrentCultureIgnoreCase))
            {
                TagOptions.Add(new TagFilterOption(tag, selectedTags.Contains(tag), ApplyFilters));
            }
        }
        finally
        {
            updatingFilters = false;
        }
    }

    static bool MatchesFilters(Album album, string[] keywords, string category, string year,
        IReadOnlyList<string> selectedTags)
    {
        if (!string.IsNullOrEmpty(category) &&
            !string.Equals(category, "全部分类", StringComparison.Ordinal) &&
            !string.Equals(album.Category?.Trim(), category, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrEmpty(year) &&
            !string.Equals(year, "全部年份", StringComparison.Ordinal) &&
            !string.Equals(album.Year?.ToString(), year, StringComparison.Ordinal))
            return false;

        foreach (var tag in selectedTags)
        {
            if (!album.Tags.Any(item => string.Equals(item, tag, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        if (keywords.Length == 0) return true;

        var haystack = string.Join('\n',
            album.Name,
            album.Category ?? string.Empty,
            album.Year?.ToString() ?? string.Empty,
            album.Description ?? string.Empty,
            string.Join('\n', album.Tags),
            string.Join('\n', album.Files.Select(file => file.Name)));
        return keywords.All(keyword =>
            haystack.Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>编辑本地专辑的分类、年份、标签与简介，保存后入队后台发布</summary>
    async Task EditAlbumAsync(AlbumItemViewModel item)
    {
        if (!IsLocalSource || IsBusy) return;
        var service = CurrentService;
        if (service == null) return;

        var album = item.Album;
        try
        {
            var categories = await metadata.GetCategoriesAsync(service.SQLKit);
            var tagUsages = await metadata.GetTagUsagesAsync(service.SQLKit);
            var request = new AlbumEditRequest(
                album.Name,
                album.Category,
                album.Year,
                album.Description,
                album.Tags.ToList(),
                categories,
                tagUsages.Select(tag => tag.Name).ToList());

            var result = await Dialogs.EditAlbumAsync(request);
            if (result == null) return;

            IsBusy = true;
            Log.SetStatus($"正在保存专辑[{album.Name}]信息…");
            await metadata.UpdateAlbumMetadataAsync(service.SQLKit, album.Id,
                result.Category, result.Year, result.Description);
            await metadata.SetAlbumTagsAsync(service.SQLKit, album.Id, result.Tags);

            album.Category = result.Category;
            album.Year = result.Year;
            album.Description = result.Description;
            album.Tags = result.Tags.ToList();
            service.RequestPublish();
            RefreshAlbums();
            Log.Append($"已保存专辑[{album.Name}]信息，数据库已加入后台发布队列。");
            Log.SetStatus("专辑信息已保存");
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, $"编辑专辑[{album.Name}]信息失败");
            Log.Append($"编辑专辑信息失败：{ex.Message}");
            Log.SetStatus("编辑专辑信息失败");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>限流加载封面，避免同时向 IPFS 发起大量请求</summary>
    async Task LoadCoversAsync(CancellationToken token)
    {
        //节点未就绪时先保留占位，等状态变为就绪后由 OnNodeStatusChanged 补加载
        if (!nodeStatus.IsReady)
        {
            coversPending = true;
            return;
        }
        coversPending = false;

        using var gate = new SemaphoreSlim(3);
        var tasks = Albums.Select(async item =>
        {
            try
            {
                await gate.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                await item.LoadCoverAsync(token);
            }
            catch (OperationCanceledException)
            {
                //列表已刷新，丢弃本次加载
            }
            catch (Exception ex)
            {
                //节点未就绪或被停止时请求失败属于预期情况，不写错误日志
                if (nodeStatus.IsReady) AppLog.Error(ex, $"加载专辑封面失败 [{item.Name}]");
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks);
    }

    /// <summary>节点就绪后补加载此前因节点未启动而推迟的封面</summary>
    void OnNodeStatusChanged(object? sender, EventArgs e)
    {
        if (!nodeStatus.IsReady) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (disposed || !coversPending) return;
            _ = LoadCoversAsync(coverCts.Token);
        });
    }

    #endregion

    #region 订阅同步

    /// <summary>订阅增删后重建左栏并使选中项保持有效</summary>
    void OnSubscriptionsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildSources();

    /// <summary>本地库增删改后重建左栏；激活库变化时自动切换过去</summary>
    void OnLibrariesChanged(object? sender, EventArgs e) => RebuildSources();

    void RebuildSources()
    {
        SyncSubscriptionWatchers();

        var previous = ActiveSource;
        var activeChanged = !string.Equals(lastActiveLibraryId, libraries.ActiveLibrary.Id, StringComparison.Ordinal);
        lastActiveLibraryId = libraries.ActiveLibrary.Id;

        Sources.Clear();
        foreach (var library in libraries.Libraries.OrderBy(lib => lib.CreatedAt, StringComparer.Ordinal))
            Sources.Add(new AlbumSource(library.Name, library, null));
        foreach (var sub in subscriptions.Subscriptions)
            Sources.Add(new AlbumSource(sub.Name, null, sub));

        AlbumSource? target = null;
        if (!activeChanged && previous != null)
        {
            if (previous.Library != null)
                target = Sources.FirstOrDefault(s => s.Library != null &&
                    string.Equals(s.Library.Id, previous.Library.Id, StringComparison.Ordinal));
            else if (previous.Subscription != null)
                target = Sources.FirstOrDefault(s => s.Subscription != null &&
                    IsSameSource(s.Subscription, previous.Subscription));
        }
        if (activeChanged)
            target = FindLibrarySource(libraries.ActiveLibrary) ?? target;
        target ??= FindLibrarySource(libraries.ActiveLibrary) ?? Sources.FirstOrDefault();
        if (target == null)
        {
            SetActiveSourceSilently(null);
            return;
        }

        //构造期或同一数据源（仅显示名变化）时静默替换选中项，避免重新加载专辑列表
        if (previous == null || (!activeChanged && IsSameIdentity(previous, target)))
        {
            SetActiveSourceSilently(target);
            return;
        }

        //数据源被删除或激活库变化：正常触发切换
        ActiveSource = target;
    }

    /// <summary>找到某个本地库对应的左栏条目</summary>
    AlbumSource? FindLibrarySource(LocalLibrary library) =>
        Sources.FirstOrDefault(s => s.Library != null && string.Equals(s.Library.Id, library.Id, StringComparison.Ordinal));

    /// <summary>两个数据源是否指向同一本地库或同一订阅</summary>
    static bool IsSameIdentity(AlbumSource? a, AlbumSource b)
    {
        if (a == null) return false;
        if (a.Library != null && b.Library != null)
            return string.Equals(a.Library.Id, b.Library.Id, StringComparison.Ordinal);
        if (a.Subscription != null && b.Subscription != null)
            return IsSameSource(a.Subscription, b.Subscription);
        return false;
    }

    /// <summary>同类型且标识相同即视为同一订阅（IPNS 与 CID 可能使用相同字符串）</summary>
    static bool IsSameSource(IpnsSubscription a, IpnsSubscription b) =>
        a.Kind == b.Kind && string.Equals(a.IpnsId, b.IpnsId, StringComparison.OrdinalIgnoreCase);

    /// <summary>让 PropertyChanged 监听与订阅集合保持一致</summary>
    void SyncSubscriptionWatchers()
    {
        foreach (var tracked in trackedSubscriptions.Where(s => !subscriptions.Subscriptions.Contains(s)).ToList())
        {
            tracked.PropertyChanged -= OnSubscriptionPropertyChanged;
            trackedSubscriptions.Remove(tracked);
        }

        foreach (var sub in subscriptions.Subscriptions)
        {
            if (trackedSubscriptions.Add(sub))
                sub.PropertyChanged += OnSubscriptionPropertyChanged;
        }
    }

    /// <summary>订阅显示名、作者或解析状态变化时同步左栏与当前空状态</summary>
    void OnSubscriptionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IpnsSubscription.Name) or nameof(IpnsSubscription.AuthorName))
        {
            Dispatcher.UIThread.Post(RebuildSources);
            return;
        }

        if ((e.PropertyName is nameof(IpnsSubscription.Status) or nameof(IpnsSubscription.LastMessage))
            && sender is IpnsSubscription sub)
        {
            Dispatcher.UIThread.Post(() => OnSubscriptionStatusChanged(sub));
        }
    }

    void OnSubscriptionStatusChanged(IpnsSubscription sub)
    {
        if (disposed) return;
        if (ActiveSource?.Subscription is not { } active || !IsSameSource(active, sub)) return;

        if (sub.Status == IpnsSubscription.StatusResolving)
        {
            ShowEmptyState($"订阅「{sub.Name}」正在解析，请稍候…");
            Log.SetStatus($"订阅「{sub.Name}」正在解析…");
        }
        else if (sub.Status == IpnsSubscription.StatusResolveFailed)
        {
            ShowEmptyState(BuildResolveFailedMessage(sub));
            Log.SetStatus($"订阅「{sub.Name}」解析失败");
        }
    }

    /// <summary>订阅更新/回滚后：正在显示该订阅时重载列表</summary>
    void OnSubscriptionVersionChanged(object? sender, IpnsSubscription sub)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (disposed) return;
            if (ActiveSource?.Subscription is not { } active || !IsSameSource(active, sub)) return;
            _ = ReloadRemoteAsync(sub);
        });
    }

    async Task ReloadRemoteAsync(IpnsSubscription sub)
    {
        var version = switchVersion;
        try
        {
            var dict = await subscriptions.LoadAlbumsAsync(sub);
            //期间用户已切换数据源：放弃本次回写
            if (version != switchVersion) return;
            if (ActiveSource?.Subscription is not { } active || !IsSameSource(active, sub)) return;

            ShowAlbums(dict.Values, canModify: false);
            await SyncPinnedRootsAsync(version);
            Log.Append($"已重新加载订阅「{sub.Name}」，共 {Albums.Count} 个专辑。");
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "重新加载订阅失败");
            Log.Append($"重新加载订阅失败：{ex.Message}");
        }
    }

    #endregion

    #region 本地库管理

    /// <summary>新建本地库（首页顶栏按钮与左栏右键共用）</summary>
    [RelayCommand]
    async Task CreateLibraryAsync()
    {
        if (IsBusy) return;

        if (libraries.Libraries.Count >= LibraryService.SoftLibraryLimit &&
            !await Dialogs.ConfirmAsync("本地库数量提示",
                $"已有 {libraries.Libraries.Count} 个本地库，继续增加会让左栏过长且占用更多磁盘空间。\n是否仍然继续？"))
            return;

        var keys = await LoadPublishKeyNamesAsync();
        var result = await Dialogs.EditLibraryAsync(
            "新建本地库",
            string.Empty,
            keys.Count > 0 ? keys[0] : AppConfig.DefaultPublishKeyName,
            keys,
            name => LibraryService.ValidateName(name));
        if (result == null) return;

        IsBusy = true;
        try
        {
            var (library, error) = await libraries.CreateAsync(result.Name, result.PublishKeyName, Log.Progress);
            if (library == null)
            {
                Log.Append($"新建本地库失败：{error}");
                return;
            }
            Log.Append($"已新建本地库[{library.Name}]，发布目标 IPNS[{library.PublishKeyName}]。");
            RebuildSources();
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>重命名左栏右键选中的本地库（只改显示名与 manifest 名称）</summary>
    [RelayCommand]
    async Task RenameLibraryAsync()
    {
        if (MenuSource?.Library is not { } library || IsBusy) return;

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
        RebuildSources();
        Log.Append($"本地库已重命名为[{library.Name}]，下次发布时写入新的名称。");
    }

    /// <summary>删除左栏右键选中的本地库（至少保留一个）</summary>
    [RelayCommand]
    async Task DeleteLibraryAsync()
    {
        if (MenuSource?.Library is not { } library || IsBusy) return;

        if (libraries.Libraries.Count <= 1)
        {
            Log.Append("至少保留一个本地库，无法删除。");
            return;
        }

        var albumCount = await libraries.GetAlbumCountAsync(library);
        var confirmed = await Dialogs.ConfirmAsync("删除本地库",
            $"确定删除本地库「{library.Name}」？\n" +
            $"库内 {albumCount} 个专辑的本地记录与数据库文件将被删除，操作不可撤销。\n" +
            "将解除该库发布目录的固定；已发布内容在其他节点上仍可访问，但本机不再为其提供内容。");
        if (!confirmed) return;

        IsBusy = true;
        try
        {
            var (ok, message) = await libraries.DeleteAsync(library, Log.Progress);
            Log.Append(message);
            if (!ok) return;
            RebuildSources();
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>复制本地库分享文本（IPNS 地址与最近发布 CID）</summary>
    [RelayCommand]
    async Task CopyLibraryShareTextAsync()
    {
        if (MenuSource?.Library is not { } library) return;
        if (!IsNodeReady)
        {
            Log.Append("节点未就绪，请等待节点启动完成后再复制分享文本。");
            return;
        }

        string? keyId = null;
        try
        {
            var keys = await IPFSHttpAPI.GetIPNSAsync();
            keyId = keys.FirstOrDefault(item =>
                string.Equals(item.Name, library.PublishKeyName, StringComparison.OrdinalIgnoreCase))?.Id;
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "读取 IPNS 密钥失败");
        }

        if (string.IsNullOrWhiteSpace(keyId))
        {
            Log.Append($"读取 IPNS[{library.PublishKeyName}]失败，无法生成分享文本。");
            return;
        }

        var text = $"本地库：{library.Name}";
        if (!string.IsNullOrWhiteSpace(AppConfig.AuthorName))
            text += $"\n作者：{AppConfig.AuthorName}";
        text += $"\nIPNS：/ipns/{keyId}";
        if (!string.IsNullOrWhiteSpace(library.LastPublishedCid))
            text += $"\n最近发布 CID：{library.LastPublishedCid}";
        await Dialogs.CopyToClipboardAsync(text);
        Log.SetStatus("已复制本地库分享文本");
    }

    /// <summary>在资源管理器中打开本地库目录</summary>
    [RelayCommand]
    void OpenLibraryFolder()
    {
        var path = MenuSource?.Library?.DirectoryPath;
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            Directory.CreateDirectory(path);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{path}\"")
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

    /// <summary>在资源管理器中打开上次下载目录</summary>
    [RelayCommand(CanExecute = nameof(CanOpenDownloadFolder))]
    void OpenDownloadFolder()
    {
        var path = AppConfig.DownloadFolder;
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            Directory.CreateDirectory(path);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{path}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppLog.Error(ex, "打开下载目录失败");
            Log.Append($"打开目录失败：{ex.Message}");
        }
    }

    bool CanOpenDownloadFolder() => !string.IsNullOrWhiteSpace(AppConfig.DownloadFolder);

    /// <summary>切换某库的发布密钥，并询问是否立即发布（默认立即发布）</summary>
    public async Task ChangePublishKeyAsync(LocalLibrary library, string keyName)
    {
        if (!IsNodeReady)
        {
            Log.Append("节点未就绪，请等待节点启动完成后再修改发布密钥。");
            return;
        }

        var error = await libraries.SetPublishKeyAsync(library, keyName);
        if (error != null)
        {
            Log.Append(error);
            return;
        }

        Log.Append($"本地库[{library.Name}]的发布目标已改为 IPNS[{library.PublishKeyName}]。");
        if (!await Dialogs.ConfirmAsync("发布到 IPNS",
                $"是否立即把本地库[{library.Name}]的数据库发布到 IPNS[{library.PublishKeyName}]？"))
            return;

        await PublishLibraryAsync(library);
    }

    /// <summary>读取节点上的 IPNS 密钥名（右键发布子菜单与新库对话框使用）</summary>
    public async Task<IReadOnlyList<string>> LoadPublishKeyNamesAsync()
    {
        //节点启动中或已停止时不发请求，避免日志出现连接拒绝
        if (!IsNodeReady) return [];
        try
        {
            var keys = await IPFSHttpAPI.GetIPNSAsync();
            return keys.Select(item => item.Name)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            if (IsNodeReady) AppLog.Error(ex, "读取 IPNS 密钥失败");
            Log.Append($"读取 IPNS 密钥失败：{ex.Message}");
            return [];
        }
    }

    /// <summary>把指定库的数据库加入后台发布队列并立即返回</summary>
    public async Task PublishLibraryAsync(LocalLibrary library)
    {
        try
        {
            if (!libraries.IsInitialized(library))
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

    #endregion

    #region 生命周期

    public override void Dispose()
    {
        if (disposed) return;
        base.Dispose();

        subscriptions.Subscriptions.CollectionChanged -= OnSubscriptionsChanged;
        subscriptions.Updated -= OnSubscriptionVersionChanged;
        subscriptions.Restored -= OnSubscriptionVersionChanged;
        libraries.LibrariesChanged -= OnLibrariesChanged;
        nodeStatus.StateChanged -= OnNodeStatusChanged;
        uploadQueue.StateChanged -= OnUploadQueueStateChanged;
        uploadQueue.Completed -= OnUploadCompleted;

        foreach (var tracked in trackedSubscriptions)
            tracked.PropertyChanged -= OnSubscriptionPropertyChanged;
        trackedSubscriptions.Clear();

        cacheCts?.Cancel();
        coverCts.Cancel();
        coverCts.Dispose();
        foreach (var item in allAlbumItems)
            item.Dispose();
        allAlbumItems.Clear();
        Albums.Clear();
    }

    #endregion
}

/// <summary>首页标签筛选选项，勾选状态变化时通知首页重新过滤</summary>
public partial class TagFilterOption : ObservableObject
{
    readonly Action? onChanged;

    public string Name { get; }

    [ObservableProperty]
    private bool isSelected;

    public TagFilterOption(string name, bool selected, Action? onChanged)
    {
        Name = name;
        this.onChanged = onChanged;
        isSelected = selected;
    }

    partial void OnIsSelectedChanged(bool value) => onChanged?.Invoke();
}
