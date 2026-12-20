using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.ObjectModel;
using System.ComponentModel;

namespace IPFSMediaLibrary.ViewModels;

/// <summary>
/// 页面视图模型公共基类：统一忙碌状态、初始化约定与幂等释放，
/// 并持有页面共享依赖（状态日志、对话框）。
/// 仅页面（Home/Detail/Settings）继承；Shell、子项与共享状态 VM 不是页面，不要继承。
/// </summary>
public abstract partial class PageViewModelBase(PageContext context) : ObservableObject, IDisposable
{
    /// <summary>共享的状态与日志服务，XAML 绑定 Log.Status / Log.LogEntries</summary>
    /// <remarks>应用级共享对象，页面 <see cref="Dispose"/> 不得释放它</remarks>
    public IStatusLogService Log { get; } = context.Log;

    /// <summary>共享的对话框服务</summary>
    protected IDialogService Dialogs { get; } = context.Dialogs;

    /// <summary>页面正在执行耗时操作，派生类在 <see cref="OnBusyChanged"/> 中刷新命令可用性</summary>
    [ObservableProperty]
    private bool isBusy;

    /// <summary>防止窗口关闭与出栈两条路径重复释放</summary>
    protected bool disposed;

    /// <summary>进入页面时加载数据，由导航方在 Navigate 之后调用</summary>
    public abstract Task InitializeAsync();

    partial void OnIsBusyChanged(bool value) => OnBusyChanged(value);

    /// <summary>忙碌状态变化钩子（源生成的钩子方法在基类，派生类通过此虚方法响应）</summary>
    protected virtual void OnBusyChanged(bool isBusy) { }

    public virtual void Dispose() => disposed = true;
}

/// <summary>
/// 状态与日志的契约：页面状态行与诊断列表绑定它，
/// 业务层也通过它上报状态与进度。
/// </summary>
public interface IStatusLogService : INotifyPropertyChanged
{
    /// <summary>最近一次状态文本</summary>
    string Status { get; }

    /// <summary>按时间顺序显示的日志行（已带时间前缀）</summary>
    ObservableCollection<string> LogEntries { get; }

    /// <summary>全部日志行按系统换行拼接</summary>
    string AllText { get; }

    /// <summary>供业务层上报进度的节流接口</summary>
    IProgress<string> Progress { get; }

    /// <summary>只改状态栏，不写日志</summary>
    void SetStatus(string message);

    /// <summary>追加一条日志，同时把状态栏更新为该消息</summary>
    void Append(string message);

    /// <summary>仅追加一条日志行，不修改状态栏（供后台发布等不抢占前台进度的场景使用）</summary>
    void AppendLog(string message);
}

/// <summary>
/// 视图相关交互的抽象：选择文件夹/文件与确认框。
/// 由视图层实现，视图模型只依赖此接口。
/// </summary>
public interface IDialogService
{
    /// <summary>选择文件夹，取消时返回 null；suggestedFolder 存在时作为起始位置</summary>
    Task<string?> PickFolderAsync(string title, string? suggestedFolder = null);

    /// <summary>选择多个文件夹，取消时返回空集合；suggestedFolder 存在时作为起始位置</summary>
    Task<IReadOnlyList<string>> PickFoldersAsync(string title, string? suggestedFolder = null);

    /// <summary>选择视频文件，取消时返回 null</summary>
    Task<string?> PickVideoFileAsync(string title);

    /// <summary>选择指定类型的文件，取消时返回 null；suggestedFile 存在时定位到其所在目录</summary>
    Task<string?> PickFileAsync(string title, string filterName, IReadOnlyList<string> patterns,
        string? suggestedFile = null);

    /// <summary>多选指定类型的文件，取消时返回空集合</summary>
    Task<IReadOnlyList<string>> PickFilesAsync(string title, string filterName, IReadOnlyList<string> patterns);

