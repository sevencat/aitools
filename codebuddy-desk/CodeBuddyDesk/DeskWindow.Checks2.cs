using System;
using System.Collections.Generic;
using System.Linq;
using AwA.Arc;
using AwAUI.Imaging;
using AwAUI.UI;
using ButtonCtl = AwAUI.Controls.Button;
using UiText = AwAUI.UI.Text;

namespace CodeBuddyDesk;

// 自检/诊断的读回与截图部分。
public sealed partial class DeskWindow
{
    // ------------------------------------------------------------------ 切换与读回

    public void SelectInstanceTabForCheck(int pid)
    {
        if (!_tabByPid.ContainsKey(pid)) return;
        SelectInstance(pid);
        SafeRefresh();
        RequestInvalidate();
    }

    public void SelectConversationForCheck(int pid, int index)
    {
        if (!_tabByPid.TryGetValue(pid, out var state)) return;
        if (index < 0 || index >= state.Order.Count) return;

        SelectConversation(pid, state.Order[index]);
    }

    public string DescribeTabForCheck(int pid)
    {
        if (!_tabByPid.TryGetValue(pid, out var state)) return "(没有这个实例页)";

        var selectedIndex = state.Selected is null ? -1 : state.Order.IndexOf(state.Selected);

        var lines = new List<string>
        {
            $"convTabs={state.Order.Count}",
            $"tabHeaders=[{string.Join(" | ", state.Order.Select(id => state.Views[id].HeaderText))}]",
            $"selectedIndex={selectedIndex}",
            $"selectedId={state.Selected}"
        };

        if (state.Selected is not null && state.Views.TryGetValue(state.Selected, out var view))
        {
            var list = BuildMessageList(view);
            var children = list is ElementNode element ? element.Children.Count : 0;
            lines.Add($"separators=0 children={children}");

            var rows = new List<string>();
            CollectRows(list, rows);

            foreach (var row in rows.Take(20)) lines.Add("  | " + Shorten(row, 60));

            var buttons = CountButtons(list);
            if (buttons > 0) lines.Add($"  buttons={buttons}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    public string DescribeApprovalCardForCheck(int pid)
    {
        if (!_tabByPid.TryGetValue(pid, out var state)) return "(没有这个实例页)";
        if (state.Selected is null || !state.Views.TryGetValue(state.Selected, out var view)) return "(没有选中会话)";

        var rows = new List<string>();
        CollectRows(BuildMessageList(view), rows);

        var title = rows.FirstOrDefault(r => r.StartsWith("⚠ 需要审批", StringComparison.Ordinal));
        var index = title is null ? -1 : rows.IndexOf(title);

        // 详情可能包含换行（工具名 + 参数），一直收到审批按钮那一行为止。
        var optionLabels = new HashSet<string>(StringComparer.Ordinal);
        if (view.LoadedConversation is not null)
        {
            foreach (var approval in view.LoadedConversation.Pending)
            {
                foreach (var option in approval.Options) optionLabels.Add(OptionLabel(option));
            }
        }

        var detailLines = new List<string>();
        if (index >= 0)
        {
            for (var i = index + 1; i < rows.Count && !optionLabels.Contains(rows[i]); i++)
            {
                detailLines.Add(rows[i]);
            }
        }

        var detail = string.Join("\n", detailLines);

        return $"title=\"{title}\"" + Environment.NewLine +
               $"detail=\"{detail}\"" + Environment.NewLine +
               $"detailShown={!string.IsNullOrWhiteSpace(detail)}";
    }

    public string DescribeErrorBannerForCheck(int pid)
    {
        if (!_tabByPid.TryGetValue(pid, out var state)) return "(没有这个实例页)";
        if (state.Selected is null || !state.Views.TryGetValue(state.Selected, out var view)) return "(没有选中会话)";

        var conversation = view.LoadedConversation;
        var visible = conversation?.Failed == true;
        var banner = visible ? conversation?.Error ?? "该会话出错了" : "";

        return $"visible={visible} header=\"{view.HeaderText}\" banner=\"{banner}\"";
    }

    public string DescribeScrollForCheck(int pid)
    {
        if (!_tabByPid.TryGetValue(pid, out var state)) return "(没有这个实例页)";
        if (state.Selected is null || !state.Views.TryGetValue(state.Selected, out var view)) return "(没有选中会话)";

        var scroll = view.Scroll;
        var max = Math.Max(0, scroll.ContentSize.Height - scroll.ViewportSize.Height);

        return $"offset={scroll.OffsetY:0} extent={scroll.ContentSize.Height:0} viewport={scroll.ViewportSize.Height:0} " +
               $"max={max:0} atBottom={IsAtBottom(scroll)}";
    }

    public void ScrollSelectedToTopForCheck(int pid)
    {
        if (!_tabByPid.TryGetValue(pid, out var state)) return;
        if (state.Selected is null || !state.Views.TryGetValue(state.Selected, out var view)) return;

        view.Scroll.JumpTo(0, 0);
        view.WantBottom = false;
    }

    public void ScrollSelectedToEndForCheck(int pid)
    {
        if (!_tabByPid.TryGetValue(pid, out var state)) return;
        if (state.Selected is null || !state.Views.TryGetValue(state.Selected, out var view)) return;

        var scroll = view.Scroll;
        var max = Math.Max(0, scroll.ContentSize.Height - scroll.ViewportSize.Height);

        view.ApplyingScroll = true;
        try { scroll.JumpTo(0, max); }
        finally { view.ApplyingScroll = false; }

        view.WantBottom = true;
        view.PendingScroll = "bottom";
        view.ApplyTries = 0;
        ScheduleScroll(view);
    }

    public string DescribeReasoningForCheck(int pid, int index = 0)
    {
        if (!_tabByPid.TryGetValue(pid, out var state)) return "(没有这个实例页)";
        if (state.Selected is null || !state.Views.TryGetValue(state.Selected, out var view)) return "(没有选中会话)";

        var blocks = CollectReasoning(view);
        if (blocks.Count == 0) return "(界面上没有思考块)";

        var i = Math.Clamp(index, 0, blocks.Count - 1);
        var (key, part) = blocks[i];
        var expanded = view.ExpandedReasoning.Contains(key);
        var body = expanded ? part.Text : Shorten(part.Text, ReasoningPreviewLines * 120);

        return $"count={blocks.Count} maxLines={(expanded ? 0 : ReasoningPreviewLines)} " +
               $"trimming={(expanded ? "None" : "CharacterEllipsis")} " +
               $"textLength={body.Length} toggle=\"{ToggleText(part.Text.Length, expanded)}\"";
    }

    public void ToggleReasoningForCheck(int pid, int index = 0)
    {
        if (!_tabByPid.TryGetValue(pid, out var state)) return;
        if (state.Selected is null || !state.Views.TryGetValue(state.Selected, out var view)) return;

        var blocks = CollectReasoning(view);
        if (index < 0 || index >= blocks.Count) return;

        var (key, _) = blocks[index];
        ToggleReasoning(view, key);
        view.Component?.Invalidate();
        RequestInvalidate();
    }

    private static List<(string Key, MessagePart Part)> CollectReasoning(ConversationState view)
    {
        var result = new List<(string Key, MessagePart Part)>();
        var conversation = view.LoadedConversation;
        if (conversation is null) return result;

        foreach (var message in conversation.Messages)
        {
            for (var i = 0; i < message.Segments.Count; i++)
            {
                var part = message.Segments[i];
                if (part.Kind == MessagePart.KindReasoning) result.Add(($"{message.Id}|{i}", part));
            }
        }

        return result;
    }

    public int FocusedPidForCheck { get; private set; }

    public string FocusQuestionForCheck()
    {
        var snapshot = _model.Snapshot();

        var instance = snapshot.Instances.FirstOrDefault(i => i.Conversations.Any(c => c.OpenQuestions.Count > 0));
        if (instance is null) return "没有任何会话有待回答提问";

        var conversation = instance.Conversations.First(c => c.OpenQuestions.Count > 0);

        FocusedPidForCheck = instance.Pid;
        _selectedPid = instance.Pid;

        if (_tabByPid.TryGetValue(instance.Pid, out var state))
        {
            state.Selected = conversation.Id;
            if (state.Views.TryGetValue(conversation.Id, out var view))
            {
                view.Loaded = false;
                view.Stale = true;
                view.Signature = "";
            }
        }

        SafeRefresh();
        RequestInvalidate();

        return $"已切到 {instance.Label} / {conversation.Title}（提问 {conversation.OpenQuestions.Count} 个）";
    }

    public string DescribeRemoteView() => NewWorkspaceForCheck().DescribeRemoteView();

    public string CheckAnswerMapping() => DeskWorkspace.CheckAnswerMapping();

    private DeskWorkspace NewWorkspaceForCheck() =>
        new(_model, pid => _connections.FirstOrDefault(c => c.Instance.Pid == pid), () => "check");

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
}
