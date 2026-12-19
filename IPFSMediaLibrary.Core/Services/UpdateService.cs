using SQLite;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IPFSMediaLibrary;

/// <summary>update-manifest.json：更新包的版本、校验与内容说明</summary>
public sealed class UpdateManifest
{
    public int SchemaVersion { get; set; } = 1;

    /// <summary>主程序版本，与程序集版本一致</summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>允许直接升级的最低版本</summary>
    public string MinVersion { get; set; } = string.Empty;

    public string PublishedAt { get; set; } = string.Empty;

    public string Notes { get; set; } = string.Empty;

    /// <summary>更新包文件名，位于更新目录根</summary>
    public string Package { get; set; } = string.Empty;

    /// <summary>包大小（字节），用于下载完成校验</summary>
    public long Size { get; set; }

    /// <summary>包 SHA256（十六进制小写）</summary>
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>压缩包外层固定文件夹名</summary>
    public string RootFolder { get; set; } = UpdateService.DefaultRootFolder;

    /// <summary>包内更新器版本</summary>
    public string UpdaterVersion { get; set; } = string.Empty;

    /// <summary>包内节点程序版本</summary>
    public string NodeVersion { get; set; } = string.Empty;

    /// <summary>兜底清单地址，当前留空，仅使用 IPNS</summary>
    public string? FallbackUrl { get; set; }
}

/// <summary>Update\latest.json：上次下载的清单与目录 CID</summary>
public sealed class UpdateLatestState
{
    public UpdateManifest? Manifest { get; set; }

    public string? DirectoryCid { get; set; }

    /// <summary>当前固定在本地仓库的 Publish 专辑 CID</summary>
    public string? PinnedCid { get; set; }

    public string? DownloadedAt { get; set; }
}

/// <summary>检查结果：是否可更新、是否需要先升到中间版本，以及可直接展示的说明</summary>
public sealed record UpdateCheckResult(
    UpdateManifest? Manifest,
    bool HasUpdate,
    bool RequiresIntermediate,
    string Message);

/// <summary>应用更新的准备结果：更新器路径、计划文件路径或错误信息</summary>
public sealed record ApplyPreparation(string? UpdaterExe, string? PlanPath, string? Error);

/// <summary>
/// 软件更新：解析内置 IPNS 更新源、比较版本、下载并校验更新包，并生成更新器所需的计划文件。
/// 只负责“检查与准备”，真正的文件替换由独立的 IPFSMediaLibrary.Updater 进程完成。
/// </summary>
public sealed class UpdateService
{
    /// <summary>内置更新源：发布密钥「版本更新」的 IPNS ID，写死不可删</summary>
    public const string UpdateIpnsId = "k51qzi5uqu5dm8fusziv35wahfb5tqrowwlqywjub8n8x8ejeg1ymk1mr0ijax";

    /// <summary>更新包外层固定文件夹名</summary>
    public const string DefaultRootFolder = "IPFSMediaLibrary";

    /// <summary>更新专辑固定名称：Publish 文件夹作为该专辑上传到更新源库</summary>
    public const string UpdateAlbumName = "Publish";

    /// <summary>更新器可执行文件名</summary>
    public const string UpdaterExecutableName = "IPFSMediaLibrary.Updater.exe";

    /// <summary>手动检查的最小间隔，避免连续点击重复访问网络</summary>
    static readonly TimeSpan ManualCheckInterval = TimeSpan.FromMinutes(5);

    static readonly JsonSerializerOptions readOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    static readonly JsonSerializerOptions writeOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    readonly SemaphoreSlim gate = new(1, 1);

    DateTimeOffset lastCheckAt = DateTimeOffset.MinValue;
    bool lastHasUpdate;

    /// <summary>最近一次检查是否成功；失败后允许手动立即重试</summary>
    public bool LastCheckSucceeded { get; private set; } = true;

    /// <summary>更新状态变化（可能来自后台检查线程，界面需自行封送）</summary>
    public event EventHandler? StateChanged;

    /// <summary>程序目录下的 Update 工作目录</summary>
    public static string UpdateFolder => Path.Combine(AppContext.BaseDirectory, "Update");

    /// <summary>更新源库数据库的缓存目录：Update\library\&lt;库目录CID&gt;</summary>
    public static string LibraryCacheFolder => Path.Combine(UpdateFolder, "library");

