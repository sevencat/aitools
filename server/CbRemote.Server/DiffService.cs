using System.Text;

namespace CbRemote.Server;

/// <summary>
/// 生成 unified diff（供审批预览与执行后的实际改动展示）。
/// 采用「去公共前后缀 + LCS」实现，块过大时退化为整体替换，避免内存暴涨。
/// </summary>
public sealed class DiffService
{
    private const int MaxLcsCells = 4_000_000;

    private readonly RemoteOptions _options;
    private readonly SnapshotStore _snapshots;

    public DiffService(RemoteOptions options, SnapshotStore snapshots)
    {
        _options = options;
        _snapshots = snapshots;
    }

    /// <summary>执行前的改动预览。</summary>
    public string? BuildPreview(RiskPlan plan)
    {
        if (plan.FilePath is null)
        {
            return null;
        }

        var label = plan.RelativePath ?? Path.GetFileName(plan.FilePath);
        var tool = plan.ToolName.ToLowerInvariant();
        var (exists, current) = SnapshotStore.ReadText(plan.FilePath, _options.SnapshotMaxBytes);
        var input = plan.Input;

        if (RiskPolicy.IsEditTool(tool))
        {
            var patch = JsonHelpers.Str(input, "diff", "patch", "unified_diff");
            if (!string.IsNullOrWhiteSpace(patch) && patch.Contains('\n'))
            {
                return Clip(patch);
            }

            var oldText = JsonHelpers.Str(input, "old_str", "old_string", "search", "original", "find", "old_text");
            var newText = JsonHelpers.Str(input, "new_str", "new_string", "replace", "replacement", "replace_with", "new_text") ?? "";

            if (oldText is not null && current is not null)
            {
                var index = current.IndexOf(oldText, StringComparison.Ordinal);
                if (index >= 0)
                {
                    var patched = current[..index] + newText + current[(index + oldText.Length)..];
                    return NonEmpty(BuildUnified(current, patched, label));
                }
            }

            if (oldText is not null || newText.Length > 0)
            {
                var sb = new StringBuilder();
                sb.Append("--- a/").Append(label).Append('\n');
                sb.Append("+++ b/").Append(label).Append('\n');
                if (oldText is not null)
                {
                    foreach (var line in SplitLines(oldText))
                    {
                        sb.Append('-').Append(line).Append('\n');
                    }
                }

                foreach (var line in SplitLines(newText))
                {
                    sb.Append('+').Append(line).Append('\n');
                }

                return Clip(sb.ToString());
            }

            return null;
        }

        var content = JsonHelpers.Str(input, "content", "code", "text", "file_content", "new_content", "code_content", "contents");
        if (content is null)
        {
            return null;
        }

        if (exists && current is null)
        {
            return null;
        }

        return NonEmpty(BuildUnified(exists ? current : null, content, label));
    }

    /// <summary>执行后与快照对比出的实际改动。</summary>
    public string? BuildFromSnapshot(string sessionId, string fullPath, string label)
    {
        if (!_snapshots.TryTake(sessionId, fullPath, out var before))
        {
            return null;
        }

        var (existsNow, textNow) = SnapshotStore.ReadText(fullPath, _options.SnapshotMaxBytes);

        if (before.Exists && before.Text is null)
        {
            return null;
        }

        if (existsNow && textNow is null)
        {
            return null;
        }

        if (!before.Exists && !existsNow)
        {
            return null;
        }

        var oldText = before.Exists ? before.Text : null;
        var newText = existsNow ? textNow : null;

        if (string.Equals(oldText, newText, StringComparison.Ordinal))
        {
            return null;
        }

        return NonEmpty(BuildUnified(oldText, newText, label));
    }

    public static (int Additions, int Deletions) Stats(string? diff)
    {
        if (string.IsNullOrEmpty(diff))
        {
            return (0, 0);
        }

        var additions = 0;
        var deletions = 0;

        foreach (var line in diff.Split('\n'))
        {
            if (line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.StartsWith('+'))
            {
                additions++;
            }
            else if (line.StartsWith('-'))
            {
                deletions++;
            }
        }

        return (additions, deletions);
    }

