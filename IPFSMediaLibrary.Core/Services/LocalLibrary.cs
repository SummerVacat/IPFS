using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace IPFSMediaLibrary;

/// <summary>
/// 本地库配置记录：身份（Id）、展示名、发布密钥与最近一次发布状态。
/// 真正的数据库是 <see cref="DatabaseFilePath"/> 指向的 IPFSData.db，
/// 运行期对象是 LibraryService 按库懒创建的 IPFSService。
/// 磁盘目录使用创建后不变的 Id，改名不会搬动文件。
/// </summary>
public sealed class LocalLibrary : INotifyPropertyChanged
{
    /// <summary>库目录内的数据库文件名（发布协议固定名，不随库名变化）</summary>
    public const string DatabaseFileName = DatabaseManifest.DatabaseFileName;
    string name = string.Empty;
    string publishKeyName = AppConfig.DefaultPublishKeyName;
    string? lastPublishedCid;
    string? lastPublishedAt;
    bool publishPending;
    bool isPublishing;

    /// <summary>库身份：GUID 的 32 位十六进制，创建后不变，也是磁盘目录名</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>展示名，同时作为发布 manifest 的 Name；库之间唯一（忽略大小写）</summary>
    public string Name
    {
        get => name;
        set => Set(ref name, value);
    }

    /// <summary>该库上传/删除后发布到哪个 IPNS 密钥</summary>
    public string PublishKeyName
    {
        get => publishKeyName;
        set => Set(ref publishKeyName, value);
    }

    /// <summary>最近一次成功发布的库目录 CID，仅用于展示与删库时解除固定</summary>
    public string? LastPublishedCid
    {
        get => lastPublishedCid;
        set => Set(ref lastPublishedCid, value);
    }

    /// <summary>最近一次成功发布时间</summary>
    public string? LastPublishedAt
    {
        get => lastPublishedAt;
        set => Set(ref lastPublishedAt, value);
    }

    /// <summary>数据库是否有尚未发布到 IPNS 的变更；持久化到 settings.json，供启动/节点就绪后补发</summary>
    public bool PublishPending
    {
        get => publishPending;
        set => Set(ref publishPending, value);
    }

    /// <summary>当前是否正在执行发布（运行期瞬态，不持久化）</summary>
    [JsonIgnore]
    public bool IsPublishing
    {
        get => isPublishing;
        set => Set(ref isPublishing, value);
    }

    /// <summary>创建时间（ISO 8601），左栏按它升序排列</summary>
    public string CreatedAt { get; set; } = DateTimeOffset.Now.ToString("O");

    /// <summary>
    /// 仅迁移使用：老版本数据库的完整路径。复制失败时保留它以便本次仍能启动，
    /// 下次启动重试迁移；迁移成功后清空。界面不暴露。
    /// </summary>
    public string? LegacyDatabasePath { get; set; }

    /// <summary>库目录：Data/Local/&lt;Id&gt;</summary>
    [JsonIgnore]
    public string DirectoryPath => Path.Combine(AppConfig.LibrariesDirectory, Id);

    /// <summary>数据库完整路径；迁移未完成时临时指向老文件</summary>
    [JsonIgnore]
    public string DatabaseFilePath => string.IsNullOrWhiteSpace(LegacyDatabasePath)
        ? Path.Combine(DirectoryPath, DatabaseFileName)
        : LegacyDatabasePath!;

    /// <summary>该库的发布暂存目录：Data/Publish/&lt;Id&gt;</summary>
    [JsonIgnore]
    public string PublishDirectoryPath => Path.Combine(AppConfig.RootFolder, "Publish", Id);

    /// <summary>设置页展示的发布状态；发布时间转成本地时区显示到分钟</summary>
    [JsonIgnore]
    public string PublishStateText
    {
        get
        {
            if (IsPublishing) return "正在发布…";
            if (PublishPending) return "等待发布";
            return string.IsNullOrWhiteSpace(LastPublishedCid)
                ? "尚未发布"
                : $"最近发布：{FormatPublishedAt(LastPublishedAt)}";
        }
    }

    /// <summary>历史数据存的是 ISO 8601（O 格式），显示时转本地时间，避免出现小数秒与时区偏移</summary>
    static string FormatPublishedAt(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "未知时间";
        return DateTimeOffset.TryParse(value, out var at)
            ? at.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : value;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>赋值并在值变化时通知（发布状态同时通知展示文本）</summary>
    bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        if (propertyName is nameof(LastPublishedCid) or nameof(LastPublishedAt)
            or nameof(PublishPending) or nameof(IsPublishing))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PublishStateText)));
        return true;
    }
}
