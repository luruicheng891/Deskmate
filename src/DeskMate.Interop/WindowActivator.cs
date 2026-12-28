using System.Runtime.InteropServices;

namespace DeskMate.Interop;

/// <summary>窗口快速贴边/居中布局方式。</summary>
public enum WindowSnapKind
{
    LeftHalf = 0,
    RightHalf = 1,
    Center70 = 2,
}

/// <summary>
/// 窗口激活、最小化与恢复。
/// </summary>
public static class WindowActivator
{
    private const int SwShow = 5;
    private const int SwMinimize = 6;
    private const int SwRestore = 9;
    private const int SwShowNormal = 1;
    private const byte VkMenu = 0x12;
    private const uint KeyeventKeyup = 0x0002;
    private const uint WmClose = 0x0010;
    private const int GwlExstyle = -20;
    private const long WsExTopmost = 0x00000008L;
    private const uint SwpNosize = 0x0001;
    private const uint SwpNomove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint MonitorDefaultToNearest = 2;
    private static readonly IntPtr HwndTop = IntPtr.Zero;
    private static readonly IntPtr HwndTopMost = new(-1);
    private static readonly IntPtr HwndNoTopMost = new(-2);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int cbSize;
        public Rect rcMonitor;
        public Rect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetLastActivePopup(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    private static long GetExStyle(IntPtr hwnd)
        => IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, GwlExstyle).ToInt64() : GetWindowLong32(hwnd, GwlExstyle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    /// <summary>窗口是否被最小化。</summary>
    public static bool IsMinimized(IntPtr hwnd) => hwnd != IntPtr.Zero && IsIconic(hwnd);

    /// <summary>
    /// 关掉一个窗口：给它的消息队列投 <c>WM_CLOSE</c>，等价于用户自己点标题栏的 ×。
    /// <para>
    /// 刻意不用 <c>TerminateProcess</c> 那种"直接杀掉"：那样未保存的文档会连带没了，
    /// 后台任务也来不及清理。走 WM_CLOSE 的话，程序自己决定要不要弹「保存吗」，
    /// 一个窗口有多个文档时它也能按自己的逻辑处理。所以这里返回的是"消息投出去了"，
    /// 不代表窗口一定已经没了。
    /// </para>
    /// </summary>
    public static bool Close(IntPtr hwnd) => hwnd != IntPtr.Zero && PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);

    /// <summary>
    /// 把窗口带到前台；最小化的先恢复。
    /// <para>
    /// Windows 有「前台锁定」：非前台进程不能随便抢焦点。更坑的是 <c>SetForegroundWindow</c>
    /// 可能返回 true 却只是闪了一下任务栏按钮，所以这里一律以「前台句柄真的变成它了」为准，
    /// 而不是信返回值。依次尝试：直接设前台 → 补发一次 Alt 键（让系统认为是用户输入，
    /// 任务栏与切换器都在用这招）→ 退回 <c>SwitchToThisWindow</c>（Alt+Tab 走的路）。
    /// </para>
    /// </summary>
    public static bool Activate(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        if (IsIconic(hwnd))
        {
            _ = ShowWindow(hwnd, SwRestore);
        }

        // 若目标窗口当前挂着模态弹窗（如「是否保存」），必须激活它最后活跃的弹窗，否则主窗口本身是禁用态切不上来。
        var target = GetLastActivePopup(hwnd);
        if (target == IntPtr.Zero || !IsWindowVisible(target))
        {
            target = hwnd;
        }
        else if (IsIconic(target))
        {
            _ = ShowWindow(target, SwRestore);
        }

        if (SetForegroundWindow(target) && IsNowForeground(target))
        {
            return true;
        }

        // AttachThreadInput 把当前线程与前台线程/目标线程暂时挂到同一个输入队列，
        // 绕开「Dock 带 WS_EX_NOACTIVATE 不在前台、SetForegroundWindow 被系统拦截」导致窗口只恢复在底下的问题。
        if (TryActivateWithAttachedInput(target))
        {
            return true;
        }

        keybd_event(VkMenu, 0, 0, UIntPtr.Zero);
        keybd_event(VkMenu, 0, KeyeventKeyup, UIntPtr.Zero);

        if (SetForegroundWindow(target) && IsNowForeground(target))
        {
            return true;
        }

        if (TrySwitch(target))
        {
            return true;
        }

        // 兜底：若目标进程权限更高或系统仍拦截焦点，至少通过短促置顶/取消置顶把 Z 序物理抬到普通窗口最前。
        RaiseZOrder(target);
        return IsNowForeground(target);
    }

