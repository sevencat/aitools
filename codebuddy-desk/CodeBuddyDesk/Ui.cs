using AwAUI.Text;
using AwAUI.Threading;
using AwAUI.UI;
using ButtonCtl = AwAUI.Controls.Button;
using TextBoxCtl = AwAUI.Controls.TextBox;
using UiText = AwAUI.UI.Text;

namespace CodeBuddyDesk;

/// <summary>
/// 界面上的尺寸与颜色约定。
///
/// 颜色以 CSS 变量（<c>--aw-*</c>，Fluent 主题提供）为主；少数语义色（错误横幅、标签条）直接写色值，
/// 由样式表和这里统一维护，避免各处散落。
/// </summary>
internal static class DeskTheme
{
    public const double FontSize = 14;
    public const double FontSizeSmall = 12;

    /// <summary>卡片圆角。</summary>
    public const double CardRadius = 8;

    /// <summary>单行按钮/输入框的统一高度（自检与布局约定）。</summary>
    public const double BaseControlHeight = 28;

    public const string WindowBackground = "#FFFFFF";
    public const string CardBackground = "#FFFFFF";
    public const string CardStroke = "#E5E5E5";
    public const string SubtleFill = "#F3F3F3";
    public const string Accent = "#0067C0";
    public const string TextSecondary = "#616161";
    public const string ErrorBackground = "#FDE7E9";
    public const string ErrorStroke = "#E8A0A6";
}

