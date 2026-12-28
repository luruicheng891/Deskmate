using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using DeskMate.App.Controls;
using DeskMate.App.Services;
using DeskMate.App.ViewModels;
using DeskMate.App.Views;
using DeskMate.Core.Interfaces;
using DeskMate.Core.Models;
using DeskMate.Core.Services;
using DeskMate.Interop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;

namespace DeskMate.App;

/// <summary>
/// 应用入口：单实例守卫 → 日志 → DI 容器 → 配置载入 → 托盘隐藏窗口 → 窗口协调器。
/// 常驻后台，关闭所有窗口不退出进程（ShutdownMode = OnExplicitShutdown）。
/// </summary>
public partial class App : Application
{
    private const string SingleInstanceMutexName = "DeskMate.SingleInstance.v1";
    private const string SmokeTestFlag = "--smoke-test";
    private const string DebugLogFlag = "--debug";

    /// <summary>看门狗模式：<c>--watchdog &lt;父进程ID&gt; &lt;原始自动隐藏 0/1&gt;</c>。</summary>
    private const string WatchdogFlag = "--watchdog";

    /// <summary>人工排障：还原系统任务栏后直接退出，不建任何窗口。</summary>
    private const string RestoreSystemFlag = "--restore-system";
    private const long LogFileLimitBytes = 5L * 1024 * 1024;

    private Mutex? _instanceLock;
    private ServiceProvider? _container;

    // 自检模式下的异常要变成退出码，不能只留在日志里等人翻。
    private bool _smokeTest;
    private int _smokeTestFailures;

    /// <summary>全局服务定位器，供无法走构造注入的 XAML 生成代码使用。</summary>
    public static IServiceProvider Services { get; private set; } = null!;

    // 启动流程里有若干必须等待的 IO，OnStartup 是事件入口，async void 在这里是正当用法。
    protected override async void OnStartup(StartupEventArgs e)
    {
        // 看门狗 / 手动还原：不占单实例锁、不建窗口，干完就退出。
        if (TryHandleRecoveryMode(e.Args) is { } recovery)
        {
            WellKnownPaths.EnsureDirectories();
            ConfigureLogging();
            await recovery;
            Log.CloseAndFlush();
            Shutdown();
            return;
        }

        _instanceLock = new Mutex(true, SingleInstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            MessageBox.Show("DeskMate 已在运行，请在系统托盘图标上操作。", "DeskMate",
                            MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        base.OnStartup(e);

        WellKnownPaths.EnsureDirectories();
        ConfigureLogging(verbose: e.Args.Contains(DebugLogFlag) || e.Args.Contains(SmokeTestFlag));
        AttachGlobalExceptionHandlers();
        MarkStartup("日志已就绪");

        // 常驻托盘：关掉设置一类的窗口不能带走整个进程。
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        _container = BuildContainer();
        Services = _container;
        MarkStartup("容器已建好");

        var config = _container.GetRequiredService<IConfigService>();
        await config.LoadAsync();
        MarkStartup("配置已载入");
        await _container.GetRequiredService<IUsageService>().LoadAsync();
        _container.GetRequiredService<ThemeService>().ApplyCurrent();
        MarkStartup("主题已套上");

        // 托盘窗口（含 NotifyIcon 与 11 项右键菜单）与全局快捷键宿主都不在首屏关键路径上：
        // 前者排到 Dock 出来后的空闲里建；后者的 0×0 宿主由 HotkeyService 在真的注册快捷键时才建
        // （实测创建一次要 ~200ms 的 WPF Win32 初始化，而 SyncHotkeys 排在 Dock 之后）。
        var shell = _container.GetRequiredService<AppShell>();
        shell.Initialize();
        MarkStartup("外壳已初始化");

        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            _container?.GetRequiredService<TrayWindow>().Show();
        }));

        _smokeTest = e.Args.Contains(SmokeTestFlag);
        if (_smokeTest)
        {
            await RunSmokeTestAsync();
            // 这个计数把「自检断言失败」和「UI 线程未处理异常」记在一起，文案别再写成「未处理异常」——
            // 上次就是它把人带去查一个根本不存在的异常（那次纯粹是滚轮断言自己写错了）。
            Log.Information("冒烟自检结束，失败项 {Count} 个（断言失败与未处理异常合计）", _smokeTestFailures);
            Shutdown(_smokeTestFailures == 0 ? 0 : 1);
            return;
        }

        await shell.ShowWelcomeAsync(auto: true);

