using System.Text.Json;
using System.Text.Json.Serialization;

namespace IPFSMediaLibrary.Node;

/// <summary>本程序的节点模式（启动时生效）</summary>
public enum IpfsNodeMode
{
    /// <summary>先探测外部节点，没有则按配置启动内置节点</summary>
    Auto,
    /// <summary>只使用外部节点，永不启动内置节点</summary>
    External,
    /// <summary>只使用内置节点，检测到外部节点时按冲突策略阻止启动</summary>
    Managed
}

/// <summary>节点运行状态</summary>
public enum IpfsNodeState
{
    /// <summary>未找到 ipfs.exe</summary>
    ExecutableMissing,
    /// <summary>已停止</summary>
    Stopped,
    /// <summary>启动中</summary>
    Starting,
    /// <summary>本程序启动的内置节点正在运行</summary>
    RunningManaged,
    /// <summary>检测到外部节点正在运行</summary>
    RunningExternal,
    /// <summary>停止中</summary>
    Stopping,
    /// <summary>启动失败或异常退出</summary>
    Failed
}

/// <summary>仓库检查结果</summary>
public enum RepositoryState
{
    /// <summary>目录不存在</summary>
    Missing,
    /// <summary>目录为空</summary>
    Empty,
    /// <summary>可使用现有仓库</summary>
    Usable,
    /// <summary>repo.lock 被占用</summary>
    Locked,
    /// <summary>仓库版本需要迁移</summary>
    NeedsMigration,
    /// <summary>不是有效的 IPFS 仓库</summary>
    Invalid,
    /// <summary>正被其他节点使用</summary>
    ExternalInUse,
    /// <summary>目录不可写</summary>
    Unwritable
}

/// <summary>仓库检查结果：状态、可读提示与展示用信息</summary>
/// <param name="State">检查结论</param>
/// <param name="Message">可直接展示的说明</param>
/// <param name="PeerId">仓库身份 PeerID</param>
/// <param name="RepoSize">已用字节数</param>
/// <param name="StorageMax">容量上限字节数</param>
/// <param name="Warning">非阻断性警告（如网络盘）</param>
public sealed record RepositoryCheckResult(
    RepositoryState State,
    string Message,
    string? PeerId = null,
    long? RepoSize = null,
    long? StorageMax = null,
    string? Warning = null);

/// <summary>检测到的外部节点信息</summary>
/// <param name="PeerId">外部节点 PeerID，读不到时为空字符串</param>
/// <param name="ApiBaseUrl">探测成功的 API 地址，仅探测到进程时为空字符串</param>
/// <param name="ProcessId">进程 Id，未探测到进程时为 null</param>
/// <param name="IsManagedByThisApp">是否为本程序启动的节点</param>
public sealed record ExternalNodeInfo(
    string PeerId,
    string ApiBaseUrl,
    int? ProcessId,
    bool IsManagedByThisApp);

/// <summary>运行期有效连接地址：内置模式来自仓库 config，外部模式来自 settings.json</summary>
public sealed record EffectiveEndpoints(string ApiBaseUrl, string GatewayBaseUrl, string Source);

/// <summary>
/// Node\node.json：本程序的节点设置与仓库指针（不是 kubo 的 config）。
/// 键名与 settings.json 一致使用 PascalCase；该文件是节点设置的唯一来源。
/// </summary>
public sealed class NodeSettings
{
    /// <summary>默认仓库指针：相对 Node 目录解析，指向程序目录\Repo</summary>
    public const string DefaultRepositoryPath = @"..\Repo";

    /// <summary>Auto / External / Managed，大小写不敏感，非法值回退 Auto</summary>
    public string Mode { get; set; } = nameof(IpfsNodeMode.Auto);

    /// <summary>ipfs.exe 路径；空表示按约定顺序自动查找</summary>
    public string ExecutablePath { get; set; } = string.Empty;

    /// <summary>仓库路径；相对路径按 Node 目录解析</summary>
    public string RepositoryPath { get; set; } = DefaultRepositoryPath;

    /// <summary>程序启动后自动启动内置节点（仅无外部节点且仓库可用时）</summary>
    public bool AutoStart { get; set; } = true;

    /// <summary>程序退出时停止本程序启动的节点</summary>
    public bool StopOnExit { get; set; } = true;

    /// <summary>启动 daemon 时追加 --enable-gc（与 IPFS Desktop 默认行为一致）</summary>
    public bool EnableGc { get; set; } = true;

    /// <summary>登录时自动启动程序（写入当前用户 Run 项）</summary>
    public bool StartWithWindows { get; set; }

    /// <summary>由自启拉起时不显示主窗口，直接进入托盘</summary>
    public bool StartMinimizedToTray { get; set; } = true;

    /// <summary>点击关闭按钮时隐藏到托盘，托盘退出才真正结束</summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>解析后的节点模式</summary>
    [JsonIgnore]
    public IpfsNodeMode ModeKind => ParseMode(Mode);

    /// <summary>解析节点模式文本，非法值回退 Auto</summary>
    public static IpfsNodeMode ParseMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "external" => IpfsNodeMode.External,
        "managed" => IpfsNodeMode.Managed,
        _ => IpfsNodeMode.Auto
    };

    /// <summary>模式枚举转回配置文件文本</summary>
    public static string ToModeText(IpfsNodeMode mode) => mode switch
    {
        IpfsNodeMode.External => nameof(IpfsNodeMode.External),
        IpfsNodeMode.Managed => nameof(IpfsNodeMode.Managed),
        _ => nameof(IpfsNodeMode.Auto)
    };

    /// <summary>复制一份：界面修改后整体提交，避免未保存的改动直接污染运行配置</summary>
    public NodeSettings Clone() => (NodeSettings)MemberwiseClone();

    /// <summary>修正非法或空值，保证内存配置始终可用</summary>
    public NodeSettings Normalize()
    {
        Mode = ToModeText(ParseMode(Mode));
        ExecutablePath = ExecutablePath?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(RepositoryPath)) RepositoryPath = DefaultRepositoryPath;
        RepositoryPath = RepositoryPath.Trim();
        return this;
    }

    /// <summary>读取 node.json；文件不存在返回默认值，损坏时保留备份并回退默认值</summary>
    /// <param name="path">配置文件完整路径</param>
    /// <param name="warning">回退或背景提示</param>
    public static NodeSettings Load(string path, out string? warning)
    {
        warning = null;
        if (!File.Exists(path)) return new NodeSettings();
        try
        {
            var parsed = JsonSerializer.Deserialize<NodeSettings>(File.ReadAllText(path));
            if (parsed == null)
            {
                warning = "节点配置内容为空，已回退默认值。";
                return new NodeSettings();
            }
            return parsed.Normalize();
        }
        catch (Exception e)
        {
            AppLog.Error(e, "读取节点配置失败，已回退默认值");
            TryBackupCorrupted(path);
            warning = "节点配置损坏，已回退默认值；原文件已另存为 node.json.bak。";
            return new NodeSettings();
        }
    }

    /// <summary>损坏时复制一份备份，不静默覆盖原文件</summary>
    static void TryBackupCorrupted(string path)
    {
        try
        {
            File.Copy(path, path + ".bak", overwrite: true);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "备份损坏的节点配置失败");
        }
    }
}
