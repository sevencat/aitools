using Octopus.Remote.Host;
using Octopus.Remote.Protocol;

namespace Octopus.CodeBuddyProxy;

/// <summary>
/// 把 CodeBuddy IDE 装成 Octopus 眼里的「一台电脑」：
/// 一个项目（IDE 的工作区），每个对话是一个 GUI 会话（item），消息与审批翻译成 ACP 条目。
///
/// 只实现了能落地的部分：项目/会话/对话/发消息/审批/取消 + 工作区内文件读写浏览。
/// 终端、Git、Bot、SSH、分支工作区等一律明确拒绝（NotAllowed / MethodNotFound），
/// 让客户端看到「这台电脑不支持」而不是坏掉。
/// </summary>
public sealed class CodeBuddyWorkspace : IHostWorkspace
{
    private const string ProjectId = "codebuddy-ide";
    private const string AgentId = "codebuddy";

    private readonly IdeBridgeClient _ide;
    private readonly ProxyOptions _options;
    private readonly SemaphoreSlim _attachGate = new(1, 1);
    private readonly object _gate = new();
    private string? _root;

    public CodeBuddyWorkspace(IdeBridgeClient ide, ProxyOptions options)
    {
        _ide = ide;
        _options = options;
        Info = new HostInfoMessage
        {
            Name = options.HostName,
            Os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "macos",
            AppVersion = "0.1.0",
            Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
    }

    public HostInfoMessage Info { get; }

    public IdeBridgeClient Client => _ide;

    public event Action? Changed;

    public event Action<ItemMessage>? ItemChanged;

    // ---------------------------------------------------------------- 项目与条目

    public async Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync()
    {
        var state = await _ide.GetStateAsync().ConfigureAwait(false);
        var root = await RootAsync(state).ConfigureAwait(false);

        return
        [
            new ProjectMessage
            {
                Id = ProjectId,
                Name = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } name ? name : "CodeBuddy",
                Path = root,
                IsGitRepository = Directory.Exists(Path.Combine(root, ".git"))
            }
        ];
    }

