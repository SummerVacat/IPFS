using Avalonia.Controls;
using Avalonia.Styling;
using IPFSMediaLibrary.Services;
using IPFSMediaLibrary.ViewModels;
using IPFSMediaLibrary.Views.Helpers;

namespace IPFSMediaLibrary.Views;

/// <summary>
/// 主窗口外壳：仅负责依赖组装与页面容器，业务逻辑在 Shell/Home/Detail/Node 视图模型中。
/// 关闭时按节点设置隐藏到托盘，托盘「退出」才是真正结束。
/// </summary>
public partial class ShellWindow : Window
{
    readonly ShellViewModel shell;
    bool initialized;
    /// <summary>在APP中被拉起，首次显示或被自启隐藏拉起时初始化一次，避免重复加载数据库，同时绑定ViewModel</summary> 
    public ShellWindow()
    {
        InitializeComponent();

        //先加载用户配置，后续服务都按配置中的地址与路径工作
        AppConfig.Load();
        //需要向ShellViewModel里注入AppServices来管理所有服务和页面视图模型，且需要传入主窗口（ShellViewModel）
        shell = new ShellViewModel(new AppServices(this));
        //绑定
        DataContext = shell;
        //构造阶段句柄已创建、窗口还没显示：此时设置标题栏主题，Win10 也能一次到位
        WindowTitleBarTheme.Apply(this, AppConfig.IsDarkMode, refresh: false);
        //运行中切换深浅色：系统标题栏跟着一起变
        ActualThemeVariantChanged += (_, _) =>
            WindowTitleBarTheme.Apply(this, ActualThemeVariant == ThemeVariant.Dark, refresh: true);
        Opened += (_, _) => _ = InitializeOnceAsync();
        Closing += OnClosing;
        Closed += OnClosed;
    }

    /// <summary>外壳视图模型：托盘与退出流程读取节点设置</summary>
    public ShellViewModel Shell => shell;

    /// <summary>首次显示或被自启隐藏拉起时初始化一次，避免重复加载数据库</summary>
    public async Task InitializeOnceAsync()
    {
        if (initialized) return;
        initialized = true;
        await shell.InitializeAsync();
    }

    void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (App.IsExiting) return;

        if (shell.Node.Settings.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        //未启用关闭到托盘：允许关闭，由 Closed 统一收尾并退出
        App.MarkExiting();
    }

    void OnClosed(object? sender, EventArgs e)
    {
        shell.Dispose();
        App.OnMainWindowClosed();
    }
}
