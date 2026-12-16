using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;

namespace CodeBuddyDesk;

public sealed partial class DeskWindow
{
    /// <summary>自检用：各实例的会话列表刷新次数。</summary>
    public string DescribeConversationRefreshes() =>
        _connections.Count == 0
            ? "(没有连接)"
            : string.Join(Environment.NewLine,
                _connections.Select(c =>
                    $"pid={c.Instance.Pid} connected={c.IsConnected} refreshCount={c.ConversationRefreshCount}"));

    // ------------------------------------------------------------------ 实例同步

    private void SyncInstances(bool forceReconnect = false)
    {
        if (forceReconnect) _abandoned.Clear();

        if (DateTimeOffset.Now - _prunedAt > TimeSpan.FromMinutes(1))
        {
            _prunedAt = DateTimeOffset.Now;
            var pruned = IdeInstanceScanner.PruneDead();
            if (pruned > 0) AppLog.Info("scan", $"清理已退出实例留下的残留文件 {pruned} 个");
        }

        if (ReapUnresponsive())
        {
            _renderedRevision = -1;
            SafeRefresh();
        }

        IReadOnlyList<IdeInstance> scanned;

        try
        {
            scanned = IdeInstanceScanner.ScanAlive();
        }
        catch (Exception error)
        {
            AppLog.Error("scan", error, "扫描 IDE 实例失败");
            return;
        }

        scanned = [.. scanned.Where(i => !_abandoned.TryGetValue(i.Pid, out var signature) || signature != Endpoint(i))];

        var plan = InstanceSync.Plan(
            [.. _connections.Select(c => c.Instance)],
            scanned,
            IdeInstanceScanner.IsAlive,
            forceReconnect);

        if (plan.IsEmpty) return;

        var removed = new HashSet<int>();

        foreach (var pid in plan.Remove)
        {
            var connection = _connections.FirstOrDefault(c => c.Instance.Pid == pid);
            if (connection is null) continue;

            AppLog.Run("dispose-connection", async () => await connection.DisposeAsync());
            _connections.Remove(connection);
            _model.RemoveInstance(pid);
            removed.Add(pid);
            AppLog.Info("scan", $"实例已退出 pid={pid}，移除");
        }

        foreach (var instance in plan.Reconnect)
        {
            var stale = _connections.FirstOrDefault(c => c.Instance.Pid == instance.Pid);
            if (stale is not null)
            {
                AppLog.Run("dispose-connection", async () => await stale.DisposeAsync());
                _connections.Remove(stale);
                AppLog.Info("scan", $"实例端点已变 pid={instance.Pid}，重新连接");
            }

            ConnectInstance(instance);
        }

        foreach (var instance in plan.Connect) ConnectInstance(instance);

        if (plan.Connect.Count + plan.Reconnect.Count + removed.Count > 0)
        {
            _renderedRevision = -1;
            SafeRefresh();
        }
    }

    private static string Endpoint(IdeInstance instance) => instance.Socket + "|" + instance.Token;

    private bool ReapUnresponsive()
    {
        var reaped = false;

        foreach (var connection in _connections.ToArray())
        {
            if (!connection.IsUnresponsive) continue;

            var pid = connection.Instance.Pid;
            _connections.Remove(connection);
            AppLog.Run("dispose-connection", async () => await connection.DisposeAsync());
            _model.RemoveInstance(pid);
            _abandoned[pid] = Endpoint(connection.Instance);
            reaped = true;
            AppLog.Info("scan", $"实例长时间无反应，已关闭 pid={pid} cwd={connection.Instance.Cwd}");
        }

        return reaped;
    }

    private void ConnectInstance(IdeInstance instance)
    {
        if (_connections.Any(c => c.Instance.Pid == instance.Pid)) return;

        try
        {
            _model.MarkConnected(instance, false, "连接中…");
            var connection = new IdeConnection(instance, _model);
            connection.Start();
            _connections.Add(connection);
            AppLog.Info("scan", $"已接入实例 pid={instance.Pid} cwd={instance.Cwd}");
        }
        catch (Exception error)
        {
            AppLog.Error("scan", error, $"接入实例失败 pid={instance.Pid}");
        }
    }

    private IdeConnection? ConnectionFor(int pid) => _connections.FirstOrDefault(c => c.Instance.Pid == pid);

    private void RefreshInstances() => SyncInstances(forceReconnect: true);

    // ------------------------------------------------------------------ 刷新界面