    public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request)
        => throw new RemoteException(RemoteMethods.NotAllowed, "这个代理只暴露 IDE 已打开的工作区，不能新建项目。");

    public async Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId)
    {
        if (!string.Equals(projectId, ProjectId, StringComparison.Ordinal)) return [];

        var conversations = await _ide.GetConversationsAsync().ConfigureAwait(false);
        var state = await _ide.GetStateAsync().ConfigureAwait(false);

        var items = new List<ItemMessage>(conversations.Count);

        for (var i = conversations.Count - 1; i >= 0; i--)
        {
            var (id, title) = conversations[i];
            var active = string.Equals(id, state.ConversationId, StringComparison.Ordinal);

            items.Add(new ItemMessage
            {
                Id = id,
                ProjectId = ProjectId,
                Kind = ItemKinds.Agent,
                Surface = ItemSurfaces.Gui,
                AgentId = AgentId,
                Title = string.IsNullOrWhiteSpace(title) ? "CodeBuddy 对话 " + (i + 1) : title,
                Activity = active ? ActivityOf(state) : ItemActivities.Idle
            });
        }

        return items;
    }

    public Task<ItemMessage> CreateItemAsync(CreateItemMessage request)
        => throw new RemoteException(RemoteMethods.NotAllowed, "请直接在 IDE 里新建对话；这个代理不代建。");

    public Task RemoveItemAsync(string itemId)
        => throw new RemoteException(RemoteMethods.NotAllowed, "这个代理不删除 IDE 的对话。");

    public Task RenameItemAsync(string itemId, string? title)
        => throw new RemoteException(RemoteMethods.NotAllowed, "这个代理不改 IDE 的对话标题。");

    public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => ListAgentsAsync(false, default);

    public async Task<IReadOnlyList<AgentMessage>> ListAgentsAsync(bool rescan, CancellationToken cancellationToken = default)
    {
        var node = await _ide.GetStateAsync(cancellationToken).ConfigureAwait(false);

        return
        [
            new AgentMessage
            {
                Id = AgentId,
                Name = "CodeBuddy",
                TakesPrompt = true,
                SupportsAcp = true,
                IsDefault = true,
                AllowCustomModel = true,
                DefaultModel = node.Activity is null ? null : null
            }
        ];
    }

    // ---------------------------------------------------------------- 终端：没有

    public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink)
        => throw new RemoteException(RemoteMethods.NotAllowed, "CodeBuddy IDE 的对话在图形界面里运行，没有可附加的终端。");

    public Task RestartAsync(string itemId)
        => throw new RemoteException(RemoteMethods.NotAllowed, "这个代理不能重启 IDE 的会话。");

    // ---------------------------------------------------------------- 文件：在项目目录内真实读写

    public Task<string> ResolveAsync(string path) => Task.FromResult(Resolve(path));

    public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory)
    {
        var full = Resolve(directory);
        var entries = new List<FileEntryMessage>();

        foreach (var info in new DirectoryInfo(full).EnumerateFileSystemInfos())
        {
            entries.Add(new FileEntryMessage
            {
                Name = info.Name,
                Path = info.FullName,
                IsDirectory = info is DirectoryInfo,
                IsHidden = info.Attributes.HasFlag(FileAttributes.Hidden)
            });
        }

        entries.Sort((a, b) => a.IsDirectory == b.IsDirectory
            ? string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)
            : a.IsDirectory ? -1 : 1);

        return Task.FromResult<IReadOnlyList<FileEntryMessage>>(entries);
    }

    public Task<bool> ExistsAsync(string path) => Task.FromResult(File.Exists(path) || Directory.Exists(path));

    public async Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length)
    {
        var full = Resolve(path);
        await using var stream = File.OpenRead(full);
        var size = stream.Length;
        stream.Seek(Math.Clamp(offset, 0, size), SeekOrigin.Begin);

        var buffer = new byte[Math.Max(1, Math.Min(length, 4 * 1024 * 1024))];
        var read = await stream.ReadAsync(buffer).ConfigureAwait(false);

        return (buffer[..read], size);
    }

    public async Task WriteAsync(string path, string upload, byte[] data, bool last)
    {
        var full = Resolve(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await using var stream = new FileStream(full, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        var target = upload.StartsWith(full, StringComparison.OrdinalIgnoreCase) ? full : full;
        stream.Seek(0, SeekOrigin.Begin);
        await stream.WriteAsync(data).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
        _ = target;
    }

    public Task CreateFileAsync(string path)
    {
        var full = Resolve(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        using (File.Create(full)) { }
        return Task.CompletedTask;
    }

    public Task CreateDirectoryAsync(string path)
    {
        Directory.CreateDirectory(Resolve(path));
        return Task.CompletedTask;
    }

    public Task RenameAsync(string path, string newPath)
    {
        var from = Resolve(path);
        var to = Resolve(newPath);

        if (Directory.Exists(from)) Directory.Move(from, to);
        else File.Move(from, to, overwrite: false);

        return Task.CompletedTask;
    }

    public Task DeleteAsync(string path, bool isDirectory)
    {
        var full = Resolve(path);

        if (isDirectory) Directory.Delete(full, recursive: false);
        else File.Delete(full);

        return Task.CompletedTask;
    }

    public Task<IDisposable> WatchAsync(string folder, Action changed)
    {
        var watcher = new FileSystemWatcher(Resolve(folder))
        {
            IncludeSubdirectories = false,
            EnableRaisingEvents = true
        };

        FileSystemEventHandler handler = (_, _) => changed();
        watcher.Changed += handler;
        watcher.Created += handler;
        watcher.Deleted += handler;
        watcher.Renamed += (_, _) => changed();

        return Task.FromResult<IDisposable>(watcher);
    }

    public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request)
    {
        var path = string.IsNullOrWhiteSpace(request.Path) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : request.Path;

        if (string.IsNullOrWhiteSpace(path))
        {
            // Windows 盘符列表。
            var drives = DriveInfo.GetDrives()
                .Where(d => d.IsReady)
                .Select(d => new BrowseEntryMessage { Name = d.Name, Path = d.Name, Kind = "drive" })
                .ToList();

            return Task.FromResult(new BrowseFolderResultMessage { Path = "", Parent = null, Entries = drives });
        }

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

        var name = string.IsNullOrWhiteSpace(request.Name) ? "新建文件夹" : request.Name;
        var full = Path.Combine(parent, name);
        Directory.CreateDirectory(full);
        return Task.FromResult(full);
    }

    public Task<string> GitAsync(string method, string arguments)
        => throw new RemoteException(RemoteProtocol.MethodNotFound, "这个代理不转发 Git 调用。");

    // ---------------------------------------------------------------- 对话（ACP）

    public async Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated)
    {
        if (string.IsNullOrWhiteSpace(itemId)) throw new RemoteException(RemoteProtocol.InvalidParams, "itemId 不能为空。");

        await _attachGate.WaitAsync().ConfigureAwait(false);

        try
        {
            var state = await _ide.GetStateAsync().ConfigureAwait(false);

            if (!string.Equals(state.ConversationId, itemId, StringComparison.Ordinal))
            {
                await _ide.AttachAsync(itemId).ConfigureAwait(false);
                state = await _ide.GetStateAsync().ConfigureAwait(false);
            }

            var transcript = await _ide.GetTranscriptAsync().ConfigureAwait(false);
            var snapshot = new AcpSnapshotMessage
            {
                ItemId = itemId,
                ProtocolVersion = AcpProtocolVersions.V1,
                State = StateOf(state),
                AgentName = "CodeBuddy",
                AgentId = AgentId,
                Entries = BuildEntries(transcript, state)
            };

            var attachment = new ConversationAttachment(this, itemId, snapshot, updated);
            attachment.Start();
            return attachment;
        }
        finally
        {
            _attachGate.Release();
        }
    }

    public async Task PromptAsync(AcpPromptMessage prompt)
    {
        await _attachGate.WaitAsync().ConfigureAwait(false);

        try
        {
            var state = await _ide.GetStateAsync().ConfigureAwait(false);

            if (!string.Equals(state.ConversationId, prompt.ItemId, StringComparison.Ordinal))
            {
                await _ide.AttachAsync(prompt.ItemId).ConfigureAwait(false);
            }

            await _ide.PromptAsync(prompt.Text).ConfigureAwait(false);
        }
        finally
        {
            _attachGate.Release();
        }
    }

    public async Task CancelTurnAsync(string itemId)
    {
        await _attachGate.WaitAsync().ConfigureAwait(false);

        try
        {
            var state = await _ide.GetStateAsync().ConfigureAwait(false);

            if (!string.Equals(state.ConversationId, itemId, StringComparison.Ordinal))
            {
                await _ide.AttachAsync(itemId).ConfigureAwait(false);
            }

            await _ide.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            _attachGate.Release();
        }
    }

    public async Task RespondAsync(AcpRespondMessage answer)
    {
        var requestId = answer.EntryId.StartsWith(PermissionEntryPrefix, StringComparison.Ordinal)
            ? answer.EntryId[PermissionEntryPrefix.Length..]
            : answer.EntryId;

        if (string.IsNullOrEmpty(answer.OptionId))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "审批必须给出 optionId。");
        }

        await _attachGate.WaitAsync().ConfigureAwait(false);

        try
        {
            var state = await _ide.GetStateAsync().ConfigureAwait(false);

            if (!string.Equals(state.ConversationId, answer.ItemId, StringComparison.Ordinal))
            {
                await _ide.AttachAsync(answer.ItemId).ConfigureAwait(false);
            }

            await _ide.RespondAsync(requestId, answer.OptionId).ConfigureAwait(false);
        }
        finally
        {
            _attachGate.Release();
        }
    }

    public async Task<IReadOnlyList<PendingApprovalMessage>> ListPendingApprovalsAsync()
    {
        var state = await _ide.GetStateAsync().ConfigureAwait(false);
        var root = await RootAsync(state).ConfigureAwait(false);
        var items = await ListItemsAsync(ProjectId).ConfigureAwait(false);
        var title = items.FirstOrDefault(i => i.Id == state.ConversationId)?.Title ?? "";

        return
        [
            .. state.Pending.Select(permission => new PendingApprovalMessage
            {
                ItemId = state.ConversationId ?? "",
                ProjectId = ProjectId,
                ProjectName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)),
                SessionTitle = title,
                AgentId = AgentId,
                EntryId = PermissionEntryPrefix + permission.RequestId,
                Kind = "permission",
                Title = permission.Title ?? "需要确认",
                Options = [.. permission.Options.Select(o => new AcpOptionMessage { Id = o.Id, Label = o.Label, Detail = o.Kind })]
            })
        ];
    }

    // ---------------------------------------------------------------- 内部

    internal const string PermissionEntryPrefix = "perm:";

    internal async Task<(IReadOnlyList<IdeMessage> Transcript, IdeState State)> SnapshotInputsAsync()
        => (await _ide.GetTranscriptAsync().ConfigureAwait(false), await _ide.GetStateAsync().ConfigureAwait(false));

    internal void RaiseChanged() => Changed?.Invoke();

    internal void RaiseItemChanged(ItemMessage item) => ItemChanged?.Invoke(item);

    internal static string StateOf(IdeState state) => state.Pending.Count > 0
        ? AcpStates.Waiting
        : state.Activity switch
        {
            "working" => AcpStates.Working,
            "error" => AcpStates.Error,
            _ => AcpStates.Ready
        };

    internal static string ActivityOf(IdeState state) => state.Pending.Count > 0
        ? ItemActivities.Waiting
        : state.Activity switch
        {
            "working" => ItemActivities.Working,
            "error" => ItemActivities.Error,
            _ => ItemActivities.Idle
        };

    internal static List<AcpEntryMessage> BuildEntries(IReadOnlyList<IdeMessage> transcript, IdeState state)
    {
        var entries = new List<AcpEntryMessage>(transcript.Count + state.Pending.Count);
        string? previous = null;

        foreach (var message in transcript)
        {
            var entry = ToEntry(message, previous);
            entries.Add(entry);
            previous = entry.Id;
        }

        foreach (var permission in state.Pending)
        {
            var entry = ToEntry(permission, previous);
            entries.Add(entry);
            previous = entry.Id;
        }

        return entries;
    }

    internal static AcpEntryMessage ToEntry(IdeMessage message, string? afterId) => new()
    {
        Id = message.Id,
        Kind = string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase) ? AcpEntryKinds.User : AcpEntryKinds.Assistant,
        AfterId = afterId,
        Text = message.Content
    };

    internal static AcpEntryMessage ToEntry(IdeApproval approval, string? afterId) => new()
    {
        Id = PermissionEntryPrefix + approval.RequestId,
        Kind = AcpEntryKinds.Permission,
        AfterId = afterId,
        Permission = new AcpPermissionMessage
        {
            Title = approval.Title ?? "需要确认",
            Options = [.. approval.Options.Select(o => new AcpOptionMessage { Id = o.Id, Label = o.Label, Detail = o.Kind })]
        }
    };

    private async Task<string> RootAsync(IdeState state)
    {
        lock (_gate)
        {
            if (_root is not null) return _root;
        }

        var root = state.Cwd;

        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            root = Environment.CurrentDirectory;
        }

        lock (_gate)
        {
            _root = Path.GetFullPath(root);
            return _root;
        }
    }

    private string Resolve(string path)
    {
        var root = _root ?? Environment.CurrentDirectory;
        var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(full, root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "只能访问项目目录内的文件。");
        }

        return full;
    }

    /// <summary>
    /// 一个设备对一条对话的视图。每 600ms 拉一次 ide-signal 的状态与消息，把变化作为 AcpUpdateMessage 推上去。
    /// （原型用轮询；正式版可以让 ide-signal 直接推 SSE。）
    /// </summary>
    private sealed class ConversationAttachment : IAcpAttachment
    {
        private readonly CodeBuddyWorkspace _owner;
        private readonly string _itemId;
        private readonly Action<AcpUpdateMessage> _updated;
        private readonly Dictionary<string, string> _texts = new(StringComparer.Ordinal);
        private readonly HashSet<string> _permissions = new(StringComparer.Ordinal);
        private readonly Timer _timer;
        private int _polling;
        private bool _disposed;
        private string _state;

        public ConversationAttachment(CodeBuddyWorkspace owner, string itemId, AcpSnapshotMessage snapshot, Action<AcpUpdateMessage> updated)
        {
            _owner = owner;
            _itemId = itemId;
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

        public void Start() => _timer.Change(600, 600);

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
                var (transcript, state) = await _owner.SnapshotInputsAsync().ConfigureAwait(false);
                if (_disposed) return;

                var upserts = new List<AcpEntryMessage>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                string? previous = null;

                foreach (var message in transcript)
                {
                    seen.Add(message.Id);

                    if (!_texts.TryGetValue(message.Id, out var known) || !string.Equals(known, message.Content, StringComparison.Ordinal))
                    {
                        _texts[message.Id] = message.Content;
                        upserts.Add(CodeBuddyWorkspace.ToEntry(message, previous));
                    }

                    previous = message.Id;
                }

                foreach (var message in _texts.Keys.Where(id => !seen.Contains(id)).ToList())
                {
                    _texts.Remove(message);
                }

                var removed = new List<string>();
                var current = new HashSet<string>(state.Pending.Select(p => CodeBuddyWorkspace.PermissionEntryPrefix + p.RequestId), StringComparer.Ordinal);

                foreach (var permission in state.Pending)
                {
                    var id = CodeBuddyWorkspace.PermissionEntryPrefix + permission.RequestId;

                    if (!_permissions.Contains(id))
                    {
                        _permissions.Add(id);
                        upserts.Add(CodeBuddyWorkspace.ToEntry(permission, previous));
                    }
                }

                foreach (var id in _permissions.Where(id => !current.Contains(id)).ToList())
                {
                    _permissions.Remove(id);
                    removed.Add(id);
                }

                var next = CodeBuddyWorkspace.StateOf(state);
                var stateChanged = !string.Equals(next, _state, StringComparison.Ordinal);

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
            catch (Exception)
            {
                // IDE 断线或重启时保持安静：下一次轮询会重新同步。
            }
            finally
            {
                Volatile.Write(ref _polling, 0);
            }
        }
    }
}
