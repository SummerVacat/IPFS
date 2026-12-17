using System.Collections.ObjectModel;
using SQLite;

namespace IPFSMediaLibrary;

/// <summary>
/// 本地库管理器：维护库注册表、按库懒创建 IPFSService、负责增删改与跨库查询。
/// 启动时另外承担老版本单库数据的一次性迁移（复制 → 只读校验 → 删除旧文件）。
/// </summary>
public sealed class LibraryService : IDisposable
{
    /// <summary>库名最大长度</summary>
    public const int MaxNameLength = 32;

    /// <summary>建议的库数量软上限（超出只提示，不强制）</summary>
    public const int SoftLibraryLimit = 10;

    readonly Dictionary<string, IPFSService> services = [];
    readonly HashSet<string> initialized = [];

    //发布队列：Queue + HashSet + lock 保证入队/去重原子，SemaphoreSlim 唤醒单 worker
    readonly object publishLock = new();
    readonly Queue<LocalLibrary> publishQueue = new();
    readonly HashSet<string> queuedPublishIds = new(StringComparer.Ordinal);
    readonly Dictionary<string, CancellationTokenSource> activePublishCts = new(StringComparer.Ordinal);
    readonly Dictionary<string, TaskCompletionSource<bool>> activePublishDone = new(StringComparer.Ordinal);
    readonly SemaphoreSlim publishSignal = new(0);
    readonly CancellationTokenSource publishCts = new();
    Task? publishWorker;

    static readonly IProgress<string> NullProgress = new NullProgressReporter();

    /// <summary>全部本地库，按创建时间升序</summary>
    public ObservableCollection<LocalLibrary> Libraries { get; } = [];

    /// <summary>当前激活的本地库（始终存在）</summary>
    public LocalLibrary ActiveLibrary { get; private set; }

    /// <summary>库列表发生增删改（含改名）时触发，供左栏与设置页刷新</summary>
    public event EventHandler? LibrariesChanged;

    /// <summary>激活库变化时触发</summary>
    public event EventHandler? ActiveChanged;

    /// <summary>任一库的后台 IPNS 发布完成（成功或失败）时触发</summary>
    public event EventHandler<IpnsPublishedEventArgs>? IpnsPublished;

    /// <summary>删除本地库前触发，供界面层取消该库在途/排队的上传任务并等待结束</summary>
    public event Func<LocalLibrary, Task>? LibraryDeleting;

    public LibraryService()
    {
        MigrateLegacyIfNeeded();

        foreach (var library in AppConfig.Libraries.OrderBy(lib => lib.CreatedAt, StringComparer.Ordinal))
            Libraries.Add(library);

        //配置损坏导致列表为空时兜底创建一个空库，保证 ActiveLibrary 恒存在
        if (Libraries.Count == 0)
        {
            var library = new LocalLibrary
            {
                Name = AppConfig.DefaultRepositoryName,
                PublishKeyName = AppConfig.DefaultPublishKeyName
            };
            AppConfig.AddLibrary(library);
            Libraries.Add(library);
        }

        ActiveLibrary = Libraries.FirstOrDefault(lib => string.Equals(lib.Id, AppConfig.ActiveLibraryId, StringComparison.Ordinal))
            ?? Libraries[0];
        AppConfig.SetActiveLibrary(ActiveLibrary.Id);
    }

    /// <summary>按库取运行期服务；首次访问时创建（尚未初始化数据库表）</summary>
    public IPFSService GetService(LocalLibrary library)
    {
        if (services.TryGetValue(library.Id, out var service)) return service;

        service = new IPFSService(library, s => RequestPublish(s.Library));
        services[library.Id] = service;
        return service;
    }

    /// <summary>取已初始化的服务：首次调用会建表并加载专辑列表</summary>
    public async Task<IPFSService> GetInitializedAsync(LocalLibrary library, IProgress<string>? progress = null, CancellationToken token = default)
    {
        var service = GetService(library);
        if (initialized.Contains(library.Id)) return service;

        await service.InitializeAsync(progress ?? NullProgress);
        initialized.Add(library.Id);
        return service;
    }

