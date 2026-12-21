using System.Net;
using System.Text;
using System.Text.Json;

namespace CodeBuddyDesk;

/// <summary>
/// 本机设置：设备标识（服务器与手机端看到的那个名字）。
/// 缺省 <c>cbd-&lt;机器名&gt;</c>，可在界面上改，改动立刻生效（下一次握手与二维码都用新名字）。
/// </summary>
public sealed class DeskSettings
{
    /// <summary>DeviceDescription.Name 在网线上的上限，单位是 UTF-8 字节。</summary>
    public const int MaxNameBytes = 64;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _file;

    public DeskSettings(string stateDirectory)
    {
        StateDirectory = stateDirectory;
        _file = Path.Combine(stateDirectory, "settings.json");
        DisplayName = Load();
    }

    public string StateDirectory { get; }

    /// <summary>缺省标识：cbd + 机器名，例如 <c>cbd-DESKTOP-272I8QA</c>。</summary>
    public static string DefaultDisplayName
    {
        get
        {
            var machine = SafeMachineName();
            return machine.Length == 0 ? "cbd" : "cbd-" + machine;
        }
    }

    public string DisplayName { get; private set; }

    /// <summary>中继地址；空串表示用官方 <c>https://octoterm.si</c>。自建中继时填自己的。</summary>
    public string RelayUrl { get; private set; } = "";

    /// <summary>
    /// 自建中继的访问密钥（Access Key）。填了就直接用它登录，不走浏览器设备码那一步；
    /// 留空则用设备码登录（官方中继只支持这种方式）。
    /// </summary>
    public string RelayAccessKey { get; private set; } = "";

    /// <summary>启动时自动开主机并连中继（缺省开）。</summary>
    public bool AutoStart { get; private set; } = true;

    /// <summary>
    /// 空闲时自动继续：agent 空闲而 <c>bds ready</c> 还有任务时，自动发一句「继续」。
    /// 缺省**关**——自动给编码 agent 下指令会烧 token、也可能改错东西，必须由人显式打开。
    /// </summary>
    public bool AutoContinue { get; private set; }

    /// <summary>
    /// 发送给手机/中继时去掉「深度思考」内容（界面里默认折叠的隐藏部分）。
    /// 缺省开：这部分通常只是排查细节，没必要跟着对话一起转发。
    /// 只影响远端，桌面端本地仍保留并可展开。
    /// </summary>
    public bool HideReasoningFromRemote { get; private set; } = true;

    /// <summary>禁止电脑因空闲自动进入睡眠/休眠。缺省关。</summary>
    public bool PreventSleep { get; private set; }

    /// <summary>每 1 分钟清空一次回收站（永久删除）。缺省关。</summary>
    public bool EmptyRecycleBin { get; private set; }

    /// <summary>把聊天消息写入 BLite 调试日志表。缺省关。</summary>
    public bool WriteChatLog { get; private set; }

    /// <summary>切换「空闲时自动继续」。</summary>
    public void SetAutoContinue(bool enabled)
    {
        AutoContinue = enabled;
        Save();
    }

    /// <summary>切换「远端不发送深度思考」。</summary>
    public void SetHideReasoningFromRemote(bool enabled)
    {
        HideReasoningFromRemote = enabled;
        Save();
    }

    /// <summary>切换「禁止电脑进入睡眠/休眠」。</summary>
    public void SetPreventSleep(bool enabled)
    {
        PreventSleep = enabled;
        Save();
    }

    /// <summary>切换「定期清空回收站」。</summary>
    public void SetEmptyRecycleBin(bool enabled)
    {
        EmptyRecycleBin = enabled;
        Save();
    }

    /// <summary>切换「写聊天调试日志到 BLite」。</summary>
    public void SetWriteChatLog(bool enabled)
    {
        WriteChatLog = enabled;
        Save();
    }

    /// <summary>切换「启动时自动开主机 + 连中继」。</summary>
    public void SetAutoStart(bool enabled)
    {
        AutoStart = enabled;
        Save();
    }

    /// <summary>改名字：空串回落到缺省值，超长按 64 字节截断。返回最终生效的名字。</summary>
    public string Rename(string? name)
    {
        var wanted = (name ?? "").Trim();

        DisplayName = wanted.Length == 0 ? DefaultDisplayName : Clamp(wanted);
        Save();
        return DisplayName;
    }

