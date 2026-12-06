using Octopus.Remote.Host;
using Octopus.Remote.Protocol;

namespace CodeBuddyDesk;

/// <summary>
/// 把界面上看到的这些 IDE 实例暴露成 Octopus 的一台 host：
/// 每个 IDE 窗口 = 一个项目，每个对话 = 一个 GUI 会话（item）。
///
/// item id 是「pid:conversationId」，因此同一个 host 上多开几个 IDE 也不会撞车。
/// </summary>
public sealed class DeskWorkspace : IHostWorkspace
{
    private const string AgentId = "codebuddy";
    private const string PermissionPrefix = "perm:";

    private readonly DeskModel _model;
    private readonly Func<int, IdeConnection?> _connectionOf;
    private readonly Func<string> _displayName;

    public DeskWorkspace(DeskModel model, Func<int, IdeConnection?> connectionOf, Func<string> displayName)
    {
        _model = model;
        _connectionOf = connectionOf;
        _displayName = displayName;

        Info = new HostInfoMessage
        {
            Name = displayName(),
            Os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "macos",
            AppVersion = "1.0",
            Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
    }

    public HostInfoMessage Info { get; }

    public event Action? Changed;

    public event Action<ItemMessage>? ItemChanged;

    // ------------------------------------------------------------------ 项目 = IDE 实例

    public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync()
    {
        var snapshot = _model.Snapshot();
        var projects = new List<ProjectMessage>();

        foreach (var instance in snapshot.Instances.Where(i => i.Connected))
        {
            var path = string.IsNullOrWhiteSpace(instance.Cwd) ? "" : instance.Cwd;

            projects.Add(new ProjectMessage
            {
                Id = ProjectId(instance.Pid),
                Name = string.IsNullOrWhiteSpace(path)
                    ? instance.Label
                    : Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)),
                Path = path,
                IsGitRepository = path.Length > 0 && Directory.Exists(Path.Combine(path, ".git"))
            });
        }