    /// <summary>已安装更新器所在目录</summary>
    public static string UpdaterFolder => Path.Combine(AppContext.BaseDirectory, "Updater");

    /// <summary>当前程序版本</summary>
    public string CurrentVersion { get; }

    /// <summary>最近一次读取到的更新清单</summary>
    public UpdateManifest? Latest { get; private set; }

    /// <summary>最近一次解析到的更新目录 CID</summary>
    public string? DirectoryCid { get; private set; }

    /// <summary>更新包是否已下载到本地</summary>
    public bool IsDownloaded { get; private set; }

    /// <summary>已下载的更新包是否可应用到当前程序：清单版本必须高于当前版本且包文件仍可用</summary>
    public bool IsUpdateApplicable
    {
        get
        {
            if (!IsDownloaded || Latest == null || string.IsNullOrWhiteSpace(PackagePath))
                return false;
            if (!TryParseVersion(Latest.Version, out var target)
                || !TryParseVersion(CurrentVersion, out var current))
                return false;
            return target > current && IsPackageReady(Latest);
        }
    }

    /// <summary>当前固定在本地仓库的 Publish 专辑 CID</summary>
    string? pinnedCid;

    /// <summary>已下载更新包的完整路径</summary>
    public string? PackagePath { get; private set; }

    /// <summary>可展示的状态文本</summary>
    public string StatusText { get; private set; } = "尚未检查更新";

    public bool IsChecking { get; private set; }

    public bool IsDownloading { get; private set; }

    public UpdateService()
    {
        CurrentVersion = ReadCurrentVersion();
    }

    /// <summary>启动时调用：恢复上次下载状态，并清理已完成的更新残留</summary>
    public void Initialize()
    {
        LoadLatestState();
        CleanupAfterStartup();
        RaiseStateChanged();
    }

