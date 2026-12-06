using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;

namespace CodeBuddyDesk;

/// <summary>
/// 在界面进程里跑一个 Octopus host，两种入口：
///   局域网：设备直接连 ws://本机IP:端口；
///   中继：host 注册到 Octopus 服务器，手机端登录同一账号后按设备 id 连接（跨网络只能靠这条）。
///
/// 中继只搬运密文；数据仍在两端 SecureChannel 里。关掉窗口即下线。
/// </summary>
public sealed class OctopusHostRunner : IAsyncDisposable
{
    /// <summary>官方服务地址，与 Octopus 桌面版一致（ServiceEndpoints.DefaultOfficialServiceUrl）。</summary>
    public const string DefaultRelayUrl = "https://octoterm.si";

    private readonly DeskModel _model;
    private readonly Func<int, IdeConnection?> _connectionOf;
    private readonly string _stateDirectory;
    private readonly int _port;
    private readonly DeskSettings _settings;

    private RemoteHostService? _host;
    private DeviceIdentity? _identity;
    private Task? _watch;
    private RelaySession? _relaySession;
    private RelayHostLink? _relayLink;

    public OctopusHostRunner(DeskModel model, Func<int, IdeConnection?> connectionOf, DeskSettings settings, int port)
    {
        _model = model;
        _connectionOf = connectionOf;
        _settings = settings;
        _stateDirectory = settings.StateDirectory;
        _port = port;
    }

    public bool IsRunning => _host is not null;

    public string DeviceId => _identity?.Id ?? "";

    public int Port => _host?.LanPort ?? 0;

    /// <summary>服务器与手机端看到的名字；缺省 cbd-机器名，可在界面上改。</summary>
    public string HostName => _settings.DisplayName;

    public string PairingCode { get; private set; } = "";

    /// <summary>正在等配对的那个设备；界面上点「允许」时用它。</summary>
    public string PendingDeviceId { get; private set; } = "";

    /// <summary>无人值守测试用：任何配对请求直接放行。</summary>
    public bool AutoAllow { get; set; }

    // ------------------------------------------------------------------ 中继状态（界面显示）

    public string RelayUrl { get; private set; } = "";

    public bool RelayOnline => _relayLink?.State == RelayLinkState.Online;

    public string RelayStatus { get; private set; } = "未连接";

    public string? RelayError => _relayLink?.Error;

    /// <summary>登录还没完成时，给用户去浏览器确认的地址与验证码。</summary>
    public string? RelaySignInUrl { get; private set; }

    public string? RelaySignInCode { get; private set; }

    public async Task StartAsync()
    {
        if (_host is not null) return;

        Directory.CreateDirectory(_stateDirectory);

        _identity = await DeviceIdentityStore.LoadOrCreateAsync(null, Path.Combine(_stateDirectory, "device-key.json"))
            .ConfigureAwait(false);

        var devices = new PairedPeerStore(Path.Combine(_stateDirectory, "devices.json"));
        var workspace = new DeskWorkspace(_model, _connectionOf, () => _settings.DisplayName);

        var host = new RemoteHostService(
            _identity,
            // 每次握手都现取名字：界面上改了标识，下一次连接就用新的，不必重启。
            () => new DeviceDescription(_settings.DisplayName, DeviceKind.Desktop),
            devices,
            workspace,
            new HelloMessage
            {
                Protocol = RemoteProtocol.Version,
                AppVersion = "1.0",
                Capabilities =
                [
                    RemoteMethods.CapabilityWorkspace,
                    RemoteMethods.CapabilityFiles,
                    RemoteMethods.CapabilityAcpGui,
                    RemoteMethods.CapabilityBrowse
                ]
            });

        // 配对窗口开着：设备连上来会在界面上显示六位码，点「允许」才进。
        host.OpenPairing(TimeSpan.FromHours(8));
        host.StartLan(_port, System.Net.IPAddress.Any);

        _host = host;

        var lanPort = host.LanPort ?? _port;
        _model.SetHost($"已启动 · ws://127.0.0.1:{lanPort} · 设备 {_identity.Id}", lanPort, _identity.Id);

        _watch = Task.Run(async () =>
        {
            while (!_disposed)
            {
                try
                {
                    var count = host.Connections.Count;
                    _model.SetClients(count);

                    foreach (var request in host.PairingRequests)
                    {
                        PairingCode = request.Sas;
                        PendingDeviceId = request.DeviceId;

                        if (AutoAllow || TakePairingConsent(request.DeviceId)) request.Allow();
                    }

                    if (host.PairingRequests.Count == 0)
                    {
                        PairingCode = "";
                        PendingDeviceId = "";
                    }
                }
                catch (Exception)
                {
                    // host 停了就结束。
                }

                await Task.Delay(1000).ConfigureAwait(false);
            }
        });
    }