    /// <summary>
    /// 定时刷新入口。只同步标签与「当前显示的这一个会话」，
    /// 其他会话只标脏不重建；切换 tab 时再从最新快照加载。
    /// </summary>
    private void SafeRefresh()
    {
        try
        {
            Refresh();
        }
        catch (Exception error)
        {
            AppLog.Error("refresh", error, "定时刷新界面失败");
        }
    }

    private void Refresh()
    {
        if (_refreshing) return;
        _refreshing = true;

        try
        {
            RefreshHostAndRelayLines();
            RebuildPairingState();

            var snapshot = _model.Snapshot();
            var chromeBefore = ChromeSignature();

            if (snapshot.Revision != _renderedRevision)
            {
                _renderedRevision = snapshot.Revision;
                _status = $"实例 {snapshot.Instances.Count} · 客户端 {snapshot.Clients}";
                SyncTabs(snapshot);
            }

            RefreshActiveConversation(snapshot);

            if (ChromeSignature() != chromeBefore) RequestInvalidate();
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void RefreshHostAndRelayLines()
    {
        _hostLine = _host.IsRunning ? $"主机：端口 {_host.Port}" : "主机：未启动";
        _hostButtonText = _host.IsRunning ? "停止" : "启动";

        if (!string.IsNullOrEmpty(_host.RelaySignInUrl))
        {
            _relayLine = "中继：等待网页确认";
        }
        else if (_host.RelayOnline)
        {
            _relayLine = "中继：已上线";
        }
        else
        {
            _relayLine = _host.IsRunning ? "中继：" + _host.RelayStatus : "中继：先启动主机";
        }

        _relayButtonText = _host.RelayOnline ? "断开中继" : "连中继";

        var notice = _host.RelayNotice;
        if (!string.IsNullOrEmpty(notice))
        {
            _relayNotice = notice;
            _relayNoticeKind = _host.RelayNoticeKind;
        }
    }

    private void RebuildPairingState()
    {
        _pairingCode = _host.PairingCode ?? "";
        _pairingDeviceId = _host.PendingDeviceId ?? "";
        _pairingName = _host.PendingDeviceName ?? "";
    }

    private void RequestInvalidate() => Ui.Post(() => _root?.Invalidate());

    // ------------------------------------------------------------------ 标签同步

    private void SyncTabs(DeskSnapshot snapshot)
    {
        var live = new HashSet<int>(snapshot.Instances.Select(i => i.Pid));

        foreach (var pid in _tabByPid.Keys.Where(pid => !live.Contains(pid)).ToList())
        {
            var stale = _tabByPid[pid];
            _tabByPid.Remove(pid);
            _tabOrder.Remove(stale);
            if (stale.Selected is { } selected && stale.Views.Remove(selected, out var view))
            {
                view.Component = null;
            }
        }

        var ordered = new List<InstanceState>(snapshot.Instances.Count);

        foreach (var instance in snapshot.Instances)
        {
            if (!_tabByPid.TryGetValue(instance.Pid, out var state))
            {
                state = new InstanceState(instance.Pid);
                _tabByPid[instance.Pid] = state;
            }

            UpdateInstanceState(state, instance);
            ordered.Add(state);
        }

        _tabOrder.Clear();
        _tabOrder.AddRange(ordered);

        if (_selectedPid is not { } pid0 || !_tabByPid.ContainsKey(pid0))
        {
            _selectedPid = _tabOrder.FirstOrDefault()?.Pid;
        }
    }

    private void UpdateInstanceState(InstanceState state, InstanceSnapshot instance)
    {
        var waiting = instance.Conversations.Count(c => c.Waiting);
        var marks = new List<string>();
        if (waiting > 0) marks.Add($"⚠{waiting}");
        if (!instance.Connected) marks.Add("未连接");

        state.HeaderText = marks.Count == 0
            ? instance.Label
            : $"{instance.Label}  {string.Join(" ", marks)}";

        var liveIds = new HashSet<string>(instance.Conversations.Select(c => c.Id), StringComparer.Ordinal);

        // 删除已经不存在的会话。
        state.Order.RemoveAll(id => !liveIds.Contains(id));
        foreach (var stale in state.Views.Keys.Where(id => !liveIds.Contains(id)).ToList())
        {
            state.Views.Remove(stale);
        }

        // 按快照顺序同步。
        state.Order.Clear();
        foreach (var conversation in instance.Conversations)
        {
            if (!state.Views.TryGetValue(conversation.Id, out var view))
            {
                view = new ConversationState(conversation.Id, OnScrollEvent) { Pid = instance.Pid };
                state.Views[conversation.Id] = view;
                view.Loaded = false;
                view.Stale = true;
            }

            state.Order.Add(conversation.Id);

            var badge = conversation.Waiting
                ? $" ⚠{conversation.Pending.Count + conversation.OpenQuestions.Count}"
                : "";

            if (conversation.Failed) badge += " 出错";

            view.HeaderText = Shorten(conversation.Title, 18) + badge;

            // 非当前会话只更新标题并标脏：不重建消息区。
            view.Stale = true;
        }

        if (state.Selected is null || !state.Views.ContainsKey(state.Selected))
        {
            state.Selected = state.Order.FirstOrDefault();
        }
    }

    /// <summary>
    /// 只刷新当前显示的实例 + 会话。其余会话只标脏，切过去时才加载。
    /// </summary>
    private void RefreshActiveConversation(DeskSnapshot snapshot)
    {
        if (_selectedPid is not { } pid) return;

        var instance = snapshot.Instances.FirstOrDefault(i => i.Pid == pid);
        if (instance is null || !_tabByPid.TryGetValue(pid, out var state)) return;
        if (state.Selected is not { } conversationId) return;

        var conversation = instance.Conversations.FirstOrDefault(c => c.Id == conversationId);
        if (conversation is null) return;

        LoadConversation(state.Views[conversationId], conversation);
    }

    private void LoadConversation(ConversationState view, ConversationSnapshot conversation)
    {
        var signature = ConversationSignature(conversation);
        var firstLoad = !view.Loaded || view.LoadedConversation is null;

        if (!firstLoad && !view.Stale && view.Signature == signature) return;

        view.LoadedConversation = conversation;
        view.Signature = signature;
        view.Loaded = true;
        view.Stale = false;

        if (firstLoad)
        {
            view.WantBottom = true;
        }

        if (view.WantBottom)
        {
            view.PendingScroll = "bottom";
            view.ApplyTries = 0;
        }

        view.Component?.Invalidate();

        if (view.PendingScroll is not null) ScheduleScroll(view);
    }

    private IDisposable? _scrollPump;

    /// <summary>
    /// 排版完成后的内容高度要下一帧才更新，所以不能在同一帧里连续 Post 重试；
    /// 这里用 30ms 的节拍轮询，直到滚到目标或用户自己滚走。
    /// </summary>
    private void ScheduleScroll(ConversationState view) => EnsureScrollPump();

    private void EnsureScrollPump()
    {
        if (_scrollPump is not null) return;

        IDisposable? timer = null;
        timer = Ui.Every(30, () =>
        {
            _ = timer;
            Ui.Post(() =>
            {
                var pending = false;

                foreach (var state in _tabByPid.Values)
                {
                    foreach (var view in state.Views.Values)
                    {
                        if (view.PendingScroll is null) continue;
                        ApplyPendingScroll(view);
                        if (view.PendingScroll is not null) pending = true;
                    }
                }

                if (!pending)
                {
                    timer?.Dispose();
                    _scrollPump = null;
                }
            });
        });

        _scrollPump = timer;
    }

    private bool ApplyPendingScroll(ConversationState view)
    {
        if (view.PendingScroll is null) return true;

        var scroll = view.Scroll;
        var target = view.PendingScroll == "bottom"
            ? Math.Max(0, scroll.ContentSize.Height - scroll.ViewportSize.Height)
            : 0;

        if (Math.Abs(scroll.OffsetY - target) < 0.5)
        {
            view.PendingScroll = null;
            view.ApplyingScroll = false;
            return true;
        }

        if (view.ApplyTries >= 60)
        {
            view.PendingScroll = null;
            view.ApplyingScroll = false;
            return true;
        }

        view.ApplyTries++;
        view.ApplyingScroll = true;

        try
        {
            scroll.JumpTo(0, target);
        }
        finally
        {
            view.ApplyingScroll = false;
        }

        return false;
    }

    private const double BottomTolerance = 24;

    private static bool IsAtBottom(ScrollController scroll)
    {
        if (scroll.ContentSize.Height <= scroll.ViewportSize.Height + 1) return true;

        return scroll.OffsetY + scroll.ViewportSize.Height >= scroll.ContentSize.Height - BottomTolerance;
    }

    private void OnScrollEvent(ConversationState view)
    {
        if (view.ApplyingScroll) return;

        view.WantBottom = IsAtBottom(view.Scroll);

        if (view.WantBottom)
        {
            view.PendingScroll = "bottom";
            view.ApplyTries = 0;
            ScheduleScroll(view);
        }
        else
        {
            // 用户自己往回翻了：取消还没执行完的自动贴底。
            view.PendingScroll = null;
        }
    }

    // ------------------------------------------------------------------ 切换

    private void SelectInstance(int pid)
    {
        if (_selectedPid == pid) return;
        _selectedPid = pid;

        if (_tabByPid.TryGetValue(pid, out var state) && state.Selected is { } selected)
        {
            state.Views[selected].Loaded = false;
            state.Views[selected].Stale = true;
        }

        SafeRefresh();
        RequestInvalidate();
    }

    private void SelectConversation(int pid, string conversationId)
    {
        if (!_tabByPid.TryGetValue(pid, out var state)) return;
        if (!state.Views.TryGetValue(conversationId, out var view)) return;

        state.Selected = conversationId;
        _selectedPid = pid;

        // 切过去时按最新快照重新加载这个会话。
        view.Loaded = false;
        view.Stale = true;
        view.Signature = "";
        view.Component?.Invalidate();

        var snapshot = _model.Snapshot();
        var instance = snapshot.Instances.FirstOrDefault(i => i.Pid == pid);
        var conversation = instance?.Conversations.FirstOrDefault(c => c.Id == conversationId);

        if (conversation is not null)
        {
            view.Loaded = false;
            LoadConversation(view, conversation);
        }

        RequestInvalidate();
    }

    // ------------------------------------------------------------------ 签名

    private string ChromeSignature()
    {
        var builder = new StringBuilder();
        builder.Append(_status).Append('|').Append(_hostLine).Append('|').Append(_relayLine)
            .Append('|').Append(_hostButtonText).Append('|').Append(_relayButtonText)
            .Append('|').Append(_autoLine).Append('|').Append(_nameHint).Append('|')
            .Append(_pairingCode).Append('|').Append(_pairingDeviceId)
            .Append('|').Append(_relayNoticeKind).Append('|').Append(_relayNotice)
            .Append('|').Append(_selectedPid);

        foreach (var instance in _tabOrder)
        {
            builder.Append("||").Append(instance.Pid).Append(':').Append(instance.HeaderText)
                .Append(':').Append(instance.Selected);

            foreach (var id in instance.Order)
            {
                var view = instance.Views[id];
                builder.Append('[').Append(id).Append('=').Append(view.HeaderText).Append(']');
            }
        }

        return builder.ToString();
    }

    private static string ConversationSignature(ConversationSnapshot conversation)
    {
        var builder = new StringBuilder();
        builder.Append(conversation.Id).Append('|').Append(conversation.Title).Append('|')
            .Append(conversation.Failed ? '1' : '0').Append('|')
            .Append(conversation.Error ?? "").Append('|')
            .Append(conversation.Activity ?? "").Append('|')
            .Append(conversation.Waiting ? '1' : '0').Append('|')
            .Append(conversation.Pending.Count).Append('|')
            .Append(conversation.OpenQuestions.Count).Append('|');

        foreach (var message in conversation.Messages)
        {
            builder.Append("M|").Append(message.Id).Append('|')
                .Append(message.Role).Append('|')
                .Append(message.Streaming ? '1' : '0').Append('|')
                .Append(message.At.Ticks);

            foreach (var part in message.Segments)
            {
                builder.Append('|').Append(part.Kind).Append(':').Append(part.Text.Length).Append(':').Append(part.Text.GetHashCode());
            }
        }

        foreach (var approval in conversation.Pending)
        {
            builder.Append("A|").Append(approval.RequestId).Append('|').Append(approval.Title).Append('|').Append(approval.Detail?.Length ?? 0);
            foreach (var option in approval.Options) builder.Append('|').Append(option.Id).Append(':').Append(option.Label);
        }

        foreach (var question in conversation.OpenQuestions)
        {
            builder.Append("Q|").Append(question.RequestId).Append('|').Append(question.Title);
            foreach (var item in question.Questions)
            {
                builder.Append('|').Append(item.Id).Append(':').Append(item.Question).Append(':').Append(item.MultiSelect ? '1' : '0');
                foreach (var option in item.Options) builder.Append(',').Append(option.Label);
            }
        }

        return builder.ToString();
    }
}