    /// <summary>
    /// 检查更新；autoDownload 为 true 时发现新版本后自动下载。
    /// quiet 用于定时检查：失败只改状态，不写错误日志。
    /// </summary>
    public async Task<UpdateCheckResult> CheckAsync(bool autoDownload,
        IProgress<string>? progress = null, CancellationToken token = default, bool quiet = false)
    {
        await gate.WaitAsync(token);
        try
        {
            if (LastCheckSucceeded && DateTimeOffset.Now - lastCheckAt < ManualCheckInterval)
                return new UpdateCheckResult(Latest, lastHasUpdate, false, StatusText);

            IsChecking = true;
            RaiseStateChanged();
            progress?.Report("正在检查更新…");
            try
            {
                //更新源是一个库：IPNS → 库目录 → 库清单与 IPFSData.db → Album 表 → Publish 专辑 CID
                var cid = await ResolvePublishCidAsync(progress, token);
                if (cid == null)
                    return Fail(StatusText, quiet);

                string json;
                try
                {
                    json = await IPFSHttpAPI.CatTextAsync($"/ipfs/{cid}/update-manifest.json", token);
                }
                catch (HttpRequestException e) when (e.Message.Contains("no link named", StringComparison.OrdinalIgnoreCase))
                {
                    return Fail($"Publish 专辑中缺少 update-manifest.json，请重新上传发布目录。", quiet);
                }

                var manifest = JsonSerializer.Deserialize<UpdateManifest>(json, readOptions);
                if (manifest == null || string.IsNullOrWhiteSpace(manifest.Version)
                    || string.IsNullOrWhiteSpace(manifest.Package))
                    return Fail("更新清单格式不正确。", quiet);

                DirectoryCid = cid;
                Latest = manifest;

                if (!TryParseVersion(manifest.Version, out var remote))
                    return Fail("更新清单中的版本号无效。", quiet);
                if (!TryParseVersion(CurrentVersion, out var current))
                    current = new Version(0, 0, 0, 0);

                if (remote <= current)
                {
                    IsDownloaded = false;
                    PackagePath = null;
                    return Succeed(manifest, false, false, $"已是最新版本 {CurrentVersion}。");
                }

                if (TryParseVersion(manifest.MinVersion, out var min) && current < min)
                {
                    IsDownloaded = false;
                    PackagePath = null;
                    return Succeed(manifest, false, true,
                        $"新版本 {manifest.Version} 要求先升级到 {manifest.MinVersion}。");
                }

                PackagePath = PackageFilePath(manifest);
                IsDownloaded = IsPackageReady(manifest);
                if (autoDownload && !IsDownloaded)
                {
                    var ok = await DownloadCoreAsync(manifest, cid, progress, token);
                    if (!ok)
                        return new UpdateCheckResult(manifest, true, false, StatusText);
                }

                var message = IsDownloaded
                    ? $"发现新版本 {manifest.Version}，已下载。"
                    : $"发现新版本 {manifest.Version}。";
                return Succeed(manifest, true, false, message);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                if (!quiet) AppLog.Error(e, "检查更新失败");
                return Fail($"检查更新失败：{e.Message}", quiet);
            }
            finally
            {
                IsChecking = false;
                lastCheckAt = DateTimeOffset.Now;
                RaiseStateChanged();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 解析 Publish 专辑 CID：IPNS → 库目录 → 库清单 → IPFSData.db → Album 表。
    /// 失败时写入 StatusText 并返回 null。
    /// </summary>
    async Task<string?> ResolvePublishCidAsync(IProgress<string>? progress, CancellationToken token)
    {
        var value = await IPFSHttpAPI.ResolveIPNSAsync(UpdateIpnsId, token: token);
        var libraryCid = ToBareCid(value);
        if (libraryCid == null)
        {
            StatusText = "无法解析更新地址，请确认节点已就绪并联网。";
            return null;
        }

        progress?.Report("正在读取更新库清单…");
        var manifestJson = await IPFSHttpAPI.CatTextAsync($"/ipfs/{libraryCid}/manifest.json", token);
        if (!DatabaseManifest.TryParse(manifestJson, out var libraryManifest) || libraryManifest == null)
        {
            StatusText = "更新源不是有效的库（缺少或损坏 manifest.json）。";
            return null;
        }
        if (libraryManifest.Schema > DatabaseManifest.CurrentSchema)
        {
            StatusText = $"更新源库版本过高（schema {libraryManifest.Schema}），请先升级程序。";
            return null;
        }

        var databasePath = await EnsureLibraryDatabaseAsync(libraryCid, libraryManifest, progress, token);
        if (databasePath == null) return null;

        var albums = await ReadAlbumsAsync(databasePath);
        var album = albums.FirstOrDefault(a =>
            string.Equals(a.Name, UpdateAlbumName, StringComparison.OrdinalIgnoreCase));
        if (album == null || string.IsNullOrWhiteSpace(album.Hash))
        {
            StatusText = $"更新源库中未找到 {UpdateAlbumName} 专辑。";
            return null;
        }

        return album.Hash;
    }

    /// <summary>下载并缓存更新源库的 IPFSData.db，返回本地路径；校验失败返回 null</summary>
    async Task<string?> EnsureLibraryDatabaseAsync(string libraryCid, DatabaseManifest libraryManifest,
        IProgress<string>? progress, CancellationToken token)
    {
        var databaseName = string.IsNullOrWhiteSpace(libraryManifest.Database)
            ? DatabaseManifest.DatabaseFileName
            : Path.GetFileName(libraryManifest.Database);
        var directory = Path.Combine(LibraryCacheFolder, SafeSegment(libraryCid));
        var databasePath = Path.Combine(directory, databaseName);
        var tempPath = databasePath + ".tmp";

        if (!IsFileHashMatch(databasePath, libraryManifest.Sha256))
        {
            progress?.Report("正在下载更新库数据库…");
            Directory.CreateDirectory(directory);
            try
            {
                await IPFSHttpAPI.DownloadPathToFileAsync(
                    $"/ipfs/{libraryCid}/{databaseName}", tempPath, null, token);
            }
            catch (OperationCanceledException)
            {
                TryDeleteFile(tempPath);
                throw;
            }

            if (!string.IsNullOrWhiteSpace(libraryManifest.Sha256)
                && !IsFileHashMatch(tempPath, libraryManifest.Sha256))
            {
                TryDeleteFile(tempPath);
                StatusText = "更新库数据库校验失败，请稍后重试。";
                return null;
            }

            if (File.Exists(databasePath)) File.Delete(databasePath);
            File.Move(tempPath, databasePath);
        }

        PruneLibraryCache();
        return databasePath;
    }

    /// <summary>只读打开库数据库并读取全部专辑</summary>
    static async Task<List<Album>> ReadAlbumsAsync(string databasePath)
    {
        var connection = new SQLiteAsyncConnection(databasePath, SQLiteOpenFlags.ReadOnly);
        try
        {
            return await connection.Table<Album>().ToListAsync();
        }
        finally
        {
            await connection.CloseAsync();
        }
    }

    /// <summary>文件存在且 SHA256 与给定值一致；未提供摘要时只判断存在</summary>
    static bool IsFileHashMatch(string path, string? sha256)
    {
        if (!File.Exists(path)) return false;
        if (string.IsNullOrWhiteSpace(sha256)) return true;
        try
        {
            return string.Equals(ComputeSha256(path), sha256.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>库数据库缓存只保留最近两个目录</summary>
    void PruneLibraryCache()
    {
        if (!Directory.Exists(LibraryCacheFolder)) return;
        try
        {
            var directories = Directory.GetDirectories(LibraryCacheFolder)
                .Select(path => new DirectoryInfo(path))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .ToList();
            for (int i = 2; i < directories.Count; i++)
                TryDeleteDirectory(directories[i].FullName);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "清理更新库缓存失败");
        }
    }

    /// <summary>
    /// 生成更新计划并选择更新器执行体。
    /// 清单 updaterVersion 高于本地或本地缺失时，从包内解出到 Update\bin-updater-&lt;版本&gt; 后运行临时副本。
    /// </summary>
    public async Task<ApplyPreparation> PrepareApplyAsync(CancellationToken token = default)
    {
        if (!IsDownloaded || Latest == null || string.IsNullOrWhiteSpace(PackagePath))
            return new ApplyPreparation(null, null, "更新包尚未下载完成，无法立即更新。");
        if (!TryParseVersion(Latest.Version, out var targetVersion)
            || !TryParseVersion(CurrentVersion, out var currentVersion))
            return new ApplyPreparation(null, null, "更新清单中的版本号无效，无法立即更新。");
        if (targetVersion <= currentVersion)
        {
            IsDownloaded = false;
            PackagePath = null;
            RaiseStateChanged();
            return new ApplyPreparation(null, null,
                $"当前已是最新版本 {CurrentVersion}，无需重复更新。");
        }

        var manifest = Latest;
        var packagePath = PackagePath;
        var installedUpdater = Path.Combine(UpdaterFolder, UpdaterExecutableName);

        try
        {
            string? updaterExe;
            var mode = "installed";
            if (NeedTemporaryUpdater(manifest, installedUpdater))
            {
                var result = await Task.Run(
                    () => TryExtractUpdater(manifest, packagePath), token);
                if (result != null)
                {
                    updaterExe = result;
                    mode = "temporary";
                }
                else if (File.Exists(installedUpdater))
                {
                    updaterExe = installedUpdater;
                }
                else
                {
                    return new ApplyPreparation(null, null,
                        "未找到可用的更新器，请手动解压更新包覆盖程序目录。");
                }
            }
            else
            {
                updaterExe = installedUpdater;
            }

            var plan = new UpdateApplyPlan
            {
                Version = manifest.Version,
                Package = packagePath,
                Sha256 = manifest.Sha256,
                AppPid = Environment.ProcessId,
                Exe = "IPFSMediaLibrary.exe",
                Target = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar),
                RootFolder = string.IsNullOrWhiteSpace(manifest.RootFolder)
                    ? DefaultRootFolder
                    : manifest.RootFolder,
                UpdaterMode = mode,
                UpdaterVersion = manifest.UpdaterVersion,
                NodeVersion = manifest.NodeVersion
            };

            Directory.CreateDirectory(UpdateFolder);
            var planPath = Path.Combine(UpdateFolder, "apply-plan.json");
            await File.WriteAllTextAsync(planPath,
                JsonSerializer.Serialize(plan, writeOptions), token);
            return new ApplyPreparation(updaterExe, planPath, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "准备更新失败");
            return new ApplyPreparation(null, null, $"准备更新失败：{e.Message}");
        }
    }

    /// <summary>下载更新包并校验 SHA256；成功写入 latest.json 并裁剪旧版本</summary>
    async Task<bool> DownloadCoreAsync(UpdateManifest manifest, string cid,
        IProgress<string>? progress, CancellationToken token)
    {
        IsDownloading = true;
        StatusText = $"正在下载新版本 {manifest.Version}…";
        RaiseStateChanged();
        var zipPath = PackageFilePath(manifest);
        var tempPath = zipPath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
            progress?.Report($"正在下载新版本 {manifest.Version}…");
            await IPFSHttpAPI.DownloadPathToFileAsync(
                $"/ipfs/{cid}/{manifest.Package}", tempPath, progress, token);

            var hash = await Task.Run(() => ComputeSha256(tempPath), token);
            if (!string.IsNullOrWhiteSpace(manifest.Sha256)
                && !string.Equals(hash, manifest.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(tempPath);
                StatusText = "更新包校验失败，已丢弃，请稍后重试。";
                return false;
            }

            if (File.Exists(zipPath)) File.Delete(zipPath);
            File.Move(tempPath, zipPath);

            PackagePath = zipPath;
            IsDownloaded = true;
            //把整个 Publish 专辑固定在本地仓库：内容常驻，也能继续向网络提供；
            //新专辑固定成功后再释放旧专辑，避免新旧都失去
            progress?.Report("正在固定更新源到本地仓库…");
            string? previousPin = pinnedCid;
            if (await TryPinAlbumAsync(cid))
            {
                pinnedCid = cid;
                if (!string.IsNullOrWhiteSpace(previousPin)
                    && !string.Equals(previousPin, cid, StringComparison.Ordinal))
                {
                    await TryUnpinAlbumAsync(previousPin);
                }
            }
            WriteLatestState(manifest, cid);
            PrunePackages();
            progress?.Report($"新版本 {manifest.Version} 已下载完成。");
            StatusText = $"发现新版本 {manifest.Version}，已下载。";
            return true;
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(tempPath);
            throw;
        }
        catch (Exception e)
        {
            TryDeleteFile(tempPath);
            AppLog.Error(e, "下载更新包失败");
            StatusText = $"下载更新包失败：{e.Message}";
            return false;
        }
        finally
        {
            IsDownloading = false;
            RaiseStateChanged();
        }
    }

    /// <summary>把更新源专辑固定在本地仓库；失败只记录，不影响已完成的下载</summary>
    async Task<bool> TryPinAlbumAsync(string cid)
    {
        try
        {
            await IPFSHttpAPI.PinAddAsync(cid);
            return true;
        }
        catch (HttpRequestException e) when (e.Message.Contains("already pinned", StringComparison.OrdinalIgnoreCase))
        {
            //已固定过，按成功处理
            return true;
        }
        catch (Exception e)
        {
            AppLog.Error(e, $"固定更新源专辑失败（CID {cid}）");
            return false;
        }
    }

    /// <summary>解除上一版更新源专辑的固定；旧内容只用于下载，旧固定不存在或失败不阻断更新</summary>
    async Task TryUnpinAlbumAsync(string cid)
    {
        try
        {
            await IPFSHttpAPI.TryUnpinAsync(cid);
        }
        catch (Exception e)
        {
            AppLog.Error(e, $"解除旧更新源专辑固定失败（CID {cid}）");
        }
    }

    /// <summary>更新包本地完整路径：Update\&lt;版本&gt;\&lt;包文件名&gt;</summary>
    static string PackageFilePath(UpdateManifest manifest)
        => Path.Combine(UpdateFolder, SafeSegment(manifest.Version),
            Path.GetFileName(manifest.Package));

    bool IsPackageReady(UpdateManifest manifest)
    {
        var path = PackageFilePath(manifest);
        var info = new FileInfo(path);
        if (!info.Exists) return false;
        //下载时已校验哈希，这里只看大小，避免每次检查都重算整包
        return manifest.Size <= 0 || info.Length == manifest.Size;
    }

    /// <summary>读取 Update\latest.json 并恢复已下载状态</summary>
    void LoadLatestState()
    {
        try
        {
            var path = Path.Combine(UpdateFolder, "latest.json");
            if (!File.Exists(path)) return;
            var state = JsonSerializer.Deserialize<UpdateLatestState>(
                File.ReadAllText(path), readOptions);
            if (state?.Manifest == null) return;

            Latest = state.Manifest;
            DirectoryCid = state.DirectoryCid;
            pinnedCid = state.PinnedCid;
            PackagePath = PackageFilePath(state.Manifest);
            var isNewer = TryParseVersion(state.Manifest.Version, out var target)
                && TryParseVersion(CurrentVersion, out var current)
                && target > current;
            IsDownloaded = isNewer && IsPackageReady(state.Manifest);
            if (!IsDownloaded) PackagePath = null;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "读取更新状态失败");
        }
    }

    void WriteLatestState(UpdateManifest manifest, string cid)
    {
        try
        {
            Directory.CreateDirectory(UpdateFolder);
            var state = new UpdateLatestState
            {
                Manifest = manifest,
                DirectoryCid = cid,
                PinnedCid = pinnedCid,
                DownloadedAt = DateTimeOffset.Now.ToString("O")
            };
            File.WriteAllText(Path.Combine(UpdateFolder, "latest.json"),
                JsonSerializer.Serialize(state, writeOptions));
        }
        catch (Exception e)
        {
            //状态文件只影响下次启动的展示，写失败不阻断更新
            AppLog.Error(e, "写入更新状态失败");
        }
    }

    /// <summary>启动时清理已完成的更新残留；更新未完成时保留现场供排查</summary>
    void CleanupAfterStartup()
    {
        try
        {
            if (Latest == null) return;
            if (!TryParseVersion(Latest.Version, out var target)
                || !TryParseVersion(CurrentVersion, out var current))
                return;

            if (current < target)
            {
                //新版本没起来：更新器已尝试回滚，保留 previous-* 与 update.log
                if (Directory.Exists(UpdateFolder)
                    && Directory.GetDirectories(UpdateFolder, "previous-*").Length > 0)
                    StatusText = "上次更新未完成，已尝试恢复，详见 Update\\update.log。";
                return;
            }

            //当前版本已达到或超过目标：更新成功或已手动覆盖
            IsDownloaded = false;
            PackagePath = null;
            DeleteDirectories("previous-*");
            DeleteDirectories("staging-*");
            DeleteDirectories("bin-updater-*");
            TryDeleteFile(Path.Combine(UpdateFolder, "apply-plan.json"));
            PrunePackages();
            PruneLibraryCache();
            StatusText = $"已更新到 {CurrentVersion}。";
        }
        catch (Exception e)
        {
            AppLog.Error(e, "清理更新残留失败");
        }
    }

    void DeleteDirectories(string pattern)
    {
        if (!Directory.Exists(UpdateFolder)) return;
        foreach (var dir in Directory.GetDirectories(UpdateFolder, pattern))
            TryDeleteDirectory(dir);
    }

    /// <summary>只保留版本号最大的两个更新包目录（最新与上一版）</summary>
    void PrunePackages()
    {
        if (!Directory.Exists(UpdateFolder)) return;
        var versions = Directory.GetDirectories(UpdateFolder)
            .Select(dir => (Path: dir, Name: Path.GetFileName(dir)))
            .Where(item => TryParseVersion(item.Name, out _))
            .Select(item =>
            {
                TryParseVersion(item.Name, out var version);
                return (item.Path, Version: version);
            })
            .OrderByDescending(item => item.Version)
            .ToList();

        for (int i = 2; i < versions.Count; i++)
            TryDeleteDirectory(versions[i].Path);
    }

    /// <summary>是否需要从包内解出更新器：本地缺失或清单版本更高</summary>
    static bool NeedTemporaryUpdater(UpdateManifest manifest, string installedExe)
    {
        if (!File.Exists(installedExe)) return true;
        if (string.IsNullOrWhiteSpace(manifest.UpdaterVersion)) return false;
        if (!TryParseVersion(manifest.UpdaterVersion, out var wanted)) return false;

        var installedText = FileVersionInfo.GetVersionInfo(installedExe).FileVersion;
        if (!TryParseVersion(installedText, out var installed)) return true;
        return wanted > installed;
    }

    /// <summary>把包内 Updater 解到 Update\bin-updater-&lt;版本&gt;，返回可执行文件路径；失败返回 null</summary>
    static string? TryExtractUpdater(UpdateManifest manifest, string zipPath)
    {
        var destination = Path.Combine(UpdateFolder, $"bin-updater-{SafeSegment(manifest.Version)}");
        try
        {
            if (Directory.Exists(destination)) Directory.Delete(destination, true);
            Directory.CreateDirectory(destination);

            var basePath = Path.GetFullPath(destination);
            var root = string.IsNullOrWhiteSpace(manifest.RootFolder)
                ? DefaultRootFolder
                : manifest.RootFolder.TrimEnd('/');
            var prefix = root + "/";

            using var archive = ZipFile.OpenRead(zipPath);
            string? updaterExe = null;
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (string.IsNullOrEmpty(name) || name.EndsWith('/')) continue;
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

                var relative = name[prefix.Length..];
                if (!relative.StartsWith("Updater/", StringComparison.OrdinalIgnoreCase)) continue;

                var target = Path.GetFullPath(Path.Combine(basePath, relative));
                if (!target.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    continue;

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, true);
                if (string.Equals(Path.GetFileName(target), UpdaterExecutableName,
                        StringComparison.OrdinalIgnoreCase))
                    updaterExe = target;
            }
            return updaterExe;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "解出更新器失败");
            TryDeleteDirectory(destination);
            return null;
        }
    }

    UpdateCheckResult Fail(string message, bool quiet)
    {
        StatusText = message;
        lastHasUpdate = false;
        LastCheckSucceeded = false;
        if (!quiet) AppLog.Notify(message);
        return new UpdateCheckResult(Latest, false, false, message);
    }

    UpdateCheckResult Succeed(UpdateManifest manifest, bool hasUpdate, bool requiresIntermediate, string message)
    {
        StatusText = message;
        lastHasUpdate = hasUpdate;
        LastCheckSucceeded = true;
        return new UpdateCheckResult(manifest, hasUpdate, requiresIntermediate, message);
    }

    void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>由 /ipfs/ 或 /ipns/ 路径取出裸 CID</summary>
    static string? ToBareCid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var path = value.Trim();
        if (path.StartsWith("/ipfs/", StringComparison.OrdinalIgnoreCase)) path = path[6..];
        else if (path.StartsWith("/ipns/", StringComparison.OrdinalIgnoreCase)) path = path[6..];
        path = path.Trim('/');
        return string.IsNullOrEmpty(path) ? null : path;
    }

