using System.Diagnostics;
using System.Text;

namespace CodeBuddyDesk;

/// <summary>
/// 统一的异常日志。所有日志都追加到 exe 同目录的 <c>log.txt</c>，超过 2 MB 自动轮转成 <c>log.1.txt</c>。
///
/// 除了给人看的文字，每条记录都带：时间（含毫秒）、线程 id、级别、阶段，以及异常的全部内部异常与堆栈。
/// 这样「偶发崩溃」至少能留下足够定位的线索——没有堆栈的日志基本等于没有。
/// </summary>
public static class AppLog
{
    private const long MaxBytes = 2 * 1024 * 1024;

    private static readonly object Gate = new();
    private static readonly string LogPath = System.IO.Path.Combine(AppPaths.StateDirectory, "log.txt");
    private static readonly string CrashPath = System.IO.Path.Combine(AppPaths.StateDirectory, "crash.log");

    /// <summary>启动时间，记录在文件头，便于把一次运行的所有行圈出来。</summary>
    private static DateTimeOffset _sessionStart = DateTimeOffset.Now;

    static AppLog()
    {
        try
        {
            WriteBanner();
        }
        catch (Exception)
        {
            // 日志系统自己起不来也不能影响主程序。
        }
    }

    public static string FilePath => LogPath;

    /// <summary>普通信息（连接、状态变化、用户操作）。只留最近若干条，不写堆栈。</summary>
    public static void Info(string stage, string message)
    {
        Write("INFO ", stage, message, null, fatal: false);
    }

    /// <summary>可恢复的错误：记下异常与上下文，程序继续跑。</summary>
    public static void Error(string stage, Exception error, string? context = null)
    {
        Write("ERROR", stage, context ?? "", error, fatal: false);
    }

    /// <summary>致命错误：额外写一份 crash.log，方便一眼看到。</summary>
    public static void Fatal(string stage, Exception error, string? context = null)
    {
        Write("FATAL", stage, context ?? "", error, fatal: true);
    }

    /// <summary>
    /// 包一层「即发即忘」的异步调用。这类调用（<c>_ = XxxAsync()</c>）抛出的异常
    /// 既不会进 UI 异常钩子，也不会被谁 await，最终只能靠 UnobservedTaskException 事后发现——太晚。
    /// </summary>
    public static async void Run(string stage, Func<Task> body)
    {
        try
        {
            await body().ConfigureAwait(true);
        }
        catch (Exception error)
        {
            Error(stage, error);
        }
    }

    private static void WriteBanner()
    {
        var version = typeof(AppLog).Assembly.GetName().Version?.ToString() ?? "?";
        var text = new StringBuilder()
            .AppendLine()
            .AppendLine(new string('=', 72))
            .AppendLine($"启动 {_sessionStart:yyyy-MM-dd HH:mm:ss.fff}  v{version}")
            .AppendLine($"exe  {AppPaths.BaseDirectory}")
            .AppendLine($"os   {Environment.OSVersion} / {Environment.Version} / 64bit={Environment.Is64BitProcess}")
            .AppendLine(new string('=', 72))
            .ToString();

        Append(text, fatal: false);
    }

    private static void Write(string level, string stage, string message, Exception? error, bool fatal)
    {
        var builder = new StringBuilder();
        builder.Append('[').Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
            .Append("] [").Append(level).Append("] [T").Append(Environment.CurrentManagedThreadId).Append("] ")
            .Append(stage);

        if (message.Length > 0) builder.Append(" · ").Append(message);
        builder.AppendLine();

        if (error is not null) AppendException(builder, error, 0);

        try
        {
            Append(builder.ToString(), fatal);
        }
        catch (Exception)
        {
            // 写日志失败就算了，绝不能因为日志把程序搞崩。
        }
    }

    /// <summary>异常本体 + 它的内部异常，逐层带堆栈。AggregateException 会摊平。</summary>
    private static void AppendException(StringBuilder builder, Exception error, int depth)
    {
        var indent = new string(' ', depth * 2 + 2);

        builder.Append(indent).Append(error.GetType().FullName).Append(": ").AppendLine(error.Message);

        // 调用点：只在堆栈里没有文件名/行号（没有 PDB）时才补一行，
        // 否则和下面的堆栈重复，还会冒出 ExceptionDispatchInfo.Throw 这类噪音。
        var hasFileInfo = error.StackTrace?.Contains(".cs:line ", StringComparison.Ordinal) == true;

        if (!hasFileInfo)
        {
            foreach (var frame in new StackTrace(error, fNeedFileInfo: true).GetFrames())
            {
                var method = frame.GetMethod();

                if (method is null) continue;

                var typeName = method.DeclaringType?.Name ?? "";
                var methodName = method.Name;

                // 跳过编译器生成的状态机与框架里的重抛辅助帧。
                if (methodName is "MoveNext" or "Throw" or "ThrowForNonSuccess") continue;
                if (typeName.Contains('<') || typeName.Contains("d__") || typeName.Contains("ExceptionDispatchInfo")) continue;

                builder.Append(indent).Append("  在 ").Append(method.DeclaringType?.FullName).Append('.').Append(methodName);

                if (frame.GetFileName() is { } file)
                {
                    builder.Append(" (").Append(System.IO.Path.GetFileName(file)).Append(':')
                        .Append(frame.GetFileLineNumber()).Append(')');
                }

                builder.AppendLine();
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(error.StackTrace))
        {
            foreach (var line in error.StackTrace.Split('\n'))
            {
                builder.Append(indent).Append(line.TrimEnd()).AppendLine();
            }
        }

        if (error is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions) AppendException(builder, inner, depth + 1);
        }
        else if (error.InnerException is { } nested)
        {
            builder.Append(indent).AppendLine("--- 内部异常 ---");
            AppendException(builder, nested, depth + 1);
        }

        if (error.Data.Count > 0)
        {
            foreach (System.Collections.DictionaryEntry item in error.Data)
            {
                builder.Append(indent).Append("  ").Append(item.Key).Append(" = ").Append(item.Value).AppendLine();
            }
        }
    }

    private static void Append(string text, bool fatal)
    {
        lock (Gate)
        {
            Rotate();

            System.IO.File.AppendAllText(LogPath, text, Encoding.UTF8);

            if (fatal)
            {
                System.IO.File.AppendAllText(CrashPath, text, Encoding.UTF8);
            }
        }
    }

    private static void Rotate()
    {
        try
        {
            var info = new FileInfo(LogPath);

            if (!info.Exists || info.Length < MaxBytes) return;

            var backup = LogPath + ".1";

            if (File.Exists(backup)) File.Delete(backup);

            File.Move(LogPath, backup);
        }
        catch (Exception)
        {
            // 轮转失败就继续追加，宁可文件大一点。
        }
    }
}
