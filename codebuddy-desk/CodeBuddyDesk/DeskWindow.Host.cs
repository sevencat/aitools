using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace CodeBuddyDesk;

public sealed partial class DeskWindow
{
    /// <summary>为 true 时弹窗一律非模态（自检用，避免对话框把检查流程卡死）。</summary>
    public static bool NonModalDialogs { get; set; }

    private Window CreateDialog(string title, double width, double height)
    {
        var options = new WindowOptions
        {
            Title = title,
            Size = new Size((float)width, (float)height),
            Resizable = false,
        };

        if (DeskApp.LoadAppIcon() is { } icon) options.Icon = icon;

        return new Window(options);
    }

    private void ShowDialogIn(Window dialog, Node content)
    {
        dialog.Content = content;
        dialog.Show();
    }

    private void ShowRelaySignInDialog(string url, string code)
    {
        var dialog = CreateDialog("中继登录", 440, 300);

        var panel = Ui.Box("desk-dialog desk-col",
            Ui.Txt("在这台电脑上确认一次登录，用手机端同一个账号。", "desk-bold"),
            Ui.Txt("浏览器里输入下面的验证码（已自动打开浏览器）："),
            Ui.Txt(code, "desk-tab-btn desk-bold"),
            Ui.Txt(url, "desk-muted"),
            Ui.Row(
                Ui.Btn("再开一次浏览器", () => OpenInBrowser(url)),
                Ui.Btn("关闭", dialog.Close)));

        ShowDialogIn(dialog, panel);
    }

