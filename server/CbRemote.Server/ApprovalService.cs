using System.Text.Json;

namespace CbRemote.Server;

public enum DecisionKind
{
    Approved,
    Denied,
    Timeout
}

public sealed record Decision(DecisionKind Kind, string? Reason, string? By);

public sealed record ApprovalOutcome(ApprovalRequest Request, DecisionKind Kind);

/// <summary>
/// 审批队列：把需要确认的工具调用挂起，等待网页上的决定；
/// 超时未决定则回退为本地确认（ask），不会永久卡住 IDE。
/// </summary>
public sealed class ApprovalService
{
    private readonly RemoteOptions _options;
    private readonly EventStore _events;
    private readonly SseHub _hub;
    private readonly string _historyFile;
    private readonly object _gate = new();
    private readonly Dictionary<string, PendingApproval> _pending = new(StringComparer.Ordinal);
    private readonly List<ApprovalRequest> _history = new();

    public ApprovalService(RemoteOptions options, EventStore events, SseHub hub)
    {
        _options = options;
        _events = events;
        _hub = hub;
        _historyFile = Path.Combine(options.ResolvedDataDir, "approvals.json");
        LoadHistory();
    }

    public IReadOnlyList<ApprovalRequest> Pending()
    {
        lock (_gate)
        {
            return _pending.Values
                .Select(p => p.Request)
                .OrderBy(r => r.CreatedAt)
                .ToArray();
        }
    }

    public IReadOnlyList<ApprovalRequest> Recent(int take = 20)
    {
        lock (_gate)
        {
            return _history
                .OrderByDescending(r => r.CreatedAt)
                .Take(take)
                .ToArray();
        }
    }

    public async Task<ApprovalOutcome> ReviewAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        var pending = new PendingApproval(request);

        lock (_gate)
        {
            _pending[request.Id] = pending;
        }

        _hub.Broadcast("approval", request);
        _events.Add(ApprovalEvent(request, "approval.requested", $"等待远程审批：{request.Summary}"));

        Decision decision;
        try
        {
            decision = await pending.Completion.Task
                .WaitAsync(TimeSpan.FromSeconds(_options.ApprovalWaitSeconds), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            decision = new Decision(DecisionKind.Timeout, null, null);
        }
        catch (OperationCanceledException)
        {
            decision = new Decision(DecisionKind.Timeout, null, null);
        }

        lock (_gate)
        {
            _pending.Remove(request.Id);
        }

        request.DecidedAt = DateTimeOffset.UtcNow;

        switch (decision.Kind)
        {
            case DecisionKind.Approved:
                request.Status = "approved";
                request.DecisionReason = string.IsNullOrWhiteSpace(decision.Reason) ? null : decision.Reason!.Trim();
                request.DecidedBy = decision.By;
                break;

            case DecisionKind.Denied:
                request.Status = "denied";
                request.DecisionReason = string.IsNullOrWhiteSpace(decision.Reason)
                    ? "远程审阅者拒绝了该操作"
                    : decision.Reason!.Trim();
                request.DecidedBy = decision.By;
                break;

            default:
                request.Status = "expired";
                request.DecisionReason = $"等待 {_options.ApprovalWaitSeconds} 秒未收到远程决定，已回退为本地确认";
                break;
        }

        lock (_gate)
        {
            _history.Add(request);
            if (_history.Count > 300)
            {
                _history.RemoveRange(0, _history.Count - 300);
            }
        }

        SaveHistory();
        _hub.Broadcast("approval.update", request);

        var title = request.Status switch
        {
            "approved" => $"远程已通过：{request.Summary}",
            "denied" => $"远程已拒绝：{request.Summary}",
            _ => $"审批超时（回退本地确认）：{request.Summary}"
        };
        var type = request.Status switch
        {
            "approved" => "approval.approved",
            "denied" => "approval.denied",
            _ => "approval.expired"
        };

        _events.Add(ApprovalEvent(request, type, title, request.DecisionReason));

        return new ApprovalOutcome(request, decision.Kind);
    }

    public bool Decide(string id, bool approve, string? reason, string? by)
    {
        PendingApproval? pending;

        lock (_gate)
        {
            _pending.TryGetValue(id, out pending);
        }

        if (pending is null)
        {
            return false;
        }

        var decision = new Decision(
            approve ? DecisionKind.Approved : DecisionKind.Denied,
            reason,
            string.IsNullOrWhiteSpace(by) ? "web" : by);

        return pending.Completion.TrySetResult(decision);
    }

    private void SaveHistory()
    {
        List<ApprovalRequest> snapshot;
        lock (_gate)
        {
            snapshot = _history.ToList();
        }

        try
        {
            File.WriteAllText(_historyFile, JsonSerializer.Serialize(snapshot, JsonDefaults.Web));
        }
        catch
        {
            // 历史记录只是辅助信息。
        }
    }

    private void LoadHistory()
    {
        try
        {
            if (!File.Exists(_historyFile))
            {
                return;
            }

            var items = JsonSerializer.Deserialize<List<ApprovalRequest>>(
                File.ReadAllText(_historyFile), JsonDefaults.Web);

            if (items is null)
            {
                return;
            }

            foreach (var item in items.TakeLast(300))
            {
                if (item.Status == "pending")
                {
                    item.Status = "expired";
                    item.DecisionReason = "服务重启，审批已失效";
                    item.DecidedAt = DateTimeOffset.UtcNow;
                }

                _history.Add(item);
            }
        }
        catch
        {
            // 忽略损坏的历史文件。
        }
    }

    private static SessionEvent ApprovalEvent(ApprovalRequest request, string type, string title, string? summary = null) => new()
    {
        SessionId = request.SessionId,
        Type = type,
        Category = "approval",
        ToolName = request.ToolName,
        Title = title,
        Summary = summary ?? request.Summary,
        FilePath = request.FilePath,
        ApprovalId = request.Id,
        Cwd = request.Cwd,
        Host = request.Host
    };

    private sealed class PendingApproval
    {
        public PendingApproval(ApprovalRequest request)
        {
            Request = request;
        }

        public ApprovalRequest Request { get; }

        public TaskCompletionSource<Decision> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