    public static string BuildUnified(string? oldText, string? newText, string label, int context = 3, int maxLines = 2500)
    {
        var oldLines = SplitLines(oldText);
        var newLines = SplitLines(newText);
        var ops = DiffOps(oldLines, newLines);

        if (!ops.Any(op => op.Op != ' '))
        {
            return "";
        }

        var sb = new StringBuilder();
        sb.Append("--- a/").Append(label).Append('\n');
        sb.Append("+++ b/").Append(label).Append('\n');

        var oldBefore = new int[ops.Count + 1];
        var newBefore = new int[ops.Count + 1];
        for (var k = 0; k < ops.Count; k++)
        {
            oldBefore[k + 1] = oldBefore[k] + (ops[k].Op == '+' ? 0 : 1);
            newBefore[k + 1] = newBefore[k] + (ops[k].Op == '-' ? 0 : 1);
        }

        var emitted = 0;
        var index = 0;

        while (index < ops.Count)
        {
            if (ops[index].Op == ' ')
            {
                index++;
                continue;
            }

            var start = Math.Max(0, index - context);
            var lastChange = index;
            var scan = index;

            while (scan < ops.Count)
            {
                if (ops[scan].Op != ' ')
                {
                    lastChange = scan;
                }
                else if (scan - lastChange > context)
                {
                    break;
                }

                scan++;
            }

            var end = Math.Min(ops.Count - 1, lastChange + context);
            var oldStart = oldBefore[start] + 1;
            var newStart = newBefore[start] + 1;
            var oldCount = oldBefore[end + 1] - oldBefore[start];
            var newCount = newBefore[end + 1] - newBefore[start];

            if (oldCount == 0)
            {
                oldStart--;
            }

            if (newCount == 0)
            {
                newStart--;
            }

            sb.Append("@@ -").Append(oldStart).Append(',').Append(oldCount)
              .Append(" +").Append(newStart).Append(',').Append(newCount).Append(" @@\n");

            for (var k = start; k <= end; k++)
            {
                sb.Append(ops[k].Op).Append(ops[k].Line).Append('\n');

                if (++emitted > maxLines)
                {
                    sb.Append("… （差异过长，已截断）\n");
                    return sb.ToString();
                }
            }

            index = end + 1;
        }

        return sb.ToString();
    }

    public static string[] SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Array.Empty<string>();
        }

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');

        if (lines.Length > 0 && lines[^1].Length == 0)
        {
            lines = lines[..^1];
        }

        return lines;
    }

    private static List<(char Op, string Line)> DiffOps(string[] oldLines, string[] newLines)
    {
        var ops = new List<(char Op, string Line)>();

        var start = 0;
        while (start < oldLines.Length && start < newLines.Length && oldLines[start] == newLines[start])
        {
            ops.Add((' ', oldLines[start]));
            start++;
        }

        var oldEnd = oldLines.Length;
        var newEnd = newLines.Length;
        var suffix = new List<string>();
        while (oldEnd > start && newEnd > start && oldLines[oldEnd - 1] == newLines[newEnd - 1])
        {
            suffix.Add(oldLines[oldEnd - 1]);
            oldEnd--;
            newEnd--;
        }

        var n = oldEnd - start;
        var m = newEnd - start;

        if ((long)n * m <= MaxLcsCells)
        {
            var dp = new int[n + 1, m + 1];
            for (var x = n - 1; x >= 0; x--)
            {
                for (var y = m - 1; y >= 0; y--)
                {
                    dp[x, y] = oldLines[start + x] == newLines[start + y]
                        ? dp[x + 1, y + 1] + 1
                        : Math.Max(dp[x + 1, y], dp[x, y + 1]);
                }
            }

            var i = 0;
            var j = 0;
            while (i < n && j < m)
            {
                if (oldLines[start + i] == newLines[start + j])
                {
                    ops.Add((' ', oldLines[start + i]));
                    i++;
                    j++;
                }
                else if (dp[i + 1, j] >= dp[i, j + 1])
                {
                    ops.Add(('-', oldLines[start + i]));
                    i++;
                }
                else
                {
                    ops.Add(('+', newLines[start + j]));
                    j++;
                }
            }

            while (i < n)
            {
                ops.Add(('-', oldLines[start + i]));
                i++;
            }

            while (j < m)
            {
                ops.Add(('+', newLines[start + j]));
                j++;
            }
        }
        else
        {
            for (var i = start; i < oldEnd; i++)
            {
                ops.Add(('-', oldLines[i]));
            }

            for (var j = start; j < newEnd; j++)
            {
                ops.Add(('+', newLines[j]));
            }
        }

        for (var k = suffix.Count - 1; k >= 0; k--)
        {
            ops.Add((' ', suffix[k]));
        }

        return ops;
    }

    private string? Clip(string? diff)
    {
        if (string.IsNullOrEmpty(diff))
        {
            return null;
        }

        if (diff.Length > _options.MaxDiffChars)
        {
            return diff[.._options.MaxDiffChars] + "\n… （差异过长，已截断）";
        }

        return diff;
    }

    private string? NonEmpty(string? diff) => string.IsNullOrWhiteSpace(diff) ? null : Clip(diff);
}
