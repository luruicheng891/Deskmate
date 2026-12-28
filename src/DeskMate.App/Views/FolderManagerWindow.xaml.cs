using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DeskMate.App.ViewModels;
using DeskMate.Interop;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace DeskMate.App.Views;

/// <summary>
/// 文件夹管理窗口。支持拖入文件夹、卡片拖拽排序、预览与重命名；
/// 全程只读写 config.json 里的路径引用。
/// </summary>
public partial class FolderManagerWindow : Window
{
    /// <summary>卡片拖拽排序的数据格式。</summary>
    private const string CardIdFormat = "DeskMate.FolderCardId";

    /// <summary>这一次拖拽涉及的整批卡片 id（多选后拖其中一张 = 拖整批）。</summary>
    private const string CardIdsFormat = "DeskMate.FolderCardIds";

    private readonly FolderManagerViewModel _viewModel;
    private readonly ILogger<FolderManagerWindow> _logger;
    private readonly FilePreviewWindow _filePreview;
    private Point _dragStart;
    private FolderCardViewModel? _dragCandidate;
    private bool _closingForReal;

    // 「按住空格」期间为 true：松手（或被人抢走前台）时据此把放大窗收掉。
    private bool _popoutHeld;

    /// <summary>
    /// 这一下鼠标手势是从哪个条目起头的、什么时候。
    /// <para>
    /// 为什么需要：单击会就地开内容窗格 → 卡片区的可用宽度变了 → 列数变了 → 卡片挪位置。
    /// 于是双击的第二下常常落到卡片之间那道缝、或者隔壁那张卡片上，用户看到的就是
    /// 「双击收藏里的 md 一点反应都没有」。双击该认「第一下点中的是谁」，不是「此刻光标底下是谁」。
    /// </para>
    /// </summary>
    private object? _gestureItem;

    private long _gestureAtTicks;

    /// <summary>换层那一下的落点与时刻：双击目录时，第二下会按在新一层的某个子目录上。</summary>
    private Point _layerSwitchPoint;

    private long _layerSwitchTicks;

    /// <summary>两次点击相距多少像素以内算「同一下双击的第二下」。</summary>
    private const double LayerSwitchClickSlop = 6;

    // 淡出收尾是异步的，靠这个代际号判断「这次收尾还要不要执行」：
    // 淡出没结束就又呼出窗口时，旧收尾必须作废，否则会把刚显示出来的界面又 Hide 掉。
    private int _visibilityGeneration;

    // 连续快速进入/返回文件夹时用代际号立即作废上一段动画，避免旧快照盖在新层上。
    private int _navGeneration;

    // 区分文件单击与双击：单击先即时高亮，等满系统双击时间窗再弹出右侧预览，
    // 如果期间来了第二下双击就取消预览、直接打开文件，预览永远不会闪出来。
    private DispatcherTimer? _filePreviewDelayTimer;
    private string? _pendingPreviewPath;
    private bool _suppressClickAfterDoubleClick;

    /// <summary>构造文件夹管理窗口。</summary>
    public FolderManagerWindow(
        FolderManagerViewModel viewModel,
        FilePreviewWindow filePreview,
        ILogger<FolderManagerWindow> logger)
    {
        InitializeComponent();

        _viewModel = viewModel;
        _logger = logger;
        _filePreview = filePreview;
        DataContext = viewModel;

        viewModel.PickFolderRequested += OnPickFolderRequested;
        viewModel.PickFileRequested += OnPickFileRequested;
        viewModel.PickCreateLocationRequested += OnPickCreateLocationRequested;
        viewModel.GroupDeleteConfirmRequested += OnGroupDeleteConfirmRequested;
        viewModel.RelocateRequested += OnRelocateRequested;
        viewModel.BatchDeleteRequested += OnBatchDeleteRequested;
        viewModel.FilePopoutRequested += OnFilePopoutRequested;
        viewModel.EntryRenameRequested += OnEntryRenameRequested;
        viewModel.EntryDeleteConfirmRequested += OnEntryDeleteConfirmRequested;
        viewModel.EntryPermanentDeleteConfirmRequested += OnEntryPermanentDeleteConfirmRequested;
        viewModel.EntriesDeleteConfirmRequested += OnEntriesDeleteConfirmRequested;
        viewModel.EntriesPermanentDeleteConfirmRequested += OnEntriesPermanentDeleteConfirmRequested;
        viewModel.ScrollToEntryRequested += OnScrollToEntryRequested;
        viewModel.FocusChanged += OnFocusChanged;
        viewModel.BrowseNavigating += OnBrowseNavigating;

        // 面板常开在一边：回到前台时到磁盘上看一眼，别的程序刚加的/删的文件能立刻反映出来。
        Activated += async (_, _) => await _viewModel.AutoRefreshAsync();

        // 真实面板才开「现场」能力（磁盘监听自动重举 + 大目录后台列举）；
        // 单元测试里这个开关是关的，列表同步出结果，断言才是确定的。
        viewModel.EnableLiveBrowse();

        // 桌面上新建的文件夹，打开面板 / 点刷新时自动收进来（只加引用，不动桌面）。
        viewModel.EnableDesktopFolderSync();

        // 放大窗自己收到「松手」时（焦点在它那边），主窗这边的按住记录也要跟着结掉。
        _filePreview.HoldReleased += () => _popoutHeld = false;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var dark = Application.Current?.Resources.MergedDictionaries.FirstOrDefault()?.Source?.OriginalString
                           .Contains("Dark.xaml", StringComparison.OrdinalIgnoreCase) == true;
            WindowInterop.ApplyTitleBarTheme(hwnd, dark);
        };

