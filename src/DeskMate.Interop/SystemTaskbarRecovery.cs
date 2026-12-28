namespace DeskMate.Interop;

/// <summary>
/// 系统任务栏的「复原」入口：把 DeskMate 可能留下的三种痕迹一次性清掉 ——
/// 区域裁剪（保留托盘模式）、DWM 隐身 / SW_HIDE、以及被改写的自动隐藏设置。
/// <para>
/// 正常退出由 <c>TaskbarBarWindow.Disable</c> 自己还原；这里服务两个兜底场景：
/// 1) 看门狗进程（<c>DeskMate.exe --watchdog</c>）发现主进程已经不在（崩溃、被任务管理器杀掉）；
/// 2) 人工排障时的 <c>DeskMate.exe --restore-system</c>。
/// </para>
/// </summary>
public static class SystemTaskbarRecovery
{
    private const string TaskbarClassName = "Shell_TrayWnd";

    /// <summary>
    /// 还原系统任务栏。<paramref name="autoHide"/> 为 null 表示不动自动隐藏设置
    /// （不知道原始值时不猜），否则按给定值写回去。
    /// </summary>
    public static bool Restore(bool? autoHide = null)
    {
        var taskbar = WindowInterop.FindWindow(TaskbarClassName);
        if (taskbar == IntPtr.Zero)
        {
            return false;
        }

        // 顺序无所谓，但裁剪要先去掉：区域还在时窗口形状是残缺的，显示出来也是残缺的。
        WindowInterop.SetWindowRegion(taskbar, IntPtr.Zero);
        WindowInterop.SetCloaked(taskbar, false);
        WindowInterop.SetWindowShown(taskbar, true);

        if (autoHide is { } value)
        {
            // ABM_SETSTATE 的 hWnd 不参与，和 GetTaskbarState 一样传 0。
            ShellAppBar.SetTaskbarAutoHide(IntPtr.Zero, value);
        }

        return true;
    }
}
