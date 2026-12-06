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

            if (document.RootElement.TryGetProperty("displayName", out var node) &&
                node.ValueKind == JsonValueKind.String)
            {
                var saved = (node.GetString() ?? "").Trim();
                if (saved.Length > 0) return Clamp(saved);
            }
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
            File.WriteAllText(_file, JsonSerializer.Serialize(new { displayName = DisplayName }, Json));
        }
        catch (Exception)
        {
            // 存不下来也不影响本次运行。
        }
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
