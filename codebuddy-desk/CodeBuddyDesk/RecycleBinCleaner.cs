using System.Runtime.InteropServices;

namespace CodeBuddyDesk;

/// <summary>
/// 调用 Windows Shell API 清空回收站（不弹确认框、不显示进度、不出声）。
/// 开启定期清理后，回收站里的文件会被直接永久删除，不经过确认也无法恢复。
/// </summary>
internal static class RecycleBinCleaner
{
    private const uint SherbNoConfirmation = 0x00000001;
    private const uint SherbNoProgressUi = 0x00000002;
    private const uint SherbNoSound = 0x00000004;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    public static bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>清空所有驱动器的回收站。返回是否成功；失败时 errorCode 为 HRESULT。</summary>
    public static bool Empty(out int errorCode)
    {
        errorCode = 0;

        if (!IsSupported) return false;

        try
        {
            var hr = SHEmptyRecycleBin(
                IntPtr.Zero,
                null,
                SherbNoConfirmation | SherbNoProgressUi | SherbNoSound);

            // S_OK(0) 表示成功；S_FALSE(1) 表示回收站本来就空，同样视为成功。
            if (hr is 0 or 1) return true;

            errorCode = unchecked((int)hr);
            return false;
        }
        catch (Exception error)
        {
            AppLog.Error("recycle-bin", error);
            return false;
        }
    }
}
