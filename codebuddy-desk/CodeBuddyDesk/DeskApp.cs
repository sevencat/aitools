using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent2;

namespace CodeBuddyDesk;

/// <summary>
/// Avalonia 应用外壳。窗口必须在框架初始化之后才能建，所以模型、窗口、自检钩子的装配
/// 都挪到这里；Program.cs 只负责命令行自检与启动。
/// </summary>
internal sealed class DeskApp : Application
{
    /// <summary>
    /// 窗口建好、显示之前调用一次：Program.cs 在这里挂 window.Opened 上的各项自检。
    /// </summary>
    public static Action<DeskWindow, Window>? Ready;

    public override void Initialize()
    {
        Styles.Add(new Fluent2Theme());

        // MarkView 的控件模板与 markdown-h1…markdown-table 这些样式类都在它自己的资源里，
        // 不加这一句 MarkdownViewer 会渲染成一坨没有层级的文本。
        Styles.Add(new StyleInclude(new Uri("avares://MarkView.Avalonia/"))
        {
            Source = new Uri("avares://MarkView.Avalonia/Themes/MarkdownTheme.axaml"),
        });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var model = new DeskModel();
        var desk = new DeskWindow(model);
        var window = desk.Build();
        window.FontSize = DeskTheme.FontSize;

        var ready = Ready;
        Ready = null;
        ready?.Invoke(desk, window);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = window;
        }
        else
        {
            window.Show();
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// win-x64 专用启动链：显式 Win32 + Skia + HarfBuzz + Inter。
    /// Avalonia.Win32 / Avalonia.Skia 由 Sevencat.Avalonia.Win64Aio 提供。
    /// </summary>
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<DeskApp>()
            .UseWin32()
            .UseSkia()
            .With(new Win32PlatformOptions
            {
                RenderingMode = [Win32RenderingMode.AngleEgl],
            })
            .UseHarfBuzz()
            .WithInterFont()
            .LogToTrace();

    public static int Run(string[] args) => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
}
