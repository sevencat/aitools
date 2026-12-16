using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AwA.Arc;
using AwAUI.UI;
using ButtonCtl = AwAUI.Controls.Button;
using UiText = AwAUI.UI.Text;

namespace CodeBuddyDesk;

// 自检/诊断入口：对应 Program.cs 里的 --xxxcheck。
public sealed partial class DeskWindow
{
    private static IdeInstance CheckInstance(int pid) =>
        new(pid, "pipe://check", "check", @"f:\github\aitools\check", DateTimeOffset.Now, true);

    // ------------------------------------------------------------------ 主机/中继/二维码

    public string HostInfo => $"port={_host.Port} device={_host.DeviceId} running={_host.IsRunning}";

    public string RelayInfo =>
        $"url={_host.RelayUrl} online={_host.RelayOnline} status={_host.RelayStatus} err={_host.RelayError} " +
        $"signin={_host.RelaySignInUrl} code={_host.RelaySignInCode} addr={_host.RelayAddress}";

    public string? PairingLink => _host.PairingLinkText;

    public string ShowQrForCheck()
    {
        var link = _host.RefreshPairingLink();
        if (string.IsNullOrEmpty(link)) return "qr=(null) link=(null)";

        var (_, pixels) = QrImage.Create(link, 320);
        return $"qrPixels={pixels} link={link}";
    }

    public void ShowQrDialogForCheck() => AppLog.Run("show-qr-check", ShowQrDialogAsync);

    public Task<bool> CanAutoRelayAsync() => _host.CanAutoConnectRelayAsync();

    // ------------------------------------------------------------------ 远端/配对/中继通知模拟

    public string SimulatePairingForCheck(string deviceId, string name, string sas)
    {
        _host.SimulatePairingRequestForCheck(deviceId, name, sas);
        SafeRefresh();
        RequestInvalidate();
        return $"device={deviceId} name=\"{name}\" code={sas}";
    }

    public string PairingPanelInfo
    {
        get
        {
            var node = BuildPairing();
            var rows = new List<string>();
            if (node is not null) CollectRows(node, rows);

            return $"visible={node is not null} code=\"{_pairingCode}\" device=\"{_pairingDeviceId}\" " +
                   $"name=\"{_pairingName}\" rows=[{string.Join(" | ", rows.Select(r => Shorten(r, 60)))}] " +
                   $"buttons={(node is null ? 0 : CountButtons(node))}";
        }
    }

    public string AnswerPairingForCheck(bool allow)
    {
        var id = _host.PendingDeviceId;
        if (allow) _host.AllowPairing(id);
        else _host.RefusePairing(id);

        SafeRefresh();
        RequestInvalidate();

        return $"allowed={allow} device={id} panel={PairingPanelInfo}";
    }

    public string SimulateRelayEventForCheck(string kind, string argument)
    {
        _host.SimulateRelayEventForCheck(kind, argument);
        RefreshHostAndRelayLines();
        SafeRefresh();
        RequestInvalidate();
        return $"kind={kind} noticeKind=\"{_relayNoticeKind}\" notice=\"{_relayNotice}\"";
    }

    public string RemoteNoticeInfo
    {
        get
        {
            var node = BuildStatus();
            var rows = new List<string>();
            CollectRows(node, rows);
            var rendered = rows.FirstOrDefault(r => r.StartsWith("中继提示：", StringComparison.Ordinal)) ?? "";

            return $"visible={!string.IsNullOrEmpty(_relayNotice)} kind=\"{_relayNoticeKind}\" " +
                   $"text=\"{_relayNotice}\" rendered=\"{Shorten(rendered, 80)}\"";
        }
    }

    // ------------------------------------------------------------------ 数据注入

