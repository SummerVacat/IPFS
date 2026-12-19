namespace IPFSMediaLibrary.Services;

/// <summary>一条等待上传的任务：目标本地库 + 专辑目录路径</summary>
public sealed record UploadRequest(string LibraryId, string FolderPath, string AlbumName, string Key);

/// <summary>上传任务结束事件参数</summary>
public sealed class UploadCompletedEventArgs(
    UploadRequest request,
    bool success,
    bool canceled,
    Exception? error,
    int remainingCount) : EventArgs
{
    public UploadRequest Request { get; } = request;
    public bool Success { get; } = success;
    public bool Canceled { get; } = canceled;
    public Exception? Error { get; } = error;
    public int RemainingCount { get; } = remainingCount;
}

/// <summary>
/// 上传队列：全局单 worker 顺序执行上传任务，上传进行中可继续入队。
/// Queue 与去重集合的所有访问都在 lock 内，worker 通过 SemaphoreSlim 异步等待。
/// </summary>
public sealed class UploadQueueService : IDisposable
{
    readonly LibraryService libraries;
    readonly IProgress<string> progress;

    readonly object queueLock = new();
    readonly Queue<UploadRequest> queue = new();
    readonly HashSet<string> queuedKeys = new(StringComparer.OrdinalIgnoreCase);
    readonly SemaphoreSlim signal = new(0);
    readonly CancellationTokenSource disposeCts = new();
    Task? worker;

    UploadRequest? current;
    CancellationTokenSource? currentCts;
    TaskCompletionSource<bool>? currentDone;
    bool disposed;

    public UploadQueueService(LibraryService libraries, IProgress<string> progress)
    {
        this.libraries = libraries;
        this.progress = progress;
    }

    /// <summary>上传队列发生变化（入队、开始、结束、取消）时触发，可能在后台线程</summary>
    public event EventHandler? StateChanged;

    /// <summary>单个上传任务结束时触发，可能在后台线程</summary>
    public event EventHandler<UploadCompletedEventArgs>? Completed;

    public bool IsUploading
    {
        get { lock (queueLock) return current != null || queue.Count > 0; }
    }

    public int PendingCount
    {
        get { lock (queueLock) return queue.Count; }
    }

    public string? CurrentAlbumName
    {
        get { lock (queueLock) return current?.AlbumName; }
    }

    /// <summary>批量入队：按选择顺序加入目标本地库；重复目录跳过并提示</summary>
    public void EnqueueMany(LocalLibrary library, IEnumerable<string> folderPaths)
    {
        if (library == null) return;
        foreach (var rawPath in folderPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            var folderPath = rawPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(folderPath))
            {
                progress.Report($"目录不存在，已跳过：{rawPath}");
                continue;
            }

            var albumName = Path.GetFileName(folderPath);
            var fullPath = Path.GetFullPath(folderPath);
            var key = $"{library.Id}\0{fullPath}";
            bool duplicate = false;
            bool added = false;
            lock (queueLock)
            {
                if (disposed) return;
                if (queuedKeys.Contains(key))
                {
                    duplicate = true;
                }
                else
                {
                    queuedKeys.Add(key);
                    queue.Enqueue(new UploadRequest(library.Id, folderPath, albumName, key));
                    added = true;
                }
            }

            if (duplicate)
            {
                progress.Report($"该文件夹已在上传队列中：{albumName}");
                continue;
            }
            if (added)
            {
                EnsureWorker();
                signal.Release();
                NotifyStateChanged();
            }
        }
    }

    /// <summary>取消当前正在上传的任务并清空全部待上传任务</summary>
    public void CancelAll()
    {
        int cleared;
        CancellationTokenSource? cts;
        lock (queueLock)
        {
            cleared = queue.Count;
            queue.Clear();
            queuedKeys.Clear();
            if (current != null) queuedKeys.Add(current.Key);
            cts = currentCts;
        }
        cts?.Cancel();
        progress.Report($"已取消上传：取消当前任务并清空 {cleared} 个待上传任务。");
        NotifyStateChanged();
    }

    /// <summary>删除本地库前：移除该库排队任务，若正在上传该库则取消并等待当前任务结束</summary>
    public async Task CancelLibraryAsync(LocalLibrary library)
    {
        Task? waitTask = null;
        lock (queueLock)
        {
            var remaining = queue.Where(item => !string.Equals(item.LibraryId, library.Id, StringComparison.Ordinal)).ToList();
            queue.Clear();
            foreach (var item in remaining) queue.Enqueue(item);

            queuedKeys.Clear();
            foreach (var item in remaining) queuedKeys.Add(item.Key);
            if (current != null) queuedKeys.Add(current.Key);

            if (current != null && string.Equals(current.LibraryId, library.Id, StringComparison.Ordinal))
            {
                currentCts?.Cancel();
                waitTask = currentDone?.Task;
            }
        }

        if (waitTask != null)
        {
            try
            {
                await waitTask;
            }
            catch (Exception e)
            {
                AppLog.Error(e, $"等待本地库[{library.Name}]在途上传结束失败");
            }
        }
        NotifyStateChanged();
    }

    void EnsureWorker()
    {
        lock (queueLock)
        {
            if (worker is { IsCompleted: false }) return;
            worker = Task.Run(PumpAsync);
        }
    }

    async Task PumpAsync()
    {
        try
        {
            while (true)
            {
                await signal.WaitAsync(disposeCts.Token);
                UploadRequest request;
                CancellationTokenSource cts;
                TaskCompletionSource<bool> done;
                lock (queueLock)
                {
                    if (!queue.TryDequeue(out request!)) continue;
                    if (!libraries.Libraries.Any(lib => string.Equals(lib.Id, request.LibraryId, StringComparison.Ordinal)))
                    {
                        queuedKeys.Remove(request.Key);
                        continue;
                    }
                    current = request;
                    cts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token);
                    currentCts = cts;
                    done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    currentDone = done;
                }
                NotifyStateChanged();

                bool success = false;
                bool canceled = false;
                Exception? error = null;
                try
                {
                    var library = libraries.Libraries.FirstOrDefault(lib =>
                        string.Equals(lib.Id, request.LibraryId, StringComparison.Ordinal));
                    if (library == null)
                    {
                        canceled = true;
                    }
                    else
                    {
                        progress.Report($"上传 {request.AlbumName} 中…（队列剩余 {PendingCount}）");
                        await libraries.GetInitializedAsync(library, progress, cts.Token);
                        var service = libraries.GetService(library);
                        await service.UploadAsync(request.FolderPath, progress, cts.Token);
                        success = true;
                    }
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    canceled = true;
                }
                catch (Exception e)
                {
                    error = e;
                    AppLog.Error(e, $"上传专辑[{request.AlbumName}]失败", isDetail: true);
                }
                finally
                {
                    lock (queueLock)
                    {
                        queuedKeys.Remove(request.Key);
                        if (ReferenceEquals(current, request))
                        {
                            current = null;
                            currentCts = null;
                            currentDone = null;
                        }
                    }
                    cts.Dispose();
                    done.TrySetResult(true);
                    NotifyStateChanged();
                }

                Completed?.Invoke(this, new UploadCompletedEventArgs(request, success, canceled, error, PendingCount));
            }
        }
        catch (OperationCanceledException)
        {
            //程序退出时结束循环
        }
    }

    void NotifyStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        lock (queueLock)
        {
            if (disposed) return;
            disposed = true;
            queue.Clear();
            queuedKeys.Clear();
        }
        disposeCts.Cancel();
    }
}
