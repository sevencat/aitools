using System;
using System.Collections.Generic;
using System.Linq;
using AwA.Arc;
using AwAUI.UI;
using StreamMark.AwAUI.Rendering;

namespace CodeBuddyDesk;

public sealed partial class DeskWindow
{
    private const int ReasoningPreviewLines = 4;

    private Node BuildMessageRow(ConversationState view, ConversationSnapshot conversation, MessageSnapshot message)
    {
        var header = message.Role switch
        {
            "user" => "你",
            "tool" => "工具",
            _ => "CodeBuddy"
        };

        if (message.Streaming) header += " (输出中)";

        var heading = Ui.Box("desk-row",
            Ui.Txt(header, "desk-bold"));

        if (message.At != default)
        {
            heading.Children.Add(Ui.Txt(TimeText(message.At), "desk-muted"));
        }

        var row = Ui.Box("desk-col", heading);
        var segments = message.Segments;

        for (var i = 0; i < segments.Count; i++)
        {
            row.Children.Add(BuildPart(view, $"{message.Id}|{i}", segments[i]));
        }

        return Ui.Box("desk-message-row desk-card", row);
    }

    private Node BuildPart(ConversationState view, string key, MessagePart part) => part.Kind switch
    {
        MessagePart.KindThinking => Ui.Txt("· " + part.Text, "desk-text desk-bold"),

        MessagePart.KindReasoning => BuildReasoning(view, key, part),

        MessagePart.KindTool => Ui.Txt("· " + Shorten(part.Text, 120), "desk-muted desk-mono"),

        MessagePart.KindError => Ui.Box("desk-error-banner",
            Ui.Txt("⚠ " + Shorten(part.Text, 800), "desk-text desk-mono")),

        _ => BuildMarkdown(Truncate(part.Text, 4000))
    };

