using DeskMate.App.ViewModels;
using DeskMate.App.Views;
using DeskMate.Core.Interfaces;
using DeskMate.Core.Services;
using DeskMate.Interop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DeskMate.App.Services;

/// <summary>
/// 窗口协调器。DeskMate 的窗口全部是单例，由这里统一呼出与收起，
/// 并把「用户手动开关」与「全屏应用让路」两个独立状态合成 Dock 的最终可见性。
/// </summary>
public sealed class AppShell
{
    private readonly IServiceProvider _services;
    private readonly IConfigService _config;
    private readonly IHotkeyService _hotkeys;
    private readonly FullscreenService _fullscreen;
    private readonly ThemeService _theme;
    private readonly ToastService _toast;
    private readonly ILogger<AppShell> _logger;
    private bool _userWantsDock = true;
    private bool _dockWired;
    private bool _noticesWired;
    private bool _mediaWidgetWired;
    private bool _sysMonitorWired;
    private string _hotkeySignature = string.Empty;

    /// <summary>屏幕底边那条任务栏空白带的右键接收层；只有自建任务栏生效时才显示。</summary>
    private TaskbarBandWindow? _taskbarBand;

    /// <summary>构造协调器。</summary>
    public AppShell(
        IServiceProvider services,
        IConfigService config,
        IHotkeyService hotkeys,
        FullscreenService fullscreen,
        ThemeService theme,
        ToastService toast,
        ILogger<AppShell> logger)
    {
        _services = services;
        _config = config;
        _hotkeys = hotkeys;
        _fullscreen = fullscreen;
        _theme = theme;
        _toast = toast;
        _logger = logger;
    }

    /// <summary>Dock 是否被用户允许显示，托盘菜单文案依赖它。</summary>
    public event EventHandler? DockStateChanged;

    /// <summary>Dock 当前是否处于「用户允许显示」状态，托盘菜单勾选用。</summary>
    public bool IsDockEnabledByUser => _userWantsDock;

    /// <summary>在托盘窗口就绪（有消息泵）之后调用。</summary>
    public void Initialize()
    {
        _fullscreen.FullscreenChanged += OnFullscreenChanged;
        _fullscreen.StartWatching();
        _config.ConfigChanged += OnConfigChanged;
        _theme.ApplyCurrent();
        MarkStartup("全屏检测已起");

        // 上一次异常退出（崩溃、被杀进程）可能把原生任务栏留在两种残局里：
        // SW_HIDE（整条看不见）或区域裁剪（中间被裁掉）。这次启动一律兜底还原：
        // 先显示回来、再把窗口区域复位成完整矩形。
        // 「保留托盘」开着的话，裁剪轮询紧接着会重新裁，中间这一下无感。
        var orphanTaskbar = WindowInterop.FindWindow("Shell_TrayWnd");
        if (orphanTaskbar != IntPtr.Zero)
        {
            var restored = false;

            if (!WindowInterop.IsVisible(orphanTaskbar))
            {
                _ = WindowInterop.SetWindowShown(orphanTaskbar, true);
                restored = true;
            }

            if (WindowInterop.HasPartialRegion(orphanTaskbar))
            {
                _ = WindowInterop.SetWindowRegion(orphanTaskbar, IntPtr.Zero);
                restored = true;
            }

            if (restored)
            {
                _logger.LogWarning("系统任务栏还留着上次退出时的隐藏/裁剪状态，这次启动已兜底还原");
            }
        }

        WireNotices();
        MarkStartup("通知已接线");
        ShowDock();
        MarkStartup("Dock 已显示");
        SyncHotkeys();
        _logger.LogInformation("AppShell 初始化完成");

        // 启动台首开要先扫应用再逐个取图标，等用户按下快捷键才做就必然看到一排空格子。
        // 推到后台预热：扫描与取图都排在 STA 线程上，不占 UI 线程，也不拖 Dock 的启动。
        _ = WarmLauncherAsync();

        // 面板首开那一次「建卡片 + 铺容器 + 首帧布局」（实测 200~300ms）正好压在开场动画中间，
        // 动画会被整段吞掉，看着就是「啪」地出现。列表与布局都提到空闲里先做掉；
        // 数目录里的文件是磁盘活，仍留到人真的打开面板时再开始。
        WhenIdle(() =>
        {
            _services.GetRequiredService<FolderManagerViewModel>().PreWarm();
            _services.GetRequiredService<FolderManagerWindow>().PreWarmLayout();
        });
    }

