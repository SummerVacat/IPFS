using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IPFSMediaLibrary.Node;
using IPFSMediaLibrary.Services;

namespace IPFSMediaLibrary.ViewModels;

/// <summary>节点模式下拉项</summary>
public sealed record NodeModeOption(IpfsNodeMode Mode, string Text);

/// <summary>节点页 IPNS 续期行：绑定本地库、密钥与最近发布时间</summary>
public sealed record IpnsRenewItem(
    LocalLibrary Library,
    string LibraryName,
    string KeyName,
    string LastPublishedText,
    bool NeedsRenew);

/// <summary>节点页 IPNS 密钥行：名称、IPNS ID、绑定库与可删除性</summary>
public sealed record NodeIpnsKeyItem(
    string Name,
    string Id,
    string BoundText,
    bool CanDelete,
    string? BlockedReason,
    bool IsSelf);

/// <summary>
/// 节点维护页：节点状态、节点程序、启动与运行、仓库、容量、IPNS 续期、
/// 仓库维护与分享连通性。只通过 <see cref="IPFSNodeService"/> 操作进程与文件。
/// </summary>
public partial class NodeViewModel : PageViewModelBase
{
    /// <summary>IPNS 最近发布超过该时长给出续期提醒（48 小时有效期，提前 8 小时提醒）</summary>
    static readonly TimeSpan IpnsRenewHint = TimeSpan.FromHours(40);

    /// <summary>连通性查询超时</summary>
    static readonly TimeSpan ShareStatusTimeout = TimeSpan.FromSeconds(5);

    readonly IPFSNodeService node;
    readonly LibraryService libraries;
    readonly RepositoryService repository;
    readonly SubscriptionService subscriptions;
    readonly NodeBackupService keyBackup;
    readonly DispatcherTimer uptimeTimer;

    bool loadingSettings;

    /// <summary>页面已完成初始化；节点状态变化后据此决定是否自动刷新</summary>
    bool initialized;

    #region 构造与生命周期

    public NodeViewModel(PageContext context, ServiceHub hub) : base(context)
    {
        node = hub.Get<IPFSNodeService>(this);
        libraries = hub.Get<LibraryService>(this);
        repository = hub.Get<RepositoryService>(this);
        subscriptions = hub.Get<SubscriptionService>(this);
        keyBackup = hub.Get<NodeBackupService>(this);

        uptimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        uptimeTimer.Tick += (_, _) => RefreshUptime();

        node.StateChanged += OnNodeStateChanged;
        node.KeysChanged += OnKeysChanged;
        libraries.LibrariesChanged += OnLibrariesChanged;

        LoadSettings();
    }

    public override async Task InitializeAsync()
    {
        await RefreshExecutableAsync();
        await CheckRepositoryAsync();
        await RefreshStateAsync();
        await RefreshCapacityAsync();
        await RefreshNodeIpnsKeysAsync();
        RefreshIpnsItems();
        RefreshUptime();
        RefreshKeyBackupStatus();

        if (!string.IsNullOrWhiteSpace(node.StartupWarning))
            NodeMessage = node.StartupWarning!;

        //节点就绪时立即读取分享与连通信息；未就绪则等待状态变化后自动刷新
        initialized = true;
        if (node.IsReady)
            await RefreshShareStatusAsync();
        else
            ShareStatusMessage = "节点尚未就绪，启动完成后会自动刷新分享与连通信息。";
    }

    public override void Dispose()
    {
        if (disposed) return;
        node.StateChanged -= OnNodeStateChanged;
        node.KeysChanged -= OnKeysChanged;
        libraries.LibrariesChanged -= OnLibrariesChanged;
        uptimeTimer.Stop();
        base.Dispose();
    }