    /// <summary>该库是否已完成初始化</summary>
    public bool IsInitialized(LocalLibrary library) => initialized.Contains(library.Id);

    /// <summary>
    /// 请求把指定库的数据库发布到 IPNS：入队后立即返回，不等待发布完成。
    /// 同一库已在排队时合并请求；发布进行中的新请求会重新入队，形成一次尾随发布。
    /// </summary>
    public void RequestPublish(LocalLibrary library)
    {
        bool enqueued;
        bool persistPending = false;
        lock (publishLock)
        {
            if (!Libraries.Contains(library)) return;
            enqueued = queuedPublishIds.Add(library.Id);
            if (enqueued) publishQueue.Enqueue(library);
            if (!library.PublishPending)
            {
                library.PublishPending = true;
                persistPending = true;
            }
        }
        if (persistPending) AppConfig.SaveLibraries();
        if (!enqueued) return;
        EnsurePublishWorker();
        publishSignal.Release();
    }

    /// <summary>启动或节点恢复就绪后，把所有持久化标记为待发布的库重新入队</summary>
    public void RetryPendingPublishes()
    {
        foreach (var library in Libraries.ToList())
        {
            if (library.PublishPending) RequestPublish(library);
        }
    }

    void EnsurePublishWorker()
    {
        lock (publishLock)
        {
            if (publishWorker is { IsCompleted: false }) return;
            publishWorker = Task.Run(PumpPublishAsync);
        }
    }

    /// <summary>后台发布循环：全局单 worker 按 FIFO 逐个库执行发布</summary>
    async Task PumpPublishAsync()
    {
        try
        {
            while (true)
            {
                await publishSignal.WaitAsync(publishCts.Token);
                LocalLibrary? library;
                CancellationTokenSource cts;
                TaskCompletionSource<bool> done;
                lock (publishLock)
                {
                    if (!publishQueue.TryDequeue(out library)) continue;
                    queuedPublishIds.Remove(library.Id);
                    if (!Libraries.Contains(library))
                    {
                        library.PublishPending = false;
                        continue;
                    }
                    library.IsPublishing = true;
                    cts = CancellationTokenSource.CreateLinkedTokenSource(publishCts.Token);
                    activePublishCts[library.Id] = cts;
                    done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    activePublishDone[library.Id] = done;
                }

                bool success = false;
                bool canceled = false;
                IpnsPublishResult result;
                try
                {
                    var service = GetService(library);
                    result = await service.PublishOnceAsync(cts.Token);
                    success = true;
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    canceled = true;
                    result = new IpnsPublishResult(null, null, library.PublishKeyName, library.Id, library.Name);
                }
                catch (Exception e)
                {
                    AppLog.Error(e, "后台发布 IPNS 失败");
                    result = new IpnsPublishResult(null, e, library.PublishKeyName, library.Id, library.Name);
                }

                bool persistState = false;
                lock (publishLock)
                {
                    activePublishCts.Remove(library.Id);
                    activePublishDone.Remove(library.Id);
                    library.IsPublishing = false;
                    if (success && !queuedPublishIds.Contains(library.Id) && Libraries.Contains(library))
                    {
                        //发布期间没有新的变更排队，才清除待发布标记；否则保留给尾随发布
                        library.PublishPending = false;
                        persistState = true;
                    }
                }
                cts.Dispose();
                done.TrySetResult(true);
                if (persistState) AppConfig.SaveLibraryPublishState(library);
                if (!canceled)
                    IpnsPublished?.Invoke(this, new IpnsPublishedEventArgs(result));
            }
        }
        catch (OperationCanceledException)
        {
            //程序退出时结束循环
        }
    }

