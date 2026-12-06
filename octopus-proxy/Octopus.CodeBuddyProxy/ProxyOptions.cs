namespace Octopus.CodeBuddyProxy;

/// <summary>命令行参数。</summary>
public sealed class ProxyOptions
{
    public string IdeUrl { get; private set; } = "http://127.0.0.1:5271";

    public int LanPort { get; private set; } = 47600;

    public string? Password { get; private set; }

    public bool TrustAll { get; private set; }

    /// <summary>中继地址，如 https://octoterm.si；null 时只在本机/局域网可用。</summary>
    public string? RelayUrl { get; private set; }

    /// <summary>中继访问令牌文件；每次重连都重新读，方便用别的方式刷新短令牌。</summary>
    public string? RelayTokenFile { get; private set; }

    public string HostName { get; private set; } = "CodeBuddy IDE";

    /// <summary>
    /// 配置与设备密钥的目录：默认就是 exe 同目录，整个文件夹拷走即可。
    /// 可以用 --state 指到别处。
    /// </summary>
    public string StateDir { get; private set; } =
        AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public string IdentityFile => Path.Combine(StateDir, "device-key.json");

    public string DevicesFile => Path.Combine(StateDir, "devices.json");

    public static ProxyOptions Parse(string[] args)
    {
        var options = new ProxyOptions();

        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;

            switch (args[i])
            {
                case "--ide" when value is not null:
                    options.IdeUrl = value;
                    i++;
                    break;
                case "--lan" when value is not null && int.TryParse(value, out var port):
                    options.LanPort = port;
                    i++;
                    break;
                case "--password" when value is not null:
                    options.Password = value;
                    i++;
                    break;
                case "--trust-all":
                    options.TrustAll = true;
                    break;
                case "--relay" when value is not null:
                    options.RelayUrl = value;
                    i++;
                    break;
                case "--relay-token-file" when value is not null:
                    options.RelayTokenFile = value;
                    i++;
                    break;
                case "--name" when value is not null:
                    options.HostName = value;
                    i++;
                    break;
                case "--state" when value is not null:
                    options.StateDir = value;
                    i++;
                    break;
                case "--help":
                case "-h":
                    PrintUsage();
                    Environment.Exit(0);
                    break;
            }
        }

        Directory.CreateDirectory(options.StateDir);
        return options;
    }

    public static void PrintUsage()
    {
        Console.WriteLine("""
            用法：Octopus.CodeBuddyProxy [选项]

              --ide <url>        ide-signal 控制口，默认 http://127.0.0.1:5271
              --lan <port>       局域网监听端口，默认 47600（0 = 随机）
              --password <pw>    八位访问密码，同账号设备免确认进入
              --trust-all        局域网内任何设备配对都直接放行（仅本机调试用）
              --relay <url>      中继地址，如 https://octoterm.si（需配合 --relay-token-file）
              --relay-token-file <file>
                                 中继访问令牌；每次重连都会重新读取该文件
              --name <name>      设备名，默认 "CodeBuddy IDE"
              --state <dir>      设备密钥与配对记录的存放目录
            """);
    }
}