    void OnNodeStateChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _ = RefreshStateAsync();
            RaiseCommandStates();
            //节点就绪后自动加载分享与连通信息，无需手动刷新
            if (initialized && node.IsReady && !IsRefreshingStatus)
                _ = RefreshShareStatusAsync();
            //只有内置节点可管理密钥，其余状态清空列表并更新提示
            if (node.State == IpfsNodeState.RunningManaged)
                _ = RefreshNodeIpnsKeysAsync();
            else
                ClearNodeIpnsKeys();
        });
    }

    void OnKeysChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() => _ = RefreshNodeIpnsKeysAsync());

    void OnLibrariesChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            RefreshIpnsItems();
            //改绑/删库会影响密钥可删除性
            if (node.State == IpfsNodeState.RunningManaged)
                _ = RefreshNodeIpnsKeysAsync();
        });

    protected override void OnBusyChanged(bool isBusy) => RaiseCommandStates();

    #endregion

    #region 节点状态

    [ObservableProperty]
    private string nodeStateText = "未检测";

    [ObservableProperty]
    private string nodeStateDetail = string.Empty;

    [ObservableProperty]
    private string nodeVersionText = "—";

    [ObservableProperty]
    private string nodePeerIdText = "—";

    [ObservableProperty]
    private string apiAddressText = AppConfig.DefaultApiBaseUrl;

    [ObservableProperty]
    private string gatewayAddressText = AppConfig.DefaultGatewayBaseUrl;

    [ObservableProperty]
    private string endpointSourceText = AppConfig.EndpointSourceSettings;

    [ObservableProperty]
    private string nodeMessage = string.Empty;

    [ObservableProperty]
    private string configMessage = string.Empty;

    /// <summary>顶部醒目提示：未找到 exe、仓库为空/不可用等需要用户处理的问题</summary>
    [ObservableProperty]
    private bool showNodeBanner;

    [ObservableProperty]
    private string nodeBannerText = string.Empty;

    /// <summary>当前是否为外部节点模式（API/网关只能只读展示）</summary>
    public bool IsExternalMode => node.Settings.ModeKind == IpfsNodeMode.External;

    /// <summary>当前是否为内置节点模式</summary>
    public bool IsManagedMode => node.Settings.ModeKind == IpfsNodeMode.Managed;

    async Task RefreshStateAsync()
    {
        try
        {
            NodeStateText = ToStateText(node.State);
            RefreshUptime();

            ApiAddressText = AppConfig.EffectiveApiBaseUrl;
            GatewayAddressText = AppConfig.EffectiveGatewayBaseUrl;
            EndpointSourceText = AppConfig.EndpointSource;

            if (!string.IsNullOrWhiteSpace(node.LastError)) NodeMessage = node.LastError!;

            if (node.State is IpfsNodeState.RunningManaged or IpfsNodeState.RunningExternal)
            {
                NodeVersionText = await IPFSHttpAPI.GetVersionAsync() ?? "未知";
                try
                {
                    NodePeerIdText = (await IPFSHttpAPI.GetNodeIdAsync())?.Id ?? "—";
                }
                catch (Exception e)
                {
                    AppLog.Error(e, "读取节点 ID 失败");
                    NodePeerIdText = "—";
                }
            }
            else
            {
                NodeVersionText = "—";
                NodePeerIdText = "—";
            }
        }
        catch (Exception e)
        {
            AppLog.Error(e, "刷新节点状态失败");
        }

        OnPropertyChanged(nameof(CanManageKeys));
        OnPropertyChanged(nameof(KeyManageHint));
        OnPropertyChanged(nameof(ShowNodeKeyList));
        RefreshNodeBanner();
        RaiseCommandStates();
    }

    /// <summary>按当前节点与仓库状态生成顶部醒目提示，指导用户下一步操作</summary>
    void RefreshNodeBanner()
    {
        if (node.State is IpfsNodeState.RunningManaged or IpfsNodeState.RunningExternal or IpfsNodeState.Starting)
        {
            ShowNodeBanner = false;
            return;
        }

        if (node.ResolveExecutablePath() == null)
        {
            ShowNodeBanner = true;
            NodeBannerText = "未找到 ipfs.exe：请将 ipfs.exe 放到 程序目录\\Node 下，或在下方「节点程序」卡片中点击「浏览…」指定路径。";
            return;
        }

        if (repositoryUsable)
        {
            ShowNodeBanner = false;
            return;
        }

        ShowNodeBanner = true;
        NodeBannerText = repositoryState switch
        {
            RepositoryState.Missing or RepositoryState.Empty =>
                "未找到可用的 IPFS 仓库（目录不存在或为空）。请在下方「仓库」卡片中点击「在此新建仓库」；如果已有仓库，请点击「浏览…」选择文件夹后使用「使用此仓库并启动」。",
            RepositoryState.Locked =>
                "仓库可能正被其他节点占用。请先关闭其他 IPFS 程序，然后点击下方「重新检查」；确认无占用后可点击「使用此仓库并启动」重试。",
            RepositoryState.NeedsMigration =>
                "仓库版本与当前 ipfs.exe 不匹配，程序不会自动迁移。请更换对应版本的 ipfs.exe，或在下方选择其他仓库。",
            RepositoryState.Unwritable =>
                "仓库目录不可写。请在下方「仓库」卡片中点击「浏览…」选择本地可写目录。",
            RepositoryState.ExternalInUse =>
                "仓库正被其他节点使用，本程序不会修改它。请关闭占用程序，或在下方选择其他仓库。",
            _ =>
                "当前仓库不可用。请在下方「仓库」卡片中重新检查、选择现有仓库或新建仓库。"
        };
    }

    void RefreshUptime()
    {
        var details = new List<string>();
        if (node.ManagedProcessId is int pid) details.Add($"PID {pid}");
        if (node.StartedAt is { } started && node.State == IpfsNodeState.RunningManaged)
            details.Add("已运行 " + FormatDuration(DateTimeOffset.Now - started));
        if (details.Count == 0 && node.State == IpfsNodeState.RunningExternal)
            details.Add("外部节点，本程序不控制其进程");
        NodeStateDetail = string.Join("  ·  ", details);
    }

    static string ToStateText(IpfsNodeState state) => state switch
    {
        IpfsNodeState.ExecutableMissing => "未找到节点程序",
        IpfsNodeState.Stopped => "已停止",
        IpfsNodeState.Starting => "启动中…",
        IpfsNodeState.RunningManaged => "运行中（内置）",
        IpfsNodeState.RunningExternal => "运行中（外部）",
        IpfsNodeState.Stopping => "停止中…",
        IpfsNodeState.Failed => "异常",
        _ => "未知"
    };

    static string FormatDuration(TimeSpan span)
        => span.TotalHours >= 1
            ? $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";

    [RelayCommand(CanExecute = nameof(CanStart))]
    async Task StartAsync()
    {
        IsBusy = true;
        try
        {
            NodeMessage = await node.StartAsync() ?? "节点已启动。";
        }
        finally
        {
            IsBusy = false;
        }
        await RefreshAfterOperationAsync();
    }

    bool CanStart() => !IsBusy &&
                       node.State is IpfsNodeState.Stopped or IpfsNodeState.Failed or IpfsNodeState.ExecutableMissing &&
                       node.ResolveExecutablePath() != null;

    [RelayCommand(CanExecute = nameof(CanStop))]
    async Task StopAsync()
    {
        IsBusy = true;
        try
        {
            NodeMessage = await node.StopAsync() ?? "节点已停止。";
        }
        finally
        {
            IsBusy = false;
        }
        await RefreshAfterOperationAsync();
    }

    bool CanStop() => !IsBusy &&
                      (node.State is IpfsNodeState.RunningManaged or IpfsNodeState.Starting ||
                       node.IsAutoRestartPending);

    [RelayCommand(CanExecute = nameof(CanRestart))]
    async Task RestartAsync()
    {
        IsBusy = true;
        try
        {
            NodeMessage = await node.RestartAsync() ?? "节点已重启。";
        }
        finally
        {
            IsBusy = false;
        }
        await RefreshAfterOperationAsync();
    }

    bool CanRestart() => CanStop();

    /// <summary>重新探测外部节点与当前状态</summary>
    [RelayCommand]
    async Task RecheckNodeStateAsync()
    {
        IsBusy = true;
        try
        {
            var external = await node.DetectExternalAsync();
            if (external is { IsManagedByThisApp: false })
                NodeMessage = string.IsNullOrWhiteSpace(external.PeerId)
                    ? "检测到外部 IPFS 进程。"
                    : $"检测到外部 IPFS 节点（PeerID {external.PeerId}），本程序不会停止它。";
            else if (external == null)
            {
                node.MarkStoppedIfIdle();
                NodeMessage = "未检测到外部节点。";
            }
        }
        finally
        {
            IsBusy = false;
        }
        await RefreshStateAsync();
    }

    async Task RefreshAfterOperationAsync()
    {
        try
        {
            await RefreshStateAsync();
            if (node.State is IpfsNodeState.Stopped or IpfsNodeState.RunningManaged)
                await CheckRepositoryAsync();
            await RefreshCapacityAsync();
            RefreshIpnsItems();
        }
        catch (Exception e)
        {
            AppLog.Error(e, "刷新节点页状态失败");
        }
    }

    #endregion

    #region 节点程序

    [ObservableProperty]
    private string executablePathText = "未找到";

    [ObservableProperty]
    private string executableVersionText = string.Empty;

    [RelayCommand]
    async Task RefreshExecutableAsync()
    {
        var path = node.ResolveExecutablePath();
        ExecutablePathText = path ?? "未找到（请放到 程序目录\\Node\\ipfs.exe）";
        ExecutableVersionText = path == null ? string.Empty : await node.GetExecutableVersionAsync() ?? "无法读取版本";
        RaiseCommandStates();
    }

    [RelayCommand]
    async Task BrowseExecutableAsync()
    {
        //起点优先用当前程序路径；未找到时定位到程序目录\Node\ipfs.exe
        var suggested = node.ResolveExecutablePath()
                        ?? Path.Combine(IPFSNodeService.NodeDirectory, "ipfs.exe");
        var file = await Dialogs.PickFileAsync("选择 ipfs.exe", "可执行文件", ["*.exe"], suggested);
        if (string.IsNullOrWhiteSpace(file)) return;

        var settings = node.Settings.Clone();
        settings.ExecutablePath = file;
        var error = node.SaveSettings(settings);
        if (error != null)
        {
            NodeMessage = error;
            return;
        }
        await RefreshExecutableAsync();
        NodeMessage = "已更新节点程序路径。";
    }

    [RelayCommand]
    void OpenProgramFolder()
    {
        try
        {
            Directory.CreateDirectory(IPFSNodeService.NodeDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{IPFSNodeService.NodeDirectory}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception e)
        {
            AppLog.Error(e, "打开程序目录失败");
            NodeMessage = $"打开程序目录失败：{e.Message}";
        }
    }

    /// <summary>打开节点日志：包含 daemon 输出、启动/就绪/退出与自动重启记录</summary>
    [RelayCommand]
    void OpenNodeLog()
    {
        try
        {
            var path = IPFSNodeService.NodeLogFilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path)) File.WriteAllText(path, string.Empty);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            AppLog.Error(e, "打开节点日志失败");
            NodeMessage = $"打开节点日志失败：{e.Message}";
        }
    }

    #endregion

    #region 启动与运行

    public ObservableCollection<NodeModeOption> NodeModeOptions { get; } =
    [
        new(IpfsNodeMode.Auto, "Auto（外部优先）"),
        new(IpfsNodeMode.External, "External（只用外部节点）"),
        new(IpfsNodeMode.Managed, "Managed（只用内置节点）")
    ];

    [ObservableProperty]
    private NodeModeOption? selectedModeOption;

    [ObservableProperty]
    private bool autoStart;

    [ObservableProperty]
    private bool stopOnExit;

    /// <summary>启动 daemon 时追加 --enable-gc</summary>
    [ObservableProperty]
    private bool enableGc = true;

    [ObservableProperty]
    private bool startWithWindows;

    [ObservableProperty]
    private bool startMinimizedToTray;

    [ObservableProperty]
    private bool closeToTray;

    [ObservableProperty]
    private string settingsMessage = string.Empty;

    [ObservableProperty]
    private string autoStartStateText = string.Empty;

    void LoadSettings()
    {
        loadingSettings = true;
        var settings = node.Settings;
        SelectedModeOption = NodeModeOptions.FirstOrDefault(option => option.Mode == settings.ModeKind)
                             ?? NodeModeOptions[0];
        AutoStart = settings.AutoStart;
        StopOnExit = settings.StopOnExit;
        EnableGc = settings.EnableGc;
        StartWithWindows = settings.StartWithWindows;
        StartMinimizedToTray = settings.StartMinimizedToTray;
        CloseToTray = settings.CloseToTray;
        RepositoryPathInput = node.ResolveRepositoryPath();
        NodeConfigPathText = IPFSNodeService.SettingsFilePath;
        loadingSettings = false;

        AutoStartStateText = AutoStartService.IsEnabled() ? "已启用" : "未启用";
        OnPropertyChanged(nameof(IsExternalMode));
        OnPropertyChanged(nameof(IsManagedMode));
    }

    void SaveNodeSettings()
    {
        if (loadingSettings) return;

        var settings = node.Settings.Clone();
        settings.Mode = NodeSettings.ToModeText(SelectedModeOption?.Mode ?? IpfsNodeMode.Auto);
        settings.AutoStart = AutoStart;
        settings.StopOnExit = StopOnExit;
        settings.EnableGc = EnableGc;
        settings.StartMinimizedToTray = StartMinimizedToTray;
        settings.CloseToTray = CloseToTray;
        settings.StartWithWindows = StartWithWindows;

        var error = node.SaveSettings(settings);
        SettingsMessage = error ?? "节点设置已保存，模式切换在下次启动时生效。";
        OnPropertyChanged(nameof(IsExternalMode));
        OnPropertyChanged(nameof(IsManagedMode));
        RaiseCommandStates();
    }

    partial void OnSelectedModeOptionChanged(NodeModeOption? value) => SaveNodeSettings();

    partial void OnAutoStartChanged(bool value) => SaveNodeSettings();

    partial void OnStopOnExitChanged(bool value) => SaveNodeSettings();

    partial void OnEnableGcChanged(bool value) => SaveNodeSettings();

    partial void OnStartMinimizedToTrayChanged(bool value) => SaveNodeSettings();

    partial void OnCloseToTrayChanged(bool value) => SaveNodeSettings();

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (loadingSettings) return;
        SaveNodeSettings();
        var error = AutoStartService.Apply(value);
        AutoStartStateText = AutoStartService.IsEnabled() ? "已启用" : "未启用";
        if (error != null) SettingsMessage = error;
    }

    #endregion

    #region 仓库

    [ObservableProperty]
    private string repositoryPathInput = string.Empty;

    [ObservableProperty]
    private string nodeConfigPathText = string.Empty;

    [ObservableProperty]
    private string repositoryStateText = "尚未检查";

    [ObservableProperty]
    private string repositoryDetailText = string.Empty;

    [ObservableProperty]
    private string repositoryPeerIdText = "—";

    [ObservableProperty]
    private string repositoryWarningText = string.Empty;

    [ObservableProperty]
    private bool hasRepositoryWarning;

    bool repositoryUsable;
    bool repositoryEmpty;
    RepositoryState repositoryState = RepositoryState.Missing;

    [RelayCommand]
    async Task RecheckRepositoryAsync() => await CheckRepositoryAsync();

    async Task CheckRepositoryAsync()
    {
        if (node.State is IpfsNodeState.RunningManaged or IpfsNodeState.Starting)
        {
            repositoryUsable = true;
            repositoryEmpty = false;
            repositoryState = RepositoryState.Usable;
            RepositoryStateText = node.State == IpfsNodeState.Starting
                ? "仓库检查已跳过：节点正在启动"
                : "可使用现有仓库（节点运行中，已跳过离线检查）";
            RepositoryDetailText = node.ResolveRepositoryPath();
            RepositoryPeerIdText = "—";
            HasRepositoryWarning = false;
            RefreshNodeBanner();
            RaiseCommandStates();
            return;
        }

        RepositoryStateText = "检查中…";
        RaiseCommandStates();

        var result = await node.InspectRepositoryAsync(RepositoryPathInput);
        repositoryState = result.State;
        repositoryUsable = result.State == RepositoryState.Usable;
        repositoryEmpty = result.State is RepositoryState.Missing or RepositoryState.Empty;

        RepositoryStateText = result.State switch
        {
            RepositoryState.Missing => "需要新建仓库（目录不存在）",
            RepositoryState.Empty => "需要新建仓库（目录为空）",
            RepositoryState.Usable => "可使用现有仓库",
            RepositoryState.Locked => "仓库被占用或上次异常退出",
            RepositoryState.NeedsMigration => "仓库版本不兼容",
            RepositoryState.Invalid => "不是有效的 IPFS 仓库",
            RepositoryState.ExternalInUse => "仓库正被其他节点使用",
            RepositoryState.Unwritable => "目录不可写",
            _ => "未知状态"
        };
        RepositoryDetailText = result.Message;
        RepositoryPeerIdText = string.IsNullOrWhiteSpace(result.PeerId) ? "—" : result.PeerId!;
        HasRepositoryWarning = !string.IsNullOrWhiteSpace(result.Warning);
        RepositoryWarningText = result.Warning ?? string.Empty;

        if (repositoryUsable) await RefreshCapacityAsync();
        RefreshNodeBanner();
        RaiseCommandStates();
    }

    [RelayCommand]
    async Task BrowseRepositoryAsync()
    {
        var folder = await Dialogs.PickFolderAsync("选择 IPFS 仓库文件夹", RepositoryPathInput);
        if (string.IsNullOrWhiteSpace(folder)) return;
        RepositoryPathInput = folder;
        NodeMessage = "已选择路径，尚未采用；请确认检查结果后点击「使用此仓库并启动」。";
        await CheckRepositoryAsync();
    }

    [RelayCommand(CanExecute = nameof(CanUseRepository))]
    async Task UseRepositoryAsync()
    {
        var result = await node.InspectRepositoryAsync(RepositoryPathInput);
        if (result.State is RepositoryState.Missing or RepositoryState.Empty)
        {
            NodeMessage = "该目录为空或不存在，请使用「在此新建仓库」。";
            return;
        }
        if (result.State != RepositoryState.Usable)
        {
            NodeMessage = result.Message;
            await CheckRepositoryAsync();
            return;
        }

        if (!await ConfirmIdentityChangeAsync("使用此仓库")) return;
        if (!await SaveRepositoryPathAsync()) return;

        IsBusy = true;
        try
        {
            NodeMessage = await node.StartAsync() ?? "已采用现有仓库并启动节点。";
        }
        finally
        {
            IsBusy = false;
        }
        await RefreshAfterOperationAsync();
    }

    bool CanUseRepository() => !IsBusy && repositoryUsable &&
                               node.State is not (IpfsNodeState.RunningManaged or IpfsNodeState.Starting or IpfsNodeState.Stopping);

    [RelayCommand(CanExecute = nameof(CanCreateRepository))]
    async Task CreateRepositoryAsync()
    {
        if (repositoryUsable)
        {
            NodeMessage = "该目录已经是可用仓库，请改用「使用此仓库并启动」；不会覆盖现有仓库。";
            return;
        }
        if (!repositoryEmpty)
        {
            NodeMessage = "目录不是空目录，不能新建仓库；请另选空目录或使用现有仓库。";
            return;
        }

        if (!await ConfirmIdentityChangeAsync("新建仓库")) return;
        if (!await SaveRepositoryPathAsync()) return;

        IsBusy = true;
        try
        {
            var error = await node.CreateRepositoryAsync();
            if (error != null)
            {
                NodeMessage = error;
                return;
            }
            NodeMessage = await node.StartAsync() ?? "已新建仓库并启动节点。";
        }
        finally
        {
            IsBusy = false;
        }
        await RefreshAfterOperationAsync();
    }

    bool CanCreateRepository() => !IsBusy && repositoryEmpty &&
                                  node.ResolveExecutablePath() != null &&
                                  node.State is not (IpfsNodeState.RunningManaged or IpfsNodeState.Starting or IpfsNodeState.Stopping);

    [RelayCommand]
    void OpenRepositoryFolder()
    {
        try
        {
            var path = node.ResolveRepositoryPath();
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception e)
        {
            AppLog.Error(e, "打开仓库目录失败");
            NodeMessage = $"打开仓库目录失败：{e.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanOpenConfig))]
    void OpenConfigFile()
    {
        var path = node.GetRepositoryConfigPath();
        if (!File.Exists(path))
        {
            NodeMessage = "仓库 config 不存在，请先选择可用仓库或新建仓库。";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception e)
        {
            AppLog.Error(e, "打开仓库 config 失败");
            NodeMessage = $"打开 config 失败：{e.Message}";
        }
    }

    bool CanOpenConfig() => !IsExternalMode && node.State != IpfsNodeState.RunningExternal;

    [RelayCommand(CanExecute = nameof(CanEditConfig))]
    async Task EditConfigFileAsync()
    {
        var path = node.GetRepositoryConfigPath();
        if (!File.Exists(path))
        {
            ConfigMessage = "仓库 config 不存在，无法编辑。";
            return;
        }

        string json;
        try
        {
            json = await File.ReadAllTextAsync(path);
        }
        catch (Exception e)
        {
            ConfigMessage = $"读取 config 失败：{e.Message}";
            return;
        }

        var edited = await Dialogs.EditJsonAsync("修改仓库 config", path, json);
        if (edited == null) return;

        if (!IPFSNodeService.TryParseEndpoints(edited, out var endpoints, out var error))
        {
            ConfigMessage = error ?? "config 校验未通过。";
            return;
        }

        if (!IsLoopback(endpoints!.ApiBaseUrl) &&
            !await Dialogs.ConfirmAsync("安全提示",
                $"Addresses.API 不是本机回环地址（{endpoints.ApiBaseUrl}），局域网内其他设备可能直接访问节点 API。\n确定继续保存？"))
            return;

        var saveError = await node.SaveRepositoryConfigAsync(edited);
        if (saveError != null)
        {
            ConfigMessage = saveError;
            return;
        }

        ConfigMessage = "config 已保存，并已备份为 config.bak。";
        await RefreshStateAsync();
        await RefreshCapacityAsync();

        if (node.State == IpfsNodeState.RunningManaged &&
            await Dialogs.ConfirmAsync("配置已保存", "是否立即重启节点使 config 生效？"))
        {
            IsBusy = true;
            try
            {
                NodeMessage = await node.RestartAsync() ?? "节点已重启。";
            }
            finally
            {
                IsBusy = false;
            }
            await RefreshAfterOperationAsync();
        }
    }

    bool CanEditConfig() => !IsBusy && !IsExternalMode && node.State != IpfsNodeState.RunningExternal &&
                            node.State is not (IpfsNodeState.Starting or IpfsNodeState.Stopping);

    static bool IsLoopback(string url)
    {
        try
        {
            var host = new Uri(url).Host;
            return host is "localhost" or "127.0.0.1" or "::1" or "[::1]"
                   || IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
        }
        catch (Exception)
        {
            return false;
        }
    }

    async Task<bool> SaveRepositoryPathAsync()
    {
        var settings = node.Settings.Clone();
        settings.RepositoryPath = RepositoryPathInput;
        var error = node.SaveSettings(settings);
        if (error == null) return true;
        NodeMessage = error;
        return false;
    }

    async Task<bool> ConfirmIdentityChangeAsync(string action) =>
        await Dialogs.ConfirmAsync(action,
            $"{action}会切换节点仓库。\n\n" +
            "仓库决定节点身份：不同仓库会产生不同的 PeerID 与 IPNS 密钥，原先发布的 IPNS 地址可能全部失效。\n" +
            "本地库的专辑记录不受影响，但新仓库中没有对应数据时，播放需要网络可达，并建议重新上传或固定。\n\n" +
            "是否继续？");

    #endregion

    #region 仓库容量

    [ObservableProperty]
    private string storageUsedText = "—";

    [ObservableProperty]
    private string storageMaxText = "—";

    [ObservableProperty]
    private double storagePercent;

    [ObservableProperty]
    private string storageMaxInput = string.Empty;

    [ObservableProperty]
    private string gcWatermarkInput = "90";

    [ObservableProperty]
    private string capacityMessage = string.Empty;

    async Task RefreshCapacityAsync()
    {
        try
        {
            await RefreshCapacityCoreAsync();
        }
        catch (Exception e)
        {
            AppLog.Error(e, "刷新仓库容量失败");
        }
    }

    async Task RefreshCapacityCoreAsync()
    {
        long? used = null;
        long? max = null;

        try
        {
            var stat = await IPFSHttpAPI.RepoStatAsync();
            used = stat?.RepoSize;
            max = stat?.StorageMax;
        }
        catch (Exception)
        {
            //节点未运行时以仓库 config 为准
        }

        var maxText = await node.ReadStorageMaxTextAsync();
        max ??= IPFSNodeService.SizeToBytes(maxText);
        StorageMaxInput = maxText ?? string.Empty;
        StorageUsedText = used is null ? "—" : FormatSize(used.Value);
        StorageMaxText = max is null or <= 0 ? "—" : FormatSize(max.Value);
        StoragePercent = used is long u && max is long m && m > 0
            ? Math.Min(100, u * 100.0 / m)
            : 0;

        GcWatermarkInput = await ReadGcWatermarkAsync() ?? "90";
    }

    async Task<string?> ReadGcWatermarkAsync()
    {
        try
        {
            var json = await node.ReadRepositoryConfigAsync();
            if (json == null) return null;
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("Datastore", out var datastore) &&
                   datastore.TryGetProperty("StorageGCWatermark", out var watermark)
                ? watermark.ValueKind == JsonValueKind.Number
                    ? watermark.GetInt32().ToString()
                    : watermark.ToString()
                : null;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "读取 GC 水位失败");
            return null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanSaveCapacity))]
    async Task SaveCapacityAsync()
    {
        if (!IPFSNodeService.TryNormalizeSize(StorageMaxInput, out _))
        {
            CapacityMessage = "容量格式无效，请填写正整数加单位（如 10GB）或字节数。";
            return;
        }

        //运行中的节点占用仓库，kubo 会拒绝在线修改容量并返回长串原始错误，先提示停止节点
        if (node.State is IpfsNodeState.Starting or IpfsNodeState.RunningManaged
            or IpfsNodeState.RunningExternal or IpfsNodeState.Stopping)
        {
            CapacityMessage = "节点正在运行，请先停止节点后再修改仓库容量。";
            return;
        }

        var watermark = int.TryParse(GcWatermarkInput, out var parsed) ? parsed : (int?)null;
        IsBusy = true;
        try
        {
            var error = await node.SetCapacityAsync(StorageMaxInput, watermark);
            if (error != null)
            {
                CapacityMessage = error;
                return;
            }

            CapacityMessage = "容量已保存，下次启动节点后生效。";
            await RefreshCapacityAsync();
        }
        finally
        {
            IsBusy = false;
        }
        await RefreshStateAsync();
    }

    bool CanSaveCapacity() => !IsBusy && node.State != IpfsNodeState.RunningExternal &&
                              node.ResolveExecutablePath() != null;

    #endregion

    #region IPNS 密钥

    /// <summary>当前节点的 IPNS 密钥；仅内置节点运行时填充</summary>
    public ObservableCollection<NodeIpnsKeyItem> NodeIpnsKeys { get; } = [];

    [ObservableProperty]
    private string nodeIpnsMessage = string.Empty;

    /// <summary>密钥新建/删除进行中，期间禁用相关按钮</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateIpnsKeyCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteIpnsKeyCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshNodeKeysCommand))]
    private bool isKeyBusy;

    /// <summary>只有内置节点运行中才允许管理密钥，外部节点保持只读边界</summary>
    public bool CanManageKeys => node.State == IpfsNodeState.RunningManaged;

    /// <summary>当前是否显示密钥列表：外部节点与停止状态不显示</summary>
    public bool ShowNodeKeyList => node.State == IpfsNodeState.RunningManaged;

    /// <summary>密钥卡片的状态说明</summary>
    public string KeyManageHint => node.State switch
    {
        IpfsNodeState.RunningManaged =>
            "仅内置节点可管理；删除后该 IPNS 地址不再更新，绑定库的密钥需先改绑或删库。",
        IpfsNodeState.RunningExternal =>
            "当前为外部节点，程序不会修改外部节点的密钥；可在设置页只读查看。",
        IpfsNodeState.Starting => "节点启动中，暂时无法管理 IPNS 密钥。",
        IpfsNodeState.Stopping => "节点停止中，暂时无法管理 IPNS 密钥。",
        _ => "节点未运行，启动后可管理 IPNS 密钥。"
    };

    /// <summary>读取密钥并按本地库绑定关系计算可删除性；不覆盖最近一次操作消息</summary>
    async Task RefreshNodeIpnsKeysAsync()
    {
        var (keys, error) = await node.ListKeysAsync();
        if (keys == null)
        {
            ClearNodeIpnsKeys();
            if (node.IsReady) NodeIpnsMessage = error ?? "无法读取 IPNS 密钥。";
            RaiseCommandStates();
            return;
        }

        NodeIpnsKeys.Clear();
        var canDeleteKeys = node.State == IpfsNodeState.RunningManaged;
        foreach (var key in keys
                     .OrderByDescending(item => string.Equals(item.Name, "self", StringComparison.OrdinalIgnoreCase))
                     .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
        {
            var bound = libraries.FindLibrariesUsingKey(key.Name).Select(lib => lib.Name).ToList();
            var isSelf = string.Equals(key.Name, "self", StringComparison.OrdinalIgnoreCase);
            var canDelete = canDeleteKeys && !isSelf && bound.Count == 0;
            //self 是节点身份密钥：既显示身份，也保留实际绑定库，避免看起来像“未绑定”
            var boundText = (isSelf, bound.Count) switch
            {
                (true, 0) => "节点身份（未绑定库）",
                (true, _) => $"节点身份 · {string.Join("、", bound)}",
                (false, 0) => "未绑定",
                _ => string.Join("、", bound)
            };
            string? reason = null;
            if (isSelf)
                reason = "节点身份密钥不可删除";
            else if (bound.Count > 0)
                reason = $"已绑定本地库[{string.Join("、", bound)}]，请先改绑或删除该库";
            else if (!canDeleteKeys)
                reason = "只有内置节点可以删除密钥";

            NodeIpnsKeys.Add(new NodeIpnsKeyItem(key.Name, key.Id, boundText, canDelete, reason, isSelf));
        }
        RaiseCommandStates();
    }

    /// <summary>非内置节点状态：清空密钥列表</summary>
    void ClearNodeIpnsKeys()
    {
        NodeIpnsKeys.Clear();
        OnPropertyChanged(nameof(CanManageKeys));
        OnPropertyChanged(nameof(ShowNodeKeyList));
        OnPropertyChanged(nameof(KeyManageHint));
        RaiseCommandStates();
    }

    [RelayCommand(CanExecute = nameof(CanCreateKey))]
    async Task CreateIpnsKeyAsync()
    {
        var name = await Dialogs.PromptAsync(
            "新建 IPNS 密钥",
            "输入密钥名称（支持中文与空格，不超过 64 个字符；不能包含路径分隔符或 : * ? \" < > | 等字符）。生成后可在设置页把本地库的发布目标切换为该密钥。",
            string.Empty,
            value =>
            {
                var invalid = IPFSNodeService.ValidateKeyName(value);
                if (invalid != null) return invalid;
                if (string.Equals(value, "self", StringComparison.OrdinalIgnoreCase))
                    return "self 是节点身份密钥，不能使用。";
                if (NodeIpnsKeys.Any(item => string.Equals(item.Name, value, StringComparison.OrdinalIgnoreCase)))
                    return $"密钥[{value}]已存在，请换一个名称。";
                return null;
            });

        if (name == null) return;

        IsKeyBusy = true;
        try
        {
            var error = await node.CreateKeyAsync(name);
            NodeIpnsMessage = error ?? $"已新建密钥[{name}]。";
            if (error == null)
            {
                //新建成功后增量刷新密钥备份；失败只写日志，不影响新建结果
                await keyBackup.BackupKeyAsync(name);
                RefreshKeyBackupStatus();
            }
        }
        finally
        {
            IsKeyBusy = false;
        }
        await RefreshNodeIpnsKeysAsync();
    }

    bool CanCreateKey() => !IsKeyBusy && node.State == IpfsNodeState.RunningManaged;

    [RelayCommand(CanExecute = nameof(CanDeleteKey))]
    async Task DeleteIpnsKeyAsync(NodeIpnsKeyItem? item)
    {
        if (item == null) return;

        //点击后先复核最新绑定关系，避免期间在设置页改绑导致误删
        var bound = libraries.FindLibrariesUsingKey(item.Name).Select(lib => lib.Name).ToList();
        if (bound.Count > 0)
        {
            NodeIpnsMessage =
                $"密钥[{item.Name}]已绑定本地库[{string.Join("、", bound)}]，请先在该库把发布目标切换到其它密钥，或删除该库后再删除。";
            await RefreshNodeIpnsKeysAsync();
            return;
        }

        var confirmed = await Dialogs.ConfirmAsync(
            "删除 IPNS 密钥",
            $"确定删除密钥[{item.Name}]？\n\n删除后该 IPNS 地址将不再更新，订阅方无法获取新版本；已发布内容仍保留在本机并被固定。");
        if (!confirmed) return;

        IsKeyBusy = true;
        try
        {
            var error = await node.DeleteKeyAsync(item.Name, bound);
            NodeIpnsMessage = error ?? $"已删除密钥[{item.Name}]。";
        }
        finally
        {
            IsKeyBusy = false;
        }
        await RefreshNodeIpnsKeysAsync();
    }

    bool CanDeleteKey(NodeIpnsKeyItem? item) =>
        !IsKeyBusy && node.State == IpfsNodeState.RunningManaged && item is { CanDelete: true };

    [RelayCommand(CanExecute = nameof(CanRefreshNodeIpnsKeys))]
    Task RefreshNodeKeysAsync() => RefreshNodeIpnsKeysAsync();

    bool CanRefreshNodeIpnsKeys() => !IsKeyBusy && node.State == IpfsNodeState.RunningManaged;

    #endregion

    #region 密钥备份

    /// <summary>密钥备份状态行：数量与时间，尚未备份时给出提示</summary>
    [ObservableProperty]
    private string keyBackupStatusText = "密钥备份：尚未备份";

    /// <summary>导入或备份密钥进行中</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportKeysCommand))]
    [NotifyCanExecuteChangedFor(nameof(BackupKeysNowCommand))]
    private bool isKeyBackupBusy;

    /// <summary>读取 Keys\backup-manifest.json 刷新状态行</summary>
    void RefreshKeyBackupStatus()
    {
        var status = keyBackup.GetStatus();
        KeyBackupStatusText = status == null
            ? "密钥备份：尚未备份"
            : $"密钥备份：已备份 {status.Count} 个（{status.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}）";
    }

    /// <summary>导入密钥：要求节点已停止；成功后自动启动节点并刷新列表</summary>
    [RelayCommand(CanExecute = nameof(CanImportKeys))]
    async Task ImportKeysAsync()
    {
        var selection = await Dialogs.PickKeyImportAsync();
        if (selection == null) return;

        IsKeyBackupBusy = true;
        try
        {
            var error = selection.Files is { Count: > 0 }
                ? await keyBackup.ImportFilesAsync(selection.Files)
                : selection.Directory != null
                    ? await keyBackup.ImportDirectoryAsync(selection.Directory)
                    : "未选择密钥文件或目录。";
            if (error != null)
            {
                NodeIpnsMessage = error;
                return;
            }

            RefreshKeyBackupStatus();
            NodeIpnsMessage = "密钥已导入，正在启动节点…";
            var startError = await node.StartAsync();
            NodeIpnsMessage = startError ?? "密钥已导入并已启动节点。";
        }
        finally
        {
            IsKeyBackupBusy = false;
        }

        await RefreshAfterOperationAsync();
        await RefreshNodeIpnsKeysAsync();
    }

    bool CanImportKeys() => !IsKeyBackupBusy && !IsBusy &&
                            node.State is IpfsNodeState.Stopped or IpfsNodeState.Failed &&
                            node.ResolveExecutablePath() != null;

    /// <summary>立即备份当前仓库的密钥与 node.json；节点运行中也可执行</summary>
    [RelayCommand(CanExecute = nameof(CanBackupKeysNow))]
    async Task BackupKeysNowAsync()
    {
        IsKeyBackupBusy = true;
        try
        {
            var error = await keyBackup.BackupAllAsync();
            NodeIpnsMessage = error ?? "已备份当前仓库的 IPNS 密钥与 node.json。";
            RefreshKeyBackupStatus();
        }
        finally
        {
            IsKeyBackupBusy = false;
        }
    }

    bool CanBackupKeysNow() => !IsKeyBackupBusy && Directory.Exists(node.ResolveRepositoryPath());

    #endregion

    #region IPNS 续期

    public ObservableCollection<IpnsRenewItem> IpnsItems { get; } = [];

    [ObservableProperty]
    private string ipnsMessage = string.Empty;

    void RefreshIpnsItems()
    {
        IpnsItems.Clear();
        foreach (var library in libraries.Libraries)
        {
            var text = "尚未发布";
            var needsRenew = false;
            if (!string.IsNullOrWhiteSpace(library.LastPublishedCid))
            {
                if (DateTimeOffset.TryParse(library.LastPublishedAt, out var publishedAt))
                {
                    text = $"最近发布：{publishedAt:yyyy-MM-dd HH:mm}";
                    needsRenew = DateTimeOffset.Now - publishedAt > IpnsRenewHint;
                    if (needsRenew) text += "（超过 40 小时，建议续期）";
                }
                else
                {
                    text = "最近发布：时间未知";
                }
            }

            IpnsItems.Add(new IpnsRenewItem(library, library.Name, library.PublishKeyName, text, needsRenew));
        }
        RaiseCommandStates();
    }

    [RelayCommand(CanExecute = nameof(CanRenewIpns))]
    async Task RenewIpnsAsync(IpnsRenewItem? item)
    {
        if (item == null) return;
        IsBusy = true;
        try
        {
            var error = await libraries.RenewIpnsAsync(item.Library);
            IpnsMessage = error ?? $"已续期本地库[{item.LibraryName}]。";
        }
        finally
        {
            IsBusy = false;
        }
        RefreshIpnsItems();
    }

    bool CanRenewIpns(IpnsRenewItem? item) =>
        !IsBusy && item != null && !string.IsNullOrWhiteSpace(item.Library.LastPublishedCid) &&
        node.State is IpfsNodeState.RunningManaged or IpfsNodeState.RunningExternal;

    [RelayCommand]
    void ReloadIpnsRows()
    {
        RefreshIpnsItems();
        IpnsMessage = "已刷新本地库续期状态。";
    }

    #endregion

    #region 仓库维护

    [ObservableProperty]
    private bool isCleaning;

    [ObservableProperty]
    private string repoMessage = string.Empty;

    public string CleanupRepoButtonText => IsCleaning ? "正在清理…" : "清理未固定数据";

    partial void OnIsCleaningChanged(bool value)
    {
        OnPropertyChanged(nameof(CleanupRepoButtonText));
        CleanupRepoCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanCleanupRepo))]
    async Task CleanupRepoAsync()
    {
        var external = node.State == IpfsNodeState.RunningExternal;
        var offline = !node.IsReady;
        var confirmed = await Dialogs.ConfirmAsync("清理未固定数据",
            (external ? "当前使用的是外部节点，清理将作用于外部节点的仓库。\n\n" : string.Empty) +
            (offline ? "节点未运行，将使用离线方式（ipfs repo gc）清理本机仓库。\n\n" : string.Empty) +
            "将删除仓库中所有未固定的数据块，包括预览缓存和已解除固定的远程专辑缓存。" +
            "已固定的本地专辑不会受影响。清理后这些内容本机不再提供，除非重新缓存。" +
            "清理可能耗时，期间请勿关闭程序。是否继续？");
        if (!confirmed) return;

        IsCleaning = true;
        RepoMessage = offline ? "正在离线清理未固定数据…" : "正在清理未固定数据…";
        var succeeded = false;
        try
        {
            Log.SetStatus(RepoMessage);
            succeeded = offline
                ? await node.CleanupRepositoryOfflineAsync(Log.Progress)
                : await repository.CleanupRepositoryAsync(Log.Progress);
            RepoMessage = succeeded ? "清理完成，详见运行日志。" : "清理失败，详见运行日志。";
        }
        finally
        {
            IsCleaning = false;
        }

        if (succeeded)
        {
            await RefreshCapacityAsync();
            if (node.IsReady) await RefreshShareStatusAsync();
        }
    }

    /// <summary>节点运行可用 API 清理；节点已停止且仓库可用时允许离线清理</summary>
    bool CanCleanupRepo() => !IsCleaning && !node.IsAutoRestartPending &&
                             (node.IsReady ||
                              (node.State is IpfsNodeState.Stopped or IpfsNodeState.Failed && repositoryUsable));

    #endregion

    #region 分享与连通性

    public ObservableCollection<SharedAlbumItem> SharedAlbums { get; } = [];

    [ObservableProperty]
    private bool hasSharedAlbums;

    public ObservableCollection<OrphanPinItem> OrphanPins { get; } = [];

    [ObservableProperty]
    private bool hasOrphanPins;

    [ObservableProperty]
    private string sharedSummary = "尚未查询";

    [ObservableProperty]
    private string repoSummary = string.Empty;

    [ObservableProperty]
    private string nodeIdText = "尚未查询";

    [ObservableProperty]
    private string peerSummary = string.Empty;

    [ObservableProperty]
    private string networkSummary = string.Empty;

    [ObservableProperty]
    private string ipv6Summary = "尚未查询";

    [ObservableProperty]
    private bool isRefreshingStatus;

    [ObservableProperty]
    private string shareStatusMessage = string.Empty;

    [RelayCommand(CanExecute = nameof(CanRefreshShareStatus))]
    async Task RefreshShareStatusAsync()
    {
        if (!node.IsReady)
        {
            ShareStatusMessage = "节点未运行，暂时无法读取分享与连通信息。";
            return;
        }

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

    [RelayCommand]
    async Task CopyNodeIdAsync()
    {
        if (string.IsNullOrWhiteSpace(NodeIdText) || NodeIdText.StartsWith('尚') || NodeIdText.StartsWith('（')) return;
        await Dialogs.CopyToClipboardAsync(NodeIdText);
        ShareStatusMessage = "已复制节点 ID。";
    }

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
            var removed = await IPFSHttpAPI.TryUnpinAsync(item.Cid);
            OrphanPins.Remove(item);
            HasOrphanPins = OrphanPins.Count > 0;
            ShareStatusMessage = removed
                ? "已解除固定，可在清理仓库后释放空间。"
                : "该固定项已不存在，已从列表移除。";
        }
        catch (Exception e)
        {
            AppLog.Error(e, "解除固定项失败");
            ShareStatusMessage = $"解除失败：{e.Message}";
        }
    }

    static async Task<FolderData?> ReadFolderAsync(string cid)
    {
        try
        {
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

    async Task LoadSharedAlbumsAsync()
    {
        var pins = await IPFSHttpAPI.RecursivePinSetAsync();

        var sources = new Dictionary<string, (string Name, List<string> From)>(StringComparer.Ordinal);
        void Add(Album album, string from)
        {
            if (string.IsNullOrWhiteSpace(album.Hash) || !pins.Contains(album.Hash)) return;
            if (!sources.TryGetValue(album.Hash, out var entry))
                sources[album.Hash] = entry = (album.Name, []);
            if (!entry.From.Contains(from)) entry.From.Add(from);
        }

        var localAlbums = await libraries.GetAllLocalAlbumsAsync();
        foreach (var (library, album) in localAlbums)
            Add(album, $"本地/{library.Name}");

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
                    AppLog.Error(e, $"读取订阅[{sub.Name}]失败");
                }
            }

            try
            {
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

    async Task LoadConnectivityAsync()
    {
        using var cts = new CancellationTokenSource(ShareStatusTimeout);
        try
        {
            var info = await IPFSHttpAPI.GetNodeIdAsync(cts.Token);
            if (info == null)
            {
                NodeIdText = "（节点未返回 ID）";
                PeerSummary = string.Empty;
                NetworkSummary = "无法读取节点信息，请检查节点是否运行。";
                Ipv6Summary = "无法读取节点信息（节点可能未运行）。";
                return;
            }

            NodeIdText = info.Id;
            var (hasPublicV4, hasPublicV6, hasAnyV6) = ClassifyNodeAddresses(info.Addresses);
            //仅内置节点在跑时读取本机网卡；外部节点位于其他主机，本机网卡状态不代表节点
            var isLocalNode = node.State == IpfsNodeState.RunningManaged;
            var localV6 = isLocalNode
                ? GetLocalPublicIPv6Addresses()
                : new List<IPAddress>();
            Ipv6Summary = DescribeIpv6(hasPublicV6, hasAnyV6, isLocalNode, localV6.Count > 0);

            var peers = await IPFSHttpAPI.GetSwarmPeersAsync(cts.Token);
            var relayed = peers.Count(p => p.Addr.Contains("/p2p-circuit", StringComparison.OrdinalIgnoreCase));
            var direct = peers.Count - relayed;
            PeerSummary = $"连接 {peers.Count} 个（直连 {direct} / 中继 {relayed}）";

            var publicText = (hasPublicV4, hasPublicV6) switch
            {
                (true, true) => "检测到公网 IPv4 与 IPv6 地址，其他节点可直接连接。",
                (true, false) => "检测到公网 IPv4 地址，其他节点可直接连接。",
                (false, true) => "检测到公网 IPv6 地址，其他节点可直接连接。",
                _ => "未检测到公网地址，本机可能位于 NAT 后。"
            };
            var lines = new List<string> { publicText };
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
            Ipv6Summary = "查询超时，无法检测。";
        }
        catch (Exception e)
        {
            AppLog.Error(e, "读取网络连通性失败");
            PeerSummary = string.Empty;
            NetworkSummary = $"查询失败：{e.Message}";
            Ipv6Summary = $"查询失败，无法检测：{e.Message}";
        }
    }

    /// <summary>统计节点公布的地址：公网 IPv4、公网 IPv6 与是否存在任意 IPv6 地址（排除中继地址）</summary>
    static (bool HasPublicV4, bool HasPublicV6, bool HasAnyV6) ClassifyNodeAddresses(
        IReadOnlyList<string> addresses)
    {
        var hasPublicV4 = false;
        var hasPublicV6 = false;
        var hasAnyV6 = false;
        foreach (var address in addresses)
        {
            if (address.Contains("/p2p-circuit", StringComparison.OrdinalIgnoreCase)) continue;

            var parts = address.Split('/');
            for (var i = 0; i + 1 < parts.Length; i++)
            {
                if (parts[i] is not ("ip4" or "ip6")) continue;
                var isV6 = parts[i] == "ip6";
                if (isV6) hasAnyV6 = true;
                if (IsPrivateAddress(parts[i + 1])) break;
                if (isV6) hasPublicV6 = true;
                else hasPublicV4 = true;
                break;
            }
        }
        return (hasPublicV4, hasPublicV6, hasAnyV6);
    }

    /// <summary>读取本机网卡上的公网 IPv6 地址（仅 2000::/3 全局单播），用于判断系统与宽带是否提供 IPv6</summary>
    static List<IPAddress> GetLocalPublicIPv6Addresses()
    {
        var result = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                IPInterfaceProperties properties;
                try { properties = nic.GetIPProperties(); }
                catch { continue; }

                foreach (var unicast in properties.UnicastAddresses)
                {
                    var ip = unicast.Address;
                    if (ip.AddressFamily != AddressFamily.InterNetworkV6) continue;
                    if (IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal ||
                        ip.IsIPv6Teredo || ip.IsIPv6Multicast) continue;
                    var b = ip.GetAddressBytes();
                    //只统计 2000::/3 全局单播地址，跳过 ULA（fc00::/7）等
                    if ((b[0] & 0xE0) != 0x20) continue;
                    if (!result.Any(item => item.Equals(ip))) result.Add(ip);
                }
            }
        }
        catch
        {
            //网卡信息读取失败不影响连通性展示，按未检测到 IPv6 处理
        }
        return result;
    }

    static string DescribeIpv6(bool hasPublicV6, bool hasAnyV6, bool isLocalNode, bool localHasPublicV6)
    {
        if (hasPublicV6)
            return "可用：节点已公布公网 IPv6 地址；若外部仍无法直连，请检查路由器 IPv6 防火墙是否放行 4001 TCP/UDP。";
        if (!isLocalNode)
            return "未检测到公网 IPv6（节点位于外部主机，请在节点所在机器检查 IPv6 设置）。";
        if (!localHasPublicV6)
            return "未检测到公网 IPv6：可能宽带或路由器未开启 IPv6，或系统禁用了 IPv6。";
        if (hasAnyV6)
            return "本机有公网 IPv6，但节点未公布公网 IPv6 地址：请检查 Windows 防火墙是否放行 4001，以及路由器是否拦截 IPv6 入站。";
        return "本机有公网 IPv6，但节点未监听 IPv6：请确认仓库 config 的 Addresses.Swarm 包含 /ip6/ 监听项并重启节点。";
    }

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
            return (b[0] & 0xFE) == 0xFC;
        }

        return true;
    }

    static string FormatSize(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / 1024.0 / 1024.0 / 1024.0:F1} GB"
        : bytes >= 1024 * 1024
            ? $"{bytes / 1024.0 / 1024.0:F1} MB"
            : $"{bytes / 1024.0:F0} KB";

    #endregion

    /// <summary>状态变化后刷新全部命令的可用性</summary>
    void RaiseCommandStates()
    {
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        RestartCommand.NotifyCanExecuteChanged();
        UseRepositoryCommand.NotifyCanExecuteChanged();
        CreateRepositoryCommand.NotifyCanExecuteChanged();
        OpenConfigFileCommand.NotifyCanExecuteChanged();
        EditConfigFileCommand.NotifyCanExecuteChanged();
        SaveCapacityCommand.NotifyCanExecuteChanged();
        RenewIpnsCommand.NotifyCanExecuteChanged();
        CleanupRepoCommand.NotifyCanExecuteChanged();
        RefreshShareStatusCommand.NotifyCanExecuteChanged();
        CreateIpnsKeyCommand.NotifyCanExecuteChanged();
        DeleteIpnsKeyCommand.NotifyCanExecuteChanged();
        RefreshNodeKeysCommand.NotifyCanExecuteChanged();
        ImportKeysCommand.NotifyCanExecuteChanged();
        BackupKeysNowCommand.NotifyCanExecuteChanged();
    }
}
