using System.Text.Encodings.Web;
using System.Text.Json;

namespace IPFSMediaLibrary;

/// <summary>
/// 应用级配置：HTTP API 地址、视频网关、数据根目录、本地库注册表、IPNS 订阅与定时更新。
/// 配置文件固定为 exe 旁的 Data/settings.json；首次启动使用默认值。
/// </summary>
public static class AppConfig
{
    public const string DefaultApiBaseUrl = "http://localhost:5001";
    public const string DefaultGatewayBaseUrl = "http://localhost:8080";
    public const string DefaultRootFolderName = "Data";
    public const string DefaultDatabaseFileName = "IPFSData.db";
    public const string DefaultRepositoryName = "我的文件库";
    public const string DefaultPublishKeyName = "self";
    public const int DefaultAutoUpdateIntervalMinutes = 60;
    /// <summary>分享署名最大长度</summary>
    public const int AuthorNameMaxLength = 32;
    /// <summary>默认备份目录名：程序目录下的 Backup</summary>
    public const string DefaultBackupFolderName = "Backup";
    /// <summary>允许的定时更新间隔（分钟）</summary>
    public static readonly int[] AutoUpdateIntervals = [10, 30, 60, 360, 1440];

    static readonly JsonSerializerOptions jsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>配置文件写入锁：界面线程与后台发布线程可能同时保存配置</summary>
    static readonly object persistLock = new();

    /// <summary>
    /// 数据根目录绝对路径：数据库、订阅缓存与发布暂存都放在这里。
    /// 相对路径按可执行文件所在目录解析，避免快捷方式或不同工作目录启动时读写两套 Data。
    /// </summary>
    public static string RootFolder =>
        Path.GetFullPath(RootFolderName, AppContext.BaseDirectory);
    /// <summary>配置文件绝对路径：固定为 exe 旁的 Data/settings.json，不随数据根目录变化（否则会循环依赖）</summary>
    public static string ConfigFilePath =>
        Path.Combine(Path.GetFullPath(DefaultRootFolderName, AppContext.BaseDirectory), "settings.json");

    /// <summary>日志目录：程序根目录\Log，与 Data 同级；不随可配置的数据根目录变化</summary>
    public static string LogDirectory =>
        Path.GetFullPath("Log", AppContext.BaseDirectory);

    public static string ApiBaseUrl { get; private set; } = DefaultApiBaseUrl;

    public static string GatewayBaseUrl { get; private set; } = DefaultGatewayBaseUrl;

    /// <summary>地址来源：设置页</summary>
    public const string EndpointSourceSettings = "设置页";

    /// <summary>地址来源：仓库 config</summary>
    public const string EndpointSourceRepository = "仓库 config";

    /// <summary>
    /// 运行期有效 API 地址：内置节点模式由节点服务从仓库 config 解析后写入，不持久化；
    /// 外部节点模式与设置页保持一致。
    /// </summary>
    public static string EffectiveApiBaseUrl { get; private set; } = DefaultApiBaseUrl;

    /// <summary>运行期有效网关地址，规则同 <see cref="EffectiveApiBaseUrl"/></summary>
    public static string EffectiveGatewayBaseUrl { get; private set; } = DefaultGatewayBaseUrl;

    /// <summary>当前有效地址的来源，用于界面只读展示</summary>
    public static string EndpointSource { get; private set; } = EndpointSourceSettings;

    /// <summary>有效地址是否来自仓库 config（即内置节点模式）</summary>
    public static bool IsEndpointFromRepository => EndpointSource == EndpointSourceRepository;

    /// <summary>应用运行期有效地址；只影响本次运行，不写回 settings.json</summary>
    public static void ApplyEffectiveEndpoints(string apiBaseUrl, string gatewayBaseUrl, string source)
    {
        if (TryNormalizeUrl(apiBaseUrl, out var api)) EffectiveApiBaseUrl = api;
        if (TryNormalizeUrl(gatewayBaseUrl, out var gateway)) EffectiveGatewayBaseUrl = gateway;
        EndpointSource = source;
    }

