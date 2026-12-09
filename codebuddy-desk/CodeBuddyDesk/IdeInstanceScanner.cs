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

    /// <summary>文件多久没动过才允许删：IDE 正在写令牌时不能抢。</summary>
    private static readonly TimeSpan PruneGrace = TimeSpan.FromMinutes(2);

    /// <summary>
    /// 删掉已退出进程留下的 <c>&lt;pid&gt;.json</c>。IDE 退出时不会自己删，而每开一个窗口就多写一份，
    /// 目录会越积越多（几十个）。只删「进程确实已经不在，且文件两分钟没动过」的，
    /// 正在启动、正在刷令牌的实例碰不到。
    ///
    /// 删掉不影响 IDE 再开同一个目录：它启动时会写自己 pid 的那份新文件（新管道名 + 新令牌），
    /// 扫描目录就能发现，跟这些残留没有关系。
    /// </summary>
    /// <returns>删掉的文件数。</returns>
    public static int PruneDead()
    {
        if (!Directory.Exists(RootDirectory)) return 0;

        var removed = 0;
        var now = DateTime.UtcNow;

        foreach (var file in Directory.EnumerateFiles(RootDirectory, "*.json"))
        {
            try
            {
                if (now - File.GetLastWriteTimeUtc(file) < PruneGrace) continue;

                var pid = ReadPid(file);

                // pid 读不出来（半截文件、历史脏数据）也按已死处理。
                if (pid > 0 && IsAlive(pid)) continue;

                File.Delete(file);
                removed++;
            }
            catch (Exception)
            {
                // 被占用或没权限：下次再清，不影响别的实例。
            }
        }

        return removed;
    }

    private static int ReadPid(string file)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var root = document.RootElement;

            if (root.TryGetProperty("pid", out var node) && node.TryGetInt32(out var pid) && pid > 0) return pid;
        }
        catch (Exception)
        {
            // 内容读不出来就退回文件名。
        }

        return int.TryParse(Path.GetFileNameWithoutExtension(file), out var fromName) ? fromName : 0;
    }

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