    public void InjectFakeConversationsForCheck()
    {
        var instance = CheckInstance(999999);
        _model.MarkConnected(instance, true);

        var samples = new (string Id, string Title)[]
        {
            ("check-a", "会话 A：多标签"),
            ("check-b", "会话 B：切换"),
            ("check-c", "会话 C：分隔线")
        };

        _model.SetConversations(instance, samples);

        foreach (var (id, _) in samples)
        {
            _model.UpsertMessage(instance, id, id + "-1", "user", "问题 " + id, false);
            _model.UpsertMessage(instance, id, id + "-2", "assistant", "回答 " + id, false);
        }

        _selectedPid = 999999;
        _renderedRevision = -1;
        SafeRefresh();
        if (_tabByPid.TryGetValue(999999, out var injected))
        {
            injected.Selected = "check-a";
        }
        RequestInvalidate();
    }

    public void InjectFakeQuestionForCheck(int pid, string conversationId)
    {
        if (!_tabByPid.ContainsKey(pid)) return;

        var instance = CheckInstance(pid);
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
        RequestInvalidate();
    }

    public void AppendFakeMessageForCheck(int pid, string conversationId, string messageId, string text)
    {
        var instance = CheckInstance(pid);
        _model.UpsertMessage(instance, conversationId, messageId, "assistant", text, false);

        _renderedRevision = -1;
        SafeRefresh();
        RequestInvalidate();
    }

    public void InjectFakeReasoningForCheck(int pid, string conversationId, string messageId, string reasoning)
    {
        var instance = CheckInstance(pid);

        IReadOnlyList<MessagePart> parts =
        [
            new MessagePart(MessagePart.KindReasoning, reasoning),
            new MessagePart(MessagePart.KindText, "正文：轴语义已确认。")
        ];

        _model.UpsertMessage(instance, conversationId, messageId, "assistant", "正文：轴语义已确认。", false, parts);

        _renderedRevision = -1;
        SafeRefresh();
        RequestInvalidate();
    }

    public void InjectFakeApprovalForCheck(int pid, string conversationId, string requestId, string detail)
    {
        var instance = CheckInstance(pid);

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
        RequestInvalidate();
    }

    public void InjectFakeErrorForCheck(int pid, string conversationId, string? error)
    {
        if (!_tabByPid.ContainsKey(pid)) return;

        var instance = CheckInstance(pid);
        _model.ApplyState(instance, conversationId, error is null ? "idle" : "error", false, [], [], error);

        _renderedRevision = -1;
        SafeRefresh();
        RequestInvalidate();
    }

    public void RemoveFakeConversationForCheck(string conversationId)
    {
        var instance = CheckInstance(999999);
        _model.RemoveConversation(instance, conversationId);

        _renderedRevision = -1;
        SafeRefresh();
        RequestInvalidate();
    }

    /// <summary>实时更新自检：只改模型，不手动触发刷新，模拟真实定时器收到消息/会话关闭。</summary>
    public void AppendFakeMessageLiveForCheck(int pid, string conversationId, string messageId, string text)
    {
        _model.UpsertMessage(CheckInstance(pid), conversationId, messageId, "assistant", text, false);
    }

    /// <summary>实时关闭自检：只改模型，模拟 IDE 里关掉当前会话时 tab 与内容区的真实刷新。</summary>
    public void RemoveFakeConversationLiveForCheck(int pid, string conversationId)
    {
        _model.RemoveConversation(CheckInstance(pid), conversationId);
    }

    /// <summary>当前选中会话的内部状态（用于核对界面是否真的切到新会话）。</summary>
    public string DescribeActiveForCheck()
    {
        if (_selectedPid is not { } pid || !_tabByPid.TryGetValue(pid, out var state)) return "pid=none";
        var selected = state.Selected;
        var loaded = selected is not null && state.Views.TryGetValue(selected, out var view)
            ? view.LoadedConversation
            : null;
        var last = loaded?.Messages.LastOrDefault();
        return $"pid={pid} selected={selected} loaded={loaded?.Id} messages={loaded?.Messages.Count} last={last?.Id}:{last?.Text}";
    }
}