        return Task.FromResult<IReadOnlyList<ProjectMessage>>(projects);
    }

    public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request)
        => throw new RemoteException(RemoteMethods.NotAllowed, "项目来自正在运行的 IDE 窗口，不能在这里新建。");

    public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId)
    {
        if (ParsePid(projectId) is not { } pid) return Task.FromResult<IReadOnlyList<ItemMessage>>([]);

        var instance = _model.Snapshot().Instances.FirstOrDefault(i => i.Pid == pid);
        if (instance is null) return Task.FromResult<IReadOnlyList<ItemMessage>>([]);

        var items = instance.Conversations
            .Select(conversation => new ItemMessage
            {
                Id = ItemId(pid, conversation.Id),
                ProjectId = projectId,
                Kind = ItemKinds.Agent,
                Surface = ItemSurfaces.Gui,
                AgentId = AgentId,
                Title = conversation.Title,
                Activity = conversation.Waiting ? ItemActivities.Waiting
                    : conversation.Activity switch
                    {
                        "running" or "working" => ItemActivities.Working,
                        "error" => ItemActivities.Error,
                        _ => ItemActivities.Idle
                    }
            })
            .ToList();

        return Task.FromResult<IReadOnlyList<ItemMessage>>(items);
    }

    public Task<ItemMessage> CreateItemAsync(CreateItemMessage request)
        => throw new RemoteException(RemoteMethods.NotAllowed, "请直接在 IDE 里新建对话。");

    public Task RemoveItemAsync(string itemId)
        => throw new RemoteException(RemoteMethods.NotAllowed, "这个 host 不删除 IDE 的对话。");

    public Task RenameItemAsync(string itemId, string? title)
        => throw new RemoteException(RemoteMethods.NotAllowed, "这个 host 不改 IDE 的对话标题。");

    public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => ListAgentsAsync(false, default);

    public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync(bool rescan, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<AgentMessage>>(
        [
            new AgentMessage
            {
                Id = AgentId,
                Name = "CodeBuddy",
                TakesPrompt = true,
                SupportsAcp = true,
                IsDefault = true
            }
        ]);

    // ------------------------------------------------------------------ 终端：IDE 没有可附加的终端

    public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink)
        => throw new RemoteException(RemoteMethods.NotAllowed, "CodeBuddy 的对话在 IDE 界面里运行，没有可附加的终端。");

    public Task RestartAsync(string itemId)
        => throw new RemoteException(RemoteMethods.NotAllowed, "这个 host 不能重启 IDE 的会话。");

    // ------------------------------------------------------------------ 文件：只在项目目录内读

    public Task<string> ResolveAsync(string path) => Task.FromResult(ResolveInAnyProject(path));

    public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory)
    {
        var full = ResolveInAnyProject(directory);
        var entries = new DirectoryInfo(full).EnumerateFileSystemInfos()
            .Select(info => new FileEntryMessage
            {
                Name = info.Name,
                Path = info.FullName,
                IsDirectory = info is DirectoryInfo,
                IsHidden = info.Attributes.HasFlag(FileAttributes.Hidden)
            })
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Task.FromResult<IReadOnlyList<FileEntryMessage>>(entries);
    }

    public Task<bool> ExistsAsync(string path) => Task.FromResult(File.Exists(path) || Directory.Exists(path));

    public async Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length)
    {
        var full = ResolveInAnyProject(path);
        await using var stream = File.OpenRead(full);
        var size = stream.Length;
        stream.Seek(Math.Clamp(offset, 0, size), SeekOrigin.Begin);

        var buffer = new byte[Math.Max(1, Math.Min(length, 4 * 1024 * 1024))];
        var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
        return (buffer[..read], size);
    }

    public Task WriteAsync(string path, string upload, byte[] data, bool last)
        => throw new RemoteException(RemoteMethods.NotAllowed, "这个 host 只读文件，改动请让 IDE 里的 AI 来做。");

    public Task CreateFileAsync(string path)
        => throw new RemoteException(RemoteMethods.NotAllowed, "这个 host 只读文件。");

    public Task CreateDirectoryAsync(string path)
        => throw new RemoteException(RemoteMethods.NotAllowed, "这个 host 只读文件。");

    public Task RenameAsync(string path, string newPath)
        => throw new RemoteException(RemoteMethods.NotAllowed, "这个 host 只读文件。");

    public Task DeleteAsync(string path, bool isDirectory)
        => throw new RemoteException(RemoteMethods.NotAllowed, "这个 host 只读文件。");

    public Task<IDisposable> WatchAsync(string folder, Action changed)
    {
        var watcher = new FileSystemWatcher(ResolveInAnyProject(folder)) { IncludeSubdirectories = false, EnableRaisingEvents = true };
        FileSystemEventHandler handler = (_, _) => changed();
        watcher.Changed += handler;
        watcher.Created += handler;
        watcher.Deleted += handler;
        return Task.FromResult<IDisposable>(watcher);
    }

    public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request)
    {
        var path = string.IsNullOrWhiteSpace(request.Path)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : request.Path;

        var info = new DirectoryInfo(path);

        var entries = info.EnumerateDirectories()
            .Where(d => !d.Attributes.HasFlag(FileAttributes.System))
            .Select(d => new BrowseEntryMessage
            {
                Name = d.Name,
                Path = d.FullName,
                IsHidden = d.Attributes.HasFlag(FileAttributes.Hidden),
                Kind = "folder"
            })
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Task.FromResult(new BrowseFolderResultMessage
        {
            Path = info.FullName,
            Parent = info.Parent?.FullName ?? "",
            Entries = entries
        });
    }

    public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request)
    {
        var parent = string.IsNullOrWhiteSpace(request.ParentPath)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : request.ParentPath;

        var full = Path.Combine(parent, string.IsNullOrWhiteSpace(request.Name) ? "新建文件夹" : request.Name);
        Directory.CreateDirectory(full);
        return Task.FromResult(full);
    }

    public Task<string> GitAsync(string method, string arguments)
        => throw new RemoteException(RemoteProtocol.MethodNotFound, "这个 host 不转发 Git 调用。");

    // ------------------------------------------------------------------ 对话

    public Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated)
    {
        if (!TryParseItem(itemId, out var pid, out var conversationId))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "itemId 不是「pid:conversationId」。");
        }

        var conversation = FindConversation(pid, conversationId)
            ?? throw new RemoteException(RemoteMethods.NotFound, "没有这个对话。");

        var snapshot = new AcpSnapshotMessage
        {
            ItemId = itemId,
            ProtocolVersion = AcpProtocolVersions.V1,
            State = StateOf(conversation),
            AgentId = AgentId,
            AgentName = "CodeBuddy",
            Entries = BuildEntries(itemId, conversation)
        };

        var attachment = new ConversationAttachment(this, itemId, pid, conversationId, snapshot, updated);
        attachment.Start();
        return Task.FromResult<IAcpAttachment>(attachment);
    }

    public Task<AcpHistoryMessage> ReadConversationHistoryAsync(AcpHistoryRequestMessage request)
    {
        if (!TryParseItem(request.ItemId, out var pid, out var conversationId))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "itemId 不是「pid:conversationId」。");
        }

        var conversation = FindConversation(pid, conversationId)
            ?? throw new RemoteException(RemoteMethods.NotFound, "没有这个对话。");

        var limit = request.Limit <= 0 ? 50 : Math.Min(request.Limit, 200);
        var entries = BuildEntries(request.ItemId, conversation);
        var from = request.BeforeId is null ? Math.Max(0, entries.Count - limit) : Math.Max(0, entries.FindIndex(e => e.Id == request.BeforeId));

        return Task.FromResult(new AcpHistoryMessage
        {
            ItemId = request.ItemId,
            Entries = [.. entries.Skip(Math.Max(0, from - limit)).Take(limit)],
            HasEarlier = from - limit > 0
        });
    }

    public async Task PromptAsync(AcpPromptMessage prompt)
    {
        if (!TryParseItem(prompt.ItemId, out var pid, out var conversationId))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "itemId 不是「pid:conversationId」。");
        }

        if (_connectionOf(pid) is not { } connection)
        {
            throw new RemoteException(RemoteMethods.NotFound, "这个 IDE 实例已经不在了。");
        }

        await connection.PromptAsync(conversationId, prompt.Text).ConfigureAwait(false);
    }

    public async Task CancelTurnAsync(string itemId)
    {
        if (!TryParseItem(itemId, out var pid, out var conversationId)) return;
        if (_connectionOf(pid) is not { } connection) return;

        await connection.CancelAsync(conversationId).ConfigureAwait(false);
    }

    public async Task RespondAsync(AcpRespondMessage answer)
    {
        if (!TryParseItem(answer.ItemId, out var pid, out var conversationId))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "itemId 不是「pid:conversationId」。");
        }

        if (string.IsNullOrEmpty(answer.OptionId))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "审批必须给出 optionId。");
        }

        var requestId = answer.EntryId.StartsWith(PermissionPrefix, StringComparison.Ordinal)
            ? answer.EntryId[PermissionPrefix.Length..]
            : answer.EntryId;

        if (_connectionOf(pid) is not { } connection)
        {
            throw new RemoteException(RemoteMethods.NotFound, "这个 IDE 实例已经不在了。");
        }

        await connection.RespondAsync(conversationId, requestId, answer.OptionId).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<PendingApprovalMessage>> ListPendingApprovalsAsync()
    {
        var approvals = new List<PendingApprovalMessage>();

        foreach (var instance in _model.Snapshot().Instances)
        {
            foreach (var conversation in instance.Conversations)
            {
                foreach (var pending in conversation.Pending)
                {
                    approvals.Add(new PendingApprovalMessage
                    {
                        ItemId = ItemId(instance.Pid, conversation.Id),
                        ProjectId = ProjectId(instance.Pid),
                        ProjectName = instance.Label,
                        SessionTitle = conversation.Title,
                        AgentId = AgentId,
                        EntryId = PermissionPrefix + pending.RequestId,
                        Kind = "permission",
                        Title = pending.Title,
                        Options = [.. pending.Options.Select(o => new AcpOptionMessage { Id = o.Id, Label = o.Label, Detail = o.Kind })]
                    });
                }
            }
        }

        return Task.FromResult<IReadOnlyList<PendingApprovalMessage>>(approvals);
    }

    // ------------------------------------------------------------------ 内部

    private static string ProjectId(int pid) => "ide:" + pid;

    private static int? ParsePid(string projectId) =>
        projectId.StartsWith("ide:", StringComparison.Ordinal) && int.TryParse(projectId[4..], out var pid) ? pid : null;

    internal static string ItemId(int pid, string conversationId) => pid + ":" + conversationId;

    internal static bool TryParseItem(string itemId, out int pid, out string conversationId)
    {
        pid = 0;
        conversationId = "";

        var split = itemId.IndexOf(':');
        if (split <= 0) return false;

        if (!int.TryParse(itemId[..split], out pid)) return false;

        conversationId = itemId[(split + 1)..];
        return conversationId.Length > 0;
    }

    internal static string StateOf(ConversationSnapshot conversation) => conversation.Waiting
        ? AcpStates.Waiting
        : conversation.Activity switch
        {
            "running" or "working" => AcpStates.Working,
            "error" => AcpStates.Error,
            _ => AcpStates.Ready
        };

    internal static List<AcpEntryMessage> BuildEntries(string itemId, ConversationSnapshot conversation)
    {
        // 按 Octopus 自己的上限截断：快照最多 40 条、每条 32K 字符，否则会超过单帧 1MB 被拒。
        var recent = conversation.Messages.Count > AcpLimits.SnapshotEntries
            ? conversation.Messages.Skip(conversation.Messages.Count - AcpLimits.SnapshotEntries).ToList()
            : [.. conversation.Messages];

        var entries = new List<AcpEntryMessage>(recent.Count + conversation.Pending.Count);
        string? previous = null;

        foreach (var message in recent)
        {
            entries.Add(ToEntry(message, previous));
            previous = message.Id;
        }

        // 未处理的审批进时间线；它们不占消息的 32 条名额，也永不被裁掉。
        // 处理过的不再保留（历史上允许删除）。
        foreach (var pending in conversation.Pending)
        {
            var entry = ToEntry(pending, previous);
            entries.Add(entry);
            previous = entry.Id;
        }

        return entries;
    }

    /// <summary>ACP 的文本字段有上限，超了会被中间那层拒整帧。</summary>
    internal static string Clip(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        return text.Length <= AcpLimits.TextChars
            ? text
            : text[..AcpLimits.TextChars] + "\n…（已截断）";
    }

    internal static AcpEntryMessage ToEntry(MessageSnapshot message, string? afterId) => new()
    {
        Id = message.Id,
        Kind = message.Role switch
        {
            "user" => AcpEntryKinds.User,
            _ => AcpEntryKinds.Assistant
        },
        AfterId = afterId,
        Text = Clip(message.Text),
        IsStreaming = message.Streaming
    };

    internal static AcpEntryMessage ToEntry(ApprovalSnapshot approval, string? afterId) => new()
    {
        Id = PermissionPrefix + approval.RequestId,
        Kind = AcpEntryKinds.Permission,
        AfterId = afterId,
        Permission = new AcpPermissionMessage
        {
            Title = approval.Title,
            Options = [.. approval.Options.Select(o => new AcpOptionMessage { Id = o.Id, Label = o.Label, Detail = o.Kind })]
        }
    };

    private ConversationSnapshot? FindConversation(int pid, string conversationId)
        => _model.Snapshot().Instances
            .FirstOrDefault(i => i.Pid == pid)?
            .Conversations.FirstOrDefault(c => c.Id == conversationId);

    /// <summary>文件路径必须落在某个 IDE 项目的目录里。</summary>
    private string ResolveInAnyProject(string path)
    {
        var roots = _model.Snapshot().Instances
            .Select(i => i.Cwd)
            .Where(cwd => !string.IsNullOrWhiteSpace(cwd) && Directory.Exists(cwd))
            .Select(cwd => Path.GetFullPath(cwd!))
            .ToList();

        var full = Path.GetFullPath(path);

        foreach (var root in roots)
        {
            var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(full, root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            {
                return full;
            }
        }

        throw new RemoteException(RemoteMethods.NotAllowed, "只能访问 IDE 项目目录内的文件。");
    }

    internal void RaiseChanged() => Changed?.Invoke();

    /// <summary>一个设备对一条对话的视图：定时比较 DeskModel 里这条对话的消息与审批。</summary>
    private sealed class ConversationAttachment : IAcpAttachment
    {
        private readonly DeskWorkspace _owner;
        private readonly string _itemId;
        private readonly int _pid;
        private readonly string _conversationId;
        private readonly Action<AcpUpdateMessage> _updated;
        private readonly Dictionary<string, string> _texts = new(StringComparer.Ordinal);

        /// <summary>已经推给设备的审批条目 id；处理掉时按它发 Removed。</summary>
        private readonly HashSet<string> _permissions = new(StringComparer.Ordinal);

        private readonly Timer _timer;
        private int _polling;
        private bool _disposed;
        private string _state;

        public ConversationAttachment(DeskWorkspace owner, string itemId, int pid, string conversationId,
            AcpSnapshotMessage snapshot, Action<AcpUpdateMessage> updated)
        {
            _owner = owner;
            _itemId = itemId;
            _pid = pid;
            _conversationId = conversationId;
            _updated = updated;
            Snapshot = snapshot;
            _state = snapshot.State;

            foreach (var entry in snapshot.Entries)
            {
                if (entry.Kind == AcpEntryKinds.Permission) _permissions.Add(entry.Id);
                else if (entry.Text is not null) _texts[entry.Id] = entry.Text;
            }

            _timer = new Timer(_ => _ = PollAsync(), null, Timeout.Infinite, Timeout.Infinite);
        }

        public AcpSnapshotMessage Snapshot { get; }

        public void Start() => _timer.Change(400, 400);

        public void Dispose()
        {
            _disposed = true;
            _timer.Dispose();
        }

        private async Task PollAsync()
        {
            if (_disposed || Interlocked.Exchange(ref _polling, 1) != 0) return;

            try
            {
                var conversation = _owner.FindConversation(_pid, _conversationId);
                if (conversation is null || _disposed) return;

                var upserts = new List<AcpEntryMessage>();
                var removed = new List<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                string? previous = null;

                foreach (var message in conversation.Messages)
                {
                    seen.Add(message.Id);

                    // 和快照里存的一样用截断后的文本比较，否则超长消息会被当成"变了"反复重推。
                    var text = Clip(message.Text);

                    if (!_texts.TryGetValue(message.Id, out var known) || known != text)
                    {
                        _texts[message.Id] = text;
                        upserts.Add(ToEntry(message, previous));
                    }

                    previous = message.Id;
                }

                // 被 MaxMessagesPerConversation 裁掉的老消息：这里要一并告诉设备删掉，
                // 不然手机端会一直留着自己那份，与桌面端对不上。
                foreach (var stale in _texts.Keys.Where(id => !seen.Contains(id)).ToList())
                {
                    _texts.Remove(stale);
                    removed.Add(stale);
                }

                // 未处理的审批：新增的推上去；处理掉的按 Removed 删掉（历史上允许删除）。
                var current = new HashSet<string>(conversation.Pending.Select(p => PermissionPrefix + p.RequestId), StringComparer.Ordinal);

                foreach (var pending in conversation.Pending)
                {
                    var id = PermissionPrefix + pending.RequestId;

                    if (_permissions.Add(id)) upserts.Add(ToEntry(pending, previous));
                }

                foreach (var gone in _permissions.Where(id => !current.Contains(id)).ToList())
                {
                    _permissions.Remove(gone);
                    removed.Add(gone);
                }

                var next = StateOf(conversation);
                var stateChanged = next != _state;

                if (upserts.Count == 0 && removed.Count == 0 && !stateChanged) return;

                _state = next;

                _updated(new AcpUpdateMessage
                {
                    ItemId = _itemId,
                    Upserts = upserts,
                    Removed = removed,
                    State = stateChanged ? next : null
                });
            }
            catch (Exception error)
            {
                // 下一轮再试；但要留下痕迹，否则手机会「看起来连着但不动」，无从排查。
                AppLog.Error("acp-poll", error, $"pid={_pid} conv={_conversationId}");
            }
            finally
            {
                Volatile.Write(ref _polling, 0);
            }

            await Task.CompletedTask.ConfigureAwait(false);
        }
    }
}