    /// <summary>删除本地库前：移除其排队发布请求，取消在途发布并等待结束</summary>
    async Task CancelPendingPublishAsync(LocalLibrary library)
    {
        Task? waitTask = null;
        lock (publishLock)
        {
            if (queuedPublishIds.Remove(library.Id))
            {
                var remaining = publishQueue.Where(item => !string.Equals(item.Id, library.Id, StringComparison.Ordinal)).ToList();
                publishQueue.Clear();
                foreach (var item in remaining) publishQueue.Enqueue(item);
            }
            if (activePublishDone.TryGetValue(library.Id, out var done)) waitTask = done.Task;
            if (activePublishCts.TryGetValue(library.Id, out var cts)) cts.Cancel();
            if (library.PublishPending) library.PublishPending = false;
        }
        if (waitTask != null)
        {
            try
            {
                await waitTask;
            }
            catch (Exception e)
            {
                AppLog.Error(e, $"等待本地库[{library.Name}]在途发布结束失败");
            }
        }
    }

    /// <summary>切换激活库（只改配置，不负责初始化）</summary>
    public void SetActiveLibrary(LocalLibrary library)
    {
        if (ReferenceEquals(library, ActiveLibrary)) return;
        ActiveLibrary = library;
        AppConfig.SetActiveLibrary(library.Id);
        ActiveChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>校验库名：非空、长度上限、库间唯一（忽略大小写）</summary>
    public static string? ValidateName(string? name, string? exceptId = null)
    {
        var value = name?.Trim() ?? string.Empty;
        if (value.Length == 0) return "本地库名称不能为空。";
        if (value.Length > MaxNameLength) return $"本地库名称不能超过 {MaxNameLength} 个字符。";
        if (AppConfig.LibraryNameExists(value, exceptId)) return "已存在同名本地库，请换一个名称。";
        return null;
    }

    /// <summary>设置发布密钥：校验密钥存在且未被其他库占用，成功后持久化</summary>
    /// <returns>成功返回 null，失败返回可直接展示的错误信息</returns>
    public async Task<string?> SetPublishKeyAsync(LocalLibrary library, string? keyName)
    {
        var key = keyName?.Trim() ?? string.Empty;
        if (key.Length == 0) return "发布密钥不能为空。";

        string matched;
        try
        {
            var keys = await IPFSHttpAPI.GetIPNSAsync();
            var found = keys.FirstOrDefault(item => string.Equals(item.Name, key, StringComparison.OrdinalIgnoreCase));
            if (found == null) return $"发布密钥[{key}]不存在，请先在 IPFS 节点中创建。";
            //回填节点的真实大小写，保证 name/publish 能精确匹配
            matched = found.Name;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "读取 IPNS 密钥失败");
            return $"读取 IPNS 密钥失败：{e.Message}";
        }

        var occupied = Libraries.FirstOrDefault(item =>
            !string.Equals(item.Id, library.Id, StringComparison.Ordinal) &&
            string.Equals(item.PublishKeyName, matched, StringComparison.OrdinalIgnoreCase));
        if (occupied != null)
            return $"该 IPNS 已被本地库[{occupied.Name}]使用，一个密钥只能绑定一个库。";

        if (!string.Equals(library.PublishKeyName, matched, StringComparison.Ordinal))
        {
            library.PublishKeyName = matched;
            AppConfig.SaveLibraries();
            LibrariesChanged?.Invoke(this, EventArgs.Empty);
        }
        return null;
    }

    /// <summary>新建本地库：建目录与空数据库，成功后设为激活库</summary>
    public async Task<(LocalLibrary? Library, string? Error)> CreateAsync(
        string name,
        string? publishKeyName,
        IProgress<string>? progress = null)
    {
        var error = ValidateName(name);
        if (error != null) return (null, error);

        var key = string.IsNullOrWhiteSpace(publishKeyName) ? AppConfig.DefaultPublishKeyName : publishKeyName.Trim();
        var occupied = Libraries.FirstOrDefault(item => string.Equals(item.PublishKeyName, key, StringComparison.OrdinalIgnoreCase));
        if (occupied != null)
            return (null, $"该 IPNS 已被本地库[{occupied.Name}]使用，一个密钥只能绑定一个库。");

        var library = new LocalLibrary { Name = name.Trim(), PublishKeyName = key };
        try
        {
            Directory.CreateDirectory(library.DirectoryPath);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "创建本地库目录失败");
            return (null, $"创建库目录失败：{e.Message}");
        }