    private void ShowRelaySettings()
    {
        var urlBox = Ui.Input(string.IsNullOrWhiteSpace(_settings.RelayUrl) ? OctopusHostRunner.DefaultRelayUrl : _settings.RelayUrl, _ => { }, "中继地址");
        var keyBox = Ui.Input(_settings.RelayAccessKey, _ => { }, "访问密钥");

        var dialog = CreateDialog("中继设置", 440, 360);

        var panel = Ui.Box("desk-dialog desk-col",
            Ui.Txt("中继地址", "desk-bold"),
            urlBox,
            Ui.Txt("访问密钥（自建中继填，官方中继留空）"),
            keyBox,
            Ui.Row(
                Ui.Btn("保存", () =>
                {
                    _settings.SetRelay(urlBox.Text, keyBox.Text);
                    _status = "中继设置已保存（改地址后重新点「连中继」生效）";
                    dialog.Close();
                    RequestInvalidate();
                }),
                Ui.Btn("取消", dialog.Close)));

        ShowDialogIn(dialog, panel);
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
            _status = "打不开浏览器：" + error.Message + " · 手动打开 " + url;
            RequestInvalidate();
        }
    }

    private async Task ShowQrDialogAsync()
    {
        if (!_host.IsRunning)
        {
            await ToggleHostAsync();
            if (!_host.IsRunning) return;
        }

        var dialog = CreateDialog("手机扫码配对", 460, 760);
        FuncComponent? panel = null;

        Node BuildPanel()
        {
            var link = _host.RefreshPairingLink();

            if (string.IsNullOrEmpty(link))
            {
                return Ui.Box("desk-dialog desk-col",
                    Ui.Txt("配对窗口没开或令牌已失效，稍后重试。"),
                    Ui.Btn("重试", () => panel?.Invalidate()));
            }

            var (source, pixels) = QrImage.Create(link, 300);

            return Ui.Box("desk-dialog desk-col",
                Ui.Txt("手机 Octopus 扫码，或复制下面的链接打开：", "desk-bold"),
                new Image { Source = source, Width = pixels, Height = pixels },
                Ui.Input(link, _ => { }, null, null, null, null, true),
                Ui.Row(
                    Ui.Btn("换个二维码", () => panel?.Invalidate()),
                    Ui.Btn("关闭", dialog.Close)),
                Ui.Txt("局域网：" + string.Join(" · ", _host.LanAddresses()), "desk-muted"),
                Ui.Txt(_host.RelayOnline
                    ? "中继已在线：手机在任何网络下都能连。"
                    : "中继未上线：手机需与本机同一局域网；跨网络请先点「连中继」。", "desk-muted"));
        }

        panel = new FuncComponent(BuildPanel);

        var scroll = Ui.Box("desk-scroll desk-grow", panel);
        scroll.ScrollController = new ScrollController();
        ShowDialogIn(dialog, Ui.Box("desk-root desk-col", scroll));
    }

    private void ShowMoreMenu()
    {
        var dialog = CreateDialog("设置", 900, 700);
        FuncComponent? panel = null;

        Node ToggleCard(string title, string description, bool enabled, Action toggle) =>
            Ui.Box("desk-settings-card",
                Ui.Box("desk-settings-item",
                    Ui.Box("desk-settings-label",
                        Ui.Txt(title, "desk-settings-name"),
                        Ui.Txt(description, "desk-settings-desc")),
                    Ui.Btn(enabled ? "已开启" : "已关闭", toggle, "desk-settings-toggle", accent: enabled)));

        void Apply(Action body)
        {
            body();
            SafeRefresh();
            RequestInvalidate();
            panel?.Invalidate();
        }

        Node BuildPanel()
        {
            var nameBox = Ui.Input(_nameValue, text => _nameValue = text, "例如 cbd-DESKTOP-XXXX", "desk-grow");

            var sessionCards = new List<Node?>();
            var instances = _model.Snapshot().Instances;

            foreach (var instance in instances)
            {
                var sessionKey = SessionKeys.For(instance);
                var key = sessionKey;
                var enabled = _sessionSettings.GetBool(key, SessionSettingKeys.AutoContinue, _settings.AutoContinue);
                var scope = string.IsNullOrWhiteSpace(instance.Cwd)
                    ? "未读到项目目录，按 pid 保存"
                    : instance.Cwd + " · 该目录下所有对话共用";

                sessionCards.Add(ToggleCard(
                    instance.Label + " · 自动继续",
                    scope,
                    enabled,
                    () => Apply(() =>
                    {
                        var next = !_sessionSettings.GetBool(key, SessionSettingKeys.AutoContinue, _settings.AutoContinue);
                        AppLog.Run("session-settings",
                            () => _sessionSettings.SetBoolAsync(key, SessionSettingKeys.AutoContinue, next));
                        _nameHint = next
                            ? $"已开启「{instance.Label}」的自动继续（该会话下的所有对话共用）"
                            : $"已关闭「{instance.Label}」的自动继续";
                    })));
            }

            if (sessionCards.Count == 0)
            {
                sessionCards.Add(Ui.Txt("当前没有检测到的 IDE 会话。", "desk-settings-desc"));
            }

            var globalCards = new List<Node?>
            {
                ToggleCard(
                    "自动继续默认值（全局，bds ready 有任务就发「继续」）",
                    "这是没有单独设置过的会话采用的默认值；可在下面按会话覆盖。",
                    _settings.AutoContinue,
                    () => Apply(() =>
                    {
                        _settings.SetAutoContinue(!_settings.AutoContinue);
                        _nameHint = _settings.AutoContinue
                            ? "已开启：默认自动继续（没有单独设置的会话都会沿用）"
                            : "已关闭：默认不发「继续」，仍可在下面按会话单独开启";
                    })),
                ToggleCard(
                    "启动时自动开主机并连中继",
                    "仅已登录或配置了访问密钥时生效，不会弹登录框；关闭后启动需手动连接。",
                    _settings.AutoStart,
                    () => Apply(() =>
                    {
                        _settings.SetAutoStart(!_settings.AutoStart);
                        _nameHint = _settings.AutoStart
                            ? "已开启：下次启动自动开主机并连中继"
                            : "已关闭：启动后需手动点「启动主机」与「连中继」";
                    })),
                ToggleCard(
                    "不向手机/中继发送详细过程（思考正文与工具调用明细）",
                    "思考只发「深度思考（N 字）」占位摘要，工具调用明细不发送；只影响远端，桌面端仍可展开查看完整过程。",
                    _settings.HideReasoningFromRemote,
                    () => Apply(() =>
                    {
                        _settings.SetHideReasoningFromRemote(!_settings.HideReasoningFromRemote);
                        _nameHint = _settings.HideReasoningFromRemote
                            ? "已开启：思考只发「深度思考（N 字）」占位摘要，工具调用明细不发送；桌面本地仍可查看完整过程"
                            : "已关闭：思考正文和工具调用明细会随会话一起发送到手机/中继";
                    })),
                ToggleCard(
                    "禁止电脑进入睡眠/休眠（保持常亮待机）",
                    "只阻止空闲自动睡眠/休眠，不阻止手动睡眠、合盖或关闭显示器。",
                    _settings.PreventSleep,
                    () => Apply(() =>
                    {
                        _settings.SetPreventSleep(!_settings.PreventSleep);
                        var applied = _settings.PreventSleep
                            ? PowerKeepAwake.Apply(true)
                            : PowerKeepAwake.Apply(false);

                        _nameHint = _settings.PreventSleep
                            ? applied
                                ? "已开启：程序运行期间阻止系统因空闲自动睡眠/休眠（屏幕仍可关闭，手动睡眠或合盖不受影响）"
                                : "开启失败：当前系统不支持或调用被拒绝，详见 log.txt"
                            : "已关闭：系统可按电源计划自动睡眠/休眠";
                    })),
                ToggleCard(
                    "定期清空回收站（每 1 分钟，永久删除）",
                    "程序运行期间每 1 分钟清空一次回收站，文件直接永久删除且无法恢复；系统不支持时详见 log.txt。",
                    _settings.EmptyRecycleBin,
                    () => Apply(() =>
                    {
                        _settings.SetEmptyRecycleBin(!_settings.EmptyRecycleBin);
                        _recycleBinFailed = false;
                        AppLog.Info("recycle-bin", _settings.EmptyRecycleBin
                            ? "定期清空回收站：开（每 1 分钟）"
                            : "定期清空回收站：关");

                        _nameHint = _settings.EmptyRecycleBin
                            ? "已开启：程序运行期间每 1 分钟清空一次回收站（文件永久删除，无法恢复）"
                            : "已关闭：不会自动清空回收站";
                    })),
                ToggleCard(
                    "写聊天调试日志到 BLite（每个会话/对话最近 1000 条）",
                    "开启后消息先进入内存队列，后台线程每 1 秒批量写入 session-settings.blite 并清理旧记录；关闭后停止写入。",
                    _settings.WriteChatLog,
                    () => Apply(() =>
                    {
                        _settings.SetWriteChatLog(!_settings.WriteChatLog);
                        _sessionSettings.ChatLogEnabled = _settings.WriteChatLog;
                        _nameHint = _settings.WriteChatLog
                            ? "已开启：聊天消息写入 BLite 的 chat_logs 表，按 session + chat 保留最近约 1000 条"
                            : "已关闭：不再写入聊天调试日志";
                    }))
            };

            var content = Ui.Box("desk-col",
                Ui.Box("desk-settings-card",
                    Ui.Txt("设备标识", "desk-settings-name"),
                    Ui.Txt("服务器与手机端看到的名字，修改后对下一次连接生效。", "desk-settings-desc"),
                    Ui.Box("desk-settings-inline",
                        nameBox,
                        Ui.Btn("保存标识", () => Apply(() =>
                        {
                            var name = _settings.Rename(nameBox.Text);
                            nameBox.Text = name;
                            _nameValue = name;
                            _nameHint = $"标识已改为「{name}」（服务器与手机端会看到这个名字，改动对下一次连接生效） · {AppPaths.Description}";
                            _renderedRevision = -1;
                        }), "desk-settings-toggle"))),
                Ui.Box("desk-settings-group",
                    Ui.Txt("全局设置（所有会话共用）", "desk-settings-group-title"),
                    Ui.Txt("例如是否向手机/中继发送详细过程、禁止睡眠等，对所有 IDE 会话生效。", "desk-settings-desc")),
                Ui.Box("desk-settings-grid", [.. globalCards]),
                Ui.Box("desk-settings-group",
                    Ui.Txt("按会话设置（保存在 BLite）", "desk-settings-group-title"),
                    Ui.Txt("会话按项目目录区分；同一会话下的所有对话共用同一份设置，未设置的会话沿用上面的全局默认值。", "desk-settings-desc")),
                Ui.Box("desk-settings-grid", [.. sessionCards]));

            var scroll = Ui.Box("desk-scroll desk-grow", content);
            scroll.ScrollController = new ScrollController();

            return Ui.Box("desk-dialog desk-col",
                Ui.Box("desk-settings-header",
                    Ui.Txt("设置", "desk-settings-title"),
                    Ui.Txt("这些选项只影响本机，改动立即生效且不关闭窗口。", "desk-settings-subtitle")),
                scroll,
                Ui.Divider(),
                Ui.Box("desk-settings-footer",
                    Ui.Btn("中继设置", ShowRelaySettings, "desk-btn-sm"),
                    Ui.Btn("配置目录", OpenConfigDirectory, "desk-btn-sm"),
                    Ui.Btn("清空日志", () => AppLog.Run("chat-log-clear", async () =>
                    {
                        var count = await _sessionSettings.ClearChatLogsAsync();
                        _chatLogCountLine = "调试日志：0 条";
                        _nameHint = $"已清空所有会话的聊天日志（{count} 条）";
                        RequestInvalidate();
                        panel?.Invalidate();
                    }), "desk-btn-sm"),
                    Ui.Spacer(),
                    Ui.Btn("退出", Ui.Shutdown, "desk-btn-sm"),
                    Ui.Btn("关闭", dialog.Close, "desk-btn-sm", accent: true)),
                Ui.Txt(AppPaths.Description, "desk-muted"));
        }

        panel = new FuncComponent(BuildPanel);
        ShowDialogIn(dialog, panel);
    }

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
            _nameHint = "打不开目录：" + error.Message;
            RequestInvalidate();
        }
    }

    // ------------------------------------------------------------------ 中继与 host

    private async Task ConnectRelayAsync()
    {
        if (_host.RelayOnline)
        {
            await _host.StopRelayAsync();
            _relayButtonText = "连中继";
            Refresh();
            RequestInvalidate();
            return;
        }

        if (!_host.IsRunning)
        {
            await ToggleHostAsync();
            if (!_host.IsRunning) return;
        }

        _relayLine = "中继连接中…";
        RequestInvalidate();

        var connecting = Task.Run(() => _host.ConnectRelayAsync());
        string? openedUrl = null;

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
            _relayLine = "中继失败：" + error.Message;
        }

        Refresh();
        RequestInvalidate();
    }

    private async Task ToggleHostAsync()
    {
        try
        {
            if (_host.IsRunning)
            {
                await _host.DisposeAsync();
                _hostButtonText = "启动";
            }
            else
            {
                await _host.StartAsync();
                _hostButtonText = "停止";
            }
        }
        catch (Exception error)
        {
            _hostLine = "Octopus 启动失败：" + error.Message;
        }

        _renderedRevision = -1;
        Refresh();
        RequestInvalidate();
    }

    public bool AutoStartEnabled => _settings.AutoStart;

    public async Task StartHostUnattendedAsync()
    {
        _host.AutoAllow = true;
        await _host.StartAsync();
        _hostButtonText = "停止";
        _renderedRevision = -1;
        Refresh();
        RequestInvalidate();
    }

    public async Task StartRelayUnattendedAsync()
    {
        await StartHostUnattendedAsync();
        await _host.ConnectRelayAsync();
        Refresh();
        RequestInvalidate();
    }

    public void ThrowOnUiThreadForCheck()
    {
        Ui.Post(() => throw new InvalidOperationException("UI 线程自检异常"));
    }

    private async Task AutoStartHostAsync()
    {
        try
        {
            if (!_host.IsRunning) await ToggleHostAsync();
            if (!_host.IsRunning) return;

            if (_host.RelayOnline) return;

            if (!await _host.CanAutoConnectRelayAsync())
            {
                _relayLine = "中继：未登录（点「连中继」登录一次，之后启动会自动连）";
                RequestInvalidate();
                return;
            }

            await _host.ConnectRelayAsync(autoOnly: true);
            RequestInvalidate();
        }
        catch (Exception error)
        {
            AppLog.Error("auto-start", error);
        }
    }

    /// <summary>
    /// 把会话错误包装成一个虚拟对话写入模型。远端只要已经连上，就会收到 workspace/changed，
    /// 刷新后能看到这个「错误上报」会话；已 attach 的对话还会通过 acp/update 收到正文。
    /// </summary>
    private void PushErrorToRelay(IdeInstance instance, string detail)
    {
        const string chatId = "desk-error";

        try
        {
            _model.SetConversations(instance, [(chatId, "错误上报")]);
            _model.UpsertMessage(
                instance,
                chatId,
                "desk-error-" + Guid.NewGuid().ToString("N")[..12],
                "assistant",
                Shorten(detail, 8000),
                streaming: false);

            _host.NotifyWorkspaceChanged();
            _renderedRevision = -1;
            SafeRefresh();
        }
        catch (Exception error)
        {
            AppLog.Error("error-relay", error);
        }
    }

    // ------------------------------------------------------------------ 自动继续

    private async Task AutoContinueTickAsync()
    {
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

    private async Task AutoContinueCoreAsync()
    {
        var snapshot = _model.Snapshot();
        var now = DateTimeOffset.Now;

        foreach (var (pid, state) in _tabByPid)
        {
            if (state.Selected is null) continue;

            var instance = snapshot.Instances.FirstOrDefault(i => i.Pid == pid);
            var conversation = instance?.Conversations.FirstOrDefault(c => c.Id == state.Selected);

            if (instance is null || conversation is null || !instance.Connected) continue;

            // 错误状态说明这一轮已经失败，自动继续不能再往里塞「继续」。
            if (conversation.Failed) continue;

            var sessionKey = SessionKeys.For(instance);
            // IDE 在 preparing/running 时偶尔会把 hasInflight 报成 false，不能只看 hasInflight。
            var idle = !conversation.HasInflight && !conversation.Waiting &&
                       !AutoContinueEngine.IsBusyActivity(conversation.Activity);
            var lastMessage = conversation.Messages.Count > 0 ? conversation.Messages[^1] : null;

            // 用户/自动继续发出了请求，但状态又回到空闲且迟迟没有回复：
            // IDE 经常只在自己界面弹 MAX_TOKENS，却不通过 ACP 报 error，只能这样兜底识别。
            if (lastMessage?.Role == "user" && AutoContinueEngine.IsUnansweredRequest(conversation, now))
            {
                if (!_lastUnansweredRequests.TryGetValue(conversation.Id, out var seen) || seen != lastMessage.Id)
                {
                    _lastUnansweredRequests[conversation.Id] = lastMessage.Id;

                    var detail =
                        "请求发出后没有收到回复，但会话状态已回到空闲。\n" +
                        $"会话：{conversation.Title}\n" +
                        $"最后请求：{lastMessage.Text}";

                    _sessionSettings.EnqueueChatLog(sessionKey, conversation.Id, "unanswered-request " + detail);

                    if (ConnectionFor(pid) is { } liveConnection)
                    {
                        PushErrorToRelay(liveConnection.Instance, detail);
                    }
                }

                continue;
            }

            if (lastMessage?.Role != "user") _lastUnansweredRequests.Remove(conversation.Id);

            var enabled = _sessionSettings.GetBool(
                sessionKey, SessionSettingKeys.AutoContinue, _settings.AutoContinue);

            if (!enabled) continue;

            IReadOnlyList<BeadsIssue> ready = [];

            if (idle) ready = BeadsReady.Query(instance.Cwd, out _);

            var lastRole = conversation.Messages.Count > 0 ? conversation.Messages[^1].Role : null;

            DateTimeOffset? lastStateAt = conversation.StateUpdatedAt == default
                ? null
                : conversation.StateUpdatedAt;

            var decision = _autoContinue.Evaluate(
                pid, conversation.Id, idle, lastRole, ready, now, lastStateAt);

            if (decision.ShouldPrompt)
            {
                if (ConnectionFor(pid) is not { } connection) continue;

                await connection.PromptAsync(conversation.Id, decision.Prompt);

                _autoContinue.MarkDispatched(pid, conversation.Id, ready, now);

                _renderedRevision = -1;
                SafeRefresh();
            }

        }
    }

    private async Task SendActiveAsync()
    {
        if (_selectedPid is not { } pid) return;
        if (!_tabByPid.TryGetValue(pid, out var state)) return;
        if (state.Selected is not { } conversationId) return;

        var connection = ConnectionFor(pid);
        if (connection is null)
        {
            _status = "没有连接中的 IDE，发不了消息";
            RequestInvalidate();
            return;
        }

        var text = state.Input.Trim();
        if (text.Length == 0) return;

        try
        {
            await connection.PromptAsync(conversationId, text);
            state.Input = "";
            _autoContinue.Forget(pid, conversationId);
            _renderedRevision = -1;
            SafeRefresh();
            RequestInvalidate();
        }
        catch (Exception error)
        {
            AppLog.Error("send", error);
            _status = "发送失败：" + error.Message;
            RequestInvalidate();
        }
    }

    private async Task CancelActiveAsync()
    {
        if (_selectedPid is not { } pid) return;
        if (!_tabByPid.TryGetValue(pid, out var state)) return;
        if (state.Selected is not { } conversationId) return;

        var connection = ConnectionFor(pid);
        if (connection is null) return;

        try
        {
            await connection.CancelAsync(conversationId);
        }
        catch (Exception error)
        {
            AppLog.Error("cancel", error);
        }

        _renderedRevision = -1;
        SafeRefresh();
    }

    private async Task AnswerQuestionAsync(int pid, string conversationId, string requestId, Dictionary<string, object> answers)
    {
        var connection = ConnectionFor(pid);
        if (connection is null) return;

        try
        {
            await connection.AnswerAsync(conversationId, requestId, answers);
        }
        catch (Exception error)
        {
            AppLog.Error("answer", error);
            _status = "回答失败：" + error.Message;
        }

        _renderedRevision = -1;
        SafeRefresh();
        RequestInvalidate();
    }

    private async Task RespondAsync(int pid, string conversationId, string requestId, string optionId)
    {
        var connection = ConnectionFor(pid);
        if (connection is null) return;

        try
        {
            await connection.RespondAsync(conversationId, requestId, optionId);
        }
        catch (Exception error)
        {
            AppLog.Error("respond", error);
            _status = "回复失败：" + error.Message;
        }

        _renderedRevision = -1;
        SafeRefresh();
        RequestInvalidate();
    }
}
