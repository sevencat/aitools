namespace CodeBuddyDesk;

/// <summary>
/// 程序用到的所有配置与状态文件都放在 exe 同目录，方便整个文件夹拷走即用。
///
/// 只有一个例外：exe 目录不可写时（装在 Program Files、或从只读介质运行），
/// 回退到用户目录并在界面上写明实际位置——否则程序会因为写不了密钥而直接连不上。
/// </summary>
public static class AppPaths
{
    private const string FallbackFolderName = "CodeBuddyDesk";

    private static readonly Lazy<string> Resolved = new(Resolve);

    /// <summary>放配置的目录：正常情况下就是 exe 所在目录。</summary>
    public static string StateDirectory => Resolved.Value;

    /// <summary>true 表示 exe 目录不可写，用到了用户目录。</summary>
    public static bool IsFallback => !PathsEqual(StateDirectory, BaseDirectory);

    /// <summary>exe 所在目录（末尾不带分隔符）。</summary>
    public static string BaseDirectory =>
        AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>界面提示用的一句话。</summary>
    public static string Description => IsFallback
        ? $"配置在 {StateDirectory}（exe 目录不可写，已回退）"
        : $"配置在 {StateDirectory}";

    private static string Resolve()
    {
        var baseDirectory = BaseDirectory;

        if (IsWritable(baseDirectory))
        {
            MigrateLegacy(baseDirectory);
            return baseDirectory;
        }

        var fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            FallbackFolderName);

        try
        {
            Directory.CreateDirectory(fallback);
        }
        catch (Exception)
        {
            // 用户目录也写不了就只能留在 exe 目录，让后续写入自己报错。
            return baseDirectory;
        }

        return fallback;
    }

    /// <summary>
    /// 老版本把配置放在 %LOCALAPPDATA%\CodeBuddyDesk；现在改到 exe 同目录。
    /// 首次在新位置启动时把还缺的文件复制过来——尤其是 device-key.json，
    /// 换了它设备 id 就变，手机端已配对的记录全部作废。旧文件保留不删。
    /// </summary>
    private static void MigrateLegacy(string target)
    {
        var legacy = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            FallbackFolderName);

        if (PathsEqual(legacy, target) || !Directory.Exists(legacy)) return;

        foreach (var file in Directory.EnumerateFiles(legacy))
        {
            var destination = Path.Combine(target, Path.GetFileName(file));

            if (File.Exists(destination)) continue;

            try
            {
                File.Copy(file, destination);
            }
            catch (Exception)
            {
                // 单个文件搬不过去就算了，不影响其它配置。
            }
        }
    }

    /// <summary>真的写一个文件再删掉，比查目录属性可靠（受 ACL、只读卷、虚拟化影响的地方很多）。</summary>
    private static bool IsWritable(string directory)
    {
        var probe = Path.Combine(directory, "." + Guid.NewGuid().ToString("n")[..8] + ".probe");

        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(probe, "");

            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(probe)) File.Delete(probe);
            }
            catch (Exception)
            {
                // 探测文件删不掉也不影响。
            }
        }
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
