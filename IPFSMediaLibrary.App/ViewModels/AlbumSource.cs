namespace IPFSMediaLibrary.ViewModels;

/// <summary>
/// 首页左栏的数据源条目：某个本地库或某条远程订阅。
/// 用统一记录表示两类来源，便于 ListBox 选中与切换。
/// </summary>
/// <param name="Name">显示名</param>
/// <param name="Library">本地库；远程订阅时为 null</param>
/// <param name="Subscription">远程订阅；本地库时为 null</param>
public sealed record AlbumSource(string Name, LocalLibrary? Library, IpnsSubscription? Subscription)
{
    /// <summary>是否为本地库（可上传、删除、发布）</summary>
    public bool IsLocal => Library != null;

    /// <summary>是否为固定 CID 快照订阅</summary>
    public bool IsSnapshot => Subscription?.IsSnapshot ?? false;

    /// <summary>是否为可跟随更新的 IPNS 订阅</summary>
    public bool IsRemoteIpns => !IsLocal && !IsSnapshot;
}