    private static bool TryActivateWithAttachedInput(IntPtr target)
    {
        var foreground = WindowInterop.GetForeground();
        var currentThread = GetCurrentThreadId();
        var foregroundThread = foreground != IntPtr.Zero ? GetWindowThreadProcessId(foreground, out _) : 0;
        var targetThread = GetWindowThreadProcessId(target, out _);

        var attachedForeground = foregroundThread != 0
            && foregroundThread != currentThread
            && AttachThreadInput(currentThread, foregroundThread, true);
        var attachedTarget = targetThread != 0
            && targetThread != currentThread
            && targetThread != foregroundThread
            && AttachThreadInput(currentThread, targetThread, true);

        try
        {
            _ = BringWindowToTop(target);
            _ = SetWindowPos(target, HwndTop, 0, 0, 0, 0, SwpNomove | SwpNosize | SwpShowWindow);
            _ = SetForegroundWindow(target);
            return IsNowForeground(target);
        }
        finally
        {
            if (attachedTarget)
            {
                _ = AttachThreadInput(currentThread, targetThread, false);
            }

            if (attachedForeground)
            {
                _ = AttachThreadInput(currentThread, foregroundThread, false);
            }
        }
    }

    private static void RaiseZOrder(IntPtr target)
    {
        var alreadyTopmost = (GetExStyle(target) & WsExTopmost) != 0;
        if (!alreadyTopmost)
        {
            _ = SetWindowPos(target, HwndTopMost, 0, 0, 0, 0, SwpNomove | SwpNosize | SwpNoActivate | SwpShowWindow);
            _ = SetWindowPos(target, HwndNoTopMost, 0, 0, 0, 0, SwpNomove | SwpNosize | SwpShowWindow);
        }

        _ = BringWindowToTop(target);
        _ = SetForegroundWindow(target);
    }

    /// <summary>窗口是否已置顶。</summary>
    public static bool IsTopmost(IntPtr hwnd) => hwnd != IntPtr.Zero && (GetExStyle(hwnd) & WsExTopmost) != 0;

    /// <summary>切换窗口置顶状态；返回切换后是否置顶。</summary>
    public static bool ToggleTopmost(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        if (IsIconic(hwnd))
        {
            _ = ShowWindow(hwnd, SwRestore);
        }

        var nextTopmost = !IsTopmost(hwnd);
        _ = SetWindowPos(
            hwnd,
            nextTopmost ? HwndTopMost : HwndNoTopMost,
            0,
            0,
            0,
            0,
            SwpNomove | SwpNosize | SwpShowWindow);
        _ = Activate(hwnd);
        return nextTopmost;
    }

    /// <summary>将窗口贴靠到当前所在屏幕工作区的左半屏、右半屏或居中 72% 区域。</summary>
    public static bool SnapWindow(IntPtr hwnd, WindowSnapKind kind)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        _ = ShowWindow(hwnd, SwShowNormal);
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var info = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
        {
            return false;
        }

        var work = info.rcWork;
        var width = Math.Max(200, work.Right - work.Left);
        var height = Math.Max(200, work.Bottom - work.Top);

        int x, y, w, h;
        switch (kind)
        {
            case WindowSnapKind.LeftHalf:
                x = work.Left;
                y = work.Top;
                w = width / 2;
                h = height;
                break;

            case WindowSnapKind.RightHalf:
                w = width / 2;
                x = work.Right - w;
                y = work.Top;
                h = height;
                break;

            default:
                w = (int)Math.Round(width * 0.72);
                h = (int)Math.Round(height * 0.80);
                x = work.Left + (width - w) / 2;
                y = work.Top + (height - h) / 2;
                break;
        }

        _ = SetWindowPos(hwnd, HwndTop, x, y, w, h, SwpShowWindow);
        _ = Activate(hwnd);
        return true;
    }

    /// <summary>最小化窗口。</summary>
    public static bool Minimize(IntPtr hwnd) => hwnd != IntPtr.Zero && ShowWindow(hwnd, SwMinimize);

    /// <summary>
    /// 任务栏式的点击语义：已经在前台就收起，否则切过去。
    /// </summary>
    /// <param name="hwnd">目标窗口。</param>
    /// <returns>实际执行的动作（activate / minimize / activate-blocked），供日志使用。</returns>
    /// <remarks>
    /// 即使前台切换被系统挡下，也返回 activate-blocked 而不是 nothing ——
    /// 调用方据此判断「这个应用有窗口、我已经处理过了」，绝不该再去起一个新实例。
    /// </remarks>
    public static string ToggleForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return "nothing";
        }

        if (WindowInterop.GetForeground() == hwnd && !IsIconic(hwnd))
        {
            return Minimize(hwnd) ? "minimize" : "nothing";
        }

        return Activate(hwnd) ? "activate" : "activate-blocked";
    }

    private static bool IsNowForeground(IntPtr hwnd) => WindowInterop.GetForeground() == hwnd;

    private static bool TrySwitch(IntPtr hwnd)
    {
        try
        {
            SwitchToThisWindow(hwnd, true);
            return WindowInterop.GetForeground() == hwnd;
        }
        catch (DllNotFoundException)
        {
            // 极老的系统没有这个导出；调用方会看到激活失败，不该因此崩掉。
            return false;
        }
    }
}
