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
        public ConversationComponent? Component { get; set; }
    }

    /// <summary>
    /// 会话消息区：独立组件，只有当前显示的那个会话会被挂到界面上。
    /// 内容变化时只让它自己失效重绘，不影响整个窗口。
    /// </summary>
    private sealed class ConversationComponent : Component
    {
        private readonly DeskWindow _window;
        private readonly ConversationState _state;
        private readonly State<int> _revision = new(0);

        public ConversationComponent(DeskWindow window, ConversationState state)
        {
            _window = window;
            _state = state;
        }

        public new void Invalidate() => _revision.Value++;

        protected override Node Build()
        {
            _ = _revision.Value;
            return _window.BuildMessageList(_state);
        }
    }

    private readonly Window _window;
    private DeskRootComponent? _root;

    private readonly DeskModel _model = new();
    private readonly DeskSettings _settings;
    private readonly OctopusHostRunner _host;
    private readonly AutoContinueEngine _autoContinue = new();

    private readonly List<IdeConnection> _connections = [];
    private readonly Dictionary<int, string> _abandoned = [];
    private DateTimeOffset _prunedAt = DateTimeOffset.MinValue;

    private IDisposable? _tickTimer;
    private IDisposable? _scanTimer;
    private IDisposable? _autoTimer;
    private bool _started;
    private bool _disposed;
    private bool _refreshing;
    private int _autoContinueBusy;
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
    private string _autoLine = "自动继续：关";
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

        _tickTimer = Ui.Every(250, SafeRefresh);
        _scanTimer = Ui.Every(3000, () => AppLog.Run("scan", () =>
        {
            SyncInstances();
            return Task.CompletedTask;
        }));
        _autoTimer = Ui.Every(5000, () => AppLog.Run("auto-continue", AutoContinueTickAsync));

        if (_settings.AutoStart) AppLog.Run("auto-start", AutoStartHostAsync);

        SafeRefresh();
    }

    private async Task OnClosedAsync()
    {
        try
        {
            _tickTimer?.Dispose();
            _scanTimer?.Dispose();
            _autoTimer?.Dispose();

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
        _tickTimer?.Dispose();
        _scanTimer?.Dispose();
        _autoTimer?.Dispose();
    }
}
