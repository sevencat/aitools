using System.Text;
using AwAUI.UI;
using CodeBuddyDesk;

// 加 --hold 时自检不自动退出：窗口和对话框留着，方便肉眼检查。
// 不加则维持原行为（写完日志就退出），否则脚本化自检会一直挂着。
var hold = args.Contains("--hold");

// 自检一律用非模态弹窗：模态会把检查流程卡在 ShowDialog 里，日志写不完、程序也退不掉。
// --hold 只是额外决定"检查完了要不要退出"。
if (hold || args.Any(a => a.StartsWith("--", StringComparison.Ordinal) && a.EndsWith("check", StringComparison.Ordinal)))
{
    DeskWindow.NonModalDialogs = true;
}

// 自检收尾。--hold 下什么都不做，让用户自己关窗口——对话框也就不会自己消失。
void FinishCheck()
{
    if (hold)
    {
        AppLog.Info("check", "--hold：保留窗口与对话框，关闭窗口后退出");
        return;
    }

    Ui.Shutdown();
}

var snoopArgument = args.FirstOrDefault(a =>
    a == "--acpsnoop" || a.StartsWith("--acpsnoop=", StringComparison.Ordinal));

if (snoopArgument is not null)
{
    int? snoopPid = null;

    if (snoopArgument.Length > "--acpsnoop=".Length &&
        int.TryParse(snoopArgument["--acpsnoop=".Length..], out var parsedPid))
    {
        snoopPid = parsedPid;
    }

    AcpSnoop.RunAsync(snoopPid).GetAwaiter().GetResult();
    return;
}

if (args.Contains("--autorelaycheck"))
{
    // 自检：给了访问密钥时，判定为「可自动连」，且自动连接绝不发起设备码登录。
    // 配置必须在建窗口之前写，否则 DeskWindow 构造时读到的还是旧配置。
    var settingsFile = Path.Combine(AppPaths.StateDirectory, "settings.json");

    try
    {
        var backup = File.Exists(settingsFile) ? File.ReadAllText(settingsFile) : "";
        var probe = new DeskSettings(AppPaths.StateDirectory);
        probe.SetRelay("https://octoterm.si", "fake-access-key-for-check");

        // 跑完恢复，别把假密钥留在机器上。
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                if (backup.Length > 0) File.WriteAllText(settingsFile, backup);
            }
            catch (Exception)
            {
            }
        };
    }
    catch (Exception error)
    {
        File.WriteAllText(Path.Combine(AppPaths.StateDirectory, "autorelaycheck.log"), "setup failed: " + error);
        return;
    }
}

if (args.Contains("--filtercheck"))
{
    // 自检：真实 ACP content 拆出来的片段是否干净——工具参数不该出现在任何一行里。
    var log = Path.Combine(AppPaths.StateDirectory, "filtercheck.log");
    var lines = new List<string>();

    var sample = System.Text.Json.Nodes.JsonNode.Parse("""
    [
      {"type":"reasoning","text":"用户要求过滤噪音。让我先看渲染逻辑，这里有很长的一段思考……"},
      {"type":"text","text":"先看当前渲染逻辑和消息类型。"},
      {"type":"tool-call","tool":{"name":"Read","status":"executed","args":{"file_path":"F:\\github\\aitools\\Octopus-1.0.3026\\src\\Octopus.Remote\\Relay\\RelayClient.cs","limit":30,"offset":565}}},
      {"type":"tool-call","tool":{"name":"Edit","status":"executed","args":{"file_path":"f:\\github\\aitools\\codebuddy-desk\\CodeBuddyDesk\\DeskWindow.cs","old_string":"a\nb","new_string":"a\nb\nc\nd"}}},
      {"type":"tool-call","tool":{"name":"Grep","status":"executed","args":{"pattern":"member name=\"P:Aprillz","path":"E:\\program\\nuget\\cache\\aprillz.mewui.core\\0.22.1\\lib\\net10.0\\Aprillz.MewUI.xml"}}},
      {"type":"tool-call","tool":{"name":"PowerShell","status":"executed","args":{"command":"cd f:\\github\\aitools\nGet-Process -Name X -ErrorAction SilentlyContinue","description":"停进程"}}},
      {"type":"tool-call","tool":{"name":"SomeUnknownTool","args":{"blob":"<very long json {\\\"x\\\": 1}"}}},
      {"type":"tool-call","tool":{"title":"开始时间: 2026/12/06 GMT +08:00 08:41:53","status":"executed","args":{"file_path":"f:\\github\\aitools\\codebuddy-desk\\CodeBuddyDesk\\DeskWorkspace.cs","offset":400,"limit":55}}},
      {"type":"tool-call","tool":{"name":"mcp__filesystem__read_file","status":"executed","args":{"path":"f:\\github\\aitools\\codebuddy-desk\\CodeBuddyDesk\\Ui.cs"}}},
      {"type":"tool-call","tool":{"title":"开始时间: 2026/12/06 GMT +08:00 09:02:11","status":"executed","args":{"file_path":"f:\\github\\aitools\\codebuddy-desk\\CodeBuddyDesk\\Snapshots.cs","old_string":"a\nb\nc","new_string":"a"}}}
    ]
    """);

    var parts = MessageParts.Parse(sample);

    foreach (var part in parts)
    {
        lines.Add($"[{part.Kind}] {part.Text}");
    }

    var all = string.Join("\n", parts.Select(p => p.Text));

    lines.Add("");
    lines.Add($"partCount={parts.Count}（应为 10：思考 + 正文 + 8 个工具）");

    // 思考正文必须保留（改成 KindReasoning），不能再塌成「深度思考」四个字。
    lines.Add($"reasoningKept={parts.Any(p => p.Kind == MessagePart.KindReasoning && p.Text.Contains("过滤噪音"))}");

    // 旧行为要彻底不再出现：不能有占位式的 thinking 片段。
    lines.Add($"noThinkingPlaceholder={!parts.Any(p => p.Kind == MessagePart.KindThinking && p.Text == "深度思考")}");
    lines.Add($"noArgsDump={!all.Contains("file_path") && !all.Contains("old_string") && !all.Contains("new_string")}");
    lines.Add($"noUnicodeEscape={!all.Contains("\\u00")}");
    lines.Add($"noJsonBraces={!all.Contains("\"args\"") && !all.Contains("{\\\"")}");
    lines.Add($"readLineHasRange={all.Contains("L565-594")}");
    lines.Add($"editLineHasDiff={all.Contains("+4 -2")}");
    lines.Add($"commandFirstLineOnly={!all.Contains("Get-Process")}");
    lines.Add($"unknownToolNoArgs={all.Contains("SomeUnknownTool") && !all.Contains("blob")}");

    // 回归：name 缺失时曾拿 title 兜底，而 title 可能是「开始时间：…」这样的 UI 文案，
    // 于是本该显示「编辑 xxx +3 -4」的行变成了那段文案。
    lines.Add($"noUiTitleLeak={!all.Contains("开始时间") && !all.Contains("GMT +08:00")}");
    lines.Add($"titleFallbackInfersRead={all.Contains("已读取") && all.Contains("DeskWorkspace.cs  L400-454")}");
    lines.Add($"titleFallbackInfersEdit={all.Contains("编辑") && all.Contains("Snapshots.cs  +1 -3")}");

    // mcp__server__tool 这种前缀也要能认出来，否则会退化成只显示工具名。
    lines.Add($"mcpPrefixedRead={all.Contains("已读取") && all.Contains("Ui.cs")}");

    File.WriteAllText(log, string.Join(Environment.NewLine, lines));
    return;
}

if (args.Contains("--scancheck"))
{
    // 自检：实例目录扫描 + 增量同步决策。重点是「别把好连接误杀」。
    var log = Path.Combine(AppPaths.StateDirectory, "scancheck.log");
    var lines = new List<string>();

    try
    {
        // 1) 真实目录：能扫出活着的实例，且不抛异常。
        var scanned = IdeInstanceScanner.ScanAlive();
        lines.Add($"root={IdeInstanceScanner.RootDirectory} exists={Directory.Exists(IdeInstanceScanner.RootDirectory)}");
        lines.Add($"scannedAlive={scanned.Count}");

        foreach (var instance in scanned.Take(5))
        {
            lines.Add($"  pid={instance.Pid} socket={instance.Socket} cwd={instance.Cwd}");
        }

        lines.Add($"isAliveSelf={IdeInstanceScanner.IsAlive(Environment.ProcessId)}（应为 True）");
        lines.Add($"isAliveBogus={IdeInstanceScanner.IsAlive(-1)}（应为 False）");

        // 2) 决策逻辑
        IdeInstance Make(int pid, string socket, string token = "t1") =>
            new(pid, socket, token, $"f:\\w\\p{pid}", DateTimeOffset.Now, true);

        bool AllAlive(int _) => true;
        bool NoneAlive(int _) => false;

        // 2.1 空 + 空 → 什么都不做
        var plan = InstanceSync.Plan([], [], AllAlive);
        lines.Add("");
        lines.Add($"1 empty=> {plan.IsEmpty}（应为 True）");

        // 2.2 新增一个
        plan = InstanceSync.Plan([], [Make(1, "pipe://a")], AllAlive);
        lines.Add($"2 add=> connect={plan.Connect.Count} reconnect={plan.Reconnect.Count} remove={plan.Remove.Count}（应 1/0/0）");

        // 2.3 完全一致 → 不做任何事（这是每 3 秒的主路径，必须安静）
        var existing = new[] { Make(1, "pipe://a") };
        plan = InstanceSync.Plan(existing, [Make(1, "pipe://a")], AllAlive);
        lines.Add($"3 unchanged=> {plan.IsEmpty}（应为 True，否则每 3 秒都会重连）");

        // 2.4 进程退出 → 移除
        plan = InstanceSync.Plan(existing, [], NoneAlive);
        lines.Add($"4 exited=> remove={plan.Remove.Count} pid={string.Join(",", plan.Remove)}（应 1/1）");

        // 2.5 进程还活着但这次没扫到（文件正在被重写）→ 保持不动
        plan = InstanceSync.Plan(existing, [], AllAlive);
        lines.Add($"5 fileMidWrite=> {plan.IsEmpty}（应为 True：不能因为读到半个文件就断掉好连接）");

        // 2.6 令牌变了 → 重连（旧令牌已失效）
        plan = InstanceSync.Plan(existing, [Make(1, "pipe://a", "t2")], AllAlive);
        lines.Add($"6 tokenRotated=> reconnect={plan.Reconnect.Count} token={plan.Reconnect.FirstOrDefault()?.Token}（应 1/t2）");

        // 2.7 管道名变了 → 重连
        plan = InstanceSync.Plan(existing, [Make(1, "pipe://b")], AllAlive);
        lines.Add($"7 socketChanged=> reconnect={plan.Reconnect.Count}（应 1）");

        // 2.8 混合：一个保留、一个新增、一个退出
        var two = new[] { Make(1, "pipe://a"), Make(2, "pipe://b") };
        plan = InstanceSync.Plan(two, [Make(1, "pipe://a"), Make(3, "pipe://c")],
            pid => pid != 2);
        lines.Add($"8 mixed=> connect={plan.Connect.Count}(pid {string.Join(",", plan.Connect.Select(i => i.Pid))}) " +
                  $"reconnect={plan.Reconnect.Count} remove={plan.Remove.Count}(pid {string.Join(",", plan.Remove)})（应 1/0/1）");

        // 2.9 手动刷新 → 全部重连
        plan = InstanceSync.Plan(two, two, AllAlive, forceReconnect: true);
        lines.Add($"9 force=> reconnect={plan.Reconnect.Count}（应为 2）");
    }
    catch (Exception error)
    {
        lines.Add("[error] " + error);
    }

    File.WriteAllText(log, string.Join(Environment.NewLine, lines));
    return;
}

