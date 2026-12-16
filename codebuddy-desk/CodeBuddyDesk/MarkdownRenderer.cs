using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using AwAUI.UI;

namespace CodeBuddyDesk;

/// <summary>
/// 把消息正文的 Markdown 转成 AwAUI 节点树。只覆盖聊天气泡里常见的结构，
/// 目标是可读、可折行，不追求完整 HTML 语义。
/// </summary>
internal static class MarkdownRenderer
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();

    public static Node Render(string markdown, Action<string>? onLinkClick = null)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return Ui.Col();

        var document = Markdown.Parse(markdown, Pipeline);
        var blocks = new List<Node>();

        foreach (var block in document)
        {
            var node = RenderBlock(block, onLinkClick);
            if (node is not null) blocks.Add(node);
        }

        return Ui.Box("desk-md", blocks.ToArray());
    }

    private static Node? RenderBlock(Block block, Action<string>? onLinkClick)
    {
        switch (block)
        {
            case HeadingBlock heading:
            {
                var level = Math.Clamp(heading.Level, 1, 6);

                return Box($"desk-md-heading desk-md-h{level}", null,
                    RenderInlines(heading.Inline, onLinkClick));
            }

            case ParagraphBlock paragraph:
                return Box("desk-md-paragraph", null, RenderInlines(paragraph.Inline, onLinkClick));

            case FencedCodeBlock fenced:
                return CodeBlock(GetLines(fenced));

            case CodeBlock code:
                return CodeBlock(GetLines(code));

            case ListBlock list:
            {
                var items = new List<Node>();
                var index = 1;

                foreach (var child in list)
                {
                    if (child is not ListItemBlock item) continue;

                    var marker = list.IsOrdered ? $"{index++}." : "•";
                    var body = new List<Node>();

                    foreach (var sub in item)
                    {
                        var rendered = RenderBlock(sub, onLinkClick);
                        if (rendered is not null) body.Add(rendered);
                    }

                    items.Add(new Div
                    {
                        Class = "desk-md-list-item",
                        Children =
                        [
                            Ui.Txt(marker, "desk-md-bullet"),
                            Ui.Box("desk-md-list-body", body.ToArray()),
                        ],
                    });
                }

                return Ui.Box("desk-md-list", items.ToArray());
            }

            case QuoteBlock quote:
            {
                var children = new List<Node>();

                foreach (var child in quote)
                {
                    var rendered = RenderBlock(child, onLinkClick);
                    if (rendered is not null) children.Add(rendered);
                }

                return Ui.Box("desk-md-quote", children.ToArray());
            }

            case ThematicBreakBlock:
                return new Div { Class = "desk-divider" };

            case HtmlBlock html:
                return Ui.Txt(GetLines(html).Trim(), "desk-md-paragraph");

            case Table table:
            {
                var rows = new List<Node>();

                foreach (var child in table)
                {
                    if (child is not TableRow row) continue;

                    var cells = new List<Node>();

                    foreach (var cellChild in row)
                    {
                        if (cellChild is not TableCell cell) continue;

                        var content = new List<Node>();

                        foreach (var sub in cell)
                        {
                            var rendered = RenderBlock(sub, onLinkClick);
                            if (rendered is not null) content.Add(rendered);
                        }

                        cells.Add(Ui.Box("desk-md-cell", content.ToArray()));
                    }

                    rows.Add(new Div
                    {
                        Class = "desk-md-table-row",
                        Children = [.. cells],
                    });
                }

                return Ui.Box("desk-md-table", rows.ToArray());
            }

            case ContainerBlock container:
            {
                var children = new List<Node>();

                foreach (var child in container)
                {
                    var rendered = RenderBlock(child, onLinkClick);
                    if (rendered is not null) children.Add(rendered);
                }

                return children.Count == 0 ? null : Ui.Box("desk-md", children.ToArray());
            }

            case LeafBlock leaf:
            {
                var text = GetLines(leaf);
                return string.IsNullOrEmpty(text) ? null : Ui.Txt(text, "desk-md-paragraph");
            }

            default:
                return null;
        }
    }

    private static Div Box(string cls, string? style, params Node?[] children)
    {
        return new Div { Class = cls, Children = [.. children] };
    }

    private static Div CodeBlock(string text) => new()
    {
        Class = "desk-md-code-block",
        Children = [Ui.Txt(text.TrimEnd(), "desk-md-code-text")],
    };

    private static Node[] RenderInlines(ContainerInline? container, Action<string>? onLinkClick)
    {
        if (container is null) return [];

        var nodes = new List<Node>();

        foreach (var inline in container)
        {
            var node = RenderInline(inline, onLinkClick);
            if (node is not null) nodes.Add(node);
        }

        return nodes.ToArray();
    }

    private static Node? RenderInline(Inline inline, Action<string>? onLinkClick)
    {
        switch (inline)
        {
            case LiteralInline literal:
            {
                var text = literal.Content.ToString();
                return string.IsNullOrEmpty(text) ? null : Ui.Txt(text, "desk-md-paragraph");
            }

            case CodeInline code:
                return Ui.Txt(code.Content, "desk-md-inline-code");

            case EmphasisInline emphasis:
            {
                var children = RenderInlines(emphasis, onLinkClick);
                if (children.Length == 0) return null;

                var cls = emphasis.DelimiterCount >= 2
                    ? "desk-md-inline desk-md-bold"
                    : "desk-md-inline desk-md-em";

                return new Div { Class = cls, Children = [.. children] };
            }

            case LinkInline link:
            {
                var url = link.Url ?? "";
                var children = RenderInlines(link, onLinkClick);

                if (children.Length == 0 && !string.IsNullOrEmpty(url))
                {
                    children = [Ui.Txt(url, "desk-md-paragraph")];
                }

                if (link.IsImage)
                {
                    return Ui.Txt(string.IsNullOrEmpty(url) ? "[图片]" : $"[图片] {url}", "desk-md-paragraph");
                }

                return new Div
                {
                    Class = "desk-md-inline desk-md-link",
                    OnClick = _ => onLinkClick?.Invoke(url),
                    Children = [.. children],
                };
            }

            case AutolinkInline autolink:
                return new Div
                {
                    Class = "desk-md-inline desk-md-link",
                    OnClick = _ => onLinkClick?.Invoke(autolink.Url),
                    Children = [Ui.Txt(autolink.Url, "desk-md-paragraph")],
                };

            case LineBreakInline:
                return Ui.Txt("\n", "desk-md-paragraph");

            case HtmlInline html:
                return Ui.Txt(html.Tag, "desk-md-paragraph");

            case ContainerInline nested:
            {
                var children = RenderInlines(nested, onLinkClick);
                return children.Length == 0 ? null : new Div { Class = "desk-md-inline", Children = [.. children] };
            }

            default:
                return null;
        }
    }

    private static string GetLines(LeafBlock block)
    {
        if (block.Lines.Count == 0) return "";

        var builder = new System.Text.StringBuilder();
        var lines = block.Lines.Lines;

        for (var i = 0; i < block.Lines.Count; i++)
        {
            var line = lines[i];
            if (line.Slice.Length == 0)
            {
                builder.AppendLine();
                continue;
            }

            builder.Append(line.Slice.ToString());
            if (i < block.Lines.Count - 1) builder.AppendLine();
        }

        return builder.ToString();
    }
}
