namespace IPFSMediaLibrary;

/// <summary>IPNS 发布结果：成功时带发布值与所用密钥名，失败时带异常；同时携带来源库信息</summary>
public sealed record IpnsPublishResult(
    string? Value,
    Exception? Error,
    string? KeyName = null,
    string? LibraryId = null,
    string? LibraryName = null);

/// <summary>
/// IPNS 发布部分：只负责执行一次完整的数据库快照发布，队列调度由 LibraryService 统一管理。
/// </summary>
public partial class IPFSService
{
    /// <summary>发布串行锁：防止同一库被重复并发发布</summary>
    readonly SemaphoreSlim publishGate = new(1, 1);

    /// <summary>该库的发布暂存目录：Data/Publish/&lt;库Id&gt;，多库并发发布互不干扰</summary>
    public string PublishDirectoryPath => Library.PublishDirectoryPath;

    /// <summary>把发布请求交给 LibraryService 的统一后台发布队列，立即返回</summary>
    public void RequestPublish() => publishRequester?.Invoke(this);

    /// <summary>
    /// 执行一次数据库快照发布（构建快照 → 上传快照 → name/publish → 回写发布状态）。
    /// 由 LibraryService 的发布 worker 调用；异常由调用方处理并上报。
    /// </summary>
    public async Task<IpnsPublishResult> PublishOnceAsync(CancellationToken token = default)
    {
        await publishGate.WaitAsync(token);
        try
        {
            var keyName = Library.PublishKeyName;
            var folder = await UploadDatabaseSnapshotAsync(token);
            var value = await IPFSHttpAPI.PublishIPNSAsync(folder.Hash, keyName, token: token);
            SavePublishedState(folder.Hash);
            return new IpnsPublishResult(value, null, keyName, Library.Id, Library.Name);
        }
        finally
        {
            publishGate.Release();
        }
    }

    /// <summary>
    /// 准备并上传发布用的数据库快照：清空 Data/Publish，复制数据库并写入 manifest，
    /// 再把两个文件作为一次请求上传，得到包装目录 CID。
    /// </summary>
    async Task<FolderData> UploadDatabaseSnapshotAsync(CancellationToken token)
    {
        Directory.CreateDirectory(PublishDirectoryPath);
        foreach (var file in Directory.GetFiles(PublishDirectoryPath))
            File.Delete(file);
        foreach (var dir in Directory.GetDirectories(PublishDirectoryPath))
            Directory.Delete(dir, true);

        var snapshotPath = Path.Combine(PublishDirectoryPath, DatabaseManifest.DatabaseFileName);
        await dbGate.WaitAsync(token);
        try
        {
            File.Copy(SQLKit.DatabaseFilePath, snapshotPath, overwrite: true);
        }
        finally
        {
            dbGate.Release();
        }

        var manifest = new DatabaseManifest
        {
            Schema = DatabaseManifest.CurrentSchema,
            Name = Library.Name,
            Author = AppConfig.AuthorName,
            Database = DatabaseManifest.DatabaseFileName,
            PublishedAt = DateTimeOffset.Now.ToString("O"),
            Sha256 = DatabaseManifest.ComputeSha256(snapshotPath)
        };
        await File.WriteAllTextAsync(
            Path.Combine(PublishDirectoryPath, DatabaseManifest.FileName),
            manifest.ToJson(), token);

        return await IPFSHttpAPI.UploadFolderAsync(PublishDirectoryPath, token: token);
    }

    /// <summary>发布成功后回写该库的最近发布目录 CID 与时间（持久化由队列 worker 统一完成）</summary>
    void SavePublishedState(string? folderCid)
    {
        if (string.IsNullOrWhiteSpace(folderCid)) return;
        Library.LastPublishedCid = folderCid;
        Library.LastPublishedAt = DateTimeOffset.Now.ToString("O");
    }

    /// <summary>该库服务释放：在途请求由 LibraryService 取消，信号量留给进程回收避免与在途调用竞态</summary>
    public void Dispose()
    {
    }
}
