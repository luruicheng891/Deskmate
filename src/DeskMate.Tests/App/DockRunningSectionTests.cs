using System.Windows.Media.Imaging;
using DeskMate.App.Services;
using DeskMate.App.ViewModels;
using DeskMate.Core.Interfaces;
using DeskMate.Core.Models;
using DeskMate.Core.Services;
using DeskMate.Core.Services.Media;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeskMate.Tests.App;

/// <summary>
/// Dock 运行区的规则：开着窗口的应用自动排在固定项之前，关掉就消失，已固定的不重复，
/// 并且这些临时项一个都不许写进 config.json。
/// </summary>
public sealed class DockRunningSectionTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly ConfigService _config;
    private readonly FakeProbe _probe = new();
    private readonly FakeWindows _windows = new();
    private readonly DockViewModel _dock;

    /// <summary>DockWindow.xaml 里内容条 Chrome 的上内边距：它和 ShellMargin 的上边一起组成图标头顶的余量。</summary>
    private const double ChromeTopPadding = 6;

    public DockRunningSectionTests()
    {
        _config = new ConfigService(NullLogger<ConfigService>.Instance, _temp.File("config.json"));
        _config.Current.DockItems.Add(new DockItem { DisplayName = "记事本", TargetPath = @"C:\Windows\notepad.exe", Order = 0, IsPinned = true });
        _config.Current.DockItems.Add(new DockItem { DisplayName = "代码", TargetPath = @"C:\VS\Code.exe", Order = 1, IsPinned = true });

        _dock = new DockViewModel(
            _config,
            new FakeIcons(),
            new FakeLauncher(),
            _probe,
            _windows,
            new FakeUsage(),
            new MediaSmtcWatcher(NullLogger<MediaSmtcWatcher>.Instance),
            new NeteasePlaybackProbe(NullLogger<NeteasePlaybackProbe>.Instance),
            NullLogger<DockViewModel>.Instance);
        _dock.MusicWidgetEnabled = false;
    }

    [Fact]
    public async Task RunningApps_SitBeforePinnedOnes_AndNeverReachConfig()
    {
        _probe.Apps.Add(new RunningApp(@"C:\Tools\Alpha\Alpha.exe", "Alpha", new DateTime(2026, 1, 1)));
        _probe.Apps.Add(new RunningApp(@"C:\Tools\Beta\Beta.exe", "Beta", new DateTime(2026, 1, 2)));

        await _dock.LoadAsync();

        Assert.Equal(
            new[] { "Alpha", "Beta", "记事本", "代码" },
            _dock.Items.Select(item => item.DisplayName).ToArray());
        Assert.Equal(2, _config.Current.DockItems.Count);
    }

    [Fact]
    public async Task AlreadyPinnedApp_IsNotDuplicated()
    {
        _probe.Apps.Add(new RunningApp(@"C:\Windows\notepad.exe", "notepad", new DateTime(2026, 1, 1)));

        await _dock.LoadAsync();

        Assert.Equal(2, _dock.Items.Count);
        Assert.Single(_dock.Items, item => item.DisplayName == "记事本");
        Assert.True(_dock.Items[0].IsRunning);
    }

    [Fact]
    public async Task PinnedApp_WithChangedInstallPath_IsNotDuplicated()
    {
        // Store 应用升级后安装目录带版本号，固定项里的旧路径和运行中的新路径对不上。
        // 只看完整路径的话，固定项旁边会再冒出一个一模一样的运行图标。
        _probe.Apps.Add(new RunningApp(
            @"C:\Program Files\WindowsApps\Microsoft.WindowsNotepad_11.2609.11.0_x64__8wekyb3d8bbwe\Notepad\Notepad.exe",
            "notepad",
            new DateTime(2026, 1, 1)));

        await _dock.LoadAsync();

        Assert.Equal(2, _dock.Items.Count);
        Assert.Single(_dock.Items, item => item.DisplayName == "记事本");
        Assert.True(_dock.Items[0].IsRunning);
    }

    [Fact]
    public async Task CloseCommand_TellsTheUserHowManyWindowsItClosed()
    {
        _probe.Apps.Add(new RunningApp(@"C:\Tools\Alpha\Alpha.exe", "Alpha", new DateTime(2026, 1, 1)));
        await _dock.LoadAsync();

        var item = _dock.Items.Single(entry => entry.DisplayName == "Alpha");
        Assert.Equal(System.Windows.Visibility.Visible, item.CloseVisibility);

        string? notice = null;
        _dock.UserNotice += (_, args) => notice = args.Message;

        // 只回一句「已关闭」等于没说：几个窗口被关掉用户是不知道的，误判成"没反应"会连点。
        _windows.WindowsPerClose = 2;
        await item.CloseCommand.ExecuteAsync(null);

        Assert.Equal([@"C:\Tools\Alpha\Alpha.exe"], _windows.ClosedPaths);
        Assert.Contains("2 个窗口", notice);
    }

    [Fact]
    public async Task CloseCommand_ExplainsWhyNothingHappened_ForTrayOnlyApps()
    {
        _probe.Apps.Add(new RunningApp(@"C:\Tools\Alpha\Alpha.exe", "Alpha", new DateTime(2026, 1, 1)));
        await _dock.LoadAsync();

        var item = _dock.Items.Single(entry => entry.DisplayName == "Alpha");
        string? notice = null;
        _dock.UserNotice += (_, args) => notice = args.Message;

        // 一个窗口都关不掉（缩在托盘里）时不能沉默，否则用户只会认为右键菜单坏了。
        _windows.WindowsPerClose = 0;
        await item.CloseCommand.ExecuteAsync(null);

        Assert.Contains("没有可关闭的窗口", notice);
    }

    [Fact]
    public async Task ClosedApp_DisappearsOnTheNextRefresh()
    {
        _probe.Apps.Add(new RunningApp(@"C:\Tools\Alpha\Alpha.exe", "Alpha", new DateTime(2026, 1, 1)));
        await _dock.LoadAsync();
        Assert.Contains(_dock.Items, item => item.DisplayName == "Alpha");

        _probe.Apps.Clear();
        await _dock.RefreshRunningStateAsync();

        Assert.Equal(new[] { "记事本", "代码" }, _dock.Items.Select(item => item.DisplayName).ToArray());
    }

    [Fact]
    public async Task Separator_LandsOnTheFirstPinnedItem()
    {
        _probe.Apps.Add(new RunningApp(@"C:\Tools\Alpha\Alpha.exe", "Alpha", new DateTime(2026, 1, 1)));

        await _dock.LoadAsync();

        Assert.False(_dock.Items[0].ShowSeparator);
        Assert.True(_dock.Items[1].ShowSeparator);
        Assert.Equal("记事本", _dock.Items[1].DisplayName);
    }

    [Fact]
    public async Task NoRunningApps_LeavesNoSeparator()
    {
        await _dock.LoadAsync();

        Assert.All(_dock.Items, item => Assert.False(item.ShowSeparator));
    }

    [Fact]
    public async Task PinItem_MovesItIntoThePinnedSectionWithoutDuplicating()
    {
        var app = new RunningApp(@"C:\Tools\Alpha\Alpha.exe", "Alpha", new DateTime(2026, 1, 1));
        _probe.Apps.Add(app);
        await _dock.LoadAsync();

        await _dock.PinItemAsync($"running:{app.ExecutablePath}");

        Assert.Contains(_config.Current.DockItems, item => item.TargetPath == app.ExecutablePath);
        Assert.Single(_dock.Items, item => item.DisplayName == "Alpha");
        Assert.True(_dock.Items[^1].IsPinned);
    }

    [Fact]
    public async Task Reorder_IgnoresRunningIdsAndKeepsThemInTheFront()
    {
        _probe.Apps.Add(new RunningApp(@"C:\Tools\Alpha\Alpha.exe", "Alpha", new DateTime(2026, 1, 1)));
        await _dock.LoadAsync();

        // 用户把「代码」拖到「记事本」前面；列表里还夹着运行区的 Alpha。
        await _dock.ReorderAsync(["running:C:\\Tools\\Alpha\\Alpha.exe", _config.Current.DockItems[1].Id, _config.Current.DockItems[0].Id]);

        Assert.Equal(
            new[] { "Alpha", "代码", "记事本" },
            _dock.Items.Select(item => item.DisplayName).ToArray());
        Assert.Equal(
            new[] { @"C:\VS\Code.exe", @"C:\Windows\notepad.exe" },
            _config.Current.DockItems.OrderBy(item => item.Order).Select(item => item.TargetPath).ToArray());
    }

    /// <summary>
    /// 关掉一个应用：窗口没了的那一刻进程通常还在退。指示点不能干等下一轮补刷 ——
    /// Dock 要主动要求「这些进程退了叫我」，退的那一刻就把灯合上。
    /// </summary>
    [Fact]
    public async Task RunningWithoutWindow_IsWatchedForProcessExit()
    {
        _probe.ExtraNames.Add("notepad");

        await _dock.LoadAsync();

        var item = _dock.Items.Single(entry => entry.DisplayName == "记事本");
        Assert.True(item.IsRunning);
        Assert.True(item.IsHiddenInTray);
        Assert.Contains("notepad", _probe.Watched);
    }

    /// <summary>名单没变就不该重挂：否则每 2 秒一次轮询都要重新开一批进程句柄。</summary>
    [Fact]
    public async Task SameSuspects_KeepTheOneExitWatchAlreadyAttached()
    {
        _probe.ExtraNames.Add("notepad");
        await _dock.LoadAsync();

        await _dock.RefreshRunningStateAsync();
        await _dock.RefreshRunningStateAsync();

        Assert.Equal(1, _probe.WatchTimes);
    }

    /// <summary>
    /// 进程退了立刻改图标，不等任何一轮定时补刷 —— 这正是用户报的「关了应用，图标还亮着一秒多」。
    /// </summary>
    [Fact]
    public async Task ProcessExit_DimsTheLightRightAway()
    {
        _probe.ExtraNames.Add("notepad");
        await _dock.LoadAsync();

        var item = _dock.Items.Single(entry => entry.DisplayName == "记事本");
        Assert.True(item.IsRunning);
        Assert.NotNull(_probe.ExitCallback); // 退出通知真的挂在了这个进程上

        // 系统那边：进程没了，挂在那儿的回调就该响；它触发的正是 ProcessesExitedAsync 这一句。
        _probe.ExtraNames.Clear();
        await _dock.ProcessesExitedAsync();

        Assert.False(item.IsRunning);
        Assert.False(item.IsHiddenInTray);
        Assert.Empty(_probe.Watched);
        Assert.Equal(1, _probe.ReleasedTimes);
    }

    /// <summary>停止跟踪（隐藏 Dock、开始拖拽）时不能把别人的进程句柄攥在手里不放。</summary>
    [Fact]
    public async Task StoppedTracking_ReleasesTheExitWatch()
    {
        _probe.ExtraNames.Add("notepad");
        await _dock.LoadAsync();
        _dock.StartRunningPolling();

        Assert.Single(_probe.Watched);

        _dock.StopRunningPolling();

        Assert.Equal(1, _probe.ReleasedTimes);
    }

    /// <summary>
    /// 悬停放大是底对齐向上长的，窗口按布局尺寸裁内容：
    /// 图标头顶够不够那一截生长量，取决于外壳上边距 + 内容条上内边距（XAML 里写的 6）。
    /// 这一条钉住「调大图标不许被裁头」，边距绑错或余量算错都会在这里露出来。
    /// </summary>
    [Theory]
    [InlineData(AppConfig.DockIconSizeMin)]
    [InlineData(AppConfig.DockIconSizeMedium)]
    [InlineData(AppConfig.DockIconSizeMax)]
    public async Task HoverGrowth_AlwaysFitsInsideTheRoomAboveTheIcon(int size)
    {
        _config.Current.DockIconSize = size;
        await _dock.LoadAsync();

        Assert.True(
            _dock.ShellMargin.Top + ChromeTopPadding >= _dock.HoverGrowth,
            $"边长 {size}：头顶只有 {_dock.ShellMargin.Top + ChromeTopPadding:F1}，悬停要向上长 {_dock.HoverGrowth:F1}");
    }

    /// <summary>竖着贴边时向上生长落在条内（顶多压到上一个图标），不需要额外余量，条子不该凭空变宽。</summary>
    [Fact]
    public async Task VerticalDock_KeepsThePlainMargin()
    {
        _config.Current.DockIconSize = AppConfig.DockIconSizeMax;
        await _dock.LoadAsync();

        _dock.IsVertical = true;

        Assert.Equal(8, _dock.ShellMargin.Top);
    }

    /// <summary>出厂默认就是设置页「中」那一档，两边对不上时用户看到的默认大小和按钮高亮会各说一套。</summary>
    [Fact]
    public void DefaultIconSize_IsTheMediumPreset()
    {
        Assert.Equal(AppConfig.DockIconSizeMedium, new AppConfig().DockIconSize);
        Assert.Equal(44, AppConfig.DockIconSizeMedium);
    }

    [Fact]
    public async Task DockLaunch_CallsSummonFromTray_EvenBeforePollingMarksItemRunning_AndDoesNotLaunchSecondProcess()
    {
        var exe = _temp.File("MyTrayApp.exe");
        await File.WriteAllTextAsync(exe, string.Empty);

        var config = new ConfigService(NullLogger<ConfigService>.Instance, _temp.File("tray-config.json"));
        config.Current.DockItems.Add(new DockItem
        {
            Id = "tray-1",
            DisplayName = "我的托盘应用",
            TargetPath = exe,
            Order = 0,
            IsPinned = true,
        });

        var launcher = new FakeLauncher();
        var probe = new FakeProbe();
        var windows = new FakeWindows { SummonResult = true, RestoreResult = true };
        var dock = new DockViewModel(
            config,
            new FakeIcons(),
            launcher,
            probe,
            windows,
            new FakeUsage(),
            new MediaSmtcWatcher(NullLogger<MediaSmtcWatcher>.Instance),
            new NeteasePlaybackProbe(NullLogger<NeteasePlaybackProbe>.Instance),
            NullLogger<DockViewModel>.Instance)
        {
            MusicWidgetEnabled = false,
        };

        await dock.LoadAsync();
        var item = Assert.Single(dock.Items);
        Assert.False(item.IsRunning);

        await dock.LaunchItemAsync("tray-1");

        Assert.Equal(new[] { "SwitchTo", "SummonFromTray" }, windows.CallLog);
        Assert.Empty(launcher.LaunchedPaths);
        Assert.True(item.IsRunning);
    }

    [Fact]
    public async Task DockLaunch_SuppressesDuplicateLaunch_WhileNewlyStartedProcessIsStillColdStarting()
    {
        var exe = _temp.File("MyColdApp.exe");
        await File.WriteAllTextAsync(exe, string.Empty);

        var config = new ConfigService(NullLogger<ConfigService>.Instance, _temp.File("cold-config.json"));
        config.Current.DockItems.Add(new DockItem
        {
            Id = "cold-1",
            DisplayName = "冷启动应用",
            TargetPath = exe,
            Order = 0,
            IsPinned = true,
        });

        var launcher = new FakeLauncher();
        var probe = new FakeProbe();
        var windows = new FakeWindows();
        var dock = new DockViewModel(
            config,
            new FakeIcons(),
            launcher,
            probe,
            windows,
            new FakeUsage(),
            new MediaSmtcWatcher(NullLogger<MediaSmtcWatcher>.Instance),
            new NeteasePlaybackProbe(NullLogger<NeteasePlaybackProbe>.Instance),
            NullLogger<DockViewModel>.Instance)
        {
            MusicWidgetEnabled = false,
        };

        await dock.LoadAsync();

        // 第一次点击：正常交给系统启动
        await dock.LaunchItemAsync("cold-1");
        Assert.Single(launcher.LaunchedPaths);

        // 模拟进程已起但尚未建出窗口（冷启动中），用户立刻再次点击
        probe.ExtraNames.Add("MyColdApp");
        await dock.LaunchItemAsync("cold-1");

        Assert.Single(launcher.LaunchedPaths);
        Assert.Equal(DockIndicatorKind.ColdStarting, dock.Items[0].IndicatorKind);
        Assert.Contains("正在启动中", dock.Items[0].TooltipText);

        // 窗口就位并获焦后：冷启动态自动退出，切换为前台活动应用态
        probe.Apps.Add(new RunningApp(exe, "冷启动应用", DateTime.UtcNow, WindowCount: 1, IsForeground: true));
        await dock.RefreshRunningStateAsync(checkPathsOnDisk: false);

        Assert.False(dock.Items[0].IsColdStarting);
        Assert.Equal(DockIndicatorKind.Foreground, dock.Items[0].IndicatorKind);
        Assert.Contains("当前活动应用", dock.Items[0].TooltipText);
    }

    [Fact]
    public async Task IndicatorKind_DistinguishesOpenMultiWindowForegroundAndTrayHidden()
    {
        _probe.Apps.Add(new RunningApp(@"C:\Windows\notepad.exe", "notepad", new DateTime(2026, 1, 1), WindowCount: 1, IsForeground: false));
        _probe.Apps.Add(new RunningApp(@"C:\VS\Code.exe", "Code", new DateTime(2026, 1, 2), WindowCount: 3, IsForeground: false));
        _probe.Apps.Add(new RunningApp(@"C:\Tools\Alpha\Alpha.exe", "Alpha", new DateTime(2026, 1, 3), WindowCount: 1, IsForeground: true));

        await _dock.LoadAsync();

        var notepad = _dock.Items.Single(entry => entry.DisplayName == "记事本");
        var code = _dock.Items.Single(entry => entry.DisplayName == "代码");
        var alpha = _dock.Items.Single(entry => entry.DisplayName == "Alpha");
        code.IsValid = true;

        Assert.Equal(DockIndicatorKind.Open, notepad.IndicatorKind);
        Assert.Equal(DockIndicatorKind.MultiWindow, code.IndicatorKind);
        Assert.Equal(DockIndicatorKind.Foreground, alpha.IndicatorKind);
        Assert.Contains("3 个窗口", code.TooltipText);

        // 记事本窗口全部关闭但进程仍在（缩回托盘）
        _probe.Apps.RemoveAll(app => app.ExecutablePath.EndsWith("notepad.exe", StringComparison.OrdinalIgnoreCase));
        _probe.ExtraNames.Add("notepad");
        await _dock.RefreshRunningStateAsync(checkPathsOnDisk: false);

        Assert.Equal(DockIndicatorKind.TrayHidden, notepad.IndicatorKind);
        Assert.Contains("缩回了托盘", notepad.TooltipText);
    }

    [Fact]
    public async Task DockPosition_StaysInSyncWithIsVertical()
    {
        _config.Current.DockPosition = "Right";
        await _dock.LoadAsync();

        Assert.Equal("Right", _dock.DockPosition);
        Assert.True(_dock.IsVertical);

        _dock.IsVertical = false;
        Assert.Equal("Bottom", _dock.DockPosition);
    }

    [Fact]
    public async Task LauncherChildHelperProcess_DoesNotDuplicatePinnedApp_AndUpdatesPinnedState()
    {
        _config.Current.DockItems.Add(new DockItem
        {
            DisplayName = "Steam",
            TargetPath = @"D:\Steam\Steam.exe",
            Order = 2,
            IsPinned = true,
        });

        _probe.ExtraNames.Add("steam");
        _probe.Apps.Add(new RunningApp(
            @"D:\Steam\bin\cef\cef.win64\steamwebhelper.exe",
            "Steam Client WebHelper",
            new DateTime(2026, 1, 1),
            WindowCount: 1,
            IsForeground: true,
            AncestorPaths: [@"D:\Steam\Steam.exe"]));

        await _dock.LoadAsync();

        Assert.Single(_dock.Items, item => item.DisplayName == "Steam");
        Assert.DoesNotContain(_dock.Items, item => item.DisplayName == "Steam Client WebHelper");

        var steam = _dock.Items.Single(item => item.DisplayName == "Steam");
        Assert.True(steam.IsRunning);
        Assert.False(steam.IsHiddenInTray);
        Assert.Equal(DockIndicatorKind.Foreground, steam.IndicatorKind);
    }

    [Fact]
    public async Task SteamGameLaunchedUnderSteamApps_StillAppearsInRunningSection()
    {
        _config.Current.DockItems.Add(new DockItem
        {
            DisplayName = "Steam",
            TargetPath = @"D:\Steam\Steam.exe",
            Order = 2,
            IsPinned = true,
        });

        _probe.Apps.Add(new RunningApp(
            @"D:\Steam\steamapps\common\MyGame\Game.exe",
            "MyGame",
            new DateTime(2026, 1, 1),
            WindowCount: 1,
            IsForeground: true,
            AncestorPaths: [@"D:\Steam\Steam.exe"]));

        await _dock.LoadAsync();

        Assert.Contains(_dock.Items, item => item.DisplayName == "MyGame" && !item.IsPinned);
    }

    public void Dispose() => _temp.Dispose();

    private sealed class FakeProbe : IProcessProbeService
    {
        /// <summary>当前开着窗口的应用（运行区与「有没有窗口」的判据都来自它）。</summary>
        public List<RunningApp> Apps { get; } = new();

        /// <summary>
        /// 除了「有窗口的应用」之外还有哪些进程活着：摆「进程在、窗口没了」这种状态用，
        /// 也就是刚关掉正在退场的应用、以及缩回托盘的应用。
        /// </summary>
        public List<string> ExtraNames { get; } = new();

        /// <summary>此刻还挂着的监视分别盯了哪些进程名（Dispose 掉的就从这份里消失）。</summary>
        public List<string> Watched => _liveWatches.SelectMany(watch => watch.Names).ToList();

        /// <summary>连同那份名单一起给回来的「进程退了就叫我」回调；测试靠它模拟进程真的退了。</summary>
        public Action? ExitCallback { get; private set; }

        /// <summary>挂过几遍监视：名单没变时不该重挂，否则内核句柄跟着轮询次数一起涨。</summary>
        public int WatchTimes { get; private set; }

        /// <summary>已经 Dispose 掉几份监视。</summary>
        public int ReleasedTimes { get; private set; }

        private readonly List<ExitWatch> _liveWatches = new();

        public Task<string> ResolveExecutablePathAsync(string path) => Task.FromResult(path);

        public Task<IReadOnlySet<string>> SnapshotRunningNamesAsync() => Task.FromResult<IReadOnlySet<string>>(
            Apps.Select(app => Path.GetFileNameWithoutExtension(app.ExecutablePath))
                .Concat(ExtraNames)
                .ToHashSet(StringComparer.OrdinalIgnoreCase));

        public bool IsRunning(string executablePath, IReadOnlySet<string> runningNames)
            => runningNames.Contains(Path.GetFileNameWithoutExtension(executablePath));

        public Task<IReadOnlyList<RunningApp>> SnapshotRunningAppsAsync() => Task.FromResult<IReadOnlyList<RunningApp>>(Apps.ToList());

        public IDisposable WatchProcessExits(IEnumerable<string> processNames, Action onExit)
        {
            ExitCallback = onExit;
            WatchTimes++;

            var watch = new ExitWatch(this, processNames.ToList());
            _liveWatches.Add(watch);
            return watch;
        }

        private sealed class ExitWatch(FakeProbe owner, List<string> names) : IDisposable
        {
            public List<string> Names { get; } = names;

            public void Dispose()
            {
                _ = owner._liveWatches.Remove(this);
                owner.ReleasedTimes++;
            }
        }
    }

    private sealed class FakeIcons : IIconService
    {
        public Task<BitmapSource?> GetIconAsync(string path, int size = 64) => Task.FromResult<BitmapSource?>(null);

        public Task<BitmapSource?> GetTypeIconAsync(string path, bool isDirectory, int size = 32) => Task.FromResult<BitmapSource?>(null);

        public void ClearCache()
        {
        }
    }

    private sealed class FakeLauncher : IAppLauncherService
    {
        public List<string> LaunchedPaths { get; } = [];

        public void Launch(string path) => LaunchedPaths.Add(path);

        public void OpenInExplorer(string path)
        {
        }

        public void OpenUri(string uri)
        {
        }

        /// <summary>这些替身不关心关联查询，一律回答「有」，让「双击交给系统」那条主路照旧走通。</summary>
        public bool HasDefaultProgram(string path) => true;
    }

    private sealed class FakeWindows : IWindowService
    {
        public List<string> CallLog { get; } = [];

        public bool SwitchResult { get; set; }

        public bool SummonResult { get; set; }

        public bool RestoreResult { get; set; }

        public Task<IReadOnlyList<AppWindowInfo>> GetWindowsAsync(string executablePath)
            => Task.FromResult<IReadOnlyList<AppWindowInfo>>([]);

        public Task<IReadOnlyList<AppWindowInfo>> GetWindowsByProcessNameAsync(string processName)
            => Task.FromResult<IReadOnlyList<AppWindowInfo>>([]);

        public AppWindowInfo? PickClickTarget(IReadOnlyList<AppWindowInfo> windows, nint foregroundHandle) => null;

        public AppWindowInfo? PickRaiseTarget(IReadOnlyList<AppWindowInfo> windows, string? titleHint) => null;

        public Task<bool> SummonFromTrayAsync(string executablePath, string? displayName)
        {
            CallLog.Add("SummonFromTray");
            return Task.FromResult(SummonResult);
        }

        public Task<int> HideBlankHelperWindowsAsync(string processName, nint exceptHandle) => Task.FromResult(0);

        public Task<bool> SwitchToAsync(string executablePath)
        {
            CallLog.Add("SwitchTo");
            return Task.FromResult(SwitchResult);
        }

        public Task<bool> RestoreFromTrayAsync(string executablePath)
        {
            CallLog.Add("RestoreFromTray");
            return Task.FromResult(RestoreResult);
        }

        public bool Activate(AppWindowInfo window) => false;

        public bool Close(AppWindowInfo window) => true;

        /// <summary>记录被「关闭窗口」问过哪个应用，并返回预设的窗口数。</summary>
        public List<string> ClosedPaths { get; } = [];

        public int WindowsPerClose { get; set; }

        public Task<int> CloseAllAsync(string executablePath)
        {
            ClosedPaths.Add(executablePath);
            return Task.FromResult(WindowsPerClose);
        }

        public Task<int> KillAsync(string executablePath)
        {
            return Task.FromResult(0);
        }
    }

    private sealed class FakeUsage : IUsageService
    {
        public void Record(string id)
        {
        }

        public int GetCount(string id) => 0;

        public Task LoadAsync() => Task.CompletedTask;

        public Task SaveAsync() => Task.CompletedTask;

        public int Reset() => 0;
    }
}
