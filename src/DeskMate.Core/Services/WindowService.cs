using System.Diagnostics;
using DeskMate.Core.Interfaces;
using DeskMate.Core.Models;
using DeskMate.Interop;
using Microsoft.Extensions.Logging;

namespace DeskMate.Core.Services;

/// <summary>
/// 窗口查找与切换。只读地观察系统窗口列表并调用前台切换，
/// 不会结束、修改或注入任何其它进程。
/// </summary>
public sealed class WindowService : IWindowService
{
    private readonly ILogger<WindowService> _logger;

    /// <summary>托盘捞回的窗口至少要有这么大才算「真主界面」；更小的都是助手窗/widget，捞出来只是白框。</summary>
    private const int MinRestorableWidth = 260;

    private const int MinRestorableHeight = 200;

    /// <summary>构造窗口服务。</summary>
    public WindowService(ILogger<WindowService> logger) => _logger = logger;

    /// <summary>常见启动别名到真实进程名的映射（如固定 wt.exe 实际运行 WindowsTerminal.exe）。</summary>
    private static readonly Dictionary<string, string> ProcessNameAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wt"] = "WindowsTerminal",
    };

    /// <summary>解析启动别名对应的真实进程名；无别名时原样返回。</summary>
    public static string ResolveProcessNameAlias(string processName)
        => !string.IsNullOrWhiteSpace(processName) && ProcessNameAliases.TryGetValue(processName, out var alias)
            ? alias
            : processName;

    /// <inheritdoc />
    public async Task<IReadOnlyList<AppWindowInfo>> GetWindowsAsync(string executablePath)
    {
        var name = string.IsNullOrWhiteSpace(executablePath)
            ? string.Empty
            : Path.GetFileNameWithoutExtension(executablePath);
        if (name.Length == 0)
        {
            return [];
        }

        var direct = await Task.Run(() => Collect(name));
        if (direct.Count > 0)
        {
            return direct;
        }

        var alias = ResolveProcessNameAlias(name);
        if (!string.Equals(alias, name, StringComparison.OrdinalIgnoreCase))
        {
            var aliased = await Task.Run(() => Collect(alias));
            if (aliased.Count > 0)
            {
                return aliased;
            }
        }

        // 启动器壳进程兜底（如 Steam -> steamwebhelper.exe）：悬停预览与右键关窗同样要能看到子进程窗口。
        return await GetWindowsOfDescendantsAsync(name);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<AppWindowInfo>> GetWindowsByProcessNameAsync(string processName)
        => Task.Run<IReadOnlyList<AppWindowInfo>>(() => Collect(processName));

    /// <inheritdoc />
    public AppWindowInfo? PickClickTarget(IReadOnlyList<AppWindowInfo> windows, nint foregroundHandle)
    {
        if (windows.Count == 0)
        {
            return null;
        }

        // 前台那个优先：点已在前台的图标，语义应该是「收起来」而不是没反应。
        foreach (var window in windows)
        {
            if (window.Handle == foregroundHandle)
            {
                return window;
            }
        }

        // EnumWindows 本身就是自顶向下的 Z 序，第一个即最上面的窗口。
        return windows[0];
    }

    /// <inheritdoc />
    public async Task<bool> SwitchToAsync(string executablePath)
    {
        var foreground = WindowInterop.GetForeground();
        var name = string.IsNullOrWhiteSpace(executablePath)
            ? string.Empty
            : Path.GetFileNameWithoutExtension(executablePath);
        var windows = await GetWindowsAsync(executablePath);

        if (windows.Count == 0 && !string.IsNullOrWhiteSpace(name))
        {
            // 启动器壳进程兜底 + 微信 4 等无边框/带 Owner 界面兜底：合并到一次后台枚举，
            // 避免多次扫全系统进程表。
            windows = await Task.Run(() => FindSwitchableOrFallbackForProcessTree(name));
        }

        var target = PickClickTarget(windows, foreground);
        if (target is null)
        {
            return false;
        }

        // 已有多个窗口且其中一个正在前台：点 Dock 图标改为切到下一个窗口（循环浏览），
        // 避免点了没法看到第二个窗口，或直接把唯一看到的窗口最小化。
        if (windows.Count >= 2 && target.Value.Handle == foreground)
        {
            var nextIndex = 0;
            for (var i = 0; i < windows.Count; i++)
            {
                if (windows[i].Handle == foreground)
                {
                    nextIndex = (i + 1) % windows.Count;
                    break;
                }
            }

            var next = windows[nextIndex];
            var switched = WindowActivator.Activate(next.Handle);
            _logger.LogDebug(
                "多窗口循环切到 {Title}（{Hwnd}，前={Prev}，后={After}）：{Ok}",
                next.Title, next.Handle, foreground, WindowInterop.GetForeground(), switched);
            return true;
        }

        var action = WindowActivator.ToggleForeground(target.Value.Handle);

        // 系统偶尔会挡住前台切换（SetForegroundWindow 的返回值不可信，实现里已按实际句柄复核）。
        // 但这个应用确实有窗口，所以照样返回「已处理」—— 宁可切换没生效，也绝不能因此多开一个实例。
        _logger.LogDebug(
            "切换到 {Title}（{Hwnd}，前={Prev}，后={After}）：{Action}",
            target.Value.Title, target.Value.Handle, foreground, WindowInterop.GetForeground(), action);

        return true;
    }

    /// <inheritdoc />
    public async Task<bool> ToggleTopmostAsync(string executablePath)
    {
        var target = await ResolveActionTargetAsync(executablePath);
        if (target is null)
        {
            return false;
        }

        return WindowActivator.ToggleTopmost(target.Value.Handle);
    }

    /// <inheritdoc />
    public async Task<bool> SnapAsync(string executablePath, WindowSnapKind kind)
    {
        var target = await ResolveActionTargetAsync(executablePath);
        if (target is null)
        {
            return false;
        }

        return WindowActivator.SnapWindow(target.Value.Handle, kind);
    }

    private async Task<AppWindowInfo?> ResolveActionTargetAsync(string executablePath)
    {
        var foreground = WindowInterop.GetForeground();
        var name = string.IsNullOrWhiteSpace(executablePath)
            ? string.Empty
            : Path.GetFileNameWithoutExtension(executablePath);
        var target = PickClickTarget(await GetWindowsAsync(executablePath), foreground);

        if (target is null && !string.IsNullOrWhiteSpace(name))
        {
            var fallback = await Task.Run(() => FindSwitchableOrFallbackForProcessTree(name));
            target = PickClickTarget(fallback, foreground);
        }

        return target;
    }

    /// <summary>
    /// 取某进程往下两代的可切换窗口。两代：不少启动器中间还隔一层引导进程（启动器 → 引导器 → 主程序）。
    /// 给「壳进程兜底」用 —— 壳自己通常一个窗口都没有。
    /// </summary>
    private Task<IReadOnlyList<AppWindowInfo>> GetWindowsOfDescendantsAsync(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return Task.FromResult<IReadOnlyList<AppWindowInfo>>([]);
        }

        return Task.Run<IReadOnlyList<AppWindowInfo>>(() =>
        {
            var descendants = GetDescendantProcessIds(processName);
            if (descendants.Count == 0)
            {
                return [];
            }

            var windows = WindowDiscovery.GetWindowsOfProcesses(descendants)
                .Select(window => new AppWindowInfo(window.Handle, window.ProcessId, window.Title))
                .ToList();

            if (windows.Count == 0)
            {
                _logger.LogDebug(
                    "{Name} 的子进程 {Count} 个也没有可切换窗口（可能都缩在托盘）", processName, descendants.Count);
            }

            return windows;
        });
    }

    private IReadOnlyList<AppWindowInfo> FindSwitchableOrFallbackForProcessTree(
        string processName, IReadOnlyCollection<uint>? cachedProcessIds = null)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return [];
        }

        var ids = cachedProcessIds is { Count: > 0 }
            ? cachedProcessIds
            : GetProcessAndDescendantIds(processName);
        if (ids.Count == 0)
        {
            return [];
        }

        var windows = WindowDiscovery.GetWindowsOfProcesses(ids);
        if (windows.Count == 0)
        {
            windows = WindowDiscovery.GetFallbackVisibleWindowsOfProcesses(ids);
        }

        return windows
            .Select(window => new AppWindowInfo(window.Handle, window.ProcessId, window.Title))
            .ToList();
    }

    private static List<uint> GetDirectProcessIds(string processName)
    {
        var ids = new List<uint>(4);
        Process[] processes = [];
        try
        {
            processes = Process.GetProcessesByName(processName);
            foreach (var process in processes)
            {
                ids.Add((uint)process.Id);
            }
        }
        catch (Exception)
        {
            // 枚举失败时返回空列表，由上层走兜底路径。
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }

        return ids;
    }

    private List<uint> GetDescendantProcessIds(string processName)
    {
        Process[] roots = [];
        try
        {
            roots = Process.GetProcessesByName(processName);
            if (roots.Length == 0)
            {
                return [];
            }

            var parentByPid = new Dictionary<int, int>();
            Process[] all = [];

            try
            {
                all = Process.GetProcesses();
                foreach (var process in all)
                {
                    if (ProcessTreeInterop.TryGetParentProcessId(process.Id, out var parentId))
                    {
                        parentByPid[process.Id] = parentId;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "枚举进程表失败，跳过壳进程兜底");
                return [];
            }
            finally
            {
                foreach (var process in all)
                {
                    process.Dispose();
                }
            }

            return CollectDescendants(parentByPid, roots.Select(process => process.Id).ToList(), DescendantDepth)
                .Select(id => (uint)id)
                .ToList();
        }
        finally
        {
            foreach (var process in roots)
            {
                process.Dispose();
            }
        }
    }

    private List<uint> GetProcessAndDescendantIds(string processName)
    {
        var combined = new HashSet<uint>(GetDirectProcessIds(processName));
        if (combined.Count == 0)
        {
            return [];
        }

        foreach (var childId in GetDescendantProcessIds(processName))
        {
            combined.Add(childId);
        }

        return combined.ToList();
    }

    /// <summary>壳进程往下收几代：一代覆盖绝大多数启动器，两代照顾中间还有引导器的。</summary>
    private const int DescendantDepth = 2;

    /// <summary>
    /// 按父进程号表往下收 <paramref name="depth"/> 代后代（<b>不含根</b>）。纯函数，便于单测。
    /// 有环的父子关系（理论上不该有，防御一下）会被「后代不重复收」挡住，不会死循环。
    /// </summary>
    public static IReadOnlyList<int> CollectDescendants(
        IReadOnlyDictionary<int, int> parentByPid, IReadOnlyCollection<int> rootIds, int depth)
    {
        var found = new List<int>();
        var frontier = new HashSet<int>(rootIds);

        for (var level = 0; level < depth; level++)
        {
            var next = new List<int>();
            foreach (var (processId, parentId) in parentByPid)
            {
                // 已在 frontier 里的不再收：既防环，也防「子进程被两个根共享」时重复。
                if (frontier.Contains(parentId) && !frontier.Contains(processId))
                {
                    next.Add(processId);
                }
            }

            found.AddRange(next);
            frontier.UnionWith(next);
        }

        return found;
    }

    /// <inheritdoc />
    public async Task<bool> RestoreFromTrayAsync(string executablePath)
    {
        var processName = string.IsNullOrWhiteSpace(executablePath)
            ? string.Empty
            : Path.GetFileNameWithoutExtension(executablePath);
        if (processName.Length == 0
            || string.Equals(processName, "Weixin", StringComparison.OrdinalIgnoreCase))
        {
            // 微信 4 缩在托盘时 Qt 层已隐藏内部控件，从外部强行 ShowWindow 只会捞出空白白框。
            return false;
        }

        // 产品名优先（exe 版本信息里的「微信」之类），进程名兜底 —— 标题里带它的才是真主窗口。
        var preferredTitle = GetProductName(executablePath);
        if (string.IsNullOrWhiteSpace(preferredTitle))
        {
            preferredTitle = processName;
        }

        return await Task.Run(() =>
        {
            Process[] processes = [];

            try
            {
                processes = Process.GetProcessesByName(processName);
                foreach (var process in processes)
                {
                    foreach (var candidate in CollectRestorable(process.Id, process.MainWindowHandle, preferredTitle))
                    {
                        // ShowWindow(SW_RESTORE) 返回的是调用前是否可见，对隐藏窗口必定返回 false，不能据此跳过。
                        _ = WindowInterop.SetWindowRestored(candidate.Handle);

                        // 要在调用之后真正看得见、且尺寸够大才算捞回来。
                        if (!WindowInterop.IsVisible(candidate.Handle))
                        {
                            continue;
                        }

                        // 还要够大才算数：助手窗、widget 捞出来就是一块小白板，跳过它换下一个候选。
                        if (!WindowInterop.TryGetWindowRect(candidate.Handle, out var rect)
                            || rect.Width < MinRestorableWidth || rect.Height < MinRestorableHeight)
                        {
                            _logger.LogDebug(
                                "跳过 {Name} 的小窗 {Title}（{Width}×{Height}）：不像主界面",
                                processName, candidate.Title, rect.Width, rect.Height);
                            continue;
                        }

                        var action = WindowActivator.ToggleForeground(candidate.Handle);
                        _logger.LogDebug(
                            "已把 {Name} 的主窗口从托盘捞回：{Title}（{Action}）", processName, candidate.Title, action);
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                foreach (var process in processes)
                {
                    process.Dispose();
                }
            }
        });
    }

    /// <summary>
    /// 托盘图标唤回的完整流程：
    /// 1. 优先向目标进程的托盘消息窗直接投递唤醒消息（微信 4 的 <c>WxTrayIconMessageWindowClass</c>）；
    /// 2. 不支持或未命中时在后台线程通过 UIA 点托盘图标（先单击再双击），等它的可见窗口出现并抬到前台。
    /// </summary>
    public async Task<bool> SummonFromTrayAsync(string executablePath, string? displayName)
    {
        var processName = string.IsNullOrWhiteSpace(executablePath)
            ? string.Empty
            : Path.GetFileNameWithoutExtension(executablePath);
        if (processName.Length == 0)
        {
            return false;
        }

        var processIds = await Task.Run(() => GetDirectProcessIds(processName));
        if (processIds.Count == 0)
        {
            return false;
        }

        var posted = await Task.Run(() => TraySummon.TryPostTrayActivateToProcess(processIds, out var postDetail)
            ? postDetail
            : null);
        if (posted is not null)
        {
            _logger.LogDebug("托盘唤回 {Name}：{Detail}", processName, posted);

            if (await WaitAndActivateSummonedAsync(processName, displayName, processIds, DirectSummonWaitBudgetMs, retryDirectPost: true))
            {
                return true;
            }
        }

        // 名字候选：Dock 显示名（「微信」）> 产品名（「Weixin」）> 进程名。
        // 顺序即优先级，托盘气泡提示（本地化名字）几乎只有显示名对得上。
        var hintCandidates = new List<string?> { displayName, GetProductName(executablePath), processName };
        if (string.Equals(processName, "Weixin", StringComparison.OrdinalIgnoreCase)
            || string.Equals(processName, "WeChat", StringComparison.OrdinalIgnoreCase))
        {
            hintCandidates.Add("微信");
            hintCandidates.Add("Weixin");
            hintCandidates.Add("WeChat");
        }

        var hints = hintCandidates
            .Where(hint => !string.IsNullOrWhiteSpace(hint))
            .Select(hint => hint!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 手势阶梯：单击是大多数托盘应用的唤回手势；没等到窗口再补一次双击（有些应用只认双击）。
        foreach (var doubleClick in new[] { false, true })
        {
            var clickResult = await Task.Run(() =>
            {
                var ok = TraySummon.TryClickTrayIcon(hints, doubleClick, out var detail);
                return (Ok: ok, Detail: detail);
            });

            if (!clickResult.Ok)
            {
                // 托盘里压根没找到图标：应用没在跑（或图标被系统收起来了），这一步到头了。
                _logger.LogDebug("托盘唤回 {Name} 失败：{Detail}", processName, clickResult.Detail);
                break;
            }

            _logger.LogDebug("托盘唤回 {Name}：{Detail}（{Gesture}）", processName, clickResult.Detail, doubleClick ? "双击" : "单击");

            if (await WaitAndActivateSummonedAsync(processName, displayName, processIds: null, SummonWaitBudgetMs, retryDirectPost: false))
            {
                return true;
            }
        }

        if (posted is not null)
        {
            // 已经确认进程拥有活着的 WxTrayIconMessageWindow 并投出了唤醒消息：
            // 宁可后台再补抬一次，也绝不退回启动新实例导致微信多开。
            _logger.LogDebug("托盘唤回 {Name}：已向托盘消息窗投递唤醒，后台继续等待主窗口出现并阻止多开", processName);
            _ = Task.Run(() => WaitAndActivateSummonedAsync(processName, displayName, processIds: null, SummonWaitBudgetMs, retryDirectPost: false));
            return true;
        }

        _logger.LogDebug("托盘唤回 {Name}：点了图标但 {Ms} ms 内没等到窗口", processName, SummonWaitBudgetMs);
        return false;
    }

    private async Task<bool> WaitAndActivateSummonedAsync(
        string processName,
        string? displayName,
        IReadOnlyCollection<uint>? processIds,
        int waitBudgetMs,
        bool retryDirectPost)
    {
        var start = Environment.TickCount64;
        var deadline = start + waitBudgetMs;
        var retried = false;

        // 进程树只在等窗开始前收一次，轮询期间直接用同一组 PID 调 EnumWindows，避免每 120ms 扫一遍全系统进程表。
        var resolvedProcessIds = await Task.Run<IReadOnlyCollection<uint>>(() =>
        {
            var tree = GetProcessAndDescendantIds(processName);
            if (tree.Count > 0)
            {
                return tree;
            }

            return processIds is { Count: > 0 } ? processIds : Array.Empty<uint>();
        });

        while (Environment.TickCount64 < deadline)
        {
            await Task.Delay(SummonPollIntervalMs);

            var windows = await Task.Run(() => FindSwitchableOrFallbackForProcessTree(processName, resolvedProcessIds));
            if (windows.Count == 0)
            {
                if (retryDirectPost && !retried && processIds is not null && Environment.TickCount64 - start >= DirectRetryDelayMs)
                {
                    retried = true;
                    _ = await Task.Run(() => TraySummon.TryPostTrayActivateToProcess(processIds, out _));
                }

                continue;
            }

            var named = FindMatchingWindow(windows, displayName);
            if (named is not null)
            {
                ActivateSummoned(processName, named.Value.Handle, named.Value.Title);
                await HideBlankHelperWindowsAsync(processName, named.Value.Handle);
                return true;
            }

            // 没等到「叫这个名字的」窗口：只在预算末段接受兜底，给主窗口留出登场时间。
            if (Environment.TickCount64 >= deadline - SummonFallbackGraceMs)
            {
                var target = PickRaiseTarget(windows, displayName) ?? windows[0];
                ActivateSummoned(processName, target.Handle, target.Title);
                await HideBlankHelperWindowsAsync(processName, target.Handle);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 按标题提示查找匹配的窗口。注意 <see cref="AppWindowInfo"/> 是值类型（struct），
    /// 不能用 <c>FirstOrDefault</c> 直接赋给 <see cref="AppWindowInfo"/>? —— 未命中会返回非空默认值。
    /// </summary>
    public static AppWindowInfo? FindMatchingWindow(IReadOnlyList<AppWindowInfo> windows, string? titleHint)
    {
        if (string.IsNullOrWhiteSpace(titleHint))
        {
            return null;
        }

        foreach (var window in windows)
        {
            if (window.Handle != IntPtr.Zero
                && !string.IsNullOrWhiteSpace(window.Title)
                && window.Title.Contains(titleHint, StringComparison.OrdinalIgnoreCase))
            {
                return window;
            }
        }

        return null;
    }

    /// <summary>唤回成功后的抬前台。应用自己多半已经抬了；没有的话补一下（用 Activate 而不是
    /// Toggle —— 语义是「唤回」，不该有「已在前台就收起」的分支）。</summary>
    private void ActivateSummoned(string processName, nint handle, string title)
    {
        if (WindowInterop.GetForeground() != handle && !WindowActivator.Activate(handle))
        {
            _logger.LogDebug("托盘唤回 {Name} 的窗口 {Title} 没抬到前台", processName, title);
        }
    }

    /// <inheritdoc />
    public async Task<int> HideBlankHelperWindowsAsync(string processName, nint exceptHandle)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return 0;
        }

        // 微信 4 在登录过渡 / 托盘唤回这些流程里，会把 WxTrayIconMessageWindow、
        // KxExplorerMessageWindow 这类<b>空白辅助窗</b>留在桌面上久久不收 —— 用户看到的就是
        // 「多出来的白框」（实测：稳态托盘下点图标永远干净，刚登录完的过渡期才泄漏）。
        // WindowDiscovery 已将这些窗口从正常窗口列表排除，这里直接按内部辅助窗列表查并收起。
        var helperWindows = await Task.Run<IReadOnlyList<WindowDiscovery.WindowInfo>>(() =>
        {
            var processIds = GetProcessAndDescendantIds(processName);
            return processIds.Count == 0
                ? Array.Empty<WindowDiscovery.WindowInfo>()
                : WindowDiscovery.GetVisibleInternalWindowsOfProcesses(processIds);
        });

        var hidden = 0;
        foreach (var window in helperWindows)
        {
            if (window.Handle == exceptHandle)
            {
                continue;
            }

            if (WindowInterop.SetWindowShown(window.Handle, shown: false))
            {
                hidden++;
                _logger.LogDebug("已收起 {Name} 泄漏在桌面上的空白辅助窗「{Title}」", processName, window.Title);
            }
        }

        return hidden;
    }

    /// <summary>直接投递托盘唤醒后等窗口出现的最长等待（毫秒）。</summary>
    private const int DirectSummonWaitBudgetMs = 1000;

    /// <summary>直接投递唤醒后若还没出窗，补投一次的间隔（毫秒）。</summary>
    private const int DirectRetryDelayMs = 400;

    /// <summary>点完托盘图标后等窗口出现的最长等待（毫秒）。</summary>
    private const int SummonWaitBudgetMs = 2000;

    /// <summary>等窗口出现时的轮询间隔（毫秒）。</summary>
    private const int SummonPollIntervalMs = 120;

    /// <summary>预算末段才接受「不匹配显示名的兜底窗口」的宽限期（毫秒）。</summary>
    private const int SummonFallbackGraceMs = 700;

    /// <inheritdoc />
    public AppWindowInfo? PickRaiseTarget(IReadOnlyList<AppWindowInfo> windows, string? titleHint)
    {
        if (windows.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(titleHint))
        {
            foreach (var window in windows)
            {
                if (!string.IsNullOrWhiteSpace(window.Title)
                    && window.Title.Contains(titleHint, StringComparison.OrdinalIgnoreCase))
                {
                    return window;
                }
            }
        }

        // 跳过「像内部宿主窗」的：微信 4 起动初期会先冒出一个 KxExplorerMessageWindow，
        // 标题就是英文类名模样；真界面（本地化标题、带空格的句子）不长这样。
        foreach (var window in windows)
        {
            if (!string.IsNullOrWhiteSpace(window.Title) && !LooksLikeInternalWindowTitle(window.Title))
            {
                return window;
            }
        }

        return windows[0];
    }

    /// <summary>
    /// 标题是不是「内部宿主窗」的模样：委托给 <see cref="WindowDiscovery.IsInternalWindowTitle"/>。
    /// </summary>
    private static bool LooksLikeInternalWindowTitle(string title) => WindowDiscovery.IsInternalWindowTitle(title);

    /// <summary>某进程的托盘捞回候选：窗口发现里「像主窗口」的，外加系统认的 MainWindowHandle（只补缺、不插队）。</summary>
    private static List<AppWindowInfo> CollectRestorable(int processId, nint mainWindowHandle, string preferredTitle)
    {
        var windows = WindowDiscovery.GetRestorableWindowsOfProcess((uint)processId).ToList();

        if (mainWindowHandle != IntPtr.Zero
            && !WindowDiscovery.IsInternalHelperWindow(mainWindowHandle)
            && windows.All(window => window.Handle != mainWindowHandle))
        {
            // 系统认的主窗口没进候选（比如那一瞬拿不到标题）也补进来，但只排在队尾：
            // 它的标题/面积都未知，没资格压过发现里排好序的候选。捞回动作自己会验证可见性。
            windows.Add(new WindowDiscovery.WindowInfo(mainWindowHandle, (uint)processId, string.Empty, default));
        }

        // 决胜顺序：标题含产品名/进程名的排最前 —— 真主窗口几乎都这么命名（微信主窗标题就是「微信」）；
        // 其余按面积从大到小。系统认的 MainWindowHandle 不许插队 —— 微信 4 实测它认到
        // 登录助手小窗上，直接捞就是一块白框。
        windows.Sort((a, b) => RankRestorable(b, preferredTitle).CompareTo(RankRestorable(a, preferredTitle)));

        return windows
            .Select(window => new AppWindowInfo(window.Handle, window.ProcessId, window.Title))
            .ToList();
    }

    /// <summary>捞回候选的决胜分：标题命中产品名/进程名优先，其次面积大者优先。</summary>
    private static (int Named, long Area) RankRestorable(WindowDiscovery.WindowInfo window, string preferredTitle)
    {
        var named = !string.IsNullOrWhiteSpace(preferredTitle)
                    && (window.Title ?? string.Empty).Contains(preferredTitle, StringComparison.OrdinalIgnoreCase);
        var area = (long)window.Bounds.Width * window.Bounds.Height;

        return (named ? 1 : 0, area);
    }

    /// <summary>读 exe 版本信息里的产品名（「微信」之类），读不到就返回空串。</summary>
    private static string GetProductName(string executablePath)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath))
            {
                var info = FileVersionInfo.GetVersionInfo(executablePath);
                if (!string.IsNullOrWhiteSpace(info.ProductName))
                {
                    return info.ProductName!;
                }
            }
        }
        catch
        {
            // 版本信息读不到（权限、路径变了）就用进程名兜底，不值得记日志。
        }

        return string.Empty;
    }

    /// <inheritdoc />
    public bool Activate(AppWindowInfo window)
    {
        var before = WindowInterop.GetForeground();
        var minimized = WindowActivator.IsMinimized(window.Handle);
        var ok = WindowActivator.Activate(window.Handle);
        var after = WindowInterop.GetForeground();
        _logger.LogDebug(
            "预览激活 {Title}（{Hwnd}，min={Min}，前={Before}，后={After}）：{Ok}",
            window.Title, window.Handle, minimized, before, after, ok);
        return ok;
    }

    /// <inheritdoc />
    public bool Close(AppWindowInfo window)
    {
        var closed = WindowActivator.Close(window.Handle);

        _logger.LogDebug("关闭窗口 {Title}：{Result}", window.Title, closed ? "已投出 WM_CLOSE" : "窗口已不在");

        return closed;
    }

    /// <inheritdoc />
    public async Task<int> CloseAllAsync(string executablePath)
    {
        var windows = await GetWindowsAsync(executablePath);
        var sent = 0;

        foreach (var window in windows)
        {
            if (WindowActivator.Close(window.Handle))
            {
                sent++;
            }
        }

        _logger.LogDebug("关闭 {Path} 的窗口：{Sent}/{Total}", executablePath, sent, windows.Count);

        return sent;
    }

    /// <inheritdoc />
    public async Task<int> KillAsync(string executablePath)
    {
        var processName = string.IsNullOrWhiteSpace(executablePath)
            ? string.Empty
            : Path.GetFileNameWithoutExtension(executablePath);
        var targetPath = NormalizePath(executablePath);

        return await Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(processName))
            {
                return 0;
            }

            var killed = 0;
            Process[] processes = [];

            try
            {
                processes = Process.GetProcessesByName(processName);
                foreach (var process in processes)
                {
                    // 按名字圈定候选后，能读到 exe 路径的再核一遍路径：Dock 图标对应的必须是这个 exe，
                    // 不能把同名但来自别处的进程（比如用户自己开的另一份拷贝）误杀。
                    // 读不到路径（权限不够）时放弃杀它 —— 反正真要杀也多半杀不动。
                    if (targetPath.Length > 0)
                    {
                        try
                        {
                            var actual = NormalizePath(process.MainModule?.FileName);
                            if (actual.Length > 0 && !string.Equals(actual, targetPath, StringComparison.OrdinalIgnoreCase))
                            {
                                _logger.LogDebug("跳过 {Name}({Pid})：路径不匹配（{Actual}）", processName, process.Id, actual);
                                continue;
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "读 {Name}({Pid}) 的 exe 路径失败，跳过", processName, process.Id);
                            continue;
                        }
                    }

                    try
                    {
                        // 整棵树：很多应用带子进程（渲染进程、更新器），只杀主进程会留下孤儿。
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(3000);
                        killed++;
                        _logger.LogDebug("已结束进程 {Name}({Pid})", processName, process.Id);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "结束进程 {Name}({Pid}) 失败", processName, process.Id);
                    }
                }

                return killed;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "枚举 {Name} 进程失败", processName);
                return killed;
            }
            finally
            {
                foreach (var process in processes)
                {
                    process.Dispose();
                }
            }
        });
    }

    /// <summary>路径归一化：全小写 + 解析成完整路径，读不到就退回原样小写。</summary>
    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path.Trim().ToLowerInvariant();
        }
    }

    /// <summary>
    /// 按进程名找出该进程当前的可切换窗口。<b>参数是不带扩展名的进程名，不是路径</b>
    /// —— .lnk 应已由调用方解析成真实 exe，这里只按名字比。
    /// </summary>
    private IReadOnlyList<AppWindowInfo> Collect(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return [];
        }

        var processIds = new List<uint>(4);
        Process[] processes = [];

        try
        {
            processes = Process.GetProcessesByName(processName);
            foreach (var process in processes)
            {
                processIds.Add((uint)process.Id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "枚举 {Name} 进程失败", processName);
            return [];
        }
        finally
        {
            // Process 实例各持一个内核句柄，不逐个释放会随点击次数累积。
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }

        if (processIds.Count == 0)
        {
            return [];
        }

        var windows = WindowDiscovery.GetWindowsOfProcesses(processIds)
            .Select(window => new AppWindowInfo(window.Handle, window.ProcessId, window.Title))
            .ToList();

        if (windows.Count == 0)
        {
            // 「找不到窗口」是这类问题唯一的现场证据：到底是没这个进程，还是它把自己缩回了托盘。
            // 后者不能从外面 ShowWindow 捞（会得到一个白框），只能交给启动流程。
            _logger.LogDebug("{Name} 有 {Count} 个进程，但没有可见窗口（大概是缩回托盘了）", processName, processIds.Count);
        }

        return windows;
    }
}
