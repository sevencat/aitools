using System.Diagnostics;
using System.Text.Json;

namespace CodeBuddyDesk;

/// <summary>
/// 崩溃后自动重启。
///
/// 只在「进程因未处理异常即将终止」这条路径上拉起一个新的自己——正常关闭窗口不会重启。
///
/// 三道保险，缺一个就会把坏事放大：
///   1. <b>熔断</b>：5 分钟内连续崩到 3 次就停手，否则「启动即崩」会变成无限重启把 CPU 烧光；
///   2. <b>健康重置</b>：正常运行满 60 秒就把计数清零，这样偶发崩溃不会累积到熔断；
///   3. <b>不该重启的不重启</b>：自检模式（<c>--xxxcheck</c>）与用户主动退出。
///
/// 计数存在 exe 同目录的 <c>restart-state.json</c>，跨进程传递——新进程靠它知道"刚崩过"。
/// </summary>
public static class CrashGuard
{
    private const int MaxConsecutiveCrashes = 3;
    private static readonly TimeSpan CrashWindow = TimeSpan.FromMinutes(5);

    /// <summary>稳定运行多久算「好了」。自检时可用环境变量 CBD_HEALTHY_SECONDS 缩短。</summary>
    private static readonly TimeSpan HealthyAfter =
        int.TryParse(Environment.GetEnvironmentVariable("CBD_HEALTHY_SECONDS"), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(60);

    private static readonly object Gate = new();

    private static int _crashes;
    private static DateTimeOffset _firstCrashAt;
    private static int _restarting;
    private static bool _disabled;
    private static int _healthyTimerStarted;

    private static string StatePath => Path.Combine(AppPaths.StateDirectory, "restart-state.json");

    /// <summary>是否允许自动重启（自检模式下为 false）。</summary>
    public static bool Enabled => !_disabled;

    /// <summary>本进程已知的连续崩溃次数。</summary>
    public static int ConsecutiveCrashes { get { lock (Gate) return _crashes; } }

    /// <summary>
    /// 启动时调用一次。读取上次的运行状态，决定这次是否启用自动重启。
    /// 返回 false 表示已熔断：程序可以继续跑，但崩了不会再自动拉起（并会在状态里说明）。
    /// </summary>
    public static bool OnStartup()
    {
        // 自检模式：失败就该让人看到日志，重启只会掩盖问题。
        _disabled = Environment.GetCommandLineArgs().Any(a => a.StartsWith("--", StringComparison.Ordinal) && a.EndsWith("check", StringComparison.Ordinal));

        if (_disabled)
        {
            AppLog.Info("restart", "自检模式，禁用自动重启");
            return true;
        }

        if (IsCircuitOpen())
        {
            AppLog.Fatal("restart", new Exception(
                    $"5 分钟内连续崩溃 {_crashes} 次，已停止自动重启。请查看 log.txt 与 crash.log。"),
                "熔断");

            // 熔断的这次也要起健康定时器：用户修好环境、稳定用上一分钟后，
            // 计数清零，之后再崩就又能自动拉起了，不必手动删状态文件。
            StartHealthyTimer();
            return false;
        }

        // 稳定运行一段时间后清零，避免偶发崩溃慢慢攒到熔断。
        StartHealthyTimer();
        return true;
    }

    /// <summary>
    /// 是否处于熔断状态：5 分钟内已连续崩溃到上限。会顺带把过期计数清掉。
    /// 与 <see cref="_disabled"/> 无关，便于单独验证。
    /// </summary>
    public static bool IsCircuitOpen()
    {
        Load();

        lock (Gate)
        {
            var withinWindow = DateTimeOffset.Now - _firstCrashAt < CrashWindow;

            if (_crashes >= MaxConsecutiveCrashes && withinWindow) return true;

            // 出了窗口的旧计数不算数。
            if (!withinWindow && _crashes > 0)
            {
                _crashes = 0;
                _firstCrashAt = default;
                Save();
            }

            return false;
        }
    }

    /// <summary>
    /// 崩溃路径上调用：写状态并拉起新进程。返回 true 表示已发起重启。
    /// 注意这里可能运行在任一线程，且进程随时会终止，所以只做最小必要的事。
    /// </summary>
    public static bool TryRestart(string stage)
    {
        if (_disabled) return false;

        // 多个线程同时崩溃（或 UnhandledException 与 Run catch 同时触发）时只重启一次。
        if (Interlocked.Exchange(ref _restarting, 1) == 1) return false;

        int crashes;

        lock (Gate)
        {
            if (_crashes == 0) _firstCrashAt = DateTimeOffset.Now;
            _crashes++;
            crashes = _crashes;

            Save();
        }

        if (crashes > MaxConsecutiveCrashes)
        {
            AppLog.Fatal("restart", new Exception($"连续崩溃 {crashes} 次，超过上限，不再重启"),
                "熔断");
            return false;
        }

        try
        {
            var exe = Environment.ProcessPath;

            if (string.IsNullOrEmpty(exe))
            {
                AppLog.Error("restart", new InvalidOperationException("拿不到自身路径，无法重启"));
                return false;
            }

            var start = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = AppPaths.BaseDirectory,
                UseShellExecute = false
            };

            // 把原来的参数带上（自检参数已在 OnStartup 里排除，这里不会出现）。
            foreach (var arg in Environment.GetCommandLineArgs().Skip(1)) start.ArgumentList.Add(arg);

            Process.Start(start);

            AppLog.Info("restart", $"第 {crashes} 次崩溃（{stage}），已启动新进程 {exe}");
            return true;
        }
        catch (Exception error)
        {
            AppLog.Error("restart", error, "拉起新进程失败");
            return false;
        }
    }

    /// <summary>用户主动退出时调用，清掉计数——这不是崩溃。</summary>
    public static void OnCleanExit()
    {
        if (_disabled) return;

        lock (Gate)
        {
            if (_crashes == 0) return;
            _crashes = 0;
            _firstCrashAt = default;
            Save();
        }
    }

    private static void StartHealthyTimer()
    {
        if (Interlocked.Exchange(ref _healthyTimerStarted, 1) == 1) return;

        var timer = new Timer(_ =>
        {
            lock (Gate)
            {
                if (_crashes == 0) return;

                _crashes = 0;
                _firstCrashAt = default;
                Save();
            }

            AppLog.Info("restart", $"已稳定运行 {(int)HealthyAfter.TotalSeconds} 秒，崩溃计数清零");
        }, null, HealthyAfter, Timeout.InfiniteTimeSpan);

        // 不让定时器把进程吊住。
        AppDomain.CurrentDomain.ProcessExit += (_, _) => timer.Dispose();
    }

    private static void Load()
    {
        try
        {
            if (!File.Exists(StatePath)) return;

            var state = JsonSerializer.Deserialize<RestartState>(File.ReadAllText(StatePath));

            if (state is null) return;

            lock (Gate)
            {
                _crashes = state.Crashes;
                _firstCrashAt = state.FirstCrashAt;
            }
        }
        catch (Exception error)
        {
            AppLog.Error("restart", error, "读取重启状态失败");
        }
    }

    private static void Save()
    {
        try
        {
            var state = new RestartState(_crashes, _firstCrashAt);

            File.WriteAllText(StatePath, JsonSerializer.Serialize(state));
        }
        catch (Exception)
        {
            // 存不下来最多是统计不准，不能因此影响主程序。
        }
    }

    private sealed record RestartState(int Crashes, DateTimeOffset FirstCrashAt);
}