if (args.Contains("--convcheck"))
{
    // 自检：运行中新会话的订阅决策。重点是不重复订阅、不超上限、不误删。
    var log = Path.Combine(AppPaths.StateDirectory, "convcheck.log");
    var lines = new List<string>();

    try
    {
        static (string, string) C(string id, string title = "") => (id, title);

        const int limit = 20;
        var none = new HashSet<string>(StringComparer.Ordinal);

        // 1 空列表 → 什么都不订阅
        var plan = ConversationSync.Plan(none, [], 8, limit);
        lines.Add($"1 empty=> {plan.IsEmpty}（应为 True）");

        // 2 首次连接：列表里 3 个都没订阅 → 全订
        plan = ConversationSync.Plan(none, [C("a"), C("b"), C("c")], 8, limit);
        lines.Add($"2 firstAttach=> attach={plan.Attach.Count}({string.Join(",", plan.Attach.Select(a => a.Id))})（应 3）");

        // 3 全部已订阅 → 空计划（否则每 5 秒都会重灌历史消息）
        var two = new HashSet<string>(["a", "b"], StringComparer.Ordinal);
        plan = ConversationSync.Plan(two, [C("a"), C("b")], 8, limit);
        lines.Add($"3 allSubscribed=> {plan.IsEmpty}（应为 True）");

        // 4 运行中新开一个 → 只订新的
        plan = ConversationSync.Plan(two, [C("new", "测试"), C("a"), C("b")], 8, limit);
        lines.Add($"4 newAppeared=> attach={plan.Attach.Count} id={plan.Attach.FirstOrDefault().Id} " +
                  $"title={plan.Attach.FirstOrDefault().Title}（应 1 / new / 测试）");

        // 5 已满 8 个 → 放弃新的，但不报错
        var full = new HashSet<string>(["1", "2", "3", "4", "5", "6", "7", "8"], StringComparer.Ordinal);
        plan = ConversationSync.Plan(full, [C("9")], 8, limit);
        lines.Add($"5 atCapacity=> attach={plan.Attach.Count} truncated={plan.Truncated}（应 0 / True）");

        // 6 差一个满：订一个，其余截断
        var almost = new HashSet<string>(["1", "2", "3", "4", "5", "6", "7"], StringComparer.Ordinal);
        plan = ConversationSync.Plan(almost, [C("8"), C("9")], 8, limit);
        lines.Add($"6 oneRoom=> attach={plan.Attach.Count} id={plan.Attach.FirstOrDefault().Id} truncated={plan.Truncated}（应 1 / 8 / True）");

        // 7 服务端重复项 → 只订一次
        plan = ConversationSync.Plan(none, [C("a"), C("a")], 8, limit);
        lines.Add($"7 duplicate=> attach={plan.Attach.Count}（应为 1）");

        // 8 会话被关闭：列表未触及 limit，缺的就是关了 → 删除
        plan = ConversationSync.Plan(two, [C("a")], 8, limit);
        lines.Add($"8 closed=> remove={plan.Remove.Count}({string.Join(",", plan.Remove)})（应为 1 / b）");

        // 9 全部关闭：列表为空且未触及 limit → 全删
        plan = ConversationSync.Plan(two, [], 8, limit);
        lines.Add($"9 allClosed=> remove={plan.Remove.Count}（应为 2）");

        // 10 列表正好等于 limit（可能被截断）→ 一律不删，否则会误删界面上还看得见的旧会话
        var twenty = new HashSet<string>(Enumerable.Range(1, 20).Select(i => "s" + i), StringComparer.Ordinal);
        var listed20 = Enumerable.Range(1, 20).Select(i => C("s" + i)).ToList();
        plan = ConversationSync.Plan(twenty, listed20, 8, limit);
        lines.Add($"10 atLimit=> remove={plan.Remove.Count}（应为 0：列表可能被截断）");

        // 11 会话数刚超过 limit：老的那些不在返回里，也不能删
        plan = ConversationSync.Plan(twenty, listed20, 8, limit);
        lines.Add($"11 truncatedByLimit=> remove={plan.Remove.Count}（应为 0）");

        // 12 关闭的同时新开一个：一边删一边订
        plan = ConversationSync.Plan(two, [C("a"), C("c")], 8, limit);
        lines.Add($"12 closeAndOpen=> remove={plan.Remove.Count}({string.Join(",", plan.Remove)}) " +
                  $"attach={plan.Attach.Count}({string.Join(",", plan.Attach.Select(a => a.Id))})（应 1/b 与 1/c）");

        // 13 真实目录里当前这个 IDE 的会话数（只读，仅作参考）
        var scanned = IdeInstanceScanner.ScanAlive();
        lines.Add("");
        lines.Add($"当前存活实例 {scanned.Count} 个");

        foreach (var instance in scanned.Take(3))
        {
            lines.Add($"  pid={instance.Pid} cwd={instance.Cwd}");
        }
    }
    catch (Exception error)
    {
        lines.Add("[error] " + error);
    }

    File.WriteAllText(log, string.Join(Environment.NewLine, lines));
    return;
}

if (args.Contains("--errorcheck"))
{
    // 自检：报错/重试状态的解析与显示。IDE 停在「重试」时 Desk 以前完全看不到。
    var log = Path.Combine(AppPaths.StateDirectory, "errorcheck.log");
    var lines = new List<string>();

    try
    {
        var none = (System.Text.Json.Nodes.JsonNode?)null;
        var scalar = System.Text.Json.Nodes.JsonNode.Parse("\"上下文过长，请压缩后重试\"");
        var objectForm = System.Text.Json.Nodes.JsonNode.Parse("""
        {"code":3012,"message":"maximum context length exceeded","requestId":"r1","traceId":"","data":{}}
        """);
        var noMessage = System.Text.Json.Nodes.JsonNode.Parse("""
        {"code":500,"data":{"detail":"upstream timeout"}}
        """);

        lines.Add($"1 null=> {IdeConnection.ParseError(none) ?? "(null)"}（应为 (null)）");
        lines.Add($"2 string=> {IdeConnection.ParseError(scalar)}");
        lines.Add($"3 object=> {IdeConnection.ParseError(objectForm)}（应带 code 3012）");
        lines.Add($"4 noMessage=> {IdeConnection.ParseError(noMessage)}（应从 data 兜底）");

        var hasCode = IdeConnection.ParseError(objectForm)?.Contains("3012") == true;
        var hasText = IdeConnection.ParseError(scalar)?.Contains("上下文过长") == true;
        var fallback = IdeConnection.ParseError(noMessage)?.Contains("timeout") == true;

        lines.Add("");
        lines.Add($"parsedScalar={hasText}");
        lines.Add($"parsedObjectWithCode={hasCode}");
        lines.Add($"dataFallback={fallback}");

        // 消息层：正文为空、只有 error 的 system 消息要变成 error 片段（否则会被当空消息跳过）。
        var systemMessage = System.Text.Json.Nodes.JsonNode.Parse("""
        {"id":"sys-1","messageType":"system","content":"","error":{"code":3012,"message":"maximum context length exceeded"}}
        """)!.AsObject();

        var errorText = IdeConnection.ParseError(systemMessage["error"]);
        var part = new MessagePart(MessagePart.KindError, errorText ?? "");

        lines.Add($"systemMessageBecomesErrorPart={part.Kind == MessagePart.KindError && part.Text.Length > 0}");

        File.WriteAllText(log, string.Join(Environment.NewLine, lines));
    }
    catch (Exception error)
    {
        File.WriteAllText(log, "failed: " + error);
    }

    return;
}

    if (args.Contains("--approvalcheck"))
    {
        // 自检：审批卡片能不能显示「到底要做什么」。
        // IDE 的 pendingPermissions 只给工具名，真正的参数要按 requestId == tool.id 从消息流反查。
        // 这一层纯数据，不建窗口。
        var log = Path.Combine(AppPaths.StateDirectory, "approvalcheck.log");
        var lines = new List<string>();

        try
        {
            var model = new DeskModel();
            var instance = new IdeInstance(999999, "pipe://check", "check", @"f:\github\aitools\check", DateTimeOffset.Now, true);

            // 灌工具调用消息，走真实的解析路径（ExtractToolDetails + UpsertMessage）。
            void Seed(string json, string messageId)
            {
                var content = System.Text.Json.Nodes.JsonNode.Parse(json)!;

                model.UpsertMessage(
                    instance, "conv-1", messageId, "assistant", "",
                    false,
                    MessageParts.Parse(content),
                    MessageParts.ExtractToolDetails(content));
            }

            Seed("""
            [{"type":"tool-call","tool":{"id":"call_shell_1","name":"PowerShell","args":{"command":"[Console]::OutputEncoding=[Text.Encoding]::UTF8; Get-Process -Name X | Select-Object Id,Name"}}}]
            """, "m1");

            Seed("""
            [{"type":"tool-call","tool":{"id":"call_http_1","name":"WebFetch","args":{"url":"http://169.254.169.254/latest/meta-data"}}}]
            """, "m2");

            Seed("""
            [{"type":"tool-call","tool":{"id":"call_mcp_1","name":"mcp__filesystem__read_file","args":{"path":"f:\\github\\aitools\\readme.md"}}}]
            """, "m3");

            // 每条都让状态里出现一个待审批，requestId 就是上面各条的工具 id。
            string Query(string requestId)
            {
                model.ApplyState(instance, "conv-1", "running", false,
                    [new ApprovalSnapshot(requestId, "PowerShell",
                        [new OptionSnapshot("allow_once", "允许", "allow_once")])],
                    [], null);

                var conversation = model.Snapshot().Instances
                    .FirstOrDefault(i => i.Pid == 999999)?.Conversations
                    .FirstOrDefault(c => c.Id == "conv-1");

                var approval = conversation?.Pending.FirstOrDefault();
                if (approval is null) return "(没有审批项)";

                var hasDetail = !string.IsNullOrWhiteSpace(approval.Detail);

                return $"detailFound={hasDetail}" + Environment.NewLine +
                       (hasDetail ? "detail=" + approval.Detail!.Replace("\r", "").Replace("\n", " ⏎ ") : "detail=(空)");
            }

            lines.Add("--- 命令类审批（应显示去掉编码样板后的命令）---");
            lines.Add(Query("call_shell_1"));
            lines.Add("");
            lines.Add("--- 网址类审批（应显示完整 URL）---");
            lines.Add(Query("call_http_1"));
            lines.Add("");
            lines.Add("--- mcp__ 前缀（应只显示 read_file）---");
            lines.Add(Query("call_mcp_1"));
            lines.Add("");
            lines.Add("--- 关联不到时（应优雅退化，不抛异常）---");
            lines.Add(Query("call_unknown_999"));

            File.WriteAllText(log, string.Join(Environment.NewLine, lines));
        }
        catch (Exception error)
        {
            File.WriteAllText(log, "failed: " + error);
        }

        return;
    }