/// <summary>
/// 全局样式表（AwAUI 的 CSS 引擎，布局是 flexbox）。
/// </summary>
internal static class DeskStyles
{
    public const string Css = """
        * { box-sizing: border-box; }

        .desk-root {
            width: 100%;
            height: 100%;
            display: flex;
            flex-direction: column;
            padding: 8px;
            gap: 6px;
            background-color: var(--aw-bg);
            color: var(--aw-text);
            font-size: 14px;
            overflow: hidden;
        }

        .desk-toolbar {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            align-items: center;
            gap: 6px;
            padding: 6px 8px;
            border: 1px solid #E3E6EB;
            border-radius: 8px;
            background-color: #F7F8FA;
        }

        .desk-tool-btn {
            min-height: 28px;
            padding: 3px 12px;
            font-size: 12px;
            border-radius: 6px;
        }

        .desk-toolbar-meta {
            display: flex;
            flex-direction: row;
            flex-wrap: nowrap;
            align-items: center;
            gap: 5px;
            padding: 3px 10px;
            border: 1px solid #E3E6EB;
            border-radius: 999px;
            background-color: #FFFFFF;
        }

        .desk-toolbar-meta-text {
            font-size: 12px;
            color: #1F1F1F;
            white-space: nowrap;
        }

        .desk-toolbar-meta-hint {
            font-size: 12px;
            color: #1F1F1F;
            white-space: nowrap;
        }

        .desk-toolbar-divider {
            height: 1px;
            margin: 0 2px;
            background-color: var(--aw-border);
            flex-shrink: 0;
        }

        .desk-status {
            display: flex;
            flex-direction: column;
            gap: 1px;
        }

        .desk-status-line {
            font-size: 11px;
            color: var(--aw-text-muted);
            white-space: pre-wrap;
            overflow-wrap: anywhere;
        }

        .desk-pairing {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            align-items: center;
            gap: 6px;
            font-size: 11px;
            color: var(--aw-text-muted);
        }

        .desk-tabs {
            display: flex;
            flex-direction: row;
            flex-wrap: nowrap;
            align-items: flex-end;
            gap: 2px;
            overflow-x: auto;
            overflow-y: hidden;
            border-bottom: 1px solid var(--aw-border);
        }

        .desk-tabs > * {
            flex-shrink: 0;
        }

        .desk-tab {
            padding: 4px 10px;
            font-size: 12px;
            border-radius: 6px 6px 0 0;
            border: 1px solid transparent;
            border-bottom: none;
            background-color: transparent;
            color: var(--aw-text-muted);
            white-space: nowrap;
        }

        .desk-tab:hover {
            background-color: var(--aw-control);
        }

        .desk-tab.is-active {
            background-color: var(--aw-surface);
            border-color: var(--aw-border);
            color: var(--aw-text);
            font-weight: 600;
        }

        .desk-tab.is-error { color: #8B1A1A; }
        .desk-tab.is-working { color: #1F6FEB; }
        .desk-tab.is-waiting { color: #9A6700; }

        .desk-instance-body {
            flex: 1;
            min-height: 0;
            display: flex;
            flex-direction: column;
            gap: 5px;
        }

        .desk-error-banner {
            padding: 8px 10px;
            border: 1px solid #F1B8BE;
            border-radius: 8px;
            background-color: #FDE7E9;
            color: #8B1A1A;
            font-size: 12px;
            white-space: pre-wrap;
            overflow-wrap: anywhere;
        }

        .desk-scroll {
            flex: 1;
            min-height: 0;
            overflow-y: auto;
            overflow-x: hidden;
            display: flex;
            flex-direction: column;
            gap: 5px;
            padding: 2px 2px;
        }

        .desk-message-list {
            display: flex;
            flex-direction: column;
            gap: 5px;
        }

        .desk-message-row {
            display: flex;
            flex-direction: column;
            gap: 3px;
        }

        .desk-card {
            padding: 6px 8px;
            border: 1px solid var(--aw-border);
            border-radius: 7px;
            background-color: var(--aw-surface);
            display: flex;
            flex-direction: column;
            gap: 3px;
        }

        .desk-card.is-approval {
            border-color: #E0C56A;
            background-color: #FFFBE6;
        }

        .desk-card.is-question {
            border-color: #9CC9F0;
            background-color: #EEF7FF;
        }

        .desk-card.is-reasoning {
            border-color: var(--aw-border);
            background-color: var(--aw-bg);
        }

        .desk-card.is-error {
            border-color: #F1B8BE;
            background-color: #FDE7E9;
            color: #8B1A1A;
        }

        .desk-divider {
            height: 1px;
            margin: 2px 0;
            background-color: var(--aw-border);
            flex-shrink: 0;
        }

        .desk-text {
            white-space: pre-wrap;
            overflow-wrap: anywhere;
            word-break: break-word;
        }

        .desk-muted {
            font-size: 11px;
            color: var(--aw-text-muted);
        }

        .desk-bold {
            font-weight: 600;
        }

        .desk-mono {
            font-family: "Cascadia Mono", Consolas, "Courier New", monospace;
        }

        .desk-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
        }

        .desk-row-wrap {
            flex-wrap: wrap;
        }

        .desk-col {
            display: flex;
            flex-direction: column;
            gap: 4px;
        }

        .desk-grow {
            flex: 1;
            min-width: 0;
        }

        .desk-card.is-reasoning {
            align-items: stretch;
            text-align: left;
        }

        .desk-reasoning-toggle {
            align-self: flex-start;
            justify-content: flex-start;
            text-align: left;
        }

        .desk-reasoning-text {
            font-size: 14px;
            color: #262626;
            white-space: pre-wrap;
            overflow-wrap: anywhere;
            line-height: 1.45;
            text-align: left;
            align-self: stretch;
        }

        .desk-reasoning-clamped {
            display: -webkit-box;
            -webkit-box-orient: vertical;
            -webkit-line-clamp: 4;
            overflow: hidden;
            text-overflow: ellipsis;
        }

        .desk-composer {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 6px;
        }

        .desk-composer-box {
            flex: 1;
            min-width: 0;
        }

        .desk-md {
            display: flex;
            flex-direction: column;
            gap: 4px;
        }

        .desk-md-paragraph {
            white-space: pre-wrap;
            overflow-wrap: anywhere;
            word-break: break-word;
        }

        .desk-md-heading {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            align-items: baseline;
            gap: 4px;
        }

        .desk-md-inline {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            align-items: baseline;
            gap: 2px;
        }

        .desk-md-bold { font-weight: 600; }
        .desk-md-em { font-style: italic; }

        .desk-md-code-text {
            font-family: "Cascadia Mono", Consolas, "Courier New", monospace;
            font-size: 12px;
            white-space: pre-wrap;
            overflow-wrap: anywhere;
        }

        .desk-md-table {
            display: flex;
            flex-direction: column;
            gap: 2px;
        }

        .desk-md-table-row {
            display: flex;
            flex-direction: row;
            gap: 8px;
        }

        .desk-md-cell {
            flex: 1;
            min-width: 0;
        }

        .desk-md-h1 { font-size: 20px; font-weight: 700; }
        .desk-md-h2 { font-size: 18px; font-weight: 700; }
        .desk-md-h3 { font-size: 16px; font-weight: 600; }
        .desk-md-h4 { font-size: 14px; font-weight: 600; }
        .desk-md-h5 { font-size: 13px; font-weight: 600; }
        .desk-md-h6 { font-size: 12px; font-weight: 600; }

        .desk-md-code-block {
            padding: 8px 10px;
            border: 1px solid var(--aw-border);
            border-radius: 6px;
            background-color: var(--aw-control);
            font-family: "Cascadia Mono", Consolas, "Courier New", monospace;
            font-size: 12px;
            white-space: pre-wrap;
            overflow-wrap: anywhere;
        }

        .desk-md-inline-code {
            padding: 0 4px;
            border-radius: 4px;
            background-color: var(--aw-control);
            font-family: "Cascadia Mono", Consolas, "Courier New", monospace;
            font-size: 12px;
        }

        .desk-md-quote {
            padding-left: 8px;
            border-left: 3px solid var(--aw-border);
            color: var(--aw-text-muted);
            display: flex;
            flex-direction: column;
            gap: 2px;
        }

        .desk-md-list {
            display: flex;
            flex-direction: column;
            gap: 2px;
            padding-left: 18px;
        }

        .desk-md-list-item {
            display: flex;
            flex-direction: row;
            gap: 6px;
            align-items: flex-start;
        }

        .desk-md-bullet {
            flex-shrink: 0;
            color: var(--aw-text-muted);
        }

        .desk-md-link {
            color: #1F6FEB;
            text-decoration: underline;
        }

        .desk-btn-sm {
            min-height: 24px;
            padding: 2px 10px;
            font-size: 12px;
        }

        .desk-btn-xs {
            min-height: 20px;
            padding: 1px 8px;
            font-size: 11px;
        }

        .desk-btn-link {
            min-height: 0;
            padding: 0 4px;
            border-color: transparent;
            background-color: transparent;
            color: #1F6FEB;
        }

        .desk-btn-link:hover {
            background-color: transparent;
            text-decoration: underline;
        }

        .desk-tab-btn {
            border-radius: 6px 6px 0 0;
        }

        .desk-dialog {
            padding: 14px;
            gap: 10px;
            background-color: var(--aw-bg);
            color: var(--aw-text);
            font-size: 14px;
            display: flex;
            flex-direction: column;
            width: 100%;
            height: 100%;
        }

        .desk-popup {
            padding: 8px;
            gap: 6px;
            background-color: var(--aw-surface);
            color: var(--aw-text);
            border: 1px solid var(--aw-border);
            border-radius: 8px;
            display: flex;
            flex-direction: column;
            min-width: 180px;
        }

        .desk-settings-header {
            display: flex;
            flex-direction: column;
            gap: 2px;
            padding: 0 2px 2px 2px;
            flex-shrink: 0;
        }

        .desk-settings-title {
            font-size: 18px;
            font-weight: 600;
            color: var(--aw-text);
            line-height: 1.3;
        }

        .desk-settings-subtitle {
            font-size: 12px;
            color: var(--aw-text-muted);
        }

        .desk-settings-group {
            display: flex;
            flex-direction: column;
            gap: 2px;
            padding: 6px 2px 0 2px;
            flex-shrink: 0;
        }

        .desk-settings-group-title {
            font-size: 12px;
            font-weight: 600;
            color: var(--aw-text-muted);
        }

        .desk-settings-grid {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            align-items: stretch;
            gap: 10px;
        }

        .desk-settings-grid > .desk-settings-card {
            flex: 1 1 400px;
            min-width: 380px;
        }

        .desk-settings-card {
            padding: 10px 12px;
            border: 1px solid var(--aw-border);
            border-radius: 8px;
            background-color: var(--aw-surface);
            display: flex;
            flex-direction: column;
            gap: 8px;
            flex-shrink: 0;
        }

        .desk-settings-item {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 12px;
        }

        .desk-settings-label {
            flex: 1;
            min-width: 0;
            display: flex;
            flex-direction: column;
            gap: 2px;
        }

        .desk-settings-name {
            font-size: 13px;
            font-weight: 600;
            color: var(--aw-text);
        }

        .desk-settings-desc {
            font-size: 11px;
            color: var(--aw-text-muted);
            white-space: pre-wrap;
            overflow-wrap: anywhere;
            line-height: 1.35;
        }

        .desk-settings-toggle {
            flex-shrink: 0;
            min-width: 76px;
            min-height: 26px;
            padding: 2px 12px;
            font-size: 12px;
            border-radius: 999px;
        }

        .desk-settings-inline {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
        }

        .desk-settings-footer {
            display: flex;
            flex-direction: row;
            align-items: center;
            flex-wrap: wrap;
            gap: 8px;
            padding-top: 2px;
            flex-shrink: 0;
        }
        """;
}

