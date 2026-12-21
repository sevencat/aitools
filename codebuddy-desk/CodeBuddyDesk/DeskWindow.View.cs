using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AwAUI.UI;

namespace CodeBuddyDesk;

public sealed partial class DeskWindow
{
    /// <summary>根组件每次失效时调用，只读取界面字段与当前会话的快照。</summary>
    internal Node BuildRoot()
    {
        var root = Ui.Box("desk-root desk-col",
            BuildToolbar(),
            Ui.Box("desk-toolbar-divider"),
            BuildStatus(),
            BuildPairing(),
            BuildTabs(),
            BuildActiveBody());

        return root;
    }

    private Node BuildToolbar()
    {
        return Ui.Box("desk-toolbar",
            Ui.Btn(_hostButtonText, () => AppLog.Run("toggle-host", ToggleHostAsync), "desk-tool-btn"),
            Ui.Btn(_relayButtonText, () => AppLog.Run("relay", ConnectRelayAsync), "desk-tool-btn"),
            Ui.Btn("扫码配对", () => AppLog.Run("show-qr", ShowQrDialogAsync), "desk-tool-btn"),
            Ui.Btn("刷新", RefreshInstances, "desk-tool-btn"),
            Ui.Btn("设置", ShowMoreMenu, "desk-tool-btn"),
            Ui.Spacer(),
            Ui.Box("desk-toolbar-meta",
                Ui.Txt(_status, "desk-toolbar-meta-text"),
                Ui.Txt("·", "desk-toolbar-meta-text"),
                Ui.Txt(_chatLogCountLine, "desk-toolbar-meta-text"),
                Ui.Txt("·", "desk-toolbar-meta-text"),
                Ui.Txt(_hostLine, "desk-toolbar-meta-text"),
                Ui.Txt("·", "desk-toolbar-meta-text"),
                Ui.Txt(_relayLine, "desk-toolbar-meta-text"),
                Ui.Txt("·", "desk-toolbar-meta-text"),
                Ui.Txt(_nameHint, "desk-toolbar-meta-hint")));
    }

    private Node? BuildStatus()
    {
        if (string.IsNullOrEmpty(_relayNotice)) return null;

        return Ui.Box("desk-remote-notice desk-row",
            Ui.Txt("中继提示：" + _relayNotice, "desk-text"));
    }

    private Node? BuildPairing()
    {
        if (string.IsNullOrEmpty(_pairingCode)) return null;

        return Ui.Box("desk-pairing desk-col",
            Ui.Txt($"配对请求：六位码 {_pairingCode}（与设备上显示的一致才允许）", "desk-bold"),
            Ui.Txt($"设备 {Shorten(_pairingName, 24)}（{Shorten(_pairingDeviceId, 24)}）", "desk-muted"),
            Ui.Row(
                Ui.Btn("允许", () =>
                {
                    _host.AllowPairing(_host.PendingDeviceId);
                    SafeRefresh();
                    RequestInvalidate();
                }),
                Ui.Btn("拒绝", () =>
                {
                    _host.RefusePairing(_host.PendingDeviceId);
                    SafeRefresh();
                    RequestInvalidate();
                })));
    }

    private static (string Icon, string Class) StateMark(ConversationSnapshot? conversation)
    {
        if (conversation is null) return ("●", "");
        if (conversation.Failed) return ("⚠", " is-error");
        if (conversation.Waiting) return ("?", " is-waiting");
        if (conversation.HasInflight || conversation.Activity is "running" or "working") return ("◐", " is-working");
        if (conversation.Activity == "idle") return ("●", "");
        return ("·", "");
    }

