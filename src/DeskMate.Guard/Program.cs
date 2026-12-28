using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DeskMate.Guard;

/// <summary>
/// 任务栏看门狗：DeskMate 退出（包括被任务管理器强杀）后把系统任务栏还原。
/// <para>
/// 单独做成一个 exe 是有意的：同名进程会被任务管理器归到 DeskMate 这个应用里，
/// 「结束任务」会把它一起杀掉；换个进程名 + 经 cmd 的 start 起成孤儿进程，
/// 才能在主进程被整棵树杀掉时活下来收尾。
/// </para>
/// </summary>
internal static class Program
{
    private const string TaskbarClassName = "Shell_TrayWnd";
    private const uint AbmSetState = 0x0000000A;
    private const int DwmwaCloak = 13;
    private const int SwShow = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public Rect rc;
        public IntPtr lParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("shell32.dll")]
    private static extern UIntPtr SHAppBarMessage(uint message, ref AppBarData data);

    private static int Main(string[] args)
    {
        if (args.Length < 2 || args[0] != "--watchdog" || !int.TryParse(args[1], out var parentPid))
        {
            return 2;
        }

        var autoHide = args.Length > 2 && args[2] == "1";

        try
        {
            using var parent = Process.GetProcessById(parentPid);
            parent.WaitForExit();
        }
        catch (ArgumentException)
        {
            // 父进程已经退掉了（看门狗比它晚一步启动）：直接还原。
        }

        return Restore(autoHide) ? 0 : 1;
    }

    /// <summary>去掉区域裁剪、揭开 DWM 隐身、重新显示，并按接管前的值恢复自动隐藏。</summary>
    private static bool Restore(bool autoHide)
    {
        var taskbar = FindWindowW(TaskbarClassName, null);
        if (taskbar == IntPtr.Zero)
        {
            return false;
        }

        SetWindowRgn(taskbar, IntPtr.Zero, true);

        var uncloak = 0;
        DwmSetWindowAttribute(taskbar, DwmwaCloak, ref uncloak, sizeof(int));

        ShowWindow(taskbar, SwShow);

        var data = new AppBarData { cbSize = (uint)Marshal.SizeOf<AppBarData>() };
        data.lParam = autoHide ? 1 : 0;
        SHAppBarMessage(AbmSetState, ref data);

        return true;
    }
}
