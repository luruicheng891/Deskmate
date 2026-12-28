using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace DeskMate.App.Controls;

/// <summary>
/// 让 Dock 上的右键菜单「点外面就关」。
/// <para>
/// Dock 是 <c>WS_EX_NOACTIVATE</c> 窗口：点桌面或别的应用时，DeskMate 进程收不到那次点击，
/// WPF 默认的关闭逻辑完全失效（只剩点 Dock 内部才关）。菜单打开期间装一个低级鼠标钩子，
/// 在按键按下那一刻拿到屏幕坐标，落在菜单矩形之外就把菜单关掉。
/// </para>
/// </summary>
internal static class DockMenuDismisser
{
    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMButtonDown = 0x0207;

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point32
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHookStruct
    {
        public Point32 pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    private static readonly LowLevelMouseProc HookProc = OnMouseEvent;
    private static readonly List<WeakReference<ContextMenu>> Menus = new();
    private static IntPtr _hook;

    /// <summary>菜单打开时登记它，并按需装上钩子。</summary>
    public static void Track(ContextMenu menu)
    {
        menu.Closed -= OnMenuClosed;
        menu.Closed += OnMenuClosed;

        Menus.RemoveAll(reference =>
            !reference.TryGetTarget(out var tracked) || ReferenceEquals(tracked, menu));
        Menus.Add(new WeakReference<ContextMenu>(menu));

        if (_hook == IntPtr.Zero)
        {
            _hook = SetWindowsHookEx(WhMouseLl, HookProc, GetModuleHandle(null), 0);
        }
    }

    private static void OnMenuClosed(object? sender, RoutedEventArgs e)
    {
        Menus.RemoveAll(reference => !reference.TryGetTarget(out var menu) || !menu.IsOpen);
        if (Menus.Count == 0 && _hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }

    private static IntPtr OnMouseEvent(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0
            && (wParam == (IntPtr)WmLButtonDown || wParam == (IntPtr)WmRButtonDown || wParam == (IntPtr)WmMButtonDown))
        {
            var data = Marshal.PtrToStructure<MouseHookStruct>(lParam);
            var point = new Point(data.pt.X, data.pt.Y);
            if (!IsInsideAnyMenu(point))
            {
                // 放到输入队列尾再关：钩子里直接改 WPF 状态容易和这次按键的处理顺序打架。
                var dispatcher = Application.Current?.Dispatcher;
                dispatcher?.BeginInvoke(DispatcherPriority.Input, new Action(CloseAll));
            }
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private static bool IsInsideAnyMenu(Point screenPoint)
    {
        foreach (var reference in Menus)
        {
            if (!reference.TryGetTarget(out var menu) || !menu.IsOpen || !menu.IsVisible)
            {
                continue;
            }

            try
            {
                if (IsPointInElement(menu, screenPoint) || IsInsideOpenSubmenus(menu, screenPoint))
                {
                    return true;
                }
            }
            catch (InvalidOperationException)
            {
                // 菜单在这一瞬间刚好关掉/断开视觉树：当作不在它上面即可。
            }
        }

        return false;
    }

    private static bool IsPointInElement(FrameworkElement element, Point screenPoint)
    {
        if (!element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return false;
        }

        // 两端都走 PointToScreen，统一在物理像素坐标系里比较，避免高 DPI 下右下角热区缩水。
        var topLeft = element.PointToScreen(new Point(0, 0));
        var bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
        var rect = new Rect(topLeft, bottomRight);
        return rect.Contains(screenPoint);
    }

    private static bool IsInsideOpenSubmenus(ItemsControl parent, Point screenPoint)
    {
        foreach (var raw in parent.Items)
        {
            var container = raw as MenuItem ?? parent.ItemContainerGenerator.ContainerFromItem(raw) as MenuItem;
            if (container is null || !container.IsSubmenuOpen)
            {
                continue;
            }

            if (container.Template?.FindName("PART_Popup", container) is Popup { IsOpen: true, Child: FrameworkElement child })
            {
                if (IsPointInElement(child, screenPoint))
                {
                    return true;
                }
            }

            if (IsInsideOpenSubmenus(container, screenPoint))
            {
                return true;
            }
        }

        return false;
    }

    private static void CloseAll()
    {
        foreach (var reference in Menus)
        {
            if (reference.TryGetTarget(out var menu) && menu.IsOpen)
            {
                menu.IsOpen = false;
            }
        }

        Menus.Clear();
    }
}