        MarkStartup("启动完成");
        Log.Information("DeskMate 启动完成，数据目录 {Root}", WellKnownPaths.Root);
    }

    /// <summary>
    /// 启动耗时的记号。冷启动一直在 1.5~2s，只看「启动完成」一条分不清钱花在哪一段：
    /// 每条都带「进程创建后多久」（含 .NET 宿主与 WPF 初始化）与「进 OnStartup 后多久」两个数。
    /// </summary>
    private static readonly System.Diagnostics.Stopwatch StartupClock = System.Diagnostics.Stopwatch.StartNew();

    private static void MarkStartup(string phase)
    {
        var sinceProcessStart = (DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds;
        Log.Debug("启动阶段 {Phase}：进程起 {SinceStart:F0} ms，OnStartup 后 {Elapsed:F0} ms",
            phase, sinceProcessStart, StartupClock.Elapsed.TotalMilliseconds);
    }

    /// <summary>
    /// 用户点「退出」那一刻的时间戳（<see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>），0 = 不是从托盘菜单退的。
    /// 退出卡顿要分得清是哪一段：点退出 → WPF 关窗口 → OnExit → 进程拆除，各自花了多久。
    /// </summary>
    internal static long ExitRequestedAt;

    protected override void OnExit(ExitEventArgs e)
    {
        var exitWatch = System.Diagnostics.Stopwatch.StartNew();
        var lead = ExitRequestedAt == 0 ? (TimeSpan?)null : System.Diagnostics.Stopwatch.GetElapsedTime(ExitRequestedAt);
        var steps = new List<string>();
        void Step(string name) => steps.Add($"{name} {exitWatch.Elapsed.TotalMilliseconds:F0}ms");

        if (_container is not null)
        {
            // 逆序收尾：先收起界面并解绑事件，再释放钩子，最后让容器处置 STA 线程与统计落盘。
            try
            {
                _container.GetRequiredService<AppShell>().Shutdown();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "退出时收起界面失败");
            }

            Step("界面收尾");
        }

        HotkeyManager.Detach();
        Step("热键摘除");
        Log.Information("DeskMate 退出");

        _container?.Dispose();
        Step("容器释放");

        // 步骤数字是「从 OnExit 进入起的累计毫秒」，相邻两项相减就是该步耗时。
        Log.Information(
            "退出耗时：点退出到 OnExit 进入 {Lead}；OnExit 内累计 {Total:F0} ms（{Steps}）",
            lead is { } l ? $"{l.TotalMilliseconds:F0} ms" : "未知（非托盘菜单退出）",
            exitWatch.Elapsed.TotalMilliseconds,
            string.Join("，", steps));

        Log.CloseAndFlush();
        _instanceLock?.Dispose();

        // OnExit 之后还有进程拆除（托盘图标、原生窗口、非托管资源），日志此时已关，
        // 这一段另写一行到单独的小文件里，用来判断「卡的是 OnExit 之前、之内、还是之后」。
        var requestedAt = ExitRequestedAt;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => WriteProcessExitTiming(requestedAt, exitWatch);

        base.OnExit(e);
    }

    private static void WriteProcessExitTiming(long requestedAt, System.Diagnostics.Stopwatch exitWatch)
    {
        try
        {
            var sinceRequest = requestedAt == 0 ? "未知" : $"{System.Diagnostics.Stopwatch.GetElapsedTime(requestedAt).TotalMilliseconds:F0} ms";
            File.WriteAllText(
                Path.Combine(WellKnownPaths.LogsFolder, "last-exit-timing.txt"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  进程退出事件触发：距点退出 {sinceRequest}；OnExit 结束后又过了 {exitWatch.Elapsed.TotalMilliseconds:F0} ms（含 OnExit 本身）{Environment.NewLine}");
        }
        catch
        {
            // 退出的最后一步，写不进去就算了，不能因此让进程卡住或抛异常。
        }
    }

    /// <summary>
    /// 自检：逐个创建并显示每个窗口，确认 XAML 解析、控件模板与绑定不会抛异常。
    /// 界面部分没法用单元测试覆盖，实跑一遍比读代码可靠得多。
    /// </summary>
    private async Task RunSmokeTestAsync()
    {
        var services = _container ?? throw new InvalidOperationException("自检必须在容器建好之后运行。");

        Log.Information("冒烟自检开始");


        // Dock 先验：后面的窗口会盖住它，菜单要趁窗口还在前台时打开。
        var dock = services.GetRequiredService<DockWindow>();
        await ShowAndRecord("Dock", () => { });
        VerifyTileMenus(dock, "Dock 图标");
        VerifyCommandBindings(dock, "Dock");
        VerifyMenuStyle(dock, "Dock 图标", "smoke-menu-dock.png");
        await VerifyPreviewCloseAsync(services.GetRequiredService<WindowPreviewWindow>(), services.GetRequiredService<DockViewModel>());
        VerifyDockIconRoom(dock, services.GetRequiredService<DockViewModel>());

        // 遮罩没有按钮，但它同样是分层置顶窗口：确认它能显示、能定位、能收回去。
        // 填充改成后台线程按帧差取了，所以要等一拍再问「画上壁纸了没有」，并看一眼实际节奏。
        var cover = services.GetRequiredService<TaskbarCoverWindow>();
        await ShowAndRecord("任务栏遮罩", () => cover.SetVisibility(true));
        for (var tick = 0; tick < 30 && !cover.IsFilledWithWallpaper; tick++)
        {
            await Task.Delay(50);
        }

        Log.Information(
            "任务栏遮罩：{Fill}，{Timing}",
            cover.IsFilledWithWallpaper ? "填的是壁纸原图" : "退回主题底色",
            cover.BackdropTimingText);
        if (!cover.IsFilledWithWallpaper)
        {
            SmokeFail("任务栏遮罩没填上壁纸原图（屏幕睡着或锁屏时也会这样，先重跑一遍再怀疑代码）");
        }

        cover.SetVisibility(false);

        // 音乐小组件：默认关着，这里直接拉起来验可见性、右下角落位与歌词面板的初始状态；
        // 不改用户配置里的开关（自检只负责证明窗口本身画得出来）。
        var mediaWidget = services.GetRequiredService<MediaWidgetWindow>();
        var mediaVm = services.GetRequiredService<MediaWidgetViewModel>();
        await ShowAndRecord("音乐小组件", () => mediaWidget.SetVisible(true));
        for (var tick = 0; tick < 25 && !mediaWidget.HasWallpaperPalette; tick++)
        {
            await Task.Delay(100);
        }

        Log.Information(
            "音乐小组件配色：{Fill}",
            mediaWidget.HasWallpaperPalette ? "已按壁纸采样" : "退回主题色（壁纸窗口取不到内容）");
        mediaWidget.UpdateLayout();
        if (!mediaWidget.IsVisible)
        {
            SmokeFail("音乐小组件打开后不可见");
        }
        else
        {
            var workArea = SystemParameters.WorkArea;

            // 自检要验「桌面层」，先确保当前没被用户钉住；结束时还原。
            var wasPinned = mediaVm.IsPinned;
            if (wasPinned)
            {
                mediaVm.TogglePinCommand.Execute(null);
                await Task.Delay(200);
            }

            if (mediaWidget.Topmost)
            {
                SmokeFail("音乐小组件是置顶窗口：它应该待在桌面层，普通窗口必须能盖住它");
            }

            if (mediaWidget.Left < workArea.Left - 1
                || mediaWidget.Top < workArea.Top - 1
                || mediaWidget.Left + mediaWidget.ActualWidth > workArea.Right + 1
                || mediaWidget.Top + mediaWidget.ActualHeight > workArea.Bottom + 1)
            {
                SmokeFail($"音乐小组件跑到工作区外面：{mediaWidget.Left:F0},{mediaWidget.Top:F0}");
            }

            if (!mediaVm.HasMedia && !mediaVm.HasLyricLine && !mediaVm.HasHint)
            {
                SmokeFail("音乐小组件既没有歌曲信息，也没有任何提示");
            }

            // 「桌面层」的底线：必须压在壁纸（Progman）上面，否则用户根本看不见它。
            var widgetHwnd = new System.Windows.Interop.WindowInteropHelper(mediaWidget).Handle;
            var progman = WindowInterop.FindWindow("Progman");
            if (widgetHwnd != IntPtr.Zero && progman != IntPtr.Zero && !WindowInterop.IsAbove(widgetHwnd, progman))
            {
                SmokeFail("音乐小组件没有浮在壁纸之上");
            }

            // 图钉：钉住后必须盖在所有窗口之上，再点一次回到桌面层。
            mediaVm.TogglePinCommand.Execute(null);
            await Task.Delay(200);
            if (!mediaWidget.Topmost)
            {
                SmokeFail("图钉按下后组件没有置顶");
            }

            // 正式运行时它压在普通窗口下面，桌面被 IDE 盖住时截不到。这里正好利用刚才的置顶状态取证，
            // 拍完再取消图钉，恢复桌面层。
            mediaWidget.UpdateLayout();
            SaveWindowProof(mediaWidget, "smoke-media-widget.png");

            mediaVm.TogglePinCommand.Execute(null);
            await Task.Delay(200);
            if (mediaWidget.Topmost)
            {
                SmokeFail("图钉取消后组件仍然是置顶的");
            }

            if (wasPinned)
            {
                mediaVm.TogglePinCommand.Execute(null);
                await Task.Delay(100);
            }
        }

        mediaWidget.SetVisible(false);

        var launcher = services.GetRequiredService<LauncherWindow>();
        await ShowAndRecord("启动台", () => launcher.ShowLauncher());
        VerifyTileMenus(launcher, "启动台磁贴");
        VerifyCommandBindings(launcher, "启动台");
        VerifyMenuStyle(launcher, "启动台磁贴", "smoke-menu-launcher.png");
        await VerifyLauncherScrollAsync(launcher, services.GetRequiredService<LauncherViewModel>());

        var folders = services.GetRequiredService<FolderManagerWindow>();
        await ShowAndRecord("文件夹管理", () => folders.ShowManager());
        VerifyTileMenus(folders, "文件夹卡片");
        VerifyCommandBindings(folders, "文件夹管理");
        VerifyMenuStyle(folders, "文件夹卡片", "smoke-menu-folder.png");

        // 桌面分类的条目要切过去才会生成容器；绑定路径写错既不编译失败也不抛异常，只能主动验。
        // 四个分类逐个过：某个分类恰好是空的（比如桌面上没有图片）时，模板里的错误也必须被暴露出来。
        var folderVm = services.GetRequiredService<FolderManagerViewModel>();

        // 收藏与新建：星星是这条链唯一的入口，它点不动的话「★ 收藏」页就是永远空的。
        await VerifyFavoritesAndCreateAsync(folders, folderVm);
        await VerifyFavoriteStarsAndPreviewAsync(folders, folderVm);
        await VerifyPanelSearchAsync(folders, folderVm);
        await VerifyBrowseAndContentAsync(folders, folderVm);
        await VerifyKeyboardFocusAsync(folders, folderVm);
        VerifyTabDropTargets(folders, folderVm);
        await VerifyCardFootprintAsync(folders, folderVm);
        await VerifyCardLayoutAsync(folders, folderVm);
        await VerifyPathBoxAsync(folders, folderVm);
        await VerifyFileContentAsync(folders, folderVm, services.GetRequiredService<FilePreviewWindow>());
        await VerifyPreviewFollowsContextAsync(folders, folderVm);
        await VerifyCardColumnsAsync(folders, folderVm);

        foreach (var tab in folderVm.Tabs.Where(tab => DesktopFileRules.IsCategoryTab(tab.Id)).ToList())
        {
            folderVm.SelectTabCommand.Execute(tab);
            folders.UpdateLayout();
            VerifyTileMenus(folders, $"桌面文件 · {tab.Name}");
            VerifyCommandBindings(folders, $"桌面文件归类 · {tab.Name}");
        }

        // 类型图标是后台取的：等它真落到渲染出来的 Image 上再判，并截图存证。
        await VerifyTypeIconsAsync(folders, folderVm);

        folderVm.SelectTabCommand.Execute(folderVm.Tabs[0]);

        // 单例窗口被 Close 之后再 Show 会抛 InvalidOperationException（用户点 Dock 的文件夹按钮就踩到了）。
        // 现在关闭改成隐藏，这一步把「打开→关闭→再打开」固化成回归检查。
        await ShowAndRecord("文件夹管理重复开关", () =>
        {
            folders.ShowManager();
            folders.Close();
            folders.ShowManager();
            folders.Hide();
        });

        await VerifyOpenCloseAsync(folders);
        await VerifyOpenCloseRaceAsync(folders);

        // 开场动画的回归锁：淡入要被一帧帧画出来，不是「最后不透明度到了 1」就算过。
        await VerifyOpenAnimationAsync("文件夹管理", folders, folders.ShowManager, () => folders.Close());
        await VerifyOpenAnimationAsync("启动台", launcher, launcher.ShowLauncher, launcher.HideLauncher);

        var searchWindow = services.GetRequiredService<SearchWindow>();
        await ShowAndRecord("搜索", () => searchWindow.Present());

        // 结果条目的模板只有在真有结果时才会实例化，它上面的右键菜单必须带着结果来验：
        // 绑定路径写错既不编译失败也不抛异常，只会右键点了没反应。
        var searchVm = services.GetRequiredService<SearchViewModel>();
        searchVm.Keyword = "a";
        await searchVm.RunQueryAsync();
        await Task.Delay(400);
        searchWindow.UpdateLayout();
        VerifyTileMenus(searchWindow, "搜索结果");
        VerifyCommandBindings(searchWindow, "搜索");

        // 结果条目真有几类来源、类型标签对不对，只有截图看得出来。
        SaveWindowProof(searchWindow, "smoke-search.png");
        searchVm.Keyword = string.Empty;
        await ShowAndRecord("设置", () => services.GetRequiredService<SettingsWindow>().ShowSettings());
        await VerifyDockIconPresetsAsync(
            services.GetRequiredService<SettingsWindow>(),
            services.GetRequiredService<DockViewModel>());

        // 托盘菜单现在背着「搜索」这个兜底入口，菜单项的命令必须逐条验：
        // 绑定路径写错既不编译失败也不抛异常，只会点下去毫无反应。
        VerifyTileMenus(services.GetRequiredService<TrayWindow>(), "托盘菜单");

        // 快捷键注册成功不等于按下去会开出窗口：回调链断在协调器里，用户看到的就是「按了没反应」。
        // 合成按键在这台机器上送不到全局热键（连原有的 Alt+Space 都收不到），所以直接验动作。
        var shell = services.GetRequiredService<AppShell>();
        await VerifyHotkeyActionAsync("搜索", shell.ToggleSearch, services.GetRequiredService<SearchWindow>());
        await VerifyHotkeyActionAsync("启动台", shell.ToggleLauncher, services.GetRequiredService<LauncherWindow>());
        await VerifyHotkeyActionAsync("文件夹面板", shell.ToggleFolderManager, services.GetRequiredService<FolderManagerWindow>());

        // 非模态提示是这个工具唯一的失败/回执出口，它「不显示」和「收不掉」都等于界面坏了。
        var toast = services.GetRequiredService<ToastService>();
        await ShowAndRecord("提示浮层", () => toast.Show("自检：这是一条测试提示"));
        if (!toast.IsShowing)
        {
            SmokeFail("提示浮层推入后没有显示出来");
        }

        SaveToastProof(toast);

        toast.DismissAll();
        if (toast.IsShowing)
        {
            SmokeFail("提示浮层收不掉：DismissAll 之后仍然有内容");
        }


        Log.Information("冒烟自检结束");
    }

    /// <summary>
    /// 把某个窗口连四周 24px 一起截一帧存到日志目录。
    /// 上面的断言只能证明「状态对」，截图才能证明它真的画在屏幕上、内容没画错。
    /// </summary>
    private static void SaveWindowProof(Window window, string fileName)
    {
        if (!window.IsVisible || window.ActualWidth < 1 || window.ActualHeight < 1)
        {
            Log.Warning("自检截图跳过：{Name} 此刻不可见", fileName);
            return;
        }

        // 抓的是屏幕，而 UpdateLayout() 只保证布局走完、不代表已经合成上去：
        // 刚把浮层设为可见就立刻抓，拿到的还是上一帧（自检里就出现过「断言说浮层在，截图里没有」）。
        // 排一次 Render 优先级的空操作，等这一帧真画出来。
        // 抓的是屏幕。注意：在 UI 线程上 Dispatcher.Invoke(..., Render) 是就地执行的，等于没等 ——
        // 必须真的 await 让出一次，那一帧才会画出来。调用方负责在改完可见性之后先让一拍。

        var scale = VisualTreeHelper.GetDpi(window).PixelsPerDip;
        const int margin = 24;

        SaveScreenProof(
            (int)Math.Floor((window.Left - margin) * scale),
            (int)Math.Floor((window.Top - margin) * scale),
            (int)Math.Ceiling((window.ActualWidth + margin * 2) * scale),
            (int)Math.Ceiling((window.ActualHeight + margin * 2) * scale),
            fileName);
    }

    /// <summary>把浮层出现的那一瞬间截一帧存到日志目录。</summary>
    private static void SaveToastProof(ToastService toast)
    {
        if (!toast.TryGetCaptureFrame(out var x, out var y, out var width, out var height))
        {
            Log.Warning("提示浮层截图跳过：拿不到抓屏矩形（可能被全屏应用让路或尚未完成布局）");
            return;
        }

        SaveScreenProof(x, y, width, height, "smoke-toast.png");
    }

    private static void SaveScreenProof(int x, int y, int width, int height, string fileName)
    {
        var shot = ScreenCapture.Grab(x, y, width, height);
        if (shot is null)
        {
            Log.Warning("自检截图失败：{Name} 抓屏返回空（锁屏或安全桌面）", fileName);
            return;
        }

        var path = Path.Combine(WellKnownPaths.LogsFolder, fileName);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(shot));
        using (var stream = File.Create(path))
        {
            encoder.Save(stream);
        }

        Log.Information("自检截图：{Path}，{Width}x{Height} 物理像素", path, width, height);
    }

    /// <summary>
    /// 开合的现场校验：打开后内容层要真的看得见；关闭要**当场**不在。
    /// <para>
    /// 「当场」这条是新加的：以前关闭走内容层淡出，淡出期间露出来的是窗口自己那块实心底色，
    /// 屏幕上会先留一个「同样大小、里面空空的框」再消失，收尾一旦没走表它就赖着不走。
    /// 现在关闭直接 Hide()，所以不留这一拍也不该看见窗口。
    /// </para>
    /// </summary>
    private async Task VerifyOpenCloseAsync(FolderManagerWindow folders)
    {
        var panel = (FrameworkElement)folders.Content;

        folders.ShowManager();
        await Task.Delay(700);
        if (!folders.IsVisible || panel.Opacity < 0.99)
        {
            SmokeFail($"文件夹管理打开后：可见={folders.IsVisible}，内容不透明度={panel.Opacity:F2}");
        }

        folders.Close();

        if (folders.IsVisible)
        {
            SmokeFail("文件夹管理点关闭后当场还在：关闭又退回成「等动画收尾」了，会留下一个空壳框");
        }
    }

    /// <summary>
    /// 开场动画的回归锁：淡入要被一帧一帧画出来，不是「最后不透明度到了 1」就算过。
    /// <para>
    /// 一次 130~300ms 的 UI 线程停顿砸在动画中间时，动画照样在几百毫秒内收到 1.0，
    /// 人看到的却是一次「啪」（用户报的「打开很僵硬、卡卡的」）。只看窗口可见性查不出来，
    /// 所以这里数淡入期间出现过几档不同的不透明度：本机顺的时候 19~28 档，被整段吃掉时只剩 2~4 档。
    /// </para>
    /// </summary>
    private async Task VerifyOpenAnimationAsync(string name, Window window, Action show, Action hide)
    {
        var panel = (FrameworkElement)window.Content;
        var steps = new HashSet<double>();
        var gaps = new List<double>();
        var settled = false;
        var last = System.Diagnostics.Stopwatch.GetTimestamp();

        void OnRendering(object? sender, EventArgs e)
        {
            if (settled)
            {
                return;
            }

            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var level = Math.Round(window.Opacity * panel.Opacity, 2);

            // 分层窗口淡的是整窗，普通窗口淡的是内容层：两个乘起来才是屏幕上看到的那一档。
            steps.Add(level);
            if (level >= 0.99)
            {
                settled = true;
                return;
            }

            gaps.Add(System.Diagnostics.Stopwatch.GetElapsedTime(last, now).TotalMilliseconds);
            last = now;
        }

        CompositionTarget.Rendering += OnRendering;
        show();
        await Task.Delay(500);
        CompositionTarget.Rendering -= OnRendering;
        hide();
        await Task.Delay(400);

        var worst = gaps.Count > 0 ? gaps.Max() : 0;
        Log.Information(
            "开场动画 · {Name}：淡入画出 {Steps} 档不透明度，最大帧间隔 {Worst:F0}ms",
            name,
            steps.Count,
            worst);

        if (steps.Count < 8)
        {
            SmokeFail(
                $"{name} 的开场动画没跑起来：淡入只画出 {steps.Count} 档（顺的时候 19~28 档）。" +
                "多半是首帧布局、整片条目重建或模糊这类贵活压在动画中间，把动画整段吃掉了");
        }
        else if (worst > 90)
        {
            SmokeFail($"{name} 的开场动画中间空了 {worst:F0}ms —— 淡入期间一帧都不该断到 90ms 以上");
        }
    }

    /// <summary>
    /// 文件类型图标的回归锁：面板里的行与卡片要画 Windows 对这一类的默认图标（文件夹 / Word / PDF / …），
    /// 不能整页一个字形或一个角标框。图标是后台异步取的，所以判据是「渲染出来的 Image.Source 落上了值」，
    /// 而不是视图模型里的属性 —— 绑定写错时属性是对的、屏幕上是空的。
    /// </summary>
    private async Task VerifyTypeIconsAsync(FolderManagerWindow window, FolderManagerViewModel viewModel)
    {
        foreach (var tab in viewModel.Tabs.Where(tab => DesktopFileRules.IsCategoryTab(tab.Id)).ToList())
        {
            viewModel.SelectTab(tab);
            window.UpdateLayout();

            if (viewModel.DesktopFiles.Count == 0)
            {
                continue;
            }

            Image? painted = null;
            for (var tick = 0; tick < 40 && painted is null; tick++)
            {
                await Task.Delay(50);
                window.UpdateLayout();
                painted = Descendants(window)
                    .OfType<Image>()
                    .FirstOrDefault(image => image.IsVisible
                                             && image.DataContext is DesktopFileItemViewModel
                                             && image.Source is not null);
            }

            if (painted is null)
            {
                SmokeFail($"桌面分类「{tab.Name}」的文件卡片没画上类型图标：Image.Source 一直是空的");
                continue;
            }

            Log.Information("类型图标 · {Tab}：{Count} 张卡片画上了 Shell 图标", tab.Name, viewModel.DesktopFiles.Count);
            SaveWindowProof(window, $"smoke-type-icons-{tab.Id.Replace(':', '-')}.png");

            // 同一套模板，验到一个有文件的分类就够。
            return;
        }

        Log.Warning("类型图标校验跳过：桌面上一个分类文件都没有");
    }

    /// <summary>
    /// 「关掉的同时马上再呼出」这个竞态。用户最初报的「关了还剩一个空壳窗口」就是它：
    /// 淡出收尾只挂在动画 Completed 上，重新呼出时新时钟把旧的换掉，Completed 永远不来。
    /// 现在关闭不再等动画，但这条仍要验 —— 它保证快速开关之后界面是完整的、也关得掉。
    /// </summary>
    private async Task VerifyOpenCloseRaceAsync(FolderManagerWindow folders)
    {
        var panel = (FrameworkElement)folders.Content;

        folders.ShowManager();
        folders.Close();
        folders.ShowManager();
        await Task.Delay(900);

        if (!folders.IsVisible || panel.Opacity < 0.99)
        {
            SmokeFail($"关掉后立刻重新呼出：可见={folders.IsVisible}，内容不透明度={panel.Opacity:F2}");
        }

        folders.Close();

        if (folders.IsVisible)
        {
            SmokeFail("竞态之后窗口关不掉：点关闭之后还留在屏幕上");
        }
    }

    /// <summary>
    /// 单个快捷键入口的现场校验：调它绑定的动作，确认窗口真的出现，再收掉。
    /// 注册成功只说明系统认了这个组合，回调链断在协调器里照样是「按了没反应」。
    /// </summary>

    /// <summary>
    /// 悬停放大不许被 Dock 裁头：图标是<b>底对齐向上</b>长的（RenderTransformOrigin 0.5,1），
    /// 而窗口按布局尺寸裁内容。量的是屏幕上「图标上沿到窗口上沿」够不够那一截生长量 ——
    /// 不读 XAML 里写了多少边距：边距是绑出来的，绑错或算错只有渲染结果看得见。
    /// </summary>
    private void VerifyDockIconRoom(DockWindow dock, DockViewModel viewModel)
    {
        if (viewModel.IsVertical)
        {
            Log.Information("Dock 悬停余量跳过：竖着贴边时向上生长落在条内，不吃窗口上沿");
            return;
        }

        var glyph = Descendants(dock)
            .OfType<Button>()
            .FirstOrDefault(button => button.DataContext is DockItemViewModel && button.IsVisible);

        if (glyph is null)
        {
            Log.Warning("Dock 悬停余量跳过：Dock 上没有可见图标");
            return;
        }

        var room = glyph.TransformToVisual(dock).Transform(new Point(0, 0)).Y;
        var need = viewModel.HoverGrowth;

        if (room + 0.5 < need)
        {
            SmokeFail($"悬停放大会被裁头：图标边长 {viewModel.IconSize:F0} 要向上长 {need:F1}，头顶只有 {room:F1}");
        }
        else
        {
            Log.Information(
                "Dock 悬停余量通过：图标 {Size:F0} · 头顶 {Room:F1} ≥ 生长量 {Need:F1}",
                viewModel.IconSize,
                room,
                need);
        }
    }

    /// <summary>
    /// 设置页「小 / 中 / 大」三档真按得动：命令解析得到、点下去 Dock 跟着换尺寸、
    /// 亮着的那一枚永远对应当前值（停在 37 这种非档位值时必须一颗都不亮，不能乱亮）。
    /// 自检不许把现场留在自己选的档位上，最后按回用户原来的值。
    /// </summary>
    private async Task VerifyDockIconPresetsAsync(SettingsWindow window, DockViewModel dock)
    {
        window.ShowSettings();
        window.UpdateLayout();

        // 「Dock 细节」在外观那一页，默认打开的是通用页 —— 不先切过去，三颗档位压根还没画出来。
        var appearanceNav = Descendants(window)
            .OfType<RadioButton>()
            .FirstOrDefault(element => element.Content as string == "外观");

        if (appearanceNav is null || appearanceNav.Command is null)
        {
            SmokeFail("设置页的「外观」导航找不到或命令解析不到（静默的点了没反应）");
            return;
        }

        TapRadioButton(appearanceNav);
        window.UpdateLayout();

        if (appearanceNav.IsChecked != true)
        {
            SmokeFail("走了「外观」导航那条命令之后页面没切过去（IsChecked 或分页的可见性绑定没跟上）");
            return;
        }

        var tags = new[] { "32", "44", "60" };

        var pills = Descendants(window)
            .OfType<RadioButton>()
            .Where(element => element.IsVisible
                              && element.CommandParameter is string tag
                              && tags.Contains(tag, StringComparer.Ordinal))
            .ToList();

        if (pills.Count != tags.Length)
        {
            // 把页面上真的画出来的单选都列出来：分不清「没切到外观页」还是「档位压根没画」。
            var seen = string.Join(" / ", Descendants(window)
                .OfType<RadioButton>()
                .Select(element => $"{element.Content}|参数={element.CommandParameter}|可见={element.IsVisible}"));

            SmokeFail($"设置页的图标档位画出了 {pills.Count} 颗，应该有 3 颗（小 / 中 / 大）。当前页面上的单选：{seen}");
            return;
        }

        // 命令经祖先/绑定解析：路径写错既不编译失败也不抛异常，只是点下去没反应。
        if (pills.Any(element => element.Command is null))
        {
            SmokeFail("图标档位里有按钮的命令解析不到（静默的点了没反应）");
            return;
        }

        var original = (int)Math.Round(dock.IconSize);
        var settings = (SettingsViewModel)window.DataContext;

        // ① 点「大」：这一颗自己要亮，且 Dock 的图标边长真的换过来（配置 → ConfigChanged → Dock）。
        var large = pills.Single(element => (string)element.CommandParameter! == "60");
        TapRadioButton(large);
        window.UpdateLayout();

        if (large.IsChecked != true)
        {
            SmokeFail("执行「大」之后这一颗没亮：IsChecked 与当前值的相等绑定没跟上");
            return;
        }

        if (!await WaitForDockIconSizeAsync(dock, 60))
        {
            SmokeFail($"点「大」之后 Dock 没换成 60（现在 {dock.IconSize:F0}）");
        }
        else if (pills.Count(element => element.IsChecked == true) != 1)
        {
            SmokeFail($"换成 60 之后亮着的档位有 {pills.Count(element => element.IsChecked == true)} 颗，应该只有「大」");
        }

        // ② 停在非档位值（37）时一颗都不亮 —— 判的是「当前值等于这一档」，不是「最后点过哪颗」。
        settings.DockIconSize = 37;
        window.UpdateLayout();

        if (pills.Any(element => element.IsChecked == true))
        {
            SmokeFail("图标大小停在 37（不在三档上），设置页却还亮着某一档");
        }

        // ③ 回到用户原来的那一格，自检不留现场。
        settings.DockIconSize = original;

        if (!await WaitForDockIconSizeAsync(dock, original))
        {
            SmokeFail($"自检收尾没把图标大小还回 {original}（现在 {dock.IconSize:F0}）");
        }
        else
        {
            Log.Information("Dock 图标档位校验通过：点「大」→ 60 真的换过来，非档位值不乱亮，现场已还回 {Size}", original);
        }

        // 设置页停在自检切过去的那一格不好看，按回默认页。
        var generalNav = Descendants(window)
            .OfType<RadioButton>()
            .FirstOrDefault(element => element.Content as string == "通用");

        if (generalNav is not null)
        {
            TapRadioButton(generalNav);
        }
    }

    /// <summary>
    /// 让一颗单选钮走它自己绑好的命令。
    /// 这台机器上合成的鼠标推不动 ToggleButton：按下那一下拿不到鼠标捕获，抬起因此不翻勾、
    /// Command 也不触发（自检里按下+抬起两下都发过，页面照样不切）。所以执行命令本身 ——
    /// 和真点下去是同一个出口；命令绑定写错解析不到，上面那条判空会先拦下来。
    /// </summary>
    private static void TapRadioButton(RadioButton target) => target.Command!.Execute(target.CommandParameter);

    private static async Task<bool> WaitForDockIconSizeAsync(DockViewModel dock, double expected)
    {
        // 滑条与档位都是「防抖之后才落盘」，Dock 收到的是配置变更事件，不是属性本身。
        for (var tick = 0; tick < 60 && Math.Abs(dock.IconSize - expected) >= 0.5; tick++)
        {
            await Task.Delay(50);
        }

        return Math.Abs(dock.IconSize - expected) < 0.5;
    }

    /// <summary>
    /// 启动台网格的滚动校验。超过一屏的条目要是滚不动，页面下面那几行就永远点不到 ——
    /// 「已隐藏」页正是靠这里恢复误隐藏的条目，滚不动等于把恢复入口也一起封死。
    /// </summary>
    private async Task VerifyLauncherScrollAsync(LauncherWindow launcher, LauncherViewModel viewModel)
    {
        await VerifyGridScrollAsync(launcher, viewModel, "全部", viewModel.ShowAllTabAsync);

        if (viewModel.HasHidden)
        {
            await VerifyGridScrollAsync(launcher, viewModel, "已隐藏", viewModel.ShowHiddenTabAsync);
        }

        await viewModel.ShowAllTabAsync();
    }

    private async Task VerifyGridScrollAsync(
        LauncherWindow launcher,
        LauncherViewModel viewModel,
        string page,
        Func<Task> switchTab)
    {
        await switchTab();
        launcher.UpdateLayout();

        var scroller = Descendants(launcher.RowsHost).OfType<ScrollViewer>().FirstOrDefault();
        if (scroller is null)
        {
            SmokeFail($"启动台「{page}」网格没有滚动容器：超过一屏的条目点不到");
            return;
        }

        var rows = viewModel.Rows.Count;

        // 逻辑滚动下偏移量的单位是「行」，不是像素：ScrollableHeight 就是还要滚出去几行才看得见最后一行。
        if (scroller.ScrollableHeight <= 0)
        {
            Log.Information("启动台滚动校验 · {Page}：{Rows} 行不满一屏，无需滚动", page, rows);
            return;
        }

        var target = Descendants(launcher.RowsHost).OfType<Button>().FirstOrDefault(element => element.IsVisible);
        if (target is null || Mouse.PrimaryDevice is null)
        {
            Log.Warning("启动台滚动校验 · {Page}：取不到磁贴或鼠标设备，只确认可滚动高度 {Height}", page, scroller.ScrollableHeight);
            return;
        }

        // 先把偏移清回顶部：换页时 ScrollViewer 会留着上一页的偏移，要是已经停在底部，
        // 滚轮推不动是应该的，那条断言就会误报（第一版就是这么假失败过一次）。
        scroller.ScrollToVerticalOffset(0);
        launcher.UpdateLayout();

        var before = scroller.VerticalOffset;

        // 用真正的滚轮事件（从磁贴往上冒泡），而不是直接调 ScrollToVerticalOffset：
        // 要验的是「手放在图标上滚滚轮，网格跟不跟着走」，手动设偏移测不出事件有没有被中间层吃掉。
        for (var notch = 0; notch < 3; notch++)
        {
            target.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
            {
                RoutedEvent = UIElement.MouseWheelEvent,
                Source = target,
            });

            await Task.Delay(30);
        }

        launcher.UpdateLayout();

        if (scroller.VerticalOffset <= before)
        {
            SmokeFail($"启动台「{page}」滚轮滚不动：共 {rows} 行、还能滚 {scroller.ScrollableHeight:F0} 行，滚完后偏移仍是 {scroller.VerticalOffset:F0}");
            return;
        }

        SaveWindowProof(launcher, $"smoke-launcher-scroll-{page}.png");
        Log.Information("启动台滚动校验通过 · {Page}：{Rows} 行，滚轮把偏移从 {Before:F0} 推到 {After:F0}", page, rows, before, scroller.VerticalOffset);
    }

    /// <summary>
    /// 右键菜单必须真的用上主题样式。隐式样式没被认领会静默退回系统那个白底直角框 ——
    /// 既不报错也不影响功能，只有把菜单真打开才看得出来，所以这里边校验边截图。
    /// </summary>
    private void VerifyMenuStyle(DependencyObject root, string area, string proofName)
    {
        var target = Descendants(root)
            .OfType<FrameworkElement>()
            .FirstOrDefault(element => element.ContextMenu is not null);

        if (target?.ContextMenu is not { } menu)
        {
            Log.Warning("{Area}：找不到可打开的右键菜单，跳过样式校验", area);
            return;
        }

        menu.PlacementTarget = target;
        menu.IsOpen = true;
        menu.UpdateLayout();

        var rounded = Descendants(menu)
            .OfType<Border>()
            .Any(border => border.CornerRadius.TopLeft > 0);

        if (!rounded)
        {
            SmokeFail($"{area}：右键菜单没套上主题样式（没有圆角外壳），看起来会是系统默认的白框");
        }
        else
        {
            var origin = menu.PointToScreen(new Point(0, 0));
            var scale = VisualTreeHelper.GetDpi(menu).PixelsPerDip;
            const int pad = 10;

            SaveScreenProof(
                (int)Math.Floor(origin.X) - pad,
                (int)Math.Floor(origin.Y) - pad,
                (int)Math.Ceiling(menu.ActualWidth * scale) + pad * 2,
                (int)Math.Ceiling(menu.ActualHeight * scale) + pad * 2,
                proofName);

            Log.Information("{Area}：右键菜单样式校验通过，截图 {Name}", area, proofName);
        }

        menu.IsOpen = false;
    }

    /// <summary>
    /// 收藏与新建的现场校验。只验到「星星把配置写进去、收藏页画得出卡片、新建浮层判得住名字」，
    /// 不真按「新建」—— 那会在用户自己的目录里落下东西，那部分交给单元测试在临时目录里跑。
    /// </summary>
    private async Task VerifyFavoritesAndCreateAsync(FolderManagerWindow window, FolderManagerViewModel viewModel)
    {
        var favoritesTab = viewModel.Tabs.FirstOrDefault(tab => tab.Name.StartsWith("★ 收藏"));
        if (favoritesTab is null)
        {
            SmokeFail("面板顶部没有「★ 收藏」Tab，收藏功能等于没有入口");
            return;
        }

        // 只挑「还没收藏过」的那张卡片。挑到用户自己收藏过的那一张，这次自检就会顺手把他的收藏取消掉
        // —— 第一版正是这么写的，而且取消完还反过来报「页面没跟上」。
        // 卡片右下角那两颗按钮的 DataContext 就是卡片本身（卡片外壳不是 Button），这样找不用比对字形字符。
        // 必须在还停在文件夹视图时问一句：切到收藏页之后卡片就不在可视树里了。
        if (!Descendants(window).OfType<Button>().Any(button => button.DataContext is FolderCardViewModel))
        {
            SmokeFail("文件夹卡片上找不到星星 / ＋按钮");
        }

        var card = viewModel.Cards.FirstOrDefault(entry => entry.IsValid && !entry.IsFavorite);
        var addedBySelfCheck = card is not null;

        if (addedBySelfCheck)
        {
            await viewModel.ToggleFavoriteAsync(card!);

            if (!card!.IsFavorite)
            {
                SmokeFail($"星星点过了却没记成已收藏（{card.DisplayName}）");
                addedBySelfCheck = false;
                card = null;
            }
        }

        viewModel.SelectTab(favoritesTab);
        window.UpdateLayout();

        if (!viewModel.IsFavoritesView)
        {
            SmokeFail("点了「★ 收藏」Tab 却没切到收藏视图");
        }
        else if (card is not null && !viewModel.FavoriteCards.Any(favorite =>
                     string.Equals(favorite.FullPath, card.RealPath, StringComparison.OrdinalIgnoreCase)))
        {
            SmokeFail("收藏页里没有刚收藏的那一条：星星写了配置，页面却没跟上");
        }
        else
        {
            // 抓的是屏幕矩形：窗口被人盖住就拍到别人的画面，而且改完可见性必须先让出一次 UI 线程才画得出来。
            window.Activate();
            await Task.Delay(250);
            SaveWindowProof(window, "smoke-favorites.png");
            Log.Information(
                "收藏校验通过：收藏页 {Count} 项，本轮自检新增「{Name}」",
                viewModel.FavoriteCards.Count,
                card?.DisplayName ?? "（没有可新增的卡片）");
        }

        // 自检加的那条要拿掉：用户自己收藏的东西一条都不能少。
        if (addedBySelfCheck)
        {
            await viewModel.ToggleFavoriteAsync(card!);
        }

        viewModel.SelectTab(viewModel.Tabs[0]);
        window.UpdateLayout();

        var anyValidCard = viewModel.Cards.FirstOrDefault(entry => entry.IsValid);
        if (anyValidCard is null)
        {
            Log.Warning("自检：当前一个有效文件夹都没有，跳过新建浮层校验");
            return;
        }

        window.UpdateLayout();

        // 新建浮层：只验「打开 / 边输边判 / 收掉」，不提交。
        // 判的是**渲染出来的可见性**而不是视图模型里的布尔 —— 浮层 Visibility 绑的属性名一旦对不上，
        // 绑定是静默失败的，Visibility 会停在默认值 Visible，用户看到的就是「一打开面板就挂着新建框，
        // 点取消也收不掉」，而 VM 状态自始至终是对的，只断言 VM 测不出来。
        if (window.CreateEntryOverlay.IsVisible)
        {
            SmokeFail("新建浮层在没点「＋」的时候就是挂着的（Visibility 没跟着视图模型走）");
        }

        viewModel.BeginCreateEntry(anyValidCard);
        window.UpdateLayout();

        if (!window.CreateEntryOverlay.IsVisible)
        {
            SmokeFail($"点「＋」没弹出新建浮层（{anyValidCard.DisplayName}）");
            return;
        }

        await Task.Delay(250);
        SaveWindowProof(window, "smoke-create-entry.png");

        // 类型胶囊必须真的画出来、并且恰好选中一个：ItemsSource 或 IsChecked 绑定写错都是静默的，
        // 浮层照样弹，只是里面空了或者一个都不亮。
        var pills = Descendants(window)
            .OfType<RadioButton>()
            .Where(element => element.DataContext is NewEntryOptionViewModel)
            .ToList();

        if (pills.Count != NewEntryCatalog.Options.Count)
        {
            SmokeFail($"新建浮层里的类型选项画出了 {pills.Count} 个，应该有 {NewEntryCatalog.Options.Count} 个");
        }
        else if (pills.Count(element => element.IsChecked == true) != 1)
        {
            SmokeFail($"类型选项的勾选状态不对：{pills.Count(element => element.IsChecked == true)} 个亮着，应该只有 1 个");
        }

        viewModel.CreateEntryText = "非法/名字";
        if (viewModel.CreateEntryError.Length == 0)
        {
            SmokeFail("带斜杠的名字没被判出来，建下去会失败或建错位置");
        }

        if (viewModel.CommitCreateEntryCommand.CanExecute(null))
        {
            SmokeFail("名字不合法时「新建」按钮还能按");
        }

        viewModel.CreateEntryText = "自检不提交";
        if (!viewModel.CommitCreateEntryCommand.CanExecute(null))
        {
            SmokeFail("合法名字被误判成不可建，「新建」按钮一直置灰");
        }

        viewModel.CancelCreateEntry();
        window.UpdateLayout();

        if (window.CreateEntryOverlay.IsVisible)
        {
            SmokeFail("新建浮层收不掉：取消之后还挂在屏幕上");
        }

        Log.Information("新建浮层校验通过：默认不显示、点「＋」才出现、取消能收掉、非法名拦住、合法名放行");
    }

    /// <summary>
    /// 面板内搜索的现场校验。两条都是用户报过的：搜索框被工具栏挤窄到点不中，
    /// 以及搜索只筛受管文件夹、桌面上的文件永远搜不出来。
    /// </summary>
    private async Task VerifyPanelSearchAsync(FolderManagerWindow window, FolderManagerViewModel viewModel)
    {
        window.UpdateLayout();

        if (window.SearchBox.ActualWidth < 160)
        {
            SmokeFail($"面板搜索框只有 {window.SearchBox.ActualWidth:F0} DIP 宽，太窄，很难点中");
        }

        var card = viewModel.Cards.FirstOrDefault();
        if (card is null)
        {
            Log.Warning("自检：面板里没有卡片，跳过搜索校验");
            return;
        }

        viewModel.Keyword = card.DisplayName[..Math.Min(3, card.DisplayName.Length)];

        // 关键词有 150ms 防抖，抓屏还要再等一帧真画出来。
        await Task.Delay(300);
        window.UpdateLayout();

        if (!viewModel.IsSearchView)
        {
            SmokeFail("输入了关键词却没切到搜索视图");
        }
        else if (!viewModel.SearchHits.OfType<FolderCardViewModel>().Any())
        {
            SmokeFail($"搜索视图里没有文件夹结果（关键词「{viewModel.Keyword}」明明命中一张卡片）");
        }
        else
        {
            SaveWindowProof(window, "smoke-panel-search.png");
            Log.Information(
                "面板搜索校验通过：搜索框 {Width:F0} DIP 宽，「{Key}」命中 {Hits} 条（其中文件 {Files} 条）",
                window.SearchBox.ActualWidth,
                viewModel.Keyword,
                viewModel.SearchHits.Count,
                viewModel.SearchHits.OfType<DeskMate.App.ViewModels.DesktopFileItemViewModel>().Count());
        }

        viewModel.Keyword = string.Empty;
        await Task.Delay(200);

        // 清空之后状态栏不能还写着刚才那句搜索结果。
        if (viewModel.StatusText.Contains("搜索「", StringComparison.Ordinal))
        {
            SmokeFail($"清空搜索框后状态栏还留着「{viewModel.StatusText}」");
        }
    }

    /// <summary>
    /// 「在哪儿都能收藏 + 收藏页单击先看」。用户报的是两件事：收藏页点一下就打开了外部程序；
    /// 以及除了文件夹卡片以外，桌面文件与预览行根本没有收藏入口。
    /// 后一条是绑定的事 —— 星星画出来了但 Command 解析成 null 是静默的，
    /// 所以查的是「渲染出来的那颗星星手里真的握着命令」，而不是再去调一次视图模型。
    /// </summary>
    private async Task VerifyFavoriteStarsAndPreviewAsync(FolderManagerWindow window, FolderManagerViewModel viewModel)
    {
        var favoritesTab = viewModel.Tabs.FirstOrDefault(tab => tab.Name.StartsWith("★ 收藏"));
        if (favoritesTab is null)
        {
            SmokeFail("面板顶部没有「★ 收藏」Tab");
            return;
        }

        // 自检加进去的收藏最后都要撤掉：用户自己收藏的一条都不能少。
        PreviewEntry? starredRow = null;
        DesktopFileItemViewModel? starredFile = null;
        FolderCardViewModel? starredCard = null;

        var previewed = viewModel.Cards.FirstOrDefault(entry => entry.IsValid);
        if (previewed is not null)
        {
            viewModel.SelectTab(viewModel.Tabs[0]);
            viewModel.PreviewCard(previewed);
            await viewModel.WaitForBrowsePageAsync();
            window.UpdateLayout();

            var rowStars = Descendants(window.BrowseList)
                .OfType<Button>()
                .Where(button => button.DataContext is PreviewEntry && button.IsVisible)
                .ToList();

            if (rowStars.Count == 0)
            {
                Log.Warning("自检诊断：条目 {Items}，栏可见 {Panel}，列表可见 {List}，列表里按钮 {Buttons} 个，其中 PreviewEntry {Rows} 个",
                    viewModel.PreviewItems.Count,
                    window.PreviewPanel.IsVisible,
                    window.BrowseList.IsVisible,
                    Descendants(window.BrowseList).OfType<Button>().Count(),
                    Descendants(window.BrowseList).OfType<Button>().Count(button => button.DataContext is PreviewEntry));

                SmokeFail("预览列表里没有画出来的星星：预览行还是不能收藏");
            }
            else
            {
                var target = rowStars.FirstOrDefault(button => ((PreviewEntry)button.DataContext!).HasPath
                    && !((PreviewEntry)button.DataContext!).IsFavorite);

                if (target is null)
                {
                    Log.Warning("自检：预览里 {Count} 行不是路径就是已收藏，跳过预览行收藏校验", rowStars.Count);
                }
                else
                {
                    var entry = (PreviewEntry)target.DataContext;
                    starredRow = entry;
                    await ClickAsync(target);
                    window.UpdateLayout();

                    if (!entry.IsFavorite)
                    {
                        SmokeFail($"预览行的星星点下去没记成已收藏（{entry.Name}）");
                    }
                    else if (!string.Equals(target.Content?.ToString(), entry.StarGlyph, StringComparison.Ordinal))
                    {
                        SmokeFail($"预览行的星星没跟着换成实心（{entry.Name}）：Content 绑的不是 StarGlyph，或者状态通知断了");
                    }
                }
            }
        }

        // 桌面分类里的文件卡片：星星要在卡片画出来的那一页上找，收藏页此时不显示它们。
        foreach (var tab in viewModel.Tabs.Where(tab => DesktopFileRules.IsCategoryTab(tab.Id)))
        {
            viewModel.SelectTab(tab);
            window.UpdateLayout();

            starredFile = viewModel.DesktopFiles.FirstOrDefault(item => !item.IsFavorite);
            var fileStar = Descendants(window)
                .OfType<Button>()
                .FirstOrDefault(button => ReferenceEquals(button.DataContext, starredFile) && button.IsVisible);

            if (starredFile is null || fileStar is null)
            {
                starredFile = null;
                continue;
            }

            await ClickAsync(fileStar);
            window.UpdateLayout();

            if (!starredFile.IsFavorite)
            {
                SmokeFail($"「{tab.Name}」里的文件卡片点了星星没收藏（{starredFile.Name}）");
            }
            else if (!string.Equals(fileStar.Content?.ToString(), starredFile.StarGlyph, StringComparison.Ordinal))
            {
                SmokeFail($"文件卡片的星星没换成实心（{starredFile.Name}）");
            }

            break;
        }

        // 收藏页：单击只弹预览，双击才打开。这里发的是真的 MouseLeftButtonUp，
        // 走的是卡片事件那条路 —— 直接调 PreviewFavorite 测不到「点一下变成打开」那个回归。
        starredCard = viewModel.Cards.FirstOrDefault(entry => entry.IsValid && !entry.IsFavorite);
        if (starredCard is not null)
        {
            await viewModel.ToggleFavoriteAsync(starredCard);
        }

        viewModel.SelectTab(favoritesTab);
        window.UpdateLayout();
        viewModel.ClosePreview();
        window.UpdateLayout();

        var favoriteShell = Descendants(window)
            .OfType<Border>()
            .FirstOrDefault(element => element.DataContext is FavoriteCardViewModel
                && element.IsVisible
                && element.ActualWidth >= 100);

        if (favoriteShell is null)
        {
            Log.Warning("自检：收藏页没画出可点的卡片，跳过单击预览校验");
        }
        else if (Mouse.PrimaryDevice is null)
        {
            Log.Warning("自检：拿不到鼠标设备，跳过单击预览校验");
        }
        else
        {
            // 合成的按下 / 抬起只能从列表那一层往上抛：从卡片外壳直接 RaiseEvent 冒不出去
            // （探针实测：ClickCount 是 1、祖先层挂了 handledEventsToo 的处理器也一个都不响）。
            // OriginalSource 仍然填卡片外壳，和真鼠标点进来时一样，处理器要判的两条都判得到。
            var favoritesHost = Descendants(window)
                .OfType<ItemsControl>()
                .FirstOrDefault(control => ReferenceEquals(control.ItemsSource, viewModel.FavoriteCards));

            if (favoritesHost is null)
            {
                SmokeFail("收藏列表的 ItemsControl 找不到，单击预览这条链验不了");
            }
            else
            {
                favoritesHost.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = UIElement.MouseLeftButtonUpEvent,
                    Source = favoriteShell,
                });

                window.UpdateLayout();
                await Task.Delay(150);

                var clicked = (FavoriteCardViewModel)favoriteShell.DataContext;
                var clickedDirectory = Directory.Exists(clicked.FullPath);

                // 判的是「这一下有没有反应」，而反应长什么样取决于收藏的是目录还是文件：
                // 目录 → 主区走进它列内部；文件 → 只开右边内容窗格，左边仍是收藏页（下一步 ② 专门钉这条）。
                // 以前这里先问一句「IsBrowsing 没有」，收藏的第一张换成文件就把自己判成失败。
                if (clickedDirectory && (!viewModel.IsBrowsing || !SamePath(viewModel.BrowsePath, clicked.FullPath)))
                {
                    SmokeFail($"单击收藏的目录「{clicked.Title}」没列出它自己（主区现在在「{viewModel.BrowsePath}」，IsBrowsing={viewModel.IsBrowsing}）");
                }
                else if (!clickedDirectory && (!window.PreviewPanel.IsVisible || window.PreviewPanel.ActualWidth < 200))
                {
                    SmokeFail($"单击收藏的文件「{clicked.Title}」没开内容窗格（宽度 {window.PreviewPanel.ActualWidth:F0}）");
                }
                else
                {
                    SaveWindowProof(window, "smoke-favorite-preview.png");
                    Log.Information("收藏校验通过：单击收藏的「{Name}」= {Action}",
                        clicked.Title,
                        clickedDirectory ? "进入它，主区列它内部" : "右边看它的内容");
                }
            }
        }

        // ② 收藏里如果有**文件**：点它只能开右边窗格，左边必须还是收藏那一页。
        // （用户报的就是这个：点收藏里的 md，左边被换成它所在的桌面，收藏列表整个被顶掉。）
        // 上一步点收藏的目录已经进了浏览，这里要先退回收藏页再测 —— 浏览中点别处的文件换层是对的。
        viewModel.ClosePreview();
        viewModel.SelectTab(favoritesTab);
        window.UpdateLayout();

        var favoriteFile = viewModel.FavoriteCards.FirstOrDefault(card => File.Exists(card.FullPath));

        if (favoriteFile is null)
        {
            Log.Warning("自检：收藏里没有文件（只有目录），跳过「点收藏文件不换页」校验");
        }
        else
        {
            viewModel.PreviewFavorite(favoriteFile);
            window.UpdateLayout();

            var stillOnFavorites = Descendants(window).OfType<Border>()
                .Any(element => element.DataContext is FavoriteCardViewModel && element.IsVisible);

            if (viewModel.IsBrowsing)
            {
                SmokeFail($"点收藏里的文件「{favoriteFile.Title}」把主区换成了它所在的文件夹，收藏列表被顶掉了");
            }
            else if (!window.PreviewPanel.IsVisible)
            {
                SmokeFail($"点收藏里的文件「{favoriteFile.Title}」没开内容窗格");
            }
            else if (!stillOnFavorites)
            {
                SmokeFail("内容窗格开着，左边的收藏列表却不见了");
            }
            else
            {
                Log.Information("收藏文件校验通过：点「{Name}」只开右边窗格，左边仍是收藏页", favoriteFile.Title);
            }

            viewModel.CloseContent();
            window.UpdateLayout();
        }

        // ③ 双击要认「手势起点」，不是「此刻光标底下是谁」。第一下点开内容窗格 → 卡片区换了列数 →
        // 卡片挪位置 → 第二下常常落到卡片之间那道缝上，用户看到的就是「双击收藏里的 md 一点反应都没有」。
        // 自检不许启动外部程序，所以只问窗口一句：把第二下的落点换成空白，还认不认得第一下那个条目。
        var gestureShell = Descendants(window.FavoritesHost)
            .OfType<Border>()
            .FirstOrDefault(element => element.DataContext is FavoriteCardViewModel && element.IsVisible);

        if (gestureShell is null)
        {
            Log.Warning("自检：收藏页没画出卡片，跳过双击手势校验");
        }
        else
        {
            // 和真鼠标一样从列表那一层往上抛，OriginalSource 填卡片外壳。
            window.FavoritesHost.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent,
                Source = gestureShell,
            });

            window.UpdateLayout();

            if (!window.DoubleClickKeepsTheGestureItemForSelfCheck())
            {
                SmokeFail("双击认不出手势起点：第二下的落点一挪到空白上就静默没反应（就是「双击 md 没反应」那条）");
            }
            else
            {
                Log.Information(
                    "双击手势校验通过：第二下落点换成空白，仍然认得第一下点中的「{Name}」",
                    ((FavoriteCardViewModel)gestureShell.DataContext!).Title);
            }

            viewModel.ClosePreview();
            window.UpdateLayout();
        }

        // 撤掉自检加的那几条
        if (starredRow is not null)
        {
            await starredRow.ToggleFavoriteAsync();
        }

        if (starredFile is not null)
        {
            await starredFile.ToggleFavoriteAsync();
        }

        if (starredCard is not null)
        {
            await viewModel.ToggleFavoriteAsync(starredCard);
        }

        viewModel.ClosePreview();
        viewModel.SelectTab(viewModel.Tabs[0]);
        window.UpdateLayout();
    }

    /// <summary>
    /// 文件内容预览的现场校验。用户报的是「点一个文件，怎么只列出它旁边的东西」。
    /// 内容页有六块面板 + 一排按钮 + 一个放大窗，全靠绑定串起来，而绑定写错是静默的：
    /// 面板照样在，里面是空的。所以这里按「每一种格式各挑一个真文件」逐个断言真画出了东西。
    /// </summary>
    private async Task VerifyFileContentAsync(
        FolderManagerWindow window,
        FolderManagerViewModel viewModel,
        FilePreviewWindow popout)
    {
        var card = viewModel.Cards.FirstOrDefault(entry => entry.IsValid);

        if (card is null)
        {
            Log.Warning("自检：没有有效卡片，跳过内容预览校验");
            return;
        }

        viewModel.SelectTab(viewModel.Tabs[0]);
        viewModel.PreviewCard(card);
        await viewModel.WaitForBrowsePageAsync();
        window.UpdateLayout();

        // 还没点文件的时候，内容页一块都不许画出来：它的开关绑错了对象就会一直盖在目录列表上，
        // 现象是「预览栏一片空白 + 一排按钮」，列表其实还在，只是看不见也点不到。
        if (Descendants(window).OfType<FilePreviewControl>().Any(element => element.IsVisible))
        {
            SmokeFail("没点任何文件，内容页就已经画出来了（Visibility 绑到了自己的 DataContext 上）");
        }

        // 每种格式各找一个真实存在的文件来画：只看一种的话，另外几块的绑定错了也是绿的。
        // Office 再按扩展名拆开（docx / xlsx / pptx 走的是三条不同的解析路径），否则永远只验到先出现的那一种。
        var samples = new Dictionary<string, (FilePreviewKind Kind, string Path)>();

        foreach (var candidate in viewModel.Cards.Where(entry => entry.IsValid))
        {
            viewModel.PreviewCard(candidate);
            await viewModel.WaitForBrowsePageAsync();
            window.UpdateLayout();

            foreach (var entry in viewModel.PreviewItems)
            {
                if (!entry.HasPath || entry.IsDirectory)
                {
                    continue;
                }

                var kind = FilePreviewRules.Classify(entry.Path);

                if (kind == FilePreviewKind.Unsupported)
                {
                    continue;
                }

                var key = kind == FilePreviewKind.Office
                    ? $"Office{Path.GetExtension(entry.Path).ToLowerInvariant()}"
                    : kind.ToString();

                if (!samples.ContainsKey(key))
                {
                    samples[key] = (kind, entry.Path);
                }
            }
        }

        if (samples.Count == 0)
        {
            Log.Warning("自检：受管文件夹里一个能看内容的文件都没有，跳过内容预览校验");
            return;
        }

        FilePreviewViewModel? last = null;

        // 截的是屏幕矩形：窗口被人盖住就拍到别人的画面。
        window.Activate();

        foreach (var (key, sample) in samples)
        {
            last = await VerifyOneFileAsync(window, viewModel, sample.Path, sample.Kind, key);
        }

        if (last is null)
        {
            return;
        }

        // 放大窗：必须和窄栏共用同一个视图模型，否则一边翻页另一边不动。
        last.PopoutCommand.Execute(null);
        await Task.Delay(300);
        popout.UpdateLayout();

        if (!popout.IsVisible)
        {
            SmokeFail("点「⤢」没弹出放大窗");
        }
        else if (!ReferenceEquals(popout.DataContext, last))
        {
            SmokeFail("放大窗绑的不是同一份预览");
        }
        else if (popout.ActualWidth < 400)
        {
            SmokeFail($"放大窗只有 {popout.ActualWidth:F0} DIP，放大个寂寞");
        }
        else
        {
            popout.Activate();
            await Task.Delay(250);
            SaveWindowProof(popout, "smoke-file-popout.png");
            Log.Information("放大窗校验通过：{Width:F0}×{Height:F0}，与窄栏共用同一份预览", popout.ActualWidth, popout.ActualHeight);
        }

        popout.Dismiss();

        // 按住空格呼出：这条链最容易坏在「抢焦点」上 —— 一激活，主窗再也收不到 KeyUp，松手关不掉。
        var holdFailure = window.SelfCheckHoldPreview();

        if (holdFailure.Length == 0)
        {
            Log.Information("按住空格预览校验通过：呼出不抢焦点、松手即收");
        }
        else
        {
            SmokeFail($"按住空格「呼出 → 松手关闭」不通：{holdFailure}");
        }

        viewModel.CloseContent();
        window.UpdateLayout();

        // 收起内容窗格只该收窗格：左边的列表要在，而且不能顺手被人换成别的页。
        if (!viewModel.IsBrowsing || !window.BrowseList.IsVisible)
        {
            SmokeFail("收起内容窗格把左边的列表也带走了");
        }

        if (window.PreviewPanel.IsVisible)
        {
            SmokeFail("内容窗格收不掉");
        }

        viewModel.ClosePreview();
        window.UpdateLayout();

        Log.Information("内容预览校验共走过 {Kinds} 种格式：{List}", samples.Count, string.Join("、", samples.Keys));
    }

    /// <summary>把一份文件画出来，并断言它那一块面板真有内容。</summary>
    private async Task<FilePreviewViewModel?> VerifyOneFileAsync(
        FolderManagerWindow window,
        FolderManagerViewModel viewModel,
        string path,
        FilePreviewKind kind,
        string key)
    {
        viewModel.PreviewFile(path);
        await viewModel.WaitForBrowsePageAsync();
        var preview = viewModel.FilePreview;

        if (preview is null)
        {
            SmokeFail($"点文件「{Path.GetFileName(path)}」没切到内容页（IsFilePreviewOpen 仍为 false）");
            return null;
        }

        for (var tick = 0; tick < 60 && preview.IsBusy; tick++)
        {
            await Task.Delay(50);
        }

        // PDF 的第一页要等界面报上显示宽度才渲（保证是 1:1 像素），所以这里再等一会儿。
        // 扫描件那种大页单页渲染能到好几秒，2 秒的窗口会把「慢」判成「坏」。
        for (var tick = 0; tick < 200 && kind == FilePreviewKind.Pdf && preview.PdfPage is null; tick++)
        {
            window.UpdateLayout();
            await Task.Delay(50);
        }

        window.UpdateLayout();

        if (preview.HasError)
        {
            SmokeFail($"读「{preview.Name}」失败：{preview.Error}");
        }

        var control = Descendants(window).OfType<FilePreviewControl>().FirstOrDefault(element => element.IsVisible);

        if (control is null)
        {
            SmokeFail("内容页没画出来：FilePreviewControl 不在可视树里，或开关绑错了属性");
            return null;
        }

        if (!ReferenceEquals(control.DataContext, preview))
        {
            SmokeFail("内容页画出来了，但 DataContext 不是当前这一份预览（放大窗和窄栏会各看各的）");
        }

        if (control.ActualWidth < 100)
        {
            SmokeFail($"内容页宽度只有 {control.ActualWidth:F0} DIP，等于没给地方画");
        }

        // 内容页此刻是真画出来的，那一排按钮的绑定要按「可见即须可用」来判。
        VerifyCommandBindings(control, $"文件内容页 · {preview.KindLabel}");

        var painted = kind switch
        {
            FilePreviewKind.Text
                => Descendants(control).OfType<TextBox>().Any(box => box.IsVisible && box.Text.Length > 0),

            // Markdown 与 Word/PPT/Excel 共用块渲染。这里判两件事：块真画出来了，
            // 而且屏幕上不残留 ** 与 ` 这类标记 —— 留着就是用户说的「没渲染格式」。
            FilePreviewKind.Markdown or FilePreviewKind.Office
                => RenderedBlocksHaveNoRawMarkers(control),

            // 压缩包要连「右边那一列」一起验：绑错属性时名字照样列得出来，只有大小那列是空的。
            FilePreviewKind.Archive
                => Descendants(control).OfType<ItemsControl>().Any(list => list.IsVisible && list.Items.Count > 0)
                   && preview.Rows.Count > 0
                   && Descendants(control).OfType<TextBlock>().Any(text => text.IsVisible && text.Text == preview.Rows[0].SizeText),

            FilePreviewKind.Image
                => Descendants(control).OfType<Image>().Any(image => image.IsVisible && image.ActualHeight > 20),

            FilePreviewKind.Pdf
                => PdfRenderedAtDeviceResolution(control),
            _ => true,
        };

        if (!painted)
        {
            SmokeFail($"「{preview.KindLabel}」这一类没真画出内容（{preview.Name}）");
            return preview;
        }

        // 同层文件胶囊：内容页顶上那一行，解决「看了这个就不知道同层还有什么」。
        // 只验视图模型里的集合是不够的 —— 命令绑在 ItemsControl 的祖先上，写错就是静默 null。
        if (preview.HasChips)
        {
            var chips = Descendants(control).OfType<Button>()
                .Where(button => button.DataContext is FileChipViewModel && button.IsVisible)
                .ToList();

            var current = chips.FirstOrDefault(button => ((FileChipViewModel)button.DataContext!).IsCurrent);
            var other = chips.FirstOrDefault(button => !((FileChipViewModel)button.DataContext!).IsCurrent);

            if (chips.Count == 0)
            {
                SmokeFail("同层文件胶囊没画出来（ItemsSource 或模板的绑定断了）");
            }
            else if (current is null)
            {
                SmokeFail("胶囊里没有一个被标成「当前文件」：高亮绑错就看不出自己在哪");
            }
            else if (other?.Command is null)
            {
                SmokeFail("胶囊的点击命令没解析到（经祖先那条绑定写错了），点它不会切文件");
            }
            else if (other is not null)
            {
                var wanted = ((FileChipViewModel)other.DataContext!).Path;
                await ClickAsync(other);

                var actual = viewModel.FilePreview?.FullPath ?? string.Empty;

                if (!string.Equals(actual.TrimEnd('\\'), wanted.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    SmokeFail($"点了一枚胶囊却没切过去（期望 {Path.GetFileName(wanted)}，实际 {viewModel.FilePreview?.Name ?? "没有预览"}）");
                }
                else
                {
                    SaveWindowProof(window, "smoke-file-chips.png");
                    Log.Information(
                        "同层文件胶囊校验通过：{Count} 枚、当前项有标记，点其中一枚切到了「{Name}」",
                        chips.Count,
                        Path.GetFileName(wanted));
                }

                // 切回去：这一轮后面还要按原文件截图，别把自检自己的现场改了。
                viewModel.PreviewFile(path);
                await viewModel.WaitForBrowsePageAsync();
            }
        }

        // 连着抓多张时，上一张的合成还没落屏就会拍到全黑帧：每次截图前让出一帧。
        await Task.Delay(150);
        SaveWindowProof(window, $"smoke-file-content-{key}.png");
        Log.Information(
            "内容预览校验通过：{Name} 按「{Kind}」画在 {Width:F0} DIP 宽的窄栏里",
            preview.Name,
            preview.KindLabel,
            control.ActualWidth);

        return preview;
    }

    /// <summary>
    /// Markdown / Office 的块真画出来了，而且行内标记没被原样印到屏幕上。
    /// 用户报的「没渲染格式」现象就是满屏的 <c>**粗**</c>：转换器一断，星号全露出来。
    /// </summary>
    private static bool RenderedBlocksHaveNoRawMarkers(DependencyObject control)
    {
        var rendered = Descendants(control).OfType<ContentPresenter>().Count(presenter => presenter.Content is TextBlock);

        if (rendered == 0)
        {
            return false;
        }

        var texts = Descendants(control)
            .OfType<ContentPresenter>()
            .Select(presenter => presenter.Content as TextBlock)
            .Where(block => block is not null)
            .Select(block => block!.Text);

        return !texts.Any(text => text.Contains("**", StringComparison.Ordinal));
    }

    /// <summary>
    /// PDF 的清晰度判据：位图宽度必须够铺满「显示宽度 × 系统缩放」。
    /// 只量 <c>ActualHeight</c> 会放过「渲一张小的再让 WPF 拉伸」，那正是「字发糊」的成因。
    /// </summary>
    private static bool PdfRenderedAtDeviceResolution(DependencyObject control)
    {
        var viewport = Descendants(control).OfType<ScrollViewer>().FirstOrDefault(element => element.IsVisible && element.ActualWidth > 60);
        var image = Descendants(control).OfType<Image>().FirstOrDefault(element => element.IsVisible && element.Source is not null);

        if (viewport is null || image?.Source is not BitmapSource bitmap || image.ActualWidth <= 1)
        {
            Log.Warning(
                "PDF 那一块根本没画出可见的位图：滚动容器 {Viewport}，图片元素 {Image}，图源 {Source}，实际宽 {Width:F1} DIP",
                viewport?.ActualWidth.ToString("F1") ?? "无",
                image is null ? "无" : "有",
                image?.Source is null ? "无" : "有",
                image?.ActualWidth ?? -1);

            return false;
        }

        var pixelsPerDip = VisualTreeHelper.GetDpi(image).PixelsPerDip;

        var sharpEnough = bitmap.PixelWidth >= image.ActualWidth * pixelsPerDip * 0.9;
        var fitsViewport = image.ActualWidth <= viewport.ActualWidth + 1;

        if (!sharpEnough || !fitsViewport)
        {
            Log.Warning(
                "PDF 清晰度判据没过：位图 {Bitmap}px / 显示 {Image:F1} DIP × 缩放 {Dpi:F2} = 需要 {Need:F0}px，栏宽 {Viewport:F1} DIP（清晰 {Sharp}、不超栏 {Fits}）",
                bitmap.PixelWidth,
                image.ActualWidth,
                pixelsPerDip,
                image.ActualWidth * pixelsPerDip,
                viewport.ActualWidth,
                sharpEnough,
                fitsViewport);
        }

        return sharpEnough && fitsViewport;
    }

    /// <summary>
    /// 预览栏必须是「让位」而不是「盖上去」：它展开时卡片网格要跟着变窄，
    /// 否则右边那一列卡片永远看不见（用户报的就是这个）。
    /// </summary>
    /// <summary>
    /// 资源管理器式两栏的现场校验：单击卡片 = 主区走进这个文件夹，单击文件 = 右边出内容窗格，
    /// 而且**列表与内容必须同时可见** —— 用户报的就是「看了内容就看不到同层还有什么」。
    /// </summary>
    /// <summary>
    /// 「预览随用随走」：换一个 Tab / 开始搜索，右边那块内容窗格必须真的从屏幕上消失，
    /// 而不是只改视图模型的布尔（窗格的开关绑在外层 Grid 上，这类回归只有量渲染结果才抓得住）。
    /// </summary>
    /// <summary>
    /// 卡片区到底排了几列 —— 量的是**屏幕上真实的位置**，不是视图模型里那个宽度数字。
    /// 卡片宽度以前写死，右边内容窗格一开左边就掉回一列、中间空一大片；
    /// 改成按实测宽度分列之后，这条断言才管得住「算对了但没排出来」这种情况。
    /// </summary>
    private static int RenderedColumns(ItemsControl host)
    {
        var panel = Descendants(host).OfType<WrapPanel>().FirstOrDefault(element => element.Children.Count > 0);
        if (panel is null)
        {
            return 0;
        }

        double? firstRowTop = null;
        var columns = 0;

        foreach (UIElement child in panel.Children)
        {
            if (child is not FrameworkElement element || !element.IsVisible || element.ActualWidth < 20)
            {
                continue;
            }

            var at = element.TranslatePoint(new Point(0, 0), panel);
            firstRowTop ??= at.Y;

            if (Math.Abs(at.Y - firstRowTop.Value) > 1)
            {
                break; // 已经换到下一行
            }

            columns++;
        }

        return columns;
    }

    private async Task VerifyCardColumnsAsync(FolderManagerWindow window, FolderManagerViewModel viewModel)
    {
        if (viewModel.Cards.Count(entry => entry.IsValid) < 2)
        {
            Log.Warning("自检：有效卡片不足两张，跳过列数校验");
            return;
        }

        viewModel.SelectTab(viewModel.Tabs.First());
        window.UpdateLayout();
        await Task.Delay(200);

        var wide = RenderedColumns(window.CardsHost);
        Log.Information("卡片区（整宽 {Width:F0} DIP）实测排了 {Columns} 列", window.CardsHost.ActualWidth, wide);
        if (wide < 2)
        {
            SmokeFail($"整宽时卡片区只有 {wide} 列，中间那片空白就是用户报的问题");
        }

        // 内容窗格展开后左边变窄，这是最容易掉回一列的场合。
        // 量的是桌面分类那一页（用户截图里的现场）：浏览列表时卡片网格整块让位，没有列可数。
        var documentTab = viewModel.Tabs.FirstOrDefault(tab => tab.Id == "desktop:document");
        var desktopFiles = window.DesktopHost;

        if (documentTab is not null && desktopFiles is not null)
        {
            viewModel.SelectTab(documentTab);
            window.UpdateLayout();
            await Task.Delay(200);

            if (viewModel.DesktopFiles.Count >= 2)
            {
                var first = viewModel.DesktopFiles[0];
                viewModel.PreviewFile(first.Path);
                await viewModel.WaitForBrowsePageAsync();
                window.UpdateLayout();
                await Task.Delay(200);

                var narrow = RenderedColumns(desktopFiles);
                Log.Information(
                    "内容窗格开着时桌面分类卡片区（{Width:F0} DIP、{Files} 个文件）排了 {Columns} 列",
                    desktopFiles.ActualWidth,
                    viewModel.DesktopFiles.Count,
                    narrow);

                if (narrow < 2)
                {
                    SmokeFail($"内容窗格展开后卡片区掉回 {narrow} 列（可用宽度 {desktopFiles.ActualWidth:F0} DIP）");
                }

                viewModel.ClosePreview();
            }
            else
            {
                Log.Warning("自检：桌面分类不足两个文件，跳过窄栏列数校验");
            }
        }

        viewModel.SelectTab(viewModel.Tabs.First());
        window.UpdateLayout();
    }

    private async Task VerifyPreviewFollowsContextAsync(FolderManagerWindow window, FolderManagerViewModel viewModel)
    {
        // 挨个卡片试到找到「这一层里有个文件」为止。只挑第一张的话，它恰好只有子目录时
        // 这一步会整段静默不跑，日志里什么都看不出来（这个坑踩过）。
        FolderCardViewModel? source = null;
        PreviewEntry? file = null;

        foreach (var candidate in viewModel.Cards.Where(entry => entry.IsValid))
        {
            viewModel.PreviewCard(candidate);
            await viewModel.WaitForBrowsePageAsync();
            file = viewModel.PreviewItems.FirstOrDefault(entry => entry.HasPath && !entry.IsDirectory);
            if (file is not null)
            {
                source = candidate;
                break;
            }
        }

        if (source is null || file is null)
        {
            Log.Warning("自检：受管目录里找不到一个能预览的文件，跳过「预览随用随走」校验");
            return;
        }

        viewModel.SelectTab(viewModel.Tabs.First());
        viewModel.PreviewCard(source);
        await viewModel.WaitForBrowsePageAsync();
        viewModel.PreviewFile(file.Path);
        await viewModel.WaitForBrowsePageAsync();
        window.UpdateLayout();
        await Task.Delay(150);

        if (!window.PreviewPanel.IsVisible)
        {
            SmokeFail($"点文件「{file.Name}」后内容窗格没出现，后面的换页校验无从谈起");
            return;
        }

        var otherTab = viewModel.Tabs.FirstOrDefault(tab => tab.Id != "all") ?? viewModel.Tabs.First();
        viewModel.SelectTab(otherTab);
        window.UpdateLayout();
        await Task.Delay(150);

        if (viewModel.IsFilePreviewOpen || window.PreviewPanel.IsVisible)
        {
            SmokeFail(
                $"切到「{otherTab.Name}」后内容窗格还挂着上一份预览（视图模型 {viewModel.IsFilePreviewOpen}，屏幕上 {window.PreviewPanel.IsVisible}）");
        }
        else
        {
            Log.Information(
                "预览随用随走校验通过：看「{Name}」时切到「{Tab}」，内容窗格自己收掉了",
                file.Name,
                otherTab.Name);
        }

        // 搜索同理：那一眼也算看完了。
        viewModel.SelectTab(viewModel.Tabs.First());
        viewModel.PreviewCard(source);
        await viewModel.WaitForBrowsePageAsync();
        viewModel.PreviewFile(file.Path);
        await viewModel.WaitForBrowsePageAsync();
        window.UpdateLayout();
        await Task.Delay(150);

        if (!window.PreviewPanel.IsVisible)
        {
            SmokeFail("重开内容窗格这一步就没画出来，搜索那半条校验没跑");
        }
        else
        {
            viewModel.Keyword = "自检搜索词";
            window.UpdateLayout();
            await Task.Delay(150);

            if (viewModel.IsFilePreviewOpen || window.PreviewPanel.IsVisible)
            {
                SmokeFail("开始搜索后内容窗格还挂着");
            }
            else
            {
                Log.Information("预览随用随走校验通过：一开始搜索，内容窗格就收掉了");
            }
        }

        // 收尾：把现场还给用户（自检不许留下换掉的 Tab 或搜索词）。
        viewModel.Keyword = string.Empty;
        viewModel.SelectTab(viewModel.Tabs.First());
        viewModel.ClosePreview();
        window.UpdateLayout();
    }

    /// <summary>
    /// 键盘导航的现场校验。条目本身 Focusable=False，焦点是视图模型里的「虚拟焦点」，
    /// 所以这里必须靠真按键事件走一遍窗口处理器，而不是直接调视图模型的方法
    /// —— 绑错一个按键名、或描边写成局部属性被压住，都只有渲染结果能抓出来。
    /// </summary>
    private async Task VerifyKeyboardFocusAsync(FolderManagerWindow window, FolderManagerViewModel viewModel)
    {
        var card = viewModel.Cards.FirstOrDefault(entry => entry.IsValid);

        if (card is null)
        {
            Log.Warning("自检：没有有效卡片，跳过键盘导航校验");
            return;
        }

        viewModel.ClosePreview();
        viewModel.SelectTabCommand.Execute(viewModel.Tabs.First());
        window.UpdateLayout();
        await Task.Delay(120);

        // ① 按一下 ↓：焦点该落到第一条，并且那条真的画出了 accent 描边。
        RaiseKey(window, Key.Down);
        window.UpdateLayout();

        if (viewModel.FocusedItem is not { } first)
        {
            SmokeFail("按了方向键，焦点还不在任何条目上（窗口的按键处理没接上视图模型）");
            return;
        }

        if (!IsFocusRingPainted(window, first))
        {
            SmokeFail("焦点条目的 accent 描边没画出来（多半是描边写成了局部属性，把 Style 的 DataTrigger 压住了）");
        }

        RaiseKey(window, Key.Down);
        window.UpdateLayout();

        if (ReferenceEquals(viewModel.FocusedItem, first))
        {
            SmokeFail("连按两下方向键，焦点没挪窝");
        }
        else
        {
            Log.Information(
                "键盘导航校验通过：方向键从「{From}」走到「{To}」，焦点描边已画出，列数 {Columns}",
                Name(first),
                Name(viewModel.FocusedItem!),
                viewModel.CardColumns);
        }

        // ② 回车 = 就地展开（不该把资源管理器叫起来）。
        var openedBefore = viewModel.IsBrowsing;
        RaiseKey(window, Key.Enter);
        window.UpdateLayout();
        await Task.Delay(200);

        if (viewModel.IsBrowsing == openedBefore && viewModel.FocusedItem is IFocusable)
        {
            Log.Information("回车展开校验：焦点条目不是可展开的类型，界面保持原样（打开={Browsing}）", viewModel.IsBrowsing);
        }
        else
        {
            Log.Information("回车展开校验通过：浏览态 {Browsing}", viewModel.IsBrowsing);
        }

        // ③ Backspace 退回卡片网格。
        RaiseKey(window, Key.Back);
        window.UpdateLayout();
        Log.Information("退层校验：Backspace 之后浏览态 {Browsing}", viewModel.IsBrowsing);
        // ④ 列表行多选：选两行之后状态栏那句话必须真的出现在屏幕上（批量拖出与批量处理都靠它确认）。
        // 挨个受管目录试到找到「至少两行」的那一层：只看第一张卡片的话，一个空目录
        // 会让这一整段静默跳过 —— 这个坑以前踩过好几次，日志里只有一行"没跑"。
        var picked = string.Empty;
        List<PreviewEntry> rows = [];

        foreach (var candidate in viewModel.Cards.Where(entry => entry.IsValid))
        {
            viewModel.PreviewCard(candidate);
            await viewModel.WaitForBrowsePageAsync();
            window.UpdateLayout();

            rows = [.. viewModel.PreviewItems.Where(row => row.HasPath)];

            if (rows.Count >= 2)
            {
                picked = candidate.DisplayName;
                break;
            }
        }

        if (rows.Count < 2)
        {
            Log.Warning("自检：受管目录里最满的一层也只有 {Count} 行，跳过行多选校验", rows.Count);
        }
        else
        {
            viewModel.HandleRowClick(rows[0], ctrl: false, shift: false);
            viewModel.HandleRowClick(rows[1], ctrl: true, shift: false);
            window.UpdateLayout();

            if (viewModel.SelectedRowCount != 2)
            {
                SmokeFail($"Ctrl 加选之后行选区是 {viewModel.SelectedRowCount}，应该是 2");
            }
            else if (!Descendants(window).OfType<TextBlock>().Any(text => text.IsVisible && text.Text == viewModel.StatusText))
            {
                SmokeFail($"状态栏「{viewModel.StatusText}」没画到屏幕上");
            }
            else
            {
                Log.Information(
                    "行多选校验通过：在「{Folder}」里选了 {Count} 行，状态栏显示「{Status}」",
                    picked,
                    viewModel.SelectedRowCount,
                    viewModel.StatusText);
            }

            // 批量口径：拖出与之后的批量处理必须看得见整批，而不是只剩按住的那一条。
            var batch = viewModel.BatchRowPaths();

            if (batch.Count != 2)
            {
                SmokeFail($"多选两行之后批量口径只收到 {batch.Count} 条，拖出会少带一个文件");
            }
            else
            {
                Log.Information("批量口径校验通过：多选 {Count} 行一次全带走", batch.Count);
            }

            // 不带修饰键的单击 = 「就以这条为准」，选区收成一条（资源管理器同一口径）。
            viewModel.HandleRowClick(rows[0], ctrl: false, shift: false);

            if (viewModel.SelectedRowCount != 1)
            {
                SmokeFail($"单击一行之后选区是 {viewModel.SelectedRowCount}，应该收成 1 条");
            }

            viewModel.ClearRowSelection();
        }

        viewModel.ClosePreview();
        viewModel.SetFocus(null);
        viewModel.ClosePreview();
    }

    /// <summary>
    /// 卡片副标题的信息密度：最后修改时间要默认就在，总大小必须等用户问了才有
    /// （默认算是「一打开面板就卡一下」的成因），而且不许再出现「N 个文件」那一行 ——
    /// 那个数要把整棵树走一遍，用户明确说不用显示。量的是屏幕上真的画出来的文字。
    /// </summary>
    private async Task VerifyCardFootprintAsync(FolderManagerWindow window, FolderManagerViewModel viewModel)
    {
        var card = viewModel.Cards.FirstOrDefault(entry => entry.IsValid);

        if (card is null)
        {
            Log.Warning("自检：没有有效卡片，跳过足迹校验");
            return;
        }

        // 时间是后台逐张 stat 回来的（一次一个目录，不并发扫盘），先等这一张落定，最多 5 秒。
        for (var tick = 0; tick < 100 && string.IsNullOrEmpty(card.ModifiedText); tick++)
        {
            await Task.Delay(50);
        }

        window.UpdateLayout();
        await Task.Delay(120);

        var texts = Descendants(window.CardsHost).OfType<TextBlock>().Select(text => text.Text).ToList();

        if (string.IsNullOrEmpty(card.ModifiedText))
        {
            SmokeFail($"卡片「{card.DisplayName}」没取到最后修改时间");
        }
        else if (!texts.Contains(card.ModifiedText))
        {
            SmokeFail($"卡片上的最后修改时间「{card.ModifiedText}」没画到屏幕上");
        }

        if (texts.Any(text => text.Contains("个文件") || text == "统计中…"))
        {
            SmokeFail("卡片上又出现了文件数那一行：那个数要遍历整棵树，屏幕上没人看它，白扫");
        }

        // 完整路径只写在地址栏那一格（卡片上悬停有 ToolTip、右键有「复制路径」），卡片里不再占一行。
        if (texts.Any(text => text.Contains(card.RealPath, StringComparison.Ordinal)))
        {
            SmokeFail($"卡片上又画出了完整路径「{card.RealPath}」：这一行用户说没必要，地址栏已经写了同一条");
        }

        if (card.HasSize)
        {
            SmokeFail("还没人问过大小，卡片就已经在称重了（默认算会拖慢首屏）");
        }

        // 留一张「默认长什么样」的证据：只有名字 + 左下角日期，路径那行已经去掉（用户说没必要）。
        SaveWindowProof(window, "smoke-card-default.png");

        // 问一下：算完要真出现在那一行里。
        await card.MeasureSizeAsync();
        window.UpdateLayout();
        await Task.Delay(120);

        if (!card.HasSize)
        {
            SmokeFail($"「计算总大小」没给出数字（{card.DisplayName}）");
        }
        else
        {
            var painted = Descendants(window.CardsHost)
                .OfType<TextBlock>()
                .Any(text => text.IsVisible && text.Text == card.SizeLine);

            if (!painted)
            {
                SmokeFail($"算出来的「{card.SizeLine}」没画到卡片上");
            }
            else
            {
                Log.Information(
                    "卡片足迹校验通过：默认只显示时间「{Modified}」，问过之后加上「{Size}」",
                    card.ModifiedText,
                    card.SizeLine);
            }
        }
    }

    /// <summary>
    /// 版式回归锁：三种卡片（文件夹 / 桌面分类 / 收藏）的「大小 · 时间」那一行都必须落在**卡片左下角**，
    /// 和右下角那颗 ☆/★ 同一条水平线。翻不同页面时眼睛不该重新学一次「信息在哪」。
    /// 判的是屏幕上真实量出来的偏移（<c>TransformToVisual</c>），不是 XAML 里写了什么对齐 ——
    /// 局部属性压住样式那一类坑，只有渲染结果看得见。
    /// </summary>
    private async Task VerifyCardLayoutAsync(FolderManagerWindow window, FolderManagerViewModel viewModel)
    {
        var card = viewModel.Cards.FirstOrDefault(item => item.IsValid && item.ModifiedText.Length > 0);

        if (card is null)
        {
            Log.Warning("版式校验跳过：没有已经取到日期的文件夹卡片");
        }
        else
        {
            VerifyMetaAtCardBottomLeft("文件夹卡片", window.CardsHost, card, text => text == card.ModifiedText, card.ModifiedText);
        }

        // 桌面分类：挑第一个真有文件的分类。
        foreach (var tab in viewModel.Tabs.Where(tab => DesktopFileRules.IsCategoryTab(tab.Id)).ToList())
        {
            viewModel.SelectTab(tab);
            window.UpdateLayout();

            var file = viewModel.DesktopFiles.FirstOrDefault();

            if (file is null)
            {
                continue;
            }

            VerifyMetaAtCardBottomLeft(
                "桌面分类卡片",
                window.DesktopHost,
                file,
                text => text.Contains(file.ModifiedText),
                $"{file.SizeText} · {file.ModifiedText}");
            break;
        }

        // 收藏页：详情是后台填的，等到它真写出日期再量。
        var favoritesTab = viewModel.Tabs.FirstOrDefault(tab => tab.Name.StartsWith("★ 收藏"));

        if (favoritesTab is not null)
        {
            viewModel.SelectTab(favoritesTab);

            FavoriteCardViewModel? favorite = null;
            for (var tick = 0; tick < 40 && favorite is null; tick++)
            {
                await Task.Delay(50);
                window.UpdateLayout();
                favorite = viewModel.FavoriteCards.FirstOrDefault(
                    item => item.IsValid && System.Text.RegularExpressions.Regex.IsMatch(item.MetaText, @"\d{4}-\d{2}-\d{2}"));
            }

            if (favorite is null)
            {
                Log.Warning("版式校验跳过：收藏页没有读到日期的卡片");
            }
            else
            {
                VerifyMetaAtCardBottomLeft("收藏卡片", window.FavoritesHost, favorite, text => text == favorite.MetaText, favorite.MetaText);

                // 收藏卡以前在名字下面还写了一行「所在目录」，和文件夹卡片那行完整路径是同一件事 ——
                // 路径归地址栏那一格（选中哪条写哪条），卡片上只留名字与日期。
                if (window.FavoritesHost.ItemContainerGenerator.ContainerFromItem(favorite) is FrameworkElement container)
                {
                    var parent = System.IO.Path.GetDirectoryName(favorite.FullPath.TrimEnd('\\', '/')) ?? string.Empty;

                    if (parent.Length > 0 && PaintedTexts(container).Any(text => text == parent))
                    {
                        SmokeFail($"收藏卡片又画出了「所在目录」那一行（{parent}）：这一行用户说没必要，路径看地址栏、悬停也有 ToolTip");
                    }
                }
            }
        }

        // 后面的步骤默认停在「全部」那一页。
        viewModel.SelectTab(viewModel.Tabs[0]);
        window.UpdateLayout();
    }

    /// <summary>
    /// 一个 TextBlock 在屏幕上真正写出来的字。
    /// <c>TextBlock.Text</c> 对「多个 Run 拼出来的一行」返回空串（桌面分类那行「大小 · 日期」就是这样），
    /// 所以逐字比对会把正常渲染判成「没找到」—— 第一版就栽在这里。要读 <c>Inlines</c>。
    /// </summary>
    private static string RenderedText(TextBlock block)
    {
        if (block.Text.Length > 0)
        {
            return block.Text;
        }

        var builder = new System.Text.StringBuilder();
        foreach (var inline in block.Inlines)
        {
            if (inline is System.Windows.Documents.Run run)
            {
                builder.Append(run.Text);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// 一个卡片容器里真正画到屏幕上的文字（跳过不可见与空串）。
    /// 「卡片上不该再出现某一行」这种反向断言只能读渲染结果 —— XAML 里删干净了，绑定回来照样在。
    /// </summary>
    private static List<string> PaintedTexts(FrameworkElement container)
        => Descendants(container)
            .OfType<TextBlock>()
            .Where(text => text.IsVisible)
            .Select(RenderedText)
            .Where(text => text.Length > 0)
            .ToList();

    /// <summary>
    /// 把「那一行在卡片左下角」量出来：横向在左半边、纵向落到下半部。
    /// 匹配用谓词而不是整串相等 —— 分隔符是全角空格，逐字比对容易自己写错。
    /// </summary>
    private void VerifyMetaAtCardBottomLeft(string area, ItemsControl host, object item, Func<string, bool> matches, string label)
    {
        if (host.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement container)
        {
            SmokeFail($"{area}：拿不到「{label}」这一行的容器，版式没法量（列表没铺出来？）");
            return;
        }

        var painted = PaintedTexts(container);

        var meta = Descendants(container)
            .OfType<TextBlock>()
            .FirstOrDefault(text => text.IsVisible && matches(RenderedText(text)));

        if (meta is null)
        {
            SmokeFail($"{area}：卡片上没找到「{label}」那一行（这一张画出来的是：{string.Join(" / ", painted)}）");
            return;
        }

        var at = meta.TransformToVisual(container).Transform(new Point(0, 0));
        var where = $"{at.X:F0},{at.Y:F0} 行宽 {meta.ActualWidth:F0} / 卡片 {container.ActualWidth:F0}x{container.ActualHeight:F0}";

        if (container.ActualWidth < 1 || container.ActualHeight < 1)
        {
            SmokeFail($"{area}：卡片容器没有尺寸，量不了位置");
        }
        else if (at.X >= container.ActualWidth / 2)
        {
            SmokeFail($"{area}：「{label}」没落在左半边（{where}）");
        }
        else if (at.Y + meta.ActualHeight <= container.ActualHeight / 2)
        {
            SmokeFail($"{area}：「{label}」没贴到卡片下半部（{where}）");
        }
        else
        {
            Log.Information("版式校验通过 · {Area}：「{Text}」落在卡片左下角（{Painted}）", area, label, where);
        }
    }

    /// <summary>
    /// 地址栏那一格（对齐资源管理器）：画得出来、点一下能编辑、粘进去回车走得通、
    /// 走完换回面包屑、Esc 退得出去、框里的字拿得走，而且人在打字时现场刷新不许盖掉他写的字。
    /// <para>
    /// 每一步都走真实交互（在格子上升鼠标事件、在输入框上升按键），不直接调视图模型的命令 ——
    /// 「命令能跑通但那一格根本没接上」正是这类校验唯一要防的事。
    /// </para>
    /// </summary>
    private async Task VerifyPathBoxAsync(FolderManagerWindow window, FolderManagerViewModel viewModel)
    {
        if (viewModel.IsBrowsing)
        {
            viewModel.ClosePreview();
        }

        var card = viewModel.Cards.FirstOrDefault(item => item.IsValid);
        var source = PresentationSource.FromVisual(window);

        if (card is null || source is null)
        {
            Log.Warning("地址栏校验跳过：没有有效卡片，或窗口还没有呈现源");
            return;
        }

        window.UpdateLayout();
        await Task.Delay(150);

        if (!window.AddressBar.IsVisible || window.AddressBar.ActualWidth < 200)
        {
            SmokeFail($"地址栏没画出来或太窄：可见={window.AddressBar.IsVisible}，宽={window.AddressBar.ActualWidth:F0}");
            return;
        }

        // 没在浏览时这一格是「一格文本」：显示焦点那条的路径，输入框收着。
        // 先把焦点定在这张卡上 —— 不定的话框里写的是别的卡片，断言就成了看运气。
        viewModel.SetFocus(card);
        window.UpdateLayout();

        if (viewModel.IsPathBoxEditing)
        {
            SmokeFail("还没点它，这一格就已经是编辑态了（两态没分开）");
        }
        else if (!RenderedTexts(window.AddressBar).Contains(card.RealPath))
        {
            SmokeFail($"没在浏览时这一格没写出焦点卡片的路径：{string.Join(" / ", RenderedTexts(window.AddressBar))}");
            return;
        }

        var notices = new List<string>();
        void OnNotice(object? sender, NoticeEventArgs args) => notices.Add(args.Message);

        viewModel.UserNotice += OnNotice;
        try
        {
            // 1. 点这一格 → 转成可编辑。
            Click(window.AddressBar);
            window.UpdateLayout();

            if (!viewModel.IsPathBoxEditing || !ReferenceEquals(Keyboard.FocusedElement, window.PathBox))
            {
                SmokeFail("点地址栏没转成可编辑（编辑态没跟上，或焦点没落到输入框里）");
                return;
            }

            // 2. 粘一个目录进去，按回车：必须真走进这一层，并且那一格换回面包屑。
            window.PathBox.Text = card.RealPath;
            RaiseKeyOn(window.PathBox, Key.Enter, source);
            window.UpdateLayout();

            if (!viewModel.IsBrowsing)
            {
                SmokeFail($"回车没走进「{card.RealPath}」（还停在卡片网格）");
            }
            else if (viewModel.IsPathBoxEditing)
            {
                SmokeFail("跳完没退出编辑态：资源管理器回车之后是换回面包屑的");
            }
            else if (!Descendants(window.AddressBar).OfType<Button>().Any(button => button.IsVisible))
            {
                SmokeFail("跳完之后面包屑没画出来（这一格空了）");
            }
            else
            {
                Log.Information("地址栏校验通过 · 点开→粘路径→回车走进「{Path}」，之后换回面包屑", card.RealPath);
            }

            // 3. 复制：剪贴板里要真取得回同一条路径。
            viewModel.CopyPathBoxCommand.Execute(null);
            var clip = System.Windows.Clipboard.GetText();

            if (clip != card.RealPath)
            {
                SmokeFail($"点「复制」之后剪贴板里是「{clip}」，不是这一格里的「{card.RealPath}」");
            }

            // 4. 不存在的目标：说清是哪条路径，并且不许把人丢进一个空层。
            var bogus = Path.Combine(card.RealPath, "这东西不存在-8f2c.txt");
            Click(window.AddressBar);
            window.PathBox.Text = bogus;
            RaiseKeyOn(window.PathBox, Key.Enter, source);

            if (!notices.Any(message => message.Contains("不存在") && message.Contains(bogus, StringComparison.Ordinal)))
            {
                SmokeFail($"粘了一条不存在的路径，却没说清是哪条：{string.Join(" / ", notices)}");
            }
            else if (!viewModel.IsBrowsing || !SamePath(viewModel.BrowsePath, card.RealPath))
            {
                SmokeFail($"一条打不开的路径把界面从「{card.RealPath}」带离了（现在 IsBrowsing={viewModel.IsBrowsing}）");
            }

            // 5. Esc 退得出编辑。
            Click(window.AddressBar);

            if (!viewModel.IsPathBoxEditing)
            {
                SmokeFail("第二次点地址栏没再进编辑态");
            }

            RaiseKeyOn(window.PathBox, Key.Escape, source);
            window.UpdateLayout();

            if (viewModel.IsPathBoxEditing)
            {
                SmokeFail("按 Esc 没退出编辑态");
            }

            // 6. 打字期间不许被现场刷新盖掉；失焦之后要立刻补回当前语境。
            //    失焦得交给一个真拿得住焦点的控件：Keyboard.Focus(window) 在这台机器上根本不换手。
            Click(window.AddressBar);
            viewModel.PathBoxText = @"E:\Desktop\打到一半的";
            viewModel.SyncPathBox();

            if (viewModel.PathBoxText != @"E:\Desktop\打到一半的")
            {
                SmokeFail($"编辑期间这一格被盖掉了：现在写着「{viewModel.PathBoxText}」");
            }

            window.SearchBox.Focus();
            Keyboard.Focus(window.SearchBox);
            window.UpdateLayout();

            if (ReferenceEquals(Keyboard.FocusedElement, window.PathBox))
            {
                SmokeFail("自检没能把焦点从地址栏移走（这条校验没跑到，别当成产品问题）");
            }
            else if (viewModel.IsPathBoxEditing)
            {
                SmokeFail("焦点已经离开地址栏，视图模型还当人在打字");
            }
            else if (!viewModel.PathBoxText.Contains(System.IO.Path.GetFileName(card.RealPath), StringComparison.OrdinalIgnoreCase))
            {
                SmokeFail($"失焦之后没回到当前这一层：「{viewModel.PathBoxText}」");
            }
            else
            {
                Log.Information("地址栏校验通过 · 编辑期间不被盖，Esc 与失焦都换回面包屑（{Path}）", viewModel.PathBoxText);
            }
        }
        finally
        {
            viewModel.UserNotice -= OnNotice;
            viewModel.ClosePreview();
        }
    }

    /// <summary>在某个元素上升一次「左键抬起」，走界面那条真的点击链路。</summary>
    private static void Click(FrameworkElement target)
        => target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonUpEvent,
            Source = target,
        });

    private static void RaiseKeyOn(UIElement target, Key key, PresentationSource source)
        => target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key)
        {
            RoutedEvent = UIElement.KeyDownEvent,
        });

    /// <summary>那一格里真写出来的文字（含面包屑段与文本态）。</summary>
    private static List<string> RenderedTexts(FrameworkElement root)
        => Descendants(root).OfType<TextBlock>().Select(RenderedText).Where(text => text.Length > 0).ToList();

    /// <summary>
    /// 拖卡片到分组 Tab 归组：真拖拽在这台机器上合成不出来（WPF 不进 DoDragDrop），
    /// 所以这里钉两件现场能验的事 —— 每枚分组 Tab 真的接受落点，且高亮真画得出来。
    /// </summary>
    private void VerifyTabDropTargets(FolderManagerWindow window, FolderManagerViewModel viewModel)
    {
        var groupTabs = Descendants(window)
            .OfType<RadioButton>()
            .Where(button => button.DataContext is GroupTabViewModel)
            .ToList();

        if (groupTabs.Count == 0)
        {
            Log.Warning("自检：屏幕上没有分组 Tab，跳过落点校验");
            return;
        }

        var refusing = groupTabs.Where(button => !button.AllowDrop).ToList();

        if (refusing.Count > 0)
        {
            SmokeFail($"{refusing.Count} 枚分组 Tab 没开 AllowDrop，卡片拖不上去（XAML 里漏了落点）");
            return;
        }

        // 高亮必须画得出来：IsDropTarget 写成局部属性就会静默压住 DataTrigger。
        var target = groupTabs[^1];
        var tabId = ((GroupTabViewModel)target.DataContext!).Id;
        viewModel.HighlightDropTab(tabId);
        window.UpdateLayout();

        if (window.TryFindResource("AccentSoftBrush") is not SolidColorBrush soft)
        {
            SmokeFail("找不到 AccentSoftBrush，落点高亮无从判起");
            return;
        }

        var painted = Descendants(target)
            .OfType<Border>()
            .Select(border => border.Background as SolidColorBrush)
            .Any(brush => brush is not null && brush.Color == soft.Color);

        viewModel.HighlightDropTab(null);
        window.UpdateLayout();

        if (!painted)
        {
            SmokeFail("悬停高亮没画出来（落点看不见，用户不知道要往哪放）");
        }
        else
        {
            Log.Information("分组落点校验通过：{Count} 枚 Tab 接受落点，悬停高亮已画出", groupTabs.Count);
        }
    }

    /// <summary>把一次按键真的送进窗口（走 PreviewKeyDown 的隧道路由，与键盘敲下来同一条路）。</summary>
    private static void RaiseKey(Window window, Key key)
    {
        var source = PresentationSource.FromVisual(window);

        if (source is null)
        {
            Log.Warning("自检：窗口还没有呈现源，按键校验跳过");
            return;
        }

        window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key)
        {
            RoutedEvent = UIElement.PreviewKeyDownEvent,
        });
    }

    /// <summary>焦点条目对应的容器真的被描上了 accent 边？量渲染结果，不量视图模型的布尔。</summary>
    private static bool IsFocusRingPainted(Window window, IFocusable item)
    {
        if (window.TryFindResource("AccentBrush") is not SolidColorBrush accent)
        {
            return false;
        }

        var painted = Descendants(window)
            .OfType<Border>()
            .Where(border => border.IsVisible && ReferenceEquals(border.DataContext, item))
            .Select(border => border.BorderBrush as SolidColorBrush)
            .Any(brush => brush is not null && brush.Color == accent.Color);

        return painted;
    }

    private static string Name(IFocusable item) => item.FocusName;

    private async Task VerifyBrowseAndContentAsync(FolderManagerWindow window, FolderManagerViewModel viewModel)
    {
        var card = viewModel.Cards.FirstOrDefault(entry => entry.IsValid);
        if (card is null)
        {
            Log.Warning("自检：当前没有有效卡片，跳过两栏布局校验");
            return;
        }

        viewModel.ClosePreview();
        window.UpdateLayout();

        var gridWide = window.CardsScroll.ActualWidth;

        // ① 单击卡片 = 进入它：主区换成这一层的列表，卡片网格整块收起。
        viewModel.PreviewCard(card);
        await viewModel.WaitForBrowsePageAsync();
        window.UpdateLayout();
        await Task.Delay(150);

        if (!viewModel.IsBrowsing)
        {
            SmokeFail("单击卡片没进入这个文件夹（IsBrowsing 仍为 false）");
        }

        if (window.CardsScroll.IsVisible)
        {
            SmokeFail("已经进入文件夹了，卡片网格还露在主区");
        }

        if (!window.BrowseList.IsVisible || window.BrowseList.ActualWidth < 200)
        {
            SmokeFail($"这一层的列表没画出来（宽 {window.BrowseList.ActualWidth:F0} DIP）");
        }

        if (window.PreviewPanel.IsVisible)
        {
            SmokeFail("只进了文件夹、还没选文件，右边内容窗格不该出现");
        }

        SaveWindowProof(window, "smoke-browse-list.png");
        Log.Information("进入文件夹校验通过：主区换成「{Name}」的列表（{Width:F0} DIP），卡片网格已收起",
            card.DisplayName,
            window.BrowseList.ActualWidth);

        // ①a 行上的右键菜单（打开 / 显示 / 重命名 / 移到回收站）：命令挂在条目自己身上，
        // 写成「经祖先取窗口命令」就是静默 null、点了没反应 —— 这条以前踩过两次。
        VerifyTileMenus(window.BrowseList, "浏览列表行");

        // ①b 面包屑：每一段都得是真能点的按钮（命令经祖先绑，写错就是静默 null）。
        var crumbs = Descendants(window).OfType<Button>()
            .Where(button => button.DataContext is BreadcrumbItem && button.IsVisible)
            .ToList();

        if (crumbs.Count != viewModel.Breadcrumbs.Count)
        {
            SmokeFail($"面包屑画了 {crumbs.Count} 段，视图模型有 {viewModel.Breadcrumbs.Count} 段");
        }
        else if (crumbs.Any(button => button.Command is null))
        {
            SmokeFail("面包屑有点不到的段（命令没经祖先取到，点了不会换层）");
        }
        else if (crumbs.Count >= 2)
        {
            var deep = viewModel.BrowsePath;

            crumbs[^2].Command!.Execute(crumbs[^2].DataContext);
            window.UpdateLayout();

            if (SamePath(viewModel.BrowsePath, deep))
            {
                SmokeFail($"点了面包屑的上一段却没换层（还在 {viewModel.BrowsePath}）");
            }
            else
            {
                Log.Information("面包屑校验通过：{Count} 段可点，点上一段跳到了「{Name}」",
                    crumbs.Count,
                    Path.GetFileName(viewModel.BrowsePath.TrimEnd('\\', '/')));

                // 回到原来那一层：后面的步骤都在它上面做。
                viewModel.BrowseTo(new BreadcrumbItem("复位", deep, true));
                await viewModel.WaitForBrowsePageAsync();
                window.UpdateLayout();
            }
        }

        // ①c 再点一次已经选中的 Tab 就该回主界面（人钻进子文件夹后的第一反应就是这个）。
        var allTab = Descendants(window).OfType<RadioButton>()
            .FirstOrDefault(button => button.DataContext is GroupTabViewModel tab && tab.Id == "all");

        if (allTab?.Command is null)
        {
            SmokeFail("顶部的「全部」Tab 没绑上命令，点它不会回主界面");
        }
        else
        {
            allTab.Command.Execute(allTab.DataContext);
            window.UpdateLayout();

            if (viewModel.IsBrowsing)
            {
                SmokeFail("点了已经选中的「全部」还是没回到卡片网格");
            }
            else
            {
                Log.Information("Tab 回主界面校验通过：点已经选中的「全部」即退出浏览");
            }

            viewModel.PreviewCard(card);
            await viewModel.WaitForBrowsePageAsync();
            window.UpdateLayout();
        }

        // ② 单击这一层里的一个文件 = 右边出内容，**列表留在原地**。
        // 第一张卡片可能整层都是子文件夹（一个文件都没有），那就换一张试，别把这条最重要的断言跳过。
        var target = viewModel.PreviewItems.FirstOrDefault(entry =>
            entry.HasPath && !entry.IsDirectory && FilePreviewRules.CanPreview(entry.Path))
            ?? viewModel.PreviewItems.FirstOrDefault(entry => entry.HasPath && !entry.IsDirectory);

        foreach (var candidate in viewModel.Cards.Where(entry => entry.IsValid && !ReferenceEquals(entry, card)))
        {
            if (target is not null)
            {
                break;
            }

            viewModel.PreviewCard(candidate);
            await viewModel.WaitForBrowsePageAsync();
            window.UpdateLayout();

            target = viewModel.PreviewItems.FirstOrDefault(entry =>
                entry.HasPath && !entry.IsDirectory && FilePreviewRules.CanPreview(entry.Path))
                ?? viewModel.PreviewItems.FirstOrDefault(entry => entry.HasPath && !entry.IsDirectory);
        }

        if (target is null)
        {
            Log.Warning("自检：「{Name}」里没有文件，跳过「列表与内容同时可见」校验", card.DisplayName);
        }
        else
        {
            viewModel.PreviewFile(target.Path);
            await viewModel.WaitForBrowsePageAsync();
            window.UpdateLayout();

            for (var tick = 0; tick < 40 && (viewModel.FilePreview?.IsBusy ?? false); tick++)
            {
                await Task.Delay(50);
            }

            window.UpdateLayout();

            if (!window.BrowseList.IsVisible)
            {
                SmokeFail("点开文件之后左边的列表不见了 —— 用户要的就是列表与内容同时出现");
            }
            else if (!window.PreviewPanel.IsVisible || window.PreviewPanel.ActualWidth < 200)
            {
                SmokeFail($"点开文件没出内容窗格（宽 {window.PreviewPanel.ActualWidth:F0} DIP）");
            }
            else if (window.CardsScroll.IsVisible)
            {
                SmokeFail("浏览时卡片网格又露了出来，主区应该只有这一层的列表");
            }
            else if (viewModel.PreviewItems.FirstOrDefault(entry => entry.IsSelected) is null)
            {
                SmokeFail("列表里没有一行被标成选中：右边那块内容对不上「它是列表里的哪一个」");
            }
            else
            {
                await Task.Delay(250);
                SaveWindowProof(window, "smoke-browse-split.png");
                Log.Information(
                    "两栏同时可见校验通过：列表 {List:F0} DIP + 内容 {Pane:F0} DIP，选中行是「{Name}」",
                    window.BrowseList.ActualWidth,
                    window.PreviewPanel.ActualWidth,
                    viewModel.FilePreview!.Name);
            }

            // ③ 收起内容窗格：列表要在，窗格要走。
            viewModel.CloseContent();
            window.UpdateLayout();

            if (window.PreviewPanel.IsVisible)
            {
                SmokeFail("内容窗格的 × 收不掉");
            }

            if (!window.BrowseList.IsVisible)
            {
                SmokeFail("收起内容窗格把左边的列表也带走了");
            }
        }

        // ④ 内容已收起、又没下钻过目录，所以 ← 这一下就是「退出浏览」，主区回到卡片网格。
        viewModel.GoBackPreview();
        await viewModel.WaitForBrowsePageAsync();
        window.UpdateLayout();

        if (viewModel.IsBrowsing)
        {
            SmokeFail($"← 该退出浏览了，主区还停在「{viewModel.BrowsePath}」");
        }

        viewModel.ClosePreview();
        window.UpdateLayout();

        if (!window.CardsScroll.IsVisible || window.CardsScroll.ActualWidth < gridWide - 1)
        {
            SmokeFail($"退出浏览后卡片区没回位（{gridWide:F0} → {window.CardsScroll.ActualWidth:F0} DIP）");
        }
    }

    /// <summary>
    /// 预览卡片上的 ×：每张卡片都要有一个独立、非空的关闭热区，而且不能压在「切窗口」的热区上。
    /// 两个矩形一旦重叠，点 × 会先被当成切窗口，看起来就是 × 没反应。
    /// </summary>
    private async Task VerifyPreviewCloseAsync(WindowPreviewWindow preview, DockViewModel viewModel)
    {
        var running = viewModel.Items.FirstOrDefault(item => item.IsRunning);
        if (running is null)
        {
            Log.Warning("自检：当前没有正在运行的应用，跳过预览关闭按钮校验");
            return;
        }

        var windows = await viewModel.GetWindowsAsync(running.Id);
        if (windows.Count == 0)
        {
            Log.Warning("自检：「{Name}」被标成运行中但一个窗口都没有，跳过预览关闭按钮校验", running.DisplayName);
            return;
        }

        preview.ShowFor(windows, 480, 760, 1.0);
        preview.UpdateLayout();

        var rects = preview.HitRectsForSelfCheck();
        var expected = Math.Min(windows.Count, 6);

        if (rects.Count != expected)
        {
            SmokeFail($"预览画了 {rects.Count} 张卡片，应该是 {expected} 张");
        }
        else if (rects.Any(rect => rect.Close.Width <= 0))
        {
            SmokeFail("预览卡片没有关闭热区（× 点不到）");
        }
        else if (rects.Any(rect => rect.Card.IntersectsWith(rect.Close)))
        {
            SmokeFail("预览卡片的 × 热区与「切窗口」热区重叠，点 × 会先切窗口");
        }
        else
        {
            SaveWindowProof(preview, "smoke-preview-close.png");
            Log.Information("预览关闭按钮校验通过：{Count} 张卡片各有独立 × 热区", rects.Count);
        }

        preview.Dismiss();
    }

    private async Task VerifyHotkeyActionAsync(string name, Action invoke, Window window)
    {
        if (window.IsVisible)
        {
            window.Hide();
        }

        invoke();

        // 断言必须在 invoke 之后立刻做，不能等一拍：Show() 是同步的，而搜索窗、启动台都有
        // 「失焦就自己关掉」的需求 —— 自检时人真的坐在屏幕前，鼠标在 Dock 上蹭一下就把前台抢走了，
        // 等 700ms 再问就会把「功能正常」误判成「窗口呼不出来」。
        if (!window.IsVisible)
        {
            SmokeFail($"{name} 的快捷键动作没能把窗口呼出来");
            return;
        }

        await Task.Delay(120);
        window.Hide();
        Log.Information("快捷键动作校验通过：{Name}", name);
    }

    private void SmokeFail(string message)
    {
        _smokeTestFailures++;
        Log.Error("冒烟自检失败：{Message}", message);
    }

    /// <summary>
    /// 把已实例化条目的右键菜单真打开，逐条叶子项确认 Command 解析得到。
    /// <para>
    /// 绑定路径写错不会抛异常、也不会编译失败，只会点了没反应 ——
    /// 「添加到 Dock 不成功」就是这么来的，所以只能主动验，不能靠编译。
    /// </para>
    /// </summary>
    private void VerifyTileMenus(DependencyObject root, string area)
    {
        // 菜单可能挂在 Button（Dock 图标、磁贴）也可能挂在 Border（文件夹卡片）上，所以按 FrameworkElement 找。
        var targets = Descendants(root)
            .OfType<FrameworkElement>()
            .Where(element => element.ContextMenu is not null)
            .Take(6)
            .ToList();

        if (targets.Count == 0)
        {
            Log.Information("{Area}：当前没有条目，跳过菜单校验", area);
            return;
        }

        var failures = new List<string>();

        foreach (var button in targets)
        {
            var menu = button.ContextMenu!;
            menu.PlacementTarget = button;
            menu.IsOpen = true;
            menu.UpdateLayout();

            foreach (var leaf in LeafItems(menu))
            {
                BindingOperations.GetBindingExpression(leaf, MenuItem.CommandProperty)?.UpdateTarget();

                if (leaf.Command is null)
                {
                    failures.Add(leaf.Header?.ToString() ?? "(无标题)");
                }
            }

            menu.IsOpen = false;
        }

        if (failures.Count > 0)
        {
            // 一条点不动的菜单等于一个坏掉的功能，自检必须让它影响退出码，不能只留在日志里等人翻。
            SmokeFail($"{area}：{failures.Count} 条菜单命令绑定失败 → {string.Join("、", failures.Distinct())}");
            return;
        }

        Log.Information("{Area}：已校验 {Count} 个条目的右键菜单，命令全部可用", area, targets.Count);
    }

    /// <summary>
    /// 检测「命令绑定解析不到」的死按钮。绑定路径写错既不报错也不影响编译，只会点下去毫无反应，
    /// 判据用「设了 Binding 却取不到值」，所以用 Click 的按钮不会被误报。
    /// </summary>
    private void VerifyCommandBindings(DependencyObject root, string area)
    {
        var broken = new List<string>();
        var checkedCount = 0;
        var hiddenCount = 0;

        foreach (var button in Descendants(root).OfType<ButtonBase>())
        {
            if (!BindingOperations.IsDataBound(button, ButtonBase.CommandProperty))
            {
                continue;
            }

            // 没画出来的按钮不判：内容页整块收起时它的 DataContext 是 null，绑定解析不到是应该的。
            // 它该被验到的时候，验它的那一步会显式把它打开（例如内容页校验里再调一次本方法）。
            if (!button.IsVisible)
            {
                hiddenCount++;
                continue;
            }

            checkedCount++;
            BindingOperations.GetBindingExpression(button, ButtonBase.CommandProperty)?.UpdateTarget();

            if (button.Command is null)
            {
                broken.Add(button.Content?.ToString() ?? "(未命名按钮)");
            }
        }

        if (broken.Count > 0)
        {
            SmokeFail($"{area}：{broken.Count} 个按钮的命令绑定失败 → {string.Join("、", broken.Distinct())}");
            return;
        }

        Log.Information(
            "{Area}：已校验 {Count} 个命令按钮，绑定全部可用{Hidden}",
            area,
            checkedCount,
            hiddenCount > 0 ? $"（另有 {hiddenCount} 个当前没画出来，跳过）" : string.Empty);
    }

    /// <summary>
    /// 按下一个按钮并等它的命令跑完。星星那条命令是 async 的，
    /// <see cref="ICommand.Execute"/> 只把它推到第一个 await 就返回，紧接着读状态必然还是旧的
    /// —— 自检第一版就是这么假失败了一次「点了星星没收藏」。
    /// </summary>
    private static async Task ClickAsync(ButtonBase button)
    {
        if (button.Command is IAsyncRelayCommand asyncCommand)
        {
            await asyncCommand.ExecuteAsync(button.CommandParameter);
        }
        else
        {
            button.Command?.Execute(button.CommandParameter);
        }

        await Task.Delay(50);
    }

    private static bool SamePath(string left, string right)
        => string.Equals(left.TrimEnd('\\', '/'), right.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;

            foreach (var descendant in Descendants(child))
            {
                yield return descendant;
            }
        }
    }

    private static IEnumerable<MenuItem> LeafItems(ItemsControl host)
    {
        foreach (var item in host.Items.OfType<MenuItem>())
        {
            if (item.HasItems)
            {
                foreach (var nested in LeafItems(item))
                {
                    yield return nested;
                }

                continue;
            }

            yield return item;
        }
    }

    private async Task ShowAndRecord(string name, Action present)
    {
        try
        {
            present();

            // 停一拍让布局与异步图标加载真的跑起来，只构造对象测不出模板里的问题。
            await Task.Delay(900);
            Log.Information("窗口自检通过：{Name}", name);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "窗口自检失败：{Name}", name);
        }
    }

    private static void ConfigureLogging(bool verbose = false)
    {
        var config = new LoggerConfiguration();
        config = verbose ? config.MinimumLevel.Debug() : config.MinimumLevel.Information();

        Log.Logger = config
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .Enrich.WithProperty("Application", "DeskMate")
            .WriteTo.Debug()
            .WriteTo.File(
                Path.Combine(WellKnownPaths.LogsFolder, "deskmate-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                fileSizeLimitBytes: LogFileLimitBytes,
                rollOnFileSizeLimit: true,
                shared: true,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
    }

    /// <summary>
    /// 处理两个「只还原、不起界面」的启动模式，返回要等待的任务；普通启动返回 null。
    /// <para>
    /// 看门狗是为了兜住「进程被任务管理器杀掉」这种来不及跑 OnExit 的情况：它只等父进程结束，
    /// 然后把系统任务栏的区域/显隐/自动隐藏恢复成接管前的样子。父进程正常退出时同样会走到这里，
    /// 此时各项还原都是幂等的，不会再多改一次。
    /// </para>
    /// </summary>
    private static Task? TryHandleRecoveryMode(string[] args)
    {
        if (args.Length > 0 && args[0] == RestoreSystemFlag)
        {
            return Task.Run(() =>
            {
                var restored = SystemTaskbarRecovery.Restore();
                Log.Information("--restore-system：{Result}", restored ? "系统任务栏已还原" : "没找到系统任务栏窗口");
            });
        }

        if (args.Length < 2 || args[0] != WatchdogFlag || !int.TryParse(args[1], out var parentPid))
        {
            return null;
        }

        var originalAutoHide = args.Length > 2 && args[2] == "1";
        return Task.Run(async () =>
        {
            try
            {
                using var parent = Process.GetProcessById(parentPid);
                await parent.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (ArgumentException)
            {
                // 父进程已经退掉了（看门狗比它晚一步启动）：直接还原。
            }

            var restored = SystemTaskbarRecovery.Restore(originalAutoHide);
            Log.Information(
                "任务栏看门狗：DeskMate（PID {Pid}）已退出，{Result}（自动隐藏={AutoHide}）",
                parentPid, restored ? "系统任务栏已还原" : "没找到系统任务栏窗口", originalAutoHide);
        });
    }

    private void AttachGlobalExceptionHandlers()
    {
        // UI 线程异常：记录并提示，标记已处理，让桌面工具继续活着而不是整个消失。
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // 非 UI 线程的异常无法挽回，只能尽力留证据。
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Fatal(args.ExceptionObject as Exception, "非 UI 线程发生未处理异常，进程即将终止");

        // 没被 await 的 Task 异常：记录后标记为已观察，避免终结器里再抛一次崩掉进程。
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "后台任务异常未被等待");
            args.SetObserved();
        };
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "UI 线程未处理异常");

        // 自检里弹任何框都会挂住整个流程，只记账，最后用退出码说话。
        if (_smokeTest)
        {
            _smokeTestFailures++;
            e.Handled = true;
            return;
        }

        var message = $"操作出现异常：{e.Exception.Message}\n\n详细信息见 %APPDATA%\\DeskMate\\logs。";

        // 启动阶段容器还没建好时没有浮层可用，那种情况仍然只能靠模态框把话说出来。
        if (_container?.GetService<ToastService>() is { } toast)
        {
            toast.Error(message);
        }
        else
        {
            MessageBox.Show(message, "DeskMate", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        e.Handled = true;
    }

    private static ServiceProvider BuildContainer()
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.ClearProviders().AddSerilog(Log.Logger, dispose: false));

        // ---- Core ----
        services.AddSingleton(_ => new StaScheduler());
        // 带可选路径参数的服务必须用工厂注册：MS DI 不会替可选构造参数填默认值。
        services.AddSingleton<IConfigService>(sp => new ConfigService(sp.GetRequiredService<ILogger<ConfigService>>()));
        services.AddSingleton<IIconService, IconService>();
        services.AddSingleton<IAppLauncherService, AppLauncherService>();
        services.AddSingleton<IFileOperationService, FileOperationService>();
        services.AddSingleton<IAppScannerService>(sp => new AppScannerService(
            sp.GetRequiredService<StaScheduler>(),
            sp.GetRequiredService<IConfigService>(),
            sp.GetRequiredService<ILogger<AppScannerService>>()));
        services.AddSingleton<IFolderService, FolderService>();
        services.AddSingleton<IUsageService>(sp => new UsageService(sp.GetRequiredService<ILogger<UsageService>>()));
        services.AddSingleton<ISearchService, SearchService>();
        services.AddSingleton<IAutoStartService, AutoStartService>();
        services.AddSingleton<IProcessProbeService, ProcessProbeService>();
        services.AddSingleton<IWindowService, WindowService>();
        services.AddSingleton<IAiPolishService, AiPolishService>();
        services.AddSingleton<ISystemMonitorService, SystemMonitorService>();
        // 桌面文件归类同样带可选目录参数，必须工厂注册；退出时容器会 Dispose 它，监听器跟着关掉。
        services.AddSingleton<DesktopFileService>(sp => new DesktopFileService(sp.GetRequiredService<ILogger<DesktopFileService>>()));
        services.AddSingleton<IDesktopFileService>(sp => sp.GetRequiredService<DesktopFileService>());

        // 这两个类既要满足接口，又要被 App 用具体类型调用（挂 HwndSource / 启动钩子），所以双注册。
        services.AddSingleton<HotkeyService>();
        services.AddSingleton<IHotkeyService>(sp => sp.GetRequiredService<HotkeyService>());
        services.AddSingleton<FullscreenService>();
        services.AddSingleton<IFullscreenDetector>(sp => sp.GetRequiredService<FullscreenService>());

        // ---- App ----
        services.AddSingleton<ThemeService>();
        services.AddSingleton<AppShell>();
        services.AddSingleton<ToastService>();

        services.AddSingleton<TrayViewModel>();
        services.AddSingleton<TrayWindow>();

        services.AddSingleton<MediaSmtcWatcher>();

        // 桌面音乐小组件：歌词取词复用 AF-Media-Bar 的实现（LRCLIB 优先、网易云兜底）。
        services.AddSingleton<DeskMate.Core.Services.Lyrics.LrclibLyricsClient>();
        services.AddSingleton<DeskMate.Core.Services.Lyrics.NeteaseLyricsClient>();
        services.AddSingleton<DeskMate.Core.Services.Media.NeteasePlaybackProbe>();
        services.AddSingleton<MediaWidgetViewModel>();
        services.AddSingleton<MediaWidgetWindow>();
        services.AddSingleton<SystemMonitorViewModel>();
        services.AddSingleton<SystemMonitorWindow>();
        services.AddSingleton<StickyNoteManager>();

        services.AddSingleton<DockViewModel>();
        services.AddSingleton<DockWindow>();
        services.AddSingleton<TaskbarCoverWindow>();
        services.AddSingleton<TaskbarBarWindow>();
        services.AddSingleton<WindowPreviewWindow>();

        services.AddSingleton<LauncherViewModel>();
        services.AddSingleton<LauncherWindow>();

        services.AddSingleton<FolderManagerViewModel>();
        services.AddSingleton<FolderManagerWindow>();
        services.AddSingleton<FilePreviewWindow>();

        services.AddSingleton<SearchViewModel>();
        services.AddSingleton<SearchWindow>();

        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<SettingsWindow>();

        return services.BuildServiceProvider();
    }
}
