using Octopus.Remote.Relay;

namespace Octopus.CodeBuddyProxy;

/// <summary>
/// 把中继登录会话（刷新令牌等）存成本机文件。正式产品应放系统密钥环；
/// 这里为了免依赖，落在 --state 目录下，只对当前用户可读。
/// </summary>
public sealed class FileRelaySessionStore : IRelaySessionStore
{
    private readonly string _path;

    public FileRelaySessionStore(string path) => _path = path;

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
