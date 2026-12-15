using Avalonia.Controls;
using Avalonia.Interactivity;
using IPFSMediaLibrary.ViewModels;

namespace IPFSMediaLibrary.Views;

/// <summary>设置页：连接信息、IPNS 订阅、CID 查询与运行日志。</summary>
public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    /// <summary>别名输入框失焦时保存（清空表示跟随数据仓库名称）</summary>
    void OnAliasLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: IpnsSubscription sub }) return;
        if (DataContext is SettingsViewModel vm) vm.CommitAlias(sub);
    }

    /// <summary>本地库发布目标下拉切换：校验失败时把选中项恢复为该库当前值</summary>
    async void OnLibraryKeySelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox combo) return;
        if (combo.DataContext is not LocalLibrary library) return;
        if (DataContext is not SettingsViewModel vm) return;
        if (combo.SelectedItem is not string selected) return;
        if (string.Equals(selected, library.PublishKeyName, StringComparison.Ordinal)) return;

        if (!await vm.ChangeLibraryKeyAsync(library, selected))
            combo.SelectedItem = library.PublishKeyName;
    }
}
