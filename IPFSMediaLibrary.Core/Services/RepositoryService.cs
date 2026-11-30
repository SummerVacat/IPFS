namespace IPFSMediaLibrary;

/// <summary>
/// 节点级仓库维护：远程专辑缓存、解除缓存与 repo/gc。
/// 这些操作不属于任何单个本地库，因此从 IPFSService 抽出，并用一把全局信号量串行，
/// 避免多库场景下 pin 与 GC 并发导致固定状态错乱。
/// </summary>
public sealed class RepositoryService(LibraryService libraries)
{
    /// <summary>缓存固定、解除固定与仓库清理共用的串行门（进程内唯一）</summary>
    static readonly SemaphoreSlim repoGate = new(1, 1);

    /// <summary>
    /// 缓存远程专辑：递归固定根 CID，拉取整棵目录树后即可离线浏览。
    /// 取消后已下载的块残留但未固定，不计为已缓存。
    /// </summary>
    public async Task<bool> CacheAlbumAsync(Album album, IProgress<string>? progress, CancellationToken token = default)
    {
        var acquired = false;
        try
        {
            await repoGate.WaitAsync(token);
            acquired = true;
            progress?.Report($"正在缓存[{album.Name}]…");
            await IPFSHttpAPI.PinAddAsync(album.Hash, "recursive", token);
            progress?.Report($"已缓存[{album.Name}]，可离线浏览；本机已开始作为提供者分享该专辑。");
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            progress?.Report($"已取消缓存[{album.Name}]。");
            return false;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "缓存专辑失败");
            progress?.Report($"缓存[{album.Name}]失败：{e.Message}");
            return false;
        }
        finally
        {
            if (acquired) repoGate.Release();
        }
    }

    /// <summary>
    /// 解除远程专辑的缓存固定：只做 pin/rm，不执行 repo gc，磁盘空间由设置页手动清理释放。
    /// 同一 CID 属于任一本地库的专辑时拒绝解除，保护本地专辑的固定。
    /// </summary>
    public async Task<bool> UncacheAlbumAsync(Album album, IProgress<string>? progress)
    {
        //跨全部本地库判断：非激活库的专辑同样不能失去固定
        var localRoots = await libraries.GetAllLocalAlbumRootsAsync();
        if (localRoots.Contains(album.Hash))
        {
            progress?.Report($"该 CID 同时属于本地专辑，不能删除[{album.Name}]的缓存。");
            return false;
        }

        try
        {
            await repoGate.WaitAsync();
            await IPFSHttpAPI.PinRemoveAsync(album.Hash);
            progress?.Report($"已解除[{album.Name}]的缓存固定，本机不再提供该专辑内容；磁盘空间将在设置页清理仓库时释放。");
            return true;
        }
        catch (HttpRequestException e) when (e.Message.Contains("not pinned", StringComparison.OrdinalIgnoreCase))
        {
            progress?.Report($"[{album.Name}]当前未缓存.");
            return false;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "解除专辑缓存失败");
            progress?.Report($"删除[{album.Name}]缓存失败：{e.Message}");
            return false;
        }
        finally
        {
            repoGate.Release();
        }
    }

    /// <summary>
    /// 清理仓库中所有未固定数据（repo/gc）：本地专辑与缓存专辑的递归固定不受影响。
    /// 清理前后各取一次 repo/stat，用于在日志中给出释放空间。
    /// </summary>
    public async Task<bool> CleanupRepositoryAsync(IProgress<string>? progress, CancellationToken token = default)
    {
        var acquired = false;
        try
        {
            await repoGate.WaitAsync(token);
            acquired = true;

            var before = await TryGetRepoSizeAsync(token);
            progress?.Report("正在清理未固定数据…");
            await IPFSHttpAPI.RepoGcAsync(token);
            var after = await TryGetRepoSizeAsync(token);

            if (before != null && after != null && before - after > 0)
                progress?.Report($"已清理未固定数据，释放约 {FormatSize(before.Value - after.Value)}；被清理的内容本机不再提供。");
            else
                progress?.Report("未固定数据清理完成；被清理的内容本机不再提供。");
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            progress?.Report("已取消清理未固定数据。");
            return false;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "清理仓库失败");
            progress?.Report($"清理未固定数据失败：{e.Message}");
            return false;
        }
        finally
        {
            if (acquired) repoGate.Release();
        }
    }

    static async Task<long?> TryGetRepoSizeAsync(CancellationToken token)
    {
        try
        {
            return (await IPFSHttpAPI.RepoStatAsync(token))?.RepoSize;
        }
        catch (Exception e)
        {
            AppLog.Error(e, "读取仓库容量失败");
            return null;
        }
    }

    static string FormatSize(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024.0:F1} MB" : $"{bytes / 1024.0:F1} KB";
}
