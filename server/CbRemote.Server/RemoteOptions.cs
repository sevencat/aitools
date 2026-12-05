using System.Security.Cryptography;

namespace CbRemote.Server;

/// <summary>
/// 服务端运行配置，来自 appsettings.json 的 "Remote" 节。
/// </summary>
public sealed class RemoteOptions
{
    /// <summary>数据目录，相对路径按内容根目录解析。</summary>
    public string DataDir { get; set; } = "data";

    /// <summary>固定访问令牌；留空则自动生成并写入 DataDir/token.txt。</summary>
    public string Token { get; set; } = "";

    /// <summary>额外尝试读取的令牌文件（只读，用于多项目共用）。</summary>
    public string TokenFile { get; set; } = "~/.cb-remote/token";

    /// <summary>默认审批模式：off / risky / writes / all。</summary>
    public string Mode { get; set; } = "risky";

    /// <summary>等待远程审批的秒数，超时后回退为本地确认（ask）。</summary>
    public int ApprovalWaitSeconds { get; set; } = 150;

    /// <summary>每个会话在内存中保留的事件条数。</summary>
    public int MaxEventsPerSession { get; set; } = 2000;

    /// <summary>单个文件快照的最大字节数，超过则无法计算差异。</summary>
    public int SnapshotMaxBytes { get; set; } = 1_500_000;

    /// <summary>单条差异文本的最大字符数。</summary>
    public int MaxDiffChars { get; set; } = 200_000;

    public string ResolvedDataDir { get; private set; } = "";

    public string ResolvedToken { get; private set; } = "";

    public void Resolve(string contentRoot)
    {
        ResolvedDataDir = Path.GetFullPath(Path.IsPathRooted(DataDir) ? DataDir : Path.Combine(contentRoot, DataDir));
        Directory.CreateDirectory(ResolvedDataDir);

        ApprovalWaitSeconds = Math.Clamp(ApprovalWaitSeconds, 10, 900);
        MaxEventsPerSession = Math.Clamp(MaxEventsPerSession, 100, 20000);
        ResolvedToken = ResolveToken();
    }

    private string ResolveToken()
    {
        if (!string.IsNullOrWhiteSpace(Token))
        {
            return Token.Trim();
        }

        foreach (var file in new[] { Path.Combine(ResolvedDataDir, "token.txt"), ExpandHome(TokenFile) })
        {
            try
            {
                if (!File.Exists(file))
                {
                    continue;
                }

                var existing = File.ReadAllText(file).Trim();
                if (existing.Length >= 16)
                {
                    return existing;
                }
            }
            catch
            {
                // 忽略不可读的令牌文件，继续生成新令牌。
            }
        }

        var created = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        TryWrite(Path.Combine(ResolvedDataDir, "token.txt"), created);
        return created;
    }

    public static string ExpandHome(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        if (path == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        }

        return path;
    }

    private static void TryWrite(string path, string content)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(path, content);
        }
        catch
        {
            // 令牌已经可以通过环境变量传入，写失败不影响启动。
        }
    }
}

public static class AppInfo
{
    public const string Version = "1.0.0";
    public static readonly DateTimeOffset StartedAt = DateTimeOffset.UtcNow;
}
