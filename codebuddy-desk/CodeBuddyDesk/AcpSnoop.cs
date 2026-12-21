using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeBuddyDesk;

/// <summary>
/// 临时排查工具：以第二个客户端连到 CodeBuddy IDE 的命名管道，
/// 把桥接层的完整 JSON-RPC 帧（包括 method/params）原样写到 acpsnoop.log。
/// 不像主连接那样只处理 messages/state，这里什么都记，用来确认 IDE 到底有没有把错误发出来。
/// </summary>
internal static class AcpSnoop
{
    private const string PipePrefix = @"\\.\pipe\";
    private const int ProtocolVersion = 1;
    private const int ListenSeconds = 60;

    private static readonly JsonSerializerOptions OutboundJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly object LogGate = new();
    private static string _logPath = "";

    public static async Task RunAsync(int? pid)
    {
        _logPath = Path.Combine(AppPaths.StateDirectory, "acpsnoop.log");

        lock (LogGate)
        {
            File.WriteAllText(_logPath,
                $"=== ACP snoop {DateTime.Now:O} ==={Environment.NewLine}", Encoding.UTF8);
        }

        var instances = IdeInstanceScanner.Scan();

        if (pid is not null)
        {
            instances = instances.Where(i => i.Pid == pid.Value).ToList();
        }

        var instance = instances.FirstOrDefault(i => i.Alive) ?? instances.FirstOrDefault();

        if (instance is null)
        {
            Log("没有找到 CodeBuddy IDE 实例（~/.codebuddy/ide-acp/*.json）");
            return;
        }

        Log($"目标 pid={instance.Pid} cwd={instance.Cwd} socket={instance.Socket}");

        var name = instance.Socket.StartsWith(PipePrefix, StringComparison.Ordinal)
            ? instance.Socket[PipePrefix.Length..]
            : instance.Socket;

        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var connectLimit = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        try
        {
            await pipe.ConnectAsync(connectLimit.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Log("连接命名管道失败：" + error.Message);
            return;
        }

        using var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 8192, leaveOpen: true);
        using var stop = new CancellationTokenSource();

        var pending = new Dictionary<long, TaskCompletionSource<JsonNode?>>();
        var readLoop = Task.Run(() => ReadLoopAsync(reader, pending, stop.Token), stop.Token);

        try
        {
            var init = await RequestAsync(writer, pending, 1, "bridge/initialize", new JsonObject
            {
                ["token"] = instance.Token,
                ["protocolVersion"] = ProtocolVersion,
                ["client"] = new JsonObject
                {
                    ["name"] = "CodeBuddyDesk-Snoop",
                    ["version"] = "1.0",
                    ["kind"] = "standalone"
                }
            }, TimeSpan.FromSeconds(8)).ConfigureAwait(false);

            Log("initialize=" + (init?["protocolVersion"] is null ? "失败" : "成功"));

            if (init?["protocolVersion"] is null) return;

            var list = await RequestAsync(writer, pending, 2, "conversation/list",
                new JsonObject { ["limit"] = 20 }, TimeSpan.FromSeconds(8)).ConfigureAwait(false);

            var ids = new List<string>();

            if (list?["conversations"] is JsonArray items)
            {
                foreach (var item in items)
                {
                    if (item?["conversationId"] is not JsonValue value || !value.TryGetValue<string>(out var id)) continue;
                    if (!string.IsNullOrEmpty(id)) ids.Add(id);
                }
            }

            Log($"会话数={ids.Count}");

            var nextId = 3;

            foreach (var id in ids.Take(8))
            {
                await RequestAsync(writer, pending, nextId++, "conversation/attach",
                    new JsonObject { ["conversationId"] = id }, TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            }

            Log($"开始监听 {ListenSeconds} 秒，完整帧写入 {_logPath}");
            await Task.Delay(TimeSpan.FromSeconds(ListenSeconds)).ConfigureAwait(false);
        }
        finally
        {
            stop.Cancel();

            try { await Task.WhenAny(readLoop, Task.Delay(1000)).ConfigureAwait(false); } catch (Exception) { }
        }
    }

    private static async Task ReadLoopAsync(
        StreamReader reader,
        Dictionary<long, TaskCompletionSource<JsonNode?>> pending,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null) return;
                if (line.Length == 0) continue;

                Log("<< " + line);

                try
                {
                    if (JsonNode.Parse(line) is JsonObject frame &&
                        frame["id"] is JsonValue idValue &&
                        idValue.TryGetValue<long>(out var id) &&
                        pending.TryGetValue(id, out var completion))
                    {
                        pending.Remove(id);
                        completion.TrySetResult(frame["result"]?.DeepClone());
                    }
                }
                catch (JsonException)
                {
                    // 原始帧已经记下了，解析失败不影响抓包。
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常结束。
        }
        catch (Exception error)
        {
            Log("读循环异常：" + error.Message);
        }
    }

    private static async Task<JsonNode?> RequestAsync(
        StreamWriter writer,
        Dictionary<long, TaskCompletionSource<JsonNode?>> pending,
        long id,
        string method,
        JsonObject parameters,
        TimeSpan timeout)
    {
        var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = completion;

        var frame = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters
        };

        var text = frame.ToJsonString(OutboundJson);
        Log(">> " + text);
        await writer.WriteAsync(text + "\n").ConfigureAwait(false);

        using var limit = new CancellationTokenSource(timeout);

        try
        {
            return await completion.Task.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Log($"!! {method} 超时");
            pending.Remove(id);
            return null;
        }
    }

    private static void Log(string line)
    {
        lock (LogGate)
        {
            File.AppendAllText(_logPath, $"[{DateTime.Now:HH:mm:ss.fff}] {line}{Environment.NewLine}", Encoding.UTF8);
        }
    }
}
