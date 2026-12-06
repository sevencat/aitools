using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;

// 用法：ProxyProbe [ws://127.0.0.1:47600 | octopus://pair?...] [prompt]
var target = args.Length > 0 ? args[0] : "ws://127.0.0.1:47600";
var promptText = args.Length > 1 ? args[1] : "只回复四个字：代理连通";

// 二维码里就是一个 octopus://pair 链接：按官方解析器读出来，用链接里的令牌与主机指纹配对。
var pairingLink = PairingLink.TryParse(target);

Console.WriteLine(pairingLink is null ? $"连接 {target} …" : $"按配对链接连接：{pairingLink.Name}（{pairingLink.DeviceId}）");

var identity = DeviceIdentity.Create();
var hello = new HelloMessage
{
    Protocol = RemoteProtocol.Version,
    AppVersion = "proxy-probe/0.1",
    Capabilities =
    [
        RemoteMethods.CapabilityWorkspace,
        RemoteMethods.CapabilityAcpGui
    ]
};

var address = pairingLink is null
    ? target
    : pairingLink.Addresses.FirstOrDefault() ?? $"ws://127.0.0.1:47600";

Console.WriteLine($"使用地址 {address} …");

var transport = await WebSocketTransport.ConnectAsync(new Uri(address));
var client = await RemoteHostClient.ConnectAsync(
    transport,
    identity,
    new DeviceDescription("proxy-probe", DeviceKind.Phone),
    pairingLink is null ? PeerExpectation.AnyForPairing : PeerExpectation.WithFingerprint(pairingLink.Fingerprint),
    hello,
    pairingLink is null
        ? new ConnectOptions { RequestPairing = true }
        : new ConnectOptions { RequestPairing = true, Token = pairingLink.Token });

await using (client)
{
    Console.WriteLine($"已连上 host：{client.HostDescription.Name}（{client.Host.DeviceId}）");
    Console.WriteLine($"host 信息：{client.Info?.Name} / {client.Info?.Os} / {client.Info?.AppVersion}");
    Console.WriteLine();

    var projects = await client.ListProjectsAsync();
    Console.WriteLine($"项目 {projects.Count} 个");

    foreach (var project in projects)
    {
        Console.WriteLine($"  [{project.Id}] {project.Name}  {project.Path}");

        var items = await client.ListItemsAsync(project.Id);
        Console.WriteLine($"   会话 {items.Count} 个");

        foreach (var item in items)
        {
            Console.WriteLine($"     [{item.Id}] {item.Title}  kind={item.Kind} surface={item.Surface} activity={item.Activity}");
        }

        var agents = await client.ListAgentsAsync();
        Console.WriteLine($"   智能体：{string.Join(", ", agents.Select(a => $"{a.Name}(acp={a.SupportsAcp})"))}");

        if (items.Count == 0) continue;

        var conversation = items[0];
        var snapshot = await client.AttachConversationAsync(conversation.Id);
        Console.WriteLine($"   已附加对话：state={snapshot.State} 条目={snapshot.Entries.Count}");

        foreach (var entry in snapshot.Entries.TakeLast(5))
        {
            var text = entry.Text is { Length: > 80 } ? entry.Text[..80] + "…" : entry.Text;
            Console.WriteLine($"     · {entry.Kind,-10} {text}");
        }

        client.AcpUpdated += update =>
        {
            foreach (var entry in update.Upserts)
            {
                var text = entry.Text is { Length: > 120 } ? entry.Text[..120] + "…" : entry.Text;
                Console.WriteLine($"     ↑ {entry.Kind,-10} {text}");
            }

            if (update.State is { } state) Console.WriteLine($"     ≈ state={state}");
            if (update.Removed.Count > 0) Console.WriteLine($"     − 移除 {string.Join(",", update.Removed)}");
        };

        Console.WriteLine();
        Console.WriteLine($"发送提示：{promptText}");
        await client.SendPromptAsync(conversation.Id, promptText);

        Console.WriteLine("观察 12 秒（看回复是否经代理实时传回）…");
        await Task.Delay(TimeSpan.FromSeconds(12));

        var after = await client.AttachConversationAsync(conversation.Id);
        var last = after.Entries.LastOrDefault(e => e.Kind == AcpEntryKinds.Assistant);
        Console.WriteLine();
        Console.WriteLine($"最终 state={after.State}，最后一条助手消息：{(last?.Text is { Length: > 200 } t ? t[..200] : last?.Text)}");
    }
}

Console.WriteLine();
Console.WriteLine("完成。");
