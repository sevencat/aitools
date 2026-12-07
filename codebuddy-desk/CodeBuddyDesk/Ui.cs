using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace CodeBuddyDesk;

/// <summary>
/// 界面上的尺寸约定。Fluent2 默认字号在手机竖屏那种窄窗口里偏小，正文用 14px 最舒服。
/// </summary>
internal static class DeskTheme
{
    public const double FontSize = 14;
    public const double FontSizeSmall = 12;
    public const double BaseControlHeight = 30;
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

    /// <summary>次要信息（时间戳、辅助说明）用灰字，别和正文抢注意力。</summary>
    public static TextBlock Muted(this TextBlock label)
    {
        label.Foreground = new SolidColorBrush(Color.FromArgb(255, 0x5A, 0x64, 0x72));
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
        Background = new SolidColorBrush(Color.FromArgb(40, 0, 0, 0));
    }
}
