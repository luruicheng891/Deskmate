using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using DeskMate.App.Services;
using DeskMate.Core.Interfaces;
using DeskMate.Core.Models;
using DeskMate.Core.Services.Media;
using DeskMate.Interop;
using Microsoft.Extensions.Logging;

namespace DeskMate.App.ViewModels;

/// <summary>
/// Dock 的视图模型：配置里 DockItems 的唯一写入者。
/// <para>
/// 界面上是一条由两段拼起来的条：<b>运行区</b>（当前开着窗口的应用，临时、不落盘）
/// + <b>固定区</b>（config.DockItems）。两段都塞进 <see cref="Items"/> 供窗口绑定，
/// 但只有固定区会被写进配置。
/// </para>
/// </summary>
public sealed partial class DockViewModel : ObservableObject
{
    /// <summary>
    /// 轮询间隔，现在只是兜底。应用关掉后图标要立刻消失，靠的是 <see cref="WindowChangeWatcher"/>
    /// 的窗口事件；轮询负责兜住事件漏掉的情况（进程被杀、权限不够收不到事件）。
    /// 一次快照只是遍历进程表，版本信息按路径缓存，不会每轮都读盘。
    /// </summary>
    private const int PollIntervalSeconds = 2;

    /// <summary>
    /// 窗口事件之后等多久再刷新。同一个应用关闭时会连发好几个事件（窗口销毁、隐藏、遮罩），
    /// 合并成一次；又要足够短，让图标「马上」消失。
    /// <para>
    /// 60ms 是「一帧多一点」：一次事件驱动刷新的全部代价约 12 毫秒，再短就是白排一轮。
    /// 进程退得比这慢的那些（Electron 应用常见）不再靠这里兜，交给 <see cref="_probe"/> 的退出通知。
    /// </para>
    /// </summary>
    private static readonly TimeSpan WindowEventDebounce = TimeSpan.FromMilliseconds(60);

    /// <summary>
    /// 窗口事件之后再补刷新一次的等待时间。它是<b>兜底</b>：进程退出通知挂早了/挂漏了
    /// （受保护进程挂不上、刚好在挂上之前退掉）时靠这一轮把图标按回正确的样子。
    /// </summary>
    private static readonly TimeSpan WindowEventSettle = TimeSpan.FromMilliseconds(1200);

    /// <summary>
    /// 悬停时图标会放大到 1.35 倍（见 DockItemControl 的动画），所以取图要按放大后的尺寸去要。
    /// 按原始尺寸取，鼠标一停上去就是拉伸，看起来像「Dock 图标变模糊了」。
    /// </summary>
    private const double HoverMagnification = 1.35;

    /// <summary>图标头顶原本就有的余量：外壳外边距 8 + 内容条内边距 6。</summary>
    private const double ChromeTopSlack = 14;

    private readonly IConfigService _config;
    private readonly IIconService _icons;
    private readonly IAppLauncherService _launcher;
    private readonly IProcessProbeService _probe;
    private readonly IWindowService _windows;
    private readonly IUsageService _usage;
    private readonly MediaSmtcWatcher _media;
    private readonly NeteasePlaybackProbe _neteaseProbe;
    private readonly ILogger<DockViewModel> _logger;
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _eventDebounceTimer;
    private readonly DispatcherTimer _eventSettleTimer;
    private readonly WindowChangeWatcher _windowWatcher = new();

    /// <summary>构造时所在的线程的调度器：进程退出回调从后台线程回来要用它。</summary>
    private readonly Dispatcher _dispatcher;

    /// <summary>「进程还在、一个窗口都没有」的那批固定项的退出通知；名单变了就整批换掉。</summary>
    private IDisposable? _exitWatch;

    /// <summary>当前挂着退出通知的那些进程名。用名字比对，避免每轮刷新都重挂一遍句柄。</summary>
    private HashSet<string> _exitWatched = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>已经有一轮刷新在跑（它在 await 期间会让出 UI 线程，不能让第二轮叠上去）。</summary>
    private bool _refreshing;

    /// <summary>刷新进行期间又来了新请求：这一轮跑完再来一遍。</summary>
    private bool _refreshAgain;

    /// <summary>固定区，顺序与 config.DockItems 一致。</summary>
    private readonly List<DockItemViewModel> _pinned = new();

    /// <summary>运行区：按 exe 路径缓存的临时图标，应用一关就整条丢掉。</summary>
    private readonly Dictionary<string, DockItemViewModel> _runningPool = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>运行区当前的显示顺序（进程启动时间升序）。</summary>
    private readonly List<string> _runningOrder = new();

    /// <summary>每个 Dock 项最近一次交给系统启动的时间戳（防冷启动建窗前连点多开）。</summary>
    private readonly Dictionary<string, long> _recentLaunchTicks = new(StringComparer.OrdinalIgnoreCase);

    private const long ColdStartSuppressionMs = 5000;
    private const long WeixinColdStartSuppressionMs = 15000;
    private const long ColdStartIndicatorMaxMs = 8000;

    /// <summary>音乐控件的稳定 Id：不进配置，每次重建 desired 都插同一个实例。</summary>
    private const string MusicItemId = "widget:music";

    /// <summary>音乐控件：唯一一个非应用的格子，实例常驻避免重建闪烁。</summary>
    private DockItemViewModel? _musicItem;

    /// <summary>音乐控件是否参与显示；测试里关掉，免得纯排序断言多出一个「音乐」。</summary>
    public bool MusicWidgetEnabled { get; set; } = true;

    /// <summary>封面缓存：键 = 「标题|歌手」，值 = 解码后的位图（SMTC 缩略图那条路）。</summary>
    private readonly Dictionary<string, BitmapSource> _musicCoverCache;

    /// <summary>元数据封面地址 → 解码后的位图：与桌面小组件同一条路，地址不变就不必重下。</summary>
    private readonly Dictionary<string, BitmapSource> _musicUrlCoverCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前这一次封面下载（切歌就作废，旧图不许盖到新歌上）。</summary>
    private CancellationTokenSource? _musicCoverCts;

    /// <summary>当前封面属于哪首歌（「标题|歌手」）：下载回来时对不上就丢弃。</summary>
    private string _musicTrackKey = string.Empty;

    /// <summary>正在下载（或刚下载完）的封面地址：同一张不必每秒重下一遍。</summary>
    private string _musicCoverUrl = string.Empty;

    /// <summary>最近一次 SMTC 摘要：SMTC 只在变化时发事件，补封面要靠它按秒重试。</summary>
    private MusicNowPlaying? _musicPlaying;

    /// <summary>
    /// 补封面的心跳。SMTC 事件先到、网易云内存还没挂上时，地址要晚一秒才读得到，
    /// 而那时不会再来第二个事件 —— 只靠事件的话这首歌就一直停在 SMTC 的小缩略图上。
    /// 与小组件每 250ms 对齐现场是同一个用意，这里 1 秒够用。
    /// </summary>
    private readonly DispatcherTimer _musicCoverTimer;

    /// <summary>没有封面时的默认音符图标，懒生成（要动 UI 对象，得在 UI 线程）。</summary>
    private BitmapSource? _musicPlaceholder;

