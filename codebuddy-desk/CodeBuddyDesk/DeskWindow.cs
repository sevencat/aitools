using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using MarkView.Avalonia;
using System.Text;
using Label = Avalonia.Controls.TextBlock;

namespace CodeBuddyDesk;

/// <summary>
/// 主窗口：每个 CodeBuddy IDE 实例一个标签页，页内是该实例的会话、消息、审批与输入框。
/// 后台连接只改 DeskModel，界面由 DispatcherTimer 按 Revision 刷新。
/// 标签页与其中的控件复用，切换标签或刷新都不会丢已输入的文字、也不会丢已选会话。
/// </summary>
public sealed class DeskWindow
{
    private readonly DeskModel _model;
    private readonly List<IdeConnection> _connections = [];

    /// <summary>
    /// 已经判死、主动关掉的实例：pid → 当时的端点签名。
    /// 签名不变就一直不再接入；IDE 重启后令牌/管道会变，签名不同就自动恢复。
    /// </summary>
    private readonly Dictionary<int, string> _abandoned = [];

    /// <summary>上次清理残留实例文件的时间，一分钟扫一次就够。</summary>
    private DateTimeOffset _prunedAt = DateTimeOffset.MinValue;

    private readonly Label _status = new Label().Text("启动中…");

    private readonly OctopusHostRunner _host;
    private readonly Label _hostLine = new Label().Text("Octopus：未启动");
    // 工具栏用短标签：窄窗口下「停止 Octopus」「手机扫码配对」会把整行挤成两行。
    private readonly Button _hostButton = new Button().Content("启动");
    private readonly Button _relayButton = new Button().Content("连中继");
    private readonly Button _qrButton = new Button().Content("扫码");
    private readonly Label _relayLine = new Label().Text("中继：未连接");
    private readonly StackPanel _pairing = new StackPanel().Spacing(4);

    private readonly DeskSettings _settings;
    private readonly TextBox _nameBox = new TextBox();
    private readonly Label _nameHint = new Label().Text("");

    /// <summary>自动继续的状态行（空闲判断、催促结果）。</summary>
    private readonly Label _autoLine = new Label().Text("");

    /// <summary>「空闲了就继续」的决策器；状态（空闲起点、重复次数、每小时配额）都在里面。</summary>
    private readonly AutoContinueEngine _autoContinue = new();

    private Window? _owner;

    /// <summary>实例层标签条的底色（Material Blue 700）。</summary>
    private static readonly IBrush TabBarBrush = new SolidColorBrush(Color.Parse("#0F6CBD"));

    /// <summary>会话层标签条的底色（Material Teal 700）。和实例层的蓝拉开色相，一眼分出层级。</summary>
    private static readonly IBrush ConversationBarBrush = new SolidColorBrush(Color.Parse("#0F766E"));

    /// <summary>标签条未选中项的文字：白色但压暗，别和选中项抢。</summary>
    private static readonly IBrush TabIdleText = new SolidColorBrush(Color.FromArgb(0xB4, 0xFF, 0xFF, 0xFF));

    private readonly TabControl _tabs = new TabControl();
    private readonly Dictionary<int, InstanceTab> _tabByPid = new();
    private WrapPanel _toolbar = new WrapPanel();

    private long _renderedRevision = -1;

    /// <summary>Refresh 正在执行中。重建标签页会同步回调 SelectionChanged，重入必须挡掉。</summary>
    private bool _refreshing;

    public DeskWindow(DeskModel model)
    {
        _model = model;

        // 配置与密钥都放 exe 同目录（不可写时 AppPaths 会回退并在界面上写明）。
        _settings = new DeskSettings(AppPaths.StateDirectory);

        _host = new OctopusHostRunner(model, ConnectionFor, _settings, 47800);

        // 一律走 AppLog.Run：按钮回调里 _ = XxxAsync() 抛出的异常没人接，以前会直接崩掉进程。
        _hostButton.OnClick(() => AppLog.Run("toggle-host", ToggleHostAsync));
        _relayButton.OnClick(() => AppLog.Run("connect-relay", ConnectRelayAsync));
        _qrButton.OnClick(() => AppLog.Run("show-qr", ShowQrDialogAsync));

        // 主界面只留一句短的：正常情况配置就在 exe 目录，写全路径会把状态区撑成第三行。
        // 回退到用户目录时必须写全，否则用户找不到密钥放在哪。
        _nameHint.Text(AppPaths.IsFallback ? AppPaths.Description : "配置在本程序目录");
    }

