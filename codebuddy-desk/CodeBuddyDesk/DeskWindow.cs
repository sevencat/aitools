using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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

    private readonly Label _status = new Label().Text("启动中…");

    private readonly OctopusHostRunner _host;
    private readonly Label _hostLine = new Label().Text("Octopus：未启动");
    private readonly Button _hostButton = new Button().Content("启动 Octopus");
    private readonly Button _relayButton = new Button().Content("连中继");
    private readonly Button _qrButton = new Button().Content("手机扫码配对");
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

        _hostButton.Content(_host.IsRunning ? "停止主机" : "启动主机");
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

        window.Icon = LoadAppIcon();
        ApplyTabStyles(window);

        window.Opened += (_, _) => Start();
        _owner = window;
        return window;
    }

    /// <summary>
    /// 两层标签页的样式。标签页的 class（instance / conversation）在创建 TabItem 时打上，
    /// 这里只管外观，不碰行为。
    /// </summary>
    private static void ApplyTabStyles(Window window)
    {
        // 两层标签页要能一眼看出从属关系：
        //   实例层 = 主层级（大一号、加粗、留白多，选中转主题蓝）；
        //   会话层 = 次级（小一号、紧凑、灰字，选中转主题蓝并加粗）。
        var accent = new SolidColorBrush(Color.Parse("#1F6FEB"));
        var muted = new SolidColorBrush(Color.Parse("#5A6472"));

        window.Styles.Add(new Style(x => x.OfType<TabItem>().Class("instance"))
        {
            Setters =
            {
                new Setter(TemplatedControl.FontSizeProperty, 15.0),
                new Setter(TemplatedControl.FontWeightProperty, FontWeight.SemiBold),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(14, 7)),
                new Setter(TemplatedControl.MinHeightProperty, 34.0),
                new Setter(Layoutable.MarginProperty, new Thickness(0, 0, 4, 0)),
            }
        });

        window.Styles.Add(new Style(x => x.OfType<TabItem>().Class("instance").Class(":selected"))
        {
            Setters = { new Setter(TemplatedControl.ForegroundProperty, accent) }
        });

        window.Styles.Add(new Style(x => x.OfType<TabItem>().Class("conversation"))
        {
            Setters =
            {
                new Setter(TemplatedControl.FontSizeProperty, DeskTheme.FontSizeSmall),
                new Setter(TemplatedControl.ForegroundProperty, muted),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(10, 4)),
                new Setter(TemplatedControl.MinHeightProperty, 26.0),
                new Setter(Layoutable.MarginProperty, new Thickness(0, 0, 2, 0)),
            }
        });

        window.Styles.Add(new Style(x => x.OfType<TabItem>().Class("conversation").Class(":selected"))
        {
            Setters =
            {
                new Setter(TemplatedControl.ForegroundProperty, accent),
                new Setter(TemplatedControl.FontWeightProperty, FontWeight.SemiBold),
            }
        });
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
                new Label().Text("空闲时自动继续（bd ready 有任务就发「继续」）").Bold(),
                new StackPanel()
                    .Orientation(Orientation.Horizontal)
                    .Spacing(6)
                    .Children(
                        new Button().Content(_settings.AutoContinue ? "当前：开（点此关闭）" : "当前：关（点此开启）")
                            .OnClick(() =>
                            {
                                _settings.SetAutoContinue(!_settings.AutoContinue);
                                _nameHint.Text(_settings.AutoContinue
                                    ? "已开启：会话空闲 20 秒且 bd ready 有任务时会自动继续（每小时最多 10 次）"
                                    : "已关闭：不会自动给 agent 发指令");
                                dialog.Close();
                                SafeRefresh();
                            })),
                new Label().Text("同一批任务催 3 次仍无进展会自动停下，等 bd ready 变化。"),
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
        RefreshInstances();

        var timer = new DispatcherTimer().IntervalMs(250).OnTick(SafeRefresh);
        timer.Start();

        // 每 5 秒评估一次「空闲且 bd ready 有任务」；bd 本身有缓存，不会每 5 秒起进程。
        var autoTimer = new DispatcherTimer().IntervalMs(5000).OnTick(() => AppLog.Run("auto-continue", AutoContinueTickAsync));
        autoTimer.Start();

        if (_settings.AutoStart) AppLog.Run("auto-start", AutoStartHostAsync);
    }

    /// <summary>
    /// 自动继续：某个实例的当前会话空闲下来、且它的工作目录里 <c>bd ready</c> 还有任务，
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

            // 没空闲就别去起 bd 进程，省得白跑。
            IReadOnlyList<BeadsIssue> ready = [];
            string? bdError = null;

            if (idle) ready = BeadsReady.Query(instance.Cwd, out bdError);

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

            var suffix = bdError is null ? "" : $"（bd：{Shorten(bdError, 40)}）";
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

    private void RefreshInstances()
    {
        foreach (var connection in _connections)
        {
            // 即发即忘的 Dispose 也会抛（管道已关闭等），必须单个兜住，否则一个实例拖垮整轮刷新。
            AppLog.Run("dispose-connection", async () => await connection.DisposeAsync());
        }

        _connections.Clear();

        try
        {
            foreach (var instance in IdeInstanceScanner.ScanAlive())
            {
                var connection = new IdeConnection(instance, _model);
                connection.Start();
                _connections.Add(connection);
            }
        }
        catch (Exception error)
        {
            AppLog.Error("scan", error, "扫描 IDE 实例失败");
        }

        _renderedRevision = -1;
        SafeRefresh();
    }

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
        var conversations = new TabControl();

        var statusLine = new Label().Text("");
        var input = new TextBox();

        var headerLabel = new Label().Text("IDE").Bold();
        var tab = new InstanceTab(pid, headerLabel, statusLine, conversations, input);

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
                        new Button().Content("发送").OnClick(() => AppLog.Run("send", () => SendAsync(tab))),
                        new Button().Content("停止").OnClick(() => AppLog.Run("cancel", () => CancelAsync(tab)))));

        // 会话层用一层浅底色框起来：和第二层标签一起，把「同一个实例下的会话」圈成一组。
        var conversationFrame = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(10, 0, 0, 0)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 4, 6, 6),
            Child = conversations,
        };

        var body = new DockPanel();
        body.LastChildFill = true;

        statusLine.Margin = new Thickness(0, 0, 0, 6);
        inputBar.Margin = new Thickness(0, 6, 0, 0);

        DockPanel.SetDock(statusLine, Dock.Top);
        DockPanel.SetDock(inputBar, Dock.Bottom);

        // 标签页吃掉剩余高度，输入框贴底（LastChildFill 只对最后一个子元素生效，顺序不能换）。
        body.Children(statusLine, inputBar, conversationFrame);

        tab.Item = new TabItem { Header = headerLabel, Content = body, Classes = { "instance" } };
        return tab;
    }

    private void UpdateTab(InstanceTab tab, InstanceSnapshot instance)
    {
        var waiting = instance.Conversations.Count(c => c.Waiting);
        tab.HeaderLabel.Text(waiting > 0
            ? $"{instance.Label}  ⚠{waiting}"
            : instance.Label);

        tab.StatusLine.Text(instance.Connected
            ? $"● 已连接 · {Shorten(instance.Cwd, 40)} · {instance.Conversations.Count} 个对话"
            : $"○ 未连接 · {instance.LastError}");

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
                view.HeaderLabel.Text(Shorten(conversation.Title, 18) + badge);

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
            Content = messageList,
        };

        var header = new Label().Text("会话").Bold();

        var item = new TabItem { Header = header, Content = scroll, Classes = { "conversation" } };

        return new ConversationView(conversationId, item, header, messageList, scroll);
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
            var row = MessageView(message);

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
    }

    /// <summary>
    /// 一条消息 → 若干行。片段分开渲染，像聊天记录那样：
    /// 正文正常显示；思考只留「深度思考」一行；工具调用是一行灰色摘要。
    /// </summary>
    private Control MessageView(MessageSnapshot message)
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

        foreach (var part in segments)
        {
            row.Add(PartView(part));
        }

        return row;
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
    private static Control PartView(MessagePart part) => part.Kind switch
    {
        // 思考不展开正文：一展开就把真正的进展挤出屏幕。用加粗小标题代替图标，免得字体缺字形变方块。
        MessagePart.KindThinking => new Label().Text("· " + part.Text).Bold().Wrap(),

        // 工具调用压成一行，前面加个记号，和正文区分开。
        MessagePart.KindTool => new Label().Text("· " + Shorten(part.Text, 120)).Wrap(),

        // 正文按 Markdown 渲染：回复里标题、列表、代码块、表格很常见，纯文本会把这些记号原样堆出来。
        // 4000 字符上限只是防超长输出把一次布局拖死，正常回复远到不了。
        _ => MarkdownView(Shorten(part.Text, 4000))
    };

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
        var row = new StackPanel().Spacing(4).Children(
            new Label().Text("⚠ 需要审批：" + approval.Title).Bold());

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
                _hostButton.Content("启动 Octopus");
            }
            else
            {
                await _host.StartAsync();
                _hostButton.Content("停止 Octopus");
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
        _hostButton.Content("停止 Octopus");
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
            $"tabHeaders=[{string.Join(" | ", tab.Order.Select(id => tab.Views[id].HeaderLabel.Text))}]",
            $"selectedIndex={tab.Conversations.SelectedIndex}",
            $"selectedId={tab.Selected}"
        };

        if (tab.Selected is not null && tab.Views.TryGetValue(tab.Selected, out var view))
        {
            lines.Add($"separators={view.MessageList.Children.OfType<Divider>().Count()} children={view.MessageList.Children.Count}");

            var rows = new List<string>();
            CollectRows(view.MessageList, rows);

            foreach (var row in rows.Take(8)) lines.Add("  | " + Shorten(row, 60));

            // 提问的选项是按钮：单选 3 个（A/B/C）+ 自由输入的「提交」1 个。
            var buttons = CountButtons(view.MessageList);

            if (buttons > 0) lines.Add($"  buttons={buttons}");
        }

        return string.Join(Environment.NewLine, lines);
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

            lines.Add($"tab[{pid}] header=\"{tab.HeaderLabel.Text}\" convTabs={tab.Conversations.Items.Count} " +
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
        }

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
        public InstanceTab(int pid, Label headerLabel, Label statusLine, TabControl conversations, TextBox input)
        {
            Pid = pid;
            HeaderLabel = headerLabel;
            StatusLine = statusLine;
            Conversations = conversations;
            Input = input;
        }

        public int Pid { get; }
        public Label HeaderLabel { get; }
        public TabItem Item { get; set; } = null!;
        public Label StatusLine { get; }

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
        public ConversationView(string id, TabItem item, Label headerLabel, StackPanel messageList, ScrollViewer scroll)
        {
            Id = id;
            Item = item;
            HeaderLabel = headerLabel;
            MessageList = messageList;
            Scroll = scroll;
        }

        public string Id { get; }
        public TabItem Item { get; }
        public Label HeaderLabel { get; }
        public StackPanel MessageList { get; }
        public ScrollViewer Scroll { get; }

        /// <summary>
        /// 已渲染的消息行，顺序与 <see cref="MessageList"/> 里的一致。
        /// Markdown 解析和控件树构建都不便宜（三十二条要三百多毫秒），
        /// 而流式输出时每次刷新只有最后一条在变，前面的按签名原样留着。
        /// </summary>
        public List<(string Id, string Signature, Control View)> Rows { get; } = [];
    }
}
