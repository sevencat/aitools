using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace CodeBuddyDesk;

/// <summary>
/// 界面上的尺寸与颜色约定。
///
/// 颜色一律走 Fluent 2 的主题资源（<c>TextFillColorSecondaryBrush</c> 这类），
/// 而不是写死色值：写死的灰在浅色/深色主题下都会显得脏，也跟着系统强调色走不了。
/// 资源找不到时才退回写死值，保证任何主题下都不会渲染成透明。
/// </summary>
internal static class DeskTheme
{
    public const double FontSize = 14;
    public const double FontSizeSmall = 12;
    public const double BaseControlHeight = 30;

    /// <summary>卡片圆角。Fluent 2 的控件圆角是 4~8，卡片取 8。</summary>
    public const double CardRadius = 8;

    /// <summary>次要文字（时间戳、辅助说明）。</summary>
    public static IBrush TextSecondary => Resource("TextFillColorSecondaryBrush", "#5A6472");

    /// <summary>卡片底：浅一层，浮在窗口背景上。</summary>
    public static IBrush CardBackground => Resource("CardBackgroundFillColorDefaultBrush", "#FBFBFB");

    /// <summary>卡片描边：很淡的一条，用来分界又不抢眼。</summary>
    public static IBrush CardStroke => Resource("CardStrokeColorDefaultBrush", "#E3E3E3");

    /// <summary>强调色：选中标签、待处理提示。</summary>
    public static IBrush Accent => Resource("AccentFillColorDefaultBrush", "#1F6FEB");

    /// <summary>次级填充：自由输入的输入框、次要按钮。</summary>
    public static IBrush SubtleFill => Resource("SubtleFillColorSecondaryBrush", "#F5F5F5");

    /// <summary>
    /// 窗口底：比卡片再深一档，卡片才「浮」得起来。
    ///
    /// 刻意不用 <c>LayerFillColorDefaultBrush</c>：它是半透明的（#80FFFFFF），
    /// 而 Win32 后端默认不开 Mica，半透明背景会直接叠在黑底上，整窗发灰。
    /// <c>ApplicationPageBackgroundThemeBrush</c> 是 Fluent 给「页面底」用的不透明色。
    /// </summary>
    public static IBrush WindowBackground => Resource("ApplicationPageBackgroundThemeBrush", "#F3F3F3");

    /// <summary>等宽字体：命令/网址用，字形不易混淆（l / 1 / I、O / 0）。</summary>
    public static FontFamily MonoFont => new("Consolas, Cascadia Mono, Menlo, DejaVu Sans Mono, monospace");

    private static IBrush Resource(string key, string fallback)
    {
        try
        {
            if (Application.Current is { } app && app.TryFindResource(key, out var value) && value is IBrush brush)
            {
                return brush;
            }
        }
        catch (Exception)
        {
            // 资源系统还没初始化（自检早期）就用兜底色。
        }

        return new SolidColorBrush(Color.Parse(fallback));
    }
}

