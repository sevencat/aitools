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

    /// <summary>
    /// 提问卡片在时间线里的 id 前缀。审批用 <c>perm:</c>、提问用 <c>q:</c>，
    /// 回包时靠前缀区分走 <c>permission/respond</c> 还是 <c>question/respond</c>。
    /// </summary>
    private const string QuestionPrefix = "q:";

    private readonly DeskModel _model;
    private readonly Func<int, IdeConnection?> _connectionOf;
    private readonly Func<string> _displayName;
    private readonly Func<bool> _hideReasoningFromRemote;

    public DeskWorkspace(
        DeskModel model,
        Func<int, IdeConnection?> connectionOf,
        Func<string> displayName,
        Func<bool>? hideReasoningFromRemote = null)
    {
        _model = model;
        _connectionOf = connectionOf;
        _displayName = displayName;
        _hideReasoningFromRemote = hideReasoningFromRemote ?? (() => false);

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
            .Where(conversation => !conversation.IsUnnamed)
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
            Entries = BuildEntries(itemId, conversation, HideReasoningFromRemote)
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
        var entries = BuildEntries(request.ItemId, conversation, HideReasoningFromRemote);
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

        if (_connectionOf(pid) is not { } connection)
        {
            throw new RemoteException(RemoteMethods.NotFound, "这个 IDE 实例已经不在了。");
        }

        // 提问：走 question/respond，答案按「问题id → 选项原文/自由文本」回给 IDE。
        if (answer.EntryId.StartsWith(QuestionPrefix, StringComparison.Ordinal))
        {
            var requestId = answer.EntryId[QuestionPrefix.Length..];

            if (string.IsNullOrEmpty(requestId))
            {
                throw new RemoteException(RemoteProtocol.InvalidParams, "提问缺少 requestId。");
            }

            var answers = BuildAnswers(answer);

            if (answers.Count == 0)
            {
                throw new RemoteException(RemoteProtocol.InvalidParams, "提问没有任何答案（answers / freeText 都是空的）。");
            }

            await connection.AnswerAsync(conversationId, requestId, answers).ConfigureAwait(false);
            return;
        }

        // 审批：走 permission/respond，只需要 optionId。
        if (string.IsNullOrEmpty(answer.OptionId))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "审批必须给出 optionId。");
        }

        var permissionId = answer.EntryId.StartsWith(PermissionPrefix, StringComparison.Ordinal)
            ? answer.EntryId[PermissionPrefix.Length..]
            : answer.EntryId;

        await connection.RespondAsync(conversationId, permissionId, answer.OptionId).ConfigureAwait(false);
    }

    /// <summary>
    /// 把远端的 <c>answers</c> / <c>freeText</c> 合并成 IDE 要的形状：
    /// 单选 → 字符串，多选 → 字符串数组，自由输入 → 用户敲的文字。
    ///
    /// 同一个问题既有勾选又有自由文本时以勾选为准（手机端不会同时提交两者，
    /// 但真出现了得有个确定规则）。
    /// </summary>
    internal static Dictionary<string, object> BuildAnswers(AcpRespondMessage answer)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);

        if (answer.Answers is not null)
        {
            foreach (var (fieldId, chosen) in answer.Answers)
            {
                if (string.IsNullOrEmpty(fieldId) || chosen is null) continue;

                var picked = chosen.Where(item => !string.IsNullOrWhiteSpace(item)).ToList();
                if (picked.Count == 0) continue;

                result[fieldId] = picked.Count == 1 ? picked[0] : picked.ToArray();
            }
        }

        if (answer.FreeText is not null)
        {
            foreach (var (fieldId, text) in answer.FreeText)
            {
                if (string.IsNullOrEmpty(fieldId) || string.IsNullOrWhiteSpace(text)) continue;
                if (result.ContainsKey(fieldId)) continue;

                result[fieldId] = text.Trim();
            }
        }

        return result;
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
                        Detail = pending.Detail,
                        Options = [.. pending.Options.Select(o => new AcpOptionMessage { Id = o.Id, Label = o.Label, Detail = o.Kind })]
                    });
                }

                // 提问同样要出现在「待处理」里：手机端不打开会话也能看到有人在等回答。
                // 一张卡片可能有多个问题，Options 摊平展示，真正作答仍走 EntryId + answers。
                foreach (var question in conversation.OpenQuestions)
                {
                    approvals.Add(new PendingApprovalMessage
                    {
                        ItemId = ItemId(instance.Pid, conversation.Id),
                        ProjectId = ProjectId(instance.Pid),
                        ProjectName = instance.Label,
                        SessionTitle = conversation.Title,
                        AgentId = AgentId,
                        EntryId = QuestionPrefix + question.RequestId,
                        Kind = "question",
                        Title = question.Title,
                        Detail = string.Join("\n", question.Questions.Select(q => "· " + q.Question)),
                        Options = [.. question.Questions
                            .SelectMany(q => q.Options)
                            .Select(o => new AcpOptionMessage { Id = o.Label, Label = o.Label })]
                    });
                }
            }
        }

        return Task.FromResult<IReadOnlyList<PendingApprovalMessage>>(approvals);
    }

    /// <summary>
    /// 自检用：把「发给手机端的时间线条目与待处理卡片」按真实数据导出来，
    /// 用来确认提问卡片真的能被远端看到（而不只是桌面端自己解析出来了）。
    /// </summary>
    public string DescribeRemoteView() => DumpRemoteView();

    /// <summary>自检用：验证远端回包答案 → IDE 形状的映射。</summary>
    public static string CheckAnswerMapping()
    {
        var lines = new List<string>();

        void Case(string name, AcpRespondMessage answer, string expect)
        {
            var built = BuildAnswers(answer);
            var text = string.Join(", ", built.Select(kv => kv.Key + "=" + (kv.Value is string[] many
                ? "[" + string.Join("|", many) + "]"
                : kv.Value.ToString())));

            lines.Add($"{name}: {text}（应 {expect}）");
        }

        Case("单选", new AcpRespondMessage
        {
            Answers = new() { ["q_0"] = ["同一套泥人 AT 指令"] }
        }, "q_0=同一套泥人 AT 指令（字符串）");

        Case("多选", new AcpRespondMessage
        {
            Answers = new() { ["q_1"] = ["泥人 AT 音响，S10 外挂", "泥人 AT 音响，X30/M20 用"] }
        }, "q_1=[…|…]（数组）");

        Case("自由输入", new AcpRespondMessage
        {
            FreeText = new() { ["q_2"] = "  第三种方案  " }
        }, "q_2=第三种方案（已 trim）");

        Case("勾选优先于自由文本", new AcpRespondMessage
        {
            Answers = new() { ["q_0"] = ["A"] },
            FreeText = new() { ["q_0"] = "不该生效" }
        }, "q_0=A");

        Case("空值被忽略", new AcpRespondMessage
        {
            Answers = new() { ["q_0"] = [] },
            FreeText = new() { ["q_1"] = "   " }
        }, "（空）");

        return string.Join(Environment.NewLine, lines);
    }

    public string DumpRemoteView()
    {
        var lines = new List<string>();

        foreach (var instance in _model.Snapshot().Instances)
        {
            foreach (var conversation in instance.Conversations)
            {
                var itemId = ItemId(instance.Pid, conversation.Id);
                var entries = BuildEntries(itemId, conversation, HideReasoningFromRemote);

                lines.Add($"=== {instance.Label} [{conversation.Title}] entries={entries.Count} state={StateOf(conversation)} ===");

                foreach (var entry in entries.Where(e => e.Kind is AcpEntryKinds.Permission or AcpEntryKinds.Question))
                {
                    lines.Add($"  entry kind={entry.Kind} id={entry.Id}");

                    if (entry.Permission is { } permission)
                    {
                        lines.Add($"    permission title={permission.Title} detail={(permission.Detail ?? "(无)")} " +
                                  $"options={permission.Options.Count}");
                    }

                    if (entry.Question is { } question)
                    {
                        lines.Add($"    question title={question.Title} fields={question.Fields.Count}");

                        foreach (var field in question.Fields)
                        {
                            var choices = string.Join(" | ", field.Choices.Select(c => $"{c.Id}"));
                            lines.Add($"      - {field.Id}: {field.Prompt} multi={field.MultiSelect} " +
                                      $"freeText={field.AllowFreeText} choices=[{choices}]");
                        }
                    }
                }
            }
        }

        return string.Join(Environment.NewLine, lines);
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

    internal static List<AcpEntryMessage> BuildEntries(string itemId, ConversationSnapshot conversation, bool hideReasoning = false)
    {
        // 按 Octopus 自己的上限截断：快照最多 40 条、每条 32K 字符，否则会超过单帧 1MB 被拒。
        var recent = conversation.Messages.Count > AcpLimits.SnapshotEntries
            ? conversation.Messages.Skip(conversation.Messages.Count - AcpLimits.SnapshotEntries).ToList()
            : [.. conversation.Messages];

        var entries = new List<AcpEntryMessage>(recent.Count + conversation.Pending.Count);
        string? previous = null;

        foreach (var message in recent)
        {
            if (ShouldHideMessage(message, hideReasoning)) continue;

            entries.Add(ToEntry(message, previous, hideReasoning));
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

        // 提问卡片同理：agent 停下来等人答，不显示的话手机端会以为「它卡住了」。
        foreach (var question in conversation.OpenQuestions)
        {
            var entry = ToEntry(question, previous);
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

    internal static AcpEntryMessage ToEntry(MessageSnapshot message, string? afterId, bool hideReasoning = false) => new()
    {
        Id = message.Id,
        Kind = message.Role switch
        {
            "user" => AcpEntryKinds.User,
            _ => AcpEntryKinds.Assistant
        },
        AfterId = afterId,
        Text = Clip(RemoteText(message, hideReasoning)),
        IsStreaming = message.Streaming
    };

    /// <summary>打开过滤时，只有工具调用明细完全不转发；思考仍会转发一行折叠占位摘要。</summary>
    internal static bool ShouldHideMessage(MessageSnapshot message, bool hideReasoning) =>
        hideReasoning
        && message.Parts is { Count: > 0 } parts
        && parts.All(part => part.Kind == MessagePart.KindTool);

    /// <summary>思考正文在远端只保留一行长度摘要，不发送具体内容。</summary>
    internal static string ReasoningPlaceholder(MessagePart part) =>
        $"深度思考（{part.Text.Length} 字）";

    /// <summary>
    /// 远端显示的文本。打开过滤时从分片重建正文：去掉工具调用明细，
    /// 思考压成「深度思考（N 字）」占位摘要，只保留真正对用户说的话。
    /// 桌面本地仍可展开查看完整思考与工具过程。
    /// </summary>
    internal static string RemoteText(MessageSnapshot message, bool hideReasoning)
    {
        if (!hideReasoning || message.Parts is not { Count: > 0 } parts) return message.Text;

        var kept = new List<MessagePart>(parts.Count);

        foreach (var part in parts)
        {
            switch (part.Kind)
            {
                case MessagePart.KindReasoning:
                    kept.Add(new MessagePart(MessagePart.KindText, ReasoningPlaceholder(part)));
                    break;

                case MessagePart.KindThinking:
                    kept.Add(new MessagePart(MessagePart.KindText, part.Text));
                    break;

                case MessagePart.KindTool:
                    break;

                default:
                    kept.Add(part);
                    break;
            }
        }

        return kept.Count == 0 ? "" : MessageParts.Flatten(kept);
    }

    internal static AcpEntryMessage ToEntry(ApprovalSnapshot approval, string? afterId) => new()
    {
        Id = PermissionPrefix + approval.RequestId,
        Kind = AcpEntryKinds.Permission,
        AfterId = afterId,
        Permission = new AcpPermissionMessage
        {
            Title = approval.Title,
            Detail = approval.Detail,
            Options = [.. approval.Options.Select(o => new AcpOptionMessage { Id = o.Id, Label = o.Label, Detail = o.Kind })]
        }
    };

    /// <summary>
    /// 一个待回答的提问 → 远端时间线条目。
    ///
    /// 选项的 <c>Id</c> 直接用选项原文：IDE 要求回包时把选项字符串原样放回
    /// <c>answers["问题id"]</c>，而手机端只会回它拿到的 <c>Id</c>，
    /// 两端一致才能保证答案原样送到。
    /// </summary>
    internal static AcpEntryMessage ToEntry(QuestionSnapshot question, string? afterId) => new()
    {
        Id = QuestionPrefix + question.RequestId,
        Kind = AcpEntryKinds.Question,
        AfterId = afterId,
        Question = new AcpQuestionMessage
        {
            Title = question.Title,
            Fields = [.. question.Questions.Select(item => new AcpQuestionFieldMessage
            {
                Id = item.Id,
                Prompt = item.Question,
                MultiSelect = item.MultiSelect,

                // IDE 的提问卡片一律允许「输入自定义回答」（选项下方就有那个输入框），
                // 所以这里恒为 true；Options 为空时它更是唯一可行方式。
                AllowFreeText = true,
                Choices = [.. item.Options.Select(o => new AcpOptionMessage { Id = o.Label, Label = o.Label })]
            })]
        }
    };

    internal bool HideReasoningFromRemote => _hideReasoningFromRemote();

    private ConversationSnapshot? FindConversation(int pid, string conversationId)
        => _model.Snapshot().Instances
            .FirstOrDefault(i => i.Pid == pid)?
            .Conversations.FirstOrDefault(c => c.Id == conversationId && !c.IsUnnamed);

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
        /// <summary>当前已推给远端的卡片 id（审批 perm: 与提问 q:）。用来判断哪张卡被处理掉了。</summary>
        private readonly HashSet<string> _cards = new(StringComparer.Ordinal);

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
                if (entry.Kind is AcpEntryKinds.Permission or AcpEntryKinds.Question) _cards.Add(entry.Id);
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
                var hideReasoning = _owner.HideReasoningFromRemote;
                string? previous = null;

                foreach (var message in conversation.Messages)
                {
                    if (ShouldHideMessage(message, hideReasoning)) continue;

                    seen.Add(message.Id);

                    // 和快照里存的一样用截断后的文本比较，否则超长消息会被当成"变了"反复重推。
                    var text = Clip(RemoteText(message, hideReasoning));

                    if (!_texts.TryGetValue(message.Id, out var known) || known != text)
                    {
                        _texts[message.Id] = text;
                        upserts.Add(ToEntry(message, previous, hideReasoning));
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

                // 未处理的审批与提问：新增的推上去；处理掉的按 Removed 删掉（历史上允许删除）。
                var current = new HashSet<string>(
                    conversation.Pending.Select(p => PermissionPrefix + p.RequestId)
                        .Concat(conversation.OpenQuestions.Select(q => QuestionPrefix + q.RequestId)),
                    StringComparer.Ordinal);

                foreach (var pending in conversation.Pending)
                {
                    var id = PermissionPrefix + pending.RequestId;

                    if (_cards.Add(id)) upserts.Add(ToEntry(pending, previous));
                }

                // 提问也要推：否则手机端永远看不到「有人在等你回答」。
                foreach (var question in conversation.OpenQuestions)
                {
                    var id = QuestionPrefix + question.RequestId;

                    if (_cards.Add(id)) upserts.Add(ToEntry(question, previous));
                }

                foreach (var gone in _cards.Where(id => !current.Contains(id)).ToList())
                {
                    _cards.Remove(gone);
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