    /// <summary>切回外部节点模式：有效地址恢复为设置页的值</summary>
    public static void ResetEffectiveEndpointsToSettings()
        => ApplyEffectiveEndpoints(ApiBaseUrl, GatewayBaseUrl, EndpointSourceSettings);

    /// <summary>数据根目录配置值：相对路径按 exe 目录解析，也可填绝对路径</summary>
    public static string RootFolderName { get; private set; } = DefaultRootFolderName;

    /// <summary>老配置中的数据库文件名：仅迁移时读取一次，不再写回</summary>
    public static string LegacyDatabaseFileName { get; private set; } = DefaultDatabaseFileName;

    /// <summary>是否使用深色主题（界面偏好，随配置文件一起保存）</summary>
    public static bool IsDarkMode { get; private set; }

    /// <summary>播放结束后是否自动播放下一个音视频（界面偏好，默认开启）</summary>
    public static bool ContinuousPlayback { get; private set; } = true;

    /// <summary>首页筛选栏是否展开（界面偏好，默认展开）</summary>
    public static bool FilterBarExpanded { get; private set; } = true;

    /// <summary>分享署名：写入发布 manifest.json 的 author 字段，空表示不署名</summary>
    public static string AuthorName { get; private set; } = string.Empty;

    /// <summary>老配置中的数据仓库名称：仅用于迁移时命名首个本地库</summary>
    public static string LegacyRepositoryName { get; private set; } = DefaultRepositoryName;

    /// <summary>老配置中的发布密钥：仅用于迁移时为首个本地库指定发布目标</summary>
    public static string LegacyPublishKeyName { get; private set; } = DefaultPublishKeyName;

    /// <summary>已保存的 IPNS 订阅</summary>
    public static IReadOnlyList<IpnsSubscription> Subscriptions { get; private set; } = [];

    /// <summary>本地库注册表；启动后由 LibraryService 保证至少存在一个</summary>
    static readonly List<LocalLibrary> libraries = [];

    /// <summary>全部本地库（只读视图，配置文件中持久化）</summary>
    public static IReadOnlyList<LocalLibrary> Libraries => libraries;

    /// <summary>上次激活的本地库 Id</summary>
    public static string? ActiveLibraryId { get; private set; }

    public static bool AutoUpdateEnabled { get; private set; }

    public static int AutoUpdateIntervalMinutes { get; private set; } = DefaultAutoUpdateIntervalMinutes;

    /// <summary>本地库根目录：每个库一个以 Id 命名的子目录</summary>
    public static string LibrariesDirectory => Path.Combine(RootFolder, "Local");

    /// <summary>订阅数据根目录（随数据库目录）</summary>
    public static string SubscriptionsDirectory => Path.Combine(RootFolder, "Subscriptions");

    /// <summary>备份位置配置值：空表示使用默认目录，支持相对或绝对路径</summary>
    public static string BackupFolderName { get; private set; } = string.Empty;

    /// <summary>备份位置绝对路径：未配置时固定为程序目录\Backup</summary>
    public static string BackupFolder
    {
        get
        {
            try
            {
                return string.IsNullOrWhiteSpace(BackupFolderName)
                    ? Path.GetFullPath(DefaultBackupFolderName, AppContext.BaseDirectory)
                    : Path.GetFullPath(BackupFolderName, AppContext.BaseDirectory);
            }
            catch (Exception)
            {
                //配置值非法时退回默认目录，避免影响启动
                return Path.GetFullPath(DefaultBackupFolderName, AppContext.BaseDirectory);
            }
        }
    }

    /// <summary>上次下载成功的目录配置值：空表示未记录</summary>
    static string DownloadFolderName { get; set; } = string.Empty;

    /// <summary>上次上传选择的目录配置值：空表示未记录</summary>
    static string UploadFolderName { get; set; } = string.Empty;

