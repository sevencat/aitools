namespace CbRemote.Server;

/// <summary>
/// 全局审批模式，可在网页上实时切换，重启后保留（data/mode.txt）。
/// off   = 只观察，不拦截
/// risky = 只拦截危险命令与敏感路径写入（默认）
/// writes= 拦截所有写入 + 危险命令
/// all   = 拦截所有写入与所有命令
/// </summary>
public sealed class ModeState
{
    public const string DefaultMode = "risky";

    public static readonly string[] Allowed = { "off", "risky", "writes", "all" };

    private readonly string _file;
    private volatile string _mode;

    public ModeState(RemoteOptions options)
    {
        _file = Path.Combine(options.ResolvedDataDir, "mode.txt");
        _mode = Normalize(options.Mode);
    }

    public string Current => _mode;

    public bool Set(string? mode)
    {
        var next = (mode ?? "").Trim().ToLowerInvariant();
        if (!Allowed.Contains(next))
        {
            return false;
        }

        _mode = next;
        try
        {
            File.WriteAllText(_file, next);
        }
        catch
        {
            // 模式只需要在内存中生效。
        }

        return true;
    }

    private string Normalize(string? configured)
    {
        var fromFile = "";
        try
        {
            if (File.Exists(_file))
            {
                fromFile = File.ReadAllText(_file).Trim().ToLowerInvariant();
            }
        }
        catch
        {
            // 忽略。
        }

        if (Allowed.Contains(fromFile))
        {
            return fromFile;
        }

        var fallback = (configured ?? "").Trim().ToLowerInvariant();
        return Allowed.Contains(fallback) ? fallback : DefaultMode;
    }
}
