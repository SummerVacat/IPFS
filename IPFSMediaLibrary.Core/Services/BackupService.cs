using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace IPFSMediaLibrary;

/// <summary>最近一次快照的展示信息</summary>
/// <param name="FilePath">快照完整路径</param>
/// <param name="CreatedAt">创建时间</param>
/// <param name="IncludeLogs">是否包含日志</param>
/// <param name="Reason">备份原因</param>
public sealed record SnapshotInfo(string FilePath, DateTimeOffset CreatedAt, bool IncludeLogs, string Reason)
{
    /// <summary>是否手动触发</summary>
    public bool IsManual => string.Equals(Reason, "手动", StringComparison.Ordinal);
}

/// <summary>
/// 数据快照：把本地库数据库、订阅数据库与设置打包为 zip，支持校验、保留策略与恢复计划。
/// 只做文件操作，不依赖界面与节点；日志默认不包含，仅手动备份可选。
/// </summary>
public sealed class BackupService
{
    public const string ManifestFileName = "backup-manifest.json";
    public const string SnapshotPrefix = "IPFSMediaLibrary-backup-";
    public const int KeepRecentCount = 20;
    public const int KeepDailyDays = 14;

    /// <summary>自动快照节流间隔</summary>
    public static readonly TimeSpan AutoThrottle = TimeSpan.FromMinutes(2);

    const string SnapshotExtension = ".zip";
    static readonly JsonSerializerOptions jsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    static readonly string[] LogFileNames = ["app-error.log", "app-error.log.1", "node.log", "node.log.1"];

    readonly string programRoot;
    readonly string dataRoot;
    readonly string logRoot;
    readonly Func<string> backupFolderProvider;
    readonly SemaphoreSlim gate = new(1, 1);
    readonly object stateGate = new();

    DateTimeOffset lastSnapshotAt = DateTimeOffset.MinValue;
    SnapshotInfo? latest;

    public BackupService(string programRoot, string dataRoot, string logRoot, Func<string> backupFolderProvider)
    {
        this.programRoot = Path.GetFullPath(programRoot);
        this.dataRoot = Path.GetFullPath(dataRoot);
        this.logRoot = Path.GetFullPath(logRoot);
        this.backupFolderProvider = backupFolderProvider;
        latest = ReadLatest();
    }

    /// <summary>备份位置：目录不存在时自动创建</summary>
    public string BackupFolder
    {
        get
        {
            var folder = backupFolderProvider();
            if (string.IsNullOrWhiteSpace(folder))
                folder = Path.GetFullPath(AppConfig.DefaultBackupFolderName, programRoot);
            try
            {
                Directory.CreateDirectory(folder);
            }
            catch (Exception e)
            {
                AppLog.Error(e, "创建备份目录失败");
            }
            return folder;
        }
    }

    /// <summary>密钥备份目录：与快照分开存放</summary>
    public string KeysBackupFolder => Path.Combine(BackupFolder, "Keys");

