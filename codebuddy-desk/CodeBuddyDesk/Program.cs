using System.Text;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using CodeBuddyDesk;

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
    Win32Platform.Register();
    Direct2DBackend.Register();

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

Win32Platform.Register();
Direct2DBackend.Register();

InstallExceptionHooks();

// 决定这次是否允许崩溃自动重启（自检模式、熔断状态下会拒绝）。必须在建窗口之前。
if (!CrashGuard.OnStartup())
{
    AppLog.Info("restart", "已熔断：本次不启用自动重启");
}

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

var model = new DeskModel();
var desk = new DeskWindow(model);
var window = desk.Build();

if (args.Contains("--healthyreset"))
{
    // 自检：稳定运行一段时间后，崩溃计数应自动清零（配合 CBD_HEALTHY_SECONDS 缩短等待）。
    var log = Path.Combine(AppPaths.StateDirectory, "healthyreset.log");
    var state = Path.Combine(AppPaths.StateDirectory, "restart-state.json");
    var lines = new List<string>();

    window.Loaded += async () =>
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
        Application.Shutdown();
    };
}

if (args.Contains("--crashreal"))
{
    // 真实崩溃：抛一个没人接的异常让进程退出，用来验证「崩了会不会被自动拉起」。
    // 重启出来的新进程带着同样的参数，会再崩一次——正好顺带验证熔断。
    window.Loaded += async () =>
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
    window.Loaded += async () =>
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

        Application.Shutdown();
    };
}

if (args.Contains("--autorelaycheck"))
{
    window.Loaded += async () =>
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

        Application.Shutdown();
    };
}

if (args.Contains("--crashcheck"))
{
    // 自检：在 UI 线程抛异常，确认被钩子拦下、写进日志、程序不退出。
    window.Loaded += async () =>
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

        Application.Shutdown();
    };
}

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
            AppLog.Error("dumpcheck", error);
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
            AppLog.Error("hostcheck", error);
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
                AppLog.Error("uicheck", error);
            }

            Application.Shutdown();
        });

        timer.Start();
    };
}

try
{
    Application.Run(window);

    // 主循环正常结束（关窗口 / 主动退出）——这不是崩溃，清计数。
    CrashGuard.OnCleanExit();
}
catch (Exception error)
{
    AppLog.Fatal("run", error, "Application.Run 抛出的异常（主循环已退出）");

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

        // UI 线程的异常：记下来并继续跑，一个控件刷新失败不该让整个程序退出。
        Application.DispatcherUnhandledException += e =>
        {
            AppLog.Error("ui", e.Exception, "UI 线程/定时器里抛出的异常（已拦截，继续运行）");
            e.Handled = true;
        };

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