/// <summary>
/// AwAUI 侧的通用小工具：UI 线程调度、定时器、关闭应用，以及节点构造的简写。
/// </summary>
internal static class Ui
{
    private static IDispatcher? _dispatcher;
    private static TextEngine? _textEngine;

    /// <summary>应用启动时由 <see cref="DeskApp"/> 注入平台调度器。</summary>
    public static void AttachPlatform(IDispatcher dispatcher, TextEngine? textEngine)
    {
        _dispatcher = dispatcher;
        _textEngine = textEngine;
    }

    public static IDispatcher? Dispatcher => _dispatcher;

    /// <summary>默认字体族显示名（--fontcheck 用）。</summary>
    public static string DefaultFontFamily =>
        _textEngine is { } engine && engine.DefaultFontFamilies.Count > 0
            ? string.Join(", ", engine.DefaultFontFamilies)
            : "(unknown)";

    /// <summary>把动作投递到 UI 线程；已在 UI 线程则直接执行。异常记日志不向上抛，避免打断消息循环。</summary>
    public static void Post(Action action)
    {
        if (_dispatcher is { } dispatcher)
        {
            if (dispatcher.CheckAccess())
            {
                SafeRun(action);
            }
            else
            {
                dispatcher.Post(() => SafeRun(action));
            }

            return;
        }

        SafeRun(action);
    }

