using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CodeBuddyDesk;

/// <summary>`bds ready` 里的一条可认领任务。</summary>
public sealed record BeadsIssue(string Id, string Title, int Priority)
{
    /// <summary>给界面/日志用的一行描述。</summary>
    public string Label => $"P{Priority} {Id} {Title}";
}

/// <summary>
/// 在指定工作目录里跑 <c>bds ready --json</c>，把待办任务读出来。
///
/// 这里的 CLI 是 BeadSharp 的 <c>bds</c>（bd 1.3 兼容），只认它、不回退 bd。
/// 几个必须处理好的现实问题：
///   <list type="bullet">
///     <item>beads 是**按工作区**的：同一个 `bds` 在不同 cwd 下看到的是不同库（靠 `.bdsharp` 目录定位），
///           所以必须用实例的 cwd；</item>
///     <item><c>bds</c> 的输出是<b>对象</b> <c>{"issues":[…]}</c>，而老 <c>bd</c> 是裸数组 ——
///           两种都认，否则换 CLI 之后自动继续会静默失效；</item>
///     <item>工作区没初始化时 stdout 为空、错误只在 stderr，必须把这行原因带到界面；</item>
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
                FileName = "bds",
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
                error = "无法启动 bds";
                return [];
            }

            // 先读 stdout 再等退出，避免管道写满导致互相等死。
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit((int)Timeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                error = "bds ready 超时";
                return [];
            }

            var json = stdout.GetAwaiter().GetResult().Trim();
            var noise = stderr.GetAwaiter().GetResult().Trim();
            var exitCode = process.ExitCode;

            // 只认 JSON：解析不出来就当作「没有任务」，绝不因为输出异常就去催 agent。
            if (json.Length == 0)
            {
                error = noise.Length > 0 ? Shorten(noise) : "bds 没有输出";
                return [];
            }

            using var document = JsonDocument.Parse(json);

            // bds 给 {"issues":[…]}，老 bd 给裸数组，两种都吃。
            var root = document.RootElement;
            var list = root.ValueKind == JsonValueKind.Array
                ? root
                : root.ValueKind == JsonValueKind.Object
                  && root.TryGetProperty("issues", out var nested)
                  && nested.ValueKind == JsonValueKind.Array
                    ? nested
                    : default;

            if (list.ValueKind != JsonValueKind.Array)
            {
                error = "bds ready 的输出格式不认识";
                return [];
            }

            var issues = new List<BeadsIssue>();

            foreach (var element in list.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object) continue;

                var id = element.TryGetProperty("id", out var idNode) ? idNode.GetString() ?? "" : "";
                if (id.Length == 0) continue;

                var title = element.TryGetProperty("title", out var titleNode) ? titleNode.GetString() ?? "" : "";
                var priority = element.TryGetProperty("priority", out var pNode) && pNode.TryGetInt32(out var p) ? p : 9;

                issues.Add(new BeadsIssue(id, title.Replace('\n', ' ').Trim(), priority));
            }

            // bds ready 本来就按优先级排好序，这里再稳一次，防止版本差异。
            var ordered = issues.OrderBy(i => i.Priority).ToList();

            // 空结果但退出码非 0：库有问题。决策上依然是「没有任务」，但要把原因带给界面，
            // 否则用户只会看到一片安静。
            if (ordered.Count == 0 && exitCode != 0 && noise.Length > 0)
            {
                error = Shorten(noise);
            }

            return ordered;
        }
        catch (JsonException error1)
        {
            error = "解析 bds 输出失败：" + Shorten(error1.Message);
            return [];
        }
        catch (Exception error2)
        {
            // 常见于 PATH 里没有 bds（Win32Exception: 系统找不到指定的文件）。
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