    /// <summary>下载目录绝对路径：空表示选择时沿用系统默认位置</summary>
    public static string? DownloadFolder
    {
        get
        {
            if (string.IsNullOrWhiteSpace(DownloadFolderName)) return null;
            try
            {
                return Path.GetFullPath(DownloadFolderName, AppContext.BaseDirectory);
            }
            catch (Exception)
            {
                //配置值非法时视为未记录，避免选择器报错
                return null;
            }
        }
    }

    /// <summary>上传目录绝对路径：空表示选择时沿用系统默认位置</summary>
    public static string? UploadFolder
    {
        get
        {
            if (string.IsNullOrWhiteSpace(UploadFolderName)) return null;
            try
            {
                return Path.GetFullPath(UploadFolderName, AppContext.BaseDirectory);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>记录下载目录；值未变化时不写盘</summary>
    public static void SaveDownloadFolder(string folder)
    {
        var value = folder?.Trim() ?? string.Empty;
        if (string.Equals(value, DownloadFolderName, StringComparison.Ordinal)) return;
        DownloadFolderName = value;
        Persist();
    }

    /// <summary>记录上传目录；值未变化时不写盘</summary>
    public static void SaveUploadFolder(string folder)
    {
        var value = folder?.Trim() ?? string.Empty;
        if (string.Equals(value, UploadFolderName, StringComparison.Ordinal)) return;
        UploadFolderName = value;
        Persist();
    }

    /// <summary>记录连播偏好；值未变化时不写盘</summary>
    public static void SaveContinuousPlayback(bool enabled)
    {
        if (ContinuousPlayback == enabled) return;
        ContinuousPlayback = enabled;
        Persist();
    }

    /// <summary>记录首页筛选栏展开状态；值未变化时不写盘</summary>
    public static void SaveFilterBarExpanded(bool expanded)
    {
        if (FilterBarExpanded == expanded) return;
        FilterBarExpanded = expanded;
        Persist();
    }

    /// <summary>校验并保存分享署名：去除首尾空白，允许为空，最多 32 字且不允许换行</summary>
    /// <returns>成功返回 null，失败返回可直接展示的错误信息</returns>
    public static string? TrySaveAuthorName(string? value)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.Length > AuthorNameMaxLength)
            return $"作者名称不能超过 {AuthorNameMaxLength} 个字符。";
        if (text.Any(char.IsControl))
            return "作者名称不能包含换行或控制字符。";
        if (string.Equals(text, AuthorName, StringComparison.Ordinal)) return null;

        var previous = AuthorName;
        AuthorName = text;
        if (Persist()) return null;
        AuthorName = previous;
        return "保存失败：无法写入配置文件。";
    }

    /// <summary>读取配置文件；文件不存在或内容损坏时保持默认值</summary>
    public static void Load()
    {
        try
        {
            if (!File.Exists(ConfigFilePath)) return;
            var data = JsonSerializer.Deserialize<AppSettingsData>(File.ReadAllText(ConfigFilePath));
            if (data == null) return;

            ApiBaseUrl = TryNormalizeUrl(data.ApiBaseUrl, out var api) ? api : DefaultApiBaseUrl;
            GatewayBaseUrl = TryNormalizeUrl(data.GatewayBaseUrl, out var gateway) ? gateway : DefaultGatewayBaseUrl;
            //有效地址默认沿用设置页；内置模式随后由节点服务按仓库 config 覆盖
            ResetEffectiveEndpointsToSettings();
            RootFolderName = string.IsNullOrWhiteSpace(data.RootFolderName)
                ? DefaultRootFolderName
                : data.RootFolderName!;
            LegacyDatabaseFileName = string.IsNullOrWhiteSpace(data.DatabaseFileName)
                ? DefaultDatabaseFileName
                : data.DatabaseFileName!;
            IsDarkMode = data.IsDarkMode ?? false;
            ContinuousPlayback = data.ContinuousPlayback ?? true;
            FilterBarExpanded = data.FilterBarExpanded ?? true;
            AuthorName = data.AuthorName?.Trim() ?? string.Empty;
            LegacyRepositoryName = string.IsNullOrWhiteSpace(data.RepositoryName)
                ? DefaultRepositoryName
                : data.RepositoryName!.Trim();
            LegacyPublishKeyName = string.IsNullOrWhiteSpace(data.PublishKeyName)
                ? DefaultPublishKeyName
                : data.PublishKeyName!.Trim();

            libraries.Clear();
            foreach (var lib in data.Libraries ?? [])
            {
                if (lib == null || string.IsNullOrWhiteSpace(lib.Id)) continue;
                if (libraries.Any(item => string.Equals(item.Id, lib.Id, StringComparison.Ordinal))) continue;
                libraries.Add(lib);
            }
            ActiveLibraryId = libraries.Any(lib => string.Equals(lib.Id, data.ActiveLibraryId, StringComparison.Ordinal))
                ? data.ActiveLibraryId
                : libraries.FirstOrDefault()?.Id;

            Subscriptions = (data.Subscriptions ?? [])
                .Where(s => !string.IsNullOrWhiteSpace(s?.IpnsId))
                .ToList();

            AutoUpdateEnabled = data.AutoUpdateEnabled ?? false;
            AutoUpdateIntervalMinutes = AutoUpdateIntervals.Contains(data.AutoUpdateIntervalMinutes ?? 0)
                ? data.AutoUpdateIntervalMinutes!.Value
                : DefaultAutoUpdateIntervalMinutes;
            BackupFolderName = data.BackupFolder?.Trim() ?? string.Empty;
            DownloadFolderName = data.DownloadFolder?.Trim() ?? string.Empty;
            UploadFolderName = data.UploadFolder?.Trim() ?? string.Empty;
        }
        catch (Exception e)
        {
            //配置损坏不应阻止程序启动，退回默认值即可
            AppLog.Error(e, "读取配置失败，已回退默认值");
        }
    }

    /// <summary>恢复默认值并写回配置文件；主题属界面偏好，保持当前选择</summary>
    /// <remarks>本地库涉及磁盘数据，恢复默认时不清空，避免用户数据被配置重置孤立</remarks>
    public static void ResetToDefaults()
    {
        ApiBaseUrl = DefaultApiBaseUrl;
        GatewayBaseUrl = DefaultGatewayBaseUrl;
        RootFolderName = DefaultRootFolderName;
        LegacyDatabaseFileName = DefaultDatabaseFileName;
        LegacyRepositoryName = DefaultRepositoryName;
        LegacyPublishKeyName = DefaultPublishKeyName;
        Subscriptions = [];
        AutoUpdateEnabled = false;
        AutoUpdateIntervalMinutes = DefaultAutoUpdateIntervalMinutes;
        BackupFolderName = string.Empty;
        DownloadFolderName = string.Empty;
        UploadFolderName = string.Empty;
        ContinuousPlayback = true;
        AuthorName = string.Empty;
        //内置模式下有效地址来自仓库 config，重置设置页不应覆盖它
        if (!IsEndpointFromRepository) ResetEffectiveEndpointsToSettings();

        Persist();
    }

    /// <summary>
    /// 校验并保存地址配置，成功后立即更新内存中的配置（API 与网关即时生效）。
    /// 其余字段（主题、本地库、订阅、定时更新）原样保留。
    /// </summary>
    /// <returns>成功返回 null，失败返回可直接展示的错误信息</returns>
    public static string? TrySave(
        string apiBaseUrl,
        string gatewayBaseUrl,
        string rootFolderName)
    {
        if (!TryNormalizeUrl(apiBaseUrl, out var api))
            return "HTTP API 地址无效，需以 http:// 或 https:// 开头。";
        if (!TryNormalizeUrl(gatewayBaseUrl, out var gateway))
            return "视频网关地址无效，需以 http:// 或 https:// 开头。";
        if (string.IsNullOrWhiteSpace(rootFolderName))
            return "数据根目录不能为空。";

        ApiBaseUrl = api;
        GatewayBaseUrl = gateway;
        RootFolderName = rootFolderName.Trim();
        //仅外部节点模式（有效地址来自设置页）立即生效；内置模式继续使用仓库 config
        if (!IsEndpointFromRepository) ResetEffectiveEndpointsToSettings();

        return Persist() ? null : "保存失败：无法写入配置文件。";
    }

    /// <summary>
    /// 仅保存主题选择，其余配置沿用当前内存值；写入失败不抛异常，主题切换仍即时生效。
    /// </summary>
    public static void SaveTheme(bool isDarkMode)
    {
        IsDarkMode = isDarkMode;
        Persist();
    }

    /// <summary>库名是否已被其他库占用（忽略大小写）</summary>
    public static bool LibraryNameExists(string name, string? exceptId = null)
    {
        var value = name?.Trim() ?? string.Empty;
        return libraries.Any(lib =>
            !string.Equals(lib.Id, exceptId, StringComparison.Ordinal) &&
            string.Equals(lib.Name, value, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>新增本地库并设为激活库</summary>
    public static void AddLibrary(LocalLibrary library)
    {
        libraries.Add(library);
        ActiveLibraryId = library.Id;
        Persist();
    }

    /// <summary>重命名本地库（只改展示名与 manifest 名称，不动磁盘目录）</summary>
    public static void RenameLibrary(LocalLibrary library, string name)
    {
        library.Name = name.Trim();
        Persist();
    }

    /// <summary>移除本地库配置；删掉激活库时回落到剩余的第一个</summary>
    public static void RemoveLibrary(string id)
    {
        libraries.RemoveAll(lib => string.Equals(lib.Id, id, StringComparison.Ordinal));
        if (string.Equals(ActiveLibraryId, id, StringComparison.Ordinal))
            ActiveLibraryId = libraries.FirstOrDefault()?.Id;
        Persist();
    }

    /// <summary>记录激活库；与当前值相同则不写文件</summary>
    public static void SetActiveLibrary(string id)
    {
        if (string.Equals(ActiveLibraryId, id, StringComparison.Ordinal)) return;
        ActiveLibraryId = id;
        Persist();
    }

    /// <summary>发布成功后回写该库的最近发布状态</summary>
    public static void SaveLibraryPublishState(LocalLibrary library)
    {
        Persist();
    }

    /// <summary>保存本地库列表（改名、发布目标等字段由调用方先写入对象）</summary>
    public static void SaveLibraries() => Persist();

    /// <summary>保存订阅集合（增删、状态变更、别名修改后调用）</summary>
    public static void SaveSubscriptions(IEnumerable<IpnsSubscription> items)
    {
        Subscriptions = items.ToList();
        Persist();
    }

    /// <summary>保存定时更新设置；非法间隔回落到默认值</summary>
    public static void SaveAutoUpdate(bool enabled, int intervalMinutes)
    {
        AutoUpdateEnabled = enabled;
        AutoUpdateIntervalMinutes = AutoUpdateIntervals.Contains(intervalMinutes)
            ? intervalMinutes
            : DefaultAutoUpdateIntervalMinutes;
        Persist();
    }

    /// <summary>把当前内存配置整体写回 settings.json，失败静默（界面偏好不应阻断主流程）</summary>
    static bool Persist()
    {
        lock (persistLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigFilePath)!);
                var data = new AppSettingsData
                {
                    ApiBaseUrl = ApiBaseUrl,
                    GatewayBaseUrl = GatewayBaseUrl,
                    RootFolderName = RootFolderName,
                    IsDarkMode = IsDarkMode,
                    Libraries = libraries.ToList(),
                    ActiveLibraryId = ActiveLibraryId,
                    Subscriptions = Subscriptions.ToList(),
                    AutoUpdateEnabled = AutoUpdateEnabled,
                    AutoUpdateIntervalMinutes = AutoUpdateIntervalMinutes,
                    BackupFolder = string.IsNullOrWhiteSpace(BackupFolderName) ? null : BackupFolderName,
                    DownloadFolder = string.IsNullOrWhiteSpace(DownloadFolderName) ? null : DownloadFolderName,
                    UploadFolder = string.IsNullOrWhiteSpace(UploadFolderName) ? null : UploadFolderName,
                    ContinuousPlayback = ContinuousPlayback,
                    FilterBarExpanded = FilterBarExpanded,
                    AuthorName = AuthorName
                };
                //临时文件 + 原子替换，避免并发写入或中途失败留下损坏的 settings.json
                var tempPath = ConfigFilePath + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(data, jsonOptions));
                File.Move(tempPath, ConfigFilePath, overwrite: true);
                return true;
            }
            catch (Exception e)
            {
                AppLog.Error(e, "保存配置失败");
                return false;
            }
        }
    }