    public Window Build()
    {
        // 手机竖屏那种尺寸：窄、高，输入框贴底，中间消息区自动撑满剩余空间。
        _nameBox.Text(_settings.DisplayName);

        _hostButton.Content(_host.IsRunning ? "停止" : "启动");
        _relayButton.Content("连中继");

        // 用 WrapPanel：窗口再窄也只是换行，不会把按钮挤没。
        _toolbar = new WrapPanel()
            .Horizontal()
            .Children(
                new Button().Content("刷新").OnClick(RefreshInstances),
                _hostButton,
                _relayButton,
                _qrButton,
                new Button().Content("更多").OnClick(ShowMoreMenu));
        // WrapPanel 没有 Spacing，按钮间距用 Margin 撑。
        foreach (var button in _toolbar.Children)
        {
            button.Margin = new Thickness(0, 0, 6, 6);
        }

        // 状态区只占两行：第一行是实例数/主机/中继，第二行是自动继续与配置目录。
        // 用 WrapPanel 而不是 StackPanel(Horizontal)：窗口拉窄时按项换行，不会把字挤没。
        // Avalonia 的 WrapPanel 没有 Spacing，项间距靠 Margin 撑。
        foreach (var line in new[] { _status, _hostLine, _relayLine, _autoLine, _nameHint })
        {
            line.Margin = new Thickness(0, 0, 10, 0);
        }

        var statusLine1 = new WrapPanel()
            .Horizontal()
            .Children(_status, _hostLine, _relayLine);

        var statusLine2 = new WrapPanel()
            .Horizontal()
            .Children(_autoLine, _nameHint);

        var statusBar = new StackPanel()
            .Spacing(2)
            .Children(statusLine1, statusLine2, _pairing);

        // 用 Grid 而不是 DockPanel：DockPanel 的 Top 区按无限宽度测量子元素，
        // WrapPanel 会以为放得下一行，排布时再换行就被裁掉。Grid 的 Auto 行给的是有限宽度。
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));   // 工具栏
        root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));   // 工具栏下的分隔线
        root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));   // 状态区
        root.RowDefinitions.Add(new RowDefinition(new GridLength(1, GridUnitType.Star)));  // 标签页

        var toolbar = _toolbar;
        var statusPanel = statusBar;
        var tabs = _tabs;

        // 实例标签条做成整条蓝底（截图那种），所以要清掉 TabControl 自己的底与内边距，
        // 否则 Fluent 会在蓝条外面再套一圈浅灰圆角底，蓝条就缩成一个小方块。
        _tabs.Background = TabBarBrush;
        _tabs.Padding = new Thickness(0);
        _tabs.BorderThickness = new Thickness(0);

        // 工具栏与下面之间拉一条线，把「操作」和「状态/内容」分开。
        var toolbarRule = new Divider { Margin = new Thickness(0, 0, 0, 8) };

        // 块间距靠 Margin 撑。
        toolbar.Margin = new Thickness(0, 0, 0, 6);
        statusPanel.Margin = new Thickness(0, 0, 0, 8);

        // 标签页占最后一行，吃掉剩余高度，输入框在每页底部贴底。
        Grid.SetRow(toolbar, 0);
        Grid.SetRow(toolbarRule, 1);
        Grid.SetRow(statusPanel, 2);
        Grid.SetRow(tabs, 3);

        root.Children.Add(toolbar);
        root.Children.Add(toolbarRule);
        root.Children.Add(statusPanel);
        root.Children.Add(tabs);

        var window = new Window()
            .Title("CodeBuddy Desk")
            .Resizable(640, 800)
            .Padding(10)
            .Content(root);

        // Fluent 2 的层次：窗口底一档、卡片再亮一档。不设背景时默认是纯白/纯黑，卡片就没了浮起感。
        window.Background = DeskTheme.WindowBackground;
        window.Icon = LoadAppIcon();
        ApplyTabStyles(window);

        window.Opened += (_, _) => Start();
        _owner = window;
        return window;
    }

    /// <summary>
    /// 两层标签页的外观，Material 风格，两层同一套样子、只换底色：
    ///
    /// 实例层：整条蓝底（Material Blue 700）、白字，选中项底部一条白色指示条；
    /// 会话层：同款横条，底色换成 teal（Material Teal 700），字号小一号。
    ///
    /// 两层都用「整条底色 + 白色下划线」，色相拉开（蓝 / 青绿），层级一眼能分出来。
    ///
    /// 用自定义 <see cref="DelegateControlTemplate"/> 而不是改主题：Fluent 2 的 TabItem 模板
    /// 里没有「底部指示条」这个部件，靠 Style 的属性 setter 做不出来。
    /// </summary>
    private static void ApplyTabStyles(Window window)
    {
        var white = Brushes.White;

        window.Styles.Add(new Style(x => x.OfType<TabItem>().Class("instance"))
        {
            Setters =
            {
                // tab 自身透明：底色由 TabControl 提供，这样多个 tab 看起来是一条连续的色带。
                new Setter(TemplatedControl.TemplateProperty, new DelegateControlTemplate(control =>
                    BuildTabChrome(
                        control,
                        background: Brushes.Transparent,
                        indicator: white,
                        indicatorHeight: 3,
                        idleForeground: TabIdleText,
                        activeForeground: white,
                        fontSize: 14,
                        bold: true,
                        padding: new Thickness(16, 7)))),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(16, 7)),
                new Setter(TemplatedControl.MinHeightProperty, 38.0),
                new Setter(Layoutable.MarginProperty, new Thickness(0)),
            }
        });

        window.Styles.Add(new Style(x => x.OfType<TabItem>().Class("conversation"))
        {
            Setters =
            {
                new Setter(TemplatedControl.TemplateProperty, new DelegateControlTemplate(control =>
                    BuildTabChrome(
                        control,
                        background: Brushes.Transparent,
                        indicator: white,
                        indicatorHeight: 3,
                        idleForeground: TabIdleText,
                        activeForeground: white,
                        fontSize: DeskTheme.FontSizeSmall,
                        bold: false,
                        padding: new Thickness(12, 5)))),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 5)),
                new Setter(TemplatedControl.MinHeightProperty, 30.0),
                new Setter(Layoutable.MarginProperty, new Thickness(0)),
            }
        });
    }

    /// <summary>
    /// TabItem 的骨架：底 + 居中文字 + 底部指示条。
    /// 指示条只在选中时显示，颜色与文字颜色随 <see cref="TabItem.IsSelected"/> 切换。
    /// </summary>
    private static Control BuildTabChrome(
        TemplatedControl control,
        IBrush background,
        IBrush indicator,
        double indicatorHeight,
        IBrush idleForeground,
        IBrush activeForeground,
        double fontSize,
        bool bold,
        Thickness padding)
    {
        var tab = control as TabItem;
        var theme = control as TemplatedControl;

        var text = new TextBlock
        {
            FontSize = fontSize,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = idleForeground,
            Text = tab?.Header?.ToString() ?? "",
        };

        var underline = new Border
        {
            Background = indicator,
            Height = indicatorHeight,
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(6, 0),
        };

        // 指示条压在文字下方：用 Grid 叠一层，文字区留出指示条的高度，
        // 这样选中/未选中切换时文字不会上下跳。
        var content = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children =
            {
                text,
                underline,
            },
        };

        Grid.SetRow(text, 0);
        Grid.SetRow(underline, 1);

        var host = new Border
        {
            Background = background,
            Padding = padding,
            Child = content,
        };

        if (tab is not null)
        {
            void Sync()
            {
                var selected = tab.IsSelected;
                text.Foreground = selected ? activeForeground : idleForeground;
                underline.IsVisible = selected;
                text.FontWeight = selected || bold ? FontWeight.SemiBold : FontWeight.Normal;
            }

            Sync();

            // 模板只在创建时构建一次，选中状态变化要自己跟。
            tab.PropertyChanged += (_, e) =>
            {
                if (e.Property == TabItem.IsSelectedProperty) Sync();
                else if (e.Property == HeaderedContentControl.HeaderProperty) text.Text = tab.Header?.ToString() ?? "";
            };
        }

        _ = theme;
        return host;
    }

    /// <summary>窗口图标：嵌在程序里的 app.ico（同一份也作为 exe 图标）。</summary>
    private static WindowIcon? LoadAppIcon()
    {
        try
        {
            using var stream = typeof(DeskWindow).Assembly.GetManifestResourceStream("app.ico");
            if (stream is null) return null;

            using var memory = new MemoryStream();
            stream.CopyTo(memory);

            // Avalonia 的 WindowIcon 吃 PNG/位图，不吃 ICO，这里先解出最大一帧再编成 PNG。
            var png = IconBuilder.BestFramePng(memory.ToArray());
            return png is null ? null : new WindowIcon(new MemoryStream(png));
        }
        catch (Exception)
        {
            return null;   // 没有图标也能跑。
        }
    }

    /// <summary>「更多」：不常用的设置都收在这里，主界面只留常用按钮。</summary>
    private void ShowMoreMenu()
    {
        var dialog = new Window()
            .Title("更多")
            .Fixed(420, 360)
            .Padding(16);

        var panel = new StackPanel()
            .Spacing(8)
            .Children(
                new Label().Text("标识（服务器与手机端看到的名字）").Bold(),
                _nameBox,
                new StackPanel()
                    .Orientation(Orientation.Horizontal)
                    .Spacing(6)
                    .Children(
                        new Button().Content("保存标识").OnClick(() =>
                        {
                            SaveIdentity();
                            dialog.Close();
                        }),
                        new Button().Content("中继设置").OnClick(() =>
                        {
                            dialog.Close();
                            ShowRelaySettings();
                        })),
                new StackPanel()
                    .Orientation(Orientation.Horizontal)
                    .Spacing(6)
                    .Children(
                        new Button().Content("配置目录").OnClick(OpenConfigDirectory),
                        new Button().Content("退出").OnClick(Ui.Shutdown)),
                new Label().Text("启动时自动开主机并连中继").Bold(),
                new StackPanel()
                    .Orientation(Orientation.Horizontal)
                    .Spacing(6)
                    .Children(
                        new Button().Content(_settings.AutoStart ? "当前：开（点此关闭）" : "当前：关（点此开启）")
                            .OnClick(() =>
                            {
                                _settings.SetAutoStart(!_settings.AutoStart);
                                _nameHint.Text(_settings.AutoStart
                                    ? "已开启：下次启动自动开主机并连中继"
                                    : "已关闭：启动后需手动点「启动主机」与「连中继」");
                                dialog.Close();
                                SafeRefresh();
                            })),
                new Label().Text("自动连中继只在已登录或配置了访问密钥时生效，不会弹登录框。"),
                new Label().Text("空闲时自动继续（bds ready 有任务就发「继续」）").Bold(),
                new StackPanel()
                    .Orientation(Orientation.Horizontal)
                    .Spacing(6)
                    .Children(
                        new Button().Content(_settings.AutoContinue ? "当前：开（点此关闭）" : "当前：关（点此开启）")
                            .OnClick(() =>
                            {
                                _settings.SetAutoContinue(!_settings.AutoContinue);
                                _nameHint.Text(_settings.AutoContinue
                                    ? "已开启：会话空闲 20 秒且 bds ready 有任务时会自动继续（每小时最多 10 次）"
                                    : "已关闭：不会自动给 agent 发指令");
                                dialog.Close();
                                SafeRefresh();
                            })),
                new Label().Text("同一批任务催 3 次仍无进展会自动停下，等 bds ready 变化。"),
                new Label().Text(AppPaths.Description));

        dialog.Content(new ScrollViewer().Content(panel));
        dialog.Show();
    }

    /// <summary>保存标识：立刻生效（下一次握手与二维码都用新名字）。</summary>
    private void SaveIdentity()
    {
        var name = _settings.Rename(_nameBox.Text);
        _nameBox.Text(name);

        _nameHint.Text($"标识已改为「{name}」（服务器与手机端会看到这个名字，改动对下一次连接生效） · {AppPaths.Description}");
        _renderedRevision = -1;
        Refresh();
    }

    /// <summary>在资源管理器里打开配置目录（正常就是 exe 所在目录）。</summary>
    private void OpenConfigDirectory()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = AppPaths.StateDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception error)
        {
            _nameHint.Text("打不开目录：" + error.Message);
        }
    }

    // ------------------------------------------------------------------ 生命周期

    private void Start()
    {
        SyncInstances();

        var timer = new DispatcherTimer().IntervalMs(250).OnTick(SafeRefresh);
        timer.Start();

        // 每 3 秒扫一次实例目录：新打开的 IDE 会自动出现在标签里，关掉的会被清掉。
        // 只做增量（不重复 attach），所以这个频率不会打扰 IDE。
        var scanTimer = new DispatcherTimer().IntervalMs(3000).OnTick(() =>
            AppLog.Run("scan", () =>
            {
                SyncInstances();
                return Task.CompletedTask;
            }));
        scanTimer.Start();

        // 每 5 秒评估一次「空闲且 bds ready 有任务」；bds 本身有缓存，不会每 5 秒起进程。
        var autoTimer = new DispatcherTimer().IntervalMs(5000).OnTick(() => AppLog.Run("auto-continue", AutoContinueTickAsync));
        autoTimer.Start();

        if (_settings.AutoStart) AppLog.Run("auto-start", AutoStartHostAsync);
    }

    /// <summary>
    /// 自动继续：某个实例的当前会话空闲下来、且它的工作目录里 <c>bds ready</c> 还有任务，
    /// 就替用户发一句「继续」。是否真的发由 <see cref="AutoContinueEngine"/> 判断（冷却/配额/重复保护）。
    /// </summary>
    private async Task AutoContinueTickAsync()
    {
        // 上一轮还没回来（发指令最长等 15 秒）时不能再进：否则两轮都会通过判断，重复发指令。
        if (Interlocked.Exchange(ref _autoContinueBusy, 1) == 1) return;

        try
        {
            await AutoContinueCoreAsync();
        }
        finally
        {
            Volatile.Write(ref _autoContinueBusy, 0);
        }
    }

    private int _autoContinueBusy;

    private async Task AutoContinueCoreAsync()
    {
        if (!_settings.AutoContinue)
        {
            _autoLine.Text("自动继续：关");
            return;
        }

        var snapshot = _model.Snapshot();
        var now = DateTimeOffset.Now;
        var notes = new List<string>();

        foreach (var (pid, tab) in _tabByPid)
        {
            if (tab.Selected is null) continue;

            var instance = snapshot.Instances.FirstOrDefault(i => i.Pid == pid);
            var conversation = instance?.Conversations.FirstOrDefault(c => c.Id == tab.Selected);

            if (instance is null || conversation is null || !instance.Connected) continue;

            var idle = !conversation.HasInflight && !conversation.Waiting;

            // 没空闲就别去起 bds 进程，省得白跑。
            IReadOnlyList<BeadsIssue> ready = [];
            string? readyError = null;

            if (idle) ready = BeadsReady.Query(instance.Cwd, out readyError);

            var lastRole = conversation.Messages.Count > 0 ? conversation.Messages[^1].Role : null;

            var decision = _autoContinue.Evaluate(pid, conversation.Id, idle, lastRole, ready, now);

            if (decision.ShouldPrompt)
            {
                if (ConnectionFor(pid) is not { } connection) continue;

                await connection.PromptAsync(conversation.Id, decision.Prompt);

                _autoContinue.MarkDispatched(pid, conversation.Id, ready, now);

                AppLog.Info("auto-continue",
                    $"pid={pid} conv={conversation.Id} 已发送继续指令 · {string.Join(",", ready.Select(i => i.Id))}");

                _renderedRevision = -1;
                SafeRefresh();
            }

            var suffix = readyError is null ? "" : $"（bds：{Shorten(readyError, 40)}）";
            notes.Add(Shorten($"{instance.Label} {decision.Reason}{suffix}", 60));
        }

        _autoLine.Text(notes.Count == 0
            ? "自动继续：开（没有可驱动的实例）"
            : "自动继续：开 · " + string.Join(" · ", notes.Take(2)));
    }

    /// <summary>
    /// 启动时自动开主机，能自动连就顺带连中继。
    /// 「能自动连」= 有访问密钥，或本地已有中继登录态；否则宁可留个提示也不弹登录框——
    /// 开机就跳出个等确认的浏览器窗口是很讨厌的。
    /// </summary>
    private async Task AutoStartHostAsync()
    {
        try
        {
            if (!_host.IsRunning) await ToggleHostAsync();
            if (!_host.IsRunning) return;

            if (_host.RelayOnline) return;

            if (!await _host.CanAutoConnectRelayAsync())
            {
                _relayLine.Text("中继：未登录（点「连中继」登录一次，之后启动会自动连）");
                AppLog.Info("auto-start", "中继需要人工登录，未自动连接");
                SafeRefresh();
                return;
            }

            AppLog.Info("auto-start", "自动连接中继");

            // 没有任何等待人工的环节，直接在当前线程跑完即可。
            await _host.ConnectRelayAsync(autoOnly: true);
            SafeRefresh();
        }
        catch (Exception error)
        {
            AppLog.Error("auto-start", error);
        }
    }

    /// <summary>
    /// 定时器每 250ms 调一次界面刷新，任何一次抛异常都会顺着 UI 线程冒到主循环。
    /// 这里兜住并记日志：一次刷新失败不该让窗口消失。
    /// </summary>
    private void SafeRefresh()
    {
        try
        {
            Refresh();
        }
        catch (Exception error)
        {
            AppLog.Error("refresh", error, "定时刷新界面失败");
        }
    }

    /// <summary>
    /// 扫描实例目录并与现有连接对齐。每 3 秒由定时器调一次，所以默认只做增量：
    /// 新实例接上、退出的清掉，其余原样不动（不会重复 attach）。
    /// </summary>
    private void SyncInstances(bool forceReconnect = false)
    {
        // 手动刷新是一次明确的「再试一次」：之前判死的实例也重新接。
        if (forceReconnect) _abandoned.Clear();

        // 目录里躺着的死文件顺手清掉（启动时先清一次），别让它无限堆积。
        if (DateTimeOffset.Now - _prunedAt > TimeSpan.FromMinutes(1))
        {
            _prunedAt = DateTimeOffset.Now;

            var pruned = IdeInstanceScanner.PruneDead();
            if (pruned > 0) AppLog.Info("scan", $"清理已退出实例留下的残留文件 {pruned} 个");
        }

        if (ReapUnresponsive())
        {
            _renderedRevision = -1;
            SafeRefresh();
        }

        IReadOnlyList<IdeInstance> scanned;

        try
        {
            scanned = IdeInstanceScanner.ScanAlive();
        }
        catch (Exception error)
        {
            AppLog.Error("scan", error, "扫描 IDE 实例失败");
            return;
        }

        // 判死过的实例只要端点没变就不再接回来：否则扫描一到又连、连不上又判死，来回抖。
        // IDE 重启会换令牌/管道，端点变了说明是个新进程，照常接入。
        scanned = [.. scanned.Where(i => !_abandoned.TryGetValue(i.Pid, out var signature) || signature != Endpoint(i))];

        var plan = InstanceSync.Plan(
            [.. _connections.Select(c => c.Instance)],
            scanned,
            IdeInstanceScanner.IsAlive,
            forceReconnect);

        if (plan.IsEmpty) return;

        var removed = new HashSet<int>();

        foreach (var pid in plan.Remove)
        {
            var connection = _connections.FirstOrDefault(c => c.Instance.Pid == pid);
            if (connection is null) continue;

            AppLog.Run("dispose-connection", async () => await connection.DisposeAsync());
            _connections.Remove(connection);

            // 进程真的没了：连模型里的标签一起清掉，否则留个永远「未连接」的空页。
            _model.RemoveInstance(pid);
            removed.Add(pid);

            AppLog.Info("scan", $"实例已退出 pid={pid}，移除");
        }

        foreach (var instance in plan.Reconnect)
        {
            var stale = _connections.FirstOrDefault(c => c.Instance.Pid == instance.Pid);
            if (stale is not null)
            {
                AppLog.Run("dispose-connection", async () => await stale.DisposeAsync());
                _connections.Remove(stale);

                // 重连不清模型：同一个 IDE 重启后历史还在原地。
                AppLog.Info("scan", $"实例端点已变 pid={instance.Pid}，重新连接");
            }

            ConnectInstance(instance);
        }

        foreach (var instance in plan.Connect) ConnectInstance(instance);

        if (plan.Connect.Count + plan.Reconnect.Count + removed.Count > 0)
        {
            _renderedRevision = -1;
            SafeRefresh();
        }
    }

    /// <summary>端点签名：管道名 + 令牌。IDE 重启必换令牌，签名也就变了。</summary>
    private static string Endpoint(IdeInstance instance) => instance.Socket + "|" + instance.Token;

    /// <summary>
    /// 关掉长时间没反应的实例。判断在 <see cref="IdeConnection"/> 里做（连续连接失败或会话列表
    /// 反复超时），这里只负责「真的关掉」：断管道、清模型、记下端点，别让它下轮扫描又被接回来。
    /// </summary>
    /// <returns>是否关掉了一些。</returns>
    private bool ReapUnresponsive()
    {
        var reaped = false;

        foreach (var connection in _connections.ToArray())
        {
            if (!connection.IsUnresponsive) continue;

            var pid = connection.Instance.Pid;

            _connections.Remove(connection);
            AppLog.Run("dispose-connection", async () => await connection.DisposeAsync());

            // 连标签页一起去掉：留个永远「未连接」的空页只会让人以为还能救。
            _model.RemoveInstance(pid);
            _abandoned[pid] = Endpoint(connection.Instance);

            reaped = true;
            AppLog.Info("scan", $"实例长时间无反应，已关闭 pid={pid} cwd={connection.Instance.Cwd}");
        }

        return reaped;
    }

    private void ConnectInstance(IdeInstance instance)
    {
        if (_connections.Any(c => c.Instance.Pid == instance.Pid)) return;

        try
        {
            // 先登记到模型，标签页立刻出现。
            // 否则要等首次连接尝试有结果（最长 5 秒）才有模型条目——连不上就永远看不到这个实例，
            // 用户只会觉得「明明开了新 IDE，这里什么都没发生」。
            _model.MarkConnected(instance, false, "连接中…");

            var connection = new IdeConnection(instance, _model);
            connection.Start();
            _connections.Add(connection);

            AppLog.Info("scan", $"已接入实例 pid={instance.Pid} cwd={instance.Cwd}");
        }
        catch (Exception error)
        {
            AppLog.Error("scan", error, $"接入实例失败 pid={instance.Pid}");
        }
    }

    /// <summary>自检用：各实例的会话列表刷新次数，用来确认定期刷新循环确实在跑。</summary>
    public string DescribeConversationRefreshes() =>
        _connections.Count == 0
            ? "(没有连接)"
            : string.Join(Environment.NewLine,
                _connections.Select(c =>
                    $"pid={c.Instance.Pid} connected={c.IsConnected} refreshCount={c.ConversationRefreshCount}"));

    /// <summary>手动「刷新」：全部断开重连（会重新 attach，正常情况下不需要，定时扫描已经覆盖）。</summary>
    private void RefreshInstances() => SyncInstances(forceReconnect: true);

    // ------------------------------------------------------------------ 刷新界面

    private void Refresh()
    {
        // 重建标签页会同步触发 SelectionChanged（TabControl 加项时会自动选中），
        // 回调里又调 SafeRefresh，于是 Refresh 在 RebuildMessages 没跑完时被重入：
        // 内层拿到的是新快照，外层用的是旧快照，最后旧内容覆盖新内容，
        // 而 _renderedRevision 已被内层推到达，界面就永久停在旧状态。
        // 重入直接丢弃，外层跑完后 revision 仍对不上，下一次定时刷新会补上。
        if (_refreshing) return;

        _refreshing = true;

        try
        {
            // 中继与 host 的状态变化不改 model 的 revision，所以这几行放在 revision 判断之前，
            // 否则「等待登录确认 / 已上线」要等到下一次数据变化才显示出来。
            RefreshHostAndRelayLines();

            var snapshot = _model.Snapshot();

            if (snapshot.Revision == _renderedRevision) return;
            _renderedRevision = snapshot.Revision;

            _status.Text($"实例 {snapshot.Instances.Count} · 客户端 {snapshot.Clients}");

            RebuildPairing();
            SyncTabs(snapshot);
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void RefreshHostAndRelayLines()
    {
        // 窄窗口里一行能放的字很少，状态行只留结论，细节在二维码/更多里。
        // 这里的每句都要短：整行是「实例 · 主机 · 中继」拼在一行上的，写长了就会被切掉。
        _hostLine.Text(_host.IsRunning
            ? $"主机：端口 {_host.Port}"
            : "主机：未启动");

        if (!string.IsNullOrEmpty(_host.RelaySignInUrl))
        {
            _relayLine.Text($"中继登录：浏览器里输入 {_host.RelaySignInCode}");
        }
        else if (_host.RelayOnline)
        {
            _relayLine.Text("中继：已上线");
        }
        else
        {
            _relayLine.Text(_host.IsRunning ? "中继：" + _host.RelayStatus : "中继：先启动主机");
        }

        _relayButton.Content(_host.RelayOnline ? "断开中继" : "连中继");
    }

    /// <summary>有设备在等配对时，显示六位码与「允许」按钮。</summary>
    private void RebuildPairing()
    {
        _pairing.Clear();

        var code = _host.PairingCode;
        if (string.IsNullOrEmpty(code)) return;

        _pairing.Add(new Label().Text($"配对请求：六位码 {code}（与设备上显示的一致才允许）").Bold());
        _pairing.Add(new Button().Content("允许").OnClick(() => _host.AllowPairing(_host.PendingDeviceId)));
    }

    /// <summary>让标签页与实例列表一致：消失的清掉，新出现的加上，其余原地更新。</summary>
    private void SyncTabs(DeskSnapshot snapshot)
    {
        var live = new HashSet<int>(snapshot.Instances.Select(i => i.Pid));

        foreach (var pid in _tabByPid.Keys.Where(pid => !live.Contains(pid)).ToList())
        {
            var stale = _tabByPid[pid];
            var index = -1;

            for (var i = 0; i < _tabs.Items.Count; i++)
            {
                if (ReferenceEquals(_tabs.Items[i], stale.Item))
                {
                    index = i;
                    break;
                }
            }

            if (index >= 0) _tabs.Items.RemoveAt(index);

            _tabByPid.Remove(pid);
        }

        foreach (var instance in snapshot.Instances)
        {
            if (!_tabByPid.TryGetValue(instance.Pid, out var tab))
            {
                tab = CreateTab(instance.Pid);
                _tabByPid[instance.Pid] = tab;
                _tabs.Items.Add(tab.Item);
            }

            UpdateTab(tab, instance);
        }
    }

    private InstanceTab CreateTab(int pid)
    {
        // 会话改成内嵌标签页：一个实例一页，页内每个会话再各占一个 tab。
        // 底色由 TabControl 提供（teal 横条），tab 自身透明才能连成一条色带。
        var conversations = new TabControl
        {
            Background = ConversationBarBrush,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
        };

        // 不再有「● 已连接 · cwd · N 个对话」那行：它占用一行高度，信息却几乎不变。
        // 连接失败仍然可见——tab 标题会带「未连接」，会话里也会出现错误条。

        // 输入框要有提示语，否则空着的时候就是一块无意义的白色方块。
        var input = new TextBox { PlaceholderText = "输入消息…（Enter 发送）" };

        // Header 用字符串而不是控件：自定义模板要按选中状态控制文字颜色，
        // 字符串能直接被模板里的 TextBlock 绑定，控件对象则要额外处理颜色继承。
        var tab = new InstanceTab(pid, conversations, input);

        // 用户点会话 tab：记住选中项并重绘消息区。
        conversations.SelectionChanged += (_, _) =>
        {
            if (tab.SuppressSelection) return;

            var index = conversations.SelectedIndex;
            if (index < 0 || index >= tab.Order.Count) return;

            tab.Selected = tab.Order[index];
            SafeRefresh();
        };

        var inputBar = new StackPanel()
            .Spacing(6)
            .Children(
                input,
                new StackPanel()
                    .Orientation(Orientation.Horizontal)
                    .Spacing(6)
                    .Children(
                        // 主操作走 Fluent 的默认按钮，停止是破坏性动作，用次级底区分开。
                        new Button().Content("发送").OnClick(() => AppLog.Run("send", () => SendAsync(tab))),
                        new Button { Background = DeskTheme.SubtleFill }
                            .Content("停止")
                            .OnClick(() => AppLog.Run("cancel", () => CancelAsync(tab)))));

        // 会话层不再画描边：消息本身已经是卡片了，外面再套一圈圆角边框会变成「框中框」，
        // 交界处两层圆角叠在一起显得很脏。这里只留一层极淡的分隔线，靠间距分组。
        var conversationFrame = new Border
        {
            BorderBrush = DeskTheme.CardStroke,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 6, 0, 0),
            Child = conversations,
        };

        var body = new DockPanel();
        body.LastChildFill = true;

        // 内容区必须有自己的底：TabControl 的底是标签条的蓝色，内容区透明的话蓝色会整片透上来。
        body.Background = DeskTheme.WindowBackground;

        // 输入框贴底、会话标签页吃掉剩余高度。
        inputBar.Margin = new Thickness(0, 6, 0, 0);

        DockPanel.SetDock(inputBar, Dock.Bottom);

        body.Children(inputBar, conversationFrame);
        tab.Item = new TabItem { Header = tab.HeaderText, Content = body, Classes = { "instance" } };
        return tab;
    }

    private void UpdateTab(InstanceTab tab, InstanceSnapshot instance)
    {
        var waiting = instance.Conversations.Count(c => c.Waiting);

        // tab 标题带上异常状态：原来这些信息在那行「● 已连接 · cwd · N 个对话」里，
        // 那行被去掉后，连接失败必须还能在标题上看见，否则断线时界面一片正常。
        var marks = new List<string>();

        if (waiting > 0) marks.Add($"⚠{waiting}");
        if (!instance.Connected) marks.Add("未连接");

        tab.HeaderText = marks.Count == 0
            ? instance.Label
            : $"{instance.Label}  {string.Join(" ", marks)}";

        tab.Item.Header = tab.HeaderText;

        // 选中会话失效时退回第一个。
        if (tab.Selected is null || instance.Conversations.All(c => c.Id != tab.Selected))
        {
            tab.Selected = instance.Conversations.FirstOrDefault()?.Id;
        }

        RebuildConversations(tab, instance);
    }

    /// <summary>
    /// 会话与标签页对齐：消失的移除、新增的创建、其余原地更新标题。
    /// 每个会话 tab 里放自己的消息区，切换会话时滚动位置天然独立。
    /// </summary>
    private void RebuildConversations(InstanceTab tab, InstanceSnapshot instance)
    {
        // 整段重建期间都抑制 SelectionChanged：加项、删项、切选中项都会触发它，
        // 回调里又会发起一次刷新，与外层这次重入打架。
        tab.SuppressSelection = true;

        try
        {
            var live = new HashSet<string>(instance.Conversations.Select(c => c.Id), StringComparer.Ordinal);

            // 先删掉已经不存在的会话页。
            for (var i = tab.Order.Count - 1; i >= 0; i--)
            {
                var id = tab.Order[i];
                if (live.Contains(id)) continue;

                for (var index = 0; index < tab.Conversations.Items.Count; index++)
                {
                    if (!ReferenceEquals(tab.Conversations.Items[index], tab.Views[id].Item)) continue;

                    tab.Conversations.Items.RemoveAt(index);
                    break;
                }

                tab.Views.Remove(id);
                tab.Order.RemoveAt(i);
            }

            foreach (var conversation in instance.Conversations)
            {
                if (!tab.Views.TryGetValue(conversation.Id, out var view))
                {
                    view = CreateConversationView(tab, conversation.Id);
                    tab.Views[conversation.Id] = view;
                    tab.Order.Add(conversation.Id);
                    tab.Conversations.Items.Add(view.Item);
                }

                // 审批和提问都算「在等人」，数字取两者之和。
                var badge = conversation.Waiting
                    ? $" ⚠{conversation.Pending.Count + conversation.OpenQuestions.Count}"
                    : "";

                // 异常收尾时在标题上标出来：用户扫一眼就知道这个会话需要处理（多半是点重试）。
                if (conversation.Failed) badge += " 出错";

                view.HeaderText = Shorten(conversation.Title, 18) + badge;
                view.Item.Header = view.HeaderText;

                UpdateErrorBanner(view, conversation);

                RebuildMessages(tab, view, conversation);
            }

            // 同步选中项，让显示的消息区和 tab.Selected 保持一致。
            var wanted = tab.Selected is null ? -1 : tab.Order.IndexOf(tab.Selected);

            if (wanted < 0) wanted = tab.Order.Count > 0 ? 0 : -1;

            if (wanted >= 0 && tab.Conversations.SelectedIndex != wanted)
            {
                tab.Conversations.SelectedIndex = wanted;
            }
        }
        finally
        {
            tab.SuppressSelection = false;
        }
    }

    private ConversationView CreateConversationView(InstanceTab tab, string conversationId)
    {
        var messageList = new StackPanel().Spacing(8);

        // 关掉横向滚动：否则 ScrollViewer 按无限宽测量内容，TextBlock 永远不折行，
        // 长段落会一直延伸到窗口外面去。
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,

            // 内容区必须有自己的不透明底：会话 TabControl 的底是 teal 色带，
            // 这里透明的话整片 teal 会透上来（实例层已经踩过一次同样的坑）。
            Background = DeskTheme.WindowBackground,
            Content = messageList,
        };

        // 顶部错误条：挂在滚动区外面，不干扰消息区的增量渲染（那是按行号对齐的）。
        // IDE 因上下文超限等原因停在「重试」时，这里会一直显示原因，直到状态恢复。
        var banner = new Border
        {
            IsVisible = false,
            Background = new SolidColorBrush(Color.Parse("#FDE7E9")),
            BorderBrush = new SolidColorBrush(Color.Parse("#E8A0A6")),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 6),
            Child = new Label().Text("").Wrap(),
        };

        var body = new DockPanel();
        body.LastChildFill = true;
        DockPanel.SetDock(banner, Dock.Top);
        body.Children(banner, scroll);

        var item = new TabItem { Header = "会话", Content = body, Classes = { "conversation" } };

        var view = new ConversationView(conversationId, item, messageList, scroll, banner);

        // 订阅滚动：既用来记「用户是否在往回翻」，也用来在内容变长时继续跟随。
        scroll.ScrollChanged += (_, e) => OnScrollChanged(view, e);

        return view;
    }

    /// <summary>
    /// 刷新会话顶部的错误条。IDE 因上下文超限、请求失败或被打断而停在「重试」时，
    /// 这里必须把原因写清楚 —— 否则界面看起来只是「对话突然不动了」。
    /// </summary>
    private static void UpdateErrorBanner(ConversationView view, ConversationSnapshot conversation)
    {
        if (!conversation.Failed)
        {
            view.ErrorBanner.IsVisible = false;
            return;
        }

        var reason = conversation.Error;

        if (string.IsNullOrWhiteSpace(reason))
        {
            reason = string.Equals(conversation.Activity, "interrupted", StringComparison.OrdinalIgnoreCase)
                ? "这一轮被中断了"
                : "这一轮出错结束了";
        }

        // 上下文超限时给出可操作的建议：继续追问只会更糟，得先压缩/新建会话。
        var hint = LooksLikeContextOverflow(reason)
            ? "上下文可能已满：先在 IDE 里压缩上下文或新开会话，再重试。"
            : "可在 IDE 里点「重试」重新执行这一轮。";

        if (view.ErrorBanner.Child is Label label)
        {
            label.Text($"⚠ {reason}（{hint}）");
        }

        view.ErrorBanner.IsVisible = true;
    }

    /// <summary>按错误文案猜是不是上下文超限 —— 不同后端措辞不一样，只做粗判。</summary>
    private static bool LooksLikeContextOverflow(string reason)
    {
        var text = reason.ToLowerInvariant();

        return text.Contains("context")
            || text.Contains("token")
            || text.Contains("too long")
            || text.Contains("capacity")
            || text.Contains("上下文")
            || text.Contains("超出")
            || text.Contains("过长");
    }

    /// <summary>距底部多少像素以内算「还在底部」。留一点余量，免得差几像素就不跟随了。</summary>
    private const double BottomTolerance = 24;

    /// <summary>内容是否已经贴在底部（没有滚动条时一律算贴底）。</summary>
    private static bool IsAtBottom(ScrollViewer scroll)
    {
        // 内容还没布局（未选中的会话页）或本来就装得下：都算贴底，切过去时才有「跟随」。
        if (scroll.Extent.Height <= scroll.Viewport.Height + 1) return true;

        return scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - BottomTolerance;
    }

    /// <summary>
    /// 只把滚动位置顶到底部，不改「是否跟随」的意愿。
    ///
    /// 时机问题必须交给事件：内容刚加进视觉树时 Extent 还是旧值，
    /// 立刻设 offset 会停在「上一屏的底部」（实测差一屏）。等 Extent 真的变了再滚才准。
    /// </summary>
    private static void ApplyBottom(ConversationView view)
    {
        var target = Math.Max(0, view.Scroll.Extent.Height - view.Scroll.Viewport.Height);

        if (Math.Abs(view.Scroll.Offset.Y - target) < 0.5) return;

        view.ApplyingScroll = true;

        try
        {
            view.Scroll.Offset = new Vector(0, target);
        }
        finally
        {
            view.ApplyingScroll = false;
        }
    }

    /// <summary>
    /// 记下「用户当前是想跟着最新内容，还是正在往回翻」。
    ///
    /// 必须区分用户滚动与内容变长：流式输出时 offset 不动、Extent 变大，
    /// 若把它当成「用户离开了底部」就会停掉跟随 —— 这是这类功能最常见的坑。
    /// </summary>
    private static void OnScrollChanged(ConversationView view, ScrollChangedEventArgs e)
    {
        // 自己设 offset 引发的事件不算用户意图。
        if (view.ApplyingScroll) return;

        var contentGrew = Math.Abs(e.OffsetDelta.Y) < 0.01 && Math.Abs(e.ExtentDelta.Y) > 0.01;

        if (!contentGrew) view.WantBottom = IsAtBottom(view.Scroll);

        // 跟随中：内容一长就继续顶到底（流式输出会连续触发多次）。
        if (view.WantBottom) ApplyBottom(view);
    }

    private void RebuildMessages(InstanceTab tab, ConversationView view, ConversationSnapshot conversation)
    {
        // 这一轮要显示的消息行（既没片段、也不在输出的消息只会在屏幕上留个空标题，跳过）。
        var targets = new List<(string Id, string Signature, MessageSnapshot Message)>();

        foreach (var message in conversation.Messages)
        {
            if (!message.Streaming && message.Segments.Count == 0) continue;

            targets.Add((message.Id, Signature(message), message));
        }

        // 这一轮结束时要不要把视图拉到最下面。
        //
        // 判断必须在重建<b>之前</b>采样：重建会改 Extent，之后再看就永远「不在底部」了。
        // 而且只在内容真的变了时候才滚 —— 否则每 250ms 一轮刷新都会把正在往回翻的用户拽回底部。
        var shape = targets.Count == 0
            ? "0"
            : $"{targets.Count}|{targets[^1].Signature}|{conversation.Pending.Count}|{conversation.OpenQuestions.Count}";

        var changed = view.LastShape != shape;
        view.LastShape = shape;

        // 空视图（首次打开、切到新会话）一律贴底：这两处正是「启动时要在最下面」的场景。
        var stick = view.Rows.Count == 0 || IsAtBottom(view.Scroll);

        // 和上次渲染的结果对齐，找出第一处不同：流式输出时只有最后一条在变，
        // 前面几十条原样留着，连视觉树都不重新挂——重新挂载同样要走一遍测量。
        var same = 0;

        while (same < targets.Count && same < view.Rows.Count
               && view.Rows[same].Id == targets[same].Id
               && view.Rows[same].Signature == targets[same].Signature)
        {
            same++;
        }

        // 消息行之间夹着分隔线：k 行占 2k-1 个控件，保留前 same 行其余的统统丢掉。
        var keep = same == 0 ? 0 : same * 2 - 1;
        var children = view.MessageList.Children;

        if (children.Count > keep)
        {
            children.RemoveRange(keep, children.Count - keep);
        }

        if (view.Rows.Count > same)
        {
            view.Rows.RemoveRange(same, view.Rows.Count - same);
        }

        var first = same == 0;

        void AddRow(Control element)
        {
            // 段与段之间加一条横线，边界一眼能看出来。
            if (!first) view.MessageList.Add(new Divider());
            first = false;

            view.MessageList.Add(element);
        }

        for (var i = same; i < targets.Count; i++)
        {
            var message = targets[i].Message;
            var row = MessageView(view, message);

            view.Rows.Add((message.Id, targets[i].Signature, row));
            AddRow(row);
        }

        if (conversation.Pending.Count > 0)
        {
            AddRow(new Label().Text($"待审批（{conversation.Pending.Count}）").Bold());

            foreach (var approval in conversation.Pending)
            {
                AddRow(ApprovalView(tab, conversation.Id, approval));
            }
        }

        // 提问要和审批一样显眼：它是 agent 停下来等答案，不回答就一直卡着。
        foreach (var question in conversation.OpenQuestions)
        {
            AddRow(QuestionView(tab, conversation.Id, question));
        }

        if (first)
        {
            view.MessageList.Add(new Label().Text("（这个会话还没有消息）"));
        }

        // 新消息 / 新审批 / 新提问到达，且用户原本就在底部：跟到最下面。
        // 用户主动往上翻时 WantBottom 已被 OnScrollChanged 置为 false，这里不会打扰他。
        if (changed && stick)
        {
            view.WantBottom = true;
            ApplyBottom(view);
        }
    }

    /// <summary>
    /// 一条消息 → 若干行。片段分开渲染，像聊天记录那样：
    /// 正文正常显示；思考可折叠；工具调用是一行灰色摘要。
    /// </summary>
    private Control MessageView(ConversationView view, MessageSnapshot message)
    {
        var header = message.Role switch
        {
            "user" => "你",
            "tool" => "工具",
            _ => "CodeBuddy"
        };

        if (message.Streaming) header += " (输出中)";

        // 标题行：左边是人名，右边是时刻。时间用灰小字，别跟人名争注意力。
        var heading = new StackPanel().Horizontal().Spacing(8)
            .Children(new Label().Text(header).Bold());

        if (message.At != default)
        {
            heading.Add(new Label().Text(TimeText(message.At)).FontSize(DeskTheme.FontSizeSmall).Muted());
        }

        var row = new StackPanel().Spacing(3).Children(heading);
        var segments = message.Segments;

        if (segments.Count == 0) return row;

        // 片段用下标做 key：同一条消息里可能有多个思考块，靠 messageId + 序号才能各自独立折叠。
        for (var i = 0; i < segments.Count; i++)
        {
            row.Add(PartView(view, $"{message.Id}|{i}", segments[i]));
        }

        // Fluent 2 的卡片式消息：用户一档（淡强调底），其余一档（卡片底）。
        // 外面再包卡片，长会话里每条消息的边界一眼能看出来，不用靠分隔线硬切。
        return new Card(row, message.Role == "user" ? DeskTheme.SubtleFill : null);
    }

    /// <summary>
    /// 消息内容签名：判断这一行能否直接复用上次渲染的控件。
    /// 只记长度和哈希、不拼完整正文——流式输出时每次刷新都要算一遍。
    /// </summary>
    private static string Signature(MessageSnapshot message)
    {
        var builder = new StringBuilder();

        builder.Append(message.Role).Append('|')
            .Append(message.Streaming ? '1' : '0').Append('|')
            .Append(message.At.Ticks);

        foreach (var part in message.Segments)
        {
            builder.Append('|').Append(part.Kind)
                .Append(':').Append(part.Text.Length)
                .Append(':').Append(part.Text.GetHashCode());
        }

        return builder.ToString();
    }

    // Avalonia 的 TextBlock 默认不折行：长段落必须显式 Wrap，否则整行被窗口右边缘裁掉。
    private static Control PartView(ConversationView view, string key, MessagePart part) => part.Kind switch
    {
        // 旧数据里可能还留着只有标签的思考片段（正文没被保存过），保留显示。
        MessagePart.KindThinking => new Label().Text("· " + part.Text).Bold().Wrap(),

        // 思考正文：默认显示前几行，点标题展开全文。
        // 不能像以前那样直接丢掉 —— 桌面端和手机端都看不到思考内容，agent 卡住时没法判断它在做什么。
        MessagePart.KindReasoning => ReasoningView(view, key, part),

        // 工具调用压成一行，前面加个记号，和正文区分开。
        MessagePart.KindTool => new Label().Text("· " + Shorten(part.Text, 120)).Wrap(),

        // 报错：红字 + 浅红底，在消息流里一眼能挑出来，不会和正常回复混在一起。
        MessagePart.KindError => new Border
        {
            Background = new SolidColorBrush(Color.Parse("#FDE7E9")),
            BorderBrush = new SolidColorBrush(Color.Parse("#E8A0A6")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6),
            Child = new Label()
                .Text("⚠ " + Shorten(part.Text, 800))
                .Wrap()
                .FontSize(DeskTheme.FontSizeSmall),
        },

        // 正文按 Markdown 渲染：回复里标题、列表、代码块、表格很常见，纯文本会把这些记号原样堆出来。
        // 4000 字符上限只是防超长输出把一次布局拖死，正常回复远到不了。
        _ => MarkdownView(Shorten(part.Text, 4000))
    };

    /// <summary>思考正文默认露出的行数；再长就折起来。</summary>
    private const int ReasoningPreviewLines = 4;

    /// <summary>
    /// 思考正文：小字灰底，默认只露 <see cref="ReasoningPreviewLines"/> 行，点标题展开/收起。
    ///
    /// 展开状态存在 <see cref="ConversationView.ExpandedReasoning"/> 而不是控件自己身上：
    /// 流式输出时这条消息会被反复重建，状态挂在控件上会立刻丢失（用户刚展开就被收回）。
    /// </summary>
    private static Control ReasoningView(ConversationView view, string key, MessagePart part)
    {
        var expanded = view.ExpandedReasoning.Contains(key);

        // 正文用纯文本块而不是 Markdown：思考是模型的草稿，里面常有未闭合的记号，
        // 走 Markdown 解析既慢又可能渲染成乱码。
        var body = new Label
        {
            Text = part.Text,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.WordEllipsis,
            MaxLines = expanded ? 0 : ReasoningPreviewLines,
            FontSize = DeskTheme.FontSizeSmall,
            Foreground = DeskTheme.TextSecondary,
        };

        var toggle = new Label
        {
            // 太短的思考不必折叠，也不显示可点提示，免得用户以为还有内容。
            Text = ToggleText(part.Text.Length, expanded),
            FontSize = DeskTheme.FontSizeSmall,
            Cursor = new Cursor(StandardCursorType.Hand),

            // key 挂在控件上：自检拿得到，重建时也不依赖外部注册表。
            Tag = key,
        }.Muted();

        toggle.PointerPressed += (_, e) =>
        {
            FlipReasoning(view, key, body, toggle);
            e.Handled = true;
        };

        return new StackPanel().Spacing(2).Children(toggle, body);
    }

    /// <summary>
    /// 切换一个思考块的展开状态。抽成静态方法，自检与真实点击走同一条路径。
    /// </summary>
    private static void FlipReasoning(ConversationView view, string key, Label body, Label toggle)
    {
        // MaxLines 为 0 表示「不限行数」= 已展开；非 0 表示折叠中。这次要切到相反状态。
        var expand = body.MaxLines != 0;

        body.MaxLines = expand ? 0 : ReasoningPreviewLines;
        body.TextTrimming = expand ? TextTrimming.None : TextTrimming.WordEllipsis;
        toggle.Text = ToggleText(body.Text?.Length ?? 0, expand);

        if (expand) view.ExpandedReasoning.Add(key);
        else view.ExpandedReasoning.Remove(key);
    }

    private static string ToggleText(int length, bool expanded) =>
        expanded
            ? $"▾ 深度思考（{length} 字，点击收起）"
            : $"▸ 深度思考（{length} 字）";

    /// <summary>
    /// 一段 Markdown 文本 → 控件。MarkdownViewer 自己按内容测量高度，
    /// 外层 ScrollViewer 已经负责滚动，所以这里只要让它宽度跟着窗口走。
    /// </summary>
    private static MarkdownViewer MarkdownView(string text) => new()
    {
        Markdown = text,
        HorizontalAlignment = HorizontalAlignment.Stretch,
    };

    private Control ApprovalView(InstanceTab tab, string conversationId, ApprovalSnapshot approval)
    {
        var row = new StackPanel().Spacing(6).Children(
            new Label().Text("⚠ 需要审批：" + approval.Title).Bold());

        // 标题只是工具名（「PowerShell」），看不出要做什么。把命中的完整命令/网址放在下面是必须的：
        // 用户点「通过」时，判断依据全在这一段里。
        if (!string.IsNullOrWhiteSpace(approval.Detail))
        {
            row.Add(new Border
            {
                Background = DeskTheme.SubtleFill,
                BorderBrush = DeskTheme.CardStroke,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6),
                Child = new Label()
                    .Text(TruncateDetail(approval.Detail))
                    .Wrap()
                    .Mono()
                    .FontSize(DeskTheme.FontSizeSmall),
            });
        }

        var buttons = new StackPanel()
            .Orientation(Orientation.Horizontal)
            .Spacing(6);

        foreach (var option in approval.Options)
        {
            var optionId = option.Id;

            buttons.Add(new Button()
                .Content(OptionLabel(option))
                .OnClick(() => AppLog.Run("approve", () => RespondAsync(tab.Pid, conversationId, approval.RequestId, optionId))));
        }

        row.Add(buttons);
        return row;
    }

    /// <summary>审批内容过长时截断：一条命令几千字会把按钮挤出屏幕。</summary>
    private static string TruncateDetail(string detail) =>
        detail.Length <= 1200 ? detail : detail[..1200] + "…（已截断）";

    private static string OptionLabel(OptionSnapshot option) => option.Kind switch
    {
        "allow_once" => "通过（一次）",
        "allow_always" => "通过（总是）",
        "reject_once" => "拒绝（一次）",
        "reject_always" => "拒绝（总是）",
        _ => option.Label
    };

    /// <summary>
    /// 提问卡片（IDE 里「请选择 A/B/C」那种）。选项是纯字符串，点了就把字符串作为答案发回去。
    ///
    /// 三种形态：
    ///   · 单选有选项 → 每个选项一个按钮，标 A/B/C；
    ///   · 多选有选项 → 按钮切换选中态，再点「提交」；
    ///   · 没有选项   → 一个输入框 + 「提交」（自由回答）。
    /// </summary>
    private Control QuestionView(InstanceTab tab, string conversationId, QuestionSnapshot question)
    {
        var row = new StackPanel().Spacing(6).Children(
            new Label().Text("❓ 需要你选择：" + question.Title).Bold());

        var answers = new Dictionary<string, object>();

        foreach (var item in question.Questions)
        {
            row.Add(new Label().Text(item.Question));

            if (item.IsFreeText)
            {
                var box = new TextBox();
                var id = item.Id;

                row.Add(new StackPanel()
                    .Spacing(4)
                    .Children(
                        box,
                        new Button().Content("提交").OnClick(() =>
                        {
                            if (string.IsNullOrWhiteSpace(box.Text)) return;
                            answers[id] = box.Text.Trim();
                            AppLog.Run("answer", () => AnswerQuestionAsync(tab.Pid, conversationId, question.RequestId, answers));
                        })));

                continue;
            }

            if (item.MultiSelect)
            {
                // 多选：按钮当开关，选中的在前面加 ✔，最后统一提交。
                var chosen = new HashSet<string>(StringComparer.Ordinal);
                var id = item.Id;

                // 按钮 → 它对应的选项原文，以及它在没被选中时该显示的文本。
                var toggles = new List<(Button Button, string Option, string Caption)>();

                var buttons = new StackPanel().Orientation(Orientation.Horizontal).Spacing(4);

                for (var i = 0; i < item.Options.Count; i++)
                {
                    var option = item.Options[i].Label;
                    var caption = $"{QuestionOptionSnapshot.LetterFor(i)}. {Shorten(option, 14)}";

                    var button = new Button().Content(caption);
                    toggles.Add((button, option, caption));

                    button.OnClick(() =>
                    {
                        if (!chosen.Remove(option)) chosen.Add(option);

                        foreach (var (target, candidate, text) in toggles)
                        {
                            target.Content(chosen.Contains(candidate) ? "✔ " + text : text);
                        }
                    });

                    buttons.Add(button);
                }

                row.Add(buttons);

                row.Add(new Button().Content("提交选择").OnClick(() =>
                {
                    if (chosen.Count == 0) return;

                    // 多选的答案必须是数组，且元素要来自 options 原文。
                    answers[id] = chosen.ToArray();
                    AppLog.Run("answer", () => AnswerQuestionAsync(tab.Pid, conversationId, question.RequestId, answers));
                }));

                continue;
            }

            // 单选：一个选项一个按钮，点下去立刻作答。
            var singleId = item.Id;
            var options = new StackPanel().Spacing(4);

            for (var i = 0; i < item.Options.Count; i++)
            {
                var option = item.Options[i].Label;
                var letter = QuestionOptionSnapshot.LetterFor(i);

                options.Add(new Button()
                    .Content($"{letter}. {option}")
                    .OnClick(() =>
                    {
                        answers[singleId] = option;
                        AppLog.Run("answer", () => AnswerQuestionAsync(tab.Pid, conversationId, question.RequestId, answers));
                    }));
            }

            row.Add(options);
        }

        return row;
    }

    private async Task AnswerQuestionAsync(int pid, string conversationId, string requestId, Dictionary<string, object> answers)
    {
        if (ConnectionFor(pid) is not { } connection) return;

        try
        {
            await connection.AnswerAsync(conversationId, requestId, answers);
            AppLog.Info("answer", $"conv={conversationId} request={requestId} 已回答 {answers.Count} 项");
        }
        catch (Exception error)
        {
            _status.Text("回答失败：" + error.Message);
            AppLog.Error("answer", error, $"conv={conversationId} request={requestId}");
        }

        _renderedRevision = -1;
        SafeRefresh();
    }

    // ------------------------------------------------------------------ 操作

    private IdeConnection? ConnectionFor(int pid) => _connections.FirstOrDefault(c => c.Instance.Pid == pid);

    private async Task SendAsync(InstanceTab tab)
    {
        if (tab.Selected is not { } conversationId) return;

        var text = tab.Input.Text;
        if (string.IsNullOrWhiteSpace(text)) return;

        if (ConnectionFor(tab.Pid) is not { } connection) return;

        // 人手动发了指令：重置「同批任务已催 N 次」的计数，免得刚被保护性拦下就再也不动了。
        _autoContinue.Forget(tab.Pid, conversationId);

        tab.Input.Text = "";

        try
        {
            await connection.PromptAsync(conversationId, text);
        }
        catch (Exception error)
        {
            _status.Text("发送失败：" + error.Message);
        }

        _renderedRevision = -1;
        Refresh();
    }

    private async Task CancelAsync(InstanceTab tab)
    {
        if (tab.Selected is not { } conversationId) return;
        if (ConnectionFor(tab.Pid) is not { } connection) return;

        try
        {
            await connection.CancelAsync(conversationId);
        }
        catch (Exception error)
        {
            _status.Text("停止失败：" + error.Message);
        }
    }

    private async Task RespondAsync(int pid, string conversationId, string requestId, string optionId)
    {
        if (ConnectionFor(pid) is not { } connection) return;

        try
        {
            await connection.RespondAsync(conversationId, requestId, optionId);
        }
        catch (Exception error)
        {
            _status.Text("审批失败：" + error.Message);
        }

        _renderedRevision = -1;
        Refresh();
    }

    // ------------------------------------------------------------------ 中继与 host

    /// <summary>
    /// 连中继：手机与这台电脑不在同一局域网时，只能靠它。
    /// 第一次要登录一次（官方中继用设备码，见 <see cref="ShowRelaySignInDialog"/>），之后令牌自动续期。
    /// 已经上线时，再点一次是断开。
    /// </summary>
    private async Task ConnectRelayAsync()
    {
        if (_host.RelayOnline)
        {
            await _host.StopRelayAsync();
            _relayButton.Content("连中继（手机可连）");
            Refresh();
            return;
        }

        if (!_host.IsRunning)
        {
            await ToggleHostAsync();
            if (!_host.IsRunning) return;
        }

        _relayButton.Content("中继连接中…");

        var connecting = Task.Run(() => _host.ConnectRelayAsync());
        string? openedUrl = null;

        // 等设备码出现：一出现就自动打开浏览器，并把码摆在对话框里，免得用户自己去复制。
        while (!connecting.IsCompleted)
        {
            var url = _host.RelaySignInUrl;

            if (!string.IsNullOrEmpty(url) && url != openedUrl)
            {
                openedUrl = url;
                OpenInBrowser(url);
                ShowRelaySignInDialog(url, _host.RelaySignInCode ?? "");
            }

            await Task.Delay(250);
        }

        try
        {
            await connecting;
        }
        catch (Exception error)
        {
            _relayLine.Text("中继失败：" + error.Message);
        }

        Refresh();
    }

    /// <summary>中继登录提示：验证码 + 重新打开浏览器的按钮（非模态，不挡主窗口）。</summary>
    private void ShowRelaySignInDialog(string url, string code)
    {
        var dialog = new Window()
            .Title("中继登录")
            .Fixed(420, 280)
            .Padding(16);

        var panel = new StackPanel()
            .Spacing(10)
            .Children(
                new Label().Text("在这台电脑上确认一次登录，用手机端同一个账号。").Bold(),
                new Label().Text("浏览器里输入下面的验证码（已自动打开浏览器）："),
                new Label().Text(code).FontSize(28).Bold(),
                new Label().Text(url),
                new StackPanel()
                    .Orientation(Orientation.Horizontal)
                    .Spacing(8)
                    .Children(
                        new Button().Content("再开一次浏览器").OnClick(() => OpenInBrowser(url)),
                        new Button().Content("关闭").OnClick(() => dialog.Close())));

        dialog.Content(panel);
        dialog.Show();
    }

    /// <summary>中继地址与访问密钥（自建中继用；官方中继留空走设备码登录）。</summary>
    private void ShowRelaySettings()
    {
        var urlBox = new TextBox();
        urlBox.Text = string.IsNullOrWhiteSpace(_settings.RelayUrl) ? OctopusHostRunner.DefaultRelayUrl : _settings.RelayUrl;

        var keyBox = new TextBox();
        keyBox.Text = _settings.RelayAccessKey;

        var dialog = new Window()
            .Title("中继设置")
            .Fixed(420, 340)
            .Padding(16);

        var panel = new StackPanel()
            .Spacing(8)
            .Children(
                new Label().Text("中继地址").Bold(),
                urlBox,
                new Label().Text("访问密钥（自建中继填，官方中继留空）"),
                keyBox,
                new StackPanel()
                    .Orientation(Orientation.Horizontal)
                    .Spacing(8)
                    .Children(
                        new Button().Content("保存").OnClick(() =>
                        {
                            _settings.SetRelay(urlBox.Text, keyBox.Text);
                            _relayLine.Text("中继设置已保存（改地址后重新点「连中继」生效）");
                            dialog.Close();
                        }),
                        new Button().Content("取消").OnClick(() => dialog.Close())));

        dialog.Content(panel);
        dialog.Show();
    }

    private void OpenInBrowser(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception error)
        {
            _relayLine.Text("打不开浏览器：" + error.Message + " · 手动打开 " + url);
        }
    }

    /// <summary>
    /// 手机扫码配对：弹出一个对话框显示二维码与 octopus://pair 链接。
    /// 手机端「扫一扫」或打开该链接即可配对；中继在线时链接里带中继地址，跨网络也能连。
    /// </summary>
    private async Task ShowQrDialogAsync()
    {
        if (!_host.IsRunning)
        {
            await ToggleHostAsync();
            if (!_host.IsRunning) return;
        }

        var dialog = new Window()
            .Title("手机扫码配对")
            .Fixed(460, 780)
            .Padding(16);

        var panel = new StackPanel().Spacing(8);

        void Fill()
        {
            panel.Clear();

            var link = _host.RefreshPairingLink();

            if (string.IsNullOrEmpty(link))
            {
                panel.Add(new Label().Text("配对窗口没开或令牌已失效，稍后重试。"));
                panel.Add(new Button().Content("重试").OnClick(Fill));
                return;
            }

            var (source, pixels) = QrImage.Create(link, 320);

            panel.Add(new Label().Text("手机 Octopus 扫码，或复制下面的链接打开：").Bold());
            panel.Add(new Image().Source(source).Width(pixels).Height(pixels));
            panel.Add(new TextBox().Text(link));
            panel.Add(new StackPanel()
                .Spacing(8)
                .Children(
                    new Button().Content("换个二维码").OnClick(Fill),
                    new Button().Content("关闭").OnClick(() => dialog.Close())));

            panel.Add(new Label().Text("局域网：" + string.Join(" · ", _host.LanAddresses())));
            panel.Add(new Label().Text(_host.RelayOnline
                ? "中继已在线：手机在任何网络下都能连。"
                : "中继未上线：手机需与本机同一局域网；跨网络请先点「连中继」。"));
        }

        Fill();
        dialog.Content(new ScrollViewer().Content(panel));

        // --hold 自检时用非模态：对话框留着给人看，同时自检代码不会被模态循环卡住。
        if (NonModalDialogs)
        {
            if (_owner is not null) dialog.Show(_owner);
            else dialog.Show();
        }
        else if (_owner is not null)
        {
            _ = dialog.ShowDialog(_owner);
        }
        else
        {
            dialog.Show();
        }
    }

    /// <summary>为 true 时弹窗一律非模态（自检用，避免对话框把检查流程卡死）。</summary>
    public static bool NonModalDialogs { get; set; }

    private async Task ToggleHostAsync()
    {
        try
        {
            if (_host.IsRunning)
            {
                await _host.DisposeAsync();
                _hostButton.Content("启动");
            }
            else
            {
                await _host.StartAsync();
                _hostButton.Content("停止");
            }
        }
        catch (Exception error)
        {
            _hostLine.Text("Octopus 启动失败：" + error.Message);
        }

        _renderedRevision = -1;
        Refresh();
    }

    // ------------------------------------------------------------------ 自检

    /// <summary>自检用：无人值守直接开 host，配对全放行。</summary>
    public async Task StartHostUnattendedAsync()
    {
        _host.AutoAllow = true;
        await _host.StartAsync();
        _hostButton.Content("停止");
        _renderedRevision = -1;
        Refresh();
    }

    /// <summary>自检用：启动 host 并连中继。</summary>
    public async Task StartRelayUnattendedAsync()
    {
        await StartHostUnattendedAsync();
        await _host.ConnectRelayAsync();
    }

    public string HostInfo => $"port={_host.Port} device={_host.DeviceId} running={_host.IsRunning}";

    /// <summary>自检用：在 UI 线程上抛一个异常，验证钩子能拦住且程序继续跑。</summary>
    public void ThrowOnUiThreadForCheck()
    {
        Dispatcher.UIThread.Post(() => throw new InvalidOperationException("UI 线程自检异常"));
    }

    /// <summary>自检用：生成配对链接并画一次二维码位图（不开弹窗），返回链接与位图边长。</summary>
    public string ShowQrForCheck()
    {
        var link = _host.RefreshPairingLink();

        if (string.IsNullOrEmpty(link)) return "qr=(null) link=(null)";

        var (_, pixels) = QrImage.Create(link, 320);
        return $"qrPixels={pixels} link={link}";
    }

    public string? PairingLink => _host.PairingLinkText;

    /// <summary>自检用：真的把二维码弹窗打开一次，确认 ShowDialog 能跑通。</summary>
    public void ShowQrDialogForCheck() => AppLog.Run("show-qr-check", ShowQrDialogAsync);

    /// <summary>自检用：dump 所有消息文本，检查有没有 \uXXXX 转义残留。</summary>
    public string DumpMessages(int maxChars)
    {
        var snapshot = _model.Snapshot();
        var builder = new System.Text.StringBuilder();

        foreach (var instance in snapshot.Instances)
        {
            foreach (var conversation in instance.Conversations)
            {
                foreach (var message in conversation.Messages)
                {
                    builder.Append('[').Append(instance.Pid).Append('/').Append(message.Role).Append("] ");
                    var text = message.Text.Replace("\n", "\\n");
                    builder.Append(text.Length > maxChars ? text[..maxChars] : text).Append('\n');
                }
            }
        }

        return builder.ToString();
    }

    public string RelayInfo => $"url={_host.RelayUrl} online={_host.RelayOnline} status={_host.RelayStatus} err={_host.RelayError} signin={_host.RelaySignInUrl} code={_host.RelaySignInCode} addr={_host.RelayAddress}";

    public bool AutoStartEnabled => _settings.AutoStart;

    /// <summary>自检用：给某个会话塞一个待回答的提问（A/B/C 三个选项）。</summary>
    public void InjectFakeQuestionForCheck(int pid, string conversationId)
    {
        if (!_tabByPid.TryGetValue(pid, out var tab)) return;

        var instance = new IdeInstance(pid, "pipe://check", "check", @"f:\github\aitools\check", DateTimeOffset.Now, true);

        var question = new QuestionSnapshot(
            "toolu_check_1",
            "需要确认实现方式",
            [
                new QuestionItemSnapshot("q1", "用哪种方案？",
                    [new("方案 A：直接改"), new("方案 B：加开关"), new("方案 C：先观察")], false),
                new QuestionItemSnapshot("q2", "还有补充吗？", [], false)
            ]);

        _model.ApplyState(instance, conversationId, "waiting", true, [], [question]);

        _renderedRevision = -1;
        SafeRefresh();
    }

    /// <summary>自检用：切换某个实例的第 N 个会话标签页。</summary>
    public void SelectConversationForCheck(int pid, int index)
    {
        if (!_tabByPid.TryGetValue(pid, out var tab)) return;
        if (index < 0 || index >= tab.Order.Count) return;

        tab.Selected = tab.Order[index];
        _renderedRevision = -1;
        SafeRefresh();
    }

    /// <summary>自检用：读回某个实例页的标签数与当前会话的消息行。</summary>
    public string DescribeTabForCheck(int pid)
    {
        if (!_tabByPid.TryGetValue(pid, out var tab)) return "(没有这个实例页)";

        var lines = new List<string>
        {
            $"convTabs={tab.Conversations.Items.Count}",
            $"tabHeaders=[{string.Join(" | ", tab.Order.Select(id => tab.Views[id].HeaderText))}]",
            $"selectedIndex={tab.Conversations.SelectedIndex}",
            $"selectedId={tab.Selected}"
        };

        if (tab.Selected is not null && tab.Views.TryGetValue(tab.Selected, out var view))
        {
            lines.Add($"separators={view.MessageList.Children.OfType<Divider>().Count()} children={view.MessageList.Children.Count}");

            var rows = new List<string>();
            CollectRows(view.MessageList, rows);

            foreach (var row in rows.Take(20)) lines.Add("  | " + Shorten(row, 60));

            // 提问的选项是按钮：单选 3 个（A/B/C）+ 自由输入的「提交」1 个。
            var buttons = CountButtons(view.MessageList);

            if (buttons > 0) lines.Add($"  buttons={buttons}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// 自检用：只渲染「审批卡片」这一个控件并保存成图片。
    ///
    /// 不整窗截图是因为窗口里还有真实实例的数据，选中项会被刷新逻辑改来改去，
    /// 截到的往往不是要看的那个卡片；直接渲染目标控件最可靠。
    /// </summary>
    public string RenderApprovalCardForCheck(int pid, string path)
    {
        if (!_tabByPid.TryGetValue(pid, out var tab)) return "(没有这个实例页)";
        if (tab.Selected is null || !tab.Views.TryGetValue(tab.Selected, out var view)) return "(没有选中会话)";

        // 审批卡片是「⚠ 需要审批…」打头的那一组控件。
        var card = view.MessageList.Children
            .OfType<StackPanel>()
            .FirstOrDefault(panel => panel.Children.OfType<Label>().Any(
                label => label.Text?.StartsWith("⚠ 需要审批", StringComparison.Ordinal) == true));

        if (card is null) return "(界面上没找到审批卡片)";

        // 该 tab 可能没被选中，控件还没走布局（Bounds 为 0），手动量一次再排一次。
        var width = view.Scroll.Bounds.Width > 100 ? view.Scroll.Bounds.Width : 600;

        card.Measure(new Size(width, double.PositiveInfinity));
        card.Arrange(new Rect(0, 0, width, card.DesiredSize.Height));

        var size = card.Bounds.Size;

        if (size.Width < 1 || size.Height < 1) return $"卡片尺寸无效 {size}";

        try
        {
            using var bitmap = new RenderTargetBitmap(
                new PixelSize((int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height)),
                new Vector(96, 96));

            bitmap.Render(card);
            bitmap.Save(path, new PngBitmapEncoderOptions());

            return $"ok {(int)size.Width}x{(int)size.Height} -> {path}";
        }
        catch (Exception error)
        {
            return "失败：" + error.Message;
        }
    }

    /// <summary>自检用：把某个实例页切到前台（这样它的控件会走正常布局，截图才准确）。</summary>
    public void SelectInstanceTabForCheck(int pid)
    {
        if (!_tabByPid.TryGetValue(pid, out var tab)) return;

        var index = _tabs.Items.IndexOf(tab.Item);
        if (index >= 0) _tabs.SelectedIndex = index;
    }

    /// <summary>自检用：最近一次 <see cref="FocusQuestionForCheck"/> 选中的实例 pid。</summary>
    public int FocusedPidForCheck { get; private set; }

    /// <summary>自检用：切到「当前有提问」的实例与会话，滚到底，方便截图核对卡片。</summary>
    public string FocusQuestionForCheck()
    {
        var snapshot = _model.Snapshot();

        var instance = snapshot.Instances.FirstOrDefault(i => i.Conversations.Any(c => c.OpenQuestions.Count > 0));
        if (instance is null) return "没有任何会话有待回答提问";

        var conversation = instance.Conversations.First(c => c.OpenQuestions.Count > 0);

        FocusedPidForCheck = instance.Pid;
        SelectInstanceTabForCheck(instance.Pid);

        if (_tabByPid.TryGetValue(instance.Pid, out var tab))
        {
            var index = tab.Order.IndexOf(conversation.Id);
            if (index >= 0)
            {
                tab.Selected = conversation.Id;
                tab.Conversations.SelectedIndex = index;
            }
        }

        return $"已切到 {instance.Label} / {conversation.Title}（提问 {conversation.OpenQuestions.Count} 个）";
    }

    /// <summary>自检用：导出「发给手机端的时间线条目」，确认提问卡片真的在里面。</summary>
    public string DescribeRemoteView() => NewWorkspaceForCheck().DescribeRemoteView();

    /// <summary>自检用：验证远端回包的答案能正确映射成 IDE 要的形状。</summary>
    public string CheckAnswerMapping() => DeskWorkspace.CheckAnswerMapping();

    /// <summary>自检用：一个临时 Workspace，只用来算「会发给远端什么」。</summary>
    private DeskWorkspace NewWorkspaceForCheck() =>
        new(_model, pid => _connections.FirstOrDefault(c => c.Instance.Pid == pid), () => "check");

    /// <summary>
    /// 自检用：dump 每个会话的即时状态（活动状态、待审批、待回答提问）。
    /// 用来判断「IDE 推了 / Desk 收了吗 / 解析对了吗」这三件事卡在哪一层。
    /// </summary>
    public string DumpConversationStates()
    {
        var snapshot = _model.Snapshot();
        var lines = new List<string>();

        foreach (var instance in snapshot.Instances)
        {
            lines.Add($"=== pid={instance.Pid} {instance.Label} connected={instance.Connected} ===");

            foreach (var conversation in instance.Conversations)
            {
                lines.Add($"  [{conversation.Title}] activity={conversation.Activity} " +
                          $"questions={conversation.OpenQuestions.Count} pending={conversation.Pending.Count} " +
                          $"error={(conversation.Error ?? "(none)")}");

                foreach (var question in conversation.OpenQuestions)
                {
                    lines.Add($"    Q requestId={question.RequestId} title=\"{question.Title}\"");

                    foreach (var item in question.Questions)
                    {
                        var options = string.Join(" | ", item.Options.Select(o => o.Label));
                        lines.Add($"      - [{item.Id}] {item.Question}  multi={item.MultiSelect}  options: {options}");
                    }
                }
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>自检用：读回当前会话的滚动位置，判断是不是贴在底部。</summary>
    public string DescribeScrollForCheck(int pid)
    {
        if (!_tabByPid.TryGetValue(pid, out var tab)) return "(没有这个实例页)";
        if (tab.Selected is null || !tab.Views.TryGetValue(tab.Selected, out var view)) return "(没有选中会话)";

        var scroll = view.Scroll;
        var max = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);

        return $"offset={scroll.Offset.Y:0} extent={scroll.Extent.Height:0} viewport={scroll.Viewport.Height:0} " +
               $"max={max:0} atBottom={IsAtBottom(scroll)}";
    }

    /// <summary>自检用：把滚动位置设到顶部，模拟用户往回翻。</summary>
    public void ScrollSelectedToTopForCheck(int pid)
    {
        if (!_tabByPid.TryGetValue(pid, out var tab)) return;
        if (tab.Selected is null || !tab.Views.TryGetValue(tab.Selected, out var view)) return;

        view.Scroll.Offset = new Vector(0, 0);
    }

    /// <summary>自检用：往某个会话追加一条消息（走真实模型路径），用于验证「来新消息是否跟到底」。</summary>
    public void AppendFakeMessageForCheck(int pid, string conversationId, string messageId, string text)
    {
        var instance = new IdeInstance(pid, "pipe://check", "check", @"f:\github\aitools\check", DateTimeOffset.Now, true);

        _model.UpsertMessage(instance, conversationId, messageId, "assistant", text, false);

        _renderedRevision = -1;
        SafeRefresh();
    }

    /// <summary>自检用：往某条消息里塞一个带正文的思考片段，验证折叠/展开。</summary>
    public void InjectFakeReasoningForCheck(int pid, string conversationId, string messageId, string reasoning)
    {
        var instance = new IdeInstance(pid, "pipe://check", "check", @"f:\github\aitools\check", DateTimeOffset.Now, true);

        IReadOnlyList<MessagePart> parts =
        [
            new MessagePart(MessagePart.KindReasoning, reasoning),
            new MessagePart(MessagePart.KindText, "正文：轴语义已确认。")
        ];

        _model.UpsertMessage(instance, conversationId, messageId, "assistant", "正文：轴语义已确认。", false, parts);

        _renderedRevision = -1;
        SafeRefresh();
    }

    /// <summary>自检用：读回某个思考块的折叠状态与正文长度。</summary>
    public string DescribeReasoningForCheck(int pid, int index = 0)
    {
        if (!_tabByPid.TryGetValue(pid, out var tab)) return "(没有这个实例页)";
        if (tab.Selected is null || !tab.Views.TryGetValue(tab.Selected, out var view)) return "(没有选中会话)";

        var bodies = new List<(Label Body, Label Toggle)>();
        CollectReasoning(view.MessageList, bodies);

        if (bodies.Count == 0) return "(界面上没有思考块)";

        var i = Math.Clamp(index, 0, bodies.Count - 1);
        var (body, toggle) = bodies[i];

        return $"count={bodies.Count} maxLines={body.MaxLines} trimming={body.TextTrimming} " +
               $"textLength={body.Text?.Length ?? 0} toggle=\"{toggle.Text}\"";
    }

    /// <summary>自检用：切换第 n 个思考块的展开状态（走和真实点击同一条路径）。</summary>
    public void ToggleReasoningForCheck(int pid, int index = 0)
    {
        if (!_tabByPid.TryGetValue(pid, out var tab)) return;
        if (tab.Selected is null || !tab.Views.TryGetValue(tab.Selected, out var view)) return;

        var bodies = new List<(Label Body, Label Toggle)>();
        CollectReasoning(view.MessageList, bodies);

        if (index < 0 || index >= bodies.Count) return;

        var (body, toggle) = bodies[index];
        var key = toggle.Tag as string ?? "";

        FlipReasoning(view, key, body, toggle);
    }

    /// <summary>把消息区里的思考块（标题 + 正文）按顺序收集出来。</summary>
    private static void CollectReasoning(Control root, List<(Label Body, Label Toggle)> result)
    {
        switch (root)
        {
            case StackPanel panel:
                var toggle = panel.Children.OfType<Label>()
                    .FirstOrDefault(label => label.Text?.Contains("深度思考", StringComparison.Ordinal) == true);
                var body = panel.Children.OfType<Label>()
                    .FirstOrDefault(label => label.TextWrapping == TextWrapping.Wrap && !ReferenceEquals(label, toggle));

                if (toggle is not null && body is not null) result.Add((body, toggle));

                foreach (var child in panel.Children) CollectReasoning(child, result);
                break;

            case Decorator decorator when decorator.Child is not null:
                CollectReasoning(decorator.Child, result);
                break;

            case Panel generic:
                foreach (var child in generic.Children) CollectReasoning(child, result);
                break;
        }
    }

    /// <summary>自检用：把当前会话滚到底部，截图才能看到最新的审批/提问卡片。</summary>
    public void ScrollSelectedToEndForCheck(int pid)
    {
        if (!_tabByPid.TryGetValue(pid, out var tab)) return;
        if (tab.Selected is null || !tab.Views.TryGetValue(tab.Selected, out var view)) return;

        // 两条路径都试：ScrollToEnd 依赖内部 offset 计算，而按内容高度直接设 offset 更直接。
        view.Scroll.ScrollToEnd();

        var extent = view.Scroll.Extent.Height;
        var viewport = view.Scroll.Viewport.Height;

        if (extent > viewport) view.Scroll.Offset = new Avalonia.Vector(0, extent - viewport);
    }

    /// <summary>
    /// 自检用：直接读回审批卡片上的文字，确认「到底要做什么」真的画到了界面上
    /// （而不只是存在于数据里）。
    /// </summary>
    public string DescribeApprovalCardForCheck(int pid)
    {
        if (!_tabByPid.TryGetValue(pid, out var tab)) return "(没有这个实例页)";
        if (tab.Selected is null || !tab.Views.TryGetValue(tab.Selected, out var view)) return "(没有选中会话)";

        var rows = new List<string>();
        CollectRows(view.MessageList, rows);

        // 审批卡片的固定顺序：标题行、详情块、按钮行。只挑出标题与详情两行。
        var title = rows.FirstOrDefault(r => r.StartsWith("⚠ 需要审批", StringComparison.Ordinal));
        var index = title is null ? -1 : rows.IndexOf(title);
        var detail = index >= 0 && index + 1 < rows.Count ? rows[index + 1] : "";

        return $"title=\"{title}\"" + Environment.NewLine +
               $"detail=\"{detail}\"" + Environment.NewLine +
               $"detailShown={!string.IsNullOrWhiteSpace(detail)}";
    }

    /// <summary>自检用：是否有可用的中继登录态（不触发浏览器）。</summary>
    public Task<bool> CanAutoRelayAsync() => _host.CanAutoConnectRelayAsync();

    /// <summary>
    /// 自检用：塞一个带 3 个会话的假实例，验证「一个实例内的会话是多个 tab」。
    /// 用固定 pid，重复调用只会覆盖同一份数据。
    /// </summary>
    public void InjectFakeConversationsForCheck()
    {
        var instance = new IdeInstance(999999, "pipe://check", "check", @"f:\github\aitools\check", DateTimeOffset.Now, true);

        _model.MarkConnected(instance, true);

        var samples = new (string Id, string Title)[]
        {
            ("check-a", "会话 A：多标签"),
            ("check-b", "会话 B：切换"),
            ("check-c", "会话 C：分隔线")
        };

        // 先登记会话标题（真实数据由 IDE 的 conversation/list 提供），再灌消息。
        _model.SetConversations(instance, samples);

        foreach (var (id, _) in samples)
        {
            _model.UpsertMessage(instance, id, id + "-1", "user", "问题 " + id, false);
            _model.UpsertMessage(instance, id, id + "-2", "assistant", "回答 " + id, false);
        }

        _renderedRevision = -1;
        SafeRefresh();
    }

    /// <summary>自检用：注入一条待审批（带工具调用详情），验证卡片显示了「到底要做什么」。</summary>
    public void InjectFakeApprovalForCheck(int pid, string conversationId, string requestId, string detail)
    {
        var instance = new IdeInstance(pid, "pipe://check", "check", @"f:\github\aitools\check", DateTimeOffset.Now, true);

        // 详情走真实路径：先当作工具调用参数解析出来，再按 requestId 反查。
        var quotedId = System.Text.Json.JsonSerializer.Serialize(requestId);
        var quotedCommand = System.Text.Json.JsonSerializer.Serialize(detail);

        var content = System.Text.Json.Nodes.JsonNode.Parse(
            "[{\"type\":\"tool-call\",\"tool\":{\"id\":" + quotedId + ",\"name\":\"PowerShell\",\"args\":{\"command\":" + quotedCommand + "}}}]")!;

        _model.UpsertMessage(
            instance, conversationId, "approval-seed", "assistant", "",
            false,
            MessageParts.Parse(content),
            MessageParts.ExtractToolDetails(content));

        _model.ApplyState(instance, conversationId, "running", false,
            [new ApprovalSnapshot(requestId, "PowerShell",
                [
                    new OptionSnapshot("allow_once", "允许", "allow_once"),
                    new OptionSnapshot("reject_once", "拒绝", "reject_once")
                ])],
            [], null);

        _renderedRevision = -1;
        SafeRefresh();
    }

    /// <summary>自检用：给某个会话塞一个「上下文超限、等重试」的状态，验证错误条显示出来。</summary>
    public void InjectFakeErrorForCheck(int pid, string conversationId, string? error)
    {
        if (!_tabByPid.TryGetValue(pid, out _)) return;

        var instance = new IdeInstance(pid, "pipe://check", "check", @"f:\github\aitools\check", DateTimeOffset.Now, true);

        _model.ApplyState(instance, conversationId, error is null ? "idle" : "error", false, [], [], error);

        _renderedRevision = -1;
        SafeRefresh();
    }

    /// <summary>自检用：读回某个会话页的错误条状态。</summary>
    public string DescribeErrorBannerForCheck(int pid)
    {
        if (!_tabByPid.TryGetValue(pid, out var tab)) return "(没有这个实例页)";
        if (tab.Selected is null || !tab.Views.TryGetValue(tab.Selected, out var view)) return "(没有选中会话)";

        var text = view.ErrorBanner.Child is Label label ? label.Text : "";

        return $"visible={view.ErrorBanner.IsVisible} header=\"{view.Item.Header}\" banner=\"{text}\"";
    }

    /// <summary>
    /// 自检用：从模型里删掉一个会话，验证会话标签页也跟着消失。
    /// 这是「IDE 里关掉会话 → 界面同步」的可见那一半；判断哪该删由 <see cref="ConversationSync"/> 负责。
    /// </summary>
    public void RemoveFakeConversationForCheck(string conversationId)
    {
        var instance = new IdeInstance(999999, "pipe://check", "check", @"f:\github\aitools\check", DateTimeOffset.Now, true);

        _model.RemoveConversation(instance, conversationId);

        _renderedRevision = -1;
        SafeRefresh();
    }

    /// <summary>自检用：界面是否真的按数据渲染出了标签页与消息。</summary>
    public string Describe()
    {
        var snapshot = _model.Snapshot();
        var lines = new List<string>
        {
            $"revision={snapshot.Revision} rendered={_renderedRevision}",
            $"instances={snapshot.Instances.Count}",
            $"tabs={_tabs.Items.Count}",
            $"status={_status.Text}"
        };

        foreach (var (pid, tab) in _tabByPid)
        {
            var instance = snapshot.Instances.FirstOrDefault(i => i.Pid == pid);
            var conversation = instance?.Conversations.FirstOrDefault(c => c.Id == tab.Selected);
            var view = tab.Selected is not null && tab.Views.TryGetValue(tab.Selected, out var found) ? found : null;

            lines.Add($"tab[{pid}] header=\"{tab.HeaderText}\" convTabs={tab.Conversations.Items.Count} " +
                      $"messages={view?.MessageList.Children.Count ?? 0} " +
                      $"modelMessages={conversation?.Messages.Count ?? 0} " +
                      $"selected={(conversation is null ? "(none)" : conversation.Title)} " +
                      $"pending={(conversation?.Pending.Count ?? 0)}");
        }

        lines.Add($"toolbar.orientation={_toolbar.Orientation} children={_toolbar.Children.Count}");
        lines.Add($"toolbar.bounds={Fmt(_toolbar.Bounds)} desired={Fmt(_toolbar.DesiredSize)}");

        if (_owner is not null) lines.Add($"window.size={_owner.Bounds.Width:0}x{_owner.Bounds.Height:0}");

        foreach (var (pid, tab) in _tabByPid)
        {
            if (tab.Selected is null || !tab.Views.TryGetValue(tab.Selected, out var view)) continue;

            lines.Add($"tab[{pid}].messageArea={Fmt(view.Scroll.Bounds)} desired={Fmt(view.Scroll.DesiredSize)}");
        }

        lines.Add($"theme.fontSize={DeskTheme.FontSize} small={DeskTheme.FontSizeSmall} baseHeight={DeskTheme.BaseControlHeight}");
        lines.Add($"autoContinue={_settings.AutoContinue} autoLine={_autoLine.Text}");

        // 真实渲染结果：直接读回界面上的每行文字，确认过滤对显示生效（而不只是数据层干净）。
        foreach (var (pid, tab) in _tabByPid.Take(1))
        {
            if (tab.Selected is null || !tab.Views.TryGetValue(tab.Selected, out var view)) continue;

            var rows = new List<string>();
            CollectRows(view.MessageList, rows);

            lines.Add($"render[{pid}] rows={rows.Count} separators={view.MessageList.Children.OfType<Divider>().Count()}");

            foreach (var row in rows.Take(24))
            {
                lines.Add("  | " + Shorten(row, 100));
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>自检用：主题令牌是否真的取到了 Fluent 2 资源（而不是兜底色）。</summary>
    public string DescribeTheme()
    {
        var lines = new List<string>();

        foreach (var key in new[]
                 {
                     "TextFillColorSecondaryBrush", "CardBackgroundFillColorDefaultBrush",
                     "CardStrokeColorDefaultBrush", "AccentFillColorDefaultBrush",
                     "SubtleFillColorSecondaryBrush", "LayerFillColorDefaultBrush"
                 })
        {
            var found = false;
            object? value = null;

            if (Application.Current is { } app)
            {
                found = app.TryFindResource(key, out value);
            }

            lines.Add($"{key} found={found} value={(value as IBrush)?.ToString() ?? "(null)"}");
        }

        lines.Add($"accent={DeskTheme.Accent}  card={DeskTheme.CardBackground}  stroke={DeskTheme.CardStroke}");
        lines.Add($"muted={DeskTheme.TextSecondary}  window={DeskTheme.WindowBackground}");
        lines.Add($"window.background={(_owner?.Background as IBrush)?.ToString() ?? "(null)"}");
        lines.Add($"window.size={(int)(_owner?.Width ?? 0)}x{(int)(_owner?.Height ?? 0)}");

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// 自检用：把当前窗口离屏渲染成 PNG，用来肉眼核对 Fluent 2 的实际观感。
    /// 走 Avalonia 自己的 RenderTargetBitmap，不依赖外部截图工具。
    /// </summary>
    public string SaveScreenshot(string path)
    {
        if (_owner is not { } window) return "没有窗口";

        var width = (int)Math.Round(window.Bounds.Width);
        var height = (int)Math.Round(window.Bounds.Height);

        if (width <= 0 || height <= 0) return $"窗口尺寸无效 {width}x{height}";

        try
        {
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(
                new Avalonia.PixelSize(width, height),
                new Avalonia.Vector(96, 96));

            bitmap.Render(window);
            bitmap.Save(path, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());

            return $"ok {width}x{height} -> {path}";
        }
        catch (Exception error)
        {
            return "失败：" + error.Message;
        }
    }

    /// <summary>把标签页里的文字按出现顺序捞出来，一行一条，供自检核对。</summary>
    private static void CollectRows(Control element, List<string> rows)
    {
        if (element is Label label)
        {
            if (!string.IsNullOrWhiteSpace(label.Text)) rows.Add(label.Text.Replace('\n', ' '));
            return;
        }

        if (element is Panel panel)
        {
            foreach (var child in panel.Children) CollectRows(child, rows);
            return;
        }

        // 消息现在包在 Card(Border) 里，必须继续往里走，否则读回的文字是空的。
        if (element is Decorator decorator && decorator.Child is { } inner)
        {
            CollectRows(inner, rows);
        }
    }

    /// <summary>
    /// 统计按钮数量（提问的 A/B/C 选项就是按钮）。
    /// 文字读不回来：Avalonia 的 Button.Content 是 object，可能被模板包装，
    /// 所以这里只核对数量，选项文字的正确性由 --questioncheck 在数据层验证。
    /// </summary>
    private static int CountButtons(Control element)
    {
        var count = element is Button ? 1 : 0;

        if (element is Panel panel)
        {
            foreach (var child in panel.Children) count += CountButtons(child);
            return count;
        }

        // 提问卡片也可能被包在 Card 里。
        if (element is Decorator decorator && decorator.Child is { } inner) count += CountButtons(inner);

        return count;
    }

    private static string Fmt(Size size) => $"{size.Width:0}x{size.Height:0}";

    private static string Fmt(Rect rect) => $"{rect.Width:0}x{rect.Height:0}@{rect.X:0},{rect.Y:0}";

    /// <summary>
    /// 消息时间：当天只显示时分秒，跨天补上日期——聊天记录里满屏重复今天的日期纯属噪音。
    /// </summary>
    private static string TimeText(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        var now = DateTimeOffset.Now;

        return local.Date == now.Date
            ? local.ToString("HH:mm:ss")
            : local.ToString("MM-dd HH:mm");
    }

    private static string Shorten(string text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var flat = text.Replace("\r", "").Trim();
        return flat.Length <= max ? flat : flat[..max] + "…";
    }

    /// <summary>一个实例的标签页控件与状态；控件复用，避免刷新时丢输入与选中。</summary>
    private sealed class InstanceTab
    {
        public InstanceTab(int pid, TabControl conversations, TextBox input)
        {
            Pid = pid;
            Conversations = conversations;
            Input = input;
        }

        public int Pid { get; }

        /// <summary>标签头文字。赋值后要同步到 <see cref="Item"/>.Header，模板显示的是那个。</summary>
        public string HeaderText { get; set; } = "IDE";

        public TabItem Item { get; set; } = null!;

        /// <summary>会话标签页（页内一层）。</summary>
        public TabControl Conversations { get; }

        /// <summary>会话 id → 该会话页的控件。键顺序与 <see cref="Order"/> 一致。</summary>
        public Dictionary<string, ConversationView> Views { get; } = new(StringComparer.Ordinal);

        /// <summary>会话 id 的顺序，用来把标签索引换算成会话 id。</summary>
        public List<string> Order { get; } = [];

        public TextBox Input { get; }
        public string? Selected { get; set; }

        /// <summary>程序化切换选中项时为 true，避免 SelectionChanged 反过来又触发一次刷新。</summary>
        public bool SuppressSelection { get; set; }
    }

    /// <summary>一个会话页：标签头 + 自己的消息区（各自独立滚动）。</summary>
    private sealed class ConversationView
    {
        public ConversationView(string id, TabItem item, StackPanel messageList, ScrollViewer scroll, Border errorBanner)
        {
            Id = id;
            Item = item;
            MessageList = messageList;
            Scroll = scroll;
            ErrorBanner = errorBanner;
        }

        public string Id { get; }
        public TabItem Item { get; }

        /// <summary>标签头文字；赋值后要同步到 <see cref="Item"/>.Header。</summary>
        public string HeaderText { get; set; } = "会话";

        public StackPanel MessageList { get; }
        public ScrollViewer Scroll { get; }

        /// <summary>顶部的错误条（这一轮异常时显示原因与「去重试」提示）。</summary>
        public Border ErrorBanner { get; }

        /// <summary>
        /// 上次渲染的内容形状（行数 + 最后一行签名 + 审批/提问数）。
        /// 只有形状变了才考虑滚到底，否则每轮定时刷新都会打断用户往回翻。
        /// </summary>
        public string LastShape { get; set; } = "";

        /// <summary>
        /// 是否在底部跟随最新内容。默认 true：首次打开、切到新会话都直接落在最下面。
        /// 用户往上翻时置 false，自己滚回底部后自动恢复。
        /// </summary>
        public bool WantBottom { get; set; } = true;

        /// <summary>正在由代码设置滚动位置；此时收到的 ScrollChanged 不算用户操作。</summary>
        public bool ApplyingScroll { get; set; }

        /// <summary>
        /// 已展开的思考块，key = <c>messageId|片段下标</c>。
        /// 必须存在视图上：流式输出会反复重建同一行，状态跟着控件走会立刻丢。
        /// </summary>
        public HashSet<string> ExpandedReasoning { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// 已渲染的消息行，顺序与 <see cref="MessageList"/> 里的一致。
        /// Markdown 解析和控件树构建都不便宜（三十二条要三百多毫秒），
        /// 而流式输出时每次刷新只有最后一条在变，前面的按签名原样留着。
        /// </summary>
        public List<(string Id, string Signature, Control View)> Rows { get; } = [];
    }
}