    /// <summary>正文 Markdown 使用 AwAUI Arc 的 Markdown 控件渲染。</summary>
    private static Node BuildMarkdown(string text)
    {
        var markdown = new Markdown
        {
            Text = text,
            FontSize = 14,
            StyleOverride = new MarkdownStyle
            {
                ForegroundColor = AwAUI.Color.Parse("#111111"),
                FontSize = 14,
            },
        };

        markdown.OnLinkClicked = args =>
        {
            var href = args.Url;
            if (!string.IsNullOrEmpty(href) && (href.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                                href.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = href,
                        UseShellExecute = true
                    });
                }
                catch (Exception error)
                {
                    AppLog.Error("markdown-link", error);
                }
            }
        };

        return markdown;
    }

    private Node BuildReasoning(ConversationState view, string key, MessagePart part)
    {
        var expanded = view.ExpandedReasoning.Contains(key);
        var toggle = Ui.Btn(ToggleText(part.Text.Length, expanded), () =>
        {
            ToggleReasoning(view, key);
            view.Component?.Invalidate();
        }, "desk-btn-link desk-reasoning-toggle");

        var bodyText = expanded ? part.Text : Shorten(part.Text, ReasoningPreviewLines * 120);
        var body = Ui.Txt(bodyText, "desk-reasoning-text" + (expanded ? "" : " desk-reasoning-clamped"));

        return Ui.Box("desk-card is-reasoning" + (expanded ? " expanded" : ""), toggle, body);
    }

    private static string ToggleText(int length, bool expanded) =>
        expanded
            ? $"▾ 深度思考（{length} 字，点击收起）"
            : $"▸ 深度思考（{length} 字）";

    private static void ToggleReasoning(ConversationState view, string key)
    {
        if (!view.ExpandedReasoning.Remove(key)) view.ExpandedReasoning.Add(key);
    }

    private Node BuildApprovalCard(ConversationState view, ConversationSnapshot conversation, ApprovalSnapshot approval)
    {
        var row = Ui.Box("desk-card is-approval",
            Ui.Txt("⚠ 需要审批：" + approval.Title, "desk-bold"));

        if (!string.IsNullOrWhiteSpace(approval.Detail))
        {
            row.Children.Add(Ui.Box("desk-mono desk-card",
                Ui.Txt(TruncateDetail(approval.Detail), "desk-mono")));
        }

        var buttons = new List<Node?>();

        foreach (var option in approval.Options)
        {
            var optionId = option.Id;
            buttons.Add(Ui.Btn(OptionLabel(option),
                () => AppLog.Run("approve", () => RespondAsync(view.Pid, conversation.Id, approval.RequestId, optionId))));
        }

        row.Children.Add(Ui.Box("desk-row", buttons.ToArray()));
        return row;
    }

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

    private Node BuildQuestionCard(ConversationState view, ConversationSnapshot conversation, QuestionSnapshot question)
    {
        var row = Ui.Box("desk-card is-question",
            Ui.Txt("❓ 需要你选择：" + question.Title, "desk-bold"));

        foreach (var item in question.Questions)
        {
            row.Children.Add(Ui.Txt(item.Question));

            var answerKey = $"{question.RequestId}|{item.Id}";

            if (item.IsFreeText)
            {
                var draft = view.FreeDraft.TryGetValue(answerKey, out var saved) ? saved : "";

                var box = Ui.Input(draft, text => view.FreeDraft[answerKey] = text, "输入回答…", null, () =>
                {
                    if (string.IsNullOrWhiteSpace(view.FreeDraft.GetValueOrDefault(answerKey))) return;
                    var answers = new Dictionary<string, object> { [item.Id] = view.FreeDraft[answerKey].Trim() };
                    AppLog.Run("answer", () => AnswerQuestionAsync(view.Pid, conversation.Id, question.RequestId, answers));
                });

                row.Children.Add(Ui.Box("desk-col",
                    box,
                    Ui.Btn("提交", () =>
                    {
                        if (!view.FreeDraft.TryGetValue(answerKey, out var text) || string.IsNullOrWhiteSpace(text)) return;
                        var answers = new Dictionary<string, object> { [item.Id] = text.Trim() };
                        AppLog.Run("answer", () => AnswerQuestionAsync(view.Pid, conversation.Id, question.RequestId, answers));
                    })));

                continue;
            }

            if (item.MultiSelect)
            {
                var chosen = view.MultiDraft.TryGetValue(answerKey, out var saved)
                    ? saved
                    : (view.MultiDraft[answerKey] = new HashSet<string>(StringComparer.Ordinal));

                var buttons = new List<Node?>();

                for (var i = 0; i < item.Options.Count; i++)
                {
                    var option = item.Options[i].Label;
                    var caption = $"{QuestionOptionSnapshot.LetterFor(i)}. {Shorten(option, 14)}";
                    var checkedText = chosen.Contains(option) ? "✔ " + caption : caption;

                    buttons.Add(Ui.Btn(checkedText, () =>
                    {
                        if (!chosen.Remove(option)) chosen.Add(option);
                        view.Component?.Invalidate();
                    }));
                }

                row.Children.Add(Ui.Box("desk-row", buttons.ToArray()));

                row.Children.Add(Ui.Btn("提交选择", () =>
                {
                    if (chosen.Count == 0) return;
                    var answers = new Dictionary<string, object> { [item.Id] = chosen.ToArray() };
                    AppLog.Run("answer", () => AnswerQuestionAsync(view.Pid, conversation.Id, question.RequestId, answers));
                }));

                continue;
            }

            var options = new List<Node?>();

            for (var i = 0; i < item.Options.Count; i++)
            {
                var option = item.Options[i].Label;
                var letter = QuestionOptionSnapshot.LetterFor(i);

                options.Add(Ui.Btn($"{letter}. {option}", () =>
                {
                    var answers = new Dictionary<string, object> { [item.Id] = option };
                    AppLog.Run("answer", () => AnswerQuestionAsync(view.Pid, conversation.Id, question.RequestId, answers));
                }));
            }

            row.Children.Add(Ui.Box("desk-col", options.ToArray()));
        }

        return row;
    }

    private static string TimeText(DateTimeOffset at) => at.ToLocalTime().ToString("HH:mm");

    private static string Shorten(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var single = text.ReplaceLineEndings(" ");
        return single.Length <= max ? single : single[..max] + "…";
    }

    /// <summary>截断但保留原有换行：Markdown 必须拿到多行文本才能正确分段落、标题和列表。</summary>
    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text[..max] + "…";
    }
}