    /// <summary>校验并保存备份位置：空值恢复默认；目录须可创建且可写</summary>
    /// <returns>成功返回 null，失败返回可直接展示的错误信息</returns>
    public static string? TrySaveBackupFolder(string? folder)
    {
        var value = folder?.Trim() ?? string.Empty;
        if (value.Length == 0)
        {
            BackupFolderName = string.Empty;
            return Persist() ? null : "保存失败：无法写入配置文件。";
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(value, AppContext.BaseDirectory);
        }
        catch (Exception)
        {
            return "备份位置路径无效，请重新选择。";
        }

        try
        {
            Directory.CreateDirectory(fullPath);
            //实际写一次探测文件，确认目录可写（网络盘只读等情况会在这里失败）
            var probe = Path.Combine(fullPath, ".write-test");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "校验备份位置失败");
            return $"备份位置不可写：{e.Message}";
        }

        BackupFolderName = fullPath;
        return Persist() ? null : "保存失败：无法写入配置文件。";
    }

    /// <summary>规范化地址：去除首尾空白与末尾斜杠，仅接受 http/https 绝对地址</summary>
    public static bool TryNormalizeUrl(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;

        normalized = value.Trim().TrimEnd('/');
        return true;
    }
}

/// <summary>settings.json 的数据结构</summary>
public sealed class AppSettingsData
{
    public string? ApiBaseUrl { get; set; }