    // ------------------------------------------------------------------ 中继

    /// <summary>
    /// 把 host 注册到中继服务器，手机端登录同一账号后就能按设备 id 连进来。
    /// 第一次要在这台电脑上确认一次登录（浏览器里输入验证码），之后令牌自动续期。
    /// </summary>
    public async Task ConnectRelayAsync(string? relayUrl = null, CancellationToken cancellationToken = default)
    {
        if (_host is null) throw new InvalidOperationException("先启动 host 再连中继。");

        // 防重入：界面加载事件可能触发两次，两个登录流程并发会互相覆盖验证码。
        if (Interlocked.Exchange(ref _relayBusy, 1) == 1) return;

        try
        {
            await ConnectRelayCoreAsync(relayUrl, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _relayBusy, 0);
        }
    }

    private int _relayBusy;

    private async Task ConnectRelayCoreAsync(string? relayUrl, CancellationToken cancellationToken)
    {
        var url = string.IsNullOrWhiteSpace(relayUrl)
            ? (string.IsNullOrWhiteSpace(RelayUrl) ? DefaultRelayUrl : RelayUrl)
            : relayUrl.Trim();

        RelayUrl = url;
        RelayStatus = "连接中…";
        RelaySignInUrl = null;
        RelaySignInCode = null;

        _relaySession = null;
        _relaySession = new RelaySession(
            () => RelayUrl,
            new RelaySessionFile(Path.Combine(_stateDirectory, "relay-session.json")),
            () => Task.FromResult(_identity!));

        try
        {
            await _relaySession.LoadAsync().ConfigureAwait(false);

            if (!await _relaySession.IsUsableAsync().ConfigureAwait(false))
            {
                // 设备码登录：把验证地址与验证码交给界面，等用户在浏览器里确认。
                var login = await _relaySession.BeginSignInAsync(HostName, cancellationToken).ConfigureAwait(false);

                RelaySignInUrl = login.VerificationUriComplete.ToString();
                RelaySignInCode = login.UserCode;
                RelayStatus = $"等待登录确认：{login.UserCode}";

                var result = await _relaySession.CompleteSignInAsync(login, cancellationToken).ConfigureAwait(false);

                RelaySignInUrl = null;
                RelaySignInCode = null;

                if (result != RelaySignInResult.SignedIn)
                {
                    RelayStatus = "登录未完成：" + result;
                    return;
                }

                RelayStatus = "已登录 " + (_relaySession.Account?.Name ?? "");
            }

            var account = _relaySession.Account;
            RelayStatus = $"已登录 {(account is null ? "" : account.Name + " <" + account.Email + ">")}".Trim();

            _relayLink = new RelayHostLink(
                (fresh, ct) => _relaySession.GetAsync(fresh, ct),
                _identity!,
                () => HostName,
                transport => _host.ServeAsync(transport));

            _relayLink.Changed += () =>
            {
                RelayStatus = _relayLink.State switch
                {
                    RelayLinkState.Online => "已上线，手机可连",
                    RelayLinkState.Connecting => "连接中…",
                    _ => "失败：" + (_relayLink.Error ?? "未知原因")
                };
            };

            _relayLink.Start();
        }
        catch (Exception error)
        {
            RelayStatus = "中继失败：" + error.Message;
        }
    }

    /// <summary>中继上线后给用户的连接信息（手机端按设备 id 找到这台机器）。</summary>
    public string RelaySummary => _relayLink is null
        ? RelayStatus
        : $"{RelayStatus} · {RelayUrl} · 设备 {DeviceId}";

