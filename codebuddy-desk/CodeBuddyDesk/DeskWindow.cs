using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;

namespace CodeBuddyDesk;

/// <summary>
/// 主窗口。界面数据来自 <see cref="DeskModel"/> 的不可变快照；
/// 定时刷新只重建「当前实例的当前会话」，其余会话只同步标题并标脏，
/// 切换 tab 时再从最新快照重新加载。
/// </summary>
public sealed partial class DeskWindow : IDisposable
{
    private sealed class InstanceState
    {
        public InstanceState(int pid) => Pid = pid;

        public int Pid { get; }
        public string HeaderText { get; set; } = "IDE";
        public List<string> Order { get; } = [];
        public Dictionary<string, ConversationState> Views { get; } = new(StringComparer.Ordinal);
        public string? Selected { get; set; }
        public string Input { get; set; } = "";
    }

    private sealed class ConversationState
    {
        public ConversationState(string id, Action<ConversationState> onScrolled)
        {
            Id = id;
            Scroll = new ScrollController();
            Scroll.Scrolled += _ => onScrolled(this);
        }

        public string Id { get; }
        public int Pid { get; set; }
        public string HeaderText { get; set; } = "会话";

        /// <summary>该会话的消息区是否已经按快照加载过。</summary>
        public bool Loaded { get; set; }

        /// <summary>快照有变化但该会话没显示：切回来时重新加载。</summary>
        public bool Stale { get; set; } = true;

        public ConversationSnapshot? LoadedConversation { get; set; }
        public string Signature { get; set; } = "";
        public int ErrorBannerRevision { get; set; } = -1;

        public bool WantBottom { get; set; } = true;
        public bool ApplyingScroll { get; set; }
        public string? PendingScroll { get; set; }
        public int ApplyTries { get; set; }