    /// <summary>
    /// 截到 64 个 UTF-8 字节以内，且不切碎字符。
    /// 名字走 DeviceDescription，超长会被底层直接截断，这里先自己收好，避免界面上显示的名字与线上不一致。
    /// </summary>
    public static string Clamp(string name)
    {
        if (Encoding.UTF8.GetByteCount(name) <= MaxNameBytes) return name;

        var builder = new StringBuilder(name.Length);
        var used = 0;

        foreach (var rune in name.EnumerateRunes())
        {
            var size = rune.Utf8SequenceLength;
            if (used + size > MaxNameBytes) break;

            builder.Append(rune.ToString());
            used += size;
        }

        return builder.ToString();
    }

    private string Load()
    {
        try
        {
            if (!File.Exists(_file))
            {
                // 第一次运行就把缺省值落盘：机器名以后变了也不至于悄悄换掉服务器上认得的这台机器。
                var initial = DefaultDisplayName;
                DisplayName = initial;
                Save();
                return initial;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_file));

            var root = document.RootElement;
            var missingAutoStart = !root.TryGetProperty("autoStart", out _);

            if (root.TryGetProperty("relayUrl", out var relayUrl) && relayUrl.ValueKind == JsonValueKind.String)
            {
                RelayUrl = (relayUrl.GetString() ?? "").Trim();
            }

            if (root.TryGetProperty("relayAccessKey", out var accessKey) && accessKey.ValueKind == JsonValueKind.String)
            {
                RelayAccessKey = (accessKey.GetString() ?? "").Trim();
            }

            if (root.TryGetProperty("autoStart", out var autoStart))
            {
                // 缺省 true：旧配置文件里没有这个键时保持自动启动。
                AutoStart = autoStart.ValueKind != JsonValueKind.False;
            }

            if (root.TryGetProperty("autoContinue", out var autoContinue))
            {
                // 缺省 false：没有这个键就当没开过，绝不默认自动催 agent。
                AutoContinue = autoContinue.ValueKind == JsonValueKind.True;
            }

            if (root.TryGetProperty("hideReasoningFromRemote", out var hideReasoning))
            {
                // 缺省 true：旧配置没有这个键时按「不转发思考内容」处理。
                HideReasoningFromRemote = hideReasoning.ValueKind != JsonValueKind.False;
            }

            if (root.TryGetProperty("preventSleep", out var preventSleep))
            {
                // 缺省 false：旧配置没有这个键时按关处理。
                PreventSleep = preventSleep.ValueKind == JsonValueKind.True;
            }

            if (root.TryGetProperty("emptyRecycleBin", out var emptyRecycleBin))
            {
                // 缺省 false：自动永久删除文件必须由人显式开启。
                EmptyRecycleBin = emptyRecycleBin.ValueKind == JsonValueKind.True;
            }

            if (root.TryGetProperty("writeChatLog", out var writeChatLog))
            {
                // 缺省 false：调试日志默认不落盘。
                WriteChatLog = writeChatLog.ValueKind == JsonValueKind.True;
            }

            string result;

            if (root.TryGetProperty("displayName", out var node) &&
                node.ValueKind == JsonValueKind.String &&
                (node.GetString() ?? "").Trim() is { Length: > 0 } saved)
            {
                result = Clamp(saved);
            }
            else
            {
                result = DefaultDisplayName;
            }

            DisplayName = result;

            // 旧配置文件缺 autoStart 键：补写一次，让 settings.json 始终是完整的当前形态。
            if (missingAutoStart) Save();

            return result;
        }
        catch (Exception)
        {
            // 配置损坏就用缺省值。
        }

        return DefaultDisplayName;
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);

            var payload = new
            {
                displayName = DisplayName,
                relayUrl = RelayUrl,
                relayAccessKey = RelayAccessKey,
                autoStart = AutoStart,
                autoContinue = AutoContinue,
                hideReasoningFromRemote = HideReasoningFromRemote,
                preventSleep = PreventSleep,
                emptyRecycleBin = EmptyRecycleBin,
                writeChatLog = WriteChatLog
            };

            File.WriteAllText(_file, JsonSerializer.Serialize(payload, Json));
        }
        catch (Exception)
        {
            // 存不下来也不影响本次运行。
        }
    }

    /// <summary>改中继地址；空串回落到官方地址。与标识一起落盘。</summary>
    public void SetRelay(string? relayUrl, string? accessKey)
    {
        RelayUrl = string.IsNullOrWhiteSpace(relayUrl) ? "" : relayUrl.Trim();
        RelayAccessKey = (accessKey ?? "").Trim();
        Save();
    }

    private static string SafeMachineName()
    {
        try
        {
            var name = Dns.GetHostName().Trim();
            return name.Length == 0 ? Environment.MachineName.Trim() : name;
        }
        catch (Exception)
        {
            return Environment.MachineName.Trim();
        }
    }
}
