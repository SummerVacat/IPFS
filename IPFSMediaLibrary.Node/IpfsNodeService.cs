using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IPFSMediaLibrary.Node;

/// <summary>
/// 内置节点管理：定位 ipfs.exe、读写 Node\node.json、检查仓库、探测外部节点、
/// 启停本程序启动的 daemon、读写仓库 config，并解析运行期有效 API/网关地址。
/// 原则：不自动初始化仓库、不停止或修改外部节点、检查过程只读。
/// </summary>
public sealed partial class IpfsNodeService : INodeStatus, IDisposable
{
    /// <summary>API 探测超时</summary>
    const int ProbeTimeoutMs = 1500;
    /// <summary>离线 ipfs 命令超时</summary>
    const int RepoCommandTimeoutMs = 8000;
    /// <summary>离线 repo gc 超时：清理可能耗时较长</summary>
    const int OfflineGcTimeoutMs = 10 * 60_000;
    /// <summary>daemon 启动后等待 API 就绪的快速等待时长；超时不杀进程，改为后台继续等待</summary>
    const int StartTimeoutMs = 45000;
    /// <summary>日志缓冲条数</summary>
    const int LogTailLimit = 200;
    /// <summary>异常退出后的自动重启次数上限</summary>
    const int AutoRestartLimit = 3;
    /// <summary>节点日志滚动阈值（字节）</summary>
    const long NodeLogMaxBytes = 2 * 1024 * 1024;

    static readonly JsonSerializerOptions jsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    readonly SemaphoreSlim operationGate = new(1, 1);
    readonly object stateGate = new();
    readonly object logGate = new();
    readonly object logFileGate = new();
    readonly List<string> logTail = [];
    readonly HttpClient http = new() { Timeout = TimeSpan.FromMilliseconds(ProbeTimeoutMs) };

    NodeSettings settings;
    Process? managedProcess;
    IpfsNodeState state = IpfsNodeState.Stopped;
    string? lastError;
    DateTimeOffset? startedAt;
    int? managedProcessId;
    /// <summary>本次内置节点实际使用的 API 地址：重启或修改 config 后仍用于关闭旧实例</summary>
    string? runningApiBaseUrl;
    /// <summary>启动后 API 未就绪时的后台等待令牌</summary>
    CancellationTokenSource? startupWaitCts;
    /// <summary>自动重启的延迟令牌</summary>
    CancellationTokenSource? autoRestartCts;
    /// <summary>连续自动重启次数</summary>
    int autoRestartAttempts;
    /// <summary>用户主动停止后禁止自动重启</summary>
    bool autoRestartSuppressed;
    /// <summary>本次启动的 daemon 就绪信号：stdout 出现 "Daemon is ready" 时完成</summary>
    TaskCompletionSource? daemonReadySignal;
    bool stopping;
    bool disposed;

    /// <summary>节点状态变化（可能在后台线程触发，界面需切回 UI 线程）</summary>
    public event EventHandler? StateChanged;

    /// <summary>daemon 输出的一行文本</summary>
    public event EventHandler<string>? LogReceived;

    /// <summary>IPNS 密钥新建或删除后触发，供节点页与设置页刷新</summary>
    public event EventHandler? KeysChanged;

    public IpfsNodeService()
    {
        settings = NodeSettings.Load(SettingsFilePath, out var warning);
        StartupWarning = warning;
        EnsureWritableRepositoryPath();
        if (settings.ModeKind == IpfsNodeMode.Managed)
            ApplyRepositoryEndpointsFromDisk();
        else
            AppConfig.ResetEffectiveEndpointsToSettings();
    }

    /// <summary>Node 目录：与 ipfs.exe、node.json 同级</summary>
    public static string NodeDirectory => Path.Combine(AppContext.BaseDirectory, "Node");

    /// <summary>节点配置指针文件：Node\node.json</summary>
    public static string SettingsFilePath => Path.Combine(NodeDirectory, "node.json");

    /// <summary>节点日志文件：程序根目录\Log\node.log，包含 daemon 输出、启动与退出记录</summary>
    public static string NodeLogFilePath => Path.Combine(AppConfig.LogDirectory, "node.log");

    /// <summary>启动时的配置提示（例如配置损坏已回退），无提示时为 null</summary>
    public string? StartupWarning { get; }

    /// <summary>当前节点设置（修改请走 <see cref="SaveSettings"/>）</summary>
    public NodeSettings Settings => settings;

    /// <summary>当前状态</summary>
    public IpfsNodeState State
    {
        get { lock (stateGate) return state; }
    }

    /// <summary>节点是否已就绪（内置或外部节点正在提供 API）</summary>
    public bool IsReady => State is IpfsNodeState.RunningManaged or IpfsNodeState.RunningExternal;

    /// <summary>本程序启动的 daemon 进程 Id</summary>
    public int? ManagedProcessId
    {
        get { lock (stateGate) return managedProcessId; }
    }

    /// <summary>本次启动时间</summary>
    public DateTimeOffset? StartedAt
    {
        get { lock (stateGate) return startedAt; }
    }

    /// <summary>最近一次错误的可读说明</summary>
    public string? LastError
    {
        get { lock (stateGate) return lastError; }
    }

    /// <summary>是否有等待执行的自动重启（此时“停止”可用于取消重启）</summary>
    public bool IsAutoRestartPending => autoRestartCts != null;

    /// <summary>最近若干行 daemon 输出</summary>
    public IReadOnlyList<string> LogTail
    {
        get { lock (logGate) return logTail.ToArray(); }
    }

    #region 路径解析

    /// <summary>按配置与约定顺序定位 ipfs.exe；找不到返回 null</summary>
    public string? ResolveExecutablePath()
    {
        var configured = settings.ExecutablePath?.Trim() ?? string.Empty;
        if (configured.Length > 0)
        {
            try
            {
                var candidate = Path.IsPathRooted(configured)
                    ? configured
                    : Path.GetFullPath(configured, NodeDirectory);
                if (File.Exists(candidate)) return candidate;
            }
            catch (Exception e)
            {
                AppLog.Error(e, "解析节点程序路径失败");
            }
        }

        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "ipfs.exe"),
            Path.Combine(NodeDirectory, "ipfs.exe"),
            Path.Combine(NodeDirectory, "ipfs", "ipfs.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>解析仓库绝对路径：相对路径按 Node 目录解析</summary>
    public string ResolveRepositoryPath()
    {
        try
        {
            return Path.GetFullPath(settings.RepositoryPath, NodeDirectory);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "解析仓库路径失败，回退默认路径");
            return Path.GetFullPath(NodeSettings.DefaultRepositoryPath, NodeDirectory);
        }
    }

    /// <summary>当前仓库 config 的完整路径</summary>
    public string GetRepositoryConfigPath() => Path.Combine(ResolveRepositoryPath(), "config");