    /// <summary>手动备份选项对话框：复选框「包含日志」；取消时返回 null</summary>
    Task<BackupSnapshotOptions?> PromptSnapshotOptionsAsync(string title, string message);

    /// <summary>导入密钥的选择框：选择密钥文件或整个密钥备份目录；取消时返回 null</summary>
    Task<KeyImportSelection?> PickKeyImportAsync();

    /// <summary>
    /// JSON 文本文本编辑对话框：用于修改仓库 config，取消时返回 null。
    /// </summary>
    /// <param name="title">窗口标题</param>
    /// <param name="filePath">文件路径（只读展示）</param>
    /// <param name="json">初始文本</param>
    Task<string?> EditJsonAsync(string title, string filePath, string json);

    /// <summary>确认对话框</summary>
    Task<bool> ConfirmAsync(string title, string message);

    /// <summary>
    /// 单行文本输入对话框：用于新建 IPNS 密钥等命名场景，取消时返回 null。
    /// </summary>
    /// <param name="title">窗口标题</param>
    /// <param name="message">说明文字</param>
    /// <param name="initialValue">初始值</param>
    /// <param name="validate">校验函数：返回 null 表示通过，否则返回错误提示</param>
    Task<string?> PromptAsync(string title, string message, string initialValue, Func<string, string?> validate);

    /// <summary>
    /// 本地库编辑对话框：名称输入 + 可选发布密钥下拉。
    /// <paramref name="publishKeyOptions"/> 为空时只显示名称（用于重命名）。
    /// </summary>
    /// <param name="title">窗口标题</param>
    /// <param name="initialName">初始库名</param>
    /// <param name="initialPublishKeyName">初始发布密钥；不显示密钥时忽略</param>
    /// <param name="publishKeyOptions">可选密钥名</param>
    /// <param name="validateName">库名校验：返回 null 表示合法，否则返回错误提示</param>
    /// <returns>用户取消时返回 null</returns>
    Task<LibraryEditResult?> EditLibraryAsync(
        string title,
        string initialName,
        string? initialPublishKeyName,
        IReadOnlyList<string> publishKeyOptions,
        Func<string, string?>? validateName);

    /// <summary>编辑专辑分类、年份、标签与简介；取消时返回 null</summary>
    Task<AlbumEditResult?> EditAlbumAsync(AlbumEditRequest request);

    /// <summary>复制文本到系统剪贴板</summary>
    Task CopyToClipboardAsync(string text);

    /// <summary>显示微信赞赏码，供用户自愿支持开发</summary>
    Task ShowRewardCodeAsync();
}

/// <summary>本地库编辑结果：库名称与发布密钥（未显示密钥时为 null）</summary>
public sealed record LibraryEditResult(string Name, string? PublishKeyName);

/// <summary>手动备份选项：是否包含日志</summary>
public sealed record BackupSnapshotOptions(bool IncludeLogs);

/// <summary>导入密钥的选择结果：文件列表或备份目录二选一</summary>
public sealed record KeyImportSelection(IReadOnlyList<string>? Files, string? Directory);

/// <summary>专辑元数据编辑请求：当前值及可选项</summary>
public sealed record AlbumEditRequest(
    string AlbumName,
    string Category,
    int? Year,
    string Description,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string> TagSuggestions);

/// <summary>专辑元数据编辑结果</summary>
public sealed record AlbumEditResult(
    string Category,
    int? Year,
    string Description,
    IReadOnlyList<string> Tags);

/// <summary>
/// 页面共享依赖：由组合根创建一次，传给每个页面。
/// 基类持有后对派生类与 XAML 暴露，页面构造函数只需声明自己特有的依赖。
/// </summary>
public sealed class PageContext(IStatusLogService log, IDialogService dialogs)
{
    /// <summary>状态与日志服务，页面状态行与诊断列表绑定它</summary>
    public IStatusLogService Log { get; } = log;

    /// <summary>对话框服务：选文件、确认等</summary>
    public IDialogService Dialogs { get; } = dialogs;
}