        public HashSet<string> ExpandedReasoning { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<string>> MultiDraft { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> FreeDraft { get; } = new(StringComparer.Ordinal);

        public ScrollController Scroll { get; }
    }

    private readonly Window _window;
    private DeskRootComponent? _root;

    private readonly DeskModel _model = new();
    private readonly DeskSettings _settings;
    private readonly SessionSettingsStore _sessionSettings;
    private readonly OctopusHostRunner _host;
    private readonly AutoContinueEngine _autoContinue = new();
    private readonly Dictionary<string, string> _lastUnansweredRequests = new(StringComparer.Ordinal);

    private readonly List<IdeConnection> _connections = [];
    private readonly Dictionary<int, string> _abandoned = [];
    private DateTimeOffset _prunedAt = DateTimeOffset.MinValue;

    private IDisposable? _tickTimer;
    private IDisposable? _scanTimer;
    private IDisposable? _autoTimer;
    private IDisposable? _recycleTimer;
    private IDisposable? _logCountTimer;
    private bool _started;
    private bool _disposed;
    private bool _refreshing;
    private int _autoContinueBusy;
    private int _recycleBinBusy;
    private bool _recycleBinFailed;
    private long _renderedRevision = -1;

    // ---- 界面状态（由 Refresh 同步，BuildRoot 只读这些字段） ----

    private readonly List<InstanceState> _tabOrder = [];
    private readonly Dictionary<int, InstanceState> _tabByPid = [];
    private int? _selectedPid;

    private string _hostLine = "主机：未启动";
    private string _relayLine = "中继：先启动主机";
    private string _hostButtonText = "启动";
    private string _relayButtonText = "连中继";
    private string _status = "启动中…";
    private string _chatLogCountLine = "调试日志：0 条";
    private string _nameHint = "";
    private string _nameValue = "";

    private string _pairingCode = "";
    private string _pairingDeviceId = "";
    private string _pairingName = "";

    private string _relayNotice = "";
    private string _relayNoticeKind = "";

    public DeskWindow(Window window)
    {
        _window = window;
        _settings = new DeskSettings(AppPaths.StateDirectory);
        _sessionSettings = new SessionSettingsStore(AppPaths.StateDirectory);
        _nameValue = _settings.DisplayName;
        _nameHint = AppPaths.IsFallback ? AppPaths.Description : "配置在本程序目录";

        _host = new OctopusHostRunner(_model, pid => _connections.FirstOrDefault(c => c.Instance.Pid == pid), _settings, 47800);

        _window.Opened += _ => Start();
        _window.Closed += w => _ = OnClosedAsync();
    }

    internal void AttachRoot(DeskRootComponent root)
    {
        _root = root;
    }

    internal void Start()
    {
        if (_started || _disposed) return;
        _started = true;

        SyncInstances();
        _sessionSettings.ChatLogEnabled = _settings.WriteChatLog;
        AppLog.Run("session-settings", () => _sessionSettings.LoadAsync());
        _sessionSettings.StartChatLogWorker();

        _tickTimer = Ui.Every(250, SafeRefresh);
        _scanTimer = Ui.Every(3000, () => AppLog.Run("scan", () =>
        {
            SyncInstances();
            return Task.CompletedTask;
        }));
        _autoTimer = Ui.Every(5000, () => AppLog.Run("auto-continue", AutoContinueTickAsync));
        _logCountTimer = Ui.Every(5000, () => AppLog.Run("chat-log-count", RefreshChatLogCountAsync));
        _recycleTimer = Ui.Every(60000, () => AppLog.Run("recycle-bin", EmptyRecycleBinTickAsync));

        if (_settings.AutoStart) AppLog.Run("auto-start", AutoStartHostAsync);

        // 必须放在一直在的界面线程上调用，线程退出后系统会自动清掉这个状态。
        if (_settings.PreventSleep && PowerKeepAwake.Apply(true))
        {
            AppLog.Info("power", "阻止系统空闲睡眠：开");
        }

        SafeRefresh();
    }

    private async Task OnClosedAsync()
    {
        try
        {
            _tickTimer?.Dispose();
            _scanTimer?.Dispose();
            _autoTimer?.Dispose();
            _logCountTimer?.Dispose();
            _recycleTimer?.Dispose();
            _sessionSettings.Dispose();

            foreach (var connection in _connections.ToArray())
            {
                try { await connection.DisposeAsync(); } catch { }
            }

            await _host.DisposeAsync();
        }
        catch (Exception error)
        {
            AppLog.Error("close", error);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        PowerKeepAwake.Apply(false);
        _tickTimer?.Dispose();
        _scanTimer?.Dispose();
        _autoTimer?.Dispose();
        _logCountTimer?.Dispose();
        _recycleTimer?.Dispose();
        _sessionSettings.Dispose();
    }

    private async Task RefreshChatLogCountAsync()
    {
        var count = await _sessionSettings.CountAllChatLogsAsync().ConfigureAwait(false);
        var line = $"调试日志：{count} 条";

        if (line != _chatLogCountLine)
        {
            _chatLogCountLine = line;
            RequestInvalidate();
        }
    }

    private async Task EmptyRecycleBinTickAsync()
    {
        if (!_settings.EmptyRecycleBin)
        {
            _recycleBinFailed = false;
            return;
        }

        if (Interlocked.Exchange(ref _recycleBinBusy, 1) == 1) return;

        try
        {
            var (ok, errorCode) = await Task.Run(() =>
            {
                var success = RecycleBinCleaner.Empty(out var code);
                return (success, code);
            });

            if (ok)
            {
                _recycleBinFailed = false;
                return;
            }

            if (!_recycleBinFailed)
            {
                _recycleBinFailed = true;
                AppLog.Error("recycle-bin",
                    new InvalidOperationException($"清空回收站失败 hr=0x{errorCode:X8}"));
            }
        }
        finally
        {
            Volatile.Write(ref _recycleBinBusy, 0);
        }
    }
}
