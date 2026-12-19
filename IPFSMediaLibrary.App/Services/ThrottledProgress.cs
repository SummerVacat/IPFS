namespace IPFSMediaLibrary.Services;

/// <summary>
/// 对连续重复的进度值去重后直接转发给回调；null 与相同值忽略，线程调度由回调自行处理。
/// </summary>
public sealed class ThrottledProgress<T> : IProgress<T>
{
    static readonly EqualityComparer<T> Comparer = EqualityComparer<T>.Default;

    readonly Action<T> handler;
    readonly object gate = new();
    T? previous;
    bool hasPrevious;

    public ThrottledProgress(Action<T> handler)
        => this.handler = handler ?? throw new ArgumentNullException(nameof(handler));

    public void Report(T value)
    {
        if (value is null) return;
        lock (gate)
        {
            if (hasPrevious && Comparer.Equals(previous, value)) return;
            previous = value;
            hasPrevious = true;
            handler(value);
        }
    }
}
