using System.Runtime.InteropServices;
using System.Text;

namespace DeskMate.Interop;

/// <summary>
/// 从 Dock 点一个「进程还在、窗口全缩进托盘」的应用时，替它把托盘图标点开。
/// <para>
/// 第一优先直接向目标进程的托盘消息窗投递唤醒消息（微信 4 的 <c>WxTrayIconMessageWindowClass</c>
/// 接收 <c>0x8385</c> / <c>NIN_SELECT</c> 后会直接唤出主窗口，哪怕图标藏在溢出区、被系统隐藏或任务栏被裁/藏也能生效）；
/// 其它托盘应用走 UIA：在任务栏的 UIA 树里按气泡提示文字找到那个按钮，取它的屏幕矩形，
/// 用 SendInput 在矩形中心合成一次鼠标点击。
/// </para>
/// </summary>
public static class TraySummon
{
    /// <summary>任务栏窗口类名：UIA 树的入口。</summary>
    private const string TaskbarClassName = "Shell_TrayWnd";

    /// <summary>Win10 的溢出浮层窗口类名（经典 Toolbar 宿主）。</summary>
    private const string Win10OverflowClassName = "NotifyIconOverflowWindow";

    /// <summary>Win11 的溢出浮层窗口类名（XAML 岛宿主）。</summary>
    private const string Win11OverflowClassName = "TopLevelWindowForOverflowXamlIsland";

    private const string WeChatTrayClassName = "WxTrayIconMessageWindowClass";
    private const string WeChatTrayWindowTitle = "WxTrayIconMessageWindow";
    private const uint WeChatTrayNotifyMessage = 0x8385;
    private const int NinSelectLParam = 0x0400;