if (args.Contains("--bdscheck") || args.Contains("--bdcheck"))
{
    // 自检：临时造一个真有任务的 bds 工作区，确认 {"issues":[…]} 能读出来；
    // 再拿「空工作区 / 没初始化 / 目录不存在」确认读不出来时安静返回空、绝不抛异常。
    var log = Path.Combine(AppPaths.StateDirectory, "bdscheck.log");
    var lines = new List<string>();
    var sandbox = Path.Combine(Path.GetTempPath(), "cbd-bdscheck-" + Guid.NewGuid().ToString("N")[..6]);
    var emptyDir = sandbox + "-empty";

    try
    {
        Directory.CreateDirectory(sandbox);

        lines.Add("init=" + RunBds(sandbox, "init"));
        lines.Add("create=" + RunBds(sandbox, "create", "自检任务 A", "-p", "1"));
        lines.Add("create=" + RunBds(sandbox, "create", "自检任务 B", "-p", "3"));

        BeadsReady.ClearCache();
        var ready = BeadsReady.Query(sandbox, out var readyError);
        lines.Add($"有任务 => count={ready.Count} error={(readyError is null ? "(none)" : readyError)}（应 2）");

        foreach (var issue in ready) lines.Add("    " + issue.Label);

        // 空工作区：bds 给 {"issues":[]}、退出码 0，应该一条不报错地返回空。
        Directory.CreateDirectory(emptyDir);
        lines.Add("init=" + RunBds(emptyDir, "init"));

        BeadsReady.ClearCache();
        var none = BeadsReady.Query(emptyDir, out var noneError);
        lines.Add($"空工作区 => count={none.Count} error={(noneError is null ? "(none)" : noneError)}（应 0 且无错）");

        // 没有 .bdsharp 的普通目录：stdout 为空、原因只在 stderr。
        // 必须放在沙箱外面——bds 会往父目录找 .bdsharp，放在沙箱里会读到上面那个库。
        var plain = sandbox + "-plain";
        Directory.CreateDirectory(plain);

        BeadsReady.ClearCache();
        var notWorkspace = BeadsReady.Query(plain, out var workspaceError);
        lines.Add($"未初始化 => count={notWorkspace.Count} error={(workspaceError is null ? "(none)" : workspaceError)}（应 0 且提到 not a BeadSharp workspace）");

        BeadsReady.ClearCache();
        var missing = BeadsReady.Query(@"F:\nonexistent\dir", out var missingError);
        lines.Add($"不存在 => count={missing.Count} error={missingError}（应 0 / 工作目录不存在）");

        lines.Add("");
        lines.Add("neverThrew=true（走到这里就说明上面几种都没让程序崩）");
    }
    catch (Exception error)
    {
        lines.Add("[error] " + error);
    }
    finally
    {
        try { Directory.Delete(sandbox, true); } catch (Exception) { }
        try { Directory.Delete(emptyDir, true); } catch (Exception) { }
        try { Directory.Delete(sandbox + "-plain", true); } catch (Exception) { }
    }

    File.WriteAllText(log, string.Join(Environment.NewLine, lines));
    return;
}

if (args.Contains("--autocontinuecheck"))
{
    // 自检：决策器的空闲门槛、冷却、配额、同批任务重复保护。
    var log = Path.Combine(AppPaths.StateDirectory, "autocontinuecheck.log");
    var lines = new List<string>();
    var t = DateTimeOffset.Now;

    BeadsIssue[] issues = [new BeadsIssue("server-p9c", "AOT 裁剪目标", 1), new BeadsIssue("x-2", "第二项", 2)];

    var engine = new AutoContinueEngine();
    var conv = "c1";

    // 先让引擎记住空闲起点（真实运行里 5 秒一跳，第一次 tick 就是起点）。
    engine.Evaluate(1, conv, true, "assistant", issues, t);

    lines.Add("1 working=" + engine.Evaluate(1, conv, false, "assistant", issues, t.AddSeconds(3)).Reason);
    lines.Add("2 idleShort=" + engine.Evaluate(1, conv, true, "assistant", issues, t.AddSeconds(5)).Reason);

    var prompt = engine.Evaluate(1, conv, true, "assistant", issues, t.AddSeconds(25));
    lines.Add($"3 idleEnough=> shouldPrompt={prompt.ShouldPrompt}");
    lines.Add("     prompt=" + prompt.Prompt);
    lines.Add("     promptFixed=" + (prompt.Prompt == AutoContinueEngine.ContinuationPrompt));

    engine.MarkDispatched(1, conv, issues, t.AddSeconds(25));

    // 发完之后空闲计时重来：先过 20 秒门槛，此时冷却（45s）仍未结束。
    engine.Evaluate(1, conv, true, "assistant", issues, t.AddSeconds(26));
    lines.Add("4 cooldown=" + engine.Evaluate(1, conv, true, "assistant", issues, t.AddSeconds(46)).Reason);

    // 模拟「催一次 → agent 干一下 → 又空闲」重复两轮：重复计数必须累加而不是被清零。
    for (var i = 1; i <= 2; i++)
    {
        var work = t.AddSeconds(46 + i * 60);
        engine.Evaluate(1, conv, false, "assistant", issues, work);
        engine.Evaluate(1, conv, true, "assistant", issues, work.AddSeconds(1));

        var again = engine.Evaluate(1, conv, true, "assistant", issues, work.AddSeconds(21));
        lines.Add($"5.{i} repeatPrompt={again.ShouldPrompt} (repeatsAfter={i})");
        engine.MarkDispatched(1, conv, issues, work.AddSeconds(21));
    }

    engine.Evaluate(1, conv, false, "assistant", issues, t.AddSeconds(300));
    engine.Evaluate(1, conv, true, "assistant", issues, t.AddSeconds(301));
    lines.Add("6 stoppedAfter3=" + engine.Evaluate(1, conv, true, "assistant", issues, t.AddSeconds(330)).Reason);

    BeadsIssue[] changed = [new BeadsIssue("x-2", "第二项", 2)];
    lines.Add($"7 newSignature=> shouldPrompt={engine.Evaluate(1, conv, true, "assistant", changed, t.AddSeconds(400)).ShouldPrompt}");

    var userLast = new AutoContinueEngine();
    userLast.Evaluate(2, "c2", true, "assistant", issues, t);
    lines.Add("8 userLast=" + userLast.Evaluate(2, "c2", true, "user", issues, t.AddSeconds(60)).Reason);

    var capped = new AutoContinueEngine
    {
        IdleBefore = TimeSpan.Zero,
        MinGap = TimeSpan.Zero,
        MaxPerHour = 2,
        MaxRepeatsSameSignature = 99
    };

    for (var i = 0; i < 2; i++)
    {
        var run = capped.Evaluate(3, "c3", true, "assistant", issues, t.AddSeconds(i * 10));
        capped.MarkDispatched(3, "c3", issues, t.AddSeconds(i * 10));
        lines.Add($"9.{i} dispatch={run.ShouldPrompt}");
    }

    lines.Add("10 hourlyCap=" + capped.Evaluate(3, "c3", true, "assistant", issues, t.AddSeconds(60)).Reason);

    var noReady = new AutoContinueEngine();
    noReady.Evaluate(4, "c4", true, "assistant", [], t);
    lines.Add("11 noReady=" + noReady.Evaluate(4, "c4", true, "assistant", [], t.AddSeconds(60)).Reason);

    var freshMessage = new AutoContinueEngine();
    freshMessage.Evaluate(5, "c5", true, "assistant", issues, t);
    lines.Add("15 recentState=" + freshMessage.Evaluate(
        5, "c5", true, "assistant", issues, t.AddSeconds(25), t.AddSeconds(20)).Reason);
    lines.Add("16 oldState=" + freshMessage.Evaluate(
        5, "c5", true, "assistant", issues, t.AddSeconds(50), t.AddSeconds(20)).ShouldPrompt);

    var unansweredConversation = new ConversationSnapshot(
        "u-c1", "t", "idle", false,
        [new MessageSnapshot("m-u1", "user", "继续", false, false, null, t.AddSeconds(-30), t.AddSeconds(-30))],
        [],
        StateUpdatedAt: t.AddSeconds(-30));
    lines.Add("17 unanswered=" + AutoContinueEngine.IsUnansweredRequest(unansweredConversation, t));

    var answeredConversation = new ConversationSnapshot(
        "u-c2", "t", "idle", false,
        [new MessageSnapshot("m-u2", "assistant", "已完成", false, false, null, t.AddSeconds(-30), t.AddSeconds(-30))],
        [],
        StateUpdatedAt: t.AddSeconds(-30));
    lines.Add("18 answeredNotUnanswered=" + !AutoContinueEngine.IsUnansweredRequest(answeredConversation, t));
    lines.Add("19 busyPreparing=" + AutoContinueEngine.IsBusyActivity("preparing"));
    lines.Add("20 idleActivity=" + !AutoContinueEngine.IsBusyActivity("idle"));

    // 设置往返：开关必须能落盘并读回，否则重启就丢。
    var temp = Path.Combine(Path.GetTempPath(), "cbd-autocont-" + Guid.NewGuid().ToString("N")[..8]);

    try
    {
        var settings = new DeskSettings(temp);
        lines.Add("12 defaultOff=" + (!settings.AutoContinue));

        settings.SetAutoContinue(true);
        lines.Add("13 persistedOn=" + new DeskSettings(temp).AutoContinue);

        new DeskSettings(temp).SetAutoContinue(false);
        lines.Add("14 persistedOff=" + (!new DeskSettings(temp).AutoContinue));
    }
    finally
    {
        try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); } catch (Exception) { }
    }

    File.WriteAllText(log, string.Join(Environment.NewLine, lines));
    return;
}

if (args.Contains("--sleepcheck"))
{
    // 自检：禁止睡眠开关能落盘并读回，且系统调用本身可执行。
    var log = Path.Combine(AppPaths.StateDirectory, "sleepcheck.log");
    var lines = new List<string>();
    var temp = Path.Combine(Path.GetTempPath(), "cbd-sleep-" + Guid.NewGuid().ToString("N")[..8]);

    try
    {
        var settings = new DeskSettings(temp);
        lines.Add("1 defaultOff=" + !settings.PreventSleep);

        settings.SetPreventSleep(true);
        var reloaded = new DeskSettings(temp);
        lines.Add("2 persistedOn=" + reloaded.PreventSleep);
        lines.Add("3 hasKey=" + File.ReadAllText(Path.Combine(temp, "settings.json")).Contains("\"preventSleep\": true"));

        reloaded.SetPreventSleep(false);
        lines.Add("4 persistedOff=" + !new DeskSettings(temp).PreventSleep);
    }
    finally
    {
        try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); } catch (Exception) { }
    }

    try
    {
        var applied = PowerKeepAwake.Apply(true);
        lines.Add("5 applyOn=" + applied + " active=" + PowerKeepAwake.IsActive);
    }
    finally
    {
        var reset = PowerKeepAwake.Apply(false);
        lines.Add("6 applyOff=" + reset + " active=" + PowerKeepAwake.IsActive);
    }

    File.WriteAllText(log, string.Join(Environment.NewLine, lines));
    return;
}

