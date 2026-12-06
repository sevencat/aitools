namespace CodeBuddyDesk;

/// <summary>
/// 中继登录态（刷新令牌等）落在自己的目录里。
/// 刻意不碰 Octopus 桌面版在凭据管理器里的那一份：那里的刷新令牌只能消费一次，
/// 被这边用掉的话桌面版下次刷新会被判成"被盗"而强制退出。
/// </summary>
public sealed class RelaySessionFile : Octopus.Remote.Relay.IRelaySessionStore
{
    private readonly string _path;

    public RelaySessionFile(string path) => _path = path;

    public Task<string?> LoadAsync()
        => Task.FromResult(File.Exists(_path) ? File.ReadAllText(_path) : null);

    public Task SaveAsync(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            if (File.Exists(_path)) File.Delete(_path);
            return Task.CompletedTask;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, value);
        return Task.CompletedTask;
    }
}
