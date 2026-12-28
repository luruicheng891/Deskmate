using DeskMate.Core.Models;

namespace DeskMate.Core.Interfaces;

/// <summary>
/// 应用窗口的查找与切换。Dock 从「只会启动」升级成「会启动也会切回去」靠它，
/// 这也是取代任务栏的核心能力。
/// </summary>
public interface IWindowService
{
    /// <summary>取某个 exe 当前打开的可见窗口，按 Z 序自顶向下。</summary>
    Task<IReadOnlyList<AppWindowInfo>> GetWindowsAsync(string executablePath);

    /// <summary>
    /// 按<b>进程名</b>（不带扩展名）取可见窗口，同样按 Z 序。
    /// 启动之后等那个应用把窗口建出来要用它：那时我们只知道刚起来的进程叫什么，
    /// 不一定拿得到它的完整 exe 路径（shell 接手的情况尤其如此）。
    /// </summary>
    Task<IReadOnlyList<AppWindowInfo>> GetWindowsByProcessNameAsync(string processName);

    /// <summary>
    /// 决定点击图标时该操作哪个窗口：其中某个正在前台就选它（点击语义变成最小化），
    /// 否则选最上面那个。纯函数，便于单测。
    /// </summary>
    AppWindowInfo? PickClickTarget(IReadOnlyList<AppWindowInfo> windows, nint foregroundHandle);

    /// <summary>
    /// 激活窗口；已在前台则最小化。
    /// 返回 true 表示该应用确实有可见窗口且已处理（切换或最小化）；
    /// 返回 false 表示一个可见窗口都没有（没在运行，或缩回了托盘），调用方应当改为启动新实例。
    /// </summary>
    Task<bool> SwitchToAsync(string executablePath);

    /// <summary>
    /// 应用缩在托盘（进程在、可见窗口一个没有）时，把它的主窗口捞回来。
    /// <para>
    /// 只捞「像主窗口」的隐藏窗口（带标题栏、面积够大），系统认的 MainWindowHandle 也会补进来试；
    /// 捞回后立刻验证真的可见了才算成功 —— 捞不回来返回 false，调用方再走启动。
    /// 没有这一步的话，微信 4 这类允许多开的程序，用户每点一次图标就是第二个登录进程。
    /// </para>
    /// </summary>
    Task<bool> RestoreFromTrayAsync(string executablePath);

    /// <summary>
    /// 托盘图标唤回：微信 4 这类程序的主窗口在 Qt 层 hide 掉，从外面 ShowWindow 只会得到一块白框
    /// （<see cref="RestoreFromTrayAsync"/> 捞不回），再启动一次又是第二个登录进程 —— 它允许多开。
    /// 剩下唯一可靠的唤回方式就是用户自己的手势：点托盘图标。这里用 UIA 找到该应用的托盘图标并替用户点它，
    /// 先单击、没等到窗口再双击，等到可见窗口出现（并抬到前台）才算成功。
    /// <para>
    /// <paramref name="displayName"/> 是 Dock 显示名（「微信」）：托盘气泡提示用的常是这种本地化名字，
    /// 而版本信息里的产品名（Weixin）对不上它 —— 这是匹配的关键提示。
    /// </para>
    /// </summary>
    Task<bool> SummonFromTrayAsync(string executablePath, string? displayName);

    /// <summary>
    /// 把该进程名下「标题长得像类名」的可见空白辅助窗收起来（SW_HIDE），<paramref name="exceptHandle"/> 那个不动。
    /// <para>
    /// 微信 4 在登录过渡 / 托盘唤回的流程里会把 WxTrayIconMessageWindow、KxExplorerMessageWindow
    /// 这类空白窗留在桌面上久久不收，用户看到的就是「多出来的白框」；稳态下它们本该是隐藏的。
    /// 标题判定很保守：纯 ASCII、无空格、带 Window/Wnd/Host/Message 字眼的才收，真界面几乎不长这样。
    /// </para>
    /// </summary>
    /// <returns>实际收起的窗口数。</returns>
    Task<int> HideBlankHelperWindowsAsync(string processName, nint exceptHandle);

    /// <summary>
    /// 决定「刚启动的应用」该把哪个窗口抬到前台：标题带 <paramref name="titleHint"/>
    /// （产品名 / 显示名）的优先，其次跳过看着像内部宿主窗的（KxExplorerMessageWindow 这种：
    /// 微信 4 起动时会先冒一个空白的辅助窗，按 Z 序第一个去抬，用户看到的就是一块白板）。
    /// 没得挑就退回 Z 序第一个。纯函数，便于单测。
    /// </summary>
    AppWindowInfo? PickRaiseTarget(IReadOnlyList<AppWindowInfo> windows, string? titleHint);

    /// <summary>直接激活指定窗口，用于预览卡片被点击。</summary>
    bool Activate(AppWindowInfo window);

    /// <summary>
    /// 关掉预览里某一张卡片对应的窗口（等价于用户点它的标题栏 ×，程序仍有机会弹「保存吗」）。
    /// 返回 false 表示这个窗口已经不存在了。
    /// </summary>
    bool Close(AppWindowInfo window);

    /// <summary>
    /// 关掉某个应用当前所有可关的窗口，返回投出关闭消息的窗口数。
    /// 0 表示它现在没有可见窗口（已经关了，或缩在托盘里）—— 调用方要把这句说清楚，
    /// 不能让用户点了「关闭窗口」之后什么都不发生。
    /// </summary>
    Task<int> CloseAllAsync(string executablePath);

    /// <summary>
    /// 强制结束某个应用的所有进程（整棵进程树）。不走 WM_CLOSE，程序没有机会弹「保存吗」，
    /// 未保存的数据直接丢 —— 只该用在「关闭窗口」关不掉或用户明确要杀的场合。
    /// 返回成功结束的进程数。
    /// </summary>
    Task<int> KillAsync(string executablePath);

    /// <summary>切换应用主窗口的置顶状态。</summary>
    Task<bool> ToggleTopmostAsync(string executablePath) => Task.FromResult(false);

    /// <summary>将应用主窗口贴靠到左半屏、右半屏或居中区域。</summary>
    Task<bool> SnapAsync(string executablePath, DeskMate.Interop.WindowSnapKind kind) => Task.FromResult(false);
}
