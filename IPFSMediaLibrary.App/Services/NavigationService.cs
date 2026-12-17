using CommunityToolkit.Mvvm.ComponentModel;

namespace IPFSMediaLibrary.Services;

/// <summary>
/// 页面导航抽象：单窗口内切换页面，并维护返回栈。
/// </summary>
public interface INavigationService
{
    /// <summary>当前显示的页面视图模型</summary>
    ObservableObject? CurrentPage { get; }

    /// <summary>是否可以返回上一页</summary>
    bool CanGoBack { get; }

    /// <summary>压栈并跳转到新页面</summary>
    void Navigate(ObservableObject page);

    /// <summary>清空返回栈并切换到根页面</summary>
    void NavigateRoot(ObservableObject page);

    /// <summary>返回上一页，并释放被弹出的页面</summary>
    void NavigateBack();
}
/// <summary>
/// 轻量页面导航实现：用栈保存历史，页面切换由 Shell 的 ContentControl 呈现。
/// </summary>
public sealed partial class NavigationService : ObservableObject, INavigationService, IDisposable
{
    readonly Stack<ObservableObject> history = new();
    bool disposed;

    [ObservableProperty]
    private ObservableObject? currentPage;

    [ObservableProperty]
    private bool canGoBack;
    
    /// <summary>
    /// 导航到指定页面，并将当前页面压入返回栈
    /// </summary>
    /// <param name="page">目标页面</param>
    public void Navigate(ObservableObject page)
    {
        if (ReferenceEquals(CurrentPage, page)) return;
        if (CurrentPage != null) history.Push(CurrentPage);
        CurrentPage = page;
        CanGoBack = history.Count > 0;
    }
    /// <summary>
    /// 导航回根页面，清空返回栈。若当前已在根页面，则清空返回栈并保持在根页面。
    /// 返回栈中的页面已不可达，需一并释放，否则页面会继续订阅共享服务事件。
    /// </summary>
    public void NavigateRoot(ObservableObject page)
    {
        if (ReferenceEquals(CurrentPage, page))
        {
            DisposeHistory(page);
            history.Clear();
            CanGoBack = false;
            return;
        }

        var old = CurrentPage;
        DisposeHistory(page);
        history.Clear();
        CurrentPage = page;
        CanGoBack = false;
        DisposePage(old);
    }

    /// <summary>释放返回栈中的页面；目标是根页面自身时保留，避免把即将显示的页面释放掉</summary>
    void DisposeHistory(ObservableObject keep)
    {
        while (history.Count > 0)
        {
            var page = history.Pop();
            if (!ReferenceEquals(page, keep)) DisposePage(page);
        }
    }
    /// <summary>
    /// 导航回上一页，并释放被弹出的页面
    /// </summary>
    public void NavigateBack()
    {
        if (history.Count == 0) return;

        var old = CurrentPage;
        CurrentPage = history.Pop();
        CanGoBack = history.Count > 0;
        DisposePage(old);
    }
    /// <summary>
    /// 释放当前页与返回栈中的全部页面，并清空导航状态。
    /// 用于窗口关闭时统一回收页面资源。
    /// </summary>
    public void DisposePages()
    {
        DisposePage(CurrentPage);
        while (history.Count > 0)
            DisposePage(history.Pop());

        CurrentPage = null;
        CanGoBack = false;
    }

    /// <summary>统一释放入口：幂等释放当前页面与返回栈（由 ServiceHub.Dispose 最先调用）</summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        DisposePages();
    }

    /// <summary>页面离开可视树后释放其资源（详情页会在此停止播放并释放位图）</summary>
    static void DisposePage(ObservableObject? page)
    {
        if (page is IDisposable disposable) disposable.Dispose();
    }
}