if (args.Contains("--recyclecheck"))
{
    // 自检：定期清空回收站开关能落盘并读回。注意不调用实际清空 API，避免自检删掉用户回收站里的文件。
    var log = Path.Combine(AppPaths.StateDirectory, "recyclecheck.log");
    var lines = new List<string>();
    var temp = Path.Combine(Path.GetTempPath(), "cbd-recycle-" + Guid.NewGuid().ToString("N")[..8]);

    try
    {
        var settings = new DeskSettings(temp);
        lines.Add("1 defaultOff=" + !settings.EmptyRecycleBin);

        settings.SetEmptyRecycleBin(true);
        var reloaded = new DeskSettings(temp);
        lines.Add("2 persistedOn=" + reloaded.EmptyRecycleBin);
        lines.Add("3 hasKey=" + File.ReadAllText(Path.Combine(temp, "settings.json")).Contains("\"emptyRecycleBin\": true"));

        reloaded.SetEmptyRecycleBin(false);
        lines.Add("4 persistedOff=" + !new DeskSettings(temp).EmptyRecycleBin);
        lines.Add("5 apiSupported=" + RecycleBinCleaner.IsSupported);
    }
    finally
    {
        try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); } catch (Exception) { }
    }

    File.WriteAllText(log, string.Join(Environment.NewLine, lines));
    return;
}

if (args.Contains("--blitecheck"))
{
    // 自检：BLite 会话设置表能写入、重新打开后读回，且同一项目目录的会话键一致。
    var log = Path.Combine(AppPaths.StateDirectory, "blitecheck.log");
    var lines = new List<string>();
    var temp = Path.Combine(Path.GetTempPath(), "cbd-blite-" + Guid.NewGuid().ToString("N")[..8]);

    try
    {
        var key = SessionKeys.For(@"F:\work\demo", 1234);

        using (var store = new SessionSettingsStore(temp))
        {
            lines.Add("1 defaultOff=" + !store.GetBool(key, SessionSettingKeys.AutoContinue, false));
            store.SetBoolAsync(key, SessionSettingKeys.AutoContinue, true).GetAwaiter().GetResult();
            lines.Add("2 cachedOn=" + store.GetBool(key, SessionSettingKeys.AutoContinue, false));
        }

        using (var store = new SessionSettingsStore(temp))
        {
            store.LoadAsync().GetAwaiter().GetResult();
            lines.Add("3 persistedOn=" + store.GetBool(key, SessionSettingKeys.AutoContinue, false));
            store.SetBoolAsync(key, SessionSettingKeys.AutoContinue, false).GetAwaiter().GetResult();
        }

        using (var store = new SessionSettingsStore(temp))
        {
            store.LoadAsync().GetAwaiter().GetResult();
            lines.Add("4 persistedOff=" + !store.GetBool(key, SessionSettingKeys.AutoContinue, true));
        }

        using (var store = new SessionSettingsStore(temp) { ChatLogKeepPerChat = 5 })
        {
            store.ChatLogEnabled = false;
            store.EnqueueChatLog(key, "chat-1", "关闭时不写");
            store.FlushChatLogsAsync().GetAwaiter().GetResult();
            lines.Add("7 disabledNoLog=" + (store.CountChatLogsAsync(key, "chat-1").GetAwaiter().GetResult() == 0));

            store.ChatLogEnabled = true;

            for (var i = 0; i < 8; i++)
            {
                store.EnqueueChatLog(key, "chat-1", "line-" + i);
            }

            store.FlushChatLogsAsync().GetAwaiter().GetResult();

            var count = store.CountChatLogsAsync(key, "chat-1").GetAwaiter().GetResult();
            lines.Add("8 chatLogCount=" + count);
            lines.Add("9 prunedTo5=" + (count == 5));

            store.ChatLogEnabled = false;
            store.EnqueueChatLog(key, "chat-1", "关闭后不再写");
            store.FlushChatLogsAsync().GetAwaiter().GetResult();
            lines.Add("10 offStopsLog=" + (store.CountChatLogsAsync(key, "chat-1").GetAwaiter().GetResult() == count));
            lines.Add("11 totalCount=" + store.CountAllChatLogsAsync().GetAwaiter().GetResult());
        }

        using (var store = new SessionSettingsStore(temp) { ChatLogKeepPerChat = 500 })
        {
            store.ChatLogEnabled = true;

            for (var i = 0; i < 300; i++)
            {
                store.EnqueueChatLog(key, "chat-2", "line-" + i);
            }

            store.FlushAllChatLogsAsync().GetAwaiter().GetResult();
            lines.Add("14 flushAll=" + (store.CountChatLogsAsync(key, "chat-2").GetAwaiter().GetResult() == 300));

            var cleared = store.ClearChatLogsAsync().GetAwaiter().GetResult();
            lines.Add("15 cleared=" + (cleared > 0 && store.CountAllChatLogsAsync().GetAwaiter().GetResult() == 0));
        }

        lines.Add("16 sameSession=" + (SessionKeys.For(@"F:\work\demo", 9999) == key));
        lines.Add("17 dbFile=" + File.Exists(Path.Combine(temp, "session-settings.blite")));
    }
    finally
    {
        try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); } catch (Exception) { }
    }

    File.WriteAllText(log, string.Join(Environment.NewLine, lines));
    return;
}

if (args.Contains("--questioncheck"))
{
    // 自检：IDE 的提问卡片能否解析（options 是纯字符串数组），以及三种形态是否都认。
    var log = Path.Combine(AppPaths.StateDirectory, "questioncheck.log");
    var lines = new List<string>();

    // 真实形状：IDE 侧 qns/Ons 生成的 pendingQuestion。
    var state = System.Text.Json.Nodes.JsonNode.Parse("""
    {
      "activityState": "waiting",
      "hasInflight": true,
      "pendingQuestion": {
        "requestId": "toolu_abc123",
        "title": "需要确认实现方式",
        "questions": [
          { "id": "q1", "question": "用哪种方案？", "options": ["方案 A：直接改", "方案 B：加开关", "方案 C：先观察"] },
          { "id": "q2", "question": "要一并更新文档吗？", "options": ["是", "否"], "multiSelect": true },
          { "id": "q3", "question": "还有其他要求吗？", "options": [] }
        ]
      }
    }
    """)!.AsObject();

    var parsed = IdeConnection.ParseQuestions(state);

    lines.Add($"count={parsed.Count}（应为 1）");

    foreach (var question in parsed)
    {
        lines.Add($"requestId={question.RequestId} title={question.Title} questions={question.Questions.Count}");

        for (var i = 0; i < question.Questions.Count; i++)
        {
            var item = question.Questions[i];
            var kind = item.IsFreeText ? "自由输入" : item.MultiSelect ? "多选" : "单选";

            lines.Add($"  [{i}] id={item.Id} kind={kind} options={item.Options.Count}");
            lines.Add($"      Q: {item.Question}");

            for (var o = 0; o < item.Options.Count; o++)
            {
                lines.Add($"      {QuestionOptionSnapshot.LetterFor(o)}. {item.Options[o].Label}");
            }
        }
    }

    // 边界：没有 pendingQuestion、options 里混了非字符串、id 缺失。
    lines.Add("");
    lines.Add("emptyState=" + IdeConnection.ParseQuestions(new System.Text.Json.Nodes.JsonObject()).Count + "（应为 0）");

    var dirty = System.Text.Json.Nodes.JsonNode.Parse("""
    {"pendingQuestion":{"requestId":"r1","questions":[
      {"question":"没有 id 的问题","options":["x", 123, null, "y"]}
    ]}}
    """)!.AsObject();

    var dirtyParsed = IdeConnection.ParseQuestions(dirty);
    var dirtyItem = dirtyParsed.FirstOrDefault()?.Questions.FirstOrDefault();

    lines.Add($"dirtyQuestionId={dirtyItem?.Id}（缺失时应补成 q-0）");
    lines.Add($"dirtyOptions=[{string.Join(",", dirtyItem?.Options.Select(o => o.Label) ?? [])}]（非字符串应被丢弃）");

    // 单选/多选的答案形状（与 IDE 侧 iqr 的期望一致：字符串 或 字符串数组）。
    // 用与出站报文相同的选项序列化，确认中文不会被写成 \uXXXX。
    var single = new System.Text.Json.Nodes.JsonObject { ["q1"] = "方案 B：加开关" };

    var multi = new System.Text.Json.Nodes.JsonObject
    {
        ["q2"] = new System.Text.Json.Nodes.JsonArray("是", "否")
    };

    var singleJson = single.ToJsonString(IdeConnection.OutboundJsonForCheck);
    var multiJson = multi.ToJsonString(IdeConnection.OutboundJsonForCheck);

    lines.Add($"singleAnswer={singleJson}");
    lines.Add($"multiAnswer={multiJson}");
    lines.Add($"singleIsPlainString={singleJson.Contains("\"方案 B：加开关\"")}");
    lines.Add($"multiIsStringArray={multiJson.Contains("[\"是\",\"否\"]")}");

    File.WriteAllText(log, string.Join(Environment.NewLine, lines));
    return;
}

if (args.Contains("--logcheck"))
{
    // 自检：制造各类异常，确认日志里能拿到类型、消息、调用点与堆栈。
    var before = File.Exists(AppLog.FilePath) ? new FileInfo(AppLog.FilePath).Length : 0;

    AppLog.Info("logcheck", "开始制造异常");

    // 1. 普通异常
    try { throw new InvalidOperationException("普通的测试异常"); }
    catch (Exception error) { AppLog.Error("logcheck-1", error, "带上下文的错误"); }

    // 2. 内部异常链
    try
    {
        try { throw new ArgumentException("最内层"); }
        catch (Exception inner) { throw new InvalidDataException("中间层", inner); }
    }
    catch (Exception error) { AppLog.Error("logcheck-2", error); }

    // 3. 即发即忘的异步异常（以前会被吞掉）
    AppLog.Run("logcheck-3", async () =>
    {
        await Task.Yield();
        throw new TimeoutException("异步里抛出的");
    });

    // 4. 分帧文件里确认有内容
    Thread.Sleep(500);

    var after = new FileInfo(AppLog.FilePath).Length;
    var text = File.ReadAllText(AppLog.FilePath);
    var report = new List<string>
    {
        $"logFile={AppLog.FilePath}",
        $"grew={after - before} bytes",
        $"hasType={text.Contains("InvalidOperationException")}",
        $"hasMessage={text.Contains("普通的测试异常")}",
        $"hasContext={text.Contains("带上下文的错误")}",
        $"hasFileLine={text.Contains(".cs:")}",
        $"hasStack={text.Contains("   at ") || text.Contains("在 ")}",
        $"innerChain={text.Contains("最内层") && text.Contains("中间层")}",
        $"asyncCaptured={text.Contains("异步里抛出的")}"
    };

    File.WriteAllText(Path.Combine(AppPaths.StateDirectory, "logcheck.log"), string.Join(Environment.NewLine, report));
    return;
}

if (args.Contains("--makeicon"))
{
    // 生成窗口图标：官方 code.ico 最大帧 + 右下角「远程」徽标。
    // 只用到 Avalonia（Skia）解码 PNG 帧，不需要起 UI。
    var source = args.SkipWhile(a => a != "--makeicon").Skip(1).FirstOrDefault()
                 ?? @"E:\program\codebuddy\resources\app\resources\win32\code.ico";
    var target = Path.Combine(AppPaths.StateDirectory, "app.ico");

    try
    {
        IconBuilder.Build(source, target);
        Console.WriteLine("icon written: " + target);

        // 顺手导出 256 与 32 两帧，便于核对好看不好看。
        IconBuilder.ExportPng(target, 256, Path.Combine(AppPaths.StateDirectory, "app-256.png"));
        IconBuilder.ExportPng(target, 32, Path.Combine(AppPaths.StateDirectory, "app-32.png"));
        Console.WriteLine("previews written");
    }
    catch (Exception error)
    {
        Console.WriteLine("failed: " + error);
    }

    return;
}