    public string? GatewayBaseUrl { get; set; }

    /// <summary>数据根目录</summary>
    public string? RootFolderName { get; set; }

    /// <summary>老配置字段：仅迁移时读取，新版本不再写回</summary>
    public string? DatabaseFileName { get; set; }

    public bool? IsDarkMode { get; set; }

    /// <summary>老配置字段：仅迁移时读取，新版本不再写回</summary>
    public string? RepositoryName { get; set; }

    /// <summary>老配置字段：仅迁移时读取，新版本不再写回</summary>
    public string? PublishKeyName { get; set; }

    /// <summary>本地库注册表</summary>
    public List<LocalLibrary>? Libraries { get; set; }

    /// <summary>上次激活的本地库 Id</summary>
    public string? ActiveLibraryId { get; set; }

    public List<IpnsSubscription>? Subscriptions { get; set; }

    public bool? AutoUpdateEnabled { get; set; }

    public int? AutoUpdateIntervalMinutes { get; set; }

    /// <summary>备份位置；空表示使用程序目录下的 Backup</summary>
    public string? BackupFolder { get; set; }

    /// <summary>上次下载成功的目录；空表示未记录</summary>
    public string? DownloadFolder { get; set; }

    /// <summary>上次上传选择的目录；空表示未记录</summary>
    public string? UploadFolder { get; set; }

    /// <summary>连播偏好；空（老配置）表示默认开启</summary>
    public bool? ContinuousPlayback { get; set; }

    /// <summary>首页筛选栏展开状态；空（老配置）表示默认展开</summary>
    public bool? FilterBarExpanded { get; set; }

    /// <summary>分享署名；空表示不署名</summary>
    public string? AuthorName { get; set; }
}