        try
        {
            var service = GetService(library);
            await service.InitializeAsync(progress ?? NullProgress);
            initialized.Add(library.Id);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "初始化本地库失败");
            return (null, $"初始化本地库失败：{e.Message}");
        }

        AppConfig.AddLibrary(library);
        Libraries.Add(library);
        ActiveLibrary = library;
        LibrariesChanged?.Invoke(this, EventArgs.Empty);
        ActiveChanged?.Invoke(this, EventArgs.Empty);
        return (library, null);
    }

    /// <summary>重命名本地库（只改名称，不搬动磁盘目录）</summary>
    /// <returns>成功返回 null，失败返回可直接展示的错误信息</returns>
    public string? Rename(LocalLibrary library, string? newName)
    {
        var error = ValidateName(newName, library.Id);
        if (error != null) return error;

        AppConfig.RenameLibrary(library, newName!);
        LibrariesChanged?.Invoke(this, EventArgs.Empty);
        return null;
    }

    /// <summary>
    /// 删除本地库：先解除该库发布目录根的固定（失败即中止），再关闭连接并删除库目录、发布暂存与配置。
    /// 专辑根不做解除，会转入「其他固定项」由用户在设置页自行清理。
    /// </summary>
    public async Task<(bool Ok, string Message)> DeleteAsync(LocalLibrary library, IProgress<string>? progress = null)
    {
        if (Libraries.Count <= 1)
            return (false, "至少保留一个本地库，无法删除。");

        //发布目录根：优先实时解析，失败回退最近一次发布记录
        string? root = null;
        try
        {
            root = NormalizeCid(await IPFSHttpAPI.ResolveIPNSAsync(library.PublishKeyName));
        }
        catch (Exception e)
        {
            AppLog.Error(e, "删除本地库前解析 IPNS 失败");
        }
        root ??= library.LastPublishedCid;

        if (!string.IsNullOrWhiteSpace(root))
        {
            //同一发布目录根若也被其他库记录，跳过解除，避免误伤
            var shared = Libraries.Any(item =>
                !string.Equals(item.Id, library.Id, StringComparison.Ordinal) &&
                string.Equals(item.LastPublishedCid, root, StringComparison.Ordinal));

            if (!shared)
            {
                try
                {
                    progress?.Report($"正在解除发布目录[{root}]的固定…");
                    await IPFSHttpAPI.PinRemoveAsync(root);
                }
                catch (HttpRequestException e) when (e.Message.Contains("not pinned", StringComparison.OrdinalIgnoreCase))
                {
                    //已经不在仓库中，视为解除成功
                }
                catch (Exception e)
                {
                    AppLog.Error(e, "解除本地库发布目录固定失败");
                    return (false, $"解除固定失败：{e.Message}。请确认 IPFS 节点在线后重试删除。");
                }
            }
        }

        //删除前先停止该库的发布与上传，避免 worker 继续操作即将被删除的目录
        await CancelPendingPublishAsync(library);
        if (LibraryDeleting != null)
        {
            foreach (var handler in LibraryDeleting.GetInvocationList().Cast<Func<LocalLibrary, Task>>())
            {
                try
                {
                    await handler(library);
                }
                catch (Exception e)
                {
                    AppLog.Error(e, $"删除本地库[{library.Name}]前清理上传任务失败");
                }
            }
        }

        if (services.Remove(library.Id, out var service))
        {
            service.Dispose();
            try
            {
                await service.SQLKit.CloseAsync();
            }
            catch (Exception e)
            {
                AppLog.Error(e, "关闭本地库数据库失败");
            }
        }
        initialized.Remove(library.Id);

        TryDeleteDirectory(library.DirectoryPath, "本地库目录");
        TryDeleteDirectory(library.PublishDirectoryPath, "本地库发布暂存");

        Libraries.Remove(library);
        AppConfig.RemoveLibrary(library.Id);
        ActiveLibrary = Libraries.FirstOrDefault(lib => string.Equals(lib.Id, AppConfig.ActiveLibraryId, StringComparison.Ordinal))
            ?? Libraries[0];
        AppConfig.SetActiveLibrary(ActiveLibrary.Id);

        progress?.Report($"已删除本地库[{library.Name}]。");
        LibrariesChanged?.Invoke(this, EventArgs.Empty);
        ActiveChanged?.Invoke(this, EventArgs.Empty);
        return (true, $"已删除本地库[{library.Name}]。");
    }

    /// <summary>读取全部本地库的专辑（只读打开数据库，不要求已初始化），用于跨库保护与设置页汇总</summary>
    public async Task<List<(LocalLibrary Library, Album Album)>> GetAllLocalAlbumsAsync()
    {
        var result = new List<(LocalLibrary, Album)>();
        foreach (var library in Libraries.ToList())
        {
            foreach (var album in await ReadAlbumsAsync(library))
                result.Add((library, album));
        }
        return result;
    }

    /// <summary>全部本地库的专辑根 CID 集合，用于取消订阅时保护所有本地专辑</summary>
    public async Task<HashSet<string>> GetAllLocalAlbumRootsAsync()
    {
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, album) in await GetAllLocalAlbumsAsync())
        {
            if (!string.IsNullOrWhiteSpace(album.Hash)) roots.Add(album.Hash);
        }
        return roots;
    }

    /// <summary>查找使用指定 IPNS 密钥的本地库；删除密钥前用于阻止误删</summary>
    public IReadOnlyList<LocalLibrary> FindLibrariesUsingKey(string keyName)
    {
        if (string.IsNullOrWhiteSpace(keyName)) return [];
        return Libraries
            .Where(lib => string.Equals(lib.PublishKeyName, keyName, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// 对最近发布的目录 CID 重新执行 name/publish，用于节点长时间离线后的手动续期；
    /// 不生成新快照，只延长当前记录的 IPNS 有效期。
    /// </summary>
    /// <returns>成功返回 null，失败返回可直接展示的原因</returns>
    public async Task<string?> RenewIpnsAsync(LocalLibrary library, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(library.LastPublishedCid))
            return $"本地库[{library.Name}]尚未发布，无法续期。";

        try
        {
            await IPFSHttpAPI.PublishIPNSAsync(library.LastPublishedCid, library.PublishKeyName, token: token);
            library.LastPublishedAt = DateTimeOffset.Now.ToString("O");
            AppConfig.SaveLibraryPublishState(library);
            return null;
        }
        catch (Exception e)
        {
            AppLog.Error(e, $"续期本地库[{library.Name}]失败");
            return $"续期[{library.Name}]失败：{e.Message}";
        }
    }

    /// <summary>读取单个库的专辑数量（删库确认文案使用），读取失败按 0 处理</summary>
    public async Task<int> GetAlbumCountAsync(LocalLibrary library)
    {
        try
        {
            return (await ReadAlbumsAsync(library)).Count;
        }
        catch (Exception e)
        {
            AppLog.Error(e, $"读取本地库[{library.Name}]专辑数量失败");
            return 0;
        }
    }

    static async Task<List<Album>> ReadAlbumsAsync(LocalLibrary library)
    {
        var path = library.DatabaseFilePath;
        if (!File.Exists(path)) return [];

        var connection = new SQLiteAsyncConnection(path, SQLiteOpenFlags.ReadOnly);
        try
        {
            return await connection.Table<Album>().ToListAsync();
        }
        catch (Exception e)
        {
            //表尚未创建说明库是空的，不视为错误
            if (!e.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
                AppLog.Error(e, $"读取本地库[{library.Name}]失败");
            return [];
        }
        finally
        {
            await connection.CloseAsync();
        }
    }

    /// <summary>启动时完成老版本单库迁移；配置为空且无老库时自动建一个空库</summary>
    void MigrateLegacyIfNeeded()
    {
        //上次迁移失败（仍有临时老路径）时先重试
        foreach (var library in AppConfig.Libraries
                     .Where(lib => !string.IsNullOrWhiteSpace(lib.LegacyDatabasePath))
                     .ToList())
        {
            TryFinishMigration(library);
        }

        if (AppConfig.Libraries.Count > 0) return;

        var created = new LocalLibrary
        {
            Name = string.IsNullOrWhiteSpace(AppConfig.LegacyRepositoryName)
                ? AppConfig.DefaultRepositoryName
                : AppConfig.LegacyRepositoryName,
            PublishKeyName = string.IsNullOrWhiteSpace(AppConfig.LegacyPublishKeyName)
                ? AppConfig.DefaultPublishKeyName
                : AppConfig.LegacyPublishKeyName
        };

        var legacyDatabase = Path.Combine(AppConfig.RootFolder, AppConfig.LegacyDatabaseFileName);
        if (File.Exists(legacyDatabase) && !TryMoveLegacyDatabase(created, legacyDatabase))
            created.LegacyDatabasePath = legacyDatabase;

        AppConfig.AddLibrary(created);
    }

    /// <summary>
    /// 复制 → 只读校验 → 删除旧文件。不用 Move，避免跨卷或占用留下半成品；
    /// 任一步失败保留旧文件位置（由 LegacyDatabasePath 兜底），下次启动重试。
    /// </summary>
    static bool TryMoveLegacyDatabase(LocalLibrary library, string legacyPath)
    {
        var target = Path.Combine(library.DirectoryPath, LocalLibrary.DatabaseFileName);
        try
        {
            if (string.Equals(Path.GetFullPath(legacyPath), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
            {
                library.LegacyDatabasePath = null;
                AppConfig.SaveLibraries();
                return true;
            }

            Directory.CreateDirectory(library.DirectoryPath);
            File.Copy(legacyPath, target, overwrite: true);
            if (!CanOpenDatabase(target))
                throw new InvalidOperationException("迁移后的数据库无法打开。");

            File.Delete(legacyPath);
            library.LegacyDatabasePath = null;
            AppConfig.SaveLibraries();
            return true;
        }
        catch (Exception e)
        {
            AppLog.Error(e, $"本地库[{library.Name}]迁移未完成，下次启动将重试");
            return false;
        }
    }

    /// <summary>重试上次失败的迁移</summary>
    static void TryFinishMigration(LocalLibrary library)
    {
        var legacyPath = library.LegacyDatabasePath!;
        var target = Path.Combine(library.DirectoryPath, LocalLibrary.DatabaseFileName);
        if (!File.Exists(legacyPath))
        {
            //旧文件已不存在：目标可用就清掉兜底路径
            if (CanOpenDatabase(target))
            {
                library.LegacyDatabasePath = null;
                AppConfig.SaveLibraries();
            }
            return;
        }

        TryMoveLegacyDatabase(library, legacyPath);
    }

    /// <summary>只读打开数据库确认可用；表不存在说明是空库，也算可用</summary>
    static bool CanOpenDatabase(string path)
    {
        try
        {
            using var connection = new SQLiteConnection(path, SQLiteOpenFlags.ReadOnly);
            connection.Table<Album>().Count();
            return true;
        }
        catch (Exception e)
        {
            if (e.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase)) return true;
            AppLog.Error(e, $"校验数据库失败：{path}");
            return false;
        }
    }

    static string? NormalizeCid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.StartsWith("/ipfs/", StringComparison.Ordinal) ? value[6..] : value;
    }

    static void TryDeleteDirectory(string path, string description)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception e)
        {
            AppLog.Error(e, $"删除{description}失败：{path}");
        }
    }

    public void Dispose()
    {
        publishCts.Cancel();
        lock (publishLock)
        {
            publishQueue.Clear();
            queuedPublishIds.Clear();
            activePublishCts.Clear();
            activePublishDone.Clear();
        }
        foreach (var service in services.Values)
            service.Dispose();
        services.Clear();
        initialized.Clear();
    }

    sealed class NullProgressReporter : IProgress<string>
    {
        public void Report(string value) { }
    }
}

/// <summary>库事件参数：包裹底层发布结果</summary>
public sealed class IpnsPublishedEventArgs(IpnsPublishResult result) : EventArgs
{
    public IpnsPublishResult Result { get; } = result;
}
