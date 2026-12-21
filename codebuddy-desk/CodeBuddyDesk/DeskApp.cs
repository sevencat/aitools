using AwAUI;
using AwAUI.Desktop;
using AwAUI.Graphics;
using AwAUI.Imaging;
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
                Ui.AttachPlatform(host.Dispatcher ?? throw new InvalidOperationException("AwAUI 平台缺少 Dispatcher"), context.TextEngine);
            })
            .RunApplication(new DeskApp(), args);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (Lifetime is DesktopApplicationLifetime desktop)
        {
            var options = new WindowOptions
            {
                Title = "CodeBuddy Desk",
                Size = new Size(960, 640),
                MinWidth = 780,
                MinHeight = 520,
            };

            if (LoadAppIcon() is { } icon) options.Icon = icon;

            var window = new Window(options);

            Window = window;

            var desk = new DeskWindow(window);
            var root = new DeskRootComponent(desk);
            desk.AttachRoot(root);
            window.Content = root;
            window.Closed += w =>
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

    /// <summary>窗口/任务栏图标：嵌在程序里的 app.ico，解出最大一帧交给 AwAUI。</summary>
    internal static Bitmap? LoadAppIcon()
    {
        try
        {
            using var stream = typeof(DeskApp).Assembly.GetManifestResourceStream("app.ico");
            if (stream is null) return null;

            using var memory = new MemoryStream();
            stream.CopyTo(memory);

            var png = IconBuilder.BestFramePng(memory.ToArray());
            return png is null ? null : PngCodec.Decode(png);
        }
        catch (Exception error)
        {
            AppLog.Error("app-icon", error);
            return null;
        }
    }
}

/// <summary>把一个构建函数接到 AwAUI 的响应式重绘上（弹窗内容重建用）。</summary>
internal sealed class FuncComponent : Component
{
    private readonly Func<Node> _build;
    private readonly State<int> _revision = new(0);

    public FuncComponent(Func<Node> build) => _build = build;

    public new void Invalidate() => _revision.Value++;

    protected override Node Build()
    {
        _ = _revision.Value;
        return _build();
    }
}

/// <summary>把 <see cref="DeskWindow.BuildRoot"/> 接到 AwAUI 的响应式重绘上。</summary>
internal sealed class DeskRootComponent : Component
{
    private readonly DeskWindow _window;
    private readonly State<int> _revision = new(0);

    public DeskRootComponent(DeskWindow window) => _window = window;

    public new void Invalidate()
    {
        _revision.Value++;
    }

    protected override Node Build()
    {
        _ = _revision.Value;
        return _window.BuildRoot();
    }
}