    /// <summary>当前程序版本：取入口程序集的信息版本，去掉 + 后缀</summary>
    static string ReadCurrentVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(UpdateService).Assembly;
        var text = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                   ?? assembly.GetName().Version?.ToString()
                   ?? "0.0.0";
        var plus = text.IndexOf('+');
        if (plus >= 0) text = text[..plus];
        return text;
    }

    /// <summary>解析版本号：忽略 + / - 后缀，缺失位按 0 补齐</summary>
    static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;

        var value = text.Trim();
        var plus = value.IndexOf('+');
        if (plus >= 0) value = value[..plus];
        var dash = value.IndexOf('-');
        if (dash > 0) value = value[..dash];
        if (!Version.TryParse(value, out var parsed)) return false;

        version = new Version(
            Math.Max(parsed.Major, 0),
            Math.Max(parsed.Minor, 0),
            Math.Max(parsed.Build, 0),
            Math.Max(parsed.Revision, 0));
        return true;
    }

    static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>清洗用作目录名的版本号</summary>
    static string SafeSegment(string value)
    {
        var text = value?.Trim() ?? string.Empty;
        foreach (var c in Path.GetInvalidFileNameChars())
            text = text.Replace(c, '_');
        return text.Length == 0 ? "unknown" : text;
    }

    static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
            //清理残留失败无需上报
        }
    }

    static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            //清理残留失败无需上报
        }
    }
}

/// <summary>Update\apply-plan.json：交给更新器的一次性更新计划</summary>
internal sealed class UpdateApplyPlan
{
    public string Version { get; set; } = string.Empty;

    public string Package { get; set; } = string.Empty;

    public string Sha256 { get; set; } = string.Empty;

    public int AppPid { get; set; }

    public string Exe { get; set; } = "IPFSMediaLibrary.exe";

    public string Target { get; set; } = string.Empty;

    public string RootFolder { get; set; } = UpdateService.DefaultRootFolder;

    /// <summary>installed：用已安装更新器执行；temporary：用包内解出的临时副本执行</summary>
    public string UpdaterMode { get; set; } = "installed";

    public string UpdaterVersion { get; set; } = string.Empty;

    public string NodeVersion { get; set; } = string.Empty;
}