    private Node BuildTabs()
    {
        var children = new List<Node?>();
        var snapshot = _model.Snapshot();

        // 不再分「实例→会话」两层：每个会话直接和所属实例拼成一个标签。
        foreach (var state in _tabOrder)
        {
            if (state.Order.Count == 0)
            {
                var active = _selectedPid == state.Pid;
                var connected = snapshot.Instances.FirstOrDefault(i => i.Pid == state.Pid)?.Connected == true;
                children.Add(Ui.Btn((connected ? "● " : "○ ") + state.HeaderText, () => SelectInstance(state.Pid),
                    "desk-tab" + (active ? " is-active" : "")));
                continue;
            }

            foreach (var id in state.Order)
            {
                var view = state.Views[id];
                var active = _selectedPid == state.Pid && state.Selected == id;
                var conversation = snapshot.Instances.FirstOrDefault(i => i.Pid == state.Pid)?
                    .Conversations.FirstOrDefault(c => c.Id == id);
                var (icon, stateClass) = StateMark(conversation);
                var header = $"{icon} {view.HeaderText} - {state.HeaderText}";
                children.Add(Ui.Btn(header, () => SelectConversation(state.Pid, id),
                    "desk-tab" + stateClass + (active ? " is-active" : "")));
            }
        }

        if (children.Count == 0)
        {
            return Ui.Box("desk-tabs",
                Ui.Txt("还没有 IDE 实例。在 IDE 里打开本程序后会出现在这里。", "desk-muted"));
        }

        return Ui.Box("desk-tabs", children.ToArray());
    }

    private Node BuildActiveBody()
    {
        if (_selectedPid is not { } pid || !_tabByPid.TryGetValue(pid, out var state))
        {
            return Ui.Box("desk-instance-body desk-col",
                Ui.Txt("等待连接 IDE 实例…", "desk-muted"));
        }

        if (state.Order.Count == 0)
        {
            return Ui.Box("desk-instance-body desk-col",
                Ui.Txt("这个实例还没有会话。", "desk-muted"));
        }

        var activeId = state.Selected ?? state.Order[0];
        var view = state.Views[activeId];
        var conversation = view.LoadedConversation;

        var body = new List<Node?>();

        if (conversation?.Failed == true)
        {
            body.Add(Ui.Box("desk-error-banner",
                Ui.Txt(conversation.Error ?? "该会话出错了", "desk-text")));
        }

        // 消息区直接随根节点重建，确保切换/关闭会话和新消息都能立刻反映到界面。
        var scrollContent = Ui.Box("desk-message-list", BuildMessageList(view));
        var scroll = Ui.Box("desk-scroll desk-grow", scrollContent);
        scroll.ScrollController = view.Scroll;
        body.Add(scroll);

        body.Add(BuildComposer(state, conversation));

        return Ui.Box("desk-instance-body desk-col", body.ToArray());
    }

    private Node BuildComposer(InstanceState state, ConversationSnapshot? conversation)
    {
        var connected = ConnectionFor(state.Pid)?.IsConnected == true;
        var hasInflight = conversation?.HasInflight == true;

        var input = Ui.Input(
            state.Input,
            text => state.Input = text,
            "输入消息…（Enter 发送）",
            "desk-composer-box",
            () => AppLog.Run("send", SendActiveAsync));

        return Ui.Box("desk-composer desk-col",
            input,
            Ui.Box("desk-row",
                Ui.Btn("发送", () => AppLog.Run("send", SendActiveAsync), accent: true, enabled: connected),
                Ui.Btn("停止", () => AppLog.Run("cancel", CancelActiveAsync), enabled: connected && hasInflight)));
    }

    // ------------------------------------------------------------------ 消息列表（对应会话组件）

    private Node BuildMessageList(ConversationState view)
    {
        var builder = new List<Node?>();
        var conversation = view.LoadedConversation;

        if (conversation is null)
        {
            builder.Add(Ui.Txt("正在加载会话…", "desk-muted"));
        }
        else
        {
            foreach (var message in conversation.Messages)
            {
                builder.Add(BuildMessageRow(view, conversation, message));
            }

            foreach (var approval in conversation.Pending)
            {
                builder.Add(BuildApprovalCard(view, conversation, approval));
            }

            foreach (var question in conversation.OpenQuestions)
            {
                builder.Add(BuildQuestionCard(view, conversation, question));
            }

            if (builder.Count == 0)
            {
                builder.Add(Ui.Txt("这个会话还没有消息。", "desk-muted"));
            }
        }

        if (view.PendingScroll is not null) ScheduleScroll(view);

        return Ui.Box("desk-col", builder.ToArray());
    }
}
