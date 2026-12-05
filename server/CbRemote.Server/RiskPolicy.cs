using System.Text.Json;
using System.Text.RegularExpressions;

namespace CbRemote.Server;

public enum ToolKind
{
    Other,
    Read,
    Write,
    Bash
}

/// <summary>一次工具调用的风险评估结果，也是时间线与审批卡片的输入。</summary>
public sealed class RiskPlan
{
    public ToolKind Kind { get; init; }
    public string ToolName { get; init; } = "";
    public string Action { get; init; } = "调用";
    public string Summary { get; init; } = "";
    public string? FilePath { get; init; }
    public string? RelativePath { get; init; }
    public string? Command { get; init; }
    public JsonElement? Input { get; init; }
    public bool Intercepted { get; init; }
    public string Level { get; init; } = "info";
    public List<string> Reasons { get; init; } = new();

    public string Category => Kind switch
    {
        ToolKind.Write => "write",
        ToolKind.Bash => "bash",
        _ => "other"
    };
}

/// <summary>
/// 根据审批模式判定哪些工具调用需要远程确认，并给出中文原因。
/// 同时兼容 IDE 风格（write_to_file / replace_in_file / execute_command）与 CLI 风格（Write / Edit / Bash）。
/// </summary>
public sealed class RiskPolicy
{
    private static readonly Dictionary<string, ToolKind> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["write"] = ToolKind.Write,
        ["write_to_file"] = ToolKind.Write,
        ["create_file"] = ToolKind.Write,
        ["save_file"] = ToolKind.Write,
        ["edit"] = ToolKind.Write,
        ["replace_in_file"] = ToolKind.Write,
        ["str_replace"] = ToolKind.Write,
        ["str_replace_editor"] = ToolKind.Write,
        ["multiedit"] = ToolKind.Write,
        ["multi_edit"] = ToolKind.Write,
        ["apply_patch"] = ToolKind.Write,
        ["notebookedit"] = ToolKind.Write,
        ["notebook_edit"] = ToolKind.Write,
        ["insert_content"] = ToolKind.Write,
        ["bash"] = ToolKind.Bash,
        ["execute_command"] = ToolKind.Bash,
        ["run_command"] = ToolKind.Bash,
        ["shell"] = ToolKind.Bash,
        ["shell_command"] = ToolKind.Bash,
        ["terminal"] = ToolKind.Bash,
        ["powershell"] = ToolKind.Bash,
        ["read"] = ToolKind.Read,
        ["read_file"] = ToolKind.Read,
        ["grep"] = ToolKind.Read,
        ["search_content"] = ToolKind.Read,
        ["glob"] = ToolKind.Read,
        ["list_dir"] = ToolKind.Read,
        ["search_file"] = ToolKind.Read
    };

    private static readonly HashSet<string> EditTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "edit", "replace_in_file", "str_replace", "str_replace_editor",
        "multiedit", "multi_edit", "apply_patch", "notebookedit", "notebook_edit", "insert_content"
    };

    private static readonly (Regex Rx, string Reason)[] CommandRisks =
    {
        (new Regex(@"\brm\s+(-[a-zA-Z]*[rf][a-zA-Z]*\s+)+", RegexOptions.IgnoreCase), "递归强制删除文件"),
        (new Regex(@"\bdel\s+/[sfq]|\berase\s+/[sfq]", RegexOptions.IgnoreCase), "Windows 强制删除"),
        (new Regex(@"\bRemove-Item\b[^\n]*-Recurse", RegexOptions.IgnoreCase), "递归删除目录"),
        (new Regex(@"\bgit\s+push\b", RegexOptions.IgnoreCase), "推送代码到远端"),
        (new Regex(@"\bgit\s+push\b[^\n]*(--force|\s-f\b)", RegexOptions.IgnoreCase), "强推覆盖远端历史"),
        (new Regex(@"\bgit\s+reset\s+--hard\b", RegexOptions.IgnoreCase), "丢弃本地改动"),
        (new Regex(@"\bgit\s+clean\s+-[a-z]*[fd]", RegexOptions.IgnoreCase), "清理未跟踪文件"),
        (new Regex(@"\bnpm\s+publish\b|\byarn\s+publish\b|\bdotnet\s+nuget\s+push\b|\bpip\s+upload\b", RegexOptions.IgnoreCase), "发布软件包到公共仓库"),
        (new Regex(@"\b(curl|wget|iwr|Invoke-WebRequest|Invoke-RestMethod)\b[^\n]*\|\s*(sh|bash|zsh|pwsh|powershell|iex|Invoke-Expression)", RegexOptions.IgnoreCase), "下载内容直接执行"),
        (new Regex(@"\b(shutdown|reboot|Stop-Computer|Restart-Computer)\b", RegexOptions.IgnoreCase), "关机或重启机器"),
        (new Regex(@"\bformat\s+[a-z]:|\bdiskpart\b|\bbcdedit\b", RegexOptions.IgnoreCase), "磁盘或引导操作"),
        (new Regex(@"\breg\s+delete\b|\bRemove-ItemProperty\b[^\n]*HK(LM|CU):", RegexOptions.IgnoreCase), "删除注册表项"),
        (new Regex(@"\bdrop\s+(database|table)\b|\btruncate\s+table\b", RegexOptions.IgnoreCase), "数据库破坏性操作"),
        (new Regex(@"\bchmod\s+777\b|\bchown\s+-R\b|\bicacls\b[^\n]*/grant\b", RegexOptions.IgnoreCase), "放宽文件权限"),
        (new Regex(@"\btaskkill\s+/f\b|\bStop-Process\b[^\n]*-Force", RegexOptions.IgnoreCase), "强制结束进程"),
        (new Regex(@"\bsc\s+delete\b|\bnet\s+user\b", RegexOptions.IgnoreCase), "系统服务或账户操作"),
        (new Regex(@"\bdocker\s+(rm|rmi|system\s+prune)\b", RegexOptions.IgnoreCase), "删除容器或镜像"),
        (new Regex(@"\b(ssh|scp)\b", RegexOptions.IgnoreCase), "远程连接或文件传输")
    };

    public RiskPlan Evaluate(string? toolName, JsonElement? input, string workspace, string mode)
    {
        var tool = string.IsNullOrWhiteSpace(toolName) ? "unknown" : toolName.Trim();
        var kind = Aliases.TryGetValue(tool, out var mapped) ? mapped : ToolKind.Other;
        var cwd = string.IsNullOrWhiteSpace(workspace) ? Environment.CurrentDirectory : workspace;

        var pathRaw = JsonHelpers.Str(input, "file_path", "path", "target_file", "filePath", "file");
        var command = kind == ToolKind.Bash
            ? JsonHelpers.Str(input, "command", "cmd", "script", "shell_command", "command_line")
            : null;

        string? fullPath = null;
        string? relativePath = null;
        if (!string.IsNullOrWhiteSpace(pathRaw))
        {
            try
            {
                var full = Path.GetFullPath(Path.IsPathRooted(pathRaw) ? pathRaw : Path.Combine(cwd, pathRaw));
                fullPath = full;
                var relative = Path.GetRelativePath(cwd, full);
                relativePath = relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
                    ? full
                    : relative.Replace('\\', '/');
            }
            catch
            {
                fullPath = null;
                relativePath = pathRaw;
            }
        }

        var reasons = new List<string>();
        var dangerous = false;

        if (kind == ToolKind.Bash && !string.IsNullOrWhiteSpace(command))
        {
            foreach (var (regex, reason) in CommandRisks)
            {
                if (regex.IsMatch(command))
                {
                    reasons.Add(reason);
                    dangerous = true;
                }
            }
        }

        if (kind == ToolKind.Write && fullPath is not null)
        {
            foreach (var reason in PathReasons(cwd, fullPath))
            {
                reasons.Add(reason);
                dangerous = true;
            }
        }

        var normalizedMode = (mode ?? "").Trim().ToLowerInvariant();
        var intercepted = normalizedMode switch
        {
            "off" => false,
            "risky" => kind == ToolKind.Bash ? dangerous : kind == ToolKind.Write && dangerous,
            "writes" => kind == ToolKind.Write || (kind == ToolKind.Bash && dangerous),
            "all" => kind is ToolKind.Write or ToolKind.Bash,
            _ => false
        };

        var action = kind switch
        {
            ToolKind.Bash => "执行命令",
            ToolKind.Write => IsEditTool(tool) ? "编辑" : "写入",
            _ => "调用"
        };

        var summary = kind switch
        {
            ToolKind.Bash => Shorten(command ?? tool, 180),
            ToolKind.Write when relativePath is not null => $"{action} {relativePath}",
            _ => tool
        };

        var level = kind switch
        {
            ToolKind.Bash when dangerous => "danger",
            ToolKind.Write when dangerous => "sensitive",
            ToolKind.Write => "write",
            _ => "info"
        };

        return new RiskPlan
        {
            Kind = kind,
            ToolName = tool,
            Action = action,
            Summary = summary,
            FilePath = fullPath,
            RelativePath = relativePath,
            Command = command,
            Input = input,
            Intercepted = intercepted,
            Level = level,
            Reasons = reasons.Distinct().ToList()
        };
    }

    public static bool IsEditTool(string toolName) => EditTools.Contains(toolName);

    public static bool IsWriteTool(string toolName)
        => Aliases.TryGetValue(toolName, out var kind) && kind == ToolKind.Write;

    private static IEnumerable<string> PathReasons(string workspace, string fullPath)
    {
        if (!IsInside(workspace, fullPath))
        {
            yield return "目标文件在工作区之外";
        }

        var normalized = fullPath.Replace('/', '\\').ToLowerInvariant();

        if (normalized.Contains("\\.git\\"))
        {
            yield return "修改 Git 内部数据";
        }

        if (normalized.Contains("\\.codebuddy\\"))
        {
            yield return "修改 CodeBuddy 配置或 Hooks";
        }

        if (normalized.Contains("\\.ssh\\"))
        {
            yield return "访问 SSH 密钥目录";
        }

        var name = Path.GetFileName(fullPath).ToLowerInvariant();

        if (name is ".env" or ".npmrc" or ".gitconfig" || name.StartsWith(".env.", StringComparison.Ordinal))
        {
            yield return $"敏感文件 {name}";
        }

        var extension = Path.GetExtension(name);
        if (extension is ".pem" or ".key" or ".pfx" or ".p12" or ".keystore" or ".jks")
        {
            yield return $"密钥或证书文件 {name}";
        }

        if (name.StartsWith("id_rsa", StringComparison.Ordinal) ||
            name.StartsWith("id_ed25519", StringComparison.Ordinal) ||
            name.Contains("credential", StringComparison.Ordinal) ||
            name.Contains("secret", StringComparison.Ordinal))
        {
            yield return "疑似凭据文件";
        }
    }

    private static bool IsInside(string workspace, string fullPath)
    {
        try
        {
            var root = Path.GetFullPath(workspace)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var target = Path.GetFullPath(fullPath);

            return target.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                   target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string Shorten(string text, int max)
    {
        var singleLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length <= max ? singleLine : singleLine[..max] + "…";
    }
}
