using Octopus.CodeBuddyProxy;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;

var options = ProxyOptions.Parse(args);

Console.WriteLine($"IDE 桥接：{options.IdeUrl}");

using var ide = new IdeBridgeClient(new Uri(options.IdeUrl));
await ide.WaitForReadyAsync(TimeSpan.FromSeconds(30), default);

var state = await ide.GetStateAsync();
Console.WriteLine($"已连上 IDE：{state.Cwd}");
Console.WriteLine($"当前对话：{state.ConversationId ?? "(无)"}");

var workspace = new CodeBuddyWorkspace(ide, options);
var identity = await DeviceIdentityStore.LoadOrCreateAsync(null, options.IdentityFile);
var devices = new PairedPeerStore(options.DevicesFile);

var hello = new HelloMessage
{
    Protocol = RemoteProtocol.Version,
    AppVersion = "0.1.0",
    Capabilities =
    [
        RemoteMethods.CapabilityWorkspace,
        RemoteMethods.CapabilityFiles,
        RemoteMethods.CapabilityAcpGui,
        RemoteMethods.CapabilityBrowse
    ]
};

await using var host = new RemoteHostService(
    identity,
    () => new DeviceDescription(options.HostName, DeviceKind.Desktop),
    devices,
    workspace,
    hello);

if (!string.IsNullOrWhiteSpace(options.Password))
{
    host.SetAccessPassword(options.Password);
    Console.WriteLine($"访问密码：{AccessPassword.Format(AccessPassword.Normalize(options.Password)!)}");
}

if (options.TrustAll)
{
    // 仅限本机/可信局域网：任何配对请求都放行，不找人对六位数字。
    host.AutoTrustPeer = (_, _, _) => Task.FromResult(true);
    Console.WriteLine("配对策略：信任所有设备（--trust-all）");
}

host.OpenPairing(TimeSpan.FromHours(8));

host.Changed += () =>
{
    foreach (var request in host.PairingRequests)
    {
        Console.WriteLine($"配对请求：{request.Device.Name}（{request.DeviceId[..Math.Min(8, request.DeviceId.Length)]}）SAS={request.Sas}");

        if (options.TrustAll || !string.IsNullOrWhiteSpace(options.Password))
        {
            request.Allow();
            Console.WriteLine("  → 已放行");
        }
    }
};

host.StartLan(options.LanPort);

var port = host.LanPort ?? options.LanPort;
var fingerprint = Convert.ToBase64String(identity.PublicKey.Fingerprint());

Console.WriteLine();
Console.WriteLine($"host 设备 id：{identity.Id}");
Console.WriteLine($"host 公钥指纹（SHA-256, Base64）：{fingerprint}");
Console.WriteLine($"局域网地址：ws://127.0.0.1:{port}/octopus/v1");
Console.WriteLine("客户端用「添加主机 / 配对」填 127.0.0.1:" + port + "，本机调试可加 --trust-all 免确认。");

// 中继（Octopus 的服务器）：设备不在同一局域网时，靠它把两端接起来。
// 注意 host 只是「注册 + 等待被叫」，真正的数据仍在两端的 SecureChannel 里，中继看不到明文。
RelayHostLink? relayLink = null;

if (!string.IsNullOrWhiteSpace(options.RelayUrl))
{
    // RelaySession 负责登录、保存刷新令牌、每次连接前换新的访问令牌——和桌面版是同一套实现。
    var store = new FileRelaySessionStore(Path.Combine(options.StateDir, "relay-session.json"));
    var session = new RelaySession(() => options.RelayUrl, store, () => Task.FromResult(identity));

    await session.LoadAsync();

    if (!await session.IsUsableAsync())
    {
        Console.WriteLine("还没有登录过这个中继，开始设备登录：");
        var login = await session.BeginSignInAsync(options.HostName, default);
        Console.WriteLine($"  在浏览器打开：{login.VerificationUriComplete}");
        Console.WriteLine($"  或访问 {login.VerificationUri} 并输入代码 {login.UserCode}");
        Console.WriteLine($"  （{login.ExpiresAt:HH:mm:ss} 前有效）");

        var result = await session.CompleteSignInAsync(login, default);

        if (result != RelaySignInResult.SignedIn)
        {
            Console.WriteLine($"登录未完成：{result}，只保留局域网模式。");
        }
        else
        {
            Console.WriteLine($"已登录：{session.Account?.Name} <{session.Account?.Email}>");
        }
    }
    else
    {
        Console.WriteLine($"已登录中继：{session.Account?.Name} <{session.Account?.Email}>");
    }

    if (await session.IsUsableAsync())
    {
        relayLink = new RelayHostLink(
            (fresh, ct) => session.GetAsync(fresh, ct),
            identity,
            () => options.HostName,
            transport => host.ServeAsync(transport));

        relayLink.Changed += () => Console.WriteLine($"中继状态：{relayLink.State} {relayLink.Error}");
        relayLink.Start();

        Console.WriteLine($"中继地址：{options.RelayUrl}");
        Console.WriteLine("设备端在 Octopus 客户端里用下面这个 host 设备 id 经中继连接。");
    }
}

Console.WriteLine();
Console.WriteLine("Ctrl+C 退出。");

var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopping.Cancel();
};

try
{
    await Task.Delay(Timeout.Infinite, stopping.Token);
}
catch (OperationCanceledException)
{
    Console.WriteLine("退出。");
}
finally
{
    if (relayLink is not null) await relayLink.DisposeAsync();
}
