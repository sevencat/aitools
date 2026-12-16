using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.Themes.Fluent;
using AwAUI.UI;

namespace CodeBuddyDesk;

/// <summary>
/// AwAUI 应用入口。主窗口在 <see cref="OnFrameworkInitializationCompleted"/> 里创建，
/// 自检脚本通过 <see cref="Ready"/> 在窗口出现前挂载交互检查。
/// </summary>
internal sealed class DeskApp : Application
{
    public static Window? Window { get; private set; }

    public static Action<DeskWindow, Window>? Ready;

    public static int Run(string[] args)
    {
        return AwAppBuilder.Create()
            .ConfigureHost((host, context) =>
            {
                host.UseFluentTheme();
                host.AddStyleSheet(DeskStyles.Css, "desk.css");
                Ui.AttachPlatform(host.Dispatcher, context.TextEngine);
            })
            .Run(new DeskApp(), args);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (Lifetime is DesktopApplicationLifetime desktop)
        {
            var window = new Window(new WindowOptions
            {
                Title = "CodeBuddy Desk",
                Size = new Size(1180, 820),
                MinSize = new Size(920, 620),
            });

            Window = window;

            var desk = new DeskWindow(window);
            window.Content = new DeskRootComponent(desk);
            window.Closed += _ =>
            {
                desk.Dispose();
                if (ReferenceEquals(Window, window)) Window = null;
            };

            desktop.MainWindow = window;
            Ready?.Invoke(desk, window);
        }
    }

    public static void RequestExit()
    {
        Application.Current?.Lifetime?.Shutdown(0);
    }
}

/// <summary>把 <see cref="DeskWindow.BuildRoot"/> 接到 AwAUI 的响应式重绘上。</summary>
internal sealed class DeskRootComponent : Component
{
    private readonly DeskWindow _window;
    private readonly State<int> _revision = new(0);

    public DeskRootComponent(DeskWindow window) => _window = window;

    public void Invalidate()
    {
        _revision.Value++;
    }

    protected override Node Build()
    {
        _ = _revision.Value;
        return _window.BuildRoot();
    }
}
