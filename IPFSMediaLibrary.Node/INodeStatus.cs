namespace IPFSMediaLibrary.Node;

/// <summary>
/// 节点就绪状态的最小契约：供其它模块（如首页封面加载）判断是否需要访问 HTTP API，
/// 并在节点就绪后收到一次通知，避免在节点启动前发起必然失败的请求。
/// </summary>
public interface INodeStatus
{
    /// <summary>节点是否已就绪（内置节点或外部节点正在提供 API）</summary>
    bool IsReady { get; }

    /// <summary>当前节点状态</summary>
    IpfsNodeState State { get; }

    /// <summary>节点状态变化（可能在后台线程触发，界面需切回 UI 线程）</summary>
    event EventHandler? StateChanged;
}
