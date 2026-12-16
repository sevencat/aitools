using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;

namespace CodeBuddyDesk;

/// <summary>
/// 主窗口。界面数据来自 <see cref="DeskModel"/> 的不可变快照；
/// 界面每次只重建「当前实例的当前会话」，其余会话只同步标题并标脏，
/// 切过去时再从最新快照重新加载。
/// </summary>
public sealed partial class DeskWindow : IDisposable
{
    private sealed class InstanceState
    {
        public InstanceState(int pid) => Pid = pid;

        public int Pid { get; }
        public string Label { get; set; } = "IDE";
        public string HeaderText { get; set; } = "IDE";
        public List<string> Order { get; } = [];
        public Dictionary<string, ConversationState> Views { get; } = new(StringComparer.Ordinal);
        public string? Selected { get; set; }
        public string Input { get; set; } = "";
    }

    private sealed class ConversationState
    {
        public ConversationState(string id)
        {
            Id = id;
            Scroll = new ScrollController();
            Scroll.Scrolled += _ => OnScrollStateChanged(this);
        }

        public string Id { get; }
        public string Title { get; set; } = "会话";
        public string HeaderText { get; set; } = "会话";

        /// <summary>这个消息区是否已经从快照加载过（隐藏的会话可以保留旧内容）。</summary>
        public bool Loaded { get; set; }

        /// <summary>快照有变化而该会话当前没显示：切回来时重新加载。</summary>
        public bool Stale { get; set; } = true;

        public ConversationSnapshot? LoadedConversation { get; set; }
        public ConversationPlan? Plan { get; set; }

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
    private bool _closed;
    private bool _refreshing;
    private int _autoContinueBusy;

    private int _uiThreadId;
    private int _uiNonce;

    // ---- 界面状态（由 Refresh 同步，BuildRoot 只读这些字段） ----

    private readonly List<InstanceState> _tabOrder = [];
    private readonly Dictionary<int, InstanceState> _tabByPid = [];
    private int? _selectedPid;

    private string _hostLine = "主机：未启动";
    private string _relayLine = "中继：先启动主机";
    private string _hostButtonText = "启动";
    private string _relayButtonText = "连中继";
    private string _status = "启动中…";
    private string _remoteText = "";
    private string _autoLine = "自动继续：关";
    private string _nameHintText = "";
    private string _pairingSignature = "";
    private string _pairingWho = "";
    private string _pairingCode = "";
    private string _pairingDeviceId = "";

    private long _renderedRevision = -1;
    private string _shownFingerprint = "";

    public DeskWindow(Window window)
    {
        _window = window;
        _uiThreadId = Environment.CurrentManagedThreadId;
        _settings = new DeskSettings(AppPaths.StateDirectory);
        _nameHintText = AppPaths.Description;

        _host = new OctopusHostRunner(
            _model,
            pid => _connections.FirstOrDefault(c => c.Instance.Pid == pid),
            _settings,
            17890);

        _window.Opened += _ => Start();
        _window.Closed += _ =>
        {
            _closed = true;
            _ = OnClosedAsync();
        };
    }

    internal void AttachRoot(DeskRootComponent root)
    {
        _root = root;
        _uiThreadId = Environment.CurrentManagedThreadId;
    }

    internal void Start()
    {
        if (_started || _disposed) return;
        _started = true;
        _uiThreadId = Environment.CurrentManagedThreadId;

        SyncInstances();
        RefreshHostState();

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