if (args.Contains("--probe"))
{
    await ProbeAsync();
    return;
}

if (args.Contains("--approvalcheck"))
{
    // 自检：未处理的审批永不被 32 条上限挤掉；处理掉的不再保留。
    var log = Path.Combine(AppPaths.StateDirectory, "approvalcheck.log");
    var lines = new List<string>();

    try
    {
        var checkModel = new DeskModel();
        var instance = new IdeInstance(99999, @"\\.\pipe\test", "tok", @"F:\testcode", DateTimeOffset.UtcNow, true);
        const string conversationId = "conv-1";

        ConversationSnapshot Current() => checkModel.Snapshot().Instances.First().Conversations.First(c => c.Id == conversationId);

        // 先塞 60 条消息，确认被裁到 32。
        for (var i = 0; i < 60; i++)
        {
            checkModel.UpsertMessage(instance, conversationId, "m" + i, i % 2 == 0 ? "user" : "assistant", "消息 " + i, false);
        }

        lines.Add($"消息写入 60 -> 保留 {Current().Messages.Count}（期望 32）");

        // 一个待审批。
        var options = new List<OptionSnapshot>
        {
            new("allow_once", "通过（一次）", "allow_once"),
            new("reject_once", "拒绝（一次）", "reject_once")
        };

        checkModel.ApplyState(instance, conversationId, "waiting", false,
            [new ApprovalSnapshot("req-1", "写入 work.txt", options)]);

        lines.Add($"审批出现 -> pending={Current().Pending.Count}（期望 1）");

        // 再滚 60 条消息：消息被裁到 32，未处理的审批必须还在。
        for (var i = 60; i < 120; i++)
        {
            checkModel.UpsertMessage(instance, conversationId, "m" + i, "assistant", "消息 " + i, false);
        }

        lines.Add($"再写 60 条 -> messages={Current().Messages.Count} pending={Current().Pending.Count}（期望 32 / 1，未审批的没被挤掉）");

        // 极端的：一次灌 500 条，审批依然不能被裁。
        for (var i = 120; i < 620; i++)
        {
            checkModel.UpsertMessage(instance, conversationId, "m" + i, "assistant", "消息 " + i, false);
        }

        lines.Add($"再灌 500 条 -> messages={Current().Messages.Count} pending={Current().Pending.Count}（期望 32 / 1）");
        lines.Add($"最新消息 id={Current().Messages.Last().Id}（应为 m619）");

        // 审批被处理：不再保留（允许删除）。
        checkModel.ApplyState(instance, conversationId, "ready", false, []);

        lines.Add($"审批处理后 -> pending={Current().Pending.Count}（期望 0，已处理的不留）");

        for (var i = 620; i < 700; i++)
        {
            checkModel.UpsertMessage(instance, conversationId, "m" + i, "assistant", "消息 " + i, false);
        }

        lines.Add($"再写 80 条 -> messages={Current().Messages.Count} pending={Current().Pending.Count}（期望 32 / 0）");
    }
    catch (Exception error)
    {
        lines.Add("[error] " + error);
    }

    File.WriteAllText(log, string.Join(Environment.NewLine, lines));
    return;
}

if (args.Contains("--identitycheck"))
{
    // 自检：配置目录位置、标识的缺省值、截断与自定义落盘。
    var log = Path.Combine(AppPaths.StateDirectory, "identitycheck.log");
    var dir = Path.Combine(Path.GetTempPath(), "cbd-identity-" + Guid.NewGuid().ToString("n")[..6]);
    var lines = new List<string>();

    try
    {
        lines.Add($"exeDir={AppPaths.BaseDirectory}");
        lines.Add($"stateDir={AppPaths.StateDirectory}");
        lines.Add($"fallback={AppPaths.IsFallback}");

        var settings = new DeskSettings(dir);

        lines.Add($"default={settings.DisplayName}");
        lines.Add($"expected={DeskSettings.DefaultDisplayName}");
        lines.Add($"isDefault={settings.DisplayName == DeskSettings.DefaultDisplayName}");
        lines.Add($"persisted={File.Exists(Path.Combine(dir, "settings.json"))}");

        lines.Add($"rename=custom-测试-01 -> {settings.Rename("custom-测试-01")}");

        var reloaded = new DeskSettings(dir);
        lines.Add($"reloaded={reloaded.DisplayName}");

        var longName = new string('长', 40);
        var clamped = settings.Rename(longName);
        lines.Add($"clampedChars={clamped.Length} bytes={System.Text.Encoding.UTF8.GetByteCount(clamped)}");

        lines.Add($"empty->default={settings.Rename("   ")}");

        settings.Rename("cbd-restored");
    }
    catch (Exception error)
    {
        lines.Add("[error] " + error);
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch (Exception) { }
    }

    File.WriteAllText(log, string.Join(Environment.NewLine, lines));
    return;
}

InstallExceptionHooks();

// 详细的消息抓包默认关闭，避免持续写几十 MB 的 messages-*.log；排查时加 --messages 临时开启。
if (args.Contains("--messages"))
{
    MessageLog.Init();
}

// 决定这次是否允许崩溃自动重启（自检模式、熔断状态下会拒绝）。必须在建窗口之前。
if (!CrashGuard.OnStartup())
{
    AppLog.Info("restart", "已熔断：本次不启用自动重启");
}

// --fontcheck 挪到窗口建好之后（WireChecks 里）：Avalonia 的字体服务要等平台初始化完才可用。

if (args.Contains("--restartcheck"))
{
    // 自检：崩溃计数、熔断、健康重置。不真的重启进程（真重启由 --crashreal 验证）。
    var log = Path.Combine(AppPaths.StateDirectory, "restartcheck.log");
    var state = Path.Combine(AppPaths.StateDirectory, "restart-state.json");
    var lines = new List<string>();

    try
    {
        lines.Add($"enabledInCheckMode={CrashGuard.Enabled}（自检模式应为 False）");
        lines.Add($"tryRestartRefused={!CrashGuard.TryRestart("restartcheck")}（自检模式必须拒绝重启）");

        var now = DateTimeOffset.Now;
        string State(int crashes, DateTimeOffset at) =>
            System.Text.Json.JsonSerializer.Serialize(new { Crashes = crashes, FirstCrashAt = at });

        // 5 分钟内已崩 3 次 → 熔断。
        File.WriteAllText(state, State(3, now));
        lines.Add($"blockedAfter3={CrashGuard.IsCircuitOpen()}（5 分钟内 3 次应熔断）");

        // 同样的 3 次但发生在窗口之外 → 放行。
        File.WriteAllText(state, State(3, now.AddMinutes(-30)));
        lines.Add($"blockedAfterWindow={!CrashGuard.IsCircuitOpen()}（超窗口应放行）");

        // 只崩 1 次 → 放行。
        File.WriteAllText(state, State(1, now));
        lines.Add($"blockedAfter1={!CrashGuard.IsCircuitOpen()}（1 次不应熔断）");
    }
    catch (Exception error)
    {
        lines.Add("[error] " + error);
    }
    finally
    {
        try { if (File.Exists(state)) File.Delete(state); } catch (Exception) { }
    }

    File.WriteAllText(log, string.Join(Environment.NewLine, lines));
    return;
}

