using System;
using System.Collections.Generic;
using System.Linq;
using AwA.Arc;
using AwAUI.Imaging;
using AwAUI.UI;
using ButtonCtl = AwAUI.Controls.Button;
using UiText = AwAUI.UI.Text;

namespace CodeBuddyDesk;

// 自检/诊断：整窗描述、主题描述、截图与节点树读取辅助。
public sealed partial class DeskWindow
{
    public string DescribeTheme()
    {
        var lines = new List<string>
        {
            $"theme.fontSize={DeskTheme.FontSize} small={DeskTheme.FontSizeSmall} baseHeight={DeskTheme.BaseControlHeight}",
            $"accent={DeskTheme.Accent} card={DeskTheme.CardBackground} stroke={DeskTheme.CardStroke} muted={DeskTheme.TextSecondary} window={DeskTheme.WindowBackground}",
            $"window.size={_window.ClientSize.Width:0}x{_window.ClientSize.Height:0}",
            "theme.engine=AwAUI"
        };

        return string.Join(Environment.NewLine, lines);
    }

    public string Describe()
    {
        var snapshot = _model.Snapshot();
        var lines = new List<string>
        {
            $"revision={snapshot.Revision} rendered={_renderedRevision}",
            $"instances={snapshot.Instances.Count}",
            $"tabs={_tabOrder.Count}",
            $"status={_status}"
        };

        foreach (var (pid, state) in _tabByPid)
        {
            var instance = snapshot.Instances.FirstOrDefault(i => i.Pid == pid);
            var conversation = instance?.Conversations.FirstOrDefault(c => c.Id == state.Selected);
            var view = state.Selected is not null && state.Views.TryGetValue(state.Selected, out var found) ? found : null;

            var renderedRows = 0;
            if (view?.LoadedConversation is not null)
            {
                var renderedList = new List<string>();
                CollectRows(BuildMessageList(view), renderedList);
                renderedRows = renderedList.Count;
            }

            lines.Add($"tab[{pid}] header=\"{state.HeaderText}\" convTabs={state.Order.Count} " +
                      $"renderedRows={renderedRows} " +
                      $"modelMessages={conversation?.Messages.Count ?? 0} " +
                      $"selected={(conversation is null ? "(none)" : conversation.Title)} " +
                      $"pending={(conversation?.Pending.Count ?? 0)}");
        }

        var toolbar = BuildToolbar() as ElementNode;
        lines.Add($"toolbar.orientation=row children={toolbar?.Children.Count ?? 0}");
        lines.Add($"window.size={_window.ClientSize.Width:0}x{_window.ClientSize.Height:0}");
        lines.Add($"theme.fontSize={DeskTheme.FontSize} small={DeskTheme.FontSizeSmall} baseHeight={DeskTheme.BaseControlHeight}");
        lines.Add($"status.visible={!string.IsNullOrEmpty(_status)}");

        var first = snapshot.Instances.FirstOrDefault();
        if (first is not null)
        {
            var firstView = _tabByPid.TryGetValue(first.Pid, out var state) && state.Selected is not null
                && state.Views.TryGetValue(state.Selected, out var found) ? found : null;

            if (firstView is not null)
            {
                var rows = new List<string>();
                if (firstView.LoadedConversation is not null) CollectRows(BuildMessageList(firstView), rows);
                lines.Add($"render[firstPid] rows={rows.Count} separators=0");
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    public string SaveScreenshot(string path)
    {
        try
        {
            using var bitmap = _window.Host?.CaptureSnapshot(1);
            if (bitmap is null) return "失败：没有渲染出画面";
            PngCodec.Save(bitmap, path);
            return $"ok {bitmap.Width}x{bitmap.Height} -> {path}";
        }
        catch (Exception error)
        {
            return "失败：" + error.Message;
        }
    }

    // ------------------------------------------------------------------ 节点树读取辅助

    /// <summary>按渲染顺序收集一段节点树里的文本行。</summary>
    private static void CollectRows(Node? node, List<string> rows)
    {
        switch (node)
        {
            case null:
                return;

            case UiText text:
                AddRow(rows, text.Content);
                return;

            case Markdown markdown:
                AddRow(rows, markdown.Text);
                return;

            case ButtonCtl button:
                foreach (var child in button.Children ?? []) CollectRows(child, rows);
                return;

            case ElementNode element:
                foreach (var child in element.Children ?? []) CollectRows(child, rows);
                return;
        }
    }

    private static void AddRow(List<string> rows, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (!string.IsNullOrWhiteSpace(trimmed)) rows.Add(trimmed);
        }
    }

    /// <summary>数一段节点树里有多少个按钮。</summary>
    private static int CountButtons(Node? node)
    {
        switch (node)
        {
            case null:
                return 0;

            case ButtonCtl button:
                var total = 1;
                foreach (var child in button.Children ?? []) total += CountButtons(child);
                return total;

            case ElementNode element:
                var sum = 0;
                foreach (var child in element.Children ?? []) sum += CountButtons(child);
                return sum;

            default:
                return 0;
        }
    }
}