    // ------------------------------------------------------------------ 配对链接与二维码

    /// <summary>
    /// 当前可用的配对链接（<c>octopus://pair?…</c>）；没有开 host 时为 null。
    /// 链接里带的地址：中继（若在线）在前，其次本机各局域网地址，
    /// 与官方桌面版 RemoteHostRuntime.LanAddresses + RelayAddress 的组织方式一致。
    /// </summary>
    public string? PairingLinkText { get; private set; }

    /// <summary>重新生成配对链接（令牌被用掉后必须换新的，否则 CreatePairingLink 返回 null）。</summary>
    public string? RefreshPairingLink()
    {
        if (_host is null)
        {
            PairingLinkText = null;
            return null;
        }

        var addresses = new List<string>(LanAddresses());

        // 中继方式要排在前面：手机不在同一局域网时只有它能连。
        if (RelayOnline) addresses.Insert(0, "octopus-relay://" + DeviceId);

        var link = _host.CreatePairingLink(addresses);

        if (link is null)
        {
            // CreatePairingLink 返回 null 只有两种原因：窗口没开，或令牌已被某台设备用掉。
            // 窗口若还开着就不要重开——OpenPairing 会拒绝正在等待确认的设备。
            if (_host.Pairing is not { IsOpen: true })
            {
                _host.OpenPairing(TimeSpan.FromHours(8));
            }

            if (_host.RefreshPairingToken())
            {
                link = _host.CreatePairingLink(addresses);
            }
        }

        PairingLinkText = link?.ToString();
        return PairingLinkText;
    }

    /// <summary>本机能连的局域网地址，格式与官方一致：<c>ws://ip:port</c>。</summary>
    public IReadOnlyList<string> LanAddresses()
    {
        var port = Port;
        if (port <= 0) return [];

        var found = new List<(string Address, bool HasGateway)>();

        try
        {
            foreach (var network in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (network.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (network.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;

                var properties = network.GetIPProperties();

                var hasGateway = properties.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                    !System.Net.IPAddress.Any.Equals(g.Address));

                foreach (var unicast in properties.UnicastAddresses)
                {
                    var address = unicast.Address;

                    if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    if (System.Net.IPAddress.IsLoopback(address)) continue;

                    // 只保留私有网段与链路本地（过滤 169.254 之外的无意义地址由解析端负责）。
                    if (!IsPrivate(address)) continue;

                    found.Add(($"ws://{address}:{port}", hasGateway));
                }
            }
        }
        catch (Exception)
        {
            // 网卡枚举失败就退回回环地址。
        }

        var addresses = found
            .OrderByDescending(item => item.HasGateway)
            .Select(item => item.Address)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();

        return addresses.Count > 0 ? addresses : [$"ws://127.0.0.1:{port}"];
    }

    private static bool IsPrivate(System.Net.IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out _)) return false;

        return bytes[0] == 10
            || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            || (bytes[0] == 192 && bytes[1] == 168)
            || (bytes[0] == 169 && bytes[1] == 254)
            || (bytes[0] == 100 && (bytes[1] & 0xC0) == 64);
    }

    /// <summary>界面上点「允许配对」时调用。</summary>
    public void AllowPairing(string deviceId)
    {
        lock (_consent)
        {
            _consent.Add(deviceId);
        }
    }

    private readonly HashSet<string> _consent = new(StringComparer.Ordinal);
    private bool _disposed;

    private bool TakePairingConsent(string deviceId)
    {
        lock (_consent)
        {
            return _consent.Remove(deviceId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;

        if (_watch is not null)
        {
            try { await _watch.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch (Exception) { }
        }

        if (_relayLink is not null)
        {
            await _relayLink.DisposeAsync().ConfigureAwait(false);
            _relayLink = null;
        }

        _relaySession = null;
        _relaySession = null;

        if (_host is not null)
        {
            await _host.DisposeAsync().ConfigureAwait(false);
            _host = null;
        }

        _identity?.Dispose();
        _identity = null;

        _model.SetHost("已停止", 0, "");
        _model.SetClients(0);
    }
}