void WireChecks(DeskWindow desk, Window awWindow, string[] args)
{
    var window = new CheckWindow(awWindow);
    if (args.Contains("--healthyreset"))
    {
        // 自检：稳定运行一段时间后，崩溃计数应自动清零（配合 CBD_HEALTHY_SECONDS 缩短等待）。
        var log = Path.Combine(AppPaths.StateDirectory, "healthyreset.log");
        var state = Path.Combine(AppPaths.StateDirectory, "restart-state.json");
        var lines = new List<string>();

        window.Opened += async (_, _) =>
        {
            try
            {
                lines.Add($"stateAtStart={File.Exists(state)}");

                // 等到健康定时器触发（环境变量把它缩短了）。
                for (var i = 0; i < 40 && File.Exists(state); i++) await Task.Delay(250);

                lines.Add($"stateAfterHealthy={File.Exists(state)}（应保持存在，但计数为 0）");
                lines.Add("content=" + (File.Exists(state) ? File.ReadAllText(state) : "(none)"));
                lines.Add($"consecutiveCrashes={CrashGuard.ConsecutiveCrashes}（应为 0）");
            }
            catch (Exception error)
            {
                lines.Add("[error] " + error);
            }

            File.WriteAllText(log, string.Join(Environment.NewLine, lines));
            FinishCheck();
        };
    }

    if (args.Contains("--crashreal"))
    {
        // 真实崩溃：抛一个没人接的异常让进程退出，用来验证「崩了会不会被自动拉起」。
        // 重启出来的新进程带着同样的参数，会再崩一次——正好顺带验证熔断。
        window.Opened += async (_, _) =>
        {
            var log = Path.Combine(AppPaths.StateDirectory, "crashreal.log");

            try
            {
                File.AppendAllText(log,
                    $"[{DateTimeOffset.Now:HH:mm:ss.fff}] pid={Environment.ProcessId} 即将崩溃{Environment.NewLine}");
            }
            catch (Exception)
            {
            }

            await Task.Delay(800);

            // 必须用普通线程：Task.Run 里的异常只会在 GC 时触发 UnobservedTaskException，不会终止进程。
            new Thread(() => throw new InvalidOperationException("真实崩溃自检")) { IsBackground = false }.Start();
        };
    }

    if (args.Contains("--autostartcheck"))
    {
        // 自检：启动时是否自动开了主机、中继是否按「能不能无人工连上」正确决策。
        window.Opened += async (_, _) =>
        {
            var log = Path.Combine(AppPaths.StateDirectory, "autostartcheck.log");

            try
            {
                // 等自动启动跑完（开机流程最多几秒）。
                for (var i = 0; i < 40 && !desk.HostInfo.Contains("running=True"); i++) await Task.Delay(250);
                for (var i = 0; i < 20 && desk.RelayInfo.Contains("status=连接中"); i++) await Task.Delay(250);

                await Task.Delay(1000);

                var canAuto = await desk.CanAutoRelayAsync();
                var settings = File.ReadAllText(Path.Combine(AppPaths.StateDirectory, "settings.json"));

                File.WriteAllText(log, string.Join(Environment.NewLine,
                    "autoStartEnabled=" + desk.AutoStartEnabled,
                    "settingsHasAutoStart=" + settings.Contains("autoStart"),
                    "host=" + desk.HostInfo,
                    "canAutoRelay=" + canAuto,
                    "relay=" + desk.RelayInfo,
                    "noSignInPrompt=" + !desk.RelayInfo.Contains("signin=https"),
                    "--- 界面 ---",
                    desk.Describe()));
            }
            catch (Exception error)
            {
                AppLog.Error("autostartcheck", error);
                File.WriteAllText(log, "failed: " + error);
            }

            FinishCheck();
        };
    }

    if (args.Contains("--autorelaycheck"))
    {
        window.Opened += async (_, _) =>
        {
            var log = Path.Combine(AppPaths.StateDirectory, "autorelaycheck.log");

            try
            {
                for (var i = 0; i < 40 && !desk.HostInfo.Contains("running=True"); i++) await Task.Delay(250);

                var canAuto = await desk.CanAutoRelayAsync();

                await Task.Delay(6000);

                var info = desk.RelayInfo;

                File.WriteAllText(log, string.Join(Environment.NewLine,
                    "canAutoRelay=" + canAuto + "（给了访问密钥，应为 True）",
                    "relay=" + info,
                    "noDeviceCodeLogin=" + !info.Contains("signin=https") + "（自动模式不该出现验证地址）",
                    "skippedAsNotSignedIn=" + info.Contains("未登录") + "（有密钥时不该走这条）"));
            }
            catch (Exception error)
            {
                AppLog.Error("autorelaycheck", error);
                File.WriteAllText(log, "failed: " + error);
            }

            FinishCheck();
        };
    }

    if (args.Contains("--crashcheck"))
    {
        // 自检：在 UI 线程抛异常，确认被钩子拦下、写进日志、程序不退出。
        window.Opened += async (_, _) =>
        {
            var log = Path.Combine(AppPaths.StateDirectory, "crashcheck.log");

            try
            {
                desk.ShowQrDialogForCheck();
                await Task.Delay(1500);

                desk.ThrowOnUiThreadForCheck();
                await Task.Delay(2500);

                // 还能继续刷新就说明没死。
                var alive = desk.Describe();
                var text = File.ReadAllText(AppLog.FilePath);

                File.WriteAllText(log, string.Join(Environment.NewLine,
                    "uiCaptured=" + text.Contains("UI 线程自检异常"),
                    "stillAlive=" + (!string.IsNullOrEmpty(alive) && alive.Contains("tabs=")),
                    "--- 摘要 ---",
                    alive));
            }
            catch (Exception error)
            {
                AppLog.Error("crashcheck", error);
                File.WriteAllText(log, "crashcheck failed: " + error);
            }

            FinishCheck();
        };
    }

    if (args.Contains("--dumpcheck"))
    {
        // 自检：把所有消息文本 dump 出来，专门看工具参数有没有 \uXXXX 转义残留。
        window.Opened += async (_, _) =>
        {
            var log = Path.Combine(AppPaths.StateDirectory, "dumpcheck.log");

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(8));

                var text = desk.DumpMessages(600);
                File.WriteAllText(log, text);

                var escapes = System.Text.RegularExpressions.Regex.Matches(text, @"\\u[0-9a-fA-F]{4}").Count;
                File.AppendAllText(log, $"{Environment.NewLine}=== \\uXXXX 出现次数：{escapes} ===");
            }
            catch (Exception error)
            {
                AppLog.Error("dumpcheck", error);
            }

            FinishCheck();
        };
    }

    if (args.Contains("--statedump"))
    {
        // 诊断：接上真实 IDE 后，把 Desk 模型里解析出的会话状态全部导出。
        // 用来定位「IDE 推了 / Desk 收了吗 / 解析对了吗」。
        window.Opened += async (_, _) =>
        {
            var log = Path.Combine(AppPaths.StateDirectory, "statedump.log");

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(12));
                File.WriteAllText(log, desk.DumpConversationStates());
            }
            catch (Exception error)
            {
                AppLog.Error("statedump", error);
                File.WriteAllText(log, "failed: " + error);
            }

            FinishCheck();
        };
    }

    if (args.Contains("--remotedump"))
    {
        // 诊断：真实数据下，Desk 会发给手机端的时间线/待处理卡片长什么样。
        // 重点看提问（kind=question）有没有真的出现在里面。
        window.Opened += async (_, _) =>
        {
            var log = Path.Combine(AppPaths.StateDirectory, "remotedump.log");

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(12));

                var remote = desk.DescribeRemoteView();
                var answers = desk.CheckAnswerMapping();

                File.WriteAllText(log,
                    "--- 远端会看到的内容 ---" + Environment.NewLine + remote +
                    Environment.NewLine + Environment.NewLine +
                    "--- 答案映射 ---" + Environment.NewLine + answers);
            }
            catch (Exception error)
            {
                AppLog.Error("remotedump", error);
                File.WriteAllText(log, "failed: " + error);
            }

            FinishCheck();
        };
    }

    if (args.Contains("--qshot"))
    {
        // 诊断：把「有提问的那个会话」切到前台并截图，核对桌面端到底有没有画出卡片。
        window.Opened += async (_, _) =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(9));

                var focused = desk.FocusQuestionForCheck();
                await Task.Delay(1200);

                desk.ScrollSelectedToEndForCheck(desk.FocusedPidForCheck);

                await Task.Delay(800);

                var shot = desk.SaveScreenshot(Path.Combine(AppPaths.StateDirectory, "qshot.png"));
                File.WriteAllText(Path.Combine(AppPaths.StateDirectory, "qshot.log"), focused + Environment.NewLine + shot);
            }
            catch (Exception error)
            {
                AppLog.Error("qshot", error);
                File.WriteAllText(Path.Combine(AppPaths.StateDirectory, "qshot.log"), "failed: " + error);
            }

            FinishCheck();
        };
    }

    if (args.Contains("--qrcheck"))
    {
        // 自检：生成配对链接与二维码，用官方 PairingLink 解析器做往返校验，并把二维码画成 ASCII。
        window.Opened += async (_, _) =>
        {
            var log = Path.Combine(AppPaths.StateDirectory, "qrcheck.log");

            void Write(string text)
            {
                try { File.AppendAllText(log, text + Environment.NewLine); } catch (Exception) { }
            }

            try
            {
                await desk.StartHostUnattendedAsync();
                Write("[host] " + desk.HostInfo);
                Write("[qr] " + desk.ShowQrForCheck());

                var link = desk.PairingLink;

                if (string.IsNullOrEmpty(link))
                {
                    Write("[fail] 没有生成配对链接");
                }
                else
                {
                    // 用 Octopus 自己的解析器读回来：能读通说明手机端也能认。
                    var parsed = Octopus.Remote.Security.PairingLink.TryParse(link);

                    Write($"[parse] ok={parsed is not null} id={parsed?.DeviceId} fpLen={parsed?.Fingerprint.Length} tokenLen={parsed?.Token.Length} name={parsed?.Name} addresses=[{string.Join(", ", parsed?.Addresses ?? [])}]");

                    var matrix = Octopus.Remote.Security.QrCodeEncoder.Encode(link, Octopus.Remote.Security.QrErrorCorrectionLevel.Medium);
                    Write($"[qr] version={matrix.Version} size={matrix.Size}");

                    // 上半部分画成 ASCII，便于确认定位角与内容分布（█ = 深色模块）。
                    var step = matrix.Size > 45 ? 1 : 1;

                    for (var y = 0; y < matrix.Size; y += step)
                    {
                        var line = new System.Text.StringBuilder(matrix.Size);

                        for (var x = 0; x < matrix.Size; x += step)
                        {
                            line.Append(matrix[x, y] ? "██" : "  ");
                        }

                        Write(line.ToString());
                    }
                    // 让窗口真的把二维码画出来几帧，确认 Image 与位图后端没问题。
                    await Task.Delay(TimeSpan.FromSeconds(2));

                    // 再打开一次弹窗，确认 ShowDialog 可用。
                    desk.ShowQrDialogForCheck();
                    await Task.Delay(TimeSpan.FromSeconds(3));

                    Write("[dialog] 弹窗已打开并保持 3 秒，无异常");
                }
            }
            catch (Exception error)
            {
                Write("[error] " + error);
            }

            FinishCheck();
        };
    }

    if (args.Contains("--relaycheck"))
    {
        // 自检：启动 host 并连中继，把登录地址/验证码/最终状态写进 relaycheck.log。
        window.Opened += async (_, _) =>
        {
            var log = Path.Combine(AppPaths.StateDirectory, "relaycheck.log");

            void Write(string text)
            {
                try { File.AppendAllText(log, text + Environment.NewLine); } catch (Exception) { }
            }

            try
            {
                Write("[start] " + DateTimeOffset.Now.ToString("HH:mm:ss"));

                // 先只登录，把验证地址抓出来写盘，方便人工在浏览器里确认。
                await desk.StartHostUnattendedAsync();
                Write("[host] " + desk.HostInfo);

                var relayTask = desk.StartRelayUnattendedAsync();

                // 等待人在浏览器里确认登录（验证码有效期通常十几分钟；这里守 30 分钟）。
                for (var i = 0; i < 1800; i++)
                {
                    await Task.Delay(1000);

                    var info = desk.RelayInfo;

                    // 每 30 秒记一行，避免日志爆炸；上线立即记。
                    if (i % 30 == 0 || info.Contains("online=True", StringComparison.Ordinal))
                    {
                        Write($"[{i + 1}s] {info}");
                    }

                    if (info.Contains("online=True", StringComparison.Ordinal)) break;
                    if (relayTask.IsCompleted) break;
                }

                Write("[end] " + desk.RelayInfo);
            }
            catch (Exception error)
            {
                Write("[error] " + error);
            }

            FinishCheck();
        };
    }

    if (args.Contains("--hostcheck"))
    {
        // 自检：自动启动 Octopus host，把端口、设备 id 与配对链接写下来，60 秒后退出（期间可用 ProxyProbe 连接）。
        window.Opened += async (_, _) =>
        {
            var log = Path.Combine(AppPaths.StateDirectory, "hostcheck.log");

            try
            {
                await desk.StartHostUnattendedAsync();
                File.WriteAllText(log, desk.HostInfo + Environment.NewLine + desk.ShowQrForCheck().Replace(Environment.NewLine, " "));
            }
            catch (Exception error)
            {
                AppLog.Error("hostcheck", error);
            }

            IDisposable? timer = null;
            timer = Ui.Every(60000, () =>
            {
                _ = timer;

                try
                {
                    File.AppendAllText(log, Environment.NewLine + "final: " + desk.Describe());
                }
                catch (Exception)
                {
                    // 忽略。
                }

                FinishCheck();
            });
        };
    }

    if (args.Contains("--remotecheck"))
    {
        // 自检：中继下发的通知（空闲提醒/设备移除/热更新）与配对请求能否落到界面。
        // 不依赖真实中继服务器：直接模拟事件，核对界面渲染与「拒绝」按钮的结果。
        window.Opened += async (_, _) =>
        {
            var log = Path.Combine(AppPaths.StateDirectory, "remotecheck.log");

            void Write(string text)
            {
                try { File.AppendAllText(log, text + Environment.NewLine); } catch (Exception) { }
            }

            try
            {
                try { if (File.Exists(log)) File.Delete(log); } catch (Exception) { }

                // 不启动真实 host：这些通知与配对面板都走模拟事件，避免和正在运行的实例抢端口。
                Write("[pairing] " + desk.SimulatePairingForCheck("dev-check-0001", "Pixel 9", "123456"));
                await Task.Delay(400);
                Write("[pairing-rendered] " + desk.PairingPanelInfo);
                Write("[pairing-refuse] " + desk.AnswerPairingForCheck(false));

                Write("[idle] " + desk.SimulateRelayEventForCheck("idle-warning", "120"));
                await Task.Delay(400);
                Write("[idle-rendered] " + desk.RemoteNoticeInfo);

                Write("[removed] " + desk.SimulateRelayEventForCheck("device-removed", "dev-check-0001"));
                await Task.Delay(400);
                Write("[removed-rendered] " + desk.RemoteNoticeInfo);

                Write("[update] " + desk.SimulateRelayEventForCheck("host-update", "2.3.4"));
                await Task.Delay(400);
                Write("[update-rendered] " + desk.RemoteNoticeInfo);
            }
            catch (Exception error)
            {
                AppLog.Error("remotecheck", error);
                Write("[error] " + error);
            }

            FinishCheck();
        };
    }

    if (args.Contains("--uicheck"))
    {
        // 自检：等界面把数据渲染出来，写一份报告再退出。
        window.Opened += (_, _) =>
        {
            IDisposable? timer = null;
            timer = Ui.Every(6000, () =>
            {
                _ = timer;

                try
                {
                    File.WriteAllText(Path.Combine(AppPaths.StateDirectory, "uicheck.log"), desk.Describe());
                }
                catch (Exception error)
                {
                    AppLog.Error("uicheck", error);
                }

                FinishCheck();
            });
        };
    }

    if (args.Contains("--themecheck"))
    {
        // 自检：Fluent 2 的主题资源是否真的可用（找不到就会退回兜底色，界面会显得脏），
        // 顺带离屏渲染一张 PNG，便于肉眼核对观感。
        window.Opened += async (_, _) =>
        {
            await Task.Delay(1500);

            try
            {
                var text = desk.DescribeTheme();
                var shot = desk.SaveScreenshot(Path.Combine(AppPaths.StateDirectory, "ui-shot.png"));

                File.WriteAllText(
                    Path.Combine(AppPaths.StateDirectory, "themecheck.log"),
                    text + Environment.NewLine + "shot=" + shot);
            }
            catch (Exception error)
            {
                AppLog.Error("themecheck", error);
            }

            FinishCheck();
        };
    }

    if (args.Contains("--convwatchcheck"))
    {
        // 自检：定期刷新会话列表的循环是否真的在跑（同时确认不会重复 attach）。
        window.Opened += async (_, _) =>
        {
            var log = Path.Combine(AppPaths.StateDirectory, "convwatchcheck.log");

            try
            {
                // 等首次连接 + 两轮 5 秒刷新。
                await Task.Delay(13000);

                var text = desk.DescribeConversationRefreshes();
                var counts = System.Text.RegularExpressions.Regex
                    .Matches(text, @"refreshCount=(\d+)")
                    .Select(m => int.Parse(m.Groups[1].Value))
                    .ToList();

                File.WriteAllText(log, string.Join(Environment.NewLine,
                    text,
                    "",
                    $"第一次刷新至少 1 次、13 秒内应已刷新 3 次左右（首次 + 5s + 10s）",
                    $"minRefresh={(counts.Count == 0 ? 0 : counts.Min())}",
                    $"loopAlive={(counts.Count > 0 && counts.Min() >= 3)}",
                    "--- 界面 ---",
                    desk.Describe()));
            }
            catch (Exception error)
            {
                AppLog.Error("convwatchcheck", error);
                File.WriteAllText(log, "failed: " + error);
            }

            FinishCheck();
        };
    }

    if (args.Contains("--approvalshot"))
    {
        // 自检：把带详情的审批卡片渲染出来截图，肉眼核对等宽字体、换行与边框是否正常。
        window.Opened += async (_, _) =>
        {
            try
            {
                desk.InjectFakeConversationsForCheck();
                await Task.Delay(700);

                desk.SelectConversationForCheck(999999, 1);
                await Task.Delay(500);

                desk.InjectFakeApprovalForCheck(999999, "check-b", "call_shot_1",
                    "Get-ChildItem -Path 'f:\\github\\aitools' -Recurse -Filter *.csproj | Select-Object -First 10");
                await Task.Delay(900);

                // 切到假实例页并滚到底部，让卡片走正常布局，再整窗截图。
                desk.SelectInstanceTabForCheck(999999);
                await Task.Delay(700);

                desk.ScrollSelectedToEndForCheck(999999);
                await Task.Delay(700);

                var shot = desk.SaveScreenshot(Path.Combine(AppPaths.StateDirectory, "approval-shot.png"));

                File.WriteAllText(
                    Path.Combine(AppPaths.StateDirectory, "approvalshot.log"),
                    shot + Environment.NewLine + desk.DescribeApprovalCardForCheck(999999));
            }
            catch (Exception error)
            {
                AppLog.Error("approvalshot", error);
            }

            FinishCheck();
        };
    }

    if (args.Contains("--livecheck"))
    {
        // 自检：真实定时刷新下，新消息应更新、关闭当前会话后内容区应切到剩余会话。
        window.Opened += async (_, _) =>
        {
            var log = Path.Combine(AppPaths.StateDirectory, "livecheck.log");
            var lines = new List<string>();

            try
            {
                desk.InjectFakeConversationsForCheck();
                await Task.Delay(900);

                desk.SelectConversationForCheck(999999, 1);
                await Task.Delay(700);
                lines.Add("1. 初始: " + desk.DescribeActiveForCheck());

                // 只改模型，不手动刷新，等 250ms 定时器自动更新。
                desk.AppendFakeMessageLiveForCheck(999999, "check-b", "live-msg", "实时到达的新消息");
                await Task.Delay(900);
                lines.Add("2. 新消息后: " + desk.DescribeActiveForCheck());

                var shot1 = desk.SaveScreenshot(Path.Combine(AppPaths.StateDirectory, "livecheck-update.png"));

                // 关闭当前选中的会话，tab 和内容区都应切到剩余会话。
                desk.RemoveFakeConversationLiveForCheck(999999, "check-b");
                await Task.Delay(900);
                lines.Add("3. 关闭当前会话后: " + desk.DescribeActiveForCheck());

                var shot2 = desk.SaveScreenshot(Path.Combine(AppPaths.StateDirectory, "livecheck-close.png"));

                File.WriteAllText(log, string.Join(Environment.NewLine, lines)
                    + Environment.NewLine + "shot1=" + shot1 + Environment.NewLine + "shot2=" + shot2);
            }
            catch (Exception error)
            {
                AppLog.Error("livecheck", error);
                File.WriteAllText(log, "failed: " + error);
            }

            FinishCheck();
        };
    }

    if (args.Contains("--scrollcheck"))
    {
        // 自检：自动滚到底部。三种情形都要对。
        window.Opened += async (_, _) =>
        {
            var log = Path.Combine(AppPaths.StateDirectory, "scrollcheck.log");
            var lines = new List<string>();

            try
            {
                // 灌足够多的消息，保证内容比视口高，才有「滚动」可言。
                desk.InjectFakeConversationsForCheck();
                await Task.Delay(600);

                for (var i = 0; i < 24; i++)
                {
                    desk.AppendFakeMessageForCheck(999999, "check-a", $"filler-{i}",
                        $"这是第 {i + 1} 条补充消息，用来把内容撑到超过一屏，这样才看得出是否自动滚到底部。");
                }

                desk.SelectInstanceTabForCheck(999999);
                desk.SelectConversationForCheck(999999, 0);
                await Task.Delay(1600);

                lines.Add("--- 1. 打开会话（应在最底部）---");
                lines.Add(desk.DescribeScrollForCheck(999999));

                // 2. 来新消息 → 应该跟到底部
                desk.AppendFakeMessageForCheck(999999, "check-a", "new-1", "新来的一条消息，视图应该跟到底部。");
                await Task.Delay(1400);

                lines.Add("");
                lines.Add("--- 2. 收到新消息后（应仍在最底部）---");
                lines.Add(desk.DescribeScrollForCheck(999999));

                // 3. 用户往回翻 → 新消息不应该把他拽回底部
                desk.ScrollSelectedToTopForCheck(999999);
                await Task.Delay(500);
                desk.AppendFakeMessageForCheck(999999, "check-a", "new-2", "用户正在往回翻，这条不该把他拽到底部。");
                await Task.Delay(1400);

                lines.Add("");
                lines.Add("--- 3. 用户往回翻后来了新消息（应停在顶部，不被打断）---");
                lines.Add(desk.DescribeScrollForCheck(999999));

                // 4. 用户自己滚回底部 → 恢复跟随
                desk.ScrollSelectedToEndForCheck(999999);
                await Task.Delay(700);
                desk.AppendFakeMessageForCheck(999999, "check-a", "new-3", "回到顶部之后，跟随应该恢复。");
                await Task.Delay(1400);

                lines.Add("");
                lines.Add("--- 4. 滚回底部后来新消息（应恢复跟随）---");
                lines.Add(desk.DescribeScrollForCheck(999999));

                File.WriteAllText(log, string.Join(Environment.NewLine, lines));
            }
            catch (Exception error)
            {
                AppLog.Error("scrollcheck", error);
                File.WriteAllText(log, "failed: " + error);
            }

            FinishCheck();
        };
    }

    if (args.Contains("--reasoningcheck"))
    {
        // 自检：思考正文是否被保留、折叠是否生效、展开状态能否跨重建保持。
        window.Opened += async (_, _) =>
        {
            var log = Path.Combine(AppPaths.StateDirectory, "reasoningcheck.log");
            var lines = new List<string>();

            try
            {
                // 1. 解析层：reasoning 必须变成 KindReasoning 且带正文。
                var content = System.Text.Json.Nodes.JsonNode.Parse("""
                [{"type":"reasoning","text":"第一步：先看 X30 的轴语义。LeftY 前进、LeftX 左移。"},
                 {"type":"tool-call","tool":{"id":"tool-1","name":"Read","args":{"file_path":"F:\\proj\\dog\\Collar\\Collar.Web\\README.md"}}},
                 {"type":"text","text":"轴语义已确认。"}]
                """)!;

                var parts = MessageParts.Parse(content);
                var reasoning = parts.FirstOrDefault(p => p.Kind == MessagePart.KindReasoning);

                lines.Add("--- 1. 解析层 ---");
                lines.Add($"reasoningPartKept={reasoning is not null}");
                lines.Add($"kind={reasoning?.Kind ?? "(无)"} text=\"{reasoning?.Text ?? "(无)"}\"");
                lines.Add($"noPlaceholder={reasoning?.Text != "深度思考"}（应为 True：不能只剩占位词）");

                var remoteMessage = new MessageSnapshot(
                    "remote-1", "assistant", MessageParts.Flatten(parts), false, false, parts);
                var remoteConversation = new ConversationSnapshot("remote-c", "t", "idle", false, [remoteMessage], [], []);
                var keptRemote = DeskWorkspace.BuildEntries("1:remote-c", remoteConversation, hideReasoning: false);
                var hiddenRemote = DeskWorkspace.BuildEntries("1:remote-c", remoteConversation, hideReasoning: true);
                lines.Add($"remoteKeepsReasoning={keptRemote.FirstOrDefault()?.Text?.Contains("第一步") == true}（关掉过滤应保留）");
                lines.Add($"remoteKeepsTool={keptRemote.FirstOrDefault()?.Text?.Contains("已读取") == true}（关掉过滤应保留工具明细）");
                lines.Add($"remoteHidesReasoning={hiddenRemote.FirstOrDefault()?.Text?.Contains("第一步") == false && hiddenRemote.All(e => e.Text?.Contains("轴语义已确认") == true)}（打开过滤应去掉正文）");
                lines.Add($"remoteShowsReasoningPlaceholder={hiddenRemote.FirstOrDefault()?.Text?.Contains("深度思考（") == true && hiddenRemote.All(e => e.Text?.Contains("字）") == true)}（打开过滤应保留占位摘要）");
                lines.Add($"remoteHidesTool={hiddenRemote.All(e => e.Text?.Contains("已读取") != true)}（打开过滤应去掉工具明细）");

                // 只有思考+工具、没有正文的消息：过滤后仍应保留占位摘要，不能整条消失。
                var onlyReasoningParts = MessageParts.Parse(System.Text.Json.Nodes.JsonNode.Parse("""
                [{"type":"reasoning","text":"只思考没有正文"},
                 {"type":"tool-call","tool":{"id":"tool-2","name":"Read","args":{"file_path":"a.cs"}}}]
                """)!)!;
                var onlyReasoningMessage = new MessageSnapshot(
                    "remote-2", "assistant", MessageParts.Flatten(onlyReasoningParts), false, false, onlyReasoningParts);
                var onlyReasoningConversation = new ConversationSnapshot("remote-c2", "t", "idle", false, [onlyReasoningMessage], [], []);
                var onlyReasoningEntries = DeskWorkspace.BuildEntries("1:remote-c2", onlyReasoningConversation, hideReasoning: true);
                lines.Add($"remoteKeepsOnlyReasoningPlaceholder={onlyReasoningEntries.Count == 1 && onlyReasoningEntries[0].Text?.Contains("深度思考（") == true}");
                lines.Add($"remoteOnlyReasoningText=\"{onlyReasoningEntries.FirstOrDefault()?.Text}\"");

                // 2. 界面层：默认折叠，点击后展开，再点收回。
                desk.InjectFakeConversationsForCheck();
                await Task.Delay(700);

                desk.InjectFakeReasoningForCheck(999999, "check-a", "reasoning-1",
                    "第一步：先看 X30 的轴语义。LeftY 前进、LeftX 左移、RightX 左转。\n" +
                    "第二步：确认控制码。\n第三步：状态机要等中间态结束再发下一条指令，否则会打架。");
                await Task.Delay(700);

                desk.SelectInstanceTabForCheck(999999);
                desk.SelectConversationForCheck(999999, 0);
                await Task.Delay(900);

                lines.Add("");
                lines.Add("--- 2. 界面层（默认应折叠：maxLines=4）---");
                lines.Add(desk.DescribeReasoningForCheck(999999, 0));

                desk.ToggleReasoningForCheck(999999, 0);
                await Task.Delay(500);

                lines.Add("");
                lines.Add("--- 3. 展开后（应 maxLines=0 / trimming=None）---");
                lines.Add(desk.DescribeReasoningForCheck(999999, 0));

                // 4. 流式重建后展开状态要保住（这是最容易出问题的地方）。
                desk.AppendFakeMessageForCheck(999999, "check-a", "after-expand", "展开之后又来了一条消息。");
                await Task.Delay(1200);

                lines.Add("");
                lines.Add("--- 4. 新消息导致重建后（仍应保持展开）---");
                lines.Add(desk.DescribeReasoningForCheck(999999, 0));

                desk.ToggleReasoningForCheck(999999, 0);
                await Task.Delay(500);

                lines.Add("");
                lines.Add("--- 5. 再点一次收回（应回到 maxLines=4）---");
                lines.Add(desk.DescribeReasoningForCheck(999999, 0));

                File.WriteAllText(log, string.Join(Environment.NewLine, lines));
            }
            catch (Exception error)
            {
                AppLog.Error("reasoningcheck", error);
                File.WriteAllText(log, "failed: " + error);
            }

            FinishCheck();
        };
    }

    if (args.Contains("--fontcheck"))
    {
        // 自检：字号与基线高来自 DeskTheme，字体家族要等平台起来才问得到。
        window.Opened += (_, _) =>
        {
            var font = Ui.DefaultFontFamily;
            var lines = new[]
            {
                $"theme FontSize={DeskTheme.FontSize} Small={DeskTheme.FontSizeSmall} baseHeight={DeskTheme.BaseControlHeight}",
                $"font={font}"
            };

            File.WriteAllText(Path.Combine(AppPaths.StateDirectory, "fontcheck.log"), string.Join(Environment.NewLine, lines));
            FinishCheck();
        };
    }

    if (args.Contains("--tabcheck"))
    {
        // 自检：一个实例内多个会话应各占一个 tab，切换后消息区跟着换，段间有分隔线。
        window.Opened += async (_, _) =>
        {
            var log = Path.Combine(AppPaths.StateDirectory, "tabcheck.log");

            try
            {
                await Task.Delay(1500);

                desk.InjectFakeConversationsForCheck();
                await Task.Delay(1200);

                var first = desk.DescribeTabForCheck(999999);

                // 切到第二个会话，确认消息区确实换了内容。
                desk.SelectConversationForCheck(999999, 1);
                await Task.Delay(800);

                var second = desk.DescribeTabForCheck(999999);

                // 再塞一个 A/B/C 提问，确认界面把它画出来了。
                desk.InjectFakeQuestionForCheck(999999, "check-b");
                await Task.Delay(1200);

                var withQuestion = desk.DescribeTabForCheck(999999);

                // 关掉一个会话：会话 tab 必须跟着消失（这是「IDE 里关掉会话」的界面同步那一半）。
                desk.RemoveFakeConversationForCheck("check-c");
                await Task.Delay(900);

                var afterClose = desk.DescribeTabForCheck(999999);

                // 再模拟一次「上下文超限、等重试」：错误条必须出现，标题要带「出错」。
                desk.InjectFakeErrorForCheck(999999, "check-b", "maximum context length exceeded（code 3012）");
                await Task.Delay(900);

                var withError = desk.DescribeErrorBannerForCheck(999999);

                // 错误消失后条也要收起来（否则一直在界面上误报）。
                desk.InjectFakeErrorForCheck(999999, "check-b", null);
                await Task.Delay(900);

                var afterRecover = desk.DescribeErrorBannerForCheck(999999);

                // 最后注入一条待审批：卡片上必须出现「到底要做什么」，而不只是工具名。
                desk.InjectFakeApprovalForCheck(999999, "check-b", "call_demo_1", "Get-ChildItem -Recurse | Select-Object -First 5");
                await Task.Delay(1000);

                var withApproval = desk.DescribeTabForCheck(999999);
                var approvalCard = desk.DescribeApprovalCardForCheck(999999);

                File.WriteAllText(log, string.Join(Environment.NewLine,
                    "--- 会话 A（默认选中） ---", first,
                    "--- 切到会话 B ---", second,
                    "--- 会话 B + 一个提问 ---", withQuestion,
                    "--- 关掉会话 C 之后 ---", afterClose,
                    "--- 模拟上下文超限（等重试）---", withError,
                    "--- 错误消除之后 ---", afterRecover,
                    "--- 带详情的待审批 ---", withApproval,
                    "--- 审批卡片实际显示的文字 ---", approvalCard));
            }
            catch (Exception error)
            {
                AppLog.Error("tabcheck", error);
                File.WriteAllText(log, "failed: " + error);
            }

            FinishCheck();
        };
    }
}