    private const int OverflowPollIntervalMs = 80;
    private const int OverflowPollBudgetMs = 800;
    private const int DwmwaCloaked = 14;
    private static readonly IntPtr HwndMessage = new(-3);

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr childAfter, string? className, string? windowName);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    /// <summary>
    /// 直接向微信 4 的托盘消息宿主窗投递唤醒通知，绕开任务栏 UI 与鼠标位移。
    /// 即使微信托盘图标被折叠到溢出区、被用户在系统设置里关闭显示、或原生任务栏被隐藏，都能直接唤起主界面。
    /// </summary>
    public static bool TryPostTrayActivateToProcess(IReadOnlyCollection<uint> processIds, out string detail)
    {
        detail = "未找到进程";
        if (processIds.Count == 0)
        {
            return false;
        }

        var targets = new HashSet<uint>(processIds);
        var matched = new List<(IntPtr Handle, uint ProcessId)>();
        var seen = new HashSet<IntPtr>();

        void Consider(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !seen.Add(hwnd))
            {
                return;
            }

            _ = GetWindowThreadProcessId(hwnd, out var pid);
            if (!targets.Contains(pid))
            {
                return;
            }

            if (IsWeChatTrayMessageWindow(hwnd))
            {
                matched.Add((hwnd, pid));
            }
        }

        EnumWindows((hwnd, _) =>
        {
            Consider(hwnd);
            return true;
        }, IntPtr.Zero);

        var child = IntPtr.Zero;
        while ((child = FindWindowExW(HwndMessage, child, null, null)) != IntPtr.Zero)
        {
            Consider(child);
        }

        if (matched.Count == 0)
        {
            detail = "未找到 WxTrayIconMessageWindow";
            return false;
        }

        var posted = 0;
        foreach (var (hwnd, pid) in matched)
        {
            _ = AllowSetForegroundWindow(pid);
            if (PostMessageW(hwnd, WeChatTrayNotifyMessage, IntPtr.Zero, new IntPtr(NinSelectLParam)))
            {
                posted++;
            }
        }

        detail = posted > 0
            ? $"已向 WxTrayIconMessageWindow 投递托盘唤醒（{posted}/{matched.Count}）"
            : "PostMessage 投递 WxTrayIconMessageWindow 失败";
        return posted > 0;
    }

    private static bool IsWeChatTrayMessageWindow(IntPtr hwnd)
    {
        var classBuffer = new StringBuilder(128);
        if (GetClassNameW(hwnd, classBuffer, classBuffer.Capacity) > 0
            && string.Equals(classBuffer.ToString(), WeChatTrayClassName, StringComparison.Ordinal))
        {
            return true;
        }

        var titleBuffer = new StringBuilder(128);
        return GetWindowTextW(hwnd, titleBuffer, titleBuffer.Capacity) > 0
               && string.Equals(titleBuffer.ToString(), WeChatTrayWindowTitle, StringComparison.Ordinal);
    }

    /// <summary>
    /// 托盘气泡提示是不是这个应用的。提示与应用各有几种名字（微信的提示是「微信」、
    /// 版本信息里的产品名却是 Weixin），所以两边都拿来比：互相包含任一方向即命中。
    /// 纯函数，单测钉行为。
    /// </summary>
    /// <param name="tooltip">托盘按钮的 Name（就是气泡提示文字）。</param>
    /// <param name="hints">应用的各种候选名：Dock 显示名、产品名、文件描述、进程名。</param>
    public static bool MatchesTooltip(string? tooltip, IEnumerable<string?> hints)
    {
        var text = (tooltip ?? string.Empty).Trim();
        if (text.Length < 2)
        {
            // 太短的提示（空、单字）对不上任何有意义的名字，也防「网」被「网络」包含这种误报。
            return false;
        }

        foreach (var raw in hints)
        {
            var hint = (raw ?? string.Empty).Trim();
            if (hint.Length < 2)
            {
                continue;
            }

            if (text.Contains(hint, StringComparison.OrdinalIgnoreCase)
                || hint.Contains(text, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 在托盘里找到该应用的图标并点它。
    /// </summary>
    /// <param name="hints">应用名候选（Dock 显示名、产品名、文件描述、进程名）。</param>
    /// <param name="doubleClick">合成双击而不是单击（不同应用的唤回手势不同，调用方先单击验证、不行再双击）。</param>
    /// <param name="detail">给日志的一句话：为什么没点上（没图标 / UIA 不可用 / 点了溢出箭头等）。</param>
    /// <returns>确实找到图标并投出了点击。</returns>
    public static bool TryClickTrayIcon(IReadOnlyList<string> hints, bool doubleClick, out string detail)
    {
        detail = "未知结果";

        var automation = UIAutomationInterop.TryCreateAutomation();
        if (automation is null)
        {
            detail = "UIAutomation 不可用";
            return false;
        }

        var taskbar = WindowInterop.FindWindow(TaskbarClassName);
        if (taskbar == IntPtr.Zero)
        {
            detail = "找不到任务栏窗口";
            return false;
        }

        if (automation.ElementFromHandle(taskbar, out var taskbarElement) != 0 || taskbarElement is null)
        {
            detail = "任务栏进不了 UIA 树";
            return false;
        }

        var buttons = TrayButtons(automation, taskbarElement);
        var scanned = 0;
        IUIAutomationElement? chevron = null;

        foreach (var button in buttons)
        {
            // 只要托盘区里的按钮：Win11 把任务栏按钮与托盘按钮都暴露在任务栏的 UIA 树里，
            // 类名是分界线 —— 任务栏应用按钮是 Taskbar.TaskListButtonAutomationPeer（点了它=任务栏语义，
            // 没窗口的应用会再开一个实例，正是要修的毛病），托盘按钮是 SystemTray.*。
            if (!IsTrayAreaButton(button))
            {
                continue;
            }

            var name = ElementName(button);
            scanned++;

            if (MatchesTooltip(name, hints))
            {
                if (TryClickElement(button, doubleClick))
                {
                    detail = $"点了主托盘里的「{name}」";
                    return true;
                }
            }

            if (chevron is null && LooksLikeOverflowChevron(name))
            {
                chevron = button; // 先记住：主托盘找不到目标时才去点它
            }
        }

        // 主托盘没有 → 展开溢出箭头，在浮层里轮询查找。
        if (chevron is not null)
        {
            var openedViaInvoke = TryInvokeElement(chevron);
            if (openedViaInvoke || TryClickElement(chevron, doubleClick: false))
            {
                var elapsed = 0;
                while (elapsed <= OverflowPollBudgetMs)
                {
                    Thread.Sleep(OverflowPollIntervalMs);
                    elapsed += OverflowPollIntervalMs;

                    if (TryClickInOverflow(automation, hints, doubleClick, out var overflowName))
                    {
                        detail = $"点了溢出区里的「{overflowName}」";
                        return true;
                    }
                }

                if (openedViaInvoke && IsWin11OverflowVisible())
                {
                    _ = TryInvokeElement(chevron);
                }

                detail = $"溢出浮层里也没找到（已扫主托盘 {scanned} 个托盘按钮）";
                return false;
            }
        }

        detail = $"托盘里没找到该应用的图标（扫了 {scanned} 个托盘按钮）";
        return false;
    }

    /// <summary>
    /// 按钮是否属于托盘区（而非任务栏的应用按钮）。Win11 判据是类名前缀 <c>SystemTray.</c>；
    /// Win10 的托盘按钮没有这套类名 —— 查不到就当不在，调用方走启动兜底，不会误点任务栏按钮。
    /// </summary>
    private static bool IsTrayAreaButton(IUIAutomationElement button)
    {
        if (button.CurrentClassName(out var bstr) != 0)
        {
            return false;
        }

        try
        {
            var className = UIAutomationInterop.ReadString(bstr);
            return className.StartsWith("SystemTray.", StringComparison.Ordinal);
        }
        finally
        {
            UIAutomationInterop.FreeString(bstr);
        }
    }

    /// <summary>溢出浮层里找图标。Win10 / Win11 的浮层窗口类名各试一遍。</summary>
    private static bool TryClickInOverflow(IUIAutomation automation, IReadOnlyList<string> hints, bool doubleClick, out string matched)
    {
        foreach (var className in new[] { Win11OverflowClassName, Win10OverflowClassName })
        {
            var flyout = WindowInterop.FindWindow(className);
            if (flyout == IntPtr.Zero || !WindowInterop.IsVisible(flyout))
            {
                continue;
            }

            if (automation.ElementFromHandle(flyout, out var flyoutElement) != 0 || flyoutElement is null)
            {
                continue;
            }

            foreach (var button in TrayButtons(automation, flyoutElement))
            {
                var name = ElementName(button);
                if (MatchesTooltip(name, hints) && TryClickElement(button, doubleClick))
                {
                    matched = name;
                    return true;
                }
            }
        }

        matched = string.Empty;
        return false;
    }

    /// <summary>某窗口下所有 UIA 按钮（ControlType == Button）。托盘图标、时钟、输入法指示都在其中。</summary>
    private static List<IUIAutomationElement> TrayButtons(IUIAutomation automation, IUIAutomationElement parent)
    {
        var buttons = new List<IUIAutomationElement>();
        if (automation.CreatePropertyCondition(
                UIAutomationInterop.ControlTypePropertyId, UIAutomationInterop.ButtonControlTypeId, out var condition) != 0
            || condition is null)
        {
            return buttons;
        }

        if (parent.FindAll(UIAutomationInterop.TreeScopeDescendants, condition, out var found) != 0 || found is null)
        {
            return buttons;
        }

        if (found.Length(out var count) != 0)
        {
            return buttons;
        }

        for (var index = 0; index < count; index++)
        {
            if (found.GetElement(index, out var element) == 0 && element is not null)
            {
                buttons.Add(element);
            }
        }

        return buttons;
    }

    /// <summary>按钮的 Name（托盘上是气泡提示文字）。BSTR 现场释放。</summary>
    private static string ElementName(IUIAutomationElement element)
    {
        if (element.CurrentName(out var bstr) != 0)
        {
            return string.Empty;
        }

        try
        {
            return UIAutomationInterop.ReadString(bstr);
        }
        finally
        {
            UIAutomationInterop.FreeString(bstr);
        }
    }

    /// <summary>是不是溢出区箭头（^）。中文系统叫「显示隐藏的图标」，英文「Show Hidden Icons」。</summary>
    private static bool LooksLikeOverflowChevron(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var hasHide = name.Contains("隐藏", StringComparison.Ordinal)
                      || name.Contains("Hidden", StringComparison.OrdinalIgnoreCase);
        var hasIcon = name.Contains("图标", StringComparison.Ordinal)
                      || name.Contains("Icon", StringComparison.OrdinalIgnoreCase) || name.Contains("icon", StringComparison.Ordinal);
        return hasHide && hasIcon;
    }

    private static bool TryInvokeElement(IUIAutomationElement element)
    {
        if (element.GetCurrentPattern(UIAutomationInterop.InvokePatternId, out var patternPtr) != 0
            || patternPtr == IntPtr.Zero)
        {
            return false;
        }

        object? comObject = null;
        try
        {
            comObject = Marshal.GetObjectForIUnknown(patternPtr);
            if (comObject is IUIAutomationInvokePattern invokePattern)
            {
                return invokePattern.Invoke() == 0;
            }

            return false;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (comObject is not null && Marshal.IsComObject(comObject))
            {
                _ = Marshal.FinalReleaseComObject(comObject);
            }

            Marshal.Release(patternPtr);
        }
    }

    private static bool IsWin11OverflowVisible()
    {
        var flyout = WindowInterop.FindWindow(Win11OverflowClassName);
        if (flyout == IntPtr.Zero || !WindowInterop.IsVisible(flyout))
        {
            return false;
        }

        return DwmGetWindowAttribute(flyout, DwmwaCloaked, out var cloaked, sizeof(int)) != 0 || cloaked == 0;
    }

    /// <summary>
    /// 点一个 UIA 元素的中心：取屏幕矩形，光标移过去，合成鼠标左键（可选双击），
    /// 略微留出消息处理窗口再把光标挪回原处，避免 XAML 岛因光标瞬间移走取消点击。
    /// </summary>
    private static bool TryClickElement(IUIAutomationElement element, bool doubleClick)
    {
        if (element.CurrentBoundingRectangle(out var rect) != 0)
        {
            return false;
        }

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return false; // 折叠/不可见的按钮给的是空矩形
        }

        var x = rect.Left + width / 2;
        var y = rect.Top + height / 2;

        WindowInterop.TryGetCursorPhysicalPosition(out var restore);
        var clicked = ClickAt(x, y, doubleClick);
        if (restore.X != 0 || restore.Y != 0)
        {
            Thread.Sleep(25);
            _ = SetCursorPos(restore.X, restore.Y);
        }

        return clicked;
    }

    // —— SendInput 合成点击 ——

    private const uint MouseEventfMove = 0x0001;
    private const uint MouseEventfLeftDown = 0x0002;
    private const uint MouseEventfLeftUp = 0x0004;
    private const uint MouseEventfAbsolute = 0x8000;

    private const int InputMouse = 0;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint DwFlags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct Input
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(8)] public MouseInput Mi;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint inputCount, Input[] inputs, int inputSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    /// <summary>
    /// 在屏幕坐标（物理像素）处合成一次左键点击。
    /// SendInput 的绝对坐标要按<b>整个虚拟屏幕</b>归一化到 0..65535，多显示器下不能直接除主屏宽。
    /// </summary>
    private static bool ClickAt(int x, int y, bool doubleClick)
    {
        var virtualLeft = GetSystemMetrics(SmXVirtualScreen);
        var virtualTop = GetSystemMetrics(SmYVirtualScreen);
        var virtualWidth = GetSystemMetrics(SmCxVirtualScreen);
        var virtualHeight = GetSystemMetrics(SmCyVirtualScreen);
        if (virtualWidth <= 0 || virtualHeight <= 0)
        {
            return false;
        }

        var normalizedX = Math.Clamp((x - virtualLeft) * 65536 / virtualWidth, 0, 65535);
        var normalizedY = Math.Clamp((y - virtualTop) * 65536 / virtualHeight, 0, 65535);

        // 双击的第二击要落在双击时间窗内，这里给它 60ms 的间隔，两击之间光标原地不动。
        if (!SendClick(normalizedX, normalizedY))
        {
            return false;
        }

        if (doubleClick)
        {
            Thread.Sleep(60);
            return SendClick(normalizedX, normalizedY);
        }

        return true;
    }

    /// <summary>一次完整按压：绝对定位按下 → 停顿 15ms → 抬起。</summary>
    private static bool SendClick(int normalizedX, int normalizedY)
    {
        var down = new Input[2];
        down[0].Type = InputMouse;
        down[0].Mi.DwFlags = MouseEventfMove | MouseEventfAbsolute;
        down[0].Mi.Dx = normalizedX;
        down[0].Mi.Dy = normalizedY;

        down[1].Type = InputMouse;
        down[1].Mi.DwFlags = MouseEventfLeftDown;

        var size = Marshal.SizeOf<Input>();
        if (SendInput((uint)down.Length, down, size) != down.Length)
        {
            return false;
        }

        Thread.Sleep(15);

        var up = new Input[1];
        up[0].Type = InputMouse;
        up[0].Mi.DwFlags = MouseEventfLeftUp;
        return SendInput((uint)up.Length, up, size) == up.Length;
    }
}
