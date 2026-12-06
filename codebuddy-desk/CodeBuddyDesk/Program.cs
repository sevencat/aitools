using System.Text;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using CodeBuddyDesk;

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

Win32Platform.Register();
Direct2DBackend.Register();

// 整体字号略大：主题度量必须在应用启动前设好，之后所有控件默认都用这套值。
// 默认是 12/11/14/18/22、控件基线高 28；这里统一 +2，并把基线高加到 32，
// 否则按钮、输入框的行高会跟不上字号，字被裁掉。
ThemeManager.DefaultMetrics = ThemeMetrics.Default with
{
    FontSize = 14,
    FontSizeSmall = 12,
    FontSizeMedium = 16,
    FontSizeLarge = 20,
    FontSizeExtraLarge = 24,
    BaseControlHeight = 32
};

if (args.Contains("--fontcheck"))
{
    // 必须在设置之后再读，否则看到的还是出厂默认值。
    var factory = ThemeMetrics.Default;
    var metrics = ThemeManager.DefaultMetrics;
    var lines = new[]
    {
        $"factory FontSize={factory.FontSize} Small={factory.FontSizeSmall} Medium={factory.FontSizeMedium} Large={factory.FontSizeLarge} ExtraLarge={factory.FontSizeExtraLarge} baseHeight={factory.BaseControlHeight}",
        $"actual  FontSize={metrics.FontSize} Small={metrics.FontSizeSmall} Medium={metrics.FontSizeMedium} Large={metrics.FontSizeLarge} ExtraLarge={metrics.FontSizeExtraLarge} baseHeight={metrics.BaseControlHeight}",
        $"font={metrics.FontFamily}"
    };

    File.WriteAllText(Path.Combine(AppPaths.StateDirectory, "fontcheck.log"), string.Join(Environment.NewLine, lines));
    return;
}

var model = new DeskModel();
var desk = new DeskWindow(model);
var window = desk.Build();

if (args.Contains("--dumpcheck"))
{
    // 自检：把所有消息文本 dump 出来，专门看工具参数有没有 \uXXXX 转义残留。
    window.Loaded += async () =>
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
            Log("dumpcheck", error);
        }

        Application.Shutdown();
    };
}

if (args.Contains("--qrcheck"))
{
    // 自检：生成配对链接与二维码，用官方 PairingLink 解析器做往返校验，并把二维码画成 ASCII。
    window.Loaded += async () =>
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

        Application.Shutdown();
    };
}

if (args.Contains("--relaycheck"))
{
    // 自检：启动 host 并连中继，把登录地址/验证码/最终状态写进 relaycheck.log。
    window.Loaded += async () =>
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

        Application.Shutdown();
    };
}

if (args.Contains("--hostcheck"))
{
    // 自检：自动启动 Octopus host，把端口、设备 id 与配对链接写下来，60 秒后退出（期间可用 ProxyProbe 连接）。
    window.Loaded += async () =>
    {
        var log = Path.Combine(AppPaths.StateDirectory, "hostcheck.log");

        try
        {
            await desk.StartHostUnattendedAsync();
            File.WriteAllText(log, desk.HostInfo + Environment.NewLine + desk.ShowQrForCheck().Replace(Environment.NewLine, " "));
        }
        catch (Exception error)
        {
            Log("hostcheck", error);
        }

        var timer = new DispatcherTimer().IntervalMs(60000).OnTick(() =>
        {
            try
            {
                File.AppendAllText(log, Environment.NewLine + "final: " + desk.Describe());
            }
            catch (Exception)
            {
                // 忽略。
            }

            Application.Shutdown();
        });

        timer.Start();
    };
}

if (args.Contains("--uicheck"))
{
    // 自检：等界面把数据渲染出来，写一份报告再退出。
    window.Loaded += () =>
    {
        var timer = new DispatcherTimer().IntervalMs(6000).OnTick(() =>
        {
            try
            {
                File.WriteAllText(Path.Combine(AppPaths.StateDirectory, "uicheck.log"), desk.Describe());
            }
            catch (Exception error)
            {
                Log("uicheck", error);
            }

            Application.Shutdown();
        });

        timer.Start();
    };
}

AppDomain.CurrentDomain.UnhandledException += (_, e) => Log("unhandled", e.ExceptionObject as Exception);

try
{
    Application.Run(window);
}
catch (Exception error)
{
    Log("run", error);
    throw;
}

static void Log(string stage, Exception? error)
{
    try
    {
        var text = $"[{DateTimeOffset.Now:HH:mm:ss}] {stage}{Environment.NewLine}{error}";
        File.AppendAllText(Path.Combine(AppPaths.StateDirectory, "crash.log"), text + Environment.NewLine + Environment.NewLine);
    }
    catch (Exception)
    {
        // 日志失败就算了。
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