// 窗口由 AwAUI 在框架初始化时创建，自检钩子挂到 DeskApp.Ready 上跟着走。
DeskApp.Ready = (desk, window) => WireChecks(desk, window, args);

try
{
    DeskApp.Run(args);

    // 主循环正常结束（关窗口 / 主动退出）——这不是崩溃，清计数。
    CrashGuard.OnCleanExit();
}catch (Exception error)
{
    AppLog.Fatal("run", error, "Avalonia 主循环抛出的异常（已退出）");

    // 这里拦不住进程终止才怪，先重启再往外抛，让退出码仍然是非 0。
    CrashGuard.TryRestart("run");
    throw;
}

/// <summary>
/// 三个异常入口全覆盖，缺一个就会漏掉一类「偶发崩溃」：
///   DispatcherUnhandledException —— UI 线程/定时器抛出的（原来完全没有，是最常见的崩溃来源）；
///   UnobservedTaskException      —— 即发即忘的 Task 里抛出的，GC 时才浮出水面；
///   UnhandledException           —— 其它线程，进程即将终止，只能尽量留痕。
/// </summary>
static void InstallExceptionHooks()
{
    try
    {
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            // 标记已观察，否则 .NET Framework 时代会直接终止进程；.NET 上主要是让它别再弹。
            e.SetObserved();
            AppLog.Error("task", e.Exception, "未被 await 的任务里抛出的异常");
        };

        // UI 线程的异常由 Ui.Post 的 SafeRun 兜住并记日志（见 Ui.cs）。

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            AppLog.Fatal("unhandled", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()),
                "进程级未处理异常，程序即将退出");

            // 这是真正会终止进程的路径：拉起一个新的自己。
            // Process.Start 会先派生进程，所以即使本进程随即退出也不影响。
            CrashGuard.TryRestart("unhandled");
        };

        AppDomain.CurrentDomain.ProcessExit += (_, _) => AppLog.Info("exit", "进程退出");
    }
    catch (Exception error)
    {
        AppLog.Error("hooks", error, "安装异常钩子失败");
    }
}

