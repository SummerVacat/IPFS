using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using IPFS.ViewModels;

namespace IPFS.Services;

/// <summary>
/// 基于顶层容器的对话框服务：文件选择、剪贴板与确认框。
/// 只依赖 <see cref="TopLevel"/>，由组合根传入；视图模型通过 <see cref="IDialogService"/> 使用。
/// </summary>
public sealed class DialogService(TopLevel owner) : IDialogService
{
    /// <summary>模态确认框的宿主：TopLevel 各实现中只有 Window 能承载对话框</summary>
    readonly Window window = owner as Window
        ?? throw new ArgumentException("确认框需要 Window 类型的宿主。", nameof(owner));

    public async Task<string?> PickFolderAsync(string title)
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });
        return folders.Count == 0 ? null : folders[0].Path.LocalPath;
    }

    public async Task<string?> PickVideoFileAsync(string title)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("视频文件")
                {
                    Patterns = ["*.mp4", "*.mkv", "*.avi", "*.mov", "*.flv", "*.wmv", "*.ts", "*.webm"]
                }
            ]
        });
        return files.Count == 0 ? null : files[0].Path.LocalPath;
    }

    public async Task CopyToClipboardAsync(string text)
    {
        var clipboard = owner.Clipboard;
        if (clipboard != null)
            await clipboard.SetValueAsync(DataFormat.Text, text);
    }

    public async Task<LibraryEditResult?> EditLibraryAsync(
        string title,
        string initialName,
        string? initialPublishKeyName,
        IReadOnlyList<string> publishKeyOptions,
        Func<string, string?>? validateName)
    {
        LibraryEditResult? result = null;
        var nameBox = new TextBox
        {
            Text = initialName,
            PlaceholderText = "本地库名称（最多 32 个字符）"
        };
        var errorBlock = new TextBlock
        {
            Foreground = Brushes.OrangeRed,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };

        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = "本地库名称" });
        panel.Children.Add(nameBox);

        ComboBox? keyBox = null;
        if (publishKeyOptions.Count > 0)
        {
            panel.Children.Add(new TextBlock { Text = "发布到 IPNS 密钥" });
            keyBox = new ComboBox
            {
                ItemsSource = publishKeyOptions.ToList(),
                SelectedItem = initialPublishKeyName,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            panel.Children.Add(keyBox);
        }
        panel.Children.Add(errorBlock);

        var okButton = new Button
        {
            Content = "确定",
            MinWidth = 80,
            IsDefault = true,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        var cancelButton = new Button
        {
            Content = "取消",
            MinWidth = 80,
            IsCancel = true,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { cancelButton, okButton }
        });

        void Validate()
        {
            var error = validateName?.Invoke(nameBox.Text ?? string.Empty);
            okButton.IsEnabled = error == null;
            errorBlock.Text = error ?? string.Empty;
            errorBlock.IsVisible = error != null;
        }

        nameBox.TextChanged += (_, _) => Validate();
        Validate();

        var dialog = new Window
        {
            Title = title,
            Width = 400,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = panel
        };

        okButton.Click += (_, _) =>
        {
            var error = validateName?.Invoke(nameBox.Text ?? string.Empty);
            if (error != null)
            {
                errorBlock.Text = error;
                errorBlock.IsVisible = true;
                return;
            }
            result = new LibraryEditResult(nameBox.Text?.Trim() ?? string.Empty, keyBox?.SelectedItem as string);
            dialog.Close();
        };
        cancelButton.Click += (_, _) => dialog.Close();

        await dialog.ShowDialog(window);
        return result;
    }

    public async Task<bool> ConfirmAsync(string title, string message)
    {
        bool confirmed = false;
        var okButton = new Button
        {
            Content = "确定",
            MinWidth = 80,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        var cancelButton = new Button
        {
            Content = "取消",
            MinWidth = 80,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        var dialog = new Window
        {
            Title = title,
            Width = 360,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 16,
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelButton, okButton }
                    }
                }
            }
        };

        okButton.Click += (_, _) => { confirmed = true; dialog.Close(); };
        cancelButton.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(window);
        return confirmed;
    }
}
