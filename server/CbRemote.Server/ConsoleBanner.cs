namespace CbRemote.Server;

public static class ConsoleBanner
{
    public static void Print(WebApplication app, RemoteOptions options)
    {
        var mode = options.Mode;
        try
        {
            mode = app.Services.GetRequiredService<ModeState>().Current;
        }
        catch
        {
            // 启动横幅不依赖 DI。
        }

        var urls = app.Urls.Count > 0 ? app.Urls.ToArray() : new[] { "http://localhost:5170" };
        var local = urls
            .Select(u => u.Replace("0.0.0.0", "localhost", StringComparison.Ordinal)
                          .Replace("[::]", "localhost", StringComparison.Ordinal))
            .FirstOrDefault() ?? urls[0];

        Console.WriteLine();
        Console.WriteLine($"  CB Remote Desk {AppInfo.Version} 已启动");
        Console.WriteLine($"  面板地址   {local}/?token={options.ResolvedToken}");
        Console.WriteLine($"  访问令牌   {options.ResolvedToken}");
        Console.WriteLine($"  审批模式   {mode} (off / risky / writes / all)");
        Console.WriteLine($"  数据目录   {options.ResolvedDataDir}");
        Console.WriteLine("  提示       局域网访问时把 localhost 换成本机 IP；首次监听 0.0.0.0 时 Windows 可能弹出防火墙提示");
        Console.WriteLine();
    }
}
