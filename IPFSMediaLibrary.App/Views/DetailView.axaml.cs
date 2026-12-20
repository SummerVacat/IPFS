using Avalonia.Controls;
using Avalonia.Input;
using IPFSMediaLibrary.ViewModels;
using IPFSMediaLibrary.Views.Helpers;
using System.ComponentModel;

namespace IPFSMediaLibrary.Views;

/// <summary>详情页：专辑信息、文件列表、预览与内置播放器。</summary>
public partial class DetailView : UserControl
{
    DetailViewModel? boundViewModel;
    ControlsAutoHide? autoHide;

    /// <summary>进入影院模式前的文件列表列宽，退出后恢复</summary>
    double lastFileListWidth = 300;

    public DetailView()
    {
        InitializeComponent();

        AttachedToVisualTree += (_, _) =>
        {
            AttachPlayer();
            autoHide = new ControlsAutoHide(ControlsBar, CanAutoHide);
        };
        DataContextChanged += (_, _) => AttachPlayer();
        DetachedFromVisualTree += (_, _) =>
        {
            autoHide?.Dispose();
            autoHide = null;
            UnbindViewModel();
            (DataContext as DetailViewModel)?.StopPlayback();
        };
    }

    /// <summary>只在视频播放中允许自动收起；未播放或图片/文本预览时控制条常显</summary>
    bool CanAutoHide() => boundViewModel is { IsVideoMode: true, IsPlaying: true };
    /// <summary>
    /// 
    /// </summary>
    void AttachPlayer()
    {
        UnbindViewModel();
        boundViewModel = DataContext as DetailViewModel;
        if (boundViewModel == null) return;

        boundViewModel.PropertyChanged += OnViewModelPropertyChanged;
        VideoSurface.MediaPlayer = boundViewModel.Playback.MediaPlayer;
        PositionSlider.AttachScrub(boundViewModel.Scrub);
        ControlsBar.IsVisible = true;
        UpdateFileListColumn();
    }

    void UnbindViewModel()
    {
        if (boundViewModel != null)
            boundViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        boundViewModel = null;
    }

    /// <summary>切换到视频或开始播放时立即唤出控制条，避免鼠标没动就一直看不到按钮</summary>
    void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DetailViewModel.IsExtended))
        {
            UpdateFileListColumn();
            return;
        }
        if (e.PropertyName is not (nameof(DetailViewModel.IsVideoMode) or nameof(DetailViewModel.IsPlaying))) return;
        autoHide?.Wake();
    }

    /// <summary>影院模式隐藏左列时把列宽归零，退出后恢复用户拖动后的宽度</summary>
    void UpdateFileListColumn()
    {
        if (boundViewModel == null || BodyGrid.ColumnDefinitions.Count < 2) return;

        var column = BodyGrid.ColumnDefinitions[0];
        if (boundViewModel.IsExtended)
        {
            if (column.Width.Value > 0) lastFileListWidth = column.Width.Value;
            //只把 Width 设为 0 不够：MinWidth 仍会占位，必须一并放开
            column.MinWidth = 0;
            column.MaxWidth = double.PositiveInfinity;
            column.Width = new GridLength(0);
            BodyGrid.ColumnDefinitions[1].Width = new GridLength(0);
        }
        else
        {
            column.MinWidth = 160;
            column.MaxWidth = 800;
            column.Width = new GridLength(lastFileListWidth);
            BodyGrid.ColumnDefinitions[1].Width = new GridLength(5);
        }
    }

    void OnFileDoubleTapped(object? sender, TappedEventArgs e)
        => (DataContext as DetailViewModel)?.ActivateSelected();
}
