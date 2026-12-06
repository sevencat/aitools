using System.Diagnostics;
using System.Text.Json;

namespace CodeBuddyDesk;

/// <summary>
/// 扫描本机所有 CodeBuddy IDE 实例：~/.codebuddy/ide-acp/&lt;pid&gt;.json。
/// 每个窗口一份，文件里是命名管道地址与本次运行的令牌。
/// </summary>
public static class IdeInstanceScanner
{
    public static string RootDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codebuddy", "ide-acp");

    /// <summary>所有实例，按最后更新时间倒序；文件损坏或 pid 已退出的会被标出来。</summary>
    public static IReadOnlyList<IdeInstance> Scan()
    {
        var found = new List<IdeInstance>();

        if (!Directory.Exists(RootDirectory)) return found;

        foreach (var file in Directory.EnumerateFiles(RootDirectory, "*.json"))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(file));
                var root = document.RootElement;

                if (!root.TryGetProperty("socket", out var socket) || socket.ValueKind != JsonValueKind.String) continue;
                if (!root.TryGetProperty("token", out var token) || token.ValueKind != JsonValueKind.String) continue;

                var socketText = socket.GetString();
                var tokenText = token.GetString();
                if (string.IsNullOrWhiteSpace(socketText) || string.IsNullOrWhiteSpace(tokenText)) continue;

                var pid = root.TryGetProperty("pid", out var pidNode) && pidNode.TryGetInt32(out var parsedPid) ? parsedPid : 0;
                var cwd = root.TryGetProperty("cwd", out var cwdNode) && cwdNode.ValueKind == JsonValueKind.String ? cwdNode.GetString() : null;
                var updated = root.TryGetProperty("updatedAt", out var updatedNode) && updatedNode.TryGetInt64(out var millis)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(millis)
                    : File.GetLastWriteTimeUtc(file);

                found.Add(new IdeInstance(pid, socketText, tokenText, cwd, updated, IsAlive(pid)));
            }
            catch (Exception)
            {
                // 损坏或正在写的文件，跳过。
            }
        }

        return [.. found.OrderByDescending(i => i.UpdatedAt)];
    }

    /// <summary>同一个工作区可能有旧进程的残留，按 cwd 取存活的最新一个。</summary>
    public static IReadOnlyList<IdeInstance> ScanAlive() =>
        [.. Scan().Where(i => i.Alive).GroupBy(i => (i.Cwd ?? "").ToLowerInvariant()).Select(g => g.First())];

    public static bool IsAlive(int pid)
    {
        if (pid <= 0) return false;

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
