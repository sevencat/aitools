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
    private CancellationTokenSource? _relayCts;
    private Task? _relayKeepFresh;

    // ------------------------------------------------------------------ 中继下发的通知（界面显示）

    private readonly object _noticeGate = new();
    private readonly List<string> _relayEvents = [];
    private string _relayNoticeKind = "";
    private string _relayNoticeText = "";

    /// <summary>最近一条中继通知（设备被移除、空闲提醒、热更新要求），已格式化给界面直接显示。</summary>
    public string RelayNotice
    {
        get { lock (_noticeGate) return _relayNoticeText; }
    }

    public string RelayNoticeKind
    {
        get { lock (_noticeGate) return _relayNoticeKind; }
    }

    /// <summary>自检用：收到过的通知流水（kind:text）。</summary>
    public string RelayEventsSummary
    {
        get { lock (_noticeGate) return string.Join(" | ", _relayEvents); }
    }

    private void SetRelayNotice(string kind, string text)
    {
        lock (_noticeGate)
        {
            _relayNoticeKind = kind;
            _relayNoticeText = text;
            _relayEvents.Add($"{kind}:{text}");

            if (_relayEvents.Count > 20) _relayEvents.RemoveAt(0);
        }
    }

    private void ClearRelayNotice()
    {
        lock (_noticeGate)
        {
            _relayNoticeKind = "";
            _relayNoticeText = "";
        }
    }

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

    private volatile string _pairingCode = "";
    private volatile string _pendingDeviceId = "";
    private volatile string _pendingDeviceName = "";

    // 自检用：不经过真实握手，直接摆出一个「等待确认」的配对请求，验证界面渲染与按钮逻辑。
    private volatile string _checkPairingCode = "";
    private volatile string _checkPairingId = "";
    private volatile string _checkPairingName = "";

    private readonly object _pendingGate = new();
    private readonly Dictionary<string, PairingRequest> _pendingRequests = new(StringComparer.Ordinal);

    public string PairingCode => _checkPairingCode.Length > 0 ? _checkPairingCode : _pairingCode;

    /// <summary>正在等配对的那个设备；界面上点「允许」时用它。</summary>
    public string PendingDeviceId => _checkPairingId.Length > 0 ? _checkPairingId : _pendingDeviceId;

    /// <summary>正在等配对的设备名（对端自报的，界面上显示给人核对）。</summary>
    public string PendingDeviceName => _checkPairingName.Length > 0 ? _checkPairingName : _pendingDeviceName;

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
        var workspace = new DeskWorkspace(
            _model,
            _connectionOf,
            () => _settings.DisplayName,
            () => _settings.HideReasoningFromRemote);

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
        AppLog.Info("host", $"已启动 port={lanPort} device={_identity.Id} name={HostName}");

        _watch = Task.Run(async () =>
        {
            while (!_disposed)
            {
                try
                {
                    var count = host.Connections.Count;
                    _model.SetClients(count);

                    var requests = host.PairingRequests;

                    lock (_pendingGate)
                    {
                        _pendingRequests.Clear();

                        foreach (var item in requests) _pendingRequests[item.DeviceId] = item;
                    }

                    if (requests.Count > 0)
                    {
                        // 界面一次只展示一个请求：多个同时排队时显示最新的那个。
                        var request = requests[^1];
                        _pairingCode = request.Sas;
                        _pendingDeviceId = request.DeviceId;
                        _pendingDeviceName = request.Device.Name;

                        foreach (var item in requests)
                        {
                            if (AutoAllow || TakePairingConsent(item.DeviceId)) item.Allow();
                        }
                    }
                    else
                    {
                        _pairingCode = "";
                        _pendingDeviceId = "";
                        _pendingDeviceName = "";
                    }
                }
                catch (Exception error)
                {
                    // host 停了就结束。但要留下证据，否则只会看到「客户端数不再更新」。
                    AppLog.Error("host-watch", error);
                }

                await Task.Delay(1000).ConfigureAwait(false);
            }
        });
    }

    // ------------------------------------------------------------------ 中继

    /// <summary>
    /// 自动连接用：这台机器现在能不能不经人工确认就上中继。
    /// 满足其一即可——配置了访问密钥（自建中继），或者本地已有登录态。
    /// 都不满足就返回 false，交给用户手动点「连中继」走设备码流程。
    /// </summary>
    public async Task<bool> CanAutoConnectRelayAsync()
    {
        if (!string.IsNullOrWhiteSpace(_settings.RelayAccessKey)) return true;

        var url = string.IsNullOrWhiteSpace(_settings.RelayUrl) ? DefaultRelayUrl : _settings.RelayUrl;

        try
        {
            var probe = new RelaySession(
                () => url,
                new RelaySessionFile(Path.Combine(_stateDirectory, "relay-session.json")),
                () => Task.FromResult(_identity!));

            return await probe.IsUsableAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            AppLog.Error("relay-probe", error, "读取中继登录态失败");
            return false;
        }
    }

    /// <summary>
    /// 把 host 注册到中继服务器，手机端登录同一账号后就能按设备 id 连进来。
    /// 第一次要在这台电脑上确认一次登录（浏览器里输入验证码），之后令牌自动续期。
    /// </summary>
    /// <param name="autoOnly">
    /// true：只走「无需人工」的路径——没有登录态就放弃，绝不发起设备码登录。
    /// 自动启动用它，避免一开机就弹出一个等着人确认的登录框。
    /// </param>
    public async Task ConnectRelayAsync(string? relayUrl = null, CancellationToken cancellationToken = default, bool autoOnly = false)
    {
        if (_host is null) throw new InvalidOperationException("先启动 host 再连中继。");

        // 防重入：界面加载事件可能触发两次，两个登录流程并发会互相覆盖验证码。
        if (Interlocked.Exchange(ref _relayBusy, 1) == 1) return;

        try
        {
            await ConnectRelayCoreAsync(relayUrl, cancellationToken, autoOnly).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _relayBusy, 0);
        }
    }

    private int _relayBusy;

    private async Task ConnectRelayCoreAsync(string? relayUrl, CancellationToken cancellationToken, bool autoOnly)
    {
        var url = string.IsNullOrWhiteSpace(relayUrl)
            ? (string.IsNullOrWhiteSpace(_settings.RelayUrl) ? DefaultRelayUrl : _settings.RelayUrl)
            : relayUrl.Trim();

        RelayUrl = url;
        RelayStatus = "连接中…";
        RelaySignInUrl = null;
        RelaySignInCode = null;

        // 先停掉旧连接：两个 RelayHostLink 同时注册同一个设备 id，服务端会把先到的判成「被顶替」。
        await StopRelayAsync().ConfigureAwait(false);

        var session = new RelaySession(
            () => RelayUrl,
            new RelaySessionFile(Path.Combine(_stateDirectory, "relay-session.json")),
            () => Task.FromResult(_identity!));

        _relaySession = session;

        try
        {
            await session.LoadAsync().ConfigureAwait(false);

            if (!await session.IsUsableAsync().ConfigureAwait(false))
            {
                if (autoOnly && string.IsNullOrWhiteSpace(_settings.RelayAccessKey))
                {
                    // 自动启动只能无人工完成：没有登录态就安静退出，等用户自己点「连中继」。
                    RelayStatus = "未登录（点「连中继」登录后即可自动连）";
                    AppLog.Info("relay-auto", "没有可用的登录态，跳过自动连接");
                    return;
                }

                if (!string.IsNullOrWhiteSpace(_settings.RelayAccessKey))
                {
                    // 自建中继：访问密钥直接换令牌，不需要浏览器。
                    RelayStatus = "用访问密钥登录…";
                    await session.SignInWithKeyAsync(_settings.RelayAccessKey, HostName, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // 官方中继：设备码登录，把验证地址与验证码交给界面，等用户在浏览器里确认。
                    var login = await session.BeginSignInAsync(HostName, cancellationToken).ConfigureAwait(false);

                    RelaySignInUrl = login.VerificationUriComplete.ToString();
                    RelaySignInCode = login.UserCode;
                    RelayStatus = $"等待登录确认：{login.UserCode}";

                    var result = await session.CompleteSignInAsync(login, cancellationToken).ConfigureAwait(false);

                    RelaySignInUrl = null;
                    RelaySignInCode = null;

                    if (result != RelaySignInResult.SignedIn)
                    {
                        RelayStatus = "登录未完成：" + result;
                        return;
                    }
                }
            }

            var account = session.Account;
            RelayStatus = account is null
                ? "已登录"
                : $"已登录 {account.Name} <{account.Email}>";

            var link = new RelayHostLink(
                (fresh, ct) => session.GetAsync(fresh, ct),
                _identity!,
                () => HostName,
                transport => _host!.ServeAsync(transport));

            RelayStatus = "注册中…";

            link.Changed += OnRelayLinkChanged;
            link.DeviceRemoved += OnRelayDeviceRemoved;
            link.IdleWarning += OnRelayIdleWarning;
            link.HostUpdateRequested += OnRelayHostUpdateRequested;

            _relayLink = link;
            link.Start();

            // 刷新令牌 30 天不用会作废；官方也是每 12 小时问一次。
            _relayCts = new CancellationTokenSource();
            var keepFreshToken = _relayCts.Token;

            _relayKeepFresh = Task.Run(async () =>
            {
                try
                {
                    await session.KeepFreshAsync(TimeSpan.FromHours(12), keepFreshToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 退出时取消，正常结束。
                }
                catch (Exception error)
                {
                    AppLog.Error("relay-keepfresh", error, "中继令牌续期循环异常退出");
                }
            });

            AppLog.Info("relay", $"已登录并开始注册 url={url} device={DeviceId}");
        }
        catch (Exception error)
        {
            // 自动模式下「未登录」是预期结果，不该显示成失败，更不该写 ERROR 日志。
            if (autoOnly && IsNotSignedIn(error))
            {
                RelayStatus = "未登录（点「连中继」登录一次）";
                AppLog.Info("relay-auto", "未登录，跳过自动连接");
                return;
            }

            RelayStatus = "中继失败：" + error.Message;
            AppLog.Error("relay-connect", error, $"url={url} 访问密钥={(!string.IsNullOrWhiteSpace(_settings.RelayAccessKey) ? "有" : "无")}");
        }
    }

    /// <summary>是否是「没登录」这一类错误：官方中继在不带令牌时就是这么拒的。</summary>
    private static bool IsNotSignedIn(Exception error) =>
        error.Message.Contains("not signed in", StringComparison.OrdinalIgnoreCase)
        || error.Message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase)
        || error is RelayException { Failure: RelayFailure.Unauthorized };

    private void OnRelayLinkChanged()
    {
        var link = _relayLink;
        if (link is null) return;

        RelayStatus = link.State switch
        {
            RelayLinkState.Online => "已上线，手机可连",
            RelayLinkState.Connecting => "连接中…",
            _ => "失败：" + (link.Error ?? "未知原因")
        };

        // 上线后配对链接里才会带 octopus-relay://，让界面把二维码/链接重新取一次。
        if (link.State == RelayLinkState.Online) _ = Task.Run(RefreshPairingLinkSafe);
    }

    /// <summary>账号里移除了某台设备：立刻断掉它的活动连接，并在界面上留一句说明。</summary>
    private void OnRelayDeviceRemoved(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        var shortId = deviceId.Length <= 12 ? deviceId : deviceId[..12] + "…";
        SetRelayNotice("device-removed", $"设备 {shortId} 已被移出账号，连接已断开");
        AppLog.Info("relay", $"中继通知 device-removed id={deviceId}");

        var host = _host;
        if (host is null) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var count = await host.DisconnectDeviceAsync(deviceId).ConfigureAwait(false);
                AppLog.Info("relay", $"已断开被移除设备的连接 {count} 个 id={deviceId}");
            }
            catch (Exception error)
            {
                AppLog.Error("relay-device-removed", error, $"断开设备失败 id={deviceId}");
            }
        });
    }

    /// <summary>中继提醒即将因空闲自动休眠：只提示，不打断连接。</summary>
    private void OnRelayIdleWarning(int secondsRemaining)
    {
        SetRelayNotice("idle-warning", $"空闲 {secondsRemaining} 秒后将自动休眠");
        AppLog.Info("relay", $"中继通知 idle-warning seconds={secondsRemaining}");
    }

    /// <summary>中继要求热更新：本程序没有热更新流程，记下并要求并回报失败。</summary>
    private void OnRelayHostUpdateRequested(RelayHostUpdateRequest request)
    {
        SetRelayNotice("host-update", $"中继要求热更新到 {request.Version}（本程序不支持，已忽略）");
        AppLog.Info("relay", $"中继通知 host-update version={request.Version} url={request.DownloadUrl} size={request.Size}");

        var link = _relayLink;
        if (link is null) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await link.ReportHostUpdateStatusAsync("failed", request.Version, "hot update not supported").ConfigureAwait(false);
            }
            catch (Exception error)
            {
                AppLog.Error("relay-host-update", error, "回报热更新失败状态时出错");
            }
        });
    }

    /// <summary>自检用：直接触发一次中继通知处理（不依赖真实中继服务器）。</summary>
    public void SimulateRelayEventForCheck(string kind, string argument)
    {
        switch (kind)
        {
            case "device-removed":
                OnRelayDeviceRemoved(argument);
                break;
            case "idle-warning":
                OnRelayIdleWarning(int.TryParse(argument, out var seconds) ? seconds : 60);
                break;
            case "host-update":
                OnRelayHostUpdateRequested(new RelayHostUpdateRequest(
                    string.IsNullOrWhiteSpace(argument) ? "9.9.9" : argument,
                    "https://example.invalid/update",
                    new string('0', 64)));
                break;
        }
    }

    /// <summary>自检用：摆出一个等待确认的配对请求。</summary>
    public void SimulatePairingRequestForCheck(string deviceId, string name, string sas)
    {
        _checkPairingId = deviceId;
        _checkPairingName = name;
        _checkPairingCode = sas;
    }

    private void ClearCheckPairing()
    {
        _checkPairingCode = "";
        _checkPairingId = "";
        _checkPairingName = "";
    }

    private void RefreshPairingLinkSafe()
    {
        try { RefreshPairingLink(); }
        catch (Exception) { /* 配额内的重试，失败下次再取 */ }
    }

    /// <summary>断掉中继（保留登录态，下次直接复用）。</summary>
    public async Task StopRelayAsync()
    {
        if (_relayCts is not null)
        {
            try { _relayCts.Cancel(); } catch (ObjectDisposedException) { }
            _relayCts.Dispose();
            _relayCts = null;
        }

        if (_relayKeepFresh is not null)
        {
            try { await _relayKeepFresh.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception) { }

            _relayKeepFresh = null;
        }

        if (_relayLink is not null)
        {
            _relayLink.Changed -= OnRelayLinkChanged;
            _relayLink.DeviceRemoved -= OnRelayDeviceRemoved;
            _relayLink.IdleWarning -= OnRelayIdleWarning;
            _relayLink.HostUpdateRequested -= OnRelayHostUpdateRequested;

            try { await _relayLink.DisposeAsync().ConfigureAwait(false); }
            catch (Exception) { }

            _relayLink = null;
        }

        RelayStatus = "未连接";
        ClearRelayNotice();
    }

    /// <summary>中继上线后给用户的连接信息（手机端按设备 id 找到这台机器）。</summary>
    public string RelaySummary => _relayLink is null
        ? RelayStatus
        : $"{RelayStatus} · {RelayUrl} · 设备 {DeviceId}";

    /// <summary>
    /// 手机端跨网络中继地址：<c>octopus-relay://&lt;设备 id&gt;</c>。没上线时为空。
    /// 手机端拿到它就能连，不依赖任何局域网地址。
    /// </summary>
    public string RelayAddress =>
        RelayOnline && DeviceId.Length == 26 ? "octopus-relay://" + DeviceId : "";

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
        // 用常量前缀拼，与 RemoteHostConnections.RelayAddress 的形式完全一致。
        if (RelayAddress is { Length: > 0 } relay) addresses.Insert(0, relay);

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
        if (string.IsNullOrEmpty(deviceId)) return;

        if (_checkPairingId.Length > 0)
        {
            if (deviceId == _checkPairingId) ClearCheckPairing();
            return;
        }

        PairingRequest? request;
        lock (_pendingGate)
        {
            _pendingRequests.TryGetValue(deviceId, out request);
        }

        if (request is not null)
        {
            // 手里已有请求对象就直接应答，不必等下一轮轮询。
            request.Allow();
            return;
        }

        // 请求还没轮询到：先记下同意，watch 循环看到后立即放行。
        lock (_consent)
        {
            _consent.Add(deviceId);
        }
    }

    /// <summary>界面上点「拒绝配对」时调用：直接回绝，不把它加进已配对设备。</summary>
    public void RefusePairing(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return;

        if (_checkPairingId.Length > 0)
        {
            if (deviceId == _checkPairingId) ClearCheckPairing();
            return;
        }

        PairingRequest? request;
        lock (_pendingGate)
        {
            _pendingRequests.TryGetValue(deviceId, out request);
        }

        request?.Refuse();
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

        await StopRelayAsync().ConfigureAwait(false);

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
