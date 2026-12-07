using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CodeBuddyDesk;

/// <summary>`bd ready` 里的一条可认领任务。</summary>
public sealed record BeadsIssue(string Id, string Title, int Priority)
{
    /// <summary>给界面/日志用的一行描述。</summary>
    public string Label => $"P{Priority} {Id} {Title}";
}

/// <summary>
/// 在指定工作目录里跑 <c>bd ready --json</c>，把待办任务读出来。
///
/// 几个必须处理好的现实问题：
///   <list type="bullet">
///     <item>beads 是**按工作区**的：同一个 `bd` 在不同 cwd 下看到的是不同库，所以必须用实例的 cwd；</item>
///     <item>数据库不可达时 <c>bd</c> 仍会把 <c>[]</c> 写到 stdout、但退出码非 0 ——
///           所以判断依据只看解析出来的数组内容，不看退出码；</item>
///     <item><c>bd</c> 会把 deprecation 警告写到 stderr，不能混进 JSON 解析；</item>
///     <item>命令很慢或卡住时必须有超时，否则会把界面刷新拖死。</item>
///   </list>
/// </summary>
public static class BeadsReady
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>同一目录短时间内的缓存，避免每 5 秒都去起一个进程。</summary>
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(12);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, (DateTimeOffset At, IReadOnlyList<BeadsIssue> Issues, string? Error)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 读该目录下的可认领任务。返回空列表表示「现在没事可做」或「读不出来」，
    /// 具体原因放在 <paramref name="error"/> 里（可为 null）。
    /// </summary>
    public static IReadOnlyList<BeadsIssue> Query(string workingDirectory, out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            error = "工作目录不存在";
            return [];
        }

        lock (Gate)
        {
            if (Cache.TryGetValue(workingDirectory, out var cached) && DateTimeOffset.Now - cached.At < CacheFor)
            {
                error = cached.Error;
                return cached.Issues;
            }
        }

        var issues = Run(workingDirectory, out error);

        lock (Gate)
        {
            Cache[workingDirectory] = (DateTimeOffset.Now, issues, error);
        }

        return issues;
    }

    private static IReadOnlyList<BeadsIssue> Run(string workingDirectory, out string? error)
    {
        error = null;

        try
        {
            var start = new ProcessStartInfo
            {
                FileName = "bd",
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            start.ArgumentList.Add("ready");
            start.ArgumentList.Add("--json");

            using var process = Process.Start(start);

            if (process is null)
            {
                error = "无法启动 bd";
                return [];
            }

            // 先读 stdout 再等退出，避免管道写满导致互相等死。
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit((int)Timeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                error = "bd ready 超时";
                return [];
            }

            var json = stdout.GetAwaiter().GetResult().Trim();
            var noise = stderr.GetAwaiter().GetResult().Trim();
            var exitCode = process.ExitCode;

            // 只认 JSON 数组：解析不出来就当作「没有任务」，绝不因为输出异常就去催 agent。
            if (json.Length == 0)
            {
                error = noise.Length > 0 ? Shorten(noise) : "bd 没有输出";
                return [];
            }

            using var document = JsonDocument.Parse(json);

            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                error = "bd ready 的输出不是数组";
                return [];
            }

            var issues = new List<BeadsIssue>();

            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object) continue;

                var id = element.TryGetProperty("id", out var idNode) ? idNode.GetString() ?? "" : "";
                if (id.Length == 0) continue;

                var title = element.TryGetProperty("title", out var titleNode) ? titleNode.GetString() ?? "" : "";
                var priority = element.TryGetProperty("priority", out var pNode) && pNode.TryGetInt32(out var p) ? p : 9;

                issues.Add(new BeadsIssue(id, title.Replace('\n', ' ').Trim(), priority));
            }

            // bd ready 本来就按优先级排好序，这里再稳一次，防止版本差异。
            var ordered = issues.OrderBy(i => i.Priority).ToList();

            // 空结果但退出码非 0：多半是库连不上（dolt 服务不可达等）。
            // 决策上依然是「没有任务」，但要把原因带给界面，否则用户只会看到一片安静。
            if (ordered.Count == 0 && exitCode != 0 && noise.Length > 0)
            {
                error = Shorten(noise);
            }

            return ordered;
        }
        catch (JsonException error1)
        {
            error = "解析 bd 输出失败：" + Shorten(error1.Message);
            return [];
        }
        catch (Exception error2)
        {
            // 常见于 PATH 里没有 bd（Win32Exception: 系统找不到指定的文件）。
            error = Shorten(error2.Message);
            return [];
        }
    }

    private static string Shorten(string text)
    {
        var flat = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
        return flat.Length <= 160 ? flat : flat[..160] + "…";
    }

    /// <summary>自检/测试用：清掉缓存，强制重新读。</summary>
    public static void ClearCache()
    {
        lock (Gate) Cache.Clear();
    }
}
