using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using IPFSMediaLibrary.ViewModels;
using IPFSMediaLibrary.Views;

namespace IPFSMediaLibrary.Services;

/// <summary>
/// 基于顶层容器的对话框服务：文件选择、剪贴板与确认框。
/// 只依赖 <see cref="TopLevel"/>，由组合根传入；视图模型通过 <see cref="IDialogService"/> 使用。
/// </summary>
public sealed class DialogService(TopLevel owner) : IDialogService
{
    /// <summary>模态确认框的宿主：TopLevel 各实现中只有 Window 能承载对话框</summary>
    readonly Window window = owner as Window
        ?? throw new ArgumentException("确认框需要 Window 类型的宿主。", nameof(owner));

    public async Task<string?> PickFolderAsync(string title, string? suggestedFolder = null)
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = await TryGetStartFolderAsync(suggestedFolder, isFile: false)
        });
        return folders.Count == 0 ? null : folders[0].Path.LocalPath;
    }

    public async Task<IReadOnlyList<string>> PickFoldersAsync(string title, string? suggestedFolder = null)
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = true,
            SuggestedStartLocation = await TryGetStartFolderAsync(suggestedFolder, isFile: false)
        });
        return folders.Count == 0
            ? []
            : folders.Select(folder => folder.Path.LocalPath).ToList();
    }

    /// <summary>把本地路径转换为选择器起点；路径不存在时返回 null，退回系统默认位置</summary>
    async Task<IStorageFolder?> TryGetStartFolderAsync(string? path, bool isFile)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        //文件选择器允许直接传入目录作为起点；其余情况取所在目录
        var directory = isFile && !Directory.Exists(path) ? Path.GetDirectoryName(path) : path;
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return null;
        try
        {
            return await owner.StorageProvider.TryGetFolderFromPathAsync(directory);
        }
        catch (Exception)
        {
            //起点获取失败不应阻断选择流程，交给系统默认位置
            return null;
        }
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

    public async Task<AlbumEditResult?> EditAlbumAsync(AlbumEditRequest request)
    {
        AlbumEditResult? result = null;
        var viewModel = new AlbumEditViewModel(request);
        var dialog = new AlbumEditDialog { DataContext = viewModel };
        viewModel.Saved += value =>
        {
            result = value;
            dialog.Close();
        };
        viewModel.Canceled += dialog.Close;
        await dialog.ShowDialog(window);
        return result;
    }

    public async Task<string?> PickFileAsync(string title, string filterName, IReadOnlyList<string> patterns,
        string? suggestedFile = null)
    {
        //传入目录时不预填文件名，只定位目录
        var suggestedName = string.IsNullOrWhiteSpace(suggestedFile) || Directory.Exists(suggestedFile)
            ? null
            : Path.GetFileName(suggestedFile);
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = await TryGetStartFolderAsync(suggestedFile, isFile: true),
            SuggestedFileName = suggestedName,
            FileTypeFilter = [new FilePickerFileType(filterName) { Patterns = patterns.ToList() }]
        });
        return files.Count == 0 ? null : files[0].Path.LocalPath;
    }

    public async Task<IReadOnlyList<string>> PickFilesAsync(string title, string filterName, IReadOnlyList<string> patterns)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType(filterName) { Patterns = patterns.ToList() }]
        });
        return files.Select(file => file.Path.LocalPath).ToList();
    }

    /// <summary>手动备份选项：确认后返回是否包含日志，取消返回 null</summary>
    public async Task<BackupSnapshotOptions?> PromptSnapshotOptionsAsync(string title, string message)
    {
        BackupSnapshotOptions? result = null;
        var includeLogs = new CheckBox { Content = "包含日志（app-error.log、node.log）" };
        var okButton = new Button
        {
            Content = "开始备份",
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
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    includeLogs,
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

        okButton.Click += (_, _) =>
        {
            result = new BackupSnapshotOptions(includeLogs.IsChecked == true);
            dialog.Close();
        };
        cancelButton.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(window);
        return result;
    }

    /// <summary>导入密钥：先选方式（文件或备份目录），关闭选择框后再打开系统选择器</summary>
    public async Task<KeyImportSelection?> PickKeyImportAsync()
    {
        //0=取消，1=选择文件，2=选择备份目录
        var choice = 0;
        var fileButton = new Button
        {
            Content = "选择密钥文件…",
            MinWidth = 120,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        var folderButton = new Button
        {
            Content = "选择密钥备份目录…",
            MinWidth = 140,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        var cancelButton = new Button
        {
            Content = "取消",
            MinWidth = 80,
            IsCancel = true,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        var dialog = new Window
        {
            Title = "导入 IPNS 密钥",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = "导入前必须停止节点。选择 .key 密钥文件，或直接选择包含 node.json 的密钥备份目录。\n" +
                               "若备份中含 node.json，会先恢复其中的仓库路径。",
                        TextWrapping = TextWrapping.Wrap
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelButton, folderButton, fileButton }
                    }
                }
            }
        };

        fileButton.Click += (_, _) => { choice = 1; dialog.Close(); };
        folderButton.Click += (_, _) => { choice = 2; dialog.Close(); };
        cancelButton.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(window);

        if (choice == 1)
        {
            var files = await PickFilesAsync("选择密钥文件", "密钥文件", ["*.key", "key_*"]);
            return files.Count == 0 ? null : new KeyImportSelection(files, null);
        }
        if (choice == 2)
        {
            var folder = await PickFolderAsync("选择密钥备份目录");
            return folder == null ? null : new KeyImportSelection(null, folder);
        }
        return null;
    }

    /// <summary>显示微信赞赏码；图片随程序集内嵌，不请求网络</summary>
    public async Task ShowRewardCodeAsync()
    {
        //图片资源在对话框存续期间必须保持有效，关闭后再释放
        using var bitmap = new Bitmap(AssetLoader.Open(new Uri("avares://IPFSMediaLibrary/Assets/WeChatReward-QR.png")));

        var image = new Image
        {
            Source = bitmap,
            Width = 300,
            Height = 300,
            Stretch = Stretch.Uniform
        };
        var hint = new TextBlock
        {
            Text = "如果这个程序对你有帮助，欢迎扫码支持开发。所有功能始终免费。",
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center
        };
        var closeButton = new Button
        {
            Content = "关闭",
            MinWidth = 80,
            IsDefault = true,
            IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };

        var panel = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 12,
            Children = { image, hint, closeButton }
        };
        var dialog = new Window
        {
            Title = "赞赏支持",
            Width = 360,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = panel
        };

        closeButton.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(window);
    }

    public async Task<string?> EditJsonAsync(string title, string filePath, string json)
    {
        string? result = null;

        var editor = new TextBox
        {
            Text = json,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Consolas,Menlo,monospace"),
            FontSize = 12,
            MinHeight = 240,
            AcceptsTab = true
        };

        var okButton = new Button
        {
            Content = "保存",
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

        //用 Grid 让编辑器占满中间剩余高度，窗口拉高时文本框跟着变高
        var pathText = new TextBlock
        {
            Text = filePath,
            FontSize = 11,
            Opacity = 0.6,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { cancelButton, okButton }
        };

        var panel = new Grid
        {
            Margin = new Thickness(16),
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 10
        };
        Grid.SetRow(pathText, 0);
        Grid.SetRow(editor, 1);
        Grid.SetRow(buttonRow, 2);
        panel.Children.Add(pathText);
        panel.Children.Add(editor);
        panel.Children.Add(buttonRow);

        var dialog = new Window
        {
            Title = title,
            Width = 760,
            Height = 620,
            MinWidth = 600,
            MinHeight = 420,
            SizeToContent = SizeToContent.Manual,
            CanResize = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = panel
        };

        okButton.Click += (_, _) =>
        {
            result = editor.Text ?? string.Empty;
            dialog.Close();
        };
        cancelButton.Click += (_, _) => dialog.Close();

        await dialog.ShowDialog(window);
        return result;
    }

    public async Task<string?> PromptAsync(string title, string message, string initialValue,
        Func<string, string?> validate)
    {
        string? result = null;
        var input = new TextBox { Text = initialValue };
        var error = new TextBlock
        {
            FontSize = 12,
            Foreground = Brushes.Firebrick,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };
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
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    input,
                    error,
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

        void Submit()
        {
            var value = input.Text?.Trim() ?? string.Empty;
            var errorText = validate(value);
            if (errorText != null)
            {
                //校验失败保留对话框，直接在输入框下方提示
                error.Text = errorText;
                error.IsVisible = true;
                return;
            }

            result = value;
            dialog.Close();
        }

        okButton.Click += (_, _) => Submit();
        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Submit();
        };
        cancelButton.Click += (_, _) => dialog.Close();
        dialog.Opened += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };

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