    /// <summary>默认仓库位于不可写目录时，回退到用户目录并写回 node.json</summary>
    void EnsureWritableRepositoryPath()
    {
        var isDefault = string.Equals(settings.RepositoryPath, NodeSettings.DefaultRepositoryPath,
            StringComparison.OrdinalIgnoreCase);
        if (!isDefault) return;
        if (CanCreateFileIn(AppContext.BaseDirectory)) return;

        var fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "IPFSMediaLibrary", "Repo");
        settings.RepositoryPath = fallback;
        PersistSettings();
    }

    #endregion

    #region 设置读写

    /// <summary>保存节点设置：规范化、备份并原子替换 node.json；返回 null 表示成功</summary>
    public string? SaveSettings(NodeSettings value)
    {
        var normalized = (value ?? new NodeSettings()).Normalize();
        settings = normalized;
        var error = PersistSettings();

        if (normalized.ModeKind == IpfsNodeMode.Managed && State != IpfsNodeState.RunningManaged)
            ApplyRepositoryEndpointsFromDisk();
        else if (normalized.ModeKind != IpfsNodeMode.Managed && State != IpfsNodeState.RunningManaged)
            AppConfig.ResetEffectiveEndpointsToSettings();

        RaiseStateChanged();
        return error;
    }

    string? PersistSettings()
    {
        try
        {
            Directory.CreateDirectory(NodeDirectory);
            if (File.Exists(SettingsFilePath))
            {
                try
                {
                    File.Copy(SettingsFilePath, SettingsFilePath + ".bak", overwrite: true);
                }
                catch (Exception e)
                {
                    AppLog.Error(e, "备份节点配置失败");
                }
            }

            var temp = SettingsFilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, jsonOptions), new UTF8Encoding(false));
            File.Move(temp, SettingsFilePath, overwrite: true);
            return null;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "保存节点配置失败");
            return $"保存节点配置失败：{e.Message}";
        }
    }

    #endregion

    #region 仓库检查

    /// <summary>检查仓库是否可用；只读，不初始化、不迁移、不删除 repo.lock</summary>
    public async Task<RepositoryCheckResult> InspectRepositoryAsync(string repositoryPath, CancellationToken token = default)
    {
        string path;
        try
        {
            path = Path.GetFullPath(repositoryPath);
        }
        catch (Exception)
        {
            return new RepositoryCheckResult(RepositoryState.Invalid, "仓库路径无效。");
        }

        if (!Directory.Exists(path))
            return new RepositoryCheckResult(RepositoryState.Missing, "目录不存在，可以在此新建仓库。");

        if (!CanCreateFileIn(path))
            return new RepositoryCheckResult(RepositoryState.Unwritable,
                "目录不可写，无法在该位置运行仓库。请换一个目录，或使用用户目录兜底。");

        if (!Directory.EnumerateFileSystemEntries(path).Any())
            return new RepositoryCheckResult(RepositoryState.Empty, "目录为空，可以在此新建仓库。");

        var configPath = Path.Combine(path, "config");
        if (!File.Exists(configPath))
            return new RepositoryCheckResult(RepositoryState.Invalid,
                "目录不是有效的 IPFS 仓库（缺少 config），程序不会原地初始化。");

        string peerId;
        try
        {
            var config = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject;
            peerId = config?["Identity"]?["PeerID"]?.ToString() ?? string.Empty;
            var privKey = config?["Identity"]?["PrivKey"]?.ToString();
            if (string.IsNullOrWhiteSpace(peerId) || string.IsNullOrWhiteSpace(privKey))
                return new RepositoryCheckResult(RepositoryState.Invalid,
                    "仓库 config 缺少节点身份（Identity），不是有效仓库。");
        }
        catch (Exception)
        {
            return new RepositoryCheckResult(RepositoryState.Invalid, "仓库 config 不是合法 JSON。");
        }

        var warning = IsNetworkPath(path) ? "仓库位于网络盘或同步目录，锁冲突与损坏风险较高。" : null;
        var exe = ResolveExecutablePath();
        if (exe == null)
            return new RepositoryCheckResult(RepositoryState.Usable,
                "已完成文件检查；未找到 ipfs.exe，无法校验仓库版本与容量。", peerId, null, null, warning);

        var (code, output) = await RunIpfsAsync(exe, ["--repo-dir", path, "repo", "stat", "--enc=json"],
            RepoCommandTimeoutMs, token);
        if (code == 0)
        {
            TryReadRepoStat(output, out var size, out var max);
            var used = size is null ? string.Empty : $"已用 {FormatSize(size.Value)}，";
            return new RepositoryCheckResult(RepositoryState.Usable,
                $"可使用现有仓库（{used}PeerID {ShortPeerId(peerId)}）。", peerId, size, max, warning);
        }

        var text = output.ToLowerInvariant();
        if (text.Contains("no ipfs repo"))
            return new RepositoryCheckResult(RepositoryState.Invalid, "该目录不是有效的 IPFS 仓库。", peerId);
        if (text.Contains("migrat"))
            return new RepositoryCheckResult(RepositoryState.NeedsMigration,
                "仓库版本与当前 ipfs.exe 不匹配，需要迁移；程序不会自动迁移，建议更换对应版本的 ipfs.exe。", peerId);
        if (text.Contains("lock"))
            return new RepositoryCheckResult(RepositoryState.Locked,
                "仓库可能正被其他节点占用（repo.lock），请关闭占用程序后重试。", peerId, null, null, warning);

        return new RepositoryCheckResult(RepositoryState.Usable,
            "仓库文件检查通过，但 repo stat 未成功：" + FirstLine(output), peerId, null, null, warning);
    }

    /// <summary>在空目录初始化仓库；已存在内容时拒绝，避免覆盖用户数据</summary>
    public async Task<string?> CreateRepositoryAsync(CancellationToken token = default)
    {
        var exe = ResolveExecutablePath();
        if (exe == null) return "未找到 ipfs.exe，无法新建仓库。";

        var repo = ResolveRepositoryPath();
        var check = await InspectRepositoryAsync(repo, token);
        if (check.State is not (RepositoryState.Missing or RepositoryState.Empty))
            return "目标目录不是空目录，不能新建仓库；请改用现有仓库或另选目录。";

        try
        {
            Directory.CreateDirectory(repo);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "创建仓库目录失败");
            return $"创建仓库目录失败：{e.Message}";
        }

        var (code, output) = await RunIpfsAsync(exe, ["--repo-dir", repo, "init"], 60000, token);
        if (code != 0) return "初始化仓库失败：" + FirstLine(output);

        ApplyRepositoryEndpointsFromDisk();
        RaiseStateChanged();
        return null;
    }

    #endregion

    #region 仓库清理

    /// <summary>
    /// 离线清理未固定数据：节点未运行时直接执行 ipfs --repo-dir repo repo gc。
    /// 节点运行时请走 HTTP API（见 RepositoryService），避免与 daemon 争用仓库。
    /// </summary>
    public async Task<bool> CleanupRepositoryOfflineAsync(IProgress<string>? progress, CancellationToken token = default)
    {
        if (IsReady)
        {
            progress?.Report("节点正在运行，请使用在线方式清理未固定数据。");
            return false;
        }

        var exe = ResolveExecutablePath();
        if (exe == null)
        {
            progress?.Report("未找到 ipfs.exe，无法离线清理。");
            return false;
        }

        var repo = ResolveRepositoryPath();
        var check = await InspectRepositoryAsync(repo, token);
        if (check.State != RepositoryState.Usable)
        {
            progress?.Report("仓库当前不可用，无法离线清理：" + check.Message);
            return false;
        }

        progress?.Report("节点未运行，正在离线清理未固定数据…");
        var (code, output) = await RunIpfsAsync(exe, ["--repo-dir", repo, "repo", "gc"], OfflineGcTimeoutMs, token);
        if (code == 0)
        {
            WriteNodeLog("gc", $"离线清理完成：{repo}");
            progress?.Report("已清理未固定数据；被清理的内容本机不再提供。");
            return true;
        }

        var reason = FirstLine(output);
        WriteNodeLog("gc", $"离线清理失败（代码 {code}）：{reason}");
        progress?.Report($"离线清理失败：{reason}");
        return false;
    }

    #endregion

    #region 外部节点探测

    /// <summary>探测外部节点：先试 API，再试进程；没有发现返回 null</summary>
    public async Task<ExternalNodeInfo?> DetectExternalAsync(CancellationToken token = default)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(AppConfig.ApiBaseUrl)) candidates.Add(AppConfig.ApiBaseUrl);
        candidates.Add("http://127.0.0.1:5001");

        foreach (var api in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (await ProbeVersionAsync(api, token) == null) continue;

            var peerId = await ProbePeerIdAsync(api, token) ?? string.Empty;
            var processId = FindIpfsProcessId();
            var isManaged = managedProcess is { HasExited: false } process && processId == process.Id;
            return new ExternalNodeInfo(peerId, api, processId, isManaged);
        }

        var pid = FindIpfsProcessId();
        if (pid != null)
            return new ExternalNodeInfo(string.Empty, string.Empty, pid, managedProcessId == pid);
        return null;
    }

    /// <summary>外部节点已消失且本程序没有内置节点时，把状态恢复为已停止</summary>
    public void MarkStoppedIfIdle()
    {
        if (managedProcess is { HasExited: false }) return;
        if (State == IpfsNodeState.RunningExternal) SetState(IpfsNodeState.Stopped, null);
    }

    /// <summary>
    /// 结束上次运行遗留的节点进程：仅当该进程的可执行文件正是本程序配置的 ipfs.exe 时处理，
    /// 避免误杀其它 IPFS 程序的进程。返回 true 表示已结束，可以继续启动内置节点。
    /// </summary>
    bool TryTerminateLingeringProcess(ExternalNodeInfo external)
    {
        if (external.IsManagedByThisApp) return false;
        if (external.ProcessId is not int pid || pid <= 0) return false;
        var exe = ResolveExecutablePath();
        if (exe == null) return false;

        try
        {
            using var process = Process.GetProcessById(pid);
            //路径不同说明是其它 IPFS 程序（如 IPFS Desktop），保持外部节点语义，不结束
            if (!string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase))
                return false;

            WriteNodeLog("start", $"结束上次运行遗留的节点进程（PID {pid}）。");
            process.Kill(entireProcessTree: true);
            process.WaitForExit(3000);
            return true;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "结束遗留节点进程失败");
            return false;
        }
    }

    async Task<string?> ProbeVersionAsync(string apiBaseUrl, CancellationToken token)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(ProbeTimeoutMs);
            //kubo 的 RPC API 要求 POST，GET 会返回 405；统一按 POST 探测
            using var response = await http.PostAsync(new Uri(new Uri(apiBaseUrl), "/api/v0/version"), null, cts.Token);
            if (!response.IsSuccessStatusCode) return null;
            var json = await response.Content.ReadAsStringAsync(cts.Token);
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("Version", out var version)
                ? version.GetString() ?? string.Empty
                : string.Empty;
        }
        catch (Exception)
        {
            return null;
        }
    }

    async Task<string?> ProbePeerIdAsync(string apiBaseUrl, CancellationToken token)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(ProbeTimeoutMs);
            using var response = await http.PostAsync(new Uri(new Uri(apiBaseUrl), "/api/v0/id"), null, cts.Token);
            if (!response.IsSuccessStatusCode) return null;
            var json = await response.Content.ReadAsStringAsync(cts.Token);
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("ID", out var id) ? id.GetString() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    static int? FindIpfsProcessId()
    {
        foreach (var process in Process.GetProcessesByName("ipfs"))
        {
            try
            {
                if (process.MainModule?.FileName?.EndsWith("ipfs.exe", StringComparison.OrdinalIgnoreCase) == true)
                    return process.Id;
            }
            catch (Exception)
            {
                //无权读取其他用户进程时忽略
            }
            finally
            {
                process.Dispose();
            }
        }
        return null;
    }

    #endregion

    #region 启动、停止与重启

    /// <summary>启动内置节点；返回 null 表示成功，否则返回可直接展示的原因</summary>
    public async Task<string?> StartAsync(CancellationToken token = default)
    {
        //用户主动启动：解除抑制并重新计数自动重启
        autoRestartSuppressed = false;
        autoRestartAttempts = 0;
        CancelAutoRestart();

        await operationGate.WaitAsync(token);
        try
        {
            return await StartCoreAsync(token);
        }
        finally
        {
            operationGate.Release();
        }
    }

    async Task<string?> StartCoreAsync(CancellationToken token)
    {
        if (State == IpfsNodeState.RunningManaged || State == IpfsNodeState.Starting) return null;

        var exe = ResolveExecutablePath();
        if (exe == null)
        {
            SetState(IpfsNodeState.ExecutableMissing,
                "未找到 ipfs.exe。请将 ipfs.exe 放到程序目录\\Node 下，或在节点页指定路径。");
            return LastError;
        }

        SetState(IpfsNodeState.Starting, null);
        try
        {
            var external = await DetectExternalAsync(token);
            if (external is { IsManagedByThisApp: false } && TryTerminateLingeringProcess(external))
            {
                //上次运行遗留的节点已结束，重新探测后继续启动
                external = await DetectExternalAsync(token);
            }

            if (external is { IsManagedByThisApp: false })
            {
                var peer = string.IsNullOrWhiteSpace(external.PeerId) ? string.Empty : $"（PeerID {ShortPeerId(external.PeerId)}）";
                SetState(IpfsNodeState.RunningExternal,
                    $"检测到其他 IPFS 节点正在运行{peer}。为避免与 IPFS Desktop 冲突，已阻止启动内置节点。" +
                    "你可以继续使用该节点，或先关闭它再重试。");
                return LastError;
            }

            var repo = ResolveRepositoryPath();
            var check = await InspectRepositoryAsync(repo, token);
            if (check.State is not (RepositoryState.Usable or RepositoryState.Locked))
            {
                SetState(IpfsNodeState.Stopped, check.Message);
                return LastError;
            }

            var endpoints = await ReadEndpointsAsync(token);
            if (endpoints == null)
            {
                SetState(IpfsNodeState.Stopped,
                    "仓库 config 中缺少可解析的 Addresses.API / Addresses.Gateway，无法启动。请打开 config 文件检查。");
                return LastError;
            }

            //仓库未被占用时，清理上次异常退出遗留的 api 指针文件，避免读到旧地址
            if (check.State == RepositoryState.Usable) RemoveStaleApiFile(repo);

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                //工作目录取 exe 所在目录，兼容 ipfs.exe 放在程序根目录而没有 Node 目录的情况
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory
            };
            psi.ArgumentList.Add("--repo-dir");
            psi.ArgumentList.Add(repo);
            psi.ArgumentList.Add("daemon");
            //与 IPFS Desktop 一致：默认让 daemon 在容量达到 GC 水位时自动回收未固定数据
            if (settings.EnableGc) psi.ArgumentList.Add("--enable-gc");

            //daemon 输出 "Daemon is ready" 时完成，用于缩短启动确认的轮询间隔
            var readySignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            daemonReadySignal = readySignal;

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) AppendLog(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) AppendLog(e.Data); };
            process.Exited += OnManagedProcessExited;

            if (!process.Start())
            {
                process.Dispose();
                SetState(IpfsNodeState.Failed, "无法启动 ipfs.exe。");
                return LastError;
            }

            managedProcess = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            lock (stateGate) managedProcessId = process.Id;
            var gcFlag = settings.EnableGc ? " --enable-gc" : string.Empty;
            WriteNodeLog("start", $"启动 daemon：{exe} --repo-dir \"{repo}\" daemon{gcFlag}（PID {process.Id}）");

            var ready = await WaitForApiAsync(endpoints.ApiBaseUrl, process,
                TimeSpan.FromMilliseconds(StartTimeoutMs), token, readySignal.Task);
            if (ready)
            {
                CompleteStart(process, endpoints);
                return null;
            }

            //退出事件可能已经完成清理并安排自动重启，这里不再重复处理
            if (!ReferenceEquals(managedProcess, process)) return LastError;

            if (process.HasExited)
            {
                //接管退出处理，避免 Exited 事件与这里重复安排自动重启
                process.Exited -= OnManagedProcessExited;
                var exitCode = SafeExitCode(process);
                var tail = LogTail.TakeLast(5).ToArray();
                managedProcess = null;
                runningApiBaseUrl = null;
                lock (stateGate)
                {
                    managedProcessId = null;
                    startedAt = null;
                }
                process.Dispose();
                WriteNodeLog("exit", $"daemon 在 API 就绪前退出（代码 {exitCode}）。");
                SetState(IpfsNodeState.Failed,
                    $"节点启动失败：进程已退出（代码 {exitCode}）。" +
                    (tail.Length > 0 ? " " + string.Join(" | ", tail) : string.Empty));
                ScheduleAutoRestart("节点启动时意外退出");
                return LastError;
            }

            //进程仍在运行但 API 尚未就绪：不杀进程，改为后台持续等待
            startupWaitCts?.Cancel();
            startupWaitCts?.Dispose();
            startupWaitCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            _ = ContinueWaitingForApiAsync(process, endpoints, startupWaitCts.Token);
            SetState(IpfsNodeState.Starting,
                $"节点进程已启动（PID {process.Id}），API 尚未就绪，程序会继续等待；如长时间无响应请检查仓库 config 或查看节点日志。");
            return LastError;
        }
        catch (OperationCanceledException)
        {
            KillManagedProcess();
            SetState(IpfsNodeState.Stopped, "启动已取消。");
            return "启动已取消。";
        }
        catch (Exception e)
        {
            AppLog.Error(e, "启动内置节点失败");
            KillManagedProcess();
            SetState(IpfsNodeState.Failed, "启动内置节点失败：" + e.Message);
            return LastError;
        }
    }

    /// <summary>停止本程序启动的节点；不会停止外部节点</summary>
    public async Task<string?> StopAsync()
    {
        //用户主动停止：禁止自动重启
        autoRestartSuppressed = true;
        autoRestartAttempts = 0;
        CancelAutoRestart();

        await operationGate.WaitAsync();
        try
        {
            return await StopCoreAsync();
        }
        finally
        {
            operationGate.Release();
        }
    }

    async Task<string?> StopCoreAsync()
    {
        CancelStartupWait();

        var process = managedProcess;
        if (process == null || process.HasExited)
        {
            process?.Dispose();
            managedProcess = null;
            lock (stateGate)
            {
                managedProcessId = null;
                startedAt = null;
            }
            if (State == IpfsNodeState.RunningExternal)
                return "当前由外部节点提供服务，本程序不会停止它。";
            SetState(IpfsNodeState.Stopped, null);
            return null;
        }

        SetState(IpfsNodeState.Stopping, null);
        stopping = true;
        try
        {
            process.Exited -= OnManagedProcessExited;
            //只有已经确认过 API 地址的实例才走优雅关闭，启动中的进程直接结束
            if (!string.IsNullOrWhiteSpace(runningApiBaseUrl))
            {
                try
                {
                    await IPFSHttpAPI.ShutdownAsync(runningApiBaseUrl);
                }
                catch (Exception e)
                {
                    AppLog.Error(e, "请求节点关闭失败，将直接结束进程");
                }
            }

            if (!await WaitForExitAsync(process, 10000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception e)
                {
                    AppLog.Error(e, "结束节点进程失败");
                }
                await WaitForExitAsync(process, 3000);
            }
        }
        finally
        {
            stopping = false;
            process.Dispose();
            managedProcess = null;
            runningApiBaseUrl = null;
            lock (stateGate)
            {
                managedProcessId = null;
                startedAt = null;
            }
        }

        SetState(IpfsNodeState.Stopped, null);
        return null;
    }

    /// <summary>重启内置节点</summary>
    public async Task<string?> RestartAsync()
    {
        autoRestartSuppressed = true;
        autoRestartAttempts = 0;
        CancelAutoRestart();

        await operationGate.WaitAsync();
        try
        {
            await StopCoreAsync();
            //用户重启后仍希望节点保持运行，恢复异常退出自动重启
            autoRestartSuppressed = false;
            autoRestartAttempts = 0;
            return await StartCoreAsync(default);
        }
        finally
        {
            operationGate.Release();
        }
    }

    /// <summary>程序启动后的自动探测与自动启动；不弹窗、不初始化仓库</summary>
    public async Task AutoStartAsync()
    {
        //与用户点的启动/停止串行，避免仓库检查撞上 daemon 的 repo.lock
        await operationGate.WaitAsync();
        try
        {
            if (State is IpfsNodeState.RunningManaged or IpfsNodeState.RunningExternal or IpfsNodeState.Starting)
                return;

            var external = await DetectExternalAsync();
            if (external is { IsManagedByThisApp: false } && TryTerminateLingeringProcess(external))
            {
                //上次运行遗留的节点已结束，重新探测后继续自动启动
                external = await DetectExternalAsync();
            }

            if (external is { IsManagedByThisApp: false })
            {
                var peer = string.IsNullOrWhiteSpace(external.PeerId) ? string.Empty : $"（PeerID {ShortPeerId(external.PeerId)}）";
                SetState(IpfsNodeState.RunningExternal, $"检测到其他 IPFS 节点正在运行{peer}，当前使用外部节点。");
                return;
            }

            if (!settings.AutoStart)
            {
                SetState(IpfsNodeState.Stopped, null);
                return;
            }

            var check = await InspectRepositoryAsync(ResolveRepositoryPath());
            //Locked 仍允许尝试启动：kubo 会自行清理已失效的锁，失败时由启动日志给出原因
            if (check.State is not (RepositoryState.Usable or RepositoryState.Locked))
            {
                SetState(IpfsNodeState.Stopped, check.Message);
                return;
            }

            await StartCoreAsync(default);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "自动启动节点失败");
            SetState(IpfsNodeState.Stopped, "自动启动节点失败：" + e.Message);
        }
        finally
        {
            operationGate.Release();
        }
    }

    async Task<bool> WaitForApiAsync(string apiBaseUrl, Process process, TimeSpan timeout, CancellationToken token,
        Task? readySignal = null)
    {
        var deadline = DateTimeOffset.Now + timeout;
        while (DateTimeOffset.Now < deadline)
        {
            token.ThrowIfCancellationRequested();
            if (process.HasExited) return false;
            if (await ProbeVersionAsync(apiBaseUrl, token) != null) return true;

            //daemon 已输出就绪标记时缩短轮询间隔，尽快确认 API 可用
            var delay = readySignal is { IsCompleted: true } ? 150 : 500;
            await Task.Delay(delay, token);
        }
        return false;
    }

    /// <summary>删除上次异常退出遗留的仓库 api 指针文件；仅在确认仓库未被占用时调用</summary>
    void RemoveStaleApiFile(string repositoryPath)
    {
        try
        {
            var apiFile = Path.Combine(repositoryPath, "api");
            if (!File.Exists(apiFile)) return;
            File.Delete(apiFile);
            WriteNodeLog("start", "已清理上次遗留的 api 指针文件。");
        }
        catch (Exception e)
        {
            AppLog.Error(e, "清理 api 指针文件失败");
        }
    }

    /// <summary>API 就绪：应用有效地址并切到运行中</summary>
    void CompleteStart(Process process, EffectiveEndpoints endpoints)
    {
        if (!ReferenceEquals(managedProcess, process) || process.HasExited) return;

        AppConfig.ApplyEffectiveEndpoints(endpoints.ApiBaseUrl, endpoints.GatewayBaseUrl,
            AppConfig.EndpointSourceRepository);
        runningApiBaseUrl = endpoints.ApiBaseUrl;
        lock (stateGate) startedAt = DateTimeOffset.Now;
        autoRestartAttempts = 0;
        CancelStartupWait();
        WriteNodeLog("ready", $"节点 API 已就绪：{endpoints.ApiBaseUrl}（PID {process.Id}）");
        SetState(IpfsNodeState.RunningManaged, null);
    }

    /// <summary>快速等待未就绪时继续后台探测，直到 API 就绪、进程退出或被停止</summary>
    async Task ContinueWaitingForApiAsync(Process process, EffectiveEndpoints endpoints, CancellationToken token)
    {
        var lastNotice = DateTimeOffset.Now;
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (process.HasExited || !ReferenceEquals(managedProcess, process)) return;

                if (await ProbeVersionAsync(endpoints.ApiBaseUrl, token) != null)
                {
                    CompleteStart(process, endpoints);
                    return;
                }

                if (DateTimeOffset.Now - lastNotice > TimeSpan.FromMinutes(2))
                {
                    lastNotice = DateTimeOffset.Now;
                    WriteNodeLog("wait", "节点进程仍在运行，但 API 尚未就绪，继续等待。");
                    SetState(IpfsNodeState.Starting,
                        "节点进程仍在运行，但 API 尚未就绪；请检查仓库 config 的 Addresses.API 与端口占用。");
                }

                await Task.Delay(2000, token);
            }
        }
        catch (OperationCanceledException)
        {
            //停止或退出时正常取消
        }
        catch (Exception e)
        {
            AppLog.Error(e, "后台等待节点 API 就绪失败");
        }
    }

    /// <summary>异常退出后的自动重启：最多 3 次，间隔 5s/15s/60s</summary>
    void ScheduleAutoRestart(string reason)
    {
        if (disposed || stopping || autoRestartSuppressed) return;

        autoRestartAttempts++;
        if (autoRestartAttempts > AutoRestartLimit)
        {
            WriteNodeLog("restart", $"{reason}；已连续自动重启 {AutoRestartLimit} 次，停止重试。");
            SetState(IpfsNodeState.Failed,
                $"{reason}；已连续自动重启 {AutoRestartLimit} 次仍未恢复，请查看节点日志后手动启动。");
            return;
        }

        var delay = autoRestartAttempts switch
        {
            1 => TimeSpan.FromSeconds(5),
            2 => TimeSpan.FromSeconds(15),
            _ => TimeSpan.FromSeconds(60)
        };
        SetState(IpfsNodeState.Failed,
            $"{reason}；{delay.TotalSeconds:0} 秒后自动重启（第 {autoRestartAttempts}/{AutoRestartLimit} 次）。");
        WriteNodeLog("restart", $"{reason}；{delay.TotalSeconds:0} 秒后第 {autoRestartAttempts} 次自动重启。");

        CancelAutoRestart();
        autoRestartCts = new CancellationTokenSource();
        var token = autoRestartCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token);
                if (disposed || stopping || autoRestartSuppressed) return;

                await operationGate.WaitAsync(token);
                string? error;
                try
                {
                    error = await StartCoreAsync(token);
                }
                finally
                {
                    operationGate.Release();
                }

                if (error == null) return;

                //启动阶段就失败（仓库不可用、外部节点占用等）说明重试无意义：保留开始状态里的说明
                if (error.Contains("检测到其他 IPFS 节点", StringComparison.Ordinal)) return;
                SetState(IpfsNodeState.Failed, error);
            }
            catch (OperationCanceledException)
            {
                //停止或退出时正常取消
            }
            catch (Exception e)
            {
                AppLog.Error(e, "自动重启节点失败");
            }
        });
    }

    void CancelAutoRestart()
    {
        try
        {
            autoRestartCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            //已释放
        }
        autoRestartCts?.Dispose();
        autoRestartCts = null;
    }

    void CancelStartupWait()
    {
        try
        {
            startupWaitCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            //已释放
        }
        startupWaitCts?.Dispose();
        startupWaitCts = null;
    }

    static async Task<bool> WaitForExitAsync(Process process, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            await process.WaitForExitAsync(cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return process.HasExited;
        }
    }

    void OnManagedProcessExited(object? sender, EventArgs e)
    {
        var process = sender as Process;
        //只处理当前跟踪的进程，避免被替换掉的旧进程影响状态
        if (process == null || !ReferenceEquals(process, managedProcess) || stopping || disposed) return;

        var exitCode = SafeExitCode(process);
        var wasRunning = State == IpfsNodeState.RunningManaged;
        var tail = LogTail.TakeLast(5).ToArray();
        var tailText = tail.Length > 0 ? " " + string.Join(" | ", tail) : string.Empty;

        managedProcess = null;
        runningApiBaseUrl = null;
        CancelStartupWait();
        lock (stateGate)
        {
            managedProcessId = null;
            startedAt = null;
        }

        WriteNodeLog("exit", $"daemon 退出（代码 {exitCode}），此前状态：{(wasRunning ? "运行中" : "启动中")}。{tailText}");

        var reason = wasRunning
            ? $"节点意外退出（代码 {exitCode}）。{tailText}"
            : $"节点启动失败：进程已退出（代码 {exitCode}）。{tailText}";
        SetState(IpfsNodeState.Failed, reason.Trim());
        ScheduleAutoRestart(wasRunning ? $"节点意外退出（代码 {exitCode}）" : "节点启动时意外退出");
        process.Dispose();
    }

    void KillManagedProcess()
    {
        CancelStartupWait();
        var process = managedProcess;
        managedProcess = null;
        runningApiBaseUrl = null;
        lock (stateGate)
        {
            managedProcessId = null;
            startedAt = null;
        }
        if (process == null) return;
        try
        {
            process.Exited -= OnManagedProcessExited;
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "结束节点进程失败");
        }
        finally
        {
            process.Dispose();
        }
    }

    #endregion

    #region 仓库 config 与容量

    /// <summary>读取仓库 config 原文</summary>
    public async Task<string?> ReadRepositoryConfigAsync(CancellationToken token = default)
    {
        var path = GetRepositoryConfigPath();
        if (!File.Exists(path)) return null;
        return await File.ReadAllTextAsync(path, token);
    }

    /// <summary>从仓库 config 解析有效地址</summary>
    public async Task<EffectiveEndpoints?> ReadEndpointsAsync(CancellationToken token = default)
    {
        try
        {
            var json = await ReadRepositoryConfigAsync(token);
            if (json == null) return null;
            return TryParseEndpoints(json, out var endpoints, out _) ? endpoints : null;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "解析仓库连接地址失败");
            return null;
        }
    }

    /// <summary>校验并保存仓库 config；保存前备份，失败不覆盖原文件</summary>
    public async Task<string?> SaveRepositoryConfigAsync(string json, CancellationToken token = default)
    {
        var path = GetRepositoryConfigPath();
        if (!File.Exists(path)) return "仓库 config 不存在，无法保存。";

        if (!TryParseEndpoints(json, out var endpoints, out var error)) return error;

        try
        {
            BackupConfig(path);
            await File.WriteAllTextAsync(path, json, new UTF8Encoding(false), token);
            AppConfig.ApplyEffectiveEndpoints(endpoints!.ApiBaseUrl, endpoints.GatewayBaseUrl,
                AppConfig.EndpointSourceRepository);
            RaiseStateChanged();
            return null;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "保存仓库 config 失败");
            return $"保存 config 失败：{e.Message}";
        }
    }

    /// <summary>读取容量上限原文（Datastore.StorageMax）</summary>
    public async Task<string?> ReadStorageMaxTextAsync(CancellationToken token = default)
    {
        try
        {
            var json = await ReadRepositoryConfigAsync(token);
            if (json == null) return null;
            var config = JsonNode.Parse(json) as JsonObject;
            return config?["Datastore"]?["StorageMax"]?.ToString();
        }
        catch (Exception e)
        {
            AppLog.Error(e, "读取仓库容量上限失败");
            return null;
        }
    }

    /// <summary>保存容量上限与 GC 水位；节点运行时走 API，停止时直接改 config</summary>
    public async Task<string?> SetCapacityAsync(string limit, int? gcWatermark, CancellationToken token = default)
    {
        if (!TryNormalizeSize(limit, out var normalized))
            return "容量格式无效，请填写正整数加单位（如 10GB）或字节数。";
        if (gcWatermark is < 0 or > 99)
            return "GC 水位需在 0 到 99 之间。";

        try
        {
            //只有本程序启动且已就绪的节点才通过 API 写配置；其余情况改仓库 config
            if (State == IpfsNodeState.RunningManaged && await IsApiReachableAsync(token))
            {
                await IPFSHttpAPI.SetConfigAsync("Datastore.StorageMax", normalized, token);
                if (gcWatermark is int watermark)
                    await IPFSHttpAPI.SetConfigAsync("Datastore.StorageGCWatermark",
                        watermark.ToString(CultureInfo.InvariantCulture), token);
                return null;
            }

            var path = GetRepositoryConfigPath();
            if (!File.Exists(path)) return "仓库 config 不存在，无法保存容量。";

            var json = await File.ReadAllTextAsync(path, token);
            if (JsonNode.Parse(json) is not JsonObject config)
                return "仓库 config 不是合法 JSON 对象。";
            if (config["Datastore"] is not JsonObject datastore)
            {
                datastore = new JsonObject();
                config["Datastore"] = datastore;
            }
            datastore["StorageMax"] = normalized;
            if (gcWatermark is int value) datastore["StorageGCWatermark"] = value;

            BackupConfig(path);
            await File.WriteAllTextAsync(path, config.ToJsonString(jsonOptions), new UTF8Encoding(false), token);
            return null;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "保存仓库容量失败");
            return $"保存容量失败：{e.Message}";
        }
    }

    /// <summary>读取 ipfs.exe 版本（形如 ipfs version 0.29.0）</summary>
    public async Task<string?> GetExecutableVersionAsync(CancellationToken token = default)
    {
        var exe = ResolveExecutablePath();
        if (exe == null) return null;
        var (code, output) = await RunIpfsAsync(exe, ["version"], 15000, token);
        return code == 0 ? FirstLine(output) : null;
    }

    async Task<bool> IsApiReachableAsync(CancellationToken token)
        => await ProbeVersionAsync(AppConfig.EffectiveApiBaseUrl, token) != null;

    static void BackupConfig(string path)
    {
        var stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
        var directory = Path.GetDirectoryName(path)!;
        File.Copy(path, Path.Combine(directory, $"config.bak.{stamp}"), overwrite: true);
        File.Copy(path, Path.Combine(directory, "config.bak"), overwrite: true);

        //只保留最近 3 份带时间戳的备份
        var backups = Directory.GetFiles(directory, "config.bak.*")
            .OrderByDescending(item => item, StringComparer.Ordinal)
            .Skip(3)
            .ToList();
        foreach (var item in backups)
        {
            try
            {
                File.Delete(item);
            }
            catch (Exception e)
            {
                AppLog.Error(e, "清理旧 config 备份失败");
            }
        }
    }

    void ApplyRepositoryEndpointsFromDisk()
    {
        try
        {
            var path = GetRepositoryConfigPath();
            if (!File.Exists(path)) return;
            var json = File.ReadAllText(path);
            if (TryParseEndpoints(json, out var endpoints, out _))
                AppConfig.ApplyEffectiveEndpoints(endpoints!.ApiBaseUrl, endpoints.GatewayBaseUrl,
                    AppConfig.EndpointSourceRepository);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "预读仓库连接地址失败");
        }
    }

    #endregion

    #region IPNS 密钥

    /// <summary>密钥名长度上限</summary>
    const int KeyNameMaxLength = 64;

    /// <summary>读取当前节点全部 IPNS 密钥；节点未运行时返回原因而不是抛异常</summary>
    public async Task<(List<IPNSData>? Keys, string? Error)> ListKeysAsync(CancellationToken token = default)
    {
        if (!IsReady) return (null, "节点未运行，无法读取 IPNS 密钥。");
        try
        {
            return (await IPFSHttpAPI.GetIPNSAsync(token), null);
        }
        catch (Exception e)
        {
            //状态切换瞬间 API 可能已关闭，此时不记错误，只返回提示
            if (IsReady) AppLog.Error(e, "读取 IPNS 密钥失败");
            return (null, $"读取 IPNS 密钥失败：{e.Message}");
        }
    }

    /// <summary>新建 IPNS 密钥：仅内置节点，固定 ed25519</summary>
    /// <returns>成功返回 null，失败返回可直接展示的原因</returns>
    public async Task<string?> CreateKeyAsync(string name, CancellationToken token = default)
    {
        if (State != IpfsNodeState.RunningManaged)
            return "只有内置节点可以新建 IPNS 密钥，程序不会修改外部节点的密钥。";

        name = name.Trim();
        var error = ValidateKeyName(name);
        if (error != null) return error;
        if (string.Equals(name, "self", StringComparison.OrdinalIgnoreCase))
            return "self 是节点身份密钥，不能重复创建。";

        try
        {
            var keys = await IPFSHttpAPI.GetIPNSAsync(token);
            if (keys.Any(key => string.Equals(key.Name, name, StringComparison.OrdinalIgnoreCase)))
                return $"密钥[{name}]已存在，请换一个名称。";

            var created = await IPFSHttpAPI.KeyGenAsync(name, "ed25519", token);
            WriteNodeLog("key", $"新建 IPNS 密钥 {created.Name}（{created.Id}）");
            KeysChanged?.Invoke(this, EventArgs.Empty);
            return null;
        }
        catch (Exception e)
        {
            AppLog.Error(e, $"新建 IPNS 密钥[{name}]失败");
            return $"新建密钥失败：{e.Message}";
        }
    }

    /// <summary>删除 IPNS 密钥：仅内置节点；self 与仍被本地库绑定的密钥拒绝删除</summary>
    /// <param name="name">密钥名</param>
    /// <param name="boundLibraries">仍绑定该密钥的本地库名，由调用方按最新数据计算</param>
    /// <returns>成功返回 null，失败返回可直接展示的原因</returns>
    public async Task<string?> DeleteKeyAsync(string name, IReadOnlyList<string> boundLibraries,
        CancellationToken token = default)
    {
        if (State != IpfsNodeState.RunningManaged)
            return "只有内置节点可以删除 IPNS 密钥，程序不会修改外部节点的密钥。";
        if (string.IsNullOrWhiteSpace(name)) return "密钥名称不能为空。";
        if (string.Equals(name, "self", StringComparison.OrdinalIgnoreCase))
            return "self 是节点身份密钥，不能删除。";
        if (boundLibraries.Count > 0)
            return $"密钥[{name}]已绑定本地库[{string.Join("、", boundLibraries)}]，请先在该库把发布目标切换到其它密钥，或删除该库后再删除。";

        try
        {
            await IPFSHttpAPI.KeyRmAsync(name, token);
            WriteNodeLog("key", $"删除 IPNS 密钥 {name}");
            KeysChanged?.Invoke(this, EventArgs.Empty);
            return null;
        }
        catch (Exception e)
        {
            AppLog.Error(e, $"删除 IPNS 密钥[{name}]失败");
            return $"删除密钥失败：{e.Message}";
        }
    }

    /// <summary>校验密钥名：允许中文与空格，禁止空名、控制字符、路径分隔符与文件名非法字符</summary>
    public static string? ValidateKeyName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "密钥名称不能为空。";
        var value = name.Trim();
        if (value.Length > KeyNameMaxLength) return $"密钥名称不能超过 {KeyNameMaxLength} 个字符。";
        if (value.Any(char.IsControl)) return "密钥名称不能包含控制字符。";
        if (value.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
            return "密钥名称不能包含路径分隔符或 : * ? \" < > | 等字符。";
        if (value.Contains("..", StringComparison.Ordinal))
            return "密钥名称不能包含连续的两个点（..）。";
        return null;
    }

    #endregion

    #region 工具

    /// <summary>校验并规范化容量文本，如 10GB / 1024MB / 1073741824</summary>
    public static bool TryNormalizeSize(string? text, out string normalized)
    {
        normalized = string.Empty;
        var value = text?.Trim().ToUpperInvariant() ?? string.Empty;
        var match = SizePattern().Match(value);
        if (!match.Success) return false;

        var unit = match.Groups[2].Value;
        normalized = match.Groups[1].Value + unit;
        return true;
    }

    /// <summary>把容量文本换算为字节；无法换算返回 null</summary>
    public static long? SizeToBytes(string? text)
    {
        if (!TryNormalizeSize(text, out var normalized)) return null;
        var match = SizePattern().Match(normalized);
        if (!match.Success) return null;
        if (!long.TryParse(match.Groups[1].Value, out var number)) return null;
        var factor = match.Groups[2].Value switch
        {
            "KB" => 1024L,
            "MB" => 1024L * 1024,
            "GB" => 1024L * 1024 * 1024,
            "TB" => 1024L * 1024 * 1024 * 1024,
            _ => 1L
        };
        try
        {
            return checked(number * factor);
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    /// <summary>解析连接地址；config 必须是含 Identity/Addresses/Datastore 的 JSON 对象</summary>
    public static bool TryParseEndpoints(string json, out EffectiveEndpoints? endpoints, out string? error)
    {
        endpoints = null;
        error = null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "config 必须是 JSON 对象。";
                return false;
            }

            foreach (var key in new[] { "Identity", "Addresses", "Datastore" })
            {
                if (root.TryGetProperty(key, out _)) continue;
                error = $"config 缺少关键节点：{key}。";
                return false;
            }

            var addresses = root.GetProperty("Addresses");
            var api = MultiaddrToUrl(ReadAddressValue(addresses, "API"));
            var gateway = MultiaddrToUrl(ReadAddressValue(addresses, "Gateway"));
            if (api == null)
            {
                error = "config 的 Addresses.API 不是可解析的 multiaddr。";
                return false;
            }
            if (gateway == null)
            {
                error = "config 的 Addresses.Gateway 不是可解析的 multiaddr。";
                return false;
            }

            endpoints = new EffectiveEndpoints(api, gateway, AppConfig.EndpointSourceRepository);
            return true;
        }
        catch (JsonException e)
        {
            error = "config 不是合法 JSON：" + e.Message;
            return false;
        }
    }

    static string? ReadAddressValue(JsonElement addresses, string name)
    {
        if (!addresses.TryGetProperty(name, out var element)) return null;
        if (element.ValueKind == JsonValueKind.String) return element.GetString();
        if (element.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String) return item.GetString();
        }
        return null;
    }

    /// <summary>multiaddr 转 HTTP 地址，例如 /ip4/127.0.0.1/tcp/5001 转 http://127.0.0.1:5001</summary>
    static string? MultiaddrToUrl(string? multiaddr)
    {
        if (string.IsNullOrWhiteSpace(multiaddr)) return null;
        var parts = multiaddr.Trim().Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var scheme = "http";
        string? host = null;
        int? port = null;

        for (var i = 0; i < parts.Length; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ip4":
                case "dns":
                case "dns4":
                case "dns6":
                    if (i + 1 < parts.Length) host = parts[++i];
                    break;
                case "ip6":
                    if (i + 1 >= parts.Length) break;
                    var value = parts[++i];
                    host = value.Contains(':') && !value.StartsWith('[') ? $"[{value}]" : value;
                    break;
                case "tcp":
                    if (i + 1 < parts.Length && int.TryParse(parts[++i], out var parsed)) port = parsed;
                    break;
                case "https":
                    scheme = "https";
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(host) || port is null or <= 0) return null;
        return $"{scheme}://{host}:{port}";
    }

    static bool IsNetworkPath(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrWhiteSpace(root)) return false;
            return new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static bool CanCreateFileIn(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return false;
            var probe = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static void TryReadRepoStat(string json, out long? size, out long? max)
    {
        size = null;
        max = null;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("RepoSize", out var repoSize)) size = repoSize.GetInt64();
            if (document.RootElement.TryGetProperty("StorageMax", out var storageMax)) max = storageMax.GetInt64();
        }
        catch (Exception e)
        {
            AppLog.Error(e, "解析 repo stat 失败");
        }
    }

    static async Task<(int Code, string Output)> RunIpfsAsync(string exe, string[] args, int timeoutMs,
        CancellationToken token)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start()) return (-1, "无法启动 ipfs.exe。");
            var stdout = process.StandardOutput.ReadToEndAsync(token);
            var stderr = process.StandardError.ReadToEndAsync(token);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(timeoutMs);
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    //进程可能已退出
                }
                return (-1, "命令超时。");
            }

            var output = (await stdout) + Environment.NewLine + (await stderr);
            return (process.ExitCode, output.Trim());
        }
        catch (Exception e)
        {
            return (-1, e.Message);
        }
    }

    static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "无输出。";
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Trim())
            .FirstOrDefault(item => item.Length > 0);
        return line ?? "无输出。";
    }

    static string ShortPeerId(string peerId)
        => peerId.Length <= 16 ? peerId : peerId[..10] + "…" + peerId[^4..];

    static string FormatSize(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / 1024.0 / 1024.0 / 1024.0:F1} GB"
        : bytes >= 1024 * 1024
            ? $"{bytes / 1024.0 / 1024.0:F1} MB"
            : $"{bytes / 1024.0:F0} KB";

    void AppendLog(string line)
    {
        lock (logGate)
        {
            logTail.Add(line);
            if (logTail.Count > LogTailLimit) logTail.RemoveAt(0);
        }
        //daemon 的标准输出出现就绪标记时唤醒启动等待
        if (line.Contains("Daemon is ready", StringComparison.OrdinalIgnoreCase))
            daemonReadySignal?.TrySetResult();
        WriteNodeLog("daemon", line);
        LogReceived?.Invoke(this, line);
    }

    /// <summary>读取进程退出码；进程对象已不可用时返回 -1</summary>
    static int SafeExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    /// <summary>
    /// 追加写入节点日志：包含 daemon 输出、启动、API 就绪与退出记录，超过 2MB 时滚动一份备份。
    /// 写入失败只记录到应用日志，绝不影响节点流程。
    /// </summary>
    void WriteNodeLog(string kind, string message)
    {
        try
        {
            var path = NodeLogFilePath;
            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);

            lock (logFileGate)
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length > NodeLogMaxBytes)
                    File.Move(path, path + ".1", overwrite: true);

                File.AppendAllText(path,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{kind}] {message}{Environment.NewLine}",
                    new UTF8Encoding(false));
            }
        }
        catch (Exception e)
        {
            AppLog.Error(e, "写入节点日志失败");
        }
    }

    void SetState(IpfsNodeState newState, string? error)
    {
        lock (stateGate)
        {
            state = newState;
            lastError = error;
        }
        RaiseStateChanged();
    }

    void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    [GeneratedRegex(@"^(\d+)\s*(B|KB|MB|GB|TB)?$", RegexOptions.IgnoreCase)]
    private static partial Regex SizePattern();

    #endregion

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;

        CancelAutoRestart();
        CancelStartupWait();

        var process = managedProcess;
        managedProcess = null;
        if (process != null)
        {
            try
            {
                process.Exited -= OnManagedProcessExited;
                if (process.HasExited)
                {
                    WriteNodeLog("exit", "退出程序：节点进程已退出。");
                }
                else if (!settings.StopOnExit)
                {
                    WriteNodeLog("stop", "退出程序：按配置保留节点继续运行。");
                }
                else
                {
                    WriteNodeLog("stop", $"退出程序：请求停止内置节点（PID {process.Id}）。");
                    if (!string.IsNullOrWhiteSpace(runningApiBaseUrl))
                    {
                        var apiBaseUrl = runningApiBaseUrl;
                        try
                        {
                            //关闭请求的续体会回到调用线程；这里放到线程池等待，避免在 UI 线程上自己等自己
                            var shutdown = Task.Run(() => IPFSHttpAPI.ShutdownAsync(apiBaseUrl));
                            if (!shutdown.Wait(4000))
                                WriteNodeLog("stop", "节点关闭请求超时，继续等待进程退出。");
                        }
                        catch (Exception e)
                        {
                            AppLog.Error(e, "退出时请求节点关闭失败");
                        }
                    }

                    //kubo 关闭时可能还需收尾（关闭 swarm、写数据），留足时间再强制结束
                    if (process.WaitForExit(8000))
                    {
                        WriteNodeLog("exit", "退出程序：内置节点已退出。");
                    }
                    else
                    {
                        WriteNodeLog("stop", "内置节点未在超时内退出，强制结束进程。");
                        try
                        {
                            process.Kill(entireProcessTree: true);
                            process.WaitForExit(3000);
                        }
                        catch (Exception e)
                        {
                            AppLog.Error(e, "退出时强制结束节点进程失败");
                        }
                    }
                }
            }
            catch (Exception e)
            {
                AppLog.Error(e, "退出时停止节点失败");
            }
            finally
            {
                process.Dispose();
            }
        }

        http.Dispose();
        operationGate.Dispose();
    }
}