    /// <summary>UI 线程彻底空闲时做一件不紧急的事（预热一类）。</summary>
    private void WhenIdle(Action work)
        => System.Windows.Application.Current?.Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle, work);

    /// <summary>启动阶段计时（Debug 级）：分清「等在哪一段」，不要靠感觉猜。</summary>
    private static void MarkStartup(string phase)
        => Serilog.Log.Debug("启动阶段 {Phase}：进程起 {Age:F0} ms",
            phase,
            (DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds);

    /// <summary>
    /// 把各视图模型的 <c>UserNotice</c> 统一接到非模态浮层。
    /// <para>
    /// 以前是五个窗口各自把同一个事件接到 <c>MessageBox.Show</c>：一个常驻桌面工具每做一步都要
    /// 用户点一次确定，而且 Dock 是不抢焦点的置顶窗口，模态框落在别的程序后面，观感就是「点了没反应」。
    /// 集中在协调器里还有一个好处：加新窗口不用记得再挂一次处理器。
    /// </para>
    /// </summary>
    private void WireNotices()
    {
        if (_noticesWired)
        {
            return;
        }

        _noticesWired = true;

        _services.GetRequiredService<DockViewModel>().UserNotice += OnNotice;
        _services.GetRequiredService<LauncherViewModel>().UserNotice += OnNotice;
        _services.GetRequiredService<FolderManagerViewModel>().UserNotice += OnNotice;
        _services.GetRequiredService<SearchViewModel>().UserNotice += OnNotice;
        _services.GetRequiredService<SettingsViewModel>().UserNotice += OnNotice;
        _services.GetRequiredService<TrayViewModel>().UserNotice += OnNotice;

        // 搜索框零结果时的「重新扫描应用」必须走启动台那条路：只刷新搜索自己的缓存，
        // 启动台还拿着旧列表，用户换个入口又找不到，等于没修好。
        _services.GetRequiredService<SearchViewModel>().RescanRequested += (_, _) => _ = RescanAppsAsync();
    }

    private void OnNotice(object? sender, NoticeEventArgs args)
        => _toast.Show(args.Message, args.Kind, args.ActionLabel, args.Action);

    /// <summary>后台把启动台的应用列表与图标先备好，首开直接是满的。</summary>
    private async Task WarmLauncherAsync()
    {
        try
        {
            await _services.GetRequiredService<LauncherViewModel>().LoadAsync();

            // 磁贴就位后连布局一起预热：首开那 220ms 的测量与排列不该落在用户按下的那一刻。
            WhenIdle(() => _services.GetRequiredService<LauncherWindow>().PreWarmLayout());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "启动台预热失败，首开时再加载");
        }
    }

    /// <summary>Alt+Space 呼出 / 收起全局搜索。</summary>
    public void ToggleSearch() => _services.GetRequiredService<SearchWindow>().Toggle();

    /// <summary>托盘「显示/隐藏 Dock」。</summary>
    public void ToggleDock()
    {
        _userWantsDock = !_userWantsDock;
        ApplyDockState();
        DockStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>呼出启动台（单例窗口，第二次打开只是重新显示，所以能秒开）。</summary>
    public void ShowLauncher() => _services.GetRequiredService<LauncherWindow>().ShowLauncher();

    /// <summary>打开文件夹管理面板。</summary>
    public void ShowFolderManager() => _services.GetRequiredService<FolderManagerWindow>().ShowManager();

    /// <summary>快捷键用：开着且在前台就收回去，开着但在后面就提到前面，没开就呼出。</summary>
    public void ToggleLauncher()
    {
        var launcher = _services.GetRequiredService<LauncherWindow>();

        if (!launcher.IsVisible)
        {
            launcher.ShowLauncher();
            return;
        }

        if (launcher.IsActive)
        {
            launcher.HideLauncher();
            return;
        }

        launcher.Activate();
    }

    /// <summary>文件夹面板的同一套切换语义。</summary>
    public void ToggleFolderManager()
    {
        var manager = _services.GetRequiredService<FolderManagerWindow>();

        if (!manager.IsVisible)
        {
            manager.ShowManager();
            return;
        }

        if (manager.IsActive)
        {
            manager.Close();
            return;
        }

        manager.Activate();
    }

    /// <summary>打开设置窗口。</summary>
    public void ShowSettings() => _services.GetRequiredService<SettingsWindow>().ShowSettings();

    /// <summary>重新扫描应用列表，让启动台与全局搜索跟上刚装/刚卸的软件。</summary>
    public Task RescanAppsAsync() => _services.GetRequiredService<LauncherViewModel>().RefreshAsync(report: true);

    /// <summary>
    /// 欢迎窗：三条上手提示 + 「把桌面上的文件夹加入管理」。
    /// </summary>
    /// <param name="auto">true 表示首次启动自动弹，弹过一次就把 DesktopScanPrompted 记下来，不再 nag。</param>
    public async Task ShowWelcomeAsync(bool auto)
    {
        if (auto && _config.Current.DesktopScanPrompted)
        {
            return;
        }

        var folders = _services.GetRequiredService<IFolderService>();
        var desktopFolders = await folders.ScanDesktopFoldersAsync();

        // 已经管着的不再重复列出来，不然第二次打开还是那批「加入管理」。
        var known = new HashSet<string>(
            folders.GetAll().Select(item => item.RealPath),
            StringComparer.OrdinalIgnoreCase);
        var fresh = desktopFolders.Where(path => !known.Contains(path)).ToList();

        if (auto)
        {
            _config.Current.DesktopScanPrompted = true;
            await _config.SaveAsync();
        }

        var window = new Views.WelcomeWindow(fresh);
        if (window.ShowDialog() != true || window.FoldersToImport.Count == 0)
        {
            return;
        }

        await _services.GetRequiredService<FolderManagerViewModel>().AddPathsAsync(window.FoldersToImport);
        _logger.LogInformation("已从桌面导入 {Count} 个文件夹引用", window.FoldersToImport.Count);
    }

    /// <summary>显示 Dock 窗口并应用当前可见性状态。</summary>
    public void ShowDock()
    {
        var dock = _services.GetRequiredService<DockWindow>();

        // Dock 上的按钮只发出「要打开什么」的意图，具体呼出由协调器负责，避免 Dock 反向依赖其它窗口。
        if (!_dockWired)
        {
            var stickyNotes = _services.GetRequiredService<StickyNoteManager>();
            stickyNotes.OpenSettingsRequested = ShowSettings;
            stickyNotes.StateChanged += (_, _) => dock.UpdateStickyNoteIndicator(
                stickyNotes.VisibleCount,
                stickyNotes.TotalCount,
                stickyNotes.HasHiddenNotes);

            dock.LauncherRequested += (_, _) => ShowLauncher();
            dock.FolderManagerRequested += (_, _) => ShowFolderManager();
            dock.StickyNoteRequested += (_, _) => _ = stickyNotes.HandleDockClickAsync();
            dock.StickyNoteNewRequested += (_, _) => _ = stickyNotes.CreateNewNoteAsync();
            dock.StickyNoteShowAllRequested += (_, _) => _ = stickyNotes.ShowAllAsync(activate: true);
            dock.StickyNoteHideAllRequested += (_, _) => _ = stickyNotes.HideAllAsync();
            dock.SettingsRequested += (_, _) => ShowSettings();

            stickyNotes.Initialize();
            dock.UpdateStickyNoteIndicator(
                stickyNotes.VisibleCount,
                stickyNotes.TotalCount,
                stickyNotes.HasHiddenNotes);

            _dockWired = true;
        }

        if (!dock.IsVisible)
        {
            dock.Show();
        }

        ApplyDockState();
    }

    /// <summary>退出前收起所有窗口并解绑事件。</summary>
    public void Shutdown()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var steps = new List<string>();
        void Step(string name) => steps.Add($"{name} {watch.Elapsed.TotalMilliseconds:F0}ms");

        _fullscreen.FullscreenChanged -= OnFullscreenChanged;
        _config.ConfigChanged -= OnConfigChanged;
        _fullscreen.Dispose();
        Step("全屏检测");
        _hotkeys.Unregister();
        Step("快捷键");

        // 只收「已经建出来的」窗口。窗口都是容器里的懒单例，用 GetService 取没打开过的那几个
        // （启动台、文件夹管理、设置、搜索）会在退出时现场构造一遍 —— 解析整份 XAML、套样式、
        // 建视图模型，然后立刻关掉，白白拖慢退出。没建出来的窗口也就没有东西可关。
        if (Existing<DockWindow>() is { } dock)
        {
            dock.CloseFromShell();
            Step("Dock");
        }

        if (Existing<MediaWidgetWindow>() is { } mediaWidget)
        {
            mediaWidget.CloseFromShell();
            Step("音乐小组件");
        }

        if (Existing<SystemMonitorWindow>() is { } sysMonitor)
        {
            sysMonitor.CloseFromShell();
            Step("系统监控");
        }

        _services.GetService<StickyNoteManager>()?.CloseAllFromShell();
        Step("桌面便签");

        if (Existing<TaskbarCoverWindow>() is { } cover)
        {
            cover.CloseFromShell();
            Step("遮罩");
        }

        // 自建任务栏必须在退出前把原生任务栏彻底请回来，注销 AppBar 次之。
        // 恢复链任何一步炸了都不能带崩收尾 —— 否则连「退出收尾」日志都打不出来，
        // 而且剩下的窗口一个都关不掉。
        if (Existing<TaskbarBarWindow>() is { } bar)
        {
            try
            {
                bar.Disable();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "自建任务栏退出恢复失败（任务栏可能残留隐藏状态，下次启动会兜底还原）");
            }

            bar.Close();
            Step("自建任务栏");
        }

        if (_taskbarBand is not null)
        {
            _taskbarBand.CloseFromShell();
            _taskbarBand = null;
            Step("底边带");
        }

        // 平时点 X 只是隐藏，退出时必须真关，否则隐藏窗口还占着资源。
        if (Existing<FolderManagerWindow>() is { } folders)
        {
            folders.CloseFromShell();
            Step("文件夹管理");
        }

        if (Existing<SettingsWindow>() is { } settings)
        {
            settings.CloseFromShell();
            Step("设置");
        }

        if (Existing<LauncherWindow>() is { } launcher)
        {
            launcher.Close();
            Step("启动台");
        }

        if (Existing<SearchWindow>() is { } search)
        {
            search.Close();
            Step("搜索");
        }

        // 累计毫秒，相邻两项相减是该步耗时；没出现的窗口说明本次运行里根本没建过。
        _logger.LogInformation("退出收尾 {Total:F0} ms（{Steps}）", watch.Elapsed.TotalMilliseconds, string.Join("，", steps));
    }

    /// <summary>WPF 已经构造出来的某类窗口；没构造过返回 null（不会触发容器去建）。</summary>
    private static T? Existing<T>() where T : System.Windows.Window
        => System.Windows.Application.Current?.Windows.OfType<T>().FirstOrDefault();

    private void OnFullscreenChanged(object? sender, bool isFullscreen)
    {
        // 全屏让路只做「隐藏」，恢复时仍要尊重用户自己的开关，所以在这里重算而不是直接 Show。
        _logger.LogDebug("全屏状态变化：{Fullscreen}", isFullscreen);
        ApplyDockState();
    }

    private void OnConfigChanged(object? sender, EventArgs e)
    {
        _theme.ApplyCurrent();
        Existing<MediaWidgetWindow>()?.RefreshThemeFallback();
        Existing<SystemMonitorWindow>()?.RefreshThemeFallback();

        // 设置页改了任何一组快捷键都要重新注册，否则新按键组合不生效。
        SyncHotkeys();

        // 遮罩与自建任务栏的开关都只在这里生效：可见性统一走 ApplyDockState（含互斥与全屏让路）。
        ApplyDockState();
    }

    /// <summary>
    /// 按配置同步三个入口的全局快捷键（搜索 / 启动台 / 文件夹面板）。
    /// <para>
    /// 配置每次改动都会广播（拖滑条时也广播），而注销再注册之间有一个按键可能落空的窗口，
    /// 所以先比签名，只有快捷键这一组真的变了才重注册。
    /// </para>
    /// </summary>
    private void SyncHotkeys()
    {
        var bindings = HotkeyBindings().ToList();
        var signature = string.Join('|', bindings.Select(binding => binding.Text));
        if (signature == _hotkeySignature)
        {
            return;
        }

        _hotkeySignature = signature;
        RegisterHotkeys(bindings);
    }

    /// <summary>每个入口一组：显示名、组合键文本（空 = 不绑定）、命中动作。</summary>
    private IEnumerable<(string Name, string Text, Action Action)> HotkeyBindings()
    {
        var current = _config.Current;

        yield return ("搜索", current.Hotkey, ToggleSearch);
        yield return ("启动台", current.LauncherHotkey, ToggleLauncher);
        yield return ("文件夹面板", current.FolderHotkey, ToggleFolderManager);
        yield return ("当前窗口置顶", current.PinWindowHotkey, ToggleForegroundWindowTopmost);
    }

    private void ToggleForegroundWindowTopmost()
    {
        var hwnd = WindowInterop.GetForeground();
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var pinned = WindowActivator.ToggleTopmost(hwnd);
        OnNotice(this, new NoticeEventArgs(pinned ? "已将当前窗口置顶" : "已取消当前窗口置顶", ToastKind.Info));
    }

    private void RegisterHotkeys(IReadOnlyList<(string Name, string Text, Action Action)> bindings)
    {
        // 真有快捷键要注册时才建消息宿主（~200ms 的 WPF Win32 初始化）。
        // 这一步排在 ShowDock 之后，所以就算配了快捷键，Dock 也不会等它。
        if (bindings.Any(binding => !string.IsNullOrWhiteSpace(binding.Text)))
        {
            _services.GetRequiredService<HotkeyService>().EnsureHost();
        }

        _hotkeys.Unregister();

        var failures = new List<string>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, text, action) in bindings)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            if (!taken.Add(text))
            {
                failures.Add($"「{name}」的 {text} 与另一个入口撞了");
                continue;
            }

            if (!_hotkeys.Register(text, action))
            {
                failures.Add($"「{name}」的 {text} 注册失败：{_hotkeys.LastError ?? "未知原因"}");
            }
        }

        if (failures.Count == 0)
        {
            return;
        }

        var summary = string.Join("；", failures);
        _logger.LogWarning("全局快捷键注册失败：{Failures}", summary);

        // 搜索只有 Alt+Space 一个入口，它注册不上等于功能不可用，必须当场把话说清楚并指路。
        if (summary.Contains("「搜索」", StringComparison.Ordinal))
        {
            System.Windows.MessageBox.Show(
                $"{summary}\n\n可在「设置 - 通用」里换一个组合键；换之前也能从托盘图标右键菜单打开搜索。",
                "DeskMate",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
            return;
        }

        _toast.Warning(summary + "。可在「设置 - 通用」里换一个组合。");
    }

    private void ApplyDockState()
    {
        if (_services.GetService<DockWindow>() is not { } dock)
        {
            return;
        }

        var hiddenByFullscreen = _fullscreen.IsForegroundFullscreen();
        var visible = _userWantsDock && !hiddenByFullscreen;
        dock.SetVisibility(visible);

        // 自建任务栏：功能开着且不在全屏时生效。「保留托盘」模式下栏本体不显示，
        // 但要活着跑裁剪轮询（把原生任务栏裁到只剩右侧托盘区）。
        var keepTray = _config.Current.TaskbarBarEnabled && _config.Current.TaskbarKeepTray;
        var barActive = _config.Current.TaskbarBarEnabled && !hiddenByFullscreen;
        if (_services.GetService<TaskbarBarWindow>() is { } bar || barActive)
        {
            _services.GetRequiredService<TaskbarBarWindow>().SetVisible(barActive, keepTray);
        }

        // 系统任务栏被裁成只剩托盘后，原来那条空白带的右键会穿透到桌面。
        // 用一层透明窗口接住它，菜单见 TaskbarBandWindow（任务管理器 / 设置）。
        if (barActive)
        {
            _taskbarBand ??= new TaskbarBandWindow(
                ShowSettings,
                _services.GetRequiredService<ILoggerFactory>().CreateLogger<TaskbarBandWindow>());
            _taskbarBand.SetVisible(true);
        }
        else
        {
            _taskbarBand?.SetVisible(false);
        }

        // 音乐小组件：开关打开就保持窗口存在。桌面层模式本来就压在所有普通窗口下面，
        // 全屏窗口会自然盖住它；图钉（置顶）是用户的明确选择，不再被全屏状态压回去。
        // 它只是桌面装饰，第一次创建（XAML + 歌词时钟 + 取封面）排到空闲里做，
        // 不与 Dock 的首帧抢启动预算；之后的开/关都照旧立刻生效。
        if (_config.Current.MediaWidgetEnabled)
        {
            if (Existing<MediaWidgetWindow>() is { } existingWidget)
            {
                existingWidget.SetVisible(true);
            }
            else
            {
                WhenIdle(() =>
                {
                    if (!_config.Current.MediaWidgetEnabled)
                    {
                        return;
                    }

                    if (Existing<MediaWidgetWindow>() is { } widget)
                    {
                        widget.SetVisible(true);
                    }
                    else
                    {
                        var created = _services.GetRequiredService<MediaWidgetWindow>();
                        WireMediaWidget(created);
                        created.SetVisible(true);
                    }
                });
            }
        }
        else if (Existing<MediaWidgetWindow>() is { } widget)
        {
            widget.SetVisible(false);
        }

        if (_config.Current.SystemMonitorEnabled)
        {
            if (Existing<SystemMonitorWindow>() is { } existingMonitor)
            {
                existingMonitor.SetVisible(true);
            }
            else
            {
                WhenIdle(() =>
                {
                    if (!_config.Current.SystemMonitorEnabled)
                    {
                        return;
                    }

                    if (Existing<SystemMonitorWindow>() is { } monitor)
                    {
                        monitor.SetVisible(true);
                    }
                    else
                    {
                        var created = _services.GetRequiredService<SystemMonitorWindow>();
                        WireSystemMonitor(created);
                        created.SetVisible(true);
                    }
                });
            }
        }
        else if (Existing<SystemMonitorWindow>() is { } monitor)
        {
            monitor.SetVisible(false);
        }

        _services.GetService<StickyNoteManager>()?.SyncFromConfig();

        // 遮罩与自建任务栏互斥：栏接管了整条底边，遮罩没有存在的意义。
        // 遮罩是独立开关，但同样要在全屏时让路；它自己会判断有没有东西可盖。
        if (_services.GetService<TaskbarCoverWindow>() is { } cover)
        {
            cover.SetVisibility(_config.Current.TaskbarCoverEnabled && !_config.Current.TaskbarBarEnabled && !hiddenByFullscreen);
        }
    }

    private void WireMediaWidget(MediaWidgetWindow widget)
    {
        if (_mediaWidgetWired)
        {
            return;
        }

        _mediaWidgetWired = true;
        widget.HideRequested += async (_, _) =>
        {
            _config.Current.MediaWidgetEnabled = false;
            await _config.SaveAsync();
        };
        widget.SettingsRequested += (_, _) => ShowSettings();
    }

    private void WireSystemMonitor(SystemMonitorWindow monitor)
    {
        if (_sysMonitorWired)
        {
            return;
        }

        _sysMonitorWired = true;
        monitor.HideRequested += async (_, _) =>
        {
            _config.Current.SystemMonitorEnabled = false;
            await _config.SaveAsync();
        };
        monitor.SettingsRequested += (_, _) => ShowSettings();
    }
}
