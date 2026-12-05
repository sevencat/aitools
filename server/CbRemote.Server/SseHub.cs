using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace CbRemote.Server;

/// <summary>极简 SSE 广播中心：每个浏览器连接一个 Channel。</summary>
public sealed class SseHub
{
    private readonly ConcurrentDictionary<Guid, Channel<string>> _clients = new();

    public int Count => _clients.Count;

    public (Guid Id, ChannelReader<string> Reader) Subscribe()
    {
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(1024)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });

        var id = Guid.NewGuid();
        _clients[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_clients.TryRemove(id, out var channel))
        {
            channel.Writer.TryComplete();
        }
    }

    public void Broadcast(string eventName, object payload)
    {
        string message;
        try
        {
            message = $"event: {eventName}\ndata: {JsonSerializer.Serialize(payload, JsonDefaults.Web)}\n\n";
        }
        catch
        {
            return;
        }

        foreach (var client in _clients.Values)
        {
            client.Writer.TryWrite(message);
        }
    }
}
