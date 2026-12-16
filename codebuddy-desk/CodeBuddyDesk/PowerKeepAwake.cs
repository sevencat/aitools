using System.Runtime.InteropServices;

namespace CodeBuddyDesk;

/// <summary>
/// 阻止 Windows 因空闲进入睡眠/休眠。
///
/// 用 <c>SetThreadExecutionState</c> 设置 <c>ES_CONTINUOUS | ES_SYSTEM_REQUIRED</c>：
/// 不阻止屏幕自动关闭，也不阻止用户手动睡眠或合盖；状态绑定调用线程，
/// 所以必须在常驻的界面线程上调用，并在退出时用 <c>ES_CONTINUOUS</c> 清除。
/// </summary>
internal static class PowerKeepAwake
{
    [Flags]
    private enum ExecutionState : uint
    {
        Continuous = 0x80000000,
        SystemRequired = 0x00000001
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern ExecutionState SetThreadExecutionState(ExecutionState flags);

    public static bool IsActive { get; private set; }

    /// <summary>开启或取消「阻止系统睡眠」。返回本次调用是否成功。</summary>
    public static bool Apply(bool enabled)
    {
        if (!OperatingSystem.IsWindows())
        {
            IsActive = false;
            return false;
        }

        try
        {
            var flags = enabled
                ? ExecutionState.Continuous | ExecutionState.SystemRequired
                : ExecutionState.Continuous;

            var result = SetThreadExecutionState(flags);
            var ok = result != 0;

            if (enabled && !ok)
            {
                AppLog.Error("power", new InvalidOperationException("SetThreadExecutionState 失败"),
                    "err=" + Marshal.GetLastWin32Error());
            }

            IsActive = enabled && ok;
            return ok;
        }
        catch (Exception error)
        {
            IsActive = false;
            AppLog.Error("power", error);
            return false;
        }
    }
}