    /// <summary>创建一次快照；成功返回 zip 路径，失败返回 null 并写日志</summary>
    public async Task<string?> CreateSnapshotAsync(bool includeLogs, string reason, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        string? tempPath = null;
        try
        {
            var folder = BackupFolder;
            var files = CollectFiles(includeLogs);
            if (files.Count == 0)
            {
                AppLog.Notify("创建备份失败：没有可备份的数据文件。");
                return null;
            }

            var name = $"{SnapshotPrefix}{DateTime.Now:yyyyMMdd-HHmmss}{SnapshotExtension}";
            var target = Path.Combine(folder, name);
            tempPath = target + ".tmp";
            if (File.Exists(tempPath)) File.Delete(tempPath);

            var manifest = new BackupManifest
            {
                CreatedAt = DateTimeOffset.Now,
                AppVersion = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0",
                IncludeLogs = includeLogs,
                Reason = reason
            };

            using (var zipStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    var entryName = ToEntryName(file);
                    if (entryName == null) continue;

                    var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                    var (size, hash) = await WriteEntryAsync(file, entry, token);
                    manifest.Files.Add(new BackupFileEntry
                    {
                        Path = entryName,
                        Size = size,
                        Sha256 = hash
                    });
                }

                if (manifest.Files.Count == 0)
                {
                    AppLog.Notify("创建备份失败：数据文件均不在程序目录内，已放弃。");
                    return null;
                }

                var manifestEntry = archive.CreateEntry(ManifestFileName, CompressionLevel.Optimal);
                await using var manifestStream = manifestEntry.Open();
                await JsonSerializer.SerializeAsync(manifestStream, manifest, jsonOptions, token);
            }

            //先写 .tmp，完成后原子替换，避免留下半截包
            File.Move(tempPath, target, overwrite: true);
            tempPath = null;

            lock (stateGate) lastSnapshotAt = DateTimeOffset.Now;
            Prune();
            latest = ReadLatest();
            AppLog.Notify($"已创建备份[{name}]（{manifest.Files.Count} 个文件，{reason}）。");
            return target;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "创建备份失败");
            return null;
        }
        finally
        {
            if (tempPath != null)
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch (Exception e)
                {
                    AppLog.Error(e, "清理备份临时文件失败");
                }
            }
            gate.Release();
        }
    }

    /// <summary>启动时每日一次：当天已有快照则跳过</summary>
    public async Task<string?> EnsureDailySnapshotAsync(string reason, CancellationToken token = default)
    {
        var current = RefreshLatest();
        if (current != null && current.CreatedAt.ToLocalTime().Date == DateTime.Today)
            return null;
        return await CreateSnapshotAsync(false, reason, token);
    }

    /// <summary>操作成功后的自动快照：2 分钟内最多一次，后台执行不抛异常</summary>
    public Task NotifyAutoSnapshotAsync(string reason)
    {
        lock (stateGate)
        {
            if (DateTimeOffset.Now - lastSnapshotAt < AutoThrottle) return Task.CompletedTask;
            //先占用时间片，避免并发事件同时触发多次快照
            lastSnapshotAt = DateTimeOffset.Now;
        }

        return Task.Run(async () =>
        {
            try
            {
                await CreateSnapshotAsync(false, reason);
            }
            catch (Exception e)
            {
                AppLog.Error(e, "自动备份失败");
            }
        });
    }

    /// <summary>保留最近若干个，并按天保留最近 14 天每天最后一个</summary>
    public void Prune()
    {
        try
        {
            var folder = BackupFolder;
            var files = new DirectoryInfo(folder)
                .GetFiles($"{SnapshotPrefix}*{SnapshotExtension}")
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ToList();
            if (files.Count == 0) return;

            var keep = new HashSet<string>(
                files.Take(KeepRecentCount).Select(file => file.FullName), StringComparer.OrdinalIgnoreCase);

            var earliestDay = DateTime.Today.AddDays(-(KeepDailyDays - 1));
            foreach (var group in files
                         .Where(file => file.LastWriteTime.Date >= earliestDay)
                         .GroupBy(file => file.LastWriteTime.Date))
            {
                keep.Add(group.OrderByDescending(file => file.LastWriteTimeUtc).First().FullName);
            }

            foreach (var file in files)
            {
                if (keep.Contains(file.FullName)) continue;
                try
                {
                    file.Delete();
                }
                catch (Exception e)
                {
                    AppLog.Error(e, $"删除过期备份失败：{file.Name}");
                }
            }
        }
        catch (Exception e)
        {
            AppLog.Error(e, "清理过期备份失败");
        }
    }

    /// <summary>校验快照包并返回恢复计划</summary>
    public static RestorePlan? ValidatePackage(string zipPath, out string? error)
        => RestorePlan.Validate(zipPath, out error);

    /// <summary>缓存中的最近快照信息，可能尚未读到磁盘</summary>
    public SnapshotInfo? GetLatestSnapshot() => latest;

    /// <summary>重新扫描磁盘并返回最近快照</summary>
    public SnapshotInfo? RefreshLatest()
    {
        latest = ReadLatest();
        return latest;
    }

    SnapshotInfo? ReadLatest()
    {
        try
        {
            var file = new DirectoryInfo(BackupFolder)
                .GetFiles($"{SnapshotPrefix}*{SnapshotExtension}")
                .OrderByDescending(item => item.LastWriteTimeUtc)
                .FirstOrDefault();
            if (file == null) return null;

            var reason = string.Empty;
            var includeLogs = false;
            try
            {
                using var archive = ZipFile.OpenRead(file.FullName);
                var entry = archive.GetEntry(ManifestFileName);
                if (entry != null)
                {
                    using var stream = entry.Open();
                    var manifest = JsonSerializer.Deserialize<BackupManifest>(stream);
                    if (manifest != null)
                    {
                        reason = manifest.Reason;
                        includeLogs = manifest.IncludeLogs;
                    }
                }
            }
            catch (Exception e)
            {
                AppLog.Error(e, "读取备份清单失败");
            }

            return new SnapshotInfo(file.FullName, new DateTimeOffset(file.LastWriteTime), includeLogs, reason);
        }
        catch (Exception e)
        {
            AppLog.Error(e, "扫描备份目录失败");
            return null;
        }
    }

    /// <summary>收集快照文件：库数据库、订阅当前与上一版本、设置，可选日志</summary>
    List<string> CollectFiles(bool includeLogs)
    {
        var files = new List<string>();

        var localRoot = Path.Combine(dataRoot, "Local");
        if (Directory.Exists(localRoot))
        {
            foreach (var directory in Directory.EnumerateDirectories(localRoot))
            {
                var database = Path.Combine(directory, AppConfig.DefaultDatabaseFileName);
                if (File.Exists(database)) files.Add(database);
            }
        }

        var subscriptionRoot = Path.Combine(dataRoot, "Subscriptions");
        if (Directory.Exists(subscriptionRoot))
        {
            foreach (var directory in Directory.EnumerateDirectories(subscriptionRoot))
            {
                foreach (var name in (string[])["current.db", "previous.db"])
                {
                    var path = Path.Combine(directory, name);
                    if (File.Exists(path)) files.Add(path);
                }
            }
        }

        var settings = Path.Combine(programRoot, "Data", "settings.json");
        if (File.Exists(settings)) files.Add(settings);

        if (includeLogs)
        {
            foreach (var name in LogFileNames)
            {
                var path = Path.Combine(logRoot, name);
                if (File.Exists(path)) files.Add(path);
            }
        }

        return files;
    }

    /// <summary>把绝对路径转成 zip 条目名；位于程序目录之外的文件不纳入备份</summary>
    string? ToEntryName(string file)
    {
        var relative = Path.GetRelativePath(programRoot, file);
        if (Path.IsPathRooted(relative) ||
            relative.StartsWith("..", StringComparison.Ordinal) ||
            relative.Contains($"{Path.DirectorySeparatorChar}..", StringComparison.Ordinal))
            return null;
        return relative.Replace('\\', '/');
    }

    /// <summary>以共享读取方式打开文件，避免数据库正在使用时无法读取</summary>
    static FileStream OpenSharedRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>
    /// 边写入 zip 边计算 SHA256：数据库可能在写入期间变化，
    /// 这样清单里的大小与哈希始终与包内实际内容一致。
    /// </summary>
    static async Task<(long Size, string Sha256)> WriteEntryAsync(
        string path, ZipArchiveEntry entry, CancellationToken token)
    {
        using var source = OpenSharedRead(path);
        using var destination = entry.Open();
        using var sha = SHA256.Create();

        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, token)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), token);
            sha.TransformBlock(buffer, 0, read, buffer, 0);
            total += read;
        }
        sha.TransformFinalBlock([], 0, 0);

        var hash = sha.Hash == null ? string.Empty : Convert.ToHexString(sha.Hash).ToLowerInvariant();
        return (total, hash);
    }
}