        RenameOverlay.IsVisibleChanged += OnRenameOverlayVisibleChanged;
        NewGroupOverlay.IsVisibleChanged += OnNewGroupOverlayVisibleChanged;
        RenameGroupOverlay.IsVisibleChanged += OnRenameGroupOverlayVisibleChanged;
        CreateEntryOverlay.IsVisibleChanged += OnCreateEntryOverlayVisibleChanged;
    }

    /// <summary>显示窗口；首次显示时才做载入与路径校验。</summary>
    public void ShowManager()
    {
        _visibilityGeneration++;

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        // 内容层先压到 0 再 Show：窗口是单例，隐藏时留着上一次画好的整屏内容，
        // 先 Show 后淡入会让那一帧以不透明的样子亮一下（看着像闪出旧界面）。
        // 淡入本身仍要在 Show 之后挂 —— 没进视觉树的时钟不会推进，提前挂等于白跑。
        Panel.Opacity = 0;

        Show();
        Activate();

        // 只淡内容层、不动整窗透明度：普通窗口被改了整窗 Opacity 会被 WPF 临时转成分层窗口，
        // 中间帧客户区没内容可合成，屏幕上就是一个黑框。关闭方向没有动画，见 OnClosing。
        WindowTransition.PlayContentIn(Panel);
        EnsureContentVisible();
        Left = Math.Round(Left);
        Top = Math.Round(Top);

        // 每次显示都重新校验一遍路径与文件数：窗口是单例、关掉只是隐藏，
        // 隔几小时再打开时卡片上的数据不该还是旧的。
        _ = ReloadSafelyAsync();

        // 路径框跟着当前语境走一遍（上次关掉面板时人在哪一层，打开就显示哪一层）。
        _viewModel.SyncPathBox();
    }

    /// <summary>首开前把内容树先量排一遍：那一次布局实测 300ms，别让它吃掉开场动画。</summary>
    public void PreWarmLayout() => WindowWarmup.PreWarmLayout(this, new Size(Width, Height));

    /// <summary>
    /// 淡入的兜底。上一次淡出的时钟如果还接管着 <c>Opacity</c>，赋本地值是不生效的，
    /// 窗口就会停在「标题栏在、内容一片空白」的样子 —— 用户报的空壳窗口就是这么来的。
    /// 过了淡入本该结束的时间还看不清，就把动画摘下来直接设成不透明。
    /// </summary>
    private void EnsureContentVisible()
    {
        var generation = _visibilityGeneration;
        var check = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };

        check.Tick += (_, _) =>
        {
            check.Stop();

            if (generation != _visibilityGeneration || !IsVisible || Panel.Opacity >= 0.99)
            {
                return;
            }

            Panel.BeginAnimation(UIElement.OpacityProperty, null);
            Panel.Opacity = 1;
            _logger.LogDebug("文件夹面板淡入没走表，已直接把内容层设为不透明");
        };

        check.Start();
    }

    /// <summary>
    /// 这些窗口在 DI 里是单例，而 WPF 的窗口一旦 Close 就永久不能再用（再 Show 会抛
    /// InvalidOperationException），所以「关闭」一律改成隐藏，只有退出程序才真关。
    /// <para>
    /// 关闭不放淡出动画：淡的是内容层，露出来的是窗口自己那块实心底色，屏幕上会先留下一个
    /// 「同样大小、里面空空的框」再消失（用户就是这么报的），而且 Hide 挂在动画收尾上，
    /// 收尾一旦没走表它就赖着不走。打开有动画就够了，关的时候用户要的是它马上不见。
    /// </para>
    /// </summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_closingForReal)
        {
            e.Cancel = true;
            HideAndResetToDefault();
            return;
        }

        base.OnClosing(e);
    }

    private void HideAndResetToDefault()
    {
        CancelPendingFilePreview();
        _viewModel.ResetToDefaultView();
        TabScroller?.ScrollToHome();
        Hide();
    }

    /// <summary>退出时真正关闭窗口。</summary>
    public void CloseFromShell()
    {
        _closingForReal = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.PickFolderRequested -= OnPickFolderRequested;
        _viewModel.PickFileRequested -= OnPickFileRequested;
        _viewModel.PickCreateLocationRequested -= OnPickCreateLocationRequested;
        _viewModel.GroupDeleteConfirmRequested -= OnGroupDeleteConfirmRequested;
        _viewModel.RelocateRequested -= OnRelocateRequested;
        _viewModel.BatchDeleteRequested -= OnBatchDeleteRequested;
        _viewModel.EntryRenameRequested -= OnEntryRenameRequested;
        _viewModel.EntryDeleteConfirmRequested -= OnEntryDeleteConfirmRequested;
        _viewModel.EntryPermanentDeleteConfirmRequested -= OnEntryPermanentDeleteConfirmRequested;
        _viewModel.EntriesDeleteConfirmRequested -= OnEntriesDeleteConfirmRequested;
        _viewModel.EntriesPermanentDeleteConfirmRequested -= OnEntriesPermanentDeleteConfirmRequested;
        _viewModel.ScrollToEntryRequested -= OnScrollToEntryRequested;
        _viewModel.FocusChanged -= OnFocusChanged;
        RenameOverlay.IsVisibleChanged -= OnRenameOverlayVisibleChanged;
        NewGroupOverlay.IsVisibleChanged -= OnNewGroupOverlayVisibleChanged;
        RenameGroupOverlay.IsVisibleChanged -= OnRenameGroupOverlayVisibleChanged;
        CreateEntryOverlay.IsVisibleChanged -= OnCreateEntryOverlayVisibleChanged;
        base.OnClosed(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (TryBeginHoldPreview(e))
        {
            return;
        }

        // 焦点在输入框里时，Ctrl+A / Delete 属于编辑操作，不能抢去动卡片。
        var typing = Keyboard.FocusedElement is TextBox;

        if (e.Key == Key.F5)
        {
            // 资源管理器的手感：F5 = 重数当前这一页（浏览时是这一层，卡片页就是卡片与计数）。
            _viewModel.RefreshAllCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.L && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            // 资源管理器同一个键：跳到地址栏。焦点在不在输入框里都要能用（从搜索框切过去是常态）。
            FocusPathBox();
            e.Handled = true;
            return;
        }

        if (TryHandleNavigationKey(e, typing))
        {
            return;
        }

        if (!typing && e.Key == Key.V
            && (Keyboard.Modifiers & ModifierKeys.Control) != 0
            && (Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Alt)) == 0)
        {
            // Ctrl+V：把剪贴板里的文件/文件夹粘贴进当前浏览的目录（复制或剪切都接）。
            _ = _viewModel.PasteFromClipboardAsync();
            e.Handled = true;
            return;
        }

        if (!typing && e.Key == Key.C
            && (Keyboard.Modifiers & ModifierKeys.Control) != 0
            && (Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Alt)) == 0)
        {
            // 选中后直接 Ctrl+C，粘贴到资源管理器/微信/浏览器上传区都是这些文件本身。
            _viewModel.CopySelectionToClipboard();
            e.Handled = true;
            return;
        }

        if (!typing && e.Key == Key.A && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (_viewModel.IsBrowsing)
            {
                _viewModel.SelectAllRows();
            }
            else
            {
                _viewModel.SelectAllCardsCommand.Execute(null);
            }

            e.Handled = true;
            return;
        }

        if (!typing && e.Key == Key.F2)
        {
            if (_viewModel.IsBrowsing)
            {
                _viewModel.RenameSelectedRow();
            }
            else
            {
                _viewModel.RenameSelectedCommand.Execute(null);
            }

            e.Handled = true;
            return;
        }

        if (!typing && e.Key == Key.Delete)
        {
            if (_viewModel.IsBrowsing)
            {
                _viewModel.RequestSelectedRowsRecycle();
            }
            else
            {
                _viewModel.DeleteSelectionCommand.Execute(null);
            }

            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _viewModel.IsBrowsing && _viewModel.SelectedRowCount > 0)
        {
            _viewModel.ClearRowSelection();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _viewModel.SelectedCount > 0)
        {
            _viewModel.ClearSelection();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _viewModel.IsNewGroupOpen)
        {
            _viewModel.CancelCreateGroup();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _viewModel.IsRenameGroupOpen)
        {
            _viewModel.CancelRenameGroup();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _viewModel.IsCreateEntryOpen)
        {
            _viewModel.CancelCreateEntry();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _viewModel.IsPreviewOpen)
        {
            _viewModel.ClosePreview();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            // 没有浮层要收的时候，Esc 就是「关掉这个窗口」，与点 X 一样重置回默认界面。
            HideAndResetToDefault();
            e.Handled = true;
            return;
        }

        base.OnPreviewKeyDown(e);
    }

    /// <summary>
    /// 按住空格 = 把当前这份内容放大来看，松手就收（QuickLook 的那套手感）。
    /// 只在三个条件同时成立时才拦这一下：正在看某个文件的内容、鼠标确实还在这个窗口上、
    /// 焦点不在输入框或按钮上（空格在那两处是打字 / 激活按钮，抢走就成了 bug）。
    /// </summary>
    private bool TryBeginHoldPreview(KeyEventArgs e)
    {
        if (e.Key != Key.Space || e.IsRepeat || _popoutHeld)
        {
            return false;
        }

        if (Keyboard.FocusedElement is TextBox or ButtonBase)
        {
            return false;
        }

        if (_viewModel.FilePreview is null)
        {
            if (_viewModel.FocusedItem is { FocusIsDirectory: false, FocusPath.Length: > 0 } file)
            {
                _viewModel.PreviewFile(file.FocusPath);
                e.Handled = true;
                return true;
            }

            return false;
        }

        if (!IsMouseOver)
        {
            return false;
        }

        var preview = _viewModel.FilePreview;

        // 已经开着放大窗（比如刚点过 ⤢）时不算「按住呼出」：松手不该把别人手动开的窗关掉。
        if (_filePreview.IsVisible)
        {
            return false;
        }

        _popoutHeld = true;

        // hold: true —— 不抢焦点，并且放大窗那一侧也备一条松手关闭的路（谁拿到那一下抬起不由我们决定）。
        _filePreview.ShowFor(preview, this, hold: true);
        e.Handled = true;
        return true;
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        base.OnPreviewKeyUp(e);

        if (e.Key == Key.Space && _popoutHeld)
        {
            EndHoldPreview();
            e.Handled = true;
        }
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);

        // 按着空格被人抢了前台时收不到 KeyUp，得自己收尾 —— 但「被放大窗抢走」不算，
        // 那一下正是我们要的，收掉它就会让放大窗一闪就没。
        if (_popoutHeld && !_filePreview.IsActive)
        {
            EndHoldPreview();
        }
    }

    /// <summary>结束「按住空格」：把呼出来的放大窗收掉。</summary>
    private void EndHoldPreview()
    {
        if (!_popoutHeld)
        {
            return;
        }

        _popoutHeld = false;
        _filePreview.Dismiss();
    }

    /// <summary>
    /// 自检用：走一遍「按住开 → 松手关」。指针位置那一条判不了（自检不许挪用户的鼠标），
    /// 真正会坏的是「松手关不掉」：窗会赖在屏幕上。
    /// </summary>
    /// <returns>空串表示通过；否则说明卡在哪一步。</returns>
    public string SelfCheckHoldPreview()
    {
        if (_viewModel.FilePreview is not { } preview)
        {
            return "当前没有正在预览的文件";
        }

        if (_filePreview.IsVisible)
        {
            return "放大窗本来就是开着的，测不到「按住才呼出」";
        }

        _popoutHeld = true;
        _filePreview.ShowFor(preview, this, hold: true);

        if (!_filePreview.IsVisible)
        {
            _popoutHeld = false;
            return "按下去放大窗没出现（ShowFor 的 hold 分支没画出来）";
        }

        // 真的抬起只会落到「当前有焦点的那一侧」，所以两条路各走一次：
        // 放大窗自己收到就它自己收，主窗收到就主窗收，缺一条就会出现「松手关不掉」。
        RaiseSpaceKeyUp(_filePreview);

        if (_filePreview.IsVisible)
        {
            RaiseSpaceKeyUp(this);
        }

        return _filePreview.IsVisible ? "松手之后放大窗还留在屏幕上" : string.Empty;
    }

    private static void RaiseSpaceKeyUp(UIElement target)
    {
        // KeyEventArgs 必须要一个 PresentationSource（它从中拿 InputManager），窗口没挂到桌面上就跳过。
        if (Keyboard.PrimaryDevice is not { } device || PresentationSource.FromVisual(target) is not { } source)
        {
            return;
        }

        target.RaiseEvent(new KeyEventArgs(device, source, Environment.TickCount, Key.Space)
        {
            RoutedEvent = PreviewKeyUpEvent,
        });
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.XButton1 && _viewModel.IsBrowsing)
        {
            _viewModel.GoBackPreviewCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.ChangedButton == MouseButton.XButton2 && _viewModel.IsBrowsing && _viewModel.CanGoForwardPreview)
        {
            _viewModel.GoForwardPreviewCommand.Execute(null);
            e.Handled = true;
            return;
        }

        base.OnPreviewMouseDown(e);
    }

    private void OnOverlayScrimClick(object sender, MouseButtonEventArgs e)
    {
        _viewModel.DismissOverlaysCommand.Execute(null);
        e.Handled = true;
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        _viewModel.Keyword = string.Empty;
        SearchBox.Focus();
    }

    private void OnPreviewPanelVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true)
        {
            return;
        }

        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(160);

        PreviewPanelSlide.BeginAnimation(
            TranslateTransform.XProperty,
            new System.Windows.Media.Animation.DoubleAnimation(24, 0, duration) { EasingFunction = ease });

        PreviewPanel.BeginAnimation(
            OpacityProperty,
            new System.Windows.Media.Animation.DoubleAnimation(0, 1, duration) { EasingFunction = ease });
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (e.ClickCount == 1)
        {
            _suppressClickAfterDoubleClick = false;
        }
        else if (e.ClickCount >= 2)
        {
            CancelPendingFilePreview();
            _suppressClickAfterDoubleClick = true;
        }

        base.OnPreviewMouseLeftButtonDown(e);
    }

    private bool ConsumeDoubleClickMouseUp()
    {
        if (!_suppressClickAfterDoubleClick)
        {
            return false;
        }

        _suppressClickAfterDoubleClick = false;
        return true;
    }

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        // 单击只选中高亮，不直接进入文件夹；双击后的那一下 MouseUp（ClickCount 在 WPF 里重置为 1）直接吞掉。
        if (e.ClickCount != 1 || ConsumeDoubleClickMouseUp())
        {
            return;
        }

        if (IsButtonHit(e.OriginalSource as DependencyObject))
        {
            return;
        }

        var card = Resolve<FolderCardViewModel>(e.OriginalSource as DependencyObject);
        if (card is null)
        {
            if (Resolve<DesktopFileItemViewModel>(e.OriginalSource as DependencyObject) is { } file)
            {
                RememberGesture(file);
                _viewModel.SelectDesktopFile(file, preview: false);
                ScheduleFilePreview(file.Path);
                return;
            }

            // 点空白处清掉选中：不然批量状态会悄悄留着，下一次右键就作用在没想到的卡片上。
            CancelPendingFilePreview();
            _viewModel.ClearSelection();
            return;
        }

        CancelPendingFilePreview();
        RememberGesture(card);

        _viewModel.HandleCardClick(
            card,
            Keyboard.Modifiers.HasFlag(ModifierKeys.Control),
            Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
    }

    /// <summary>记下「换层」这一下：双击目录的第二下抬起可能落到新一层的行上，短时间窗内应当被忽略。</summary>
    private void RememberLayerSwitch(MouseButtonEventArgs e)
    {
        _layerSwitchPoint = e.GetPosition(this);
        _layerSwitchTicks = Environment.TickCount64;
    }

    /// <summary>
    /// 这一下是不是刚才换层那一下双击的「回声」：同一点位、仍在双击时间窗内。
    /// 只挡紧挨着同一点的那一下，换个条目点不受影响。
    /// </summary>
    private bool IsLayerSwitchEcho(MouseButtonEventArgs e)
    {
        if (_layerSwitchTicks == 0
            || Environment.TickCount64 - _layerSwitchTicks > WindowInterop.DoubleClickWindowMs)
        {
            return false;
        }

        var point = e.GetPosition(this);
        return Math.Abs(point.X - _layerSwitchPoint.X) <= LayerSwitchClickSlop
            && Math.Abs(point.Y - _layerSwitchPoint.Y) <= LayerSwitchClickSlop;
    }

    /// <summary>「此电脑」里单击位置卡片：仅选中高亮。</summary>
    private void OnThisPcClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 1 || ConsumeDoubleClickMouseUp() || IsButtonHit(e.OriginalSource as DependencyObject))
        {
            return;
        }

        CancelPendingFilePreview();
        if (Resolve<PlaceEntry>(e.OriginalSource as DependencyObject) is { } place)
        {
            RememberGesture(place);
            _viewModel.SelectPlace(place);
            e.Handled = true;
        }
    }

    /// <summary>「此电脑」里双击位置卡片：进入浏览态。</summary>
    private void OnThisPcDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || (IsButtonHit(e.OriginalSource as DependencyObject) && !HasFreshGesture()))
        {
            return;
        }

        CancelPendingFilePreview();
        var place = ResolveGesture<PlaceEntry>(e.OriginalSource as DependencyObject);
        if (place is not null)
        {
            RememberLayerSwitch(e);
            _viewModel.OpenPlace(place);
            e.Handled = true;
        }
    }

    private void OnCardDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // 起点新鲜时不按「蹭到按钮」挡掉：那一下是重排后别的卡片上的按钮挪到光标底下的，不是用户想按的。
        if (e.ClickCount != 2 || (IsButtonHit(e.OriginalSource as DependencyObject) && !HasFreshGesture()))
        {
            return;
        }

        CancelPendingFilePreview();
        var card = ResolveGesture<FolderCardViewModel>(e.OriginalSource as DependencyObject);
        if (card is not null)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                card.Open();
            }
            else
            {
                RememberLayerSwitch(e);
                _viewModel.PreviewCard(card);
            }

            e.Handled = true;
        }
    }

    private void OnCardPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(this);

        // 从星星或「＋」上起手不该进入拖拽：那一下是按钮的，按住不动也不该把卡片拖出去。
        _dragCandidate = IsButtonHit(e.OriginalSource as DependencyObject)
            ? null
            : Resolve<FolderCardViewModel>(e.OriginalSource as DependencyObject);
    }

    private void OnCardMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragCandidate is null || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var delta = e.GetPosition(this) - _dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var card = _dragCandidate;
        _dragCandidate = null;

        // 一次拖拽同时带两种格式：内部排序认 CardIdFormat，外部程序（微信、浏览器上传区、
        // 资源管理器）只认 CF_HDROP，也就是 DataFormats.FileDrop。
        // 只带自定义格式的话，拖出去对方一律显示「不可放置」。
        var data = new DataObject();
        data.SetData(CardIdFormat, card.Id);
        data.SetData(CardIdsFormat, _viewModel.DragIdsFor(card));
        data.SetData(DataFormats.FileDrop, _viewModel.DragPathsFor(card).ToArray());

        DragDrop.DoDragDrop(this, data, DragDropEffects.Move | DragDropEffects.Copy);
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        // 内部格式要先判：卡片自己就带着 FileDrop（为了能拖去外部），
        // 反过来判就会把「拖到另一张卡片上排序」误认成「再添加一次同一个文件夹」。
        e.Effects = e.Data.GetDataPresent(CardIdFormat)
            ? DragDropEffects.Move
            : e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Copy
                : DragDropEffects.None;

        e.Handled = true;
    }

    private async void OnWindowDrop(object sender, DragEventArgs e)
    {
        // 同上：先认内部排序格式。
        if (e.Data.GetDataPresent(CardIdFormat))
        {
            await ReorderFromDragAsync(e);
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] dropped)
        {
            // 全量交给视图模型：它会把「加上了几个、忽略了几个、为什么」聚成一条提示。
            await _viewModel.AddPathsAsync(dropped);

            e.Handled = true;
        }
    }

    private async Task ReorderFromDragAsync(DragEventArgs e)
    {
        if (e.Data.GetData(CardIdFormat) is not string draggedId)
        {
            return;
        }

        var ids = _viewModel.Cards.Select(card => card.Id).ToList();
        var source = ids.IndexOf(draggedId);
        if (source < 0)
        {
            return;
        }

        var insertAt = DropIndexAt(e.GetPosition(CardsHost));
        ids.RemoveAt(source);
        if (insertAt > source)
        {
            insertAt--;
        }

        ids.Insert(Math.Clamp(insertAt, 0, ids.Count), draggedId);

        // 只提交当前可见顺序：其余文件夹由服务层顺延排在后面，不会产生重复 Order。
        await _viewModel.ReorderAsync(ids);
        e.Handled = true;
    }

    /// <summary>预览条目按下的起点与候选（拖出到外部用）。</summary>
    private Point _previewDragStart;
    private PreviewEntry? _previewDragCandidate;

    /// <summary>桌面分类条目按下的起点与候选。</summary>
    private Point _desktopDragStart;
    private DesktopFileItemViewModel? _desktopDragCandidate;

    private void OnPreviewEntryPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _previewDragStart = e.GetPosition(this);
        _bandPending = false;
        _bandClickRow = null;

        var original = e.OriginalSource as DependencyObject;
        // 按钮（行尾星星）与滚动条滑块不参与拖拽/框选
        if (IsButtonHit(original) || IsScrollBarHit(original))
        {
            _previewDragCandidate = null;
            return;
        }

        var row = Resolve<PreviewEntry>(original);
        var onNameContent = row is not null && IsRowNameContentHit(original);

        // 对齐资源管理器详细信息视图：
        // - 按在「图标/文件名」或「已选中行」上：作为文件拖拽候选；
        // - 按在空白处（列表末尾、行间）或未选中行右侧空白/属性列：挂起框选，拖动越过阈值即拉出橡皮筋矩形，轻点仍正常选中/双击。
        if (row is not null && (onNameContent || row.IsSelected))
        {
            _previewDragCandidate = row;
            return;
        }

        _previewDragCandidate = null;
        _bandPending = true;
        _bandClickRow = row;
        _bandAdditive = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        _bandStart = e.GetPosition(BrowseListLayer);
    }

    private bool _bandPending;

    private bool _banding;

    private bool _bandAdditive;

    private Point _bandStart;

    private PreviewEntry? _bandClickRow;

    private HashSet<string> _bandBaseSelection = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>拖动越过阈值才真正进入框选态，避免普通单击/双击右侧空白列时误闪矩形。</summary>
    private void BeginBand()
    {
        _bandPending = false;
        _banding = true;
        _bandBaseSelection = _bandAdditive
            ? _viewModel.PreviewItems
                .Where(item => item.HasPath && item.IsSelected)
                .Select(item => item.Path)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        CancelPendingFilePreview();
        BandRect.Visibility = Visibility.Visible;
        UpdateBand(_bandStart);
        BrowseList.CaptureMouse();
    }

    /// <summary>拖动中：矩形跟着指针长（含贴边自动滚动），选区实时跟着矩形变。</summary>
    private void OnBandMove(MouseEventArgs e)
    {
        if (!_banding)
        {
            return;
        }

        var here = e.GetPosition(BrowseListLayer);
        var layerHeight = BrowseListLayer.ActualHeight;
        if (layerHeight > 0 && FindVisualChild<ScrollViewer>(BrowseList) is { } scroller)
        {
            var deltaScroll = 0.0;
            if (here.Y < 0)
            {
                deltaScroll = Math.Max(-28, here.Y * 0.6);
            }
            else if (here.Y > layerHeight)
            {
                deltaScroll = Math.Min(28, (here.Y - layerHeight) * 0.6);
            }

            if (Math.Abs(deltaScroll) >= 1)
            {
                var beforeOffset = scroller.VerticalOffset;
                var targetOffset = Math.Clamp(beforeOffset + deltaScroll, 0, scroller.ScrollableHeight);
                if (Math.Abs(targetOffset - beforeOffset) >= 0.5)
                {
                    scroller.ScrollToVerticalOffset(targetOffset);
                    // 列表向上/下滚动时同步平移框选起点，使矩形继续锚定在最初那一行
                    _bandStart = new Point(_bandStart.X, _bandStart.Y - (targetOffset - beforeOffset));
                }
            }
        }

        UpdateBand(here);
        var hits = PathsInsideBand();
        if (_bandAdditive)
        {
            var merged = new HashSet<string>(_bandBaseSelection, StringComparer.OrdinalIgnoreCase);
            merged.UnionWith(hits);
            _viewModel.ApplyRowBandSelection(merged, additive: false);
        }
        else
        {
            _viewModel.ApplyRowBandSelection(hits, additive: false);
        }

        e.Handled = true;
    }

    private void UpdateBand(Point current)
    {
        var maxX = Math.Max(0, BrowseListLayer.ActualWidth);
        var maxY = Math.Max(0, BrowseListLayer.ActualHeight);

        var clampedStartX = Math.Clamp(_bandStart.X, 0, maxX);
        var clampedStartY = Math.Clamp(_bandStart.Y, 0, maxY);
        var clampedCurrX = Math.Clamp(current.X, 0, maxX);
        var clampedCurrY = Math.Clamp(current.Y, 0, maxY);

        var left = Math.Min(clampedCurrX, clampedStartX);
        var top = Math.Min(clampedCurrY, clampedStartY);

        BandRect.Width = Math.Abs(clampedCurrX - clampedStartX);
        BandRect.Height = Math.Abs(clampedCurrY - clampedStartY);
        BandRect.Margin = new Thickness(left, top, 0, 0);
    }

    /// <summary>与矩形相交的那些行：统一换算到 <c>BrowseListLayer</c> 坐标系，消除表头高度偏移。</summary>
    private IEnumerable<string> PathsInsideBand()
    {
        var box = new Rect(BandRect.Margin.Left, BandRect.Margin.Top, BandRect.Width, BandRect.Height);

        if (box.Width < 2 && box.Height < 2)
        {
            return [];
        }

        var hits = new List<string>();

        for (var index = 0; index < BrowseList.Items.Count; index++)
        {
            // 虚拟化的列表只生成了看得见的那些行容器；拿不到容器的行本来也不在屏幕上，框不到。
            if (BrowseList.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement container)
            {
                continue;
            }

            var bounds = container.TransformToVisual(BrowseListLayer)
                .TransformBounds(new Rect(0, 0, container.ActualWidth, container.ActualHeight));

            if (!bounds.IntersectsWith(box))
            {
                continue;
            }

            if (BrowseList.ItemContainerGenerator.ItemFromContainer(container) is PreviewEntry { HasPath: true } row)
            {
                hits.Add(row.Path);
            }
        }

        return hits;
    }

    /// <summary>松手：收掉矩形与鼠标捕获。</summary>
    private void EndBand()
    {
        _bandPending = false;
        _bandClickRow = null;
        if (!_banding)
        {
            return;
        }

        _banding = false;
        BandRect.Visibility = Visibility.Collapsed;
        BandRect.Width = 0;
        BandRect.Height = 0;
        _bandBaseSelection.Clear();
        if (BrowseList.IsMouseCaptured)
        {
            BrowseList.ReleaseMouseCapture();
        }
    }

    private void OnPreviewEntryPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_banding)
        {
            EndBand();
            e.Handled = true;
            return;
        }

        if (_bandPending)
        {
            var clickedRow = _bandClickRow;
            var additive = _bandAdditive;
            _bandPending = false;
            _bandClickRow = null;

            // 单击真正空白区且未按 Ctrl/Shift：清空多选（与资源管理器一致）。
            if (clickedRow is null && !additive && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                _viewModel.ClearRowSelection();
            }
        }
    }

    private void OnBrowseListLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_banding)
        {
            EndBand();
        }
    }

    private void OnPreviewEntryMouseMove(object sender, MouseEventArgs e)
    {
        if (_banding)
        {
            OnBandMove(e);
            return;
        }

        if (_bandPending)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                _bandPending = false;
                _bandClickRow = null;
                return;
            }

            if (PastDragThreshold(e.GetPosition(this), _previewDragStart))
            {
                BeginBand();
                OnBandMove(e);
            }

            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed || _previewDragCandidate is not { } entry)
        {
            return;
        }

        if (!PastDragThreshold(e.GetPosition(this), _previewDragStart))
        {
            return;
        }

        _previewDragCandidate = null;
        StartFileDrag(_viewModel.DragRowPaths(entry));
    }

    private static bool IsRowNameContentHit(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is FrameworkElement { Name: "RowNameContent" })
            {
                return true;
            }

            if (current is ListBoxItem or ListBox)
            {
                return false;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private static bool IsScrollBarHit(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is System.Windows.Controls.Primitives.ScrollBar)
            {
                return true;
            }

            if (current is ListBox)
            {
                return false;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
            {
                return typed;
            }

            if (FindVisualChild<T>(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private void OnDesktopFilePreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _desktopDragStart = e.GetPosition(this);
        _desktopDragCandidate = IsButtonHit(e.OriginalSource as DependencyObject)
            ? null
            : Resolve<DesktopFileItemViewModel>(e.OriginalSource as DependencyObject);
    }

    private void OnDesktopFileMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _desktopDragCandidate is not { } file)
        {
            return;
        }

        if (!PastDragThreshold(e.GetPosition(this), _desktopDragStart))
        {
            return;
        }

        _desktopDragCandidate = null;
        StartFileDrag([file.Path]);
    }

    private static bool PastDragThreshold(Point position, Point start)
        => Math.Abs(position.X - start.X) >= SystemParameters.MinimumHorizontalDragDistance
        || Math.Abs(position.Y - start.Y) >= SystemParameters.MinimumVerticalDragDistance;

    /// <summary>
    /// 把真实路径交给系统：外部程序（微信、浏览器上传区、资源管理器）只认 CF_HDROP，
    /// 也就是 <see cref="DataFormats.FileDrop"/>，我们自己那套自定义格式它们看不懂。
    /// 效果只给 Copy：拖出去是复制一份引用给对方，DeskMate 自己不移动、不删除任何文件。
    /// </summary>
    private void StartFileDrag(IReadOnlyList<string> paths)
    {
        var real = paths
            .Where(path => !string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path)))
            .ToArray();

        if (real.Length == 0)
        {
            return;
        }

        var data = new DataObject();
        data.SetData(DataFormats.FileDrop, real);
        DragDrop.DoDragDrop(this, data, DragDropEffects.Copy);
    }

    /// <summary>
    /// 卡片区量到了实际宽度就报给视图模型决定列数。挂在 ItemsControl 上而不是窗口上：
    /// 右边内容窗格一开、或者滚动条一出现，可用的宽度就变了，而这两个都改不了窗口的宽度。
    /// </summary>
    private void OnCardAreaSizeChanged(object sender, SizeChangedEventArgs e) => _viewModel.ReportCardAreaWidth(e.NewSize.Width);

    /// <summary>单击桌面分类里的文件：选中高亮并延迟弹出右侧预览（若紧接着双击则直接打开）。</summary>
    private void OnDesktopFileClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 1 || ConsumeDoubleClickMouseUp() || IsButtonHit(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (Resolve<DesktopFileItemViewModel>(e.OriginalSource as DependencyObject) is { } file)
        {
            RememberGesture(file);
            _viewModel.SelectDesktopFile(file, preview: false);
            ScheduleFilePreview(file.Path);
            e.Handled = true;
        }
    }

    /// <summary>内容页上点「⤢」：把这一份放大成独立窗口看。</summary>
    private void OnFilePopoutRequested(object? sender, FilePreviewViewModel preview) => _filePreview.ShowFor(preview, this);

    /// <summary>双击桌面分类里的文件：与在桌面上双击等效，交给系统关联程序打开。</summary>
    private void OnDesktopFileDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || (IsButtonHit(e.OriginalSource as DependencyObject) && !HasFreshGesture()))
        {
            return;
        }

        CancelPendingFilePreview();
        var file = ResolveGesture<DesktopFileItemViewModel>(e.OriginalSource as DependencyObject);
        if (file is not null)
        {
            file.OpenCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnPreviewEntryClick(object sender, MouseButtonEventArgs e)
    {
        if (_banding)
        {
            EndBand();
            e.Handled = true;
            return;
        }

        if (ConsumeDoubleClickMouseUp() || IsButtonHit(e.OriginalSource as DependencyObject))
        {
            return;
        }

        // 刚换过层（比如双击顶层卡片/子目录进入后，第二下鼠标抬起落在新一层的行上）：
        // 短时间窗内拦住，避免进入后误选新层第一行。
        if (IsLayerSwitchEcho(e))
        {
            e.Handled = true;
            return;
        }

        if (Resolve<PreviewEntry>(e.OriginalSource as DependencyObject) is not { } entry)
        {
            return;
        }

        // 单击只做选中高亮（若点击文件则延迟在右侧窗格看内容，紧接着双击就直接打开）；目录双击才进入。
        RememberGesture(entry);

        if (!_viewModel.HandleRowClick(entry, Keyboard.Modifiers.HasFlag(ModifierKeys.Control), Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)))
        {
            CancelPendingFilePreview();
            return;
        }

        if (!entry.IsDirectory && entry.HasPath)
        {
            ScheduleFilePreview(entry.Path);
        }
        else
        {
            CancelPendingFilePreview();
        }
    }

    private void OnPreviewEntryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (IsLayerSwitchEcho(e))
        {
            e.Handled = true;
            return;
        }

        if (IsButtonHit(e.OriginalSource as DependencyObject) && !HasFreshGesture())
        {
            return;
        }

        CancelPendingFilePreview();

        // 列表与内容窗格现在同时出现，所以双击要认「这一下手势从哪儿起的」：
        // 第一下点开内容窗格会让卡片/行重排，第二下的光标底下可能已经不是刚才那个条目了。
        if (ResolveGesture<PreviewEntry>(e.OriginalSource as DependencyObject) is { } entry)
        {
            if (entry.IsDirectory && !Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                RememberLayerSwitch(e);
                _viewModel.EnterFolder(entry);
            }
            else
            {
                _viewModel.OpenPreviewEntry(entry);
            }

            e.Handled = true;
        }
    }

    /// <summary>
    /// 键盘导航。条目本身 <c>Focusable=False</c>（这套面板一开始就不是靠 WPF 焦点走的），
    /// 所以方向键不能交给控件自己处理 —— 由视图模型持「虚拟焦点」，窗口只负责按键到动作的翻译和把行滚进视野。
    /// <para>
    /// 输入框里、按钮上（回车是激活按钮）一律不抢；回车抢了按钮就是「Tab 到星星按回车没反应」。
    /// </para>
    /// </summary>
    /// <summary>
    /// 地址栏那一格：点空白处就转成可编辑（资源管理器同一只手）。
    /// 点在面包屑段或复制按钮上时不算 —— 那一下本来就有自己的事要做。
    /// </summary>
    private void OnAddressBarClick(object sender, MouseButtonEventArgs e)
    {
        if (IsButtonHit(e.OriginalSource as DependencyObject)
            || e.OriginalSource is DependencyObject source && IsInsidePathBox(source))
        {
            return;
        }

        FocusPathBox();
    }

    private bool IsInsidePathBox(DependencyObject source)
    {
        DependencyObject? current = source;

        while (current is not null)
        {
            if (ReferenceEquals(current, PathBox))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    /// <summary>地址栏里按回车 = 跳过去；按 Esc = 退出编辑，那一格换回面包屑。</summary>
    private void OnPathBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Keyboard.ClearFocus();
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Enter && e.Key != Key.Return)
        {
            return;
        }

        _viewModel.GoToPathBoxCommand.Execute(null);

        // 跳完退出编辑态：资源管理器也是这个收场 —— 地址栏回到面包屑，人接着看列表。
        Keyboard.ClearFocus();
        e.Handled = true;
    }

    /// <summary>
    /// 焦点进出地址栏时告诉视图模型「现在有人在打字」。
    /// 不这么做的话：磁盘监听一刷新、或焦点走到别的条目上，框里刚粘了一半的路径就被盖掉。
    /// <para>
    /// 判据取 <c>e.NewFocus</c> 而不是 <c>PathBox.IsKeyboardFocusWithin</c>：后者在 LostKeyboardFocus
    /// 那一刻还没换手，读出来仍是 true —— 于是「编辑中」永远撤不掉，地址栏再也不跟着现场走（自检抓到过）。
    /// </para>
    /// </summary>
    private void OnPathBoxFocusChanged(object sender, KeyboardFocusChangedEventArgs e)
        => _viewModel.IsPathBoxEditing = ReferenceEquals(e.NewFocus, PathBox);

    /// <summary>聚焦路径框并全选（Ctrl+L，与资源管理器同一个键）。</summary>
    private void FocusPathBox()
    {
        PathBox.Focus();
        Keyboard.Focus(PathBox);
        PathBox.SelectAll();
    }

    private bool TryHandleNavigationKey(KeyEventArgs e, bool typing)
    {
        if (typing)
        {
            return false;
        }

        var onButton = Keyboard.FocusedElement is System.Windows.Controls.Primitives.ButtonBase;
        var control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);

        switch (e.Key)
        {
            case Key.Up when control && _viewModel.IsBrowsing:
                _viewModel.GoUpOneLevel();
                e.Handled = true;
                return true;
            case Key.Up:
                _viewModel.MoveFocus(0, -1);
                e.Handled = true;
                return true;
            case Key.Down:
                _viewModel.MoveFocus(0, 1);
                e.Handled = true;
                return true;
            case Key.Left when _viewModel.IsBrowsing && _viewModel.FilePreview is not null:
                // 浏览列表是单列的：左右键在这儿最有用的事是「同层翻文件」，而不是撞墙。
                _viewModel.StepSiblingFile(-1);
                e.Handled = true;
                return true;
            case Key.Right when _viewModel.IsBrowsing && _viewModel.FilePreview is not null:
                _viewModel.StepSiblingFile(1);
                e.Handled = true;
                return true;
            case Key.Left:
                _viewModel.MoveFocus(-1, 0);
                e.Handled = true;
                return true;
            case Key.Right:
                _viewModel.MoveFocus(1, 0);
                e.Handled = true;
                return true;
            case Key.PageUp:
                _viewModel.MoveFocus(0, -10);
                e.Handled = true;
                return true;
            case Key.PageDown:
                _viewModel.MoveFocus(0, 10);
                e.Handled = true;
                return true;
            case Key.Home:
                _viewModel.MoveFocusToFirst();
                e.Handled = true;
                return true;
            case Key.End:
                _viewModel.MoveFocusToLast();
                e.Handled = true;
                return true;
            case Key.Back when _viewModel.IsBrowsing:
                _viewModel.GoUpOneLevel();
                e.Handled = true;
                return true;
            case Key.Enter when !onButton:
                // 回车 = 就地展开（目录走进去 / 文件看内容）；Ctrl+回车 = 交给系统打开。
                _viewModel.ActivateFocused(openExternally: control);
                e.Handled = true;
                return true;
            default:
                return false;
        }
    }

    /// <summary>焦点换了条目：把它滚进视野，否则方向键走到屏幕外就等于「按了没反应」。</summary>
    private void OnFocusChanged(object? sender, EventArgs e)
    {
        if (_viewModel.FocusedItem is not { } item)
        {
            return;
        }

        var host = ActiveFocusHost();

        if (host is null)
        {
            return;
        }

        host.UpdateLayout();

        if (host is ListBox list)
        {
            list.ScrollIntoView(item);
            return;
        }

        if (host.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement container)
        {
            container.BringIntoView();
        }
    }

    /// <summary>当前该由哪一块接焦点 —— 判据与视图模型里的 FocusHost 必须一致。</summary>
    private ItemsControl? ActiveFocusHost() => _viewModel switch
    {
        { IsBrowsing: true } => BrowseList,
        { IsSearchView: true } => SearchHost,
        { IsFavoritesView: true } => FavoritesHost,
        { IsDesktopView: true } => DesktopHost,
        { IsThisPcView: true } => ThisPcHost,
        _ => CardsHost,
    };

    // ==================== 拖卡片到分组 Tab 上归组 ====================

    /// <summary>
    /// 拖拽经过某枚分组 Tab：只有「带卡片 id 的内部拖拽」才算可落点，
    /// 从外部拖文件进来落到 Tab 上是「加入管理」，不该被当成归组。
    /// </summary>
    private void OnTabDragOver(object sender, DragEventArgs e)
    {
        var canDrop = e.Data.GetDataPresent(CardIdFormat) && sender is RadioButton { Tag: string };

        e.Effects = canDrop ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = canDrop;

        if (canDrop)
        {
            _viewModel.HighlightDropTab((string)((RadioButton)sender).Tag);
        }
    }

    private void OnTabScrollerMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer scroller && scroller.ScrollableWidth > 0)
        {
            scroller.ScrollToHorizontalOffset(scroller.HorizontalOffset - e.Delta);
            e.Handled = true;
        }
    }

    private Point _shelfDragStart;
    private string? _shelfDragSinglePath;
    private bool _shelfDragAll;

    private void OnAddToShelfMenuClick(object sender, RoutedEventArgs e)
    {
        var context = (sender as FrameworkElement)?.DataContext;
        switch (context)
        {
            case PreviewEntry row when row.HasPath:
                _viewModel.AddToShelf(_viewModel.DragRowPaths(row));
                break;
            case FavoriteCardViewModel fav when !string.IsNullOrWhiteSpace(fav.FullPath):
                _viewModel.AddToShelf([fav.FullPath]);
                break;
            case DesktopFileItemViewModel desktop when !string.IsNullOrWhiteSpace(desktop.Path):
                _viewModel.AddToShelf([desktop.Path]);
                break;
        }
    }

    private void OnShelfDragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            ShelfBar.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            ShelfBar.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
        }
    }

    private void OnShelfDragLeave(object sender, DragEventArgs e) => ResetShelfHighlight();

    private void ResetShelfHighlight()
    {
        ShelfBar.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        ShelfBar.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
    }

    private void OnShelfDragOver(object sender, DragEventArgs e)
    {
        var canDrop = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = canDrop;
    }

    private void OnShelfDrop(object sender, DragEventArgs e)
    {
        ResetShelfHighlight();
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
        {
            return;
        }

        _viewModel.AddToShelf(paths);
        e.Handled = true;
    }

    private void OnShelfChipMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ShelfEntryViewModel entry })
        {
            _shelfDragStart = e.GetPosition(this);
            _shelfDragSinglePath = entry.FullPath;
            _shelfDragAll = false;
        }
    }

    private void OnShelfChipMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || string.IsNullOrEmpty(_shelfDragSinglePath))
        {
            return;
        }

        var delta = e.GetPosition(this) - _shelfDragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var path = _shelfDragSinglePath;
        _shelfDragSinglePath = null;
        try
        {
            DragDrop.DoDragDrop(this, new DataObject(DataFormats.FileDrop, new[] { path }), DragDropEffects.Copy | DragDropEffects.Move);
        }
        catch
        {
        }
    }

    private void OnShelfDragAllMouseDown(object sender, MouseButtonEventArgs e)
    {
        _shelfDragStart = e.GetPosition(this);
        _shelfDragSinglePath = null;
        _shelfDragAll = true;
    }

    private void OnShelfDragAllMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || !_shelfDragAll || _viewModel.ShelfItems.Count == 0)
        {
            return;
        }

        var delta = e.GetPosition(this) - _shelfDragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _shelfDragAll = false;
        var allPaths = _viewModel.ShelfItems.Select(x => x.FullPath).ToArray();
        try
        {
            DragDrop.DoDragDrop(this, new DataObject(DataFormats.FileDrop, allPaths), DragDropEffects.Copy | DragDropEffects.Move);
        }
        catch
        {
        }
    }

    private void OnTabDragLeave(object sender, DragEventArgs e) => _viewModel.HighlightDropTab(null);

    private async void OnTabDrop(object sender, DragEventArgs e)
    {
        _viewModel.HighlightDropTab(null);

        if (sender is not RadioButton { Tag: string tabId })
        {
            return;
        }

        var ids = ReadDroppedIds(e);

        if (ids.Count == 0)
        {
            return;
        }

        e.Handled = true;
        await _viewModel.MoveToGroupAsync(tabId, ids);
    }

    /// <summary>整批 id 优先；拿不到（外部程序自己构造的拖拽数据）才退回单张那一份。</summary>
    private IReadOnlyList<string> ReadDroppedIds(DragEventArgs e)
    {
        if (e.Data.GetData(CardIdsFormat) is string[] batch && batch.Length > 0)
        {
            return batch;
        }

        return e.Data.GetData(CardIdFormat) is string single ? [single] : [];
    }

    /// <summary>列头点一下：同一列翻转方向，换列则按该列的习惯给默认方向。</summary>
    private void OnSortHeaderClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key })
        {
            _ = _viewModel.ToggleSortAsync(key);
        }
    }

    /// <summary>右键「粘贴」：与 Ctrl+V 同一个动作（当场找剪贴板，不缓存旧的复制源）。</summary>
    private void OnPasteMenuClick(object sender, RoutedEventArgs e)
        => _ = _viewModel.PasteFromClipboardAsync();

    /// <summary>
    /// 滚到列表底：补下一批行。留 48px 提前量，让人滚到底时下一批已经在屏幕上，
    /// 而不是停在一个空末尾再等。
    /// </summary>
    private void OnBrowseListScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeight <= 0)
        {
            return;
        }

        if (e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 48)
        {
            _viewModel.LoadMoreIfNeeded();
        }
    }

    /// <summary>重举（排序切换 / 自动刷新 / F5）之后把原来在看的那一行滚回视野。</summary>
    private void OnScrollToEntryRequested(object? sender, string path)
    {
        var target = _viewModel.PreviewItems.FirstOrDefault(
            entry => entry.HasPath
                && string.Equals(entry.Path.TrimEnd('\\', '/'), path.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));

        if (target is not null)
        {
            BrowseList.ScrollIntoView(target);
        }
    }

    private void OnRenameOverlayVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (RenameOverlay.IsVisible)
        {
            RenameBox.Focus();
            RenameBox.SelectAll();
        }
    }

    private void OnNewGroupOverlayVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (NewGroupOverlay.IsVisible)
        {
            GroupNameBox.Focus();
            GroupNameBox.SelectAll();
        }
    }

    private void OnRenameGroupOverlayVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (RenameGroupOverlay.IsVisible)
        {
            RenameGroupBox.Focus();
            RenameGroupBox.SelectAll();
        }
    }

    private void OnCreateEntryOverlayVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (CreateEntryOverlay.IsVisible)
        {
            CreateEntryBox.Focus();
            Keyboard.Focus(CreateEntryBox);
        }
    }

    private void OnCreateEntryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _viewModel.CommitCreateEntryCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _viewModel.CancelCreateEntryCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>收藏卡片：单击选中（文件延迟在右侧预览，紧接着双击则直接打开），双击目录在面板内进入，双击文件打开。</summary>
    private Point _favDragStart;
    private string? _favDragPath;

    private void OnFavoriteDragDown(object sender, MouseButtonEventArgs e)
    {
        if (IsButtonHit(e.OriginalSource as DependencyObject))
        {
            _favDragPath = null;
            return;
        }

        if (sender is FrameworkElement { DataContext: FavoriteCardViewModel card })
        {
            _favDragStart = e.GetPosition(this);
            _favDragPath = card.FullPath;
        }
    }

    private void OnFavoriteDragMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || string.IsNullOrEmpty(_favDragPath))
        {
            return;
        }

        var delta = e.GetPosition(this) - _favDragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var path = _favDragPath;
        _favDragPath = null;
        try
        {
            DragDrop.DoDragDrop(this, new DataObject(DataFormats.FileDrop, new[] { path }), DragDropEffects.Copy);
        }
        catch
        {
        }
    }

    private void OnFavoriteCardClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 1 || ConsumeDoubleClickMouseUp() || IsButtonHit(e.OriginalSource as DependencyObject))
        {
            return;
        }

        var card = Resolve<FavoriteCardViewModel>(e.OriginalSource as DependencyObject);
        if (card is not null)
        {
            RememberGesture(card);
            _viewModel.SelectFavorite(card, previewIfFile: false);
            if (!Directory.Exists(card.FullPath) && File.Exists(card.FullPath))
            {
                ScheduleFilePreview(card.FullPath);
            }
            else
            {
                CancelPendingFilePreview();
            }

            e.Handled = true;
        }
    }

    /// <summary>双击收藏卡片：目录在面板内进入（Ctrl+双击用资源管理器打开），文件用默认程序打开。</summary>
    private void OnFavoriteCardDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || (IsButtonHit(e.OriginalSource as DependencyObject) && !HasFreshGesture()))
        {
            return;
        }

        CancelPendingFilePreview();

        // 认手势起点：第一下点开内容窗格之后卡片会重排，第二下常常已经不在原来那张卡片上了。
        var card = ResolveGesture<FavoriteCardViewModel>(e.OriginalSource as DependencyObject);
        if (card is null)
        {
            LogUnresolvedDoubleClick("收藏页", e);
        }
        if (card is not null)
        {
            if (Directory.Exists(card.FullPath) && !Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                RememberLayerSwitch(e);
                _viewModel.PreviewFavorite(card);
            }
            else
            {
                card.OpenCommand.Execute(null);
            }

            e.Handled = true;
        }
    }

    /// <summary>
    /// 某一行的「重命名」：弹输入框。名字敲坏了由视图模型挡住，不改任何东西。
    /// </summary>
    private async void OnEntryRenameRequested(object? sender, EntryTarget entry)
    {
        var name = TextInputWindow.Ask(
            "重命名",
            entry.IsDirectory
                ? $"把文件夹「{entry.Name}」改成（只改名字，不挪位置）："
                : $"把「{entry.Name}」改成（只改名字，不挪位置）：",
            entry.Name);

        if (name is not null)
        {
            await _viewModel.RenameEntryAsync(entry, name);
        }
    }

    /// <summary>
    /// 某一行的「移到回收站」：必须二次确认，而且默认按钮是「否」。
    /// 说清是进回收站（还能还原），不是被抹掉 —— 这是整个面板唯一会动到磁盘的按钮。
    /// </summary>
    private async void OnEntryDeleteConfirmRequested(object? sender, EntryTarget entry)
    {
        var answer = MessageBox.Show(
            $"把「{entry.Name}」移到回收站？"
            + (entry.IsDirectory ? "\n\n这个文件夹连同它里面的东西会一起进回收站。" : string.Empty)
            + "\n\n文件进的是回收站，不是被抹掉：在回收站里右键「还原」就能回到原处。",
            "移到回收站",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (answer == MessageBoxResult.Yes)
        {
            await _viewModel.RecycleEntryAsync(entry);
        }
    }

    /// <summary>
    /// 某一行的「永久删除」：不进回收站，删了就真没了，所以确认框把「不可恢复」放在最前面，
    /// 默认按钮仍然是否 —— 手滑回车不该抹掉一个文件。
    /// </summary>
    private async void OnEntryPermanentDeleteConfirmRequested(object? sender, EntryTarget entry)
    {
        var answer = MessageBox.Show(
            $"永久删除「{entry.Name}」？"
            + (entry.IsDirectory ? "\n\n这个文件夹连同它里面的所有东西都会被一起删掉。" : string.Empty)
            + "\n\n不会进回收站，删了就找不回来了。只想让它不再显示在这个面板里的话，用卡片右键的「移除」。",
            "永久删除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (answer == MessageBoxResult.Yes)
        {
            await _viewModel.DeleteEntryPermanentlyAsync(entry);
        }
    }

    private async void OnEntriesDeleteConfirmRequested(object? sender, IReadOnlyList<EntryTarget> entries)
    {
        var answer = MessageBox.Show(
            $"把选中的 {entries.Count} 个项目移到回收站？\n\n文件进的是回收站，之后可以在回收站里右键「还原」。",
            "批量移到回收站",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (answer == MessageBoxResult.Yes)
        {
            await _viewModel.RecycleEntriesAsync(entries);
        }
    }

    private async void OnEntriesPermanentDeleteConfirmRequested(object? sender, IReadOnlyList<EntryTarget> entries)
    {
        var answer = MessageBox.Show(
            $"永久删除选中的 {entries.Count} 个项目？\n\n不会进回收站，删了就找不回来了。",
            "批量永久删除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (answer == MessageBoxResult.Yes)
        {
            await _viewModel.DeleteEntriesPermanentlyAsync(entries);
        }
    }

    /// <summary>
    /// 记下手势的起点。每次单击都记一遍 —— 所以任何一次双击，它的第一下都会把更早的记录盖掉，
    /// 「先点 A、再双击 B」仍然是打开 B。
    /// </summary>
    private void RememberGesture(object? item)
    {
        _gestureItem = item;
        _gestureAtTicks = Environment.TickCount64;
    }

    /// <summary>手势起点还算数吗（在系统那个双击时间窗里）。</summary>
    private bool HasFreshGesture() =>
        _gestureItem is not null
        && Environment.TickCount64 - _gestureAtTicks <= WindowInterop.DoubleClickWindowMs;

    /// <summary>双击该作用在哪个条目上：优先手势起点，其次才是此刻命中的那个。</summary>
    private T? ResolveGesture<T>(DependencyObject? hit)
        where T : class
    {
        if (HasFreshGesture() && _gestureItem is T remembered)
        {
            return remembered;
        }

        return Resolve<T>(hit);
    }

    /// <summary>
    /// 双击没认出任何条目时留一行。这类「用户说点了没反应」的现场，
    /// 光看代码猜不出是事件没到、还是重排把光标底下的东西换掉了，日志里一行就能分清。
    /// </summary>
    private void LogUnresolvedDoubleClick(string area, MouseButtonEventArgs e)
    {
        _logger.LogDebug(
            "{Area}：双击没认出入口的条目（此刻光标底下是 {Hit}，手势起点记的是 {Gesture}）",
            area,
            e.OriginalSource?.GetType().Name ?? "null",
            _gestureItem?.GetType().Name ?? "无");
    }

    /// <summary>
    /// 给自检用：把「第二下的落点」换成卡片区自己（相当于重排之后光标已经不在那张卡片上），
    /// 看双击还认不认得第一下点中的那个条目。不启动任何外部程序，所以可以每次自检都跑。
    /// </summary>
    internal bool DoubleClickKeepsTheGestureItemForSelfCheck() =>
        _gestureItem is not null
        && ReferenceEquals(ResolveGesture<FavoriteCardViewModel>(FavoritesHost), _gestureItem);

    /// <summary>
    /// 命中点是不是落在一个真按钮上。卡片右下角的星星和「＋」用的还是卡片的数据上下文，
    /// 不加这道判断的话，点星星会顺带触发预览 / 选中 / 拖拽，看起来像「一点收藏就弹出预览」。
    /// </summary>
    private static bool IsButtonHit(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase)
            {
                return true;
            }

            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return false;
    }

    private void OnRenameGroupKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _viewModel.CommitGroupRenameCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _viewModel.CancelRenameGroupCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>批量移除前的确认：一次点掉十几条引用不该是无声的。</summary>
    private async void OnBatchDeleteRequested(object? sender, int count)
    {
        var answer = MessageBox.Show(
            $"确定从 DeskMate 移除选中的 {count} 条引用吗？\n\n" +
            "磁盘上的文件夹一个都不会被删除或移动，只是不再显示在这个面板里；之后可以从「添加文件夹」或「扫描桌面文件夹」再加回来。",
            "移除引用",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (answer == MessageBoxResult.Yes)
        {
            await _viewModel.RemoveSelectedAsync();
        }
    }

    /// <summary>失效引用的「重新定位」：弹目录框让用户挑现在的位置。</summary>
    private async void OnRelocateRequested(object? sender, string id)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择这个文件夹现在的位置（只改 DeskMate 里的引用，磁盘上不动任何东西）",
        };

        if (dialog.ShowDialog(this) == true)
        {
            await _viewModel.RelocateAsync(id, dialog.FolderName);
        }
    }

    /// <summary>
    /// 删分组前问一句。视图模型算好了会影响几个文件夹，这里只负责把这句话摊到用户面前：
    /// 「全部 / 未分组 / 桌面分类」这些内置视图它压根不会发这个事件。
    /// </summary>
    private async void OnGroupDeleteConfirmRequested(object? sender, GroupDeleteRequest request)
    {
        var answer = MessageBox.Show(
            $"确定删除分组「{request.GroupName}」吗？\n\n" +
            $"组内 {request.FolderCount} 个文件夹会退到「未分组」，引用关系保留，磁盘上一个文件都不动。\n" +
            "删错了可以马上点提示上的「撤销」。",
            "删除分组",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (answer == MessageBoxResult.Yes)
        {
            await _viewModel.DeleteGroupAsync(request.GroupId);
        }
    }

    private void OnGroupNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            // 不合法时命令本身不会执行（CanExecute 已把「确认」置灰），这里只需要吃掉按键。
            _viewModel.CommitGroupCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnRenameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _viewModel.CommitRenameCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _viewModel.CancelRenameCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>
    /// 「更多」按钮：点一下把菜单放出来。这三个动作不常用，摊在工具栏上会把搜索框挤成几十像素，
    /// 而搜索框是这一页最该好点的东西。
    /// </summary>
    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } } button)
        {
            return;
        }

        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        button.ContextMenu.IsOpen = true;
    }

    /// <summary>搜索结果里双击：文件夹卡片开目录，文件卡片走系统关联程序。两类条目混在同一页。</summary>
    private void OnSearchHostDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || (IsButtonHit(e.OriginalSource as DependencyObject) && !HasFreshGesture()))
        {
            return;
        }

        CancelPendingFilePreview();

        // 搜索结果这一页也是「单击看、双击开」，同样要认手势起点（点开窗格会让卡片重排）。
        if (ResolveGesture<DesktopFileItemViewModel>(e.OriginalSource as DependencyObject) is { } file)
        {
            _viewModel.OpenDesktopFile(file);
            e.Handled = true;
            return;
        }

        if (ResolveGesture<FolderCardViewModel>(e.OriginalSource as DependencyObject) is { } card)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                card.Open();
            }
            else
            {
                RememberLayerSwitch(e);
                _viewModel.PreviewCard(card);
            }

            e.Handled = true;
        }
    }

    // ==================== 单击延迟预览（避免双击打开时闪出预览窗格） ====================

    private void ScheduleFilePreview(string path)
    {
        _pendingPreviewPath = path;
        if (_filePreviewDelayTimer is null)
        {
            // 等满系统 GetDoubleClickTime()（默认 500ms）：只要属于系统认定的双击节奏，第二下按下必先到并取消，预览绝不会闪出来。
            _filePreviewDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(WindowInterop.DoubleClickWindowMs) };
            _filePreviewDelayTimer.Tick += OnFilePreviewDelayTick;
        }

        _filePreviewDelayTimer.Stop();
        _filePreviewDelayTimer.Start();
    }

    private void CancelPendingFilePreview()
    {
        _pendingPreviewPath = null;
        _filePreviewDelayTimer?.Stop();
    }

    private void OnFilePreviewDelayTick(object? sender, EventArgs e)
    {
        _filePreviewDelayTimer?.Stop();
        var path = _pendingPreviewPath;
        _pendingPreviewPath = null;
        if (!string.IsNullOrEmpty(path) && IsVisible)
        {
            _viewModel.PreviewFile(path);
        }
    }

    // ==================== 进入 / 返回文件夹过渡动画 ====================

    private void OnBrowseNavigating(object? sender, BrowseNavigationDirection direction)
    {
        CancelPendingFilePreview();
        var generation = ++_navGeneration;
        ResetBrowseAnimations();

        if (!IsVisible || !SystemParameters.ClientAreaAnimation)
        {
            return;
        }

        // 先隐藏新层，等后台目录快照与首次布局落定后再以纯 GPU 位移+淡入起播，
        // 避免 RenderTargetBitmap 软件光栅化或「正在数这一层」与真实条目重排在动画中途打架掉帧。
        var target = direction switch
        {
            BrowseNavigationDirection.ExitBrowse => (FrameworkElement)GridHost,
            BrowseNavigationDirection.EnterBrowse => BrowseHost,
            _ => BrowseList,
        };
        target.Opacity = 0;

        _ = PlayBrowseTransitionAfterLayoutAsync(direction, generation);
    }

    private async Task PlayBrowseTransitionAfterLayoutAsync(BrowseNavigationDirection direction, int generation)
    {
        if (direction != BrowseNavigationDirection.ExitBrowse)
        {
            await Task.WhenAny(_viewModel.WaitForBrowsePageAsync(), Task.Delay(80));
            if (generation != _navGeneration)
            {
                return;
            }
        }

        await Dispatcher.Yield(DispatcherPriority.Loaded);
        if (generation != _navGeneration)
        {
            return;
        }

        const double slideX = 18;
        const double slideY = 10;
        var duration = TimeSpan.FromMilliseconds(170);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        switch (direction)
        {
            case BrowseNavigationDirection.Forward:
                RunSlideTransition(BrowseList, BrowseListSlide, TranslateTransform.XProperty, fromOffset: slideX, duration, ease, generation);
                break;
            case BrowseNavigationDirection.Back:
                RunSlideTransition(BrowseList, BrowseListSlide, TranslateTransform.XProperty, fromOffset: -slideX, duration, ease, generation);
                break;
            case BrowseNavigationDirection.EnterBrowse:
                RunSlideTransition(BrowseHost, BrowseHostSlide, TranslateTransform.YProperty, fromOffset: slideY, duration, ease, generation);
                break;
            case BrowseNavigationDirection.ExitBrowse:
                RunSlideTransition(GridHost, GridHostSlide, TranslateTransform.YProperty, fromOffset: -slideY, duration, ease, generation);
                break;
        }
    }

    private void RunSlideTransition(
        FrameworkElement target,
        TranslateTransform transform,
        DependencyProperty axis,
        double fromOffset,
        TimeSpan duration,
        IEasingFunction ease,
        int generation)
    {
        target.CacheMode = new BitmapCache();

        var fade = new DoubleAnimation(0.15, 1.0, duration) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            if (generation == _navGeneration)
            {
                target.CacheMode = null;
            }
        };

        target.BeginAnimation(OpacityProperty, fade);
        transform.BeginAnimation(axis, new DoubleAnimation(fromOffset, 0, duration) { EasingFunction = ease });
    }

    private void ResetBrowseAnimations()
    {
        ResetSlideElement(BrowseList, BrowseListSlide);
        ResetSlideElement(BrowseHost, BrowseHostSlide);
        ResetSlideElement(GridHost, GridHostSlide);
    }

    private static void ResetSlideElement(FrameworkElement target, TranslateTransform transform)
    {
        target.BeginAnimation(OpacityProperty, null);
        target.Opacity = 1;
        target.CacheMode = null;
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        transform.BeginAnimation(TranslateTransform.YProperty, null);
        transform.X = 0;
        transform.Y = 0;
    }

    private async Task ReloadSafelyAsync()
    {
        try
        {
            await _viewModel.LoadAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "文件夹面板载入失败");
        }
    }

    private async void OnPickFolderRequested(object? sender, EventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择要纳入 DeskMate 管理的文件夹（不会移动任何文件）",
            Multiselect = true,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        // 多选时一次交进去：视图模型会重扫一次并只报一条结果。
        var picked = dialog.FolderNames.Length > 0 ? dialog.FolderNames : [dialog.FolderName];
        await _viewModel.AddPathsAsync(picked);
    }

    /// <summary>收藏页的「＋ 收藏文件或压缩包」：任何文件都能挑，收藏只记路径。</summary>
    private async void OnPickFileRequested(object? sender, EventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要收藏的文件或压缩包（DeskMate 只记路径，不复制、不移动原文件）",
            Filter = "所有文件|*.*",
            Multiselect = true,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        await _viewModel.AddFavoritePathsAsync(dialog.FileNames);
    }

    /// <summary>新建浮层上的「换个位置…」：挑完目录回填，浮层保持打开，名字不用重打。</summary>
    private void OnPickCreateLocationRequested(object? sender, EventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "新建到哪里（只在这一层里放一个新条目，不动里面已有的东西）",
        };

        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.SetCreateEntryDirectory(dialog.FolderName);
        }
    }

    /// <summary>WrapPanel 网格里的插入点：找中心最接近光标的卡片，按其左右侧决定插在前还是插在后。</summary>
    private int DropIndexAt(Point position)
    {
        var best = -1;
        var bestDistance = double.MaxValue;
        var insertAfter = false;

        for (var index = 0; index < CardsHost.Items.Count; index++)
        {
            if (CardsHost.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement container)
            {
                continue;
            }

            var center = container.TranslatePoint(
                new Point(container.ActualWidth / 2, container.ActualHeight / 2), CardsHost);

            var dx = center.X - position.X;
            var dy = center.Y - position.Y;
            var distance = (dx * dx) + (dy * dy);

            if (distance >= bestDistance)
            {
                continue;
            }

            bestDistance = distance;
            best = index;
            insertAfter = position.X > center.X;
        }

        return best < 0 ? CardsHost.Items.Count : insertAfter ? best + 1 : best;
    }

    /// <summary>沿树上溯，找到第一个以 T 为数据上下文的元素（卡片行、预览条目都用这个）。</summary>
    private static T? Resolve<T>(DependencyObject? source) where T : class
    {
        while (source is not null)
        {
            if (source is FrameworkElement { DataContext: T data })
            {
                return data;
            }

            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return null;
    }

}
