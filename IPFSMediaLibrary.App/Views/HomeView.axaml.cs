using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using IPFSMediaLibrary.ViewModels;

namespace IPFSMediaLibrary.Views;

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
    /// 左栏数据源右键：为被点的条目临时构建菜单并打开。
    /// 不再复用共享的 ContextMenu 资源，避免拿不到 PlacementTarget 时菜单项全部失效。
    /// </summary>
    void OnSourcePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control target || target.DataContext is not AlbumSource source) return;
        if (DataContext is not HomeViewModel vm) return;
        if (!e.GetCurrentPoint(target).Properties.IsRightButtonPressed) return;

        e.Handled = true;
        vm.MenuSource = source;

        var menu = new ContextMenu();
        if (source.Library is { } library)
        {
            //分享相关操作集中放在第一部分：上传、发布、复制分享文本
            menu.Items.Add(new MenuItem
            {
                Header = "上传专辑",
                Command = vm.UploadToLibraryCommand,
                CommandParameter = source
            });

            var publish = new MenuItem { Header = "发布到 IPNS" };
            //先放占位子项：让菜单首次测量就为子菜单箭头留出宽度，避免异步填充后箭头被裁掉
            publish.Items.Add(new MenuItem { Header = "正在读取密钥…", IsEnabled = false });
            menu.Items.Add(publish);
            _ = FillPublishMenuAsync(vm, library, publish);

            menu.Items.Add(new MenuItem { Header = "复制分享文本", Command = vm.CopyLibraryShareTextCommand });

            //库维护操作单独一组
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = "重命名", Command = vm.RenameLibraryCommand });
            menu.Items.Add(new MenuItem { Header = "打开目录", Command = vm.OpenLibraryFolderCommand });
            menu.Items.Add(new MenuItem { Header = "删除本地库", Command = vm.DeleteLibraryCommand });
        }

        if (source.Subscription is { } sub)
        {
            var update = new MenuItem
            {
                Header = "更新订阅",
                Command = vm.UpdateSubscriptionCommand,
                CommandParameter = sub,
                IsEnabled = !sub.IsSnapshot
            };
            ToolTip.SetTip(update, sub.IsSnapshot
                ? "快照订阅不跟随更新，如需新版本请重新订阅新的 CID。"
                : "从 IPNS 解析并下载最新版本");
            menu.Items.Add(update);
        }

        //新建本地库与选中项无关，与远程库菜单一样固定放在最下方
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "新建本地库", Command = vm.CreateLibraryCommand });

        menu.Open(target);
    }

    /// <summary>按节点上的密钥动态填充「发布到 IPNS」子菜单，勾选当前库使用的密钥</summary>
    static async Task FillPublishMenuAsync(HomeViewModel vm, LocalLibrary library, MenuItem publish)
    {
        var keys = await vm.LoadPublishKeyNamesAsync();
        //占位项换成真实密钥列表
        publish.Items.Clear();
        if (keys.Count == 0)
        {
            publish.Items.Add(new MenuItem
            {
                Header = vm.IsNodeReady ? "未读取到密钥，请在设置页重试" : "节点未就绪，请稍后重试",
                IsEnabled = false
            });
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
            publish.Items.Add(item);
        }
    }
}
