using System.ComponentModel;
using Avalonia.Controls;
using IPFS.ViewModels;

namespace IPFS.Views;

/// <summary>首页：数据源左栏、专辑网格/列表、上传与刷新。</summary>
public partial class HomeView : UserControl
{
    public HomeView()
    {
        InitializeComponent();
        //左栏随窗口宽度自动收起/展开（带 5px 迟滞，避免边界抖动）
        SizeChanged += (_, e) => (DataContext as HomeViewModel)?.UpdateSourceBarForWidth(e.NewSize.Width);
    }

    /// <summary>共享右键菜单：打开时跟随当前右键项的 DataContext，避免沿用上一项</summary>
    void AlbumMenuOpening(object? sender, CancelEventArgs e)
    {
        if (sender is ContextMenu menu && menu.PlacementTarget is Control target)
            menu.DataContext = target.DataContext;
    }

    /// <summary>
    /// 左栏右键菜单：菜单绑定首页 VM（命令都在 VM 上），同时记录当前指向的数据源，
    /// 并按节点上的密钥动态生成「发布到 IPNS」子菜单。
    /// </summary>
    async void SourceMenuOpening(object? sender, CancelEventArgs e)
    {
        if (sender is not ContextMenu menu || menu.PlacementTarget is not Control target) return;
        if (DataContext is not HomeViewModel vm) return;

        menu.DataContext = vm;
        vm.MenuSource = target.DataContext as AlbumSource;
        if (vm.MenuSource?.Library is not { } library) return;

        var publishItem = menu.Items.OfType<MenuItem>()
            .FirstOrDefault(item => (item.Tag as string) == "publish");
        if (publishItem == null) return;

        publishItem.Items.Clear();
        var keys = await vm.LoadPublishKeyNamesAsync();
        if (keys.Count == 0)
        {
            publishItem.Items.Add(new MenuItem { Header = "未读取到密钥，请在设置页重试", IsEnabled = false });
            return;
        }

        foreach (var key in keys)
        {
            var name = key;
            var item = new MenuItem
            {
                Header = string.Equals(name, library.PublishKeyName, StringComparison.OrdinalIgnoreCase)
                    ? $"✔ {name}"
                    : $"   {name}"
            };
            item.Click += async (_, _) => await vm.ChangePublishKeyAsync(library, name);
            publishItem.Items.Add(item);
        }
    }
}
