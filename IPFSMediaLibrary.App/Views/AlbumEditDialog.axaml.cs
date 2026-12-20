using Avalonia.Controls;
using Avalonia.Input;
using IPFSMediaLibrary.ViewModels;

namespace IPFSMediaLibrary.Views;

/// <summary>编辑专辑元数据对话框：布局在 XAML，逻辑由 AlbumEditViewModel 承担</summary>
public partial class AlbumEditDialog : Window
{
    public AlbumEditDialog()
    {
        InitializeComponent();
    }

    /// <summary>标签输入框回车时添加标签</summary>
    void OnTagInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (DataContext is AlbumEditViewModel vm && vm.AddTagCommand.CanExecute(null))
        {
            vm.AddTagCommand.Execute(null);
            e.Handled = true;
        }
    }
}