    /// <summary>构造 Dock 视图模型。</summary>
    public DockViewModel(
        IConfigService config,
        IIconService icons,
        IAppLauncherService launcher,
        IProcessProbeService probe,
        IWindowService windows,
        IUsageService usage,
        MediaSmtcWatcher media,
        NeteasePlaybackProbe neteaseProbe,
        ILogger<DockViewModel> logger)
    {
        _config = config;
        _icons = icons;
        _launcher = launcher;
        _probe = probe;
        _windows = windows;
        _usage = usage;
        _media = media;
        _neteaseProbe = neteaseProbe;
        _logger = logger;
        _dispatcher = Dispatcher.CurrentDispatcher;

        // 音乐控件：SMTC 监听是全局的，Dock 一加载就跟着启动。
        // 但 WinRT 激活 SMTC 要 100~200ms，首屏没必要等它：先让 Dock 出来，这一轮忙完再起监听。
        _media.NowPlayingChanged += OnMusicChanged;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            var mediaWatch = System.Diagnostics.Stopwatch.StartNew();
            _media.Start();
            _logger.LogDebug("SMTC 启动耗时 {Elapsed} ms", mediaWatch.ElapsedMilliseconds);
        }));

        // 音乐控件的封面缓存：同一首歌的封面字节不变，播放状态来回切不必反复解码。
        _musicCoverCache = new Dictionary<string, BitmapSource>();

        // 封面心跳用 Background：只是补一张图，不该和整条 Dock 的绘制抢线程。
        _musicCoverTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _musicCoverTimer.Tick += (_, _) => SyncMusicCoverFromMetadata();

        // Background 优先级：轮询只是补图标，不该和悬停动画抢渲染。
        _pollTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(PollIntervalSeconds),
        };
        _pollTimer.Tick += OnPollTick;

        // 事件驱动的两个定时器用 Normal：它们本身只是把刷新排起来，重活在后台线程，
        // 排在 Background 后面反而会让「关了应用图标还在」又拖回去。
        _eventDebounceTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = WindowEventDebounce };
        _eventDebounceTimer.Tick += OnWindowEventTick;

        _eventSettleTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = WindowEventSettle };
        _eventSettleTimer.Tick += OnWindowEventTick;
    }

    /// <summary>Dock 上实际显示的图标：音乐控件（如有）、固定区在左、临时运行区在右。</summary>
    public ObservableCollection<DockItemViewModel> Items { get; } = new();

    /// <summary>需要用户感知的失败信息（启动不了、路径不存在等）。</summary>
    public event EventHandler<NoticeEventArgs>? UserNotice;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShellMargin))]
    private double _iconSize = AppConfig.DockIconSizeMedium;

    /// <summary>Dock 停靠位置（Bottom / Left / Right）。指示器与悬停缩放锚点跟着它旋转。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShellMargin))]
    private string _dockPosition = "Bottom";

    /// <summary>Dock 是否竖着贴边。分隔线要跟着换方向，所以让 XAML 能绑到它。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShellMargin))]
    private bool _isVertical;

    partial void OnDockPositionChanged(string value)
    {
        var vertical = value is "Left" or "Right";
        if (IsVertical != vertical)
        {
            IsVertical = vertical;
        }
    }

    partial void OnIsVerticalChanged(bool value)
    {
        if (!value && DockPosition is "Left" or "Right")
        {
            DockPosition = "Bottom";
        }
        else if (value && DockPosition is not ("Left" or "Right"))
        {
            DockPosition = "Left";
        }
    }

    /// <summary>
    /// 外壳（背景条与内容条）的外边距。上边要额外补一段悬停放大的生长量：
    /// 图标是<b>底对齐向上</b>长 1.35 倍（见 DockItemControl 的 RenderTransformOrigin 0.5,1），
    /// 而窗口按布局尺寸裁内容 —— 头顶只有 14px 余量时，44 以上的图标一放大就被切掉一条。
    /// 竖着贴边时向上生长落在条内（顶多压到上一个图标），不需要额外余量。
    /// </summary>
    public Thickness ShellMargin => DockPosition switch
    {
        "Left" => new Thickness(8, 8, 8 + HoverHeadroom, 8),
        "Right" => new Thickness(8 + HoverHeadroom, 8, 8, 8),
        _ => new Thickness(8, 8 + HoverHeadroom, 8, 8),
    };

    /// <summary>
    /// 悬停时图标向内侧多长出来的那一截（DIP）。窗口按布局尺寸裁内容，
    /// 自检量的就是「图标头顶到窗口上沿」够不够这一段。
    /// </summary>
    public double HoverGrowth => IconSize * (HoverMagnification - 1);

    private double HoverHeadroom => Math.Max(0, HoverGrowth - ChromeTopSlack + 4);

    /// <summary>从配置载入固定项，再补齐图标与运行状态。</summary>
    public async Task LoadAsync()
    {
        IconSize = Math.Clamp(_config.Current.DockIconSize, AppConfig.DockIconSizeMin, AppConfig.DockIconSizeMax);
        DockPosition = _config.Current.DockPosition;

        _pinned.Clear();
        foreach (var model in _config.Current.DockItems.OrderBy(item => item.Order))
        {
            _pinned.Add(await CreateItemAsync(model));
        }

        await RefreshRunningStateAsync();
    }

    /// <summary>
    /// 启动运行状态跟踪：2 秒轮询兜底 + 窗口事件即时触发。必须在 UI 线程调用（窗口事件钩子要消息泵）。
    /// </summary>
    public void StartRunningPolling()
    {
        var wasStopped = !_pollTimer.IsEnabled;
        if (wasStopped)
        {
            _pollTimer.Start();

            // 停着的时候封面心跳也一起停了，这里按「还在放的那首」决定要不要接着补。
            if (_musicPlaying is { } playing && IsNeteaseSource(playing.SourceAppId))
            {
                _musicCoverTimer.Start();
            }
        }

        _windowWatcher.Start(OnWindowsChanged, OnForegroundWindowChanged);

        // 停着的那段时间里窗口事件是被丢掉的（见 OnWindowEventTick），不马上补一次的话，
        // 「人背后开了又关的应用」要一直挂到下一个 2 秒轮询才对得上。
        if (wasStopped)
        {
            _ = RunGuardedRefreshAsync(checkPathsOnDisk: false);
        }
    }

    /// <summary>停止跟踪（窗口隐藏、拖拽期间调用，省 CPU，也避免在手底下改容器）。</summary>
    public void StopRunningPolling()
    {
        _pollTimer.Stop();
        _musicCoverTimer.Stop();
        _windowWatcher.Stop();
        _eventDebounceTimer.Stop();
        _eventSettleTimer.Stop();

        // 挂着的进程句柄跟着一起放掉：停止跟踪期间不欠任何人一个通知。
        ReleaseExitWatch();
    }

    /// <summary>别的程序的顶层窗口变了（UI 线程）：排一次合并过的快速刷新，再排一次补刷。</summary>
    private void OnWindowsChanged()
    {
        // 前沿式合并：已经排着就不重启，否则持续有窗口事件时刷新会被无限往后推。
        if (!_eventDebounceTimer.IsEnabled)
        {
            _eventDebounceTimer.Start();
        }

        // 补刷是后沿式：最后一个事件之后再等一会儿，让刚关的进程有时间真正退出。
        _eventSettleTimer.Stop();
        _eventSettleTimer.Start();
    }

    /// <summary>前台窗口焦点变了（Alt+Tab / 点击别的窗）：只触发一次轻量的快速状态同步。</summary>
    private void OnForegroundWindowChanged()
    {
        if (!_eventDebounceTimer.IsEnabled)
        {
            _eventDebounceTimer.Start();
        }
    }

    private async void OnWindowEventTick(object? sender, EventArgs e)
    {
        ((DispatcherTimer)sender!).Stop();

        // 跟踪已经停了（窗口隐藏 / 正在拖拽）：这次事件作废，恢复时会自己刷新一遍。
        if (!_pollTimer.IsEnabled)
        {
            return;
        }

        await RunGuardedRefreshAsync(checkPathsOnDisk: false);
    }

    /// <summary>
    /// 轮询与窗口事件共用的刷新入口。刷新里有好几处 await，期间 UI 线程会去处理别的消息，
    /// 两轮叠在一起会同时改运行区的缓存与顺序，所以同一时刻只放一轮跑，来晚的记一笔、跑完补一遍。
    /// </summary>
    /// <param name="checkPathsOnDisk">
    /// 要不要顺带重问一遍每个固定项的目标还在不在。<b>只在 2 秒轮询与载入时要问</b>：
    /// 那是 <c>File.Exists</c> 全表，网络盘断的时候一轮能挂好几秒，而关窗事件要的是「立刻改图标」，
    /// 不该陪着它一起等。
    /// </param>
    private async Task RunGuardedRefreshAsync(bool checkPathsOnDisk = true)
    {
        if (_refreshing)
        {
            _refreshAgain = true;
            return;
        }

        _refreshing = true;
        try
        {
            do
            {
                _refreshAgain = false;
                await RefreshRunningStateAsync(checkPathsOnDisk);
            }
            while (_refreshAgain && _pollTimer.IsEnabled);
        }
        catch (Exception ex)
        {
            // 定时器回调里抛出会直接干掉进程，必须就地记录。
            _logger.LogError(ex, "运行状态刷新失败");
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>
    /// 添加一项并落盘。
    /// </summary>
    /// <returns>真的加上了返回 true；路径无效或本来就已经在 Dock 上返回 false（批量拖放要靠它数清结果）。</returns>
    public async Task<bool> AddItemAsync(string path)
    {
        var normalized = path.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        var existing = _config.Current.DockItems.FirstOrDefault(
            item => string.Equals(item.TargetPath, normalized, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (!_pinned.Any(item => item.Id == existing.Id))
            {
                _pinned.Add(await CreateItemAsync(existing));
            }

            RebuildItems();
            return false;
        }

        var model = new DockItem
        {
            DisplayName = DisplayNameFor(normalized),
            TargetPath = normalized,
            Order = _config.Current.DockItems.Count,
            IsPinned = true,
        };

        _config.Current.DockItems.Add(model);
        if (!await SaveOrTellAsync("添加到 Dock 失败"))
        {
            return false;
        }

        _pinned.Add(await CreateItemAsync(model));
        RebuildItems();
        _logger.LogInformation("Dock 已添加 {Name}", model.DisplayName);
        return true;
    }

    /// <summary>把运行区里的应用钉成固定项。</summary>
    public Task<bool> PinItemAsync(string id)
    {
        var item = Find(id);
        return item is null || item.IsPinned
            ? Task.FromResult(false)
            : AddItemAsync(ExecutableOf(item));
    }

    /// <summary>移除一项（只删引用，不动磁盘）。运行区的临时项本来就不在配置里，无需移除。</summary>
    public async Task RemoveItemAsync(string id)
    {
        var removed = _config.Current.DockItems.RemoveAll(item => item.Id == id);
        if (removed == 0)
        {
            return;
        }

        RenumberOrders();
        if (!await SaveOrTellAsync("从 Dock 移除失败"))
        {
            return;
        }

        var item = _pinned.FirstOrDefault(candidate => candidate.Id == id);
        if (item is not null)
        {
            _pinned.Remove(item);
        }

        RebuildItems();
    }

    /// <summary>拖拽期间实时换位：只动显示集合（ObservableCollection.Move，容器跟着条目走，不重建）。</summary>
    public void MoveItemLive(string id, int targetIndex)
    {
        var item = Find(id);
        if (item is null)
        {
            return;
        }

        var old = Items.IndexOf(item);
        var clamped = Math.Clamp(targetIndex, 0, Items.Count - 1);
        if (old < 0 || old == clamped)
        {
            return;
        }

        Items.Move(old, clamped);
    }

    /// <summary>按给定 Id 顺序重排并落盘。运行区的临时项不在配置里，忽略掉。</summary>
    public async Task ReorderAsync(IEnumerable<string> orderedIds)
    {
        var ordered = orderedIds.ToList();
        var byId = _config.Current.DockItems.ToDictionary(item => item.Id);
        var models = ordered.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        models.AddRange(_config.Current.DockItems.Where(item => !ordered.Contains(item.Id)));

        for (var position = 0; position < models.Count; position++)
        {
            models[position].Order = position;
        }

        _config.Current.DockItems = models;
        if (!await SaveOrTellAsync("保存 Dock 顺序失败"))
        {
            return;
        }

        var pinnedById = _pinned.ToDictionary(item => item.Id);
        var next = ordered.Where(pinnedById.ContainsKey).Select(id => pinnedById[id]).ToList();
        next.AddRange(_pinned.Where(item => !ordered.Contains(item.Id)));

        _pinned.Clear();
        _pinned.AddRange(next);
        RebuildItems();
    }

    /// <summary>
    /// 点击图标：应用已在运行就切回它的窗口（已在前台则最小化），
    /// 一个窗口都没有才启动新实例 —— 这是与任务栏一致的语义，避免越点越多窗口。
    /// </summary>
    public async Task LaunchItemAsync(string id)
    {
        var item = Find(id);
        if (item is null)
        {
            return;
        }

        if (!item.IsValid)
        {
            // 目标早就不在了：说清楚并且给一条出路，不要每次点都抛一个「找不到文件」的错。
            OnUserNotice(
                $"「{item.DisplayName}」的目标已经不存在了（可能被卸载或换了目录）。右键这个图标可以重新选择目标。",
                ToastKind.Warning);
            await RefreshValidityAsync();
            return;
        }

        var fromClick = Stopwatch.StartNew();
        var executable = ExecutableOf(item);
        try
        {
            if (await _windows.SwitchToAsync(executable))
            {
                item.IsColdStarting = false;
                // 切回窗口同样是用了一次。只统计「新启动」的话，一天点几十次的微信永远进不了「常用」页。
                _usage.Record(item.ExecutablePath.ToUpperInvariant());
                _logger.LogDebug("Dock 点「{Name}」：{Ms:F0} ms 切回它已有的窗口", item.DisplayName, fromClick.Elapsed.TotalMilliseconds);
                return;
            }

            // 进程在、可见窗口一个没有（缩回托盘）：优先走托盘唤回（微信 4 向 WxTrayIconMessageWindow
            // 投递消息或 UIA 点托盘图标），避免先对隐藏的内部窗口 ShowWindow 捞出空白框。
            // 不再受限于可能尚未刷新的 item.IsRunning 缓存，直接以实时进程探查为准。
            if (await _windows.SummonFromTrayAsync(executable, item.DisplayName))
            {
                item.IsRunning = true;
                item.IsColdStarting = false;
                item.IsHiddenInTray = false;
                _usage.Record(item.ExecutablePath.ToUpperInvariant());
                _logger.LogDebug("Dock 点「{Name}」：{Ms:F0} ms 托盘唤回主窗口", item.DisplayName, fromClick.Elapsed.TotalMilliseconds);
                return;
            }

            // 托盘唤回没覆盖到的普通应用再尝试按主窗口句柄恢复（微信 4 已在内部跳过）。
            if (await _windows.RestoreFromTrayAsync(executable))
            {
                item.IsRunning = true;
                item.IsColdStarting = false;
                item.IsHiddenInTray = false;
                _usage.Record(item.ExecutablePath.ToUpperInvariant());
                _logger.LogDebug("Dock 点「{Name}」：{Ms:F0} ms 从托盘捞回主窗口", item.DisplayName, fromClick.Elapsed.TotalMilliseconds);
                return;
            }

            if (await IsColdStartingAsync(item.Id, executable))
            {
                item.IsRunning = true;
                item.IsColdStarting = true;
                item.IsHiddenInTray = false;
                _logger.LogDebug("Dock 点「{Name}」：进程正在冷启动中，跳过重复拉起", item.DisplayName);
                return;
            }

            _launcher.Launch(item.TargetPath);
            _recentLaunchTicks[item.Id] = Environment.TickCount64;
            _usage.Record(item.ExecutablePath.ToUpperInvariant());
            item.IsRunning = true;
            item.IsColdStarting = !Directory.Exists(item.TargetPath);
            item.IsHiddenInTray = false;

            // 「从 Dock 打开应用慢」这类报告只有这一行能分清责任：这一段是检查与交给 shell 的代价（本机约几毫秒），
            // 剩下的时间全在那个应用自己建窗口上 —— 日志里紧接着的「已启动」「已把新起的…抬到前台」两条能各给一个时刻。
            _logger.LogDebug("Dock 点「{Name}」：{Ms:F0} ms 后已交给系统启动", item.DisplayName, fromClick.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "从 Dock 启动失败 {Path}", item.TargetPath);
            OnUserNotice($"无法启动「{item.DisplayName}」：{ex.Message}");
        }
    }

    /// <summary>鼠标中键点击 Dock 图标：默认新建窗口/新实例，也可配置为关闭窗口。</summary>
    public async Task MiddleClickItemAsync(string id)
    {
        var item = Find(id);
        if (item is null || item.IsMusicWidget)
        {
            return;
        }

        if (string.Equals(_config.Current.DockMiddleClickAction, "close_windows", StringComparison.OrdinalIgnoreCase)
            && item.IsRunning)
        {
            await CloseAllWindowsAsync(id);
            return;
        }

        if (!item.IsValid)
        {
            return;
        }

        try
        {
            _launcher.Launch(item.TargetPath);
            _usage.Record(item.ExecutablePath.ToUpperInvariant());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "中键启动新窗口失败 {Path}", item.TargetPath);
            OnUserNotice($"无法新建窗口：{ex.Message}");
        }
    }

    /// <summary>切换正在运行应用主窗口的置顶状态。</summary>
    public async Task ToggleTopmostAsync(string id)
    {
        var item = Find(id);
        if (item is null)
        {
            return;
        }

        var pinned = await _windows.ToggleTopmostAsync(ExecutableOf(item));
        OnUserNotice(
            pinned ? $"已将「{item.DisplayName}」窗口置顶" : $"已取消「{item.DisplayName}」窗口置顶",
            ToastKind.Info);
    }

    /// <summary>将正在运行应用主窗口贴靠到左半屏、右半屏或居中区域。</summary>
    public async Task SnapWindowAsync(string id, DeskMate.Interop.WindowSnapKind kind)
    {
        var item = Find(id);
        if (item is null)
        {
            return;
        }

        if (!await _windows.SnapAsync(ExecutableOf(item), kind))
        {
            OnUserNotice($"「{item.DisplayName}」当前没有可调整布局的可见窗口", ToastKind.Info);
        }
    }

    /// <summary>预览卡片被点击：切到那个窗口。</summary>
    public void ActivateWindow(AppWindowInfo window) => _windows.Activate(window);

    /// <summary>预览卡片标题行右侧的 ×：只关掉那一个窗口，不动这个应用的其它窗口。</summary>
    public void CloseWindow(AppWindowInfo window)
    {
        if (!_windows.Close(window))
        {
            OnUserNotice("这个窗口已经不在了。", ToastKind.Info);
        }
    }

    /// <summary>
    /// 右键「关闭窗口」：关掉这个图标对应应用当前的所有窗口。走的是 WM_CLOSE，
    /// 所以程序自己想弹「保存吗」还是会弹 —— 我们不去替它决定要不要丢工作。
    /// </summary>
    public async Task CloseAllWindowsAsync(string id)
    {
        var item = Find(id);
        if (item is null)
        {
            return;
        }

        try
        {
            var closed = await _windows.CloseAllAsync(ExecutableOf(item));

            // 一个都没关掉也得把话说清楚：多半是它缩回了托盘，屏幕上本来就没有窗口。
            // 默默什么都不发生会被读成「右键菜单坏了」。
            OnUserNotice(
                closed > 0
                    ? $"已关闭「{item.DisplayName}」的 {closed} 个窗口"
                    : $"「{item.DisplayName}」现在没有可关闭的窗口（可能是缩在托盘里）",
                closed > 0 ? ToastKind.Success : ToastKind.Info);

            await RefreshRunningStateAsync(checkPathsOnDisk: false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "关闭窗口失败 {Path}", item.TargetPath);
            OnUserNotice($"关闭窗口失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 右键「结束进程」：强制结束这个应用的所有进程（整棵进程树）。不走 WM_CLOSE，
    /// 程序没有机会弹「保存吗」，未保存的数据直接丢 —— 所以菜单位置放在「关闭窗口」下面，
    /// 路径核对不过关的进程（读不到 exe 路径）一律跳过，不误杀。
    /// </summary>
    public async Task KillProcessAsync(string id)
    {
        var item = Find(id);
        if (item is null)
        {
            return;
        }

        try
        {
            var killed = await _windows.KillAsync(ExecutableOf(item));

            OnUserNotice(
                killed > 0
                    ? $"已结束「{item.DisplayName}」的 {killed} 个进程"
                    : $"没有找到「{item.DisplayName}」可结束的进程（可能已经退出了）",
                killed > 0 ? ToastKind.Success : ToastKind.Info);

            await RefreshRunningStateAsync(checkPathsOnDisk: false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "结束进程失败 {Path}", item.TargetPath);
            OnUserNotice($"结束进程失败：{ex.Message}");
        }
    }

    /// <summary>取该图标对应应用当前打开的窗口，供悬停预览。</summary>
    public Task<IReadOnlyList<AppWindowInfo>> GetWindowsAsync(string id)
    {
        var item = Find(id);
        return item is null
            ? Task.FromResult<IReadOnlyList<AppWindowInfo>>([])
            : _windows.GetWindowsAsync(ExecutableOf(item));
    }

    private static string ExecutableOf(DockItemViewModel item)
        => string.IsNullOrEmpty(item.ExecutablePath) ? item.TargetPath : item.ExecutablePath;

    /// <summary>
    /// 判断是否刚触发过启动且进程已经在跑但还没建出窗口（冷启动中）。
    /// 微信 4 冷启动加载 Weixin.dll 期间尚无窗口也无托盘窗，此时再点不应拉起第二个进程。
    /// </summary>
    private async Task<bool> IsColdStartingAsync(string itemId, string executablePath)
    {
        var processName = Path.GetFileNameWithoutExtension(executablePath);
        if (_recentLaunchTicks.TryGetValue(itemId, out var lastTick)
            && Environment.TickCount64 - lastTick < ColdStartSuppressionMs)
        {
            var runningNames = await _probe.SnapshotRunningNamesAsync();
            if (_probe.IsRunning(executablePath, runningNames))
            {
                return true;
            }
        }

        if (!string.Equals(processName, "Weixin", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return await Task.Run(() =>
        {
            Process[] processes = [];
            try
            {
                processes = Process.GetProcessesByName("Weixin");
                var now = DateTime.Now;
                foreach (var process in processes)
                {
                    try
                    {
                        var ageMs = (now - process.StartTime).TotalMilliseconds;
                        if (ageMs >= 0 && ageMs < WeixinColdStartSuppressionMs)
                        {
                            return true;
                        }
                    }
                    catch (Exception)
                    {
                        // 权限受限或进程刚好退出时忽略这一条。
                    }
                }

                return false;
            }
            catch (Exception)
            {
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

    // 该取哪一档图标：按悬停放大后的显示尺寸算，物理 DPI 与档位由 IconService 再换算。
    // 下限 96：Dock 图标只有 30px 上下，取大一档让 WPF 做降采样，比贴着显示尺寸取更耐放大与高 DPI。
    private int IconRequestSize() => (int)Math.Round(Math.Max(96, IconSize * HoverMagnification));

    /// <summary>在资源管理器中打开真实 exe 所在位置。</summary>
    public void OpenLocation(string id)
    {
        var item = Find(id);
        if (item is null)
        {
            return;
        }

        try
        {
            _launcher.OpenInExplorer(ExecutableOf(item));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "打开文件位置失败 {Path}", item.TargetPath);
            OnUserNotice($"打不开该位置：{ex.Message}");
        }
    }

    /// <summary>需要窗口为某个失效项弹出「选新目标」的文件框，参数是 Dock 项 Id。</summary>
    public event EventHandler<string>? RelocateRequested;

    /// <summary>右键：请求为这一项重新挑一个目标。</summary>
    public void BeginRelocate(string id) => RelocateRequested?.Invoke(this, id);

    /// <summary>
    /// 把某个 Dock 项指向新的可执行文件或快捷方式，图标与运行判定一起跟上。
    /// 视图模型里的条目整个重建一次：TargetPath 是只读的，改它等于换了一个启动项。
    /// </summary>
    public async Task RelocateItemAsync(string id, string newPath)
    {
        var normalized = newPath.Trim().Trim('"');
        var model = _config.Current.DockItems.FirstOrDefault(item => item.Id == id);
        var current = _pinned.FirstOrDefault(item => item.Id == id);

        if (model is null || current is null)
        {
            OnUserNotice("这个 Dock 项已经不在了。", ToastKind.Info);
            return;
        }

        if (!TargetExists(normalized))
        {
            OnUserNotice($"选中的东西不存在：{normalized}");
            return;
        }

        // 名字还是自动取的文件名时跟着换；用户自己起的名字保留。
        if (string.Equals(model.DisplayName, DisplayNameFor(model.TargetPath), StringComparison.Ordinal))
        {
            model.DisplayName = DisplayNameFor(normalized);
        }

        model.TargetPath = normalized;
        if (!await SaveOrTellAsync("重新选择目标失败"))
        {
            return;
        }

        var index = _pinned.IndexOf(current);
        _pinned[index] = await CreateItemAsync(model);
        RebuildItems();

        OnUserNotice($"已把「{model.DisplayName}」指向新的位置", ToastKind.Success);
    }

    /// <summary>需要窗口弹输入框/文件框配合改名与换图标，参数是 Dock 项 Id。</summary>
    public event EventHandler<string>? RenameRequested;

    /// <summary>需要窗口弹文件框让用户挑一个图标来源。</summary>
    public event EventHandler<string>? IconRequested;

    /// <summary>右键：请求改显示名。</summary>
    public void BeginRename(string id) => RenameRequested?.Invoke(this, id);

    /// <summary>右键：请求换图标。</summary>
    public void BeginChangeIcon(string id) => IconRequested?.Invoke(this, id);

    /// <summary>
    /// 改 Dock 上显示的名字。只改配置里的 <see cref="DockItem.DisplayName"/>，
    /// 磁盘上的程序与快捷方式文件名不动 —— 这是产品的最高约束。
    /// </summary>
    public async Task RenameItemAsync(string id, string name)
    {
        var trimmed = name.Trim();
        var model = _config.Current.DockItems.FirstOrDefault(item => item.Id == id);
        var item = _pinned.FirstOrDefault(candidate => candidate.Id == id);

        if (model is null || item is null)
        {
            OnUserNotice("这个 Dock 项已经不在了。", ToastKind.Info);
            return;
        }

        if (trimmed.Length == 0)
        {
            OnUserNotice("名字不能是空的。", ToastKind.Warning);
            return;
        }

        model.DisplayName = trimmed;
        if (!await SaveOrTellAsync("改名失败"))
        {
            return;
        }

        item.DisplayName = trimmed;
        RebuildItems();
        OnUserNotice($"图标名字已改成「{trimmed}」，磁盘上的文件名没动", ToastKind.Success);
    }

    /// <summary>用某个 .ico / .exe / .dll 上的图标替换显示，启动目标不变。</summary>
    public async Task SetIconAsync(string id, string iconPath)
    {
        var model = _config.Current.DockItems.FirstOrDefault(item => item.Id == id);
        var item = _pinned.FirstOrDefault(candidate => candidate.Id == id);

        if (model is null || item is null)
        {
            return;
        }

        if (!File.Exists(iconPath))
        {
            OnUserNotice($"图标文件不存在：{iconPath}");
            return;
        }

        model.IconOverride = iconPath;
        if (!await SaveOrTellAsync("设置图标失败"))
        {
            return;
        }

        await ApplyIconAsync(item, iconPath, hasOverride: true);
        OnUserNotice("已换上新的图标，点下去启动的还是原来那个程序", ToastKind.Success);
    }

    /// <summary>取消自定义图标，回到用目标自己的。</summary>
    public async Task RestoreIconAsync(string id)
    {
        var model = _config.Current.DockItems.FirstOrDefault(item => item.Id == id);
        var item = _pinned.FirstOrDefault(candidate => candidate.Id == id);

        if (model is null || item is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(model.IconOverride))
        {
            OnUserNotice("这个图标本来就没有自定义过。", ToastKind.Info);
            return;
        }

        model.IconOverride = string.Empty;
        if (!await SaveOrTellAsync("恢复图标失败"))
        {
            return;
        }

        await ApplyIconAsync(item, item.TargetPath, hasOverride: false);
        OnUserNotice("已恢复用目标自己的图标", ToastKind.Success);
    }

    private async Task ApplyIconAsync(DockItemViewModel item, string source, bool hasOverride)
    {
        item.IconSource = source;
        item.HasIconOverride = hasOverride;
        item.Icon = await _icons.GetIconAsync(source, IconRequestSize());
    }

    /// <summary>固定到最前。</summary>
    public async Task PinToFrontAsync(string id)
    {
        var model = _config.Current.DockItems.FirstOrDefault(item => item.Id == id);
        if (model is null)
        {
            return;
        }

        model.IsPinned = true;
        _config.Current.DockItems.Remove(model);
        _config.Current.DockItems.Insert(0, model);
        RenumberOrders();
        if (!await SaveOrTellAsync("固定到最前失败"))
        {
            return;
        }

        var item = _pinned.FirstOrDefault(candidate => candidate.Id == id);
        if (item is not null)
        {
            item.IsPinned = true;
            _pinned.Remove(item);
            _pinned.Insert(0, item);
        }

        RebuildItems();
    }

    /// <summary>图标大小变化时刷新所有图标（缓存按尺寸分键，来回切换不重复提取）。</summary>
    public async Task ApplyIconSizeAsync(double size)
    {
        var clamped = Math.Clamp(size, AppConfig.DockIconSizeMin, AppConfig.DockIconSizeMax);
        if (Math.Abs(clamped - IconSize) < 0.5)
        {
            return;
        }

        IconSize = clamped;
        var pixelSize = IconRequestSize();

        foreach (var item in Items)
        {
            item.IconSize = clamped;
            item.Icon = await _icons.GetIconAsync(
                string.IsNullOrEmpty(item.IconSource) ? item.TargetPath : item.IconSource,
                pixelSize);
        }
    }

    /// <summary>重算固定项的运行状态，并把运行区同步成当前开着窗口的应用。</summary>
    public async Task RefreshRunningStateAsync(bool checkPathsOnDisk = true)
    {
        if (checkPathsOnDisk)
        {
            await RefreshValidityAsync();
        }

        var names = await _probe.SnapshotRunningNamesAsync();
        foreach (var item in _pinned)
        {
            var exe = ExecutableOf(item);
            var running = _probe.IsRunning(exe, names);
            if (!running)
            {
                var rawName = Path.GetFileNameWithoutExtension(exe);
                var alias = DeskMate.Core.Services.WindowService.ResolveProcessNameAlias(rawName);
                if (!string.Equals(alias, rawName, StringComparison.OrdinalIgnoreCase))
                {
                    running = names.Contains(alias) || names.Contains(alias + ".exe");
                }
            }

            item.IsRunning = running;
        }

        await SyncRunningSectionAsync();
        RebuildItems();
        SyncExitWatch();
    }

    /// <summary>
    /// 给「进程还在、一个窗口都没有」的固定项挂上进程退出通知。
    /// <para>
    /// 关窗事件到的那一刻进程往往还没走，指示点只能先亮着；等下去就是肉眼可见的延迟。
    /// 而这批进程什么时候真没了，系统是会主动通知的 —— 挂上它，图标就在那一刻合上。
    /// </para>
    /// <para>名单没变就一律不动，免得每 60 毫秒重新挂一遍内核句柄。</para>
    /// </summary>
    private void SyncExitWatch()
    {
        var wanted = _pinned
            .Where(item => item.IsRunning && item.IsHiddenInTray)
            .Select(item => Path.GetFileNameWithoutExtension(ExecutableOf(item)))
            .Where(name => name.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (wanted.SetEquals(_exitWatched))
        {
            return;
        }

        _exitWatch?.Dispose();
        _exitWatch = wanted.Count == 0 ? null : _probe.WatchProcessExits(wanted, OnWatchedProcessExit);
        _exitWatched = wanted;
    }

    /// <summary>被盯的进程退出了（回调在后台线程）：回到 UI 线程再刷一次。</summary>
    private void OnWatchedProcessExit() => _dispatcher.InvokeAsync(async () =>
    {
        // 隐藏与拖拽期间不刷：前者恢复时会自己补一次，后者会在用户手底下挪容器。
        if (_pollTimer.IsEnabled)
        {
            await ProcessesExitedAsync();
        }
    });

    /// <summary>
    /// 进程退了之后的应答：补一次「不扫磁盘」的快速刷新，指示点当场合上。
    /// <para>
    /// 公开的唯一理由是单测验得了这一跳 —— 测试线程没有 WPF 消息泵，上面那句 <c>InvokeAsync</c>
    /// 排进去就出不来；排队那一层本身没有分支，不值得为它造一条线程。
    /// </para>
    /// </summary>
    public Task ProcessesExitedAsync()
    {
        // 先把这一批句柄放下，让紧随其后的刷新按「此刻活着的进程」重新挂一遍：
        // 有的应用退了又立刻起来（自启、自动更新），只按名字比对认不出这种换人，就会从此收不到退出通知。
        ReleaseExitWatch();
        return RunGuardedRefreshAsync(checkPathsOnDisk: false);
    }

    /// <summary>放掉当前挂着的退出监视，并把名单清空 —— 下一轮刷新想盯什么会重新挂。</summary>
    private void ReleaseExitWatch()
    {
        _exitWatch?.Dispose();
        _exitWatch = null;
        _exitWatched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>向用户播报一条提示（由 <see cref="ToastService"/> 显示成非模态浮层）。</summary>
    public void Notify(string message, ToastKind kind = ToastKind.Warning) => OnUserNotice(message, kind);

    private async Task<DockItemViewModel> CreateItemAsync(DockItem model)
    {
        var item = new DockItemViewModel(this, model.Id, model.DisplayName, model.TargetPath, model.IsPinned)
        {
            IconSize = IconSize,
            IsValid = TargetExists(model.TargetPath),
            ShowNameBadge = ShouldShowNameBadge(model.TargetPath),
        };

        item.ExecutablePath = await _probe.ResolveExecutablePathAsync(model.TargetPath);
        item.IconSource = string.IsNullOrWhiteSpace(model.IconOverride) ? model.TargetPath : model.IconOverride;
        item.HasIconOverride = !string.IsNullOrWhiteSpace(model.IconOverride);
        item.Icon = await _icons.GetIconAsync(item.IconSource, IconRequestSize());
        return item;
    }

    /// <summary>
    /// 重新问一遍每个固定项的目标还在不在。
    /// 判断放到后台线程：网络盘断的时候 File.Exists 能挂好几秒，而这跟着 2 秒一次的轮询在跑，
    /// 压在 UI 线程上就是整个 Dock 卡住。
    /// </summary>
    private async Task RefreshValidityAsync()
    {
        var items = _pinned.ToArray();
        if (items.Length == 0)
        {
            return;
        }

        var present = await Task.Run(() => items.Select(item => TargetExists(item.TargetPath)).ToArray());

        for (var index = 0; index < items.Length; index++)
        {
            items[index].IsValid = present[index];
        }
    }

    private static bool ShouldShowNameBadge(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (Directory.Exists(path))
        {
            return true;
        }

        if (!File.Exists(path))
        {
            return false;
        }

        var ext = Path.GetExtension(path);
        return !ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".url", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TargetExists(string path)
    {
        try
        {
            return File.Exists(path) || Directory.Exists(path);
        }
        catch (Exception)
        {
            // 路径本身写坏了、盘暂时不可达：都按「不在」处理，让用户看到失效标记而不是异常。
            return false;
        }
    }

    /// <summary>自动取的名字：文件夹（包括盘根）取不到文件名时直接用路径，不能留一个空名字。</summary>
    private static string DisplayNameFor(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileNameWithoutExtension(trimmed);
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    /// <summary>
    /// 运行区对齐当前快照：新开的补上（图标要提取，所以是异步），关掉的整条丢掉。
    /// 已经固定过的应用不进运行区 —— 它的固定项自带运行指示，再来一个是重复。
    /// </summary>
    private async Task SyncRunningSectionAsync()
    {
        var apps = await _probe.SnapshotRunningAppsAsync();
        var nextOrder = new List<string>();

        foreach (var app in apps)
        {
            if (MatchesPinned(app))
            {
                continue;
            }

            if (!_runningPool.TryGetValue(app.ExecutablePath, out var item))
            {
                item = new DockItemViewModel(this, RunningId(app.ExecutablePath), app.DisplayName, app.ExecutablePath, isPinned: false)
                {
                    IconSize = IconSize,
                    ExecutablePath = app.ExecutablePath,
                    IsRunning = true,
                    Icon = await _icons.GetIconAsync(app.ExecutablePath, IconRequestSize()),
                };

                _runningPool[app.ExecutablePath] = item;
                _logger.LogDebug("运行区新增 {Name}：IconSize={Size}", app.DisplayName, item.IconSize);
            }

            item.IsRunning = true;
            item.IsColdStarting = false;
            item.IsHiddenInTray = false;
            item.WindowCount = app.WindowCount;
            item.IsForeground = app.IsForeground;

            nextOrder.Add(app.ExecutablePath);
        }

        foreach (var stale in _runningPool.Keys.Where(key => !nextOrder.Contains(key, StringComparer.OrdinalIgnoreCase)).ToList())
        {
            _runningPool.Remove(stale);
        }

        _runningOrder.Clear();
        _runningOrder.AddRange(nextOrder);

        UpdatePinnedVisualStates(apps);
    }

    /// <summary>
    /// 同步固定项的前后台聚焦、多窗口数量、冷启动脉冲与托盘缩回状态。
    /// 判据直接用现成的快照，不额外 EnumWindows。
    /// </summary>
    private void UpdatePinnedVisualStates(IReadOnlyList<RunningApp> apps)
    {
        var now = Environment.TickCount64;

        foreach (var item in _pinned)
        {
            var path = ExecutableOf(item);
            var windowCount = 0;
            var isForeground = false;

            foreach (var app in apps)
            {
                if (!AppBelongsToPinnedPath(app, path))
                {
                    continue;
                }

                windowCount += Math.Max(1, app.WindowCount);
                isForeground |= app.IsForeground;
            }

            var pulseBudget = string.Equals(Path.GetFileNameWithoutExtension(path), "Weixin", StringComparison.OrdinalIgnoreCase)
                ? WeixinColdStartSuppressionMs
                : ColdStartIndicatorMaxMs;
            var withinPulseWindow = _recentLaunchTicks.TryGetValue(item.Id, out var launchTick)
                                    && now - launchTick < pulseBudget;

            if (windowCount > 0 || !withinPulseWindow)
            {
                item.IsColdStarting = false;
            }
            else if (item.IsColdStarting)
            {
                // 刚刚点击启动的头几秒：即使底层进程刚创建尚未建窗，也先保持启动中态，避免闪烁后立刻变托盘态。
                item.IsRunning = true;
            }

            item.WindowCount = windowCount;
            item.IsForeground = isForeground;
            item.IsHiddenInTray = item.IsRunning && windowCount == 0 && !item.IsColdStarting;
        }
    }

    private static string RunningId(string executablePath) => $"running:{executablePath}";

    private static readonly HashSet<string> ShellLauncherNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "cmd", "powershell", "pwsh", "conhost", "svchost", "services",
        "taskhostw", "RuntimeBroker", "ApplicationFrameHost", "dllhost", "msiexec",
        "rundll32", "dotnet", "python", "node", "java", "javaw",
    };

    private static readonly Lazy<HashSet<string>> SharedParentDirectories = new(() =>
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in new[]
        {
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.System,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonProgramFiles,
            Environment.SpecialFolder.CommonProgramFilesX86,
            Environment.SpecialFolder.DesktopDirectory,
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolder.UserProfile,
        })
        {
            var path = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(path))
            {
                set.Add(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
        }

        return set;
    });

    /// <summary>
    /// 运行中的应用是不是已经有固定项了（支持本身路径匹配，以及同安装目录下派生的辅助子进程，如 Steam → steamwebhelper.exe）。
    /// </summary>
    private bool MatchesPinned(RunningApp app)
    {
        foreach (var item in _pinned)
        {
            if (AppBelongsToPinnedPath(app, ExecutableOf(item)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool AppBelongsToPinnedPath(RunningApp app, string pinnedExecutable)
    {
        if (SameApp(app.ExecutablePath, pinnedExecutable))
        {
            return true;
        }

        if (app.AncestorPaths is null || app.AncestorPaths.Count == 0)
        {
            return false;
        }

        foreach (var ancestor in app.AncestorPaths)
        {
            if (SameApp(ancestor, pinnedExecutable) && IsSameAppHierarchy(ancestor, app.ExecutablePath))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 判断有窗子进程是不是祖先启动器同一套应用下的内部宿主进程（排除系统壳启动器和游戏库目录）。
    /// </summary>
    public static bool IsSameAppHierarchy(string ancestorPath, string childPath)
    {
        if (string.IsNullOrWhiteSpace(ancestorPath) || string.IsNullOrWhiteSpace(childPath))
        {
            return false;
        }

        var ancestorName = Path.GetFileNameWithoutExtension(ancestorPath);
        if (ShellLauncherNames.Contains(ancestorName))
        {
            return false;
        }

        var ancestorDir = Path.GetDirectoryName(ancestorPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var childDir = Path.GetDirectoryName(childPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(ancestorDir) || string.IsNullOrWhiteSpace(childDir))
        {
            return false;
        }

        var root = Path.GetPathRoot(ancestorDir)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(ancestorDir, root, StringComparison.OrdinalIgnoreCase)
            || SharedParentDirectories.Value.Contains(ancestorDir))
        {
            return false;
        }

        // Steam 游戏装在 steamapps 下，应该算独立运行项而不是并进 Steam 启动器本身。
        if (childDir.Contains(@"\steamapps\", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.Equals(childDir, ancestorDir, StringComparison.OrdinalIgnoreCase)
               || childDir.StartsWith(ancestorDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 运行中的应用是不是已经有固定项了。先比完整路径，再退回比 exe 文件名 ——
    /// Store 应用和「带版本目录」的应用（如 …\.qoder-versions\0.5.14\App.exe）升级后路径会变，
    /// 只比路径的话固定项旁边会再冒出一个一模一样的运行图标。
    /// </summary>
    private bool MatchesPinned(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return false;
        }

        foreach (var item in _pinned)
        {
            if (SameApp(ExecutableOf(item), executablePath))
            {
                return true;
            }
        }

        return false;
    }

    private static bool SameApp(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var leftStem = DeskMate.Core.Services.WindowService.ResolveProcessNameAlias(Path.GetFileNameWithoutExtension(left));
        var rightStem = DeskMate.Core.Services.WindowService.ResolveProcessNameAlias(Path.GetFileNameWithoutExtension(right));
        return leftStem.Length > 0
            && string.Equals(leftStem, rightStem, StringComparison.OrdinalIgnoreCase);
    }

    private (List<DockItemViewModel> Items, int PinnedStartIndex, bool HasRunningItems) BuildDesiredOrder()
    {
        var desired = new List<DockItemViewModel>(_pinned.Count + _runningOrder.Count + 1);

        // 音乐控件：固定占从左往右第一个 Item 槽位（启动台、文件夹按钮之后）。
        if (MusicWidgetEnabled)
        {
            desired.Add(EnsureMusicItem());
        }

        // 临时运行区在左（紧邻音乐控件）：开着窗口但未固定的应用排在这里。
        var runningBefore = desired.Count;
        foreach (var key in _runningOrder)
        {
            if (!MatchesPinned(key) && _runningPool.TryGetValue(key, out var item))
            {
                desired.Add(item);
            }
        }

        var hasRunningItems = desired.Count > runningBefore;
        var pinnedStartIndex = desired.Count;

        // 固定区在右：与运行区之间用一条分隔线隔开。
        desired.AddRange(_pinned);

        return (desired, pinnedStartIndex, hasRunningItems);
    }

    /// <summary>
    /// 把 Items 对齐到目标顺序。刻意逐个 Move/Insert 而不是 Clear 重建：
    /// 轮询每两秒一次，整体重建会让容器全部重新生成，鼠标正停在上面时会闪、拖拽也会断。
    /// </summary>
    private void RebuildItems()
    {
        var (desired, pinnedStartIndex, hasRunningItems) = BuildDesiredOrder();

        // 尺寸以这里的一份为准。运行区条目是按 exe 路径缓存的，万一某一条是在 IconSize
        // 还是默认值（44）的时候建的（实测 FlClash 就是），之后没有任何一步会把它改回来，
        // 它在 Dock 上就永远比旁边大一圈 —— 用户看到的「打开应用后图标变大、关掉也不缩回」的另一半。
        foreach (var item in desired)
        {
            item.IconSize = IconSize;
        }

        for (var index = 0; index < desired.Count; index++)
        {
            if (index < Items.Count && ReferenceEquals(Items[index], desired[index]))
            {
                continue;
            }

            var current = Items.IndexOf(desired[index]);
            if (current >= 0)
            {
                Items.Move(current, index);
            }
            else
            {
                Items.Insert(Math.Min(index, Items.Count), desired[index]);
            }
        }

        while (Items.Count > desired.Count)
        {
            Items.RemoveAt(Items.Count - 1);
        }

        ApplySeparators(pinnedStartIndex, hasRunningItems);
    }

    /// <summary>运行区与固定区之间画一条分隔线，放在首个固定项之前。</summary>
    private void ApplySeparators(int pinnedStartIndex, bool hasRunningItems)
    {
        for (var index = 0; index < Items.Count; index++)
        {
            Items[index].ShowSeparator = hasRunningItems && index == pinnedStartIndex;
        }
    }

    /// <summary>音乐控件单击：暂停 / 播放切换（命令转发给 SMTC 监听器）。</summary>
    public Task ToggleMusicAsync() => _media.ToggleAsync();

    /// <summary>音乐控件滚轮：向上上一首、向下下一首。</summary>
    public Task SkipMusic(int delta) => delta > 0 ? _media.PreviousAsync() : _media.NextAsync();

    /// <summary>音乐控件实例：常驻单例，重建 desired 时插回原位，避免闪烁。</summary>
    private DockItemViewModel EnsureMusicItem()
    {
        if (_musicItem is null)
        {
            _musicItem = new DockItemViewModel(this, MusicItemId, "音乐", targetPath: "", isPinned: false)
            {
                IsMusicWidget = true,
                IconSize = IconSize,
                Icon = GetMusicPlaceholder(),
            };
        }

        _musicItem.IconSize = IconSize;
        return _musicItem;
    }

    /// <summary>SMTC 摘要变化（WinRT 线程回调）：调度回 UI 线程再改图标。</summary>
    private void OnMusicChanged(MusicNowPlaying? playing) => _dispatcher.BeginInvoke(() => UpdateMusicItem(playing));

    /// <summary>
    /// 把「正在播放」刷到音乐控件上：封面优先，没有封面退化成音符。
    /// <para>
    /// 封面与桌面小组件走同一条路：网易云的 SMTC 缩略图要等播放器推送，切歌瞬间拿到的还是上一首；
    /// 内存里的 playingList/fmPlay 带着当下这首歌的专辑封面地址，用 <see cref="CoverDownloader"/>
    /// 直接下载它，比等 SMTC 推送快得多。SMTC 随后到达的旧图也不会盖回来。
    /// </para>
    /// </summary>
    private void UpdateMusicItem(MusicNowPlaying? playing)
    {
        var item = EnsureMusicItem();
        _musicPlaying = playing;

        if (playing is null)
        {
            CancelMusicCoverLoad();
            _musicCoverTimer.Stop();
            _musicTrackKey = string.Empty;
            item.Icon = GetMusicPlaceholder();
            item.MusicTooltip = "音乐控件 · 有播放器放歌时会显示封面\n单击：暂停 / 播放 · 滚轮：上一首 / 下一首";
            return;
        }

        var title = playing.Title;
        var artist = playing.Artist;
        var coverUrl = string.Empty;
        var usedMemoryTrack = false;

        // 网易云的 SMTC 在切歌后要过一会儿才更新标题/封面；内存里的曲目是当下就变的。
        if (IsNeteaseSource(playing.SourceAppId) && _neteaseProbe.TryGetNowPlaying(playing.Title, out var memoryTrack))
        {
            coverUrl = memoryTrack.CoverUrl;
            if (!string.IsNullOrWhiteSpace(memoryTrack.Title))
            {
                usedMemoryTrack = !string.Equals(memoryTrack.Title, playing.Title, StringComparison.Ordinal)
                                  || !string.Equals(memoryTrack.Artists, playing.Artist, StringComparison.Ordinal);
                title = memoryTrack.Title;
                artist = memoryTrack.Artists;
            }
        }

        var key = title + "|" + artist;
        _musicTrackKey = key;

        if (coverUrl.Length > 0 && _musicUrlCoverCache.TryGetValue(coverUrl, out var urlCover))
        {
            item.Icon = urlCover;
        }
        else if (!usedMemoryTrack || coverUrl.Length == 0)
        {
            // 内存里已经是新歌、但封面地址还没下来时，先留着旧封面，别拿 SMTC 的上一首缩略图顶上。
            item.Icon = ResolveSmtcCover(playing, key);
        }

        item.MusicTooltip = $"{(playing.IsPlaying ? "正在播放" : "已暂停")}：{title}"
                            + (string.IsNullOrWhiteSpace(artist) ? string.Empty : $" - {artist}")
                            + "\n单击：暂停 / 播放 · 滚轮：上一首 / 下一首";

        if (coverUrl.Length > 0 && !_musicUrlCoverCache.ContainsKey(coverUrl))
        {
            StartMusicCoverLoad(coverUrl, key);
        }

        // 网易云才需要按秒补：别的播放器 SMTC 给的就是当下的封面。
        if (IsNeteaseSource(playing.SourceAppId))
        {
            if (!_musicCoverTimer.IsEnabled)
            {
                _musicCoverTimer.Start();
            }
        }
        else
        {
            _musicCoverTimer.Stop();
        }

        _logger.LogInformation(
            "音乐控件已更新：{Title}，封面={CoverSource}，缓存数={Count}",
            title, coverUrl.Length > 0 ? "元数据地址" : "SMTC 缩略图", _musicUrlCoverCache.Count);
    }

    /// <summary>SMTC 缩略图那条路：按「标题|歌手」缓存，同一首歌来回切不必反复解码。</summary>
    private BitmapSource ResolveSmtcCover(MusicNowPlaying playing, string key)
    {
        if (_musicCoverCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var cover = CoverImage.Decode(playing.Cover) ?? GetMusicPlaceholder();
        _musicCoverCache[key] = cover;
        if (_musicCoverCache.Count > 32)
        {
            // 缓存只用于避免同一首歌反复解码，攒多了直接清空重新解，不值得做 LRU。
            _musicCoverCache.Clear();
            _musicCoverCache[key] = cover;
        }

        return cover;
    }

    /// <summary>
    /// 封面心跳：SMTC 事件已把歌报上来，但当时网易云内存还没挂上/还没写新曲目，
    /// 这里按秒补读一次地址；地址到手就下载，已经下过的直接换上。
    /// </summary>
    private void SyncMusicCoverFromMetadata()
    {
        if (_musicPlaying is not { } playing || !IsNeteaseSource(playing.SourceAppId))
        {
            _musicCoverTimer.Stop();
            return;
        }

        if (!_neteaseProbe.TryGetNowPlaying(playing.Title, out var track)
            || string.IsNullOrWhiteSpace(track.CoverUrl))
        {
            return;
        }

        if (_musicUrlCoverCache.TryGetValue(track.CoverUrl, out var cached))
        {
            if (!ReferenceEquals(_musicItem?.Icon, cached))
            {
                EnsureMusicItem().Icon = cached;
            }

            return;
        }

        // 这张已经在下载路上：等它回来，别每秒重开一遍。
        if (string.Equals(track.CoverUrl, _musicCoverUrl, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        UpdateMusicItem(playing);
    }

    /// <summary>下载元数据里的封面地址；回来时已经切歌就丢弃（与小组件同一套守卫）。</summary>
    private void StartMusicCoverLoad(string url, string trackKey)
    {
        CancelMusicCoverLoad();
        var cts = new CancellationTokenSource();
        _musicCoverCts = cts;
        _musicCoverUrl = url;

        _ = Task.Run(async () =>
        {
            byte[]? bytes;
            try
            {
                bytes = await CoverDownloader.DownloadAsync(url, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (bytes is null || cts.IsCancellationRequested)
            {
                // 下不到就这一首先用 SMTC 的图：地址留在原处，心跳不再每秒重下一次
                // （小组件也是「一首歌只试一次」，换歌才重新开始）。
                return;
            }

            _ = _dispatcher.BeginInvoke(() =>
            {
                if (cts.IsCancellationRequested
                    || !string.Equals(trackKey, _musicTrackKey, StringComparison.Ordinal))
                {
                    return;
                }

                var decoded = CoverImage.Decode(bytes);
                if (decoded is null)
                {
                    return;
                }

                if (_musicUrlCoverCache.Count > 32)
                {
                    _musicUrlCoverCache.Clear();
                }

                _musicUrlCoverCache[url] = decoded;
                EnsureMusicItem().Icon = decoded;
                _logger.LogDebug("Dock 封面已由元数据地址更新：{Bytes}B", bytes.Length);
            });
        });
    }

    private void CancelMusicCoverLoad()
    {
        var cts = _musicCoverCts;
        _musicCoverCts = null;
        _musicCoverUrl = string.Empty;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (Exception)
        {
            // 已经在别处释放过：忽略。
        }

        cts.Dispose();
    }

    private static bool IsNeteaseSource(string sourceAppId)
        => sourceAppId.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase);

    /// <summary>没有媒体会话时的默认音符图标（48px，随 Dock 图标统一缩放）。</summary>
    private BitmapSource GetMusicPlaceholder()
    {
        if (_musicPlaceholder is not null)
        {
            return _musicPlaceholder;
        }

        const double size = 48;
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            var text = new FormattedText(
                "\u266B",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI Symbol"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                size * 0.6,
                new SolidColorBrush(Color.FromArgb(210, 0x9A, 0xA3, 0xAD)),
                1.25);
            context.DrawText(text, new Point((size - text.Width) / 2, (size - text.Height) / 2));
        }

        var bitmap = new RenderTargetBitmap((int)size, (int)size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        _musicPlaceholder = bitmap;
        return bitmap;
    }

    private async void OnPollTick(object? sender, EventArgs e) => await RunGuardedRefreshAsync();

    private DockItemViewModel? Find(string id) => Items.FirstOrDefault(item => item.Id == id);

    private void RenumberOrders()
    {
        var ordered = _config.Current.DockItems.OrderBy(item => item.Order).ToList();
        for (var position = 0; position < ordered.Count; position++)
        {
            ordered[position].Order = position;
        }
    }

    /// <summary>
    /// 落盘，失败就说清楚并退回改动前的状态。
    /// <para>
    /// 配置服务在写失败时已经把内存退回磁盘上那份（云盘占用、磁盘满、文件被别的程序锁住都会这样），
    /// 这里再重载一次条目，界面上就不会留着一个根本没存进去的改动 —— 那种「看着删掉了、重启又回来」
    /// 比直接报错更难理解。
    /// </para>
    /// </summary>
    private async Task<bool> SaveOrTellAsync(string failurePrefix)
    {
        try
        {
            await _config.SaveAsync();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Prefix}", failurePrefix);
            OnUserNotice($"{failurePrefix}：{ex.Message}，已退回改动前的样子");
            await LoadAsync();
            return false;
        }
    }

    private void OnUserNotice(string message, ToastKind kind = ToastKind.Error)
        => UserNotice?.Invoke(this, new NoticeEventArgs(message, kind));
}