    private static void SafeRun(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            AppLog.Error("ui", ex);
        }
    }

    /// <summary>
    /// 定时器：每 <paramref name="milliseconds"/> 毫秒在 UI 线程跑一次 <paramref name="action"/>（替换 Avalonia 的 DispatcherTimer）。
    /// 返回值可释放以停止。
    /// </summary>
    public static IDisposable Every(int milliseconds, Action action)
    {
        var timer = new System.Threading.Timer(_ => Post(action), null, milliseconds, milliseconds);
        return new TimerHandle(timer);
    }

    private sealed class TimerHandle : IDisposable
    {
        private System.Threading.Timer? _timer;

        public TimerHandle(System.Threading.Timer timer) => _timer = timer;

        public void Dispose()
        {
            Interlocked.Exchange(ref _timer, null)?.Dispose();
        }
    }

    /// <summary>退出应用（自检跑完后的收尾）。</summary>
    public static void Shutdown()
    {
        Post(() =>
        {
            if (DeskApp.Window is { } window)
            {
                try
                {
                    window.Close();
                }
                catch
                {
                    // 窗口可能已关闭
                }
            }

            DeskApp.RequestExit();
        });
    }

    // ---- 节点简写 ----

    public static ButtonCtl Btn(string text, Action onClick, string? extraClass = null, bool accent = false, bool enabled = true, string? id = null)
    {
        var button = new ButtonCtl
        {
            Children = [new UiText(text)],
            OnClick = _ => onClick(),
            IsAccent = accent,
            IsEnabled = enabled,
        };

        if (id is not null) button.Id = id;
        if (extraClass is not null) button.Class = extraClass;
        return button;
    }

    public static UiText Txt(string? text, string? cls = null) =>
        new(text ?? string.Empty) { Class = cls ?? "desk-text" };

    public static Div Box(string cls, params Node?[] children) =>
        new() { Class = cls, Children = [.. children] };

    public static Div Col(params Node?[] children) =>
        new() { Class = "desk-col", Children = [.. children] };

    public static Div Row(params Node?[] children) =>
        new() { Class = "desk-row", Children = [.. children] };

    public static Div Spacer() => new() { Class = "desk-grow" };

    public static Div Divider() => new() { Class = "desk-divider" };

    public static TextBoxCtl Input(string value, Action<string> onChanged, string? watermark = null, string? cls = null, Action? onSubmit = null, string? id = null, bool multiline = false)
    {
        var box = new TextBoxCtl
        {
            Text = value,
            TextChanged = onChanged,
            Watermark = watermark,
        };

        if (id is not null) box.Id = id;
        if (cls is not null) box.Class = cls;
        if (multiline) box.AcceptsReturn = true;
        if (onSubmit is not null) box.OnSubmit = _ => onSubmit();
        return box;
    }
}