/// <summary>
/// Avalonia 的流式写法小工具：界面代码沿用 new Label().Text("…").Bold() 这种链式风格，
/// 免得把上百个调用点全改成对象初始化器。这里只做转发，不持有任何状态。
/// </summary>
internal static class Ui
{
    /// <summary>退出应用（自检跑完后的收尾）。</summary>
    public static void Shutdown()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
        }
    }

    // ---- 文本 ----

    public static TextBlock Text(this TextBlock label, string text)
    {
        label.Text = text;
        return label;
    }

    public static TextBlock Bold(this TextBlock label)
    {
        label.FontWeight = FontWeight.Bold;
        return label;
    }

    public static TextBlock FontSize(this TextBlock label, double size)
    {
        label.FontSize = size;
        return label;
    }

    /// <summary>长文本（提示、思考过程、链接）要折行；Avalonia 的 TextBlock 默认不折。</summary>
    public static TextBlock Wrap(this TextBlock label)
    {
        label.TextWrapping = TextWrapping.Wrap;
        return label;
    }

    /// <summary>次要信息（时间戳、辅助说明）用主题的次要前景色，别和正文抢注意力。</summary>
    public static TextBlock Muted(this TextBlock label)
    {
        label.Foreground = DeskTheme.TextSecondary;
        return label;
    }

    /// <summary>
    /// 等宽字体。命令、网址、代码要能一眼分清字符（l / 1 / I、O / 0），
    /// 审批时更难容忍看错一个字符。
    /// </summary>
    public static TextBlock Mono(this TextBlock label)
    {
        label.FontFamily = DeskTheme.MonoFont;
        return label;
    }

    // ---- 按钮 ----

    public static Button Content(this Button button, string text)
    {
        button.Content = text;
        return button;
    }

    public static Button OnClick(this Button button, Action handler)
    {
        button.Click += (_, _) => handler();
        return button;
    }

    // ---- 面板 ----

    public static T Children<T>(this T panel, params Control[] children)
        where T : Panel
    {
        foreach (var child in children)
        {
            panel.Children.Add(child);
        }

        return panel;
    }

    public static T Add<T>(this T panel, Control child)
        where T : Panel
    {
        panel.Children.Add(child);
        return panel;
    }

    public static T Clear<T>(this T panel)
        where T : Panel
    {
        panel.Children.Clear();
        return panel;
    }

    public static StackPanel Spacing(this StackPanel panel, double spacing)
    {
        panel.Spacing = spacing;
        return panel;
    }

    public static StackPanel Orientation(this StackPanel panel, Orientation orientation)
    {
        panel.Orientation = orientation;
        return panel;
    }

    public static StackPanel Horizontal(this StackPanel panel)
    {
        panel.Orientation = Avalonia.Layout.Orientation.Horizontal;
        return panel;
    }

    public static WrapPanel Horizontal(this WrapPanel panel)
    {
        panel.Orientation = Avalonia.Layout.Orientation.Horizontal;
        return panel;
    }

    // ---- 滚动区 ----

    public static ScrollViewer Content(this ScrollViewer scroll, Control content)
    {
        scroll.Content = content;
        return scroll;
    }

    // ---- 窗口 ----

    public static Window Title(this Window window, string title)
    {
        window.Title = title;
        return window;
    }

    public static Window Resizable(this Window window, double width, double height)
    {
        window.Width = width;
        window.Height = height;
        window.CanResize = true;
        return window;
    }

    public static Window Fixed(this Window window, double width, double height)
    {
        window.Width = width;
        window.Height = height;
        window.CanResize = false;
        return window;
    }

    public static Window Padding(this Window window, double padding)
    {
        window.Padding = new Thickness(padding);
        return window;
    }

    public static Window Content(this Window window, Control content)
    {
        window.Content = content;
        return window;
    }

    // ---- 图片 ----

    public static Image Source(this Image image, IImage source)
    {
        image.Source = source;
        return image;
    }

    public static Image Width(this Image image, double width)
    {
        image.Width = width;
        return image;
    }

    public static Image Height(this Image image, double height)
    {
        image.Height = height;
        return image;
    }

    // ---- 输入框 ----

    public static TextBox Text(this TextBox box, string text)
    {
        box.Text = text;
        return box;
    }

    // ---- 定时器 ----

    public static DispatcherTimer IntervalMs(this DispatcherTimer timer, int milliseconds)
    {
        timer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        return timer;
    }

    public static DispatcherTimer OnTick(this DispatcherTimer timer, Action action)
    {
        timer.Tick += (_, _) => action();
        return timer;
    }
}

/// <summary>
/// 消息之间的细分隔线。用它代替 Avalonia 的 Separator，是因为面板里还要按类型统计分隔线数量，
/// 而 Separator 的模板在不同主题下高度不一致，自己画一条更稳。
/// </summary>
internal sealed class Divider : Border
{
    public Divider()
    {
        Height = 1;
        Margin = new Thickness(0, 4);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        Background = DeskTheme.CardStroke;
    }
}

/// <summary>
/// Fluent 2 的卡片：圆角 + 淡描边 + 浅底。消息、提示块都用它包一层，
/// 这样窗口背景和内容之间有层次，长列表也不会糊成一片。
/// </summary>
internal sealed class Card : Border
{
    public Card(Control? child = null, IBrush? background = null)
    {
        Background = background ?? DeskTheme.CardBackground;
        BorderBrush = DeskTheme.CardStroke;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(DeskTheme.CardRadius);
        Padding = new Thickness(10, 8);
        Child = child;
    }
}

/// <summary>
/// 用委托拼控件树的模板。Avalonia 自带的模板工厂在不同版本里名字不一样，
/// 自己实现 <see cref="IControlTemplate"/> 只依赖这个稳定接口。
/// </summary>
internal sealed class DelegateControlTemplate : IControlTemplate
{
    private readonly Func<TemplatedControl, Control> _build;

    public DelegateControlTemplate(Func<TemplatedControl, Control> build) => _build = build;

    public TemplateResult<Control> Build(TemplatedControl control) =>
        new(_build(control), new NameScope());
}
