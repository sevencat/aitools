using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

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

    private Window? _owner;

    private readonly TabControl _tabs = new TabControl();
    private readonly Dictionary<int, InstanceTab> _tabByPid = new();
    private StackPanel _toolbar = new StackPanel();

    private long _renderedRevision = -1;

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

        _nameHint.Text(AppPaths.Description);
    }

    public Window Build()
    {
        // 手机竖屏那种尺寸：窄、高，输入框贴底，中间消息区自动撑满剩余空间。
        _nameBox.Text(_settings.DisplayName);

        _hostButton.Content(_host.IsRunning ? "停止主机" : "启动主机");
        _relayButton.Content("连中继");

        // 用 WrapPanel：窗口再窄也只是换行，不会把按钮挤没。
        _toolbar = new StackPanel()
            .Orientation(Orientation.Horizontal)
            .Spacing(6)
            .Children(
                new Button().Content("刷新").OnClick(RefreshInstances),
                _hostButton,
                _relayButton,
                _qrButton,
                new Button().Content("更多").OnClick(ShowMoreMenu));

        var statusBar = new StackPanel()
            .Spacing(4)
            .Children(_status, _hostLine, _relayLine, _nameHint, _pairing);

        var root = new DockPanel().Spacing(8);
        root.LastChildFill = true;

        var toolbar = _toolbar;
        var statusPanel = statusBar;
        var tabs = _tabs;

        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(statusPanel, Dock.Top);

        // 标签页作为最后一个子元素吃掉剩余高度，输入框在每页底部贴底。
        root.Children(toolbar, statusPanel, tabs);

        var window = new Window()
            .Title("CodeBuddy Desk")
            .Resizable(430, 880)
            .Padding(10)
            .Content(root);

        window.Icon = LoadAppIcon();

        window.Loaded += Start;
        _owner = window;
        return window;
    }

    /// <summary>窗口图标：嵌在程序里的 app.ico（同一份也作为 exe 图标）。</summary>
    private static IconSource? LoadAppIcon()
    {
        try
        {
            return IconSource.FromResource(typeof(DeskWindow).Assembly, "app.ico");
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
                        new Button().Content("退出").OnClick(Application.Shutdown)),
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

        if (_settings.AutoStart) AppLog.Run("auto-start", AutoStartHostAsync);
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

    private void RefreshHostAndRelayLines()
    {
        // 窄窗口里一行能放的字很少，状态行只留结论，细节在二维码/更多里。
        _hostLine.Text(_host.IsRunning
            ? $"主机：运行中 · 端口 {_host.Port}"
            : "主机：未启动");

        if (!string.IsNullOrEmpty(_host.RelaySignInUrl))
        {
            _relayLine.Text($"中继登录：浏览器里输入 {_host.RelaySignInCode}");
        }
        else if (_host.RelayOnline)
        {
            _relayLine.Text("中继：已上线（手机可连）");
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

            for (var i = 0; i < _tabs.Tabs.Count; i++)
            {
                if (ReferenceEquals(_tabs.Tabs[i], stale.Item))
                {
                    index = i;
                    break;
                }
            }

            if (index >= 0) _tabs.RemoveTabAt(index);

            _tabByPid.Remove(pid);
        }

        foreach (var instance in snapshot.Instances)
        {
            if (!_tabByPid.TryGetValue(instance.Pid, out var tab))
            {
                tab = CreateTab(instance.Pid);
                _tabByPid[instance.Pid] = tab;
                _tabs.AddTab(tab.Item);
            }

            UpdateTab(tab, instance);
        }
    }

    private InstanceTab CreateTab(int pid)
    {
        var sessionList = new StackPanel().Spacing(3);

        // 会话列表在手机上不该抢空间：限高后可滚。
        var sessionScroll = new ScrollViewer().Height(96).Content(sessionList);

        var messageList = new StackPanel().Spacing(8);
        var messageScroll = new ScrollViewer().Content(messageList);

        // 会话标题用比正文大一档的字号（全局默认是 14）。
        var title = new Label().Text("(未选择会话)").FontSize(16).Bold();
        var statusLine = new Label().Text("");

        var input = new TextBox();

        var headerLabel = new Label().Text("IDE").Bold();
        var tab = new InstanceTab(pid, headerLabel, title, statusLine, sessionList, messageList, messageScroll, input);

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

        var header = new StackPanel()
            .Spacing(4)
            .Children(
                statusLine,
                new Label().Text("会话").Bold(),
                sessionScroll,
                title);

        var body = new DockPanel().Spacing(6);
        body.LastChildFill = true;

        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(inputBar, Dock.Bottom);

        // 输入框贴底、消息区吃掉剩余高度（原来固定 470 高，窗口变小就溢出）。
        body.Children(header, inputBar, messageScroll);

        tab.Item = new TabItem { Header = headerLabel, Content = body };
        return tab;
    }

    private void UpdateTab(InstanceTab tab, InstanceSnapshot instance)
    {
        var waiting = instance.Conversations.Count(c => c.Waiting);
        tab.HeaderLabel.Text(waiting > 0
            ? $"{instance.Label}  ⚠{waiting}"
            : instance.Label);

        tab.StatusLine.Text(instance.Connected
            ? $"● 已连接 · {instance.Cwd} · {instance.Conversations.Count} 个对话"
            : $"○ 未连接 · {instance.LastError}");

        // 选中会话失效时退回第一个。
        if (tab.Selected is null || instance.Conversations.All(c => c.Id != tab.Selected))
        {
            tab.Selected = instance.Conversations.FirstOrDefault()?.Id;
        }

        RebuildSessions(tab, instance);
        RebuildMessages(tab, instance);
    }

    private void RebuildSessions(InstanceTab tab, InstanceSnapshot instance)
    {
        tab.SessionList.Clear();

        if (instance.Conversations.Count == 0)
        {
            tab.SessionList.Add(new Label().Text("（这个实例还没有对话）"));
            return;
        }

        foreach (var conversation in instance.Conversations)
        {
            var badge = conversation.Waiting ? $"  ⚠ 待审批 {conversation.Pending.Count}" : "";
            var mark = conversation.Id == tab.Selected ? "▶ " : "   ";
            var label = $"{mark}{Shorten(conversation.Title, 40)}{badge}   [{conversation.Activity}]";

            var id = conversation.Id;

            tab.SessionList.Add(new Button()
                .Content(label)
                .OnClick(() =>
                {
                    tab.Selected = id;
                    _renderedRevision = -1;
                    Refresh();
                }));
        }
    }

    private void RebuildMessages(InstanceTab tab, InstanceSnapshot instance)
    {
        tab.MessageList.Clear();

        var conversation = instance.Conversations.FirstOrDefault(c => c.Id == tab.Selected);

        if (conversation is null)
        {
            tab.Title.Text("(未选择会话)");
            return;
        }

        tab.Title.Text($"{conversation.Title}   [{conversation.Activity}]{(conversation.HasInflight ? " 运行中" : "")}");

        // 消息按 32 条上限裁剪；未处理的审批单独成段，不受上限影响。
        foreach (var message in conversation.Messages)
        {
            tab.MessageList.Add(MessageView(message));
        }

        if (conversation.Pending.Count > 0)
        {
            tab.MessageList.Add(new Label().Text($"待审批（{conversation.Pending.Count}）").Bold());

            foreach (var approval in conversation.Pending)
            {
                tab.MessageList.Add(ApprovalView(tab, conversation.Id, approval));
            }
        }
    }

    private Element MessageView(MessageSnapshot message)
    {
        var header = message.Role switch
        {
            "user" => "你",
            "tool" => "工具",
            _ => "CodeBuddy"
        };

        if (message.Streaming) header += " (输出中)";

        return new StackPanel()
            .Spacing(2)
            .Children(
                new Label().Text(header).Bold(),
                new Label().Text(Shorten(message.Text, 4000)));
    }

    private Element ApprovalView(InstanceTab tab, string conversationId, ApprovalSnapshot approval)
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

    // ------------------------------------------------------------------ 操作

    private IdeConnection? ConnectionFor(int pid) => _connections.FirstOrDefault(c => c.Instance.Pid == pid);

    private async Task SendAsync(InstanceTab tab)
    {
        if (tab.Selected is not { } conversationId) return;

        var text = tab.Input.Text;
        if (string.IsNullOrWhiteSpace(text)) return;

        if (ConnectionFor(tab.Pid) is not { } connection) return;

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

        if (_owner is not null) dialog.ShowDialog(_owner);
        else dialog.Show();
    }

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
        Application.Current.Dispatcher.BeginInvoke(() => throw new InvalidOperationException("UI 线程自检异常"));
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

    /// <summary>自检用：是否有可用的中继登录态（不触发浏览器）。</summary>
    public Task<bool> CanAutoRelayAsync() => _host.CanAutoConnectRelayAsync();

    /// <summary>自检用：界面是否真的按数据渲染出了标签页与消息。</summary>
    public string Describe()
    {
        var snapshot = _model.Snapshot();
        var lines = new List<string>
        {
            $"revision={snapshot.Revision}",
            $"instances={snapshot.Instances.Count}",
            $"tabs={_tabs.Tabs.Count}",
            $"status={_status.Text}"
        };

        foreach (var (pid, tab) in _tabByPid)
        {
            var instance = snapshot.Instances.FirstOrDefault(i => i.Pid == pid);
            var conversation = instance?.Conversations.FirstOrDefault(c => c.Id == tab.Selected);

            lines.Add($"tab[{pid}] header=\"{tab.HeaderLabel.Text}\" sessions={tab.SessionList.Children.Count} " +
                      $"messages={tab.MessageList.Children.Count} " +
                      $"selected={(conversation is null ? "(none)" : conversation.Title)} " +
                      $"pending={(conversation?.Pending.Count ?? 0)}");
        }

        lines.Add($"toolbar.orientation={_toolbar.Orientation} children={_toolbar.Children.Count}");
        lines.Add($"toolbar.bounds={Fmt(_toolbar.Bounds)} desired={Fmt(_toolbar.DesiredSize)}");

        if (_owner is not null) lines.Add($"window.size={_owner.Bounds.Width:0}x{_owner.Bounds.Height:0}");

        foreach (var (pid, tab) in _tabByPid)
        {
            lines.Add($"tab[{pid}].messageArea={Fmt(tab.MessageScroll.Bounds)} desired={Fmt(tab.MessageScroll.DesiredSize)}");
        }

        var metrics = ThemeManager.DefaultMetrics;
        lines.Add($"theme.fontSize={metrics.FontSize} small={metrics.FontSizeSmall} baseHeight={metrics.BaseControlHeight}");

        return string.Join(Environment.NewLine, lines);
    }

    private static string Fmt(Size size) => $"{size.Width:0}x{size.Height:0}";

    private static string Fmt(Rect rect) => $"{rect.Width:0}x{rect.Height:0}@{rect.X:0},{rect.Y:0}";

    private static string Shorten(string text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var flat = text.Replace("\r", "").Trim();
        return flat.Length <= max ? flat : flat[..max] + "…";
    }

    /// <summary>一个标签页的控件与状态；控件复用，避免刷新时丢输入与选中。</summary>
    private sealed class InstanceTab
    {
        public InstanceTab(int pid, Label headerLabel, Label title, Label statusLine, StackPanel sessionList,
            StackPanel messageList, ScrollViewer messageScroll, TextBox input)
        {
            Pid = pid;
            HeaderLabel = headerLabel;
            Title = title;
            StatusLine = statusLine;
            SessionList = sessionList;
            MessageList = messageList;
            MessageScroll = messageScroll;
            Input = input;
        }

        public int Pid { get; }
        public Label HeaderLabel { get; }
        public TabItem Item { get; set; } = null!;
        public Label Title { get; }
        public Label StatusLine { get; }
        public StackPanel SessionList { get; }
        public StackPanel MessageList { get; }
        public ScrollViewer MessageScroll { get; }
        public TextBox Input { get; }
        public string? Selected { get; set; }
    }
}