// 控制台窗口不存在（WinExe），探测结果写到文件里。
static async Task ProbeAsync()
{
    var log = new StringBuilder();
    var model = new DeskModel();
    var connections = new List<IdeConnection>();

    var instances = IdeInstanceScanner.ScanAlive();
    log.AppendLine($"存活实例 {instances.Count} 个");

    foreach (var instance in instances)
    {
        log.AppendLine($"  pid={instance.Pid} cwd={instance.Cwd}");
        model.MarkConnected(instance, false, "probe-register");
        var connection = new IdeConnection(instance, model);
        connection.Start();
        connections.Add(connection);
    }

    log.AppendLine($"注册后 revision={model.Revision} 实例={model.Snapshot().Instances.Count}");

    await Task.Delay(TimeSpan.FromSeconds(8));

    var snapshot = model.Snapshot();
    log.AppendLine();
    log.AppendLine($"快照 revision={snapshot.Revision} 实例={snapshot.Instances.Count}");

    foreach (var item in snapshot.Instances)
    {
        log.AppendLine($"  [{item.Pid}] {item.Label} connected={item.Connected} activity={item.Activity} err={item.LastError}");

        foreach (var conversation in item.Conversations)
        {
            log.AppendLine($"    会议 {conversation.Id[..Math.Min(8, conversation.Id.Length)]} “{conversation.Title}” activity={conversation.Activity} 消息={conversation.Messages.Count} 待审批={conversation.Pending.Count}");

            foreach (var message in conversation.Messages.TakeLast(3))
            {
                var text = message.Text.Replace('\n', ' ');
                log.AppendLine($"      · {message.Role,-9} {(text.Length > 90 ? text[..90] + "…" : text)}");
            }
        }
    }

    foreach (var connection in connections)
    {
        await connection.DisposeAsync();
    }

    var target = Path.Combine(AppPaths.StateDirectory, "probe.log");
    await File.WriteAllTextAsync(target, log.ToString());
    Console.WriteLine(target);
}

// 自检里跑 bds 子命令（init/create），只用于临时沙箱；输出压成一行便于比对。
static string RunBds(string directory, params string[] arguments)
{
    try
    {
        var start = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "bds",
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };

        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        using var process = System.Diagnostics.Process.Start(start);
        if (process is null) return "(启动失败)";

        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(15000))
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { }
            return "(超时)";
        }

        var text = (output.GetAwaiter().GetResult() + " " + error.GetAwaiter().GetResult()).Trim();
        text = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));

        return text.Length <= 120 ? $"[{process.ExitCode}] {text}" : $"[{process.ExitCode}] {text[..120]}…";
    }
    catch (Exception error)
    {
        return "(异常) " + error.Message;
    }
}

internal sealed class CheckWindow
{
    private readonly Window _window;

    public CheckWindow(Window window) => _window = window;

    public static implicit operator CheckWindow(Window window) => new(window);

    public event EventHandler? Opened
    {
        add
        {
            if (value is not null) _window.Opened += _ => value(this, EventArgs.Empty);
        }
        remove
        {
        }
    }
}
