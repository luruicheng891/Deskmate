using System.Collections.ObjectModel;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeskMate.App.Services;
using DeskMate.Core.Interfaces;
using DeskMate.Core.Models;
using DeskMate.Core.Services;
using Microsoft.Extensions.Logging;

namespace DeskMate.App.ViewModels;

/// <summary>文件夹浏览导航方向，供窗口播放对应的滑入或缩入过渡动画。</summary>
public enum BrowseNavigationDirection
{
    /// <summary>进入子文件夹。</summary>
    Forward,

    /// <summary>返回上一级或向浅层跳转。</summary>
    Back,

    /// <summary>从卡片网格进入浏览列表。</summary>
    EnterBrowse,

    /// <summary>退出浏览列表回到卡片网格。</summary>
    ExitBrowse,
}

/// <summary>
/// 文件夹管理面板的视图模型。所有增删改都只作用于 config.json 里的路径引用。
/// </summary>
public sealed partial class FolderManagerViewModel : ObservableObject
{
    private const string AllTabId = "all";
    private const string UngroupedTabId = "none";
    private const string FavoritesTabId = "fav";
    private const string ThisPcTabId = "thispc";

    /// <summary>浏览列表一屏渲染多少行；滚到底自动补下一批。</summary>
    private const int BrowsePageSize = 50;

    /// <summary>
    /// 单层快照的条数上限。到顶就不追了（盘上百万项的目录，列举+排序的代价压过「这里也能看完全部」的价值），
    /// 并在列表末尾把话说清楚、给出资源管理器出口。
    /// </summary>
    private const int BrowseSnapshotCap = 20000;

    private const int DebounceMs = 150;

    /// <summary>磁盘变化防抖：一次复制能打出几十条 watcher 事件，不能条条重举。</summary>
    private const int BrowseRefreshDebounceMs = 400;

    /// <summary>watcher 挂不上（网络盘等）时的兜底重举间隔。</summary>
    private static readonly TimeSpan BrowsePollInterval = TimeSpan.FromSeconds(60);

    /// <summary>需求 M3：预设 8 色标签。</summary>
    public static readonly IReadOnlyList<string> ColorPalette =
    [
        "#F59E0B", "#EF4444", "#10B981", "#3B82F6",
        "#8B5CF6", "#EC4899", "#14B8A6", "#64748B",
    ];

    /// <summary>浏览行图标在界面上的边长（DIP）：行高 28，图标比字略大一点才认得出类型。</summary>
    private const int RowIconSize = 16;

    /// <summary>卡片图标在界面上的边长（DIP）：卡片上那个 38 的格子留给图标 32。</summary>
    private const int CardIconSize = 32;

    private readonly IFolderService _folders;
    private readonly IAppLauncherService _launcher;
    private readonly IDesktopFileService _desktopFiles;
    private readonly IFileOperationService _files;
    private readonly IIconService _icons;
    private readonly IConfigService _config;
    private readonly ILogger<FolderManagerViewModel> _logger;
    private readonly DispatcherTimer _debounce;
    private readonly Dispatcher _dispatcher;
    private readonly List<FolderItem> _all = new();

    // ==================== 浏览列表：全量快照 + 分页 + 排序 + 磁盘监听 ====================

    /// <summary>当前这一层数到的全部条目（已按当前列排好序）。</summary>
    private readonly List<BrowseEntry> _browseSnapshot = new();

    /// <summary><see cref="PreviewItems"/> 里已渲染的真实行数（末尾的提示行不算）。</summary>
    private int _browseRendered;

    /// <summary>快照截到上限说明这层太大，末尾要给出资源管理器出口。</summary>
    private bool _browseCapped;

    /// <summary>重渲染时要保住的行（正在看的内容、或原来选中的那一项）。</summary>
    private string _browseAnchorPath = string.Empty;

    private FileSystemWatcher? _browseWatcher;
    private DispatcherTimer? _browseDebounce;
    private DispatcherTimer? _browseFallback;
    private bool _browseLive;
    private int _browseGeneration;

    /// <summary>真实窗口才开启：载入/刷新时把桌面上新出现的文件夹自动纳入管理。</summary>
    private bool _desktopSync;

    /// <summary>上一次载入从桌面自动收进来几个（0 = 没有新增）。</summary>
    private int _lastDesktopAdditions;

    /// <summary>后台列举正在进行：列表末尾给一行「正在数」，不许说成空目录。</summary>
    private bool _browseLoading;

    /// <summary>上一次加载还没回来时的信号（给 <see cref="WaitForBrowsePageAsync"/> 用）。</summary>
    private TaskCompletionSource? _browsePending;

    /// <summary>排序列。config 里的坏值回落 Name。</summary>
    private BrowseSortKey _sortKey = BrowseSortKey.Name;

    /// <summary>是否降序（翻转列内次序，目录优先不动）。</summary>
    private bool _sortDescending;

    /// <summary>列表里每一项的素材（名字/大小/时间），渲染成行时再包 <see cref="PreviewEntry"/>。</summary>
    private sealed record BrowseEntry(string Path, string Name, bool IsDirectory, long SizeBytes, DateTime Modified);

    private FolderCardViewModel? _contextCard;
    private FolderCardViewModel? _renameTarget;
    private CancellationTokenSource? _timeCts;

    /// <summary>
    /// 按路径缓存的目录足迹（最后修改时间，称过重的还带大小与文件数）。
    /// 以前每次切 Tab 都对每张卡片重新全树遍历一遍 —— 屏幕上是十几张卡，就是十几轮扫盘，
    /// 机械盘与网盘上「切个标签页卡一下」正是这么来的。
    /// </summary>
    private readonly Dictionary<string, FolderFootprint> _footprints = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 按路径缓存的目录时间（一次 stat 的结果）。卡片上只留这一行元信息，
    /// 所以它单独存：数文件要遍历整棵树，而那个数字已经不显示了。
    /// </summary>
    private readonly Dictionary<string, DateTime> _modified = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 真的去扫过盘几次（缓存命中不算）。给单测与自检用：
    /// 「切个标签页又把每张卡重数一遍」这类回归，只有把次数摆出来才看得见。
    /// </summary>
    public int FootprintProbes { get; private set; }

    /// <summary>真的去 stat 过几个目录（缓存命中不算），与 <see cref="FootprintProbes"/> 同样只给测试与自检看。</summary>
    public int TimeProbes { get; private set; }

    // 预览面板的下钻状态：点进子目录之后要能一层层退回去，也能前进或向上一级。
    private readonly Stack<string> _previewBack = new();
    private readonly Stack<string> _previewForward = new();
    private string _previewPath = string.Empty;

    // 预览是从哪张卡片点进来的。下钻到子目录之后，「＋ 新建」建的东西仍然要算回这张卡片的条目数。
    private FolderCardViewModel? _previewCard;

    /// <summary>构造文件夹管理视图模型。</summary>
    public FolderManagerViewModel(
        IFolderService folders,
        IAppLauncherService launcher,
        IDesktopFileService desktopFiles,
        IFileOperationService files,
        IIconService icons,
        IConfigService config,
        ILogger<FolderManagerViewModel> logger)
    {
        _folders = folders;
        _launcher = launcher;
        _desktopFiles = desktopFiles;
        _files = files;
        _icons = icons;
        _config = config;
        _logger = logger;
        _dispatcher = Dispatcher.CurrentDispatcher;

        // 排序偏好是全局的：在所有文件夹里都按同一列排，开面板不用每层重选一遍。
        _sortKey = BrowseSorter.ParseKey(config.Current.BrowseSortBy);
        _sortDescending = config.Current.BrowseSortDescending;

        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(DebounceMs) };
        _debounce.Tick += OnDebounceTick;

        // 默认勾选要在建列表时就算好：字段初值已经是 Options[0]，再赋一次相同引用不会触发变更通知。
        CreateEntryTypes = NewEntryCatalog.Options
            .Select(option => new NewEntryOptionViewModel(this, option)
            {
                IsSelected = ReferenceEquals(option, SelectedCreateEntryType),
            })
            .ToList();

        // 桌面分类是虚拟视图，视图模型活着的时候监听就一直在。
        _desktopFiles.Changed += OnDesktopFilesChanged;
    }

    /// <summary>需要用户选一个本地目录时由窗口响应。</summary>
    public event EventHandler? PickFolderRequested;

    /// <summary>收藏页的「＋ 收藏文件」：让窗口弹一个任意文件的挑选框。</summary>
    public event EventHandler? PickFileRequested;

    /// <summary>删分组前请窗口问一句：会连带影响到几个文件夹，得让用户点头。</summary>
    public event EventHandler<GroupDeleteRequest>? GroupDeleteConfirmRequested;

    /// <summary>需要窗口为某条失效引用弹出「选新位置」的目录框，参数是卡片 Id。</summary>
    public event EventHandler<string>? RelocateRequested;

    /// <summary>提示文本（失败/结果）。</summary>
    public event EventHandler<NoticeEventArgs>? UserNotice;

    /// <summary>某一行的「重命名」：请窗口弹输入框（要当场校验非法名与重名）。</summary>
    public event EventHandler<EntryTarget>? EntryRenameRequested;

    /// <summary>某一行的「移到回收站」：请窗口先二次确认，那一下是不可逆感最强的操作。</summary>
    public event EventHandler<EntryTarget>? EntryDeleteConfirmRequested;

    /// <summary>某一行的「永久删除」：请窗口先二次确认 —— 不进回收站，删了就真没了。</summary>
    public event EventHandler<EntryTarget>? EntryPermanentDeleteConfirmRequested;

    /// <summary>多选行的「移到回收站」：请窗口先二次确认。</summary>
    public event EventHandler<IReadOnlyList<EntryTarget>>? EntriesDeleteConfirmRequested;

    /// <summary>多选行的「永久删除」：请窗口先二次确认。</summary>
    public event EventHandler<IReadOnlyList<EntryTarget>>? EntriesPermanentDeleteConfirmRequested;

    /// <summary>当前展示的卡片。</summary>
    public ObservableCollection<FolderCardViewModel> Cards { get; } = new();

    /// <summary>顶部 Tab：全部 / 未分组 / 各分组。</summary>
    public ObservableCollection<GroupTabViewModel> Tabs { get; } = new();

    /// <summary>右键「换分组」子菜单。</summary>
    public ObservableCollection<GroupTab> GroupMenu { get; } = new();

    /// <summary>
    /// 「此电脑」里的位置：本机磁盘 + 桌面/下载/文档/图片/音乐/视频。
    /// 有了它，面板就不只是管桌面和几个受管目录，任何盘都能从这儿走进去。
    /// </summary>
    public ObservableCollection<PlaceEntry> Places { get; } = new();

    /// <summary>预览面板条目。</summary>
    public ObservableCollection<PreviewEntry> PreviewItems { get; } = new();

    /// <summary>当前桌面分类里的文件。</summary>
    public ObservableCollection<DesktopFileItemViewModel> DesktopFiles { get; } = new();

    /// <summary>「★ 收藏」页里的条目：目录、文件、压缩包都算一条。</summary>
    public ObservableCollection<FavoriteCardViewModel> FavoriteCards { get; } = new();

    /// <summary>
    /// 搜索结果：文件夹卡片与桌面文件卡片混在同一个网格里，按类型自动选模板。
    /// 混在一页是因为用户搜的时候想的是「这东西在哪」，而不是「它属于哪个视图」。
    /// </summary>
    public ObservableCollection<object> SearchHits { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearchView))]
    [NotifyPropertyChangedFor(nameof(IsFolderView))]
    [NotifyPropertyChangedFor(nameof(IsDesktopView))]
    [NotifyPropertyChangedFor(nameof(IsThisPcView))]
    [NotifyPropertyChangedFor(nameof(ViewHint))]
    private string _keyword = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDesktopView))]
    [NotifyPropertyChangedFor(nameof(IsFolderView))]
    [NotifyPropertyChangedFor(nameof(IsFavoritesView))]
    [NotifyPropertyChangedFor(nameof(IsSearchView))]
    [NotifyPropertyChangedFor(nameof(IsThisPcView))]
    [NotifyPropertyChangedFor(nameof(ViewHint))]
    private string _selectedTabId = AllTabId;

    /// <summary>
    /// 搜索状态：只要输入了词（收藏页除外，那一页是就地筛自己那几条），
    /// 结果就跨「受管文件夹 + 桌面文件」两类，而不是只在当前 Tab 里筛。
    /// </summary>
    public bool IsSearchView => Keyword.Trim().Length > 0 && !IsFavoritesView;

    /// <summary>当前选中的是桌面虚拟分类（图片 / 压缩包 / 文档 / 其他）。</summary>
    public bool IsDesktopView => !IsSearchView && DesktopFileRules.IsCategoryTab(SelectedTabId);

    /// <summary>当前是收藏视图。</summary>
    public bool IsFavoritesView => SelectedTabId == FavoritesTabId;

    /// <summary>当前是「此电脑」视图：列本机磁盘与系统文件夹，点进去就浏览整块盘。</summary>
    public bool IsThisPcView => !IsSearchView && SelectedTabId == ThisPcTabId;

    /// <summary>当前是文件夹引用视图（全部 / 未分组 / 用户分组）。</summary>
    public bool IsFolderView => !IsSearchView && !IsDesktopView && !IsFavoritesView && !IsThisPcView;

    /// <summary>
    /// 主区正在浏览某个文件夹的内部（像资源管理器那样直接走进去），而不是停在卡片网格。
    /// 右边那一栏此时是内容窗格，两边同时可见 —— 用户要的正是「列表和预览一起出现」。
    /// </summary>
    public bool IsBrowsing => IsPreviewOpen;

    /// <summary>正在浏览的这一层（空串 = 没在浏览）。</summary>
    public string BrowsePath => _previewPath;

    /// <summary>
    /// 面包屑：从盘符到当前层的每一段。点哪段就直接跳到哪一层 ——
    /// 深四五层时「按 ← 数着退回去」不是人干的事。
    /// </summary>
    public IReadOnlyList<BreadcrumbItem> Breadcrumbs => BuildBreadcrumbs(_previewPath);

    /// <summary>地址栏那一格现在显示面包屑：正在浏览、且人没在编辑它。</summary>
    public bool IsAddressSegmentsVisible => IsBrowsing && !IsPathBoxEditing;

    /// <summary>地址栏显示一格纯文本路径：没在浏览（框里是焦点那条），且人没在编辑。</summary>
    public bool IsAddressPlainTextVisible => !IsBrowsing && !IsPathBoxEditing && PathBoxText.Length > 0;

    /// <summary>这一格空着时的提示语 —— 一个空白框只会让人直接跳过它，不知道能往里粘路径。</summary>
    public bool IsAddressHintVisible => !IsPathBoxEditing && PathBoxText.Length == 0;

    partial void OnPathBoxTextChanged(string value)
    {
        // 文本层自己带底色（不然和底下的输入框重影），所以它一空就得让提示语露出来。
        OnPropertyChanged(nameof(IsAddressPlainTextVisible));
        OnPropertyChanged(nameof(IsAddressHintVisible));
    }

    /// <summary>底部操作提示，跟着当前视图换。</summary>
    public string ViewHint => IsBrowsing
        ? "单击目录 = 走进它 · 单击文件 = 右边看内容（列表留着，两边同时看） · 双击 = 交给系统打开 · Ctrl 加选 / Shift 连选 · 方向键走、回车展开、Ctrl+回车打开、Backspace 退一层 · 按住空白处可框选 · 多选后一次拖出"
        : IsSearchView
            ? "搜索结果跨受管文件夹与桌面文件 · 单击看内容 · 双击打开 · 没找到要的文件的话，Alt+Space 的全局搜索还能搜进受管目录里面"
        : IsFavoritesView
            ? "单击卡片先看内容（目录列它里面的东西，文件直接看它的内容） · 双击才打开 · 点实心 ★ 取消收藏 · 右键可打开所在位置"
        : IsThisPcView
            ? "单击磁盘或系统文件夹就走进去 · 进去之后和资源管理器一样：单击看、双击开、右键可以复制 / 重命名 / 永久删除"
            : IsDesktopView
                ? "单击文件即在右边看内容 · 双击即用系统关联程序打开，与在桌面上双击一致 · 按住可拖到微信 / 浏览器上传区 · 右下角 ☆ 收藏这个文件"
                : "单击卡片即走进它（左边列它内部、右边可看内容） · Ctrl 加选 / Shift 连选 · 双击用资源管理器打开 · 按住可拖到外部程序 · F2 改名 · Delete 移除 · 右下角 ★ 收藏、＋ 新建";

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string _renameText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GroupNameError))]
    [NotifyCanExecuteChangedFor(nameof(CommitGroupCommand))]
    private string _newGroupName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNewGroupVisible))]
    [NotifyPropertyChangedFor(nameof(IsAnyOverlayVisible))]
    private bool _isNewGroupOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RenameGroupError))]
    [NotifyCanExecuteChangedFor(nameof(CommitGroupRenameCommand))]
    private string _renameGroupText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRenameGroupVisible))]
    [NotifyPropertyChangedFor(nameof(IsAnyOverlayVisible))]
    private bool _isRenameGroupOpen;

    /// <summary>正在改名的分组 Id，空串表示浮层没在改任何东西。</summary>
    private string _renameGroupTargetId = string.Empty;

    /// <summary>刚删掉的分组名与组内文件夹 Id，供「撤销」用（只保一次，且只在本次会话内）。</summary>
    private (string Name, List<string> FolderIds)? _deletedGroup;

    /// <summary>重命名分组浮层是否可见。</summary>
    public bool IsRenameGroupVisible => IsRenameGroupOpen;

    /// <summary>
    /// 改名时的实时提示。比对时把分组自己排除掉，否则「名字没改，直接点保存」会被自己的旧名判成重名。
    /// </summary>
    public string RenameGroupError
    {
        get
        {
            var name = GroupNameRules.Normalize(RenameGroupText);
            return name.Length == 0
                ? string.Empty
                : GroupNameRules.Validate(name, TakenGroupNames(excluding: _renameGroupTargetId)) ?? string.Empty;
        }
    }

    /// <summary>新建分组浮层是否可见。</summary>
    public bool IsNewGroupVisible => IsNewGroupOpen;

    /// <summary>
    /// 分组名的实时提示。一个字都没输入时故意不提示「不能为空」——
    /// 浮层刚弹出来就报错太吵，那种情况交给置灰的「确认」按钮表达。
    /// </summary>
    public string GroupNameError => GroupNameRules.Normalize(NewGroupName).Length == 0
        ? string.Empty
        : GroupNameRules.Validate(GroupNameRules.Normalize(NewGroupName), TakenGroupNames()) ?? string.Empty;

    [ObservableProperty]
    private string _previewTitle = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBrowsing))]
    [NotifyPropertyChangedFor(nameof(ViewHint))]
    [NotifyPropertyChangedFor(nameof(IsAddressSegmentsVisible))]
    [NotifyPropertyChangedFor(nameof(IsAddressPlainTextVisible))]
    [NotifyPropertyChangedFor(nameof(IsAddressHintVisible))]
    private bool _isPreviewOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRenameVisible))]
    [NotifyPropertyChangedFor(nameof(IsAnyOverlayVisible))]
    private bool _isRenameOpen;

    /// <summary>
    /// 当前正在看内容的文件；null 表示右边那块内容窗格没开。
    /// 它开不开与左边那一页无关：左边可以是卡片网格、收藏列表、分类页，也可以是某个文件夹的列表。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFilePreviewOpen))]
    private FilePreviewViewModel? _filePreview;

    /// <summary>右边正在显示文件内容。</summary>
    public bool IsFilePreviewOpen => FilePreview is not null;

    /// <summary>要把内容放大成独立窗口时由窗口响应。</summary>
    public event EventHandler<FilePreviewViewModel>? FilePopoutRequested;

    /// <summary>
    /// 重举之后要把哪一行带回视野（排序切换、磁盘自动刷新、手动 F5 都会甩一次列表，
    /// 不锚住滚动位置就等于「看着看着自己跳回顶部」）。参数是那一行的路径。
    /// </summary>
    public event EventHandler<string>? ScrollToEntryRequested;

    /// <summary>文件夹浏览导航方向事件，供窗口在切换层级前截取快照并在切换后播放过渡动画。</summary>
    public event EventHandler<BrowseNavigationDirection>? BrowseNavigating;

    /// <summary>
    /// 卡片宽度：由窗口报进来的「卡片区实测宽度」算出能放几列，再把宽度平分。
    /// 以前三种卡片各写各的 212 / 256 DIP，结果右边内容窗格一开（520 DIP），
    /// 左边刚好只塞得下一列 —— 大片空白留在中间，用户读成「地方明明够，为什么不排两排」。
    /// </summary>
    public double CardItemWidth => _cardItemWidth;

    /// <summary>卡片区至少能放一列多宽，才考虑挤成两列。</summary>
    public const double CardMinWidth = 196;

    /// <summary>卡片之间的水平缝（模板里那个 Margin 的右半边）。</summary>
    private const double CardGap = 12;

    private double _cardItemWidth = 256;

    /// <summary>卡片网格当前几列 —— 方向键的「上/下」要走这么宽的一步。</summary>
    public int CardColumns { get; private set; } = 1;

    /// <summary>
    /// 窗口报来卡片区的实际可用宽度（已经扣掉滚动条），这里决定列数。
    /// </summary>
    public void ReportCardAreaWidth(double width)
    {
        if (width < 60)
        {
            return; // 还没布局，或者整块被收起来了：别把卡片宽度算成 0 把界面压扁
        }

        var columns = Math.Max(1, (int)((width + CardGap) / (CardMinWidth + CardGap)));
        var item = Math.Floor(width / columns) - CardGap;

        // 列数要在「宽度没变就早退」之前记下：键盘导航认的是列数。
        if (columns != CardColumns)
        {
            CardColumns = columns;
        }

        if (Math.Abs(item - _cardItemWidth) < 1)
        {
            return;
        }

        _cardItemWidth = item;
        OnPropertyChanged(nameof(CardItemWidth));
    }

    // ==================== 键盘焦点 ====================

    private IFocusable? _focused;

    /// <summary>焦点换了条目时由窗口订阅：把它滚进视野。</summary>
    public event EventHandler? FocusChanged;

    /// <summary>当前持有键盘焦点的条目（没有就是 null）。</summary>
    public IFocusable? FocusedItem => _focused;

    /// <summary>
    /// 现在该由哪个列表接住方向键。四个视图各自一份集合，且浏览态优先
    /// （浏览时主区是列表，卡片网格已经收起来了）。
    /// </summary>
    private System.Collections.IList FocusHost => IsBrowsing
        ? PreviewItems
        : IsSearchView
            ? SearchHits
            : IsFavoritesView
                ? FavoriteCards
                : IsDesktopView
                    ? DesktopFiles
                    : IsThisPcView
                        ? Places
                        : Cards;

    /// <summary>鼠标点某一条时同步焦点：点了 A 再按回车，该动的是 A。</summary>
    public void SetFocus(object? item)
    {
        var next = item as IFocusable;
        if (ReferenceEquals(next, _focused))
        {
            return;
        }

        ApplyFocus(next);
    }

    /// <summary>
    /// 方向键移动焦点。网格视图按二维走（左右 ±1、上下 ±列数），浏览列表是一维（上下 ±1）。
    /// 越界就停在原地 —— 从最后一行「往下」不该跳回第一行，那会让人以为按键失灵。
    /// </summary>
    public void MoveFocus(int horizontal, int vertical)
    {
        var host = FocusHost;

        if (host.Count == 0)
        {
            return;
        }

        var grid = !IsBrowsing;
        var columns = Math.Max(1, CardColumns);
        var index = IndexOf(host, _focused);
        var step = grid ? horizontal + vertical * columns : vertical + horizontal;

        if (step == 0)
        {
            return;
        }

        // 还没焦点时，方向键从第一条（或最后一条）起步，和文件管理器一致。
        var target = index < 0
            ? step > 0 ? 0 : host.Count - 1
            : index + step;

        if (target < 0 || target >= host.Count)
        {
            return;
        }

        ApplyFocus(host[target] as IFocusable);
    }

    /// <summary>Home：焦点跳到这一页第一条。</summary>
    public void MoveFocusToFirst() => ApplyFocus(FocusHost.Count > 0 ? FocusHost[0] as IFocusable : null);

    /// <summary>End：焦点跳到这一页最后一条。</summary>
    public void MoveFocusToLast() => ApplyFocus(FocusHost.Count > 0 ? FocusHost[FocusHost.Count - 1] as IFocusable : null);

    /// <summary>
    /// 回车 = 打开/进入焦点条目（目录在面板内进入，文件用默认程序打开）；Ctrl+回车 = 在资源管理器中打开。
    /// 返回 false 表示这条没得动（占位提示行）。
    /// </summary>
    public bool ActivateFocused(bool openExternally)
    {
        if (_focused is not { } item || item.FocusPath.Length == 0)
        {
            return false;
        }

        if (openExternally)
        {
            OpenExternally(item.FocusPath, item.FocusName);
            return true;
        }

        switch (item)
        {
            case PreviewEntry row when row.IsDirectory:
                EnterFolder(row);
                break;
            case PreviewEntry row:
                OpenPreviewEntry(row);
                break;
            case FolderCardViewModel card:
                PreviewCard(card);
                break;
            case FavoriteCardViewModel favorite when Directory.Exists(favorite.FullPath):
                PreviewFavorite(favorite);
                break;
            case FavoriteCardViewModel favorite:
                OpenExternally(favorite.FullPath, favorite.Title);
                break;
            case DesktopFileItemViewModel file:
                OpenDesktopFile(file);
                break;
            case PlaceEntry place:
                OpenPlace(place);
                break;
            default:
                return false;
        }

        return true;
    }

    /// <summary>Backspace / Alt+↑：退一层；已经在顶层就退出浏览，回到卡片网格。</summary>
    public void GoUpOneLevel()
    {
        if (!IsPreviewOpen)
        {
            return;
        }

        if (_previewBack.Count > 0)
        {
            RaiseNavigating(BrowseNavigationDirection.Back);
            _previewForward.Push(_previewPath);
            ShowPreview(_previewBack.Pop());
            return;
        }

        ClosePreview();
    }

    /// <summary>
    /// 内容窗格开着时翻同层的上一个/下一个文件（← → 的那一下）。
    /// 顺序与胶囊条、◀ ▶ 按钮共用视图模型里那一份，不再自己枚举第二遍。
    /// </summary>
    public void StepSiblingFile(int delta)
    {
        if (FilePreview is not { } preview)
        {
            return;
        }

        if (delta < 0)
        {
            preview.PreviousFileCommand.Execute(null);
        }
        else if (delta > 0)
        {
            preview.NextFileCommand.Execute(null);
        }
    }

    private void ApplyFocus(IFocusable? next)
    {
        if (_focused is { } previous && !ReferenceEquals(previous, next))
        {
            previous.IsFocused = false;
        }

        _focused = next;

        if (next is { } focused)
        {
            focused.IsFocused = true;
        }

        FocusChanged?.Invoke(this, EventArgs.Empty);

        // 焦点走到哪，路径框就显示哪一条 —— 想拿走「这个东西在哪」不必再右键。
        SyncPathBox();
    }

    /// <summary>
    /// 列表被重画之后按路径把焦点找回来（排序、分页补批、自动刷新都会重建条目对象）。
    /// 不这么做的话，方向键走到第 8 行、磁盘一变焦点就丢，接着按方向键会从第一条重新开始。
    /// </summary>
    private void RestoreFocusByPath()
    {
        var path = _focused?.FocusPath ?? string.Empty;

        if (path.Length == 0)
        {
            return;
        }

        var match = FindByPath(FocusHost, path);

        if (match is not null && !ReferenceEquals(match, _focused))
        {
            ApplyFocus(match);
        }
    }

    private static IFocusable? FindByPath(System.Collections.IList host, string path)
        => host.OfType<IFocusable>().FirstOrDefault(item => SamePath(item.FocusPath, path));

    /// <summary>
    /// 把焦点条目的路径放进剪贴板。「这个东西在哪」是最常需要拿走的信息。
    /// </summary>
    public void CopyPath(IFocusable? item)
    {
        if (item is null || item.FocusPath.Length == 0)
        {
            return;
        }

        WriteClip(item.FocusPath, $"已复制路径：{item.FocusPath}");
    }

    /// <summary>
    /// Ctrl+C：把当前选中的文件/文件夹本身放进剪贴板（CF_HDROP），
    /// 资源管理器、微信、浏览器上传区都能直接粘贴。DeskMate 自己只读引用，不移动、不复制、不删除。
    /// 列表里有选中就复制列表，否则复制卡片选中的目录。
    /// </summary>
    public void CopySelectionToClipboard()
    {
        var paths = CurrentCopyPaths();
        if (paths.Count == 0)
        {
            SetStatus("没有选中可复制的文件");
            return;
        }

        try
        {
            var data = new System.Windows.DataObject();
            data.SetData(System.Windows.DataFormats.FileDrop, paths.ToArray());

            // Preferred DropEffect = COPY：粘贴方据此知道这是「复制」而不是「剪切」，不会把原件挪走。
            data.SetData("Preferred DropEffect", new MemoryStream([1, 0, 0, 0]));

            System.Windows.Clipboard.SetDataObject(data, copy: true);
            SetStatus(paths.Count == 1
                ? $"已复制：{Path.GetFileName(paths[0])}"
                : $"已复制 {paths.Count} 项");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "复制选中项到剪贴板失败");
            SetStatus("复制失败：剪贴板可能正被其它程序占用，请稍后再试");
        }
    }

    /// <summary>
    /// 右键「复制」：先把这个条目选上（它已经在多选里就保持整批），
    /// 再走与 Ctrl+C 同一条路，剪贴板里放的是文件本身。
    /// </summary>
    public void CopyPreviewEntry(PreviewEntry entry)
    {
        if (!entry.HasPath)
        {
            return;
        }

        if (!_rowSelection.Contains(entry.Path))
        {
            _rowSelection.Clear();
            _rowSelection.Add(entry.Path);
            _rowAnchorPath = entry.Path;
            SyncRowSelection();
        }

        CopySelectionToClipboard();
    }

    /// <summary>Ctrl+C 要复制哪些路径：列表选区优先，其次卡片选区；坏掉的引用不带上。</summary>
    private List<string> CurrentCopyPaths()
    {
        var paths = _rowSelection.Count > 0
            ? PreviewItems.Where(entry => entry.HasPath && _rowSelection.Contains(entry.Path)).Select(entry => entry.Path).ToList()
            : CurrentTargets().Select(card => card.RealPath).ToList();

        var focused = _focused?.FocusPath ?? string.Empty;
        if (paths.Count == 0 && focused.Length > 0)
        {
            paths.Add(focused);
        }

        return paths
            .Where(path => !string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ==================== 粘贴：Ctrl+V 把剪贴板里的文件放进当前文件夹 ====================

    private bool _pasting;

    /// <summary>
    /// Ctrl+V：把资源管理器/桌面复制或剪切的文件粘贴到当前浏览的文件夹。
    /// 支持复制（保留原件）、剪切（移动）、同名自动加「(2)」，以及文件夹整体粘贴。
    /// </summary>
    public async Task PasteFromClipboardAsync()
    {
        if (_pasting)
        {
            return;
        }

        var target = ResolvePasteTarget();
        if (target.Length == 0)
        {
            SetStatus("先打开一个文件夹，再粘贴");
            return;
        }

        string[] sources;
        bool cut;
        try
        {
            var data = System.Windows.Clipboard.GetDataObject();
            if (data?.GetDataPresent(System.Windows.DataFormats.FileDrop) != true
                || data.GetData(System.Windows.DataFormats.FileDrop) is not string[] dropped
                || dropped.Length == 0)
            {
                SetStatus("剪贴板里没有可粘贴的文件");
                return;
            }

            sources = dropped.Where(path => File.Exists(path) || Directory.Exists(path)).ToArray();
            cut = ClipboardIsCut(data);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取剪贴板失败");
            SetStatus("粘贴失败：剪贴板可能正被其它程序占用");
            return;
        }

        if (sources.Length == 0)
        {
            SetStatus("剪贴板里没有可粘贴的文件");
            return;
        }

        _pasting = true;
        SetStatus(cut ? "正在移动…" : "正在粘贴…");

        var copied = 0;
        var failures = new List<string>();
        try
        {
            await Task.Run(() =>
            {
                foreach (var source in sources)
                {
                    try
                    {
                        if (!TryPasteEntry(source, target, cut))
                        {
                            failures.Add(Path.GetFileName(source));
                            continue;
                        }

                        copied++;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "粘贴 {Path} 失败", source);
                        failures.Add(Path.GetFileName(source));
                    }
                }
            });
        }
        finally
        {
            _pasting = false;
        }

        RefreshBrowse();

        if (failures.Count == 0)
        {
            SetStatus(cut ? $"已移动 {copied} 项" : $"已粘贴 {copied} 项");
        }
        else if (copied == 0)
        {
            SetStatus($"粘贴失败：{string.Join("、", failures.Take(3))}");
        }
        else
        {
            SetStatus($"已粘贴 {copied} 项，{failures.Count} 项失败");
        }
    }

    /// <summary>粘贴到哪：正在浏览的这一层优先，其次焦点条目所在的目录。</summary>
    private string ResolvePasteTarget()
    {
        if (IsBrowsing && _previewPath.Length > 0 && Directory.Exists(_previewPath))
        {
            return _previewPath;
        }

        var focused = _focused?.FocusPath ?? string.Empty;
        if (focused.Length == 0)
        {
            return string.Empty;
        }

        if (Directory.Exists(focused))
        {
            return focused;
        }

        return Path.GetDirectoryName(focused) ?? string.Empty;
    }

    /// <summary>复制/剪切一个条目；返回 false 表示这个条目不能放进目标目录（例如粘贴到自身）。</summary>
    private static bool TryPasteEntry(string source, string targetDirectory, bool cut)
    {
        var sourceFull = Path.GetFullPath(source);
        var targetFull = Path.GetFullPath(targetDirectory);

        if (Directory.Exists(sourceFull))
        {
            var prefix = sourceFull.EndsWith(Path.DirectorySeparatorChar)
                ? sourceFull
                : sourceFull + Path.DirectorySeparatorChar;
            if (targetFull.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || string.Equals(targetFull, sourceFull, StringComparison.OrdinalIgnoreCase))
            {
                // 把文件夹粘到它自己或它的子目录里会无限递归，直接拒绝。
                return false;
            }
        }

        var destination = UniqueDestination(targetFull, sourceFull);
        if (cut)
        {
            if (string.Equals(destination, sourceFull, StringComparison.OrdinalIgnoreCase))
            {
                // 剪切到同一个目录：位置没变，不当作失败。
                return true;
            }

            MoveEntry(sourceFull, destination);
            return true;
        }

        if (Directory.Exists(sourceFull))
        {
            CopyDirectory(sourceFull, destination);
        }
        else
        {
            File.Copy(sourceFull, destination, overwrite: false);
        }

        return true;
    }

    private static string UniqueDestination(string targetDirectory, string sourcePath)
    {
        var name = Path.GetFileName(sourcePath);
        var destination = Path.Combine(targetDirectory, name);
        if (!File.Exists(destination) && !Directory.Exists(destination))
        {
            return destination;
        }

        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var index = 2; index < 1000; index++)
        {
            destination = Path.Combine(targetDirectory, $"{stem} ({index}){extension}");
            if (!File.Exists(destination) && !Directory.Exists(destination))
            {
                return destination;
            }
        }

        return Path.Combine(targetDirectory, $"{stem} ({Guid.NewGuid():N}){extension}");
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: false);
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }

    private static void MoveEntry(string source, string destination)
    {
        if (!Directory.Exists(source))
        {
            File.Move(source, destination);
            return;
        }

        try
        {
            Directory.Move(source, destination);
        }
        catch (IOException)
        {
            // 跨卷移动目录系统不接受，退回复制后删除。
            CopyDirectory(source, destination);
            Directory.Delete(source, recursive: true);
        }
    }

    private static bool ClipboardIsCut(System.Windows.IDataObject data)
    {
        try
        {
            if (data.GetData("Preferred DropEffect") is MemoryStream stream)
            {
                stream.Position = 0;
                var buffer = new byte[4];
                if (stream.Read(buffer, 0, buffer.Length) == buffer.Length)
                {
                    return BitConverter.ToInt32(buffer, 0) == 2;
                }
            }
        }
        catch (Exception)
        {
            // 剪贴板格式由别的程序提供，读不出来就按复制处理。
        }

        return false;
    }

    // ==================== 路径框：地址栏那一格 ====================

    /// <summary>
    /// 路径框里的文字，行为对齐资源管理器的地址栏：能打字、能粘贴、能整段选中复制，
    /// 回车就「目录跳进去、文件打开」。框里显示的是「现在正在看的这一层」或「当前选中的那一条」。
    /// </summary>
    [ObservableProperty]
    private string _pathBoxText = string.Empty;

    /// <summary>
    /// 地址栏正在被人编辑（由窗口的焦点事件告知）。
    /// 编辑期间现场同步不许盖掉他写的字；失焦时立刻补回当前语境，那一格也从输入框换回面包屑。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAddressSegmentsVisible))]
    [NotifyPropertyChangedFor(nameof(IsAddressPlainTextVisible))]
    [NotifyPropertyChangedFor(nameof(IsAddressHintVisible))]
    private bool _isPathBoxEditing;

    partial void OnIsPathBoxEditingChanged(bool value)
    {
        if (!value)
        {
            SyncPathBox();
        }
    }

    /// <summary>把路径框对齐到当前语境：正在浏览的层 &gt; 焦点所在的那一条 &gt; 空着给提示语。</summary>
    public void SyncPathBox()
    {
        if (IsPathBoxEditing)
        {
            return;
        }

        var next = _previewPath.Length > 0
            ? _previewPath
            : FocusedItem?.FocusPath ?? string.Empty;

        if (!string.Equals(PathBoxText, next, StringComparison.Ordinal))
        {
            PathBoxText = next;
        }
    }

    /// <summary>路径框回车或点「跳转」：目录就在面板里走进这一层，文件交给系统打开。</summary>
    [RelayCommand]
    public void GoToPathBox()
    {
        var raw = (PathBoxText ?? string.Empty).Trim().Trim('"');

        if (raw.Length == 0)
        {
            OnNotice("路径框是空的 · 输入或粘贴一个路径，回车就过去。", ToastKind.Info);
            return;
        }

        // 资源管理器的地址栏认环境变量（%USERPROFILE%\Desktop），这里同样先展开。
        var path = Environment.ExpandEnvironmentVariables(raw);

        try
        {
            if (Directory.Exists(path))
            {
                // 与点卡片同一件事：在面板里走进这一层，不另开资源管理器窗口。
                ShowPreview(path);
                return;
            }

            if (File.Exists(path))
            {
                OpenExternally(path, System.IO.Path.GetFileName(path));
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "路径框跳转失败 {Path}", path);
            OnNotice($"打不开：{ex.Message}");
            return;
        }

        // 不存在是这里最常见的一种失败：盘没插、打错字、或者那个东西已经搬家了。
        // 说清是哪一条路径没找到，别只回一句「无效」。
        OnNotice($"这个路径不存在：{path}");
    }

    /// <summary>把路径框里的字整段复制走（框里选中再 Ctrl+C 也一样能用）。</summary>
    [RelayCommand]
    public void CopyPathBox()
    {
        var text = (PathBoxText ?? string.Empty).Trim();

        if (text.Length == 0)
        {
            OnNotice("路径框是空的 · 先输入或粘贴一个路径。", ToastKind.Info);
            return;
        }

        WriteClip(text, $"已复制：{text}");
    }

    /// <summary>写剪贴板这一件事的唯一出口：被别的程序占着是真会发生的，要说出来而不是静默失败。</summary>
    private void WriteClip(string text, string doneMessage)
    {
        try
        {
            System.Windows.Clipboard.SetText(text);
            OnNotice(doneMessage, ToastKind.Success);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "写入剪贴板失败 {Text}", text);
            OnNotice("复制失败：剪贴板现在被别的程序占着，过一下再试。");
        }
    }

    /// <summary>「打开方式…」：把这一行交给系统挑选程序。</summary>
    public void OpenWith(IFocusable? item)
    {
        if (item is null || item.FocusPath.Length == 0)
        {
            return;
        }

        // 目录没有「换个程序打开」这一说，给它选程序只会弹一个没用的框。
        if (item.FocusIsDirectory)
        {
            OnNotice("文件夹没有「打开方式」，双击就是在资源管理器里打开它。", ToastKind.Info);
            return;
        }

        try
        {
            ShellOpenWith.Show(item.FocusPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "打开设法面板失败 {Path}", item.FocusPath);
            OnNotice($"系统没给出「打开方式」面板：{ex.Message}");
        }
    }

    private static int IndexOf(System.Collections.IList host, IFocusable? item)
    {
        if (item is null)
        {
            return -1;
        }

        for (var index = 0; index < host.Count; index++)
        {
            if (ReferenceEquals(host[index], item))
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>重命名浮层是否可见。</summary>
    public bool IsRenameVisible => IsRenameOpen;

    /// <summary>载入卡片、分组与校验结果。</summary>
    public async Task LoadAsync()
    {
        await _folders.ValidateAllAsync();

        // 桌面上刚建好的文件夹也要收进来：用户建完回面板点「刷新」，不该还要再去点一次「扫描桌面」。
        // 只在真实窗口里做（见 EnableDesktopFolderSync），单测不会去碰真桌面。
        _lastDesktopAdditions = _desktopSync ? await ImportNewDesktopFoldersAsync() : 0;

        // 面板可能几小时才打开一次，桌面分类要按现场重扫，不能只靠监听。
        _desktopFiles.Refresh();
        await RebuildViewsAsync();

        // 正在某个文件夹里时，上面那一步只重建了卡片网格，列表还停在旧快照上 ——
        // 用户点「刷新」看到的「没反应」就是这条：列的是同一批旧条目。
        if (IsPreviewOpen && _previewPath.Length > 0)
        {
            _browseAnchorPath = CurrentAnchorPath();
            LoadBrowseSnapshot(_previewPath);
        }
    }

    /// <summary>
    /// 工具栏「刷新」/ F5：把当前语境整个重数一遍 —— 卡片、Tab 计数、桌面分类、
    /// 正在浏览的那一层、此电脑的磁盘列表。刷新完给一句提示，别让人对着同样的画面猜「点了没点」。
    /// </summary>
    [RelayCommand]
    public async Task RefreshAllAsync()
    {
        await LoadAsync();

        OnNotice(
            _lastDesktopAdditions > 0
                ? $"已刷新 · 桌面新增的 {_lastDesktopAdditions} 个文件夹已加入管理"
                : IsBrowsing ? "已刷新当前这一层" : "已刷新",
            ToastKind.Info);
    }

    /// <summary>
    /// 由窗口调用：开启「刷新 / 打开面板时把桌面上新出现的文件夹自动收进来」。
    /// 单元测试不开，免得它们去扫真实桌面、把机器上的目录写进测试配置。
    /// </summary>
    public void EnableDesktopFolderSync() => _desktopSync = true;

    /// <summary>上一次载入从桌面自动收进来几个文件夹（给刷新提示用）。</summary>
    public int LastDesktopAdditions => _lastDesktopAdditions;

    /// <summary>
    /// 扫一遍桌面（用户桌面 + 公共桌面）的一级目录，把还没纳入管理的加进配置。
    /// 只加文件夹引用，桌面上的东西一个都不动。
    /// </summary>
    private async Task<int> ImportNewDesktopFoldersAsync()
    {
        try
        {
            var found = await _folders.ScanDesktopFoldersAsync();
            if (found.Count == 0)
            {
                return 0;
            }

            var known = new HashSet<string>(
                _folders.GetAll().Select(item => NormalizeFolderPath(item.RealPath)),
                StringComparer.OrdinalIgnoreCase);

            // 用户主动移除过的桌面文件夹不再自动加回：那个动作的意思就是「别替我管它」。
            foreach (var ignored in _config.Current.IgnoredDesktopFolders)
            {
                known.Add(NormalizeFolderPath(ignored));
            }

            var added = 0;
            foreach (var path in found)
            {
                if (!known.Add(NormalizeFolderPath(path)))
                {
                    continue;
                }

                try
                {
                    await _folders.AddAsync(path);
                    added++;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "自动加入桌面的文件夹失败 {Path}", path);
                }
            }

            if (added > 0)
            {
                _logger.LogDebug("刷新时从桌面自动加入了 {Count} 个文件夹", added);
            }

            return added;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "扫描桌面文件夹失败");
            return 0;
        }
    }

    /// <summary>与 <c>FolderService.Normalize</c> 同一口径：去引号、去结尾分隔符，路径比较才不会重复。</summary>
    private static string NormalizeFolderPath(string path)
        => path.Trim().Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>这个目录是不是桌面上一级文件夹（用户桌面 + 公共桌面）。</summary>
    private static bool IsOnDesktop(string path)
    {
        var target = NormalizeFolderPath(path);

        foreach (var desktop in new[] { WellKnownPaths.UserDesktop, WellKnownPaths.PublicDesktop })
        {
            if (desktop.Length == 0)
            {
                continue;
            }

            var root = NormalizeFolderPath(desktop);
            if (string.Equals(target, root, StringComparison.OrdinalIgnoreCase)
                || target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 窗口重新拿到前台时补一次刷新：面板常开在一边，别的程序在盘上增删了东西，
    /// 回到这里该看到最新的样子。只做便宜的那部分，不重扫全部目录足迹。
    /// </summary>
    public async Task AutoRefreshAsync()
    {
        _desktopFiles.Refresh();

        // 在别处新建了桌面文件夹再切回来：和点「刷新」一样自动收进来。
        if (_desktopSync && await ImportNewDesktopFoldersAsync() > 0)
        {
            RebuildSource();
            RebuildTabs();
            ApplyFilter();
        }

        if (IsPreviewOpen && _previewPath.Length > 0)
        {
            _browseAnchorPath = CurrentAnchorPath();
            LoadBrowseSnapshot(_previewPath);
            return;
        }

        if (IsThisPcView)
        {
            RefreshPlaces();
        }
    }

    /// <summary>
    /// 重画一遍当前视图。
    /// <para>
    /// 目录时间这一趟只留自己马上要 await 的那一次：<c>ApplyFilter</c> 末尾本来就有一次「补齐」预热，
    /// 两边各跑一趟的话，同一次加载会把每个目录问两遍（前一趟还会被后一趟的取消拦在半路）。
    /// </para>
    /// </summary>
    private async Task RebuildViewsAsync()
    {
        RebuildSource();
        RebuildTabs();

        _holdTimes = true;
        try
        {
            ApplyFilter();
        }
        finally
        {
            _holdTimes = false;
        }

        await LoadModifiedTimesAsync();
    }

    partial void OnKeywordChanged(string value)
    {
        // 开始搜索就离开原来那一页：搜索结果和卡片网格是同一块区域，
        // 人还留在某个文件夹里的话，搜出来的东西会被列表挡住，看着像搜索没反应。
        // 内容窗格同理 —— 预览是「随用随走」的，语境换了这一眼就算看完了，不该等用户去点 ×。
        if (value.Trim().Length > 0)
        {
            ClosePreview();
        }

        _debounce.Stop();
        _debounce.Start();
    }

    private void OnDebounceTick(object? sender, EventArgs e)
    {
        _debounce.Stop();
        ApplyFilter();
    }

    /// <summary>清空搜索词。</summary>
    [RelayCommand]
    public void ClearKeyword() => Keyword = string.Empty;

    /// <summary>选择 Tab。</summary>
    [RelayCommand]
    public void SelectTab(GroupTabViewModel? tab)
    {
        if (tab is null)
        {
            return;
        }

        // 点一下**已经选中**的「全部」也要能回主界面：人钻进子文件夹之后，第一反应就是再按一次「全部」，
        // 而 SelectedTabId 没变 → 属性变更通知根本不会响，那一下就成了空操作。
        ClosePreview();

        SelectedTabId = tab.Id;
    }

    partial void OnSelectedTabIdChanged(string value)
    {
        // 换 Tab 就是换语境：浏览要退出，内容窗格也要收。
        // 原来只在「正在浏览」时才收，结果从「图片」切到「压缩包」时，右边还挂着上一张图 ——
        // 用户要的口径是预览随用随走，离开原位就自己关掉，不用手动点 ×。
        ClosePreview();

        SyncTabSelection();
        ApplyFilter();
    }

    /// <summary>点「添加」：让窗口弹出文件夹选择框。</summary>
    [RelayCommand]
    public void RequestPickFolder() => PickFolderRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>把一个目录加入管理（只写引用）。</summary>
    public Task AddPathAsync(string path) => AddPathsAsync([path]);

    /// <summary>
    /// 批量加入，并且只报一条结果：逐个弹提示的话，拖十个文件夹进来就是屏幕上一列重复的字。
    /// 某一项失败（路径不存在、没权限）不影响其余项，但要把少了几项说清楚。
    /// </summary>
    public async Task AddPathsAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        var added = new List<string>();
        string? firstError = null;

        foreach (var path in paths)
        {
            if (!Directory.Exists(path))
            {
                // 拖进来的可能是文件、失效路径或暂时打不开的网盘目录：
                // 这里必须数进「没加上」并报得出原因，不能悄悄丢掉让用户反复拖。
                firstError ??= $"{LeafName(path)}：不是文件夹，或者已经不存在了";
                continue;
            }

            try
            {
                var item = await _folders.AddAsync(path);
                added.Add(item.DisplayName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "添加文件夹失败 {Path}", path);
                firstError ??= ex.Message;
            }
        }

        InvalidateFootprints();
        await RebuildViewsAsync();

        var skipped = paths.Count - added.Count;
        var summary = added.Count switch
        {
            0 => $"一个都没加上：{firstError ?? "路径不可用"}",
            1 => $"已加入管理：{added[0]}（只引用路径，磁盘上没有改动）",
            <= 3 => $"已加入管理：{string.Join("、", added)}",
            _ => $"已加入管理 {added.Count} 个文件夹",
        };
        var kind = added.Count == 0
            ? ToastKind.Error
            : skipped > 0 ? ToastKind.Warning : ToastKind.Success;

        if (skipped > 0 && added.Count > 0)
        {
            summary += $"，另有 {skipped} 项没加上";
        }

        OnNotice(summary, kind);
    }

    /// <summary>右键：请求为这条失效引用挑一个新位置（目录框由窗口弹）。</summary>
    public void BeginRelocate(FolderCardViewModel card) => RelocateRequested?.Invoke(this, card.Id);

    /// <summary>窗口选好新路径后回来落盘：只改配置里的引用，磁盘上什么都不动。</summary>
    public async Task RelocateAsync(string id, string newPath)
    {
        try
        {
            var item = await _folders.RelocateAsync(id, newPath);
            InvalidateFootprints();
            RebuildSource();
            RebuildTabs();
            ApplyFilter();

            var card = Cards.FirstOrDefault(candidate => candidate.Id == item.Id);
            if (card is not null)
            {
                _ = LoadModifiedForAsync(card);
            }

            OnNotice($"已重新定位到：{item.RealPath}", ToastKind.Success);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "重新定位文件夹失败 {Id}", id);
            OnNotice($"重新定位失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 把桌面上还没管理的文件夹补进来。首次启动那次没点「加入管理」，后来想加就有这条，
    /// 不用再回去改 config.json。
    /// </summary>
    [RelayCommand]
    public async Task ScanDesktopAsync()
    {
        var found = await _folders.ScanDesktopFoldersAsync();
        var known = new HashSet<string>(_all.Select(item => item.RealPath), StringComparer.OrdinalIgnoreCase);
        var fresh = found.Where(path => !known.Contains(path)).ToList();

        if (fresh.Count == 0)
        {
            OnNotice(
                found.Count == 0
                    ? "桌面上没有待加入的文件夹（这里只数文件夹，散落的文件看「图片 / 文档」那些标签）。"
                    : $"桌面上的 {found.Count} 个文件夹都已经在管理里了。",
                ToastKind.Info);
            return;
        }

        await AddPathsAsync(fresh);
    }

    /// <summary>双击卡片：在资源管理器中打开该目录。</summary>
    public void OpenCard(FolderCardViewModel card)
    {
        try
        {
            _launcher.OpenInExplorer(card.RealPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "打开文件夹失败 {Path}", card.RealPath);
            OnNotice($"打不开「{card.DisplayName}」：{ex.Message}");
        }
    }

    /// <summary>进入浏览：在主区列这个文件夹的内部内容（由双击卡片或按回车触发）。</summary>
    public void PreviewCard(FolderCardViewModel card)
    {
        SetFocus(card);
        RaiseNavigating(IsPreviewOpen ? BrowseNavigationDirection.Forward : BrowseNavigationDirection.EnterBrowse);
        _previewBack.Clear();
        _previewCard = card;
        ShowPreview(card.RealPath);
    }

    /// <summary>列表里当前选了几行。</summary>
    public int SelectedRowCount => _rowSelection.Count;

    /// <summary>
    /// 列表那一侧的单击。返回 true 表示这一行该被「展开」（目录走进去 / 文件看内容）。
    /// <para>
    /// Ctrl 加选与 Shift 连选以前只有卡片有，列表里没有 —— 想批量拖出几个文件就得一个个拖。
    /// 点目录时不认 Ctrl/Shift 的展开：切页会把人正在看的那一层顶掉。
    /// </para>
    /// </summary>
    public bool HandleRowClick(PreviewEntry row, bool ctrl, bool shift)
    {
        if (!row.HasPath)
        {
            return false; // 「还有 N 项」那类提示行不进选区，也不展开
        }

        SetFocus(row);

        var paths = PreviewItems.Where(entry => entry.HasPath).Select(entry => entry.Path).ToList();
        var index = paths.FindIndex(path => SamePath(path, row.Path));

        if (shift && _rowAnchorPath.Length > 0)
        {
            var anchor = paths.FindIndex(path => SamePath(path, _rowAnchorPath));

            if (anchor >= 0 && index >= 0)
            {
                for (var step = Math.Min(anchor, index); step <= Math.Max(anchor, index); step++)
                {
                    _rowSelection.Add(paths[step]);
                }

                SyncRowSelection();
                return false;
            }
        }

        if (ctrl)
        {
            if (!_rowSelection.Remove(row.Path))
            {
                _rowSelection.Add(row.Path);
            }

            _rowAnchorPath = row.Path;
            SyncRowSelection();

            // Ctrl 点文件顺手看一眼；Ctrl 点目录不切页（切页会顶掉人正在看的那一层）。
            return !row.IsDirectory && _rowSelection.Contains(row.Path);
        }

        _rowSelection.Clear();
        _rowSelection.Add(row.Path);
        _rowAnchorPath = row.Path;
        SyncRowSelection();
        return true;
    }

    /// <summary>列表里当前选中的那些路径（自检与「批量到底选中了几条」的判据）。</summary>
    public IReadOnlyList<string> BatchRowPaths() => [.. PreviewItems.Where(entry => entry.HasPath && _rowSelection.Contains(entry.Path)).Select(entry => entry.Path)];

    /// <summary>拖出要带走的路径：选中多行就一次全带走，否则只带按住的那一行。</summary>
    public IReadOnlyList<string> DragRowPaths(PreviewEntry row)
        => _rowSelection.Count > 1 && _rowSelection.Contains(row.Path)
            ? PreviewItems.Where(entry => entry.HasPath && _rowSelection.Contains(entry.Path)).Select(entry => entry.Path).ToArray()
            : [row.Path];

    /// <summary>清掉列表选区（框选完、删除后、退出浏览时）。</summary>
    public void ClearRowSelection()
    {
        _rowSelection.Clear();
        _rowAnchorPath = string.Empty;
        SyncRowSelection();
    }

    /// <summary>全选当前浏览目录中的所有可见/已载入条目。</summary>
    public void SelectAllRows()
    {
        _rowSelection.Clear();
        foreach (var entry in PreviewItems)
        {
            if (entry.HasPath)
            {
                _rowSelection.Add(entry.Path);
            }
        }

        _rowAnchorPath = PreviewItems.LastOrDefault(e => e.HasPath)?.Path ?? string.Empty;
        SyncRowSelection();
    }

    /// <summary>按 F2 重命名当前浏览列表中选中的唯一条目。</summary>
    public void RenameSelectedRow()
    {
        if (_rowSelection.Count == 0)
        {
            OnNotice("先选中一个文件或文件夹，再按 F2。", ToastKind.Info);
            return;
        }

        if (_rowSelection.Count > 1)
        {
            OnNotice("改名一次只能对一个条目，先单击选中它。", ToastKind.Info);
            return;
        }

        var path = _rowSelection.First();
        var entry = PreviewItems.FirstOrDefault(item => item.HasPath && SamePath(item.Path, path));
        if (entry is not null)
        {
            RequestEntryRename(entry);
        }
    }

    /// <summary>将当前浏览列表选中的条目（单个或多个）提交确认移到回收站。</summary>
    public void RequestSelectedRowsRecycle()
    {
        var targets = SelectedRowTargets();
        if (targets.Count == 0)
        {
            OnNotice("先选中要移到回收站的文件或文件夹。", ToastKind.Info);
            return;
        }

        if (targets.Count == 1)
        {
            RequestEntryRecycle(targets[0]);
            return;
        }

        EntriesDeleteConfirmRequested?.Invoke(this, targets);
    }

    private List<EntryTarget> SelectedRowTargets()
        => PreviewItems
            .Where(item => item.HasPath && _rowSelection.Contains(item.Path))
            .Select(item => item.ToTarget())
            .ToList();

    private List<EntryTarget> ResolveBatchEntryTargets(EntryTarget clicked)
    {
        if (_rowSelection.Count >= 2 && _rowSelection.Contains(clicked.Path))
        {
            var targets = SelectedRowTargets();
            if (targets.Count >= 2)
            {
                return targets;
            }
        }

        return [clicked];
    }

    private void SyncRowSelection()
    {
        foreach (var entry in PreviewItems)
        {
            entry.IsSelected = entry.HasPath && _rowSelection.Contains(entry.Path);
        }

        OnPropertyChanged(nameof(SelectedRowCount));
        OnPropertyChanged(nameof(ShowBatchActionBar));
        OnPropertyChanged(nameof(BatchSelectionLabel));
        SetStatus(_baseStatus);
    }

    /// <summary>
    /// 橡皮筋框选的结果。additive=false 表示这一框取代原选区（不按 Ctrl 时的惯例）。
    /// 矩形与可视行的相交判断在窗口侧做 —— 只有它知道每个行容器的实际位置。
    /// </summary>
    public void ApplyRowBandSelection(IEnumerable<string> paths, bool additive)
    {
        if (!additive)
        {
            _rowSelection.Clear();
        }

        foreach (var path in paths)
        {
            _rowSelection.Add(path);
        }

        _rowAnchorPath = paths.LastOrDefault() ?? _rowAnchorPath;
        SyncRowSelection();
    }

    /// <summary>双击目录条目（或按回车）：直接在面板里下钻进去，不再开一个资源管理器窗口。</summary>
    public void EnterFolder(PreviewEntry entry)
    {
        if (!entry.IsDirectory || entry.Path.Length == 0
            || string.Equals(entry.Path, _previewPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        SetFocus(entry);
        RaiseNavigating(BrowseNavigationDirection.Forward);
        _previewBack.Push(_previewPath);
        _previewForward.Clear();
        ShowPreview(entry.Path);
    }

    /// <summary>
    /// 列表里双击某一项：目录 = 在资源管理器里打开它（单击已经会走进来了），文件 = 用默认程序打开。
    /// 目录必须走资源管理器而不是「系统默认程序」：两边双击同一个目录给出不同结果，用户会认为有一个是坏的。
    /// </summary>
    public void OpenPreviewEntry(PreviewEntry entry) => OpenExternally(entry.Path, entry.Name);

    /// <summary>在资源管理器里打开一个目录（失败要说清是谁打不开）。</summary>
    private void OpenFolderInExplorer(string path, string displayName)
    {
        try
        {
            _launcher.OpenInExplorer(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "在资源管理器中打开目录失败 {Path}", path);
            OnNotice($"打不开「{displayName}」：{ex.Message}");
        }
    }

    /// <summary>双击桌面分类里的文件：交给系统关联程序打开，桌面上的文件本身一个都不动。</summary>
    public void OpenDesktopFile(DesktopFileItemViewModel item) => OpenExternally(item.Path, item.Name);

    /// <summary>
    /// 「真的打开」这一件事的唯一出口。
    /// <para>
    /// 系统配了默认程序就交给它；没配（这台机器上 <c>assoc .md</c> 就查无此人）不是失败，
    /// 而是得给用户一条走得通的路 —— DeskMate 自己能看的就直接走内置查看器放大打开，
    /// 两边都不行才把原因和下一步说清楚。
    /// </para>
    /// </summary>
    private void OpenExternally(string path, string displayName)
    {
        if (path.Length == 0)
        {
            return;
        }

        // 目录一律交给资源管理器：四个视图双击同一个目录必须给出同一个结果，
        // 而「系统默认程序」那条路在部分机器上会把目录派给别的壳层。
        if (Directory.Exists(path))
        {
            OpenFolderInExplorer(path, displayName);
            return;
        }

        // 留一行现场：用户报「双击没反应」时，这行能一眼分清是「手势没走到这儿」还是「走到了但没关联」。
        var hasHandler = _launcher.HasDefaultProgram(path);
        _logger.LogInformation("打开请求：{Path}（系统关联程序：{Handler}）", path, hasHandler ? "有" : "无");

        if (!hasHandler)
        {
            if (FilePreviewRules.CanPreview(path))
            {
                PreviewFile(path);

                if (FilePreview is { } preview)
                {
                    // 双击要的是「打开来看」，窄栏那块临时预览不够，直接放大成独立窗口。
                    FilePopoutRequested?.Invoke(this, preview);
                }

                OnNotice($"这台机器上没给「{Path.GetExtension(path)}」配默认程序，已改用 DeskMate 内置查看器打开。", ToastKind.Info);
            }
            else
            {
                OnNotice($"这台机器上没有能打开「{displayName}」的默认程序。右键可以「在资源管理器中显示」，或先在 Windows 设置里给它选一个关联程序。", ToastKind.Info);
            }

            return;
        }

        try
        {
            // 单击负责在面板里走（进目录 / 看内容），双击负责跳出去（交给系统）。
            _launcher.Launch(path);

            // 已经交给源程序了，那块「临时看一眼」就没有存在的理由 —— 别让它继续盖着这个文件。
            DropContent();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "打开条目失败 {Path}", path);
            OnNotice($"打不开「{displayName}」：{ex.Message}");
        }
    }

    /// <summary>
    /// 请窗口为这一行弹改名输入框。改名要真动磁盘上的文件，所以输入框与校验都交给窗口，
    /// 视图模型只接最终结果（<see cref="RenameEntryAsync"/>）。
    /// </summary>
    public void RequestEntryRename(EntryTarget target)
    {
        if (target.Path.Length > 0)
        {
            EntryRenameRequested?.Invoke(this, target);
        }
    }

    /// <summary>某一行的「在资源管理器中显示」。</summary>
    public void RevealPreviewEntry(PreviewEntry entry)
    {
        if (!entry.HasPath)
        {
            return;
        }

        try
        {
            _launcher.OpenInExplorer(entry.Path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "定位预览条目失败 {Path}", entry.Path);
            OnNotice($"跳不到它的位置：{ex.Message}");
        }
    }

    /// <summary>请窗口二次确认「把这一行移到回收站」。真正的删除只在用户点头之后发生（<see cref="RecycleEntryAsync"/>）。</summary>
    public void RequestEntryRecycle(EntryTarget target)
    {
        if (target.Path.Length > 0)
        {
            EntryDeleteConfirmRequested?.Invoke(this, target);
        }
    }

    /// <summary>预览行那一侧的便捷入口。</summary>
    public void RequestEntryRename(PreviewEntry entry) => RequestEntryRename(entry.ToTarget());

    /// <summary>请窗口二次确认「永久删除这一行」。真正的删除只在用户点头之后发生（<see cref="DeleteEntryPermanentlyAsync"/>）。</summary>
    public void RequestEntryPermanentDelete(EntryTarget target)
    {
        if (target.Path.Length > 0)
        {
            EntryPermanentDeleteConfirmRequested?.Invoke(this, target);
        }
    }

    /// <summary>预览行那一侧的便捷入口（多选状态下右键选中项会作用到整批）。</summary>
    public void RequestEntryRecycle(PreviewEntry entry)
    {
        var targets = ResolveBatchEntryTargets(entry.ToTarget());
        if (targets.Count == 1)
        {
            RequestEntryRecycle(targets[0]);
        }
        else if (targets.Count > 1)
        {
            EntriesDeleteConfirmRequested?.Invoke(this, targets);
        }
    }

    /// <summary>预览行那一侧的便捷入口（永久删除；多选状态下右键选中项会作用到整批）。</summary>
    public void RequestEntryPermanentDelete(PreviewEntry entry)
    {
        var targets = ResolveBatchEntryTargets(entry.ToTarget());
        if (targets.Count == 1)
        {
            RequestEntryPermanentDelete(targets[0]);
        }
        else if (targets.Count > 1)
        {
            EntriesPermanentDeleteConfirmRequested?.Invoke(this, targets);
        }
    }

    /// <summary>预览行那一侧的便捷入口（改名）。</summary>
    public Task RenameEntryAsync(PreviewEntry entry, string newName) => RenameEntryAsync(entry.ToTarget(), newName);

    /// <summary>预览行那一侧的便捷入口（移到回收站）。</summary>
    public Task RecycleEntryAsync(PreviewEntry entry) => RecycleEntryAsync(entry.ToTarget());

    /// <summary>预览行那一侧的便捷入口（永久删除）。</summary>
    public Task DeleteEntryPermanentlyAsync(PreviewEntry entry) => DeleteEntryPermanentlyAsync(entry.ToTarget());

    /// <summary>
    /// 提交改名：只改名字、绝不挪位置；重名或非法字符一律拒绝并说明原因。
    /// 改完之后收藏里那条旧路径要跟着换，右边正看着它的话窗格要收掉，列表重数一遍。
    /// </summary>
    public async Task RenameEntryAsync(EntryTarget entry, string newName)
    {
        string target;
        try
        {
            target = _files.Rename(entry.Path, newName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "改名失败 {Path}", entry.Path);
            OnNotice($"没改成：{ex.Message}");
            return;
        }

        if (SamePath(target, entry.Path))
        {
            return; // 名字一个字符都没变，什么都不做
        }

        InvalidateFootprints();
        await _folders.ReplaceFavoriteAsync(entry.Path, target);

        if (FilePreview is not null && SamePath(FilePreview.FullPath, entry.Path))
        {
            DropContent();
        }

        RefreshAfterDiskChange();
        OnNotice($"已改名为「{Path.GetFileName(target)}」", ToastKind.Success);
    }

    /// <summary>
    /// 用户点头之后真的移到回收站（走 shell，所以从回收站还能捞回来）。
    /// 被取消就什么都不做；成功后把指向它的收藏一并撤掉，免得留下一条点开就报错的引用。
    /// </summary>
    public async Task RecycleEntryAsync(EntryTarget entry)
    {
        bool removed;
        try
        {
            removed = _files.Recycle(entry.Path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "移到回收站失败 {Path}", entry.Path);
            OnNotice($"没删成：{ex.Message}");
            return;
        }

        if (!removed)
        {
            return;
        }

        InvalidateFootprints();

        if (_folders.IsFavorite(entry.Path))
        {
            await _folders.RemoveFavoriteAsync(entry.Path);
        }

        // 回收的是正在浏览的这一层或它的上层：先退出去，别停在一个已经不存在的目录里。
        if (IsPreviewOpen && IsSameOrInside(_previewPath, entry.Path))
        {
            ClosePreview();
        }
        else if (FilePreview is not null && SamePath(FilePreview.FullPath, entry.Path))
        {
            DropContent();
        }

        // 回收掉的是受管文件夹本身：把那条引用一起撤掉，否则会留下一张点开就报错的卡片。
        var referenceRemoved = await RemoveManagedReferenceAsync(entry.Path);

        RefreshAfterDiskChange();

        if (referenceRemoved)
        {
            RebuildSource();
            RebuildTabs();
            ApplyFilter();
        }

        OnNotice($"已把「{entry.Name}」移到回收站，想恢复在回收站里右键「还原」", ToastKind.Success);
    }

    /// <summary>批量移到回收站（用户已确认）。</summary>
    public async Task RecycleEntriesAsync(IReadOnlyList<EntryTarget> entries)
    {
        if (entries.Count == 0)
        {
            return;
        }

        if (entries.Count == 1)
        {
            await RecycleEntryAsync(entries[0]);
            return;
        }

        var succeeded = 0;
        var failed = new List<string>();
        var referenceRemoved = false;

        foreach (var entry in entries)
        {
            try
            {
                if (!_files.Recycle(entry.Path))
                {
                    continue;
                }

                succeeded++;
                if (_folders.IsFavorite(entry.Path))
                {
                    await _folders.RemoveFavoriteAsync(entry.Path);
                }

                if (FilePreview is not null && SamePath(FilePreview.FullPath, entry.Path))
                {
                    DropContent();
                }

                if (await RemoveManagedReferenceAsync(entry.Path))
                {
                    referenceRemoved = true;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "批量移到回收站失败 {Path}", entry.Path);
                failed.Add(entry.Name);
            }
        }

        InvalidateFootprints();
        ClearRowSelection();
        RefreshAfterDiskChange();

        if (referenceRemoved)
        {
            RebuildSource();
            RebuildTabs();
            ApplyFilter();
        }

        if (failed.Count == 0)
        {
            OnNotice($"已将 {succeeded} 项移到回收站", ToastKind.Success);
        }
        else
        {
            OnNotice($"已移到回收站 {succeeded} 项，{failed.Count} 项失败：{string.Join("、", failed.Take(3))}", ToastKind.Warning);
        }
    }

    /// <summary>批量永久删除（用户已确认）。</summary>
    public async Task DeleteEntriesPermanentlyAsync(IReadOnlyList<EntryTarget> entries)
    {
        if (entries.Count == 0)
        {
            return;
        }

        if (entries.Count == 1)
        {
            await DeleteEntryPermanentlyAsync(entries[0]);
            return;
        }

        var succeeded = 0;
        var failed = new List<string>();
        var referenceRemoved = false;

        foreach (var entry in entries)
        {
            try
            {
                _files.Delete(entry.Path);
                succeeded++;
                if (_folders.IsFavorite(entry.Path))
                {
                    await _folders.RemoveFavoriteAsync(entry.Path);
                }

                if (FilePreview is not null && SamePath(FilePreview.FullPath, entry.Path))
                {
                    DropContent();
                }

                if (await RemoveManagedReferenceAsync(entry.Path))
                {
                    referenceRemoved = true;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "批量永久删除失败 {Path}", entry.Path);
                failed.Add(entry.Name);
            }
        }

        InvalidateFootprints();
        ClearRowSelection();
        RefreshAfterDiskChange();

        if (referenceRemoved)
        {
            RebuildSource();
            RebuildTabs();
            ApplyFilter();
        }

        if (failed.Count == 0)
        {
            OnNotice($"已永久删除 {succeeded} 项", ToastKind.Success);
        }
        else
        {
            OnNotice($"已永久删除 {succeeded} 项，{failed.Count} 项失败：{string.Join("、", failed.Take(3))}", ToastKind.Warning);
        }
    }

    /// <summary>
    /// 用户点头之后真的抹掉：不进回收站，文件直接删、目录连内容一起删，不可恢复。
    /// 成功后撤掉指向它的收藏，免得留下一条点开就报错的引用。
    /// </summary>
    public async Task DeleteEntryPermanentlyAsync(EntryTarget entry)
    {
        try
        {
            _files.Delete(entry.Path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "永久删除失败 {Path}", entry.Path);
            OnNotice($"没删成：{ex.Message}");
            return;
        }

        InvalidateFootprints();

        if (_folders.IsFavorite(entry.Path))
        {
            await _folders.RemoveFavoriteAsync(entry.Path);
        }

        // 删的是正在浏览的这一层或它的上层：先退出去，别停在一个已经不存在的目录里。
        if (IsPreviewOpen && IsSameOrInside(_previewPath, entry.Path))
        {
            ClosePreview();
        }
        else if (FilePreview is not null && SamePath(FilePreview.FullPath, entry.Path))
        {
            DropContent();
        }

        // 删掉的是受管文件夹本身：那条引用也要撤掉，否则会留下一张点开就报错的卡片。
        var referenceRemoved = await RemoveManagedReferenceAsync(entry.Path);

        RefreshAfterDiskChange();

        if (referenceRemoved)
        {
            RebuildSource();
            RebuildTabs();
            ApplyFilter();
        }

        OnNotice($"已永久删除「{entry.Name}」", ToastKind.Success);
    }

    /// <summary>被删掉的目录如果本身就是受管引用，把那条引用一起撤掉。返回是否真的撤了。</summary>
    private async Task<bool> RemoveManagedReferenceAsync(string path)
    {
        var managed = _all.FirstOrDefault(item => SamePath(item.RealPath, path));
        if (managed is null)
        {
            return false;
        }

        try
        {
            await _folders.RemoveAsync(managed.Id);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "永久删除后撤销引用失败 {Id}", managed.Id);
            return false;
        }
    }

    /// <summary><paramref name="path"/> 是不是 <paramref name="root"/> 本身或它里面的某一层。</summary>
    private static bool IsSameOrInside(string path, string root)
    {
        var target = NormalizeFolderPath(path);
        var basePath = NormalizeFolderPath(root);

        return string.Equals(target, basePath, StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 磁盘上的东西被这一行改掉之后，把看得见它的那些页都重算一遍
    /// （浏览列表、收藏页、桌面分类；收藏引用与足迹缓存已在上游处理）。
    /// </summary>
    private void RefreshAfterDiskChange()
    {
        RebuildBrowse();

        if (IsFavoritesView)
        {
            ApplyFilter();
        }

        if (IsDesktopView || IsSearchView)
        {
            _desktopFiles.Refresh();
            RefreshView();
        }
    }

    /// <summary>把当前这一层重新数一遍（改名/删除之后列表要立刻对上磁盘上的样子）。</summary>
    private void RebuildBrowse()
    {
        if (!IsPreviewOpen || _previewPath.Length == 0)
        {
            return;
        }

        // 显式重举：把「同层不重数」的快速路径与锚点都让开，这里要的恰恰是重数一遍。
        _browseAnchorPath = string.Empty;
        _browseCapped = false;
        PreviewItems.Clear();
        ShowPreview(_previewPath);
    }

    /// <summary>右键：到资源管理器里选中该文件，只跳转不改动。</summary>
    public void RevealDesktopFile(DesktopFileItemViewModel item)
    {
        try
        {
            _launcher.OpenInExplorer(item.Path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "定位桌面文件失败 {Path}", item.Path);
            OnNotice($"定位不到「{item.Name}」：{ex.Message}");
        }
    }

    private void OnDesktopFilesChanged(object? sender, EventArgs e)
    {
        // FileSystemWatcher 的回调跑在线程池线程上，而集合只允许 UI 线程改。
        _dispatcher.BeginInvoke(RefreshView);
    }

    /// <summary>
    /// 按最新的桌面快照与搜索词重算当前视图。
    /// 监听回调转回 UI 线程后走这里；单测里没有消息循环，也用这里直接驱动防抖之后的那一步。
    /// </summary>
    public void RefreshView()
    {
        RebuildTabs();
        ApplyFilter();
    }

    /// <summary>
    /// 返回。顺序是「先收内容窗格 → 再一层层退出下钻过的目录 → 最后退出浏览回到卡片网格」，
    /// 这样每一下都有明确去处，不会出现「按一次 ← 就从某个文件跳到了上一层的上一层」。
    /// </summary>
    [RelayCommand]
    public void GoBackPreview()
    {
        if (FilePreview is not null)
        {
            PreviewFolderOf(FilePreview);
            return;
        }

        if (_previewBack.Count > 0)
        {
            RaiseNavigating(BrowseNavigationDirection.Back);
            _previewForward.Push(_previewPath);
            ShowPreview(_previewBack.Pop());
            return;
        }

        ClosePreview();
    }

    /// <summary>是否还有可前进的历史目录。</summary>
    public bool CanGoForwardPreview => IsPreviewOpen && _previewForward.Count > 0;

    /// <summary>当前目录是否还有上一级父目录。</summary>
    public bool CanGoUpPreview => IsPreviewOpen && !string.IsNullOrEmpty(ParentDirectoryOf(_previewPath));

    /// <summary>前进到刚才退回的目录。</summary>
    [RelayCommand]
    public void GoForwardPreview()
    {
        if (_previewForward.Count == 0)
        {
            return;
        }

        RaiseNavigating(BrowseNavigationDirection.Forward);
        _previewBack.Push(_previewPath);
        ShowPreview(_previewForward.Pop());
    }

    /// <summary>向上一级目录导航。</summary>
    [RelayCommand]
    public void GoUpPreview()
    {
        var parent = ParentDirectoryOf(_previewPath);
        if (string.IsNullOrEmpty(parent))
        {
            return;
        }

        RaiseNavigating(BrowseNavigationDirection.Back);
        _previewBack.Push(_previewPath);
        _previewForward.Clear();
        ShowPreview(parent);
    }

    private static string ParentDirectoryOf(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetDirectoryName(path.TrimEnd('\\', '/')) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 窗口被点 X 关闭（隐藏）时重置回默认首页（「全部」视图、收起预览与目录浏览、清空搜索词与浮层），
    /// 以便下次打开是干净的默认界面；最小化时不会调用这里，从而保留原页面。
    /// </summary>
    public void ResetToDefaultView()
    {
        DismissOverlays();
        ClosePreview();
        DropContent();
        Keyword = string.Empty;
        SelectedTabId = AllTabId;
    }

    /// <summary>退出浏览：关掉内容窗格与目录列表，主区回到卡片网格。</summary>
    [RelayCommand]
    public void ClosePreview()
    {
        if (IsPreviewOpen)
        {
            RaiseNavigating(BrowseNavigationDirection.ExitBrowse);
        }

        FilePreview?.ReleasePdf();
        FilePreview = null;
        _previewBack.Clear();
        _previewForward.Clear();
        _previewPath = string.Empty;
        PreviewItems.Clear();
        _rowSelection.Clear();
        _rowAnchorPath = string.Empty;
        _browseSnapshot.Clear();
        _browseRendered = 0;
        _browseCapped = false;
        _browseAnchorPath = string.Empty;
        AttachBrowseWatcher(null);
        IsPreviewOpen = false;
        RaiseBrowseChanged();

        // 退出浏览之后主区是卡片网格：焦点该落回把我带进来的那张，而不是从头来。
        ApplyFocus(_previewCard);
    }

    /// <summary>
    /// 只收起右边的内容窗格，左边的列表/卡片一概不动 —— 「这一眼算看完了」。
    /// <para>
    /// 故意不 <c>ReleasePdf()</c>：同一份预览可能正开在 ⤢ 放大窗里，那边还要靠这个会话翻页；
    /// 面板这边不再引用它之后，交给回收就行。整个语境换掉（<see cref="ClosePreview"/>）才真的释放。
    /// </para>
    /// </summary>
    private void DropContent()
    {
        if (FilePreview is not null)
        {
            FilePreview = null;
        }
    }

    private void ShowPreview(string path)
    {
        // 从内容页退回「正在看的这一层」时不重新数盘：列表还挂在 ItemsSource 上，
        // 重新 Clear + Add 会把滚动条甩回顶部，用户读成「返回把我看的位置弄丢了」。
        // 改名/删除之后的重举会先清掉 PreviewItems，绕开这条快速路径。
        if (PreviewItems.Count > 0 && _browseAnchorPath.Length == 0 && SamePath(_previewPath, path))
        {
            FilePreview?.ReleasePdf();
            FilePreview = null;
            PreviewTitle = $"{LeafName(path)}　·　{path}";
            IsPreviewOpen = true;
            RaiseBrowseChanged();
            SyncPathBox();
            return;
        }

        // 换层就是换个语境：上一层的锚点带到新层会把滚动位置「锚」到一个不存在的路径上，
        // 而内容窗格属于「上一眼」，离开原位就该收（PreviewFile 稍后会自己重新挂上）。
        _browseAnchorPath = string.Empty;
        FilePreview?.ReleasePdf();
        FilePreview = null;

        _previewPath = path;
        PreviewTitle = $"{LeafName(path)}　·　{path}";
        IsPreviewOpen = true;
        RaiseBrowseChanged();

        // 换层之后焦点由这一层重新决定：上一层那一行的焦点对象已经不在本页里了，
        // 留着它只会让方向键「从不知道哪里起步」。
        ApplyFocus(null);

        // 渲染由 LoadBrowseSnapshot 负责：同步路径当场画完；现场路径先挂「正在数这一层」，
        // 数完再画 —— 别在这里就判「空目录」，那会把等待中的列表闪成一句错话。
        LoadBrowseSnapshot(path);
    }

    /// <summary>
    /// 由窗口调用：开启「现场」能力 —— 监听这一层的磁盘变化自动重举、大目录转到后台线程数。
    /// 单元测试里不开（没有消息循环、也不该真等 watcher），列表走同步路径，断言保持确定性。
    /// </summary>
    public void EnableLiveBrowse() => _browseLive = true;

    /// <summary>是否降序（单测与自检用）。</summary>
    public bool SortDescending => _sortDescending;

    /// <summary>名称列的箭头：正在按名称排 = ↑/↓，否则一个不换行空格占位（表头不许跳动）。</summary>
    public string SortNameArrow => ArrowFor(BrowseSortKey.Name);

    /// <summary>类型列的箭头。</summary>
    public string SortTypeArrow => ArrowFor(BrowseSortKey.Type);

    /// <summary>大小列的箭头。</summary>
    public string SortSizeArrow => ArrowFor(BrowseSortKey.Size);

    /// <summary>修改时间列的箭头。</summary>
    public string SortDateArrow => ArrowFor(BrowseSortKey.Date);

    private string ArrowFor(BrowseSortKey key)
        => key == _sortKey ? (_sortDescending ? "\u2193" : "\u2191") : "\u00A0";

    /// <summary>
    /// 点列头：换列按该列的「读法」给默认方向（大小/时间习惯从大到小，名称/类型 A→Z），
    /// 再点同一列翻转。列表就地重排（保住在看的那一行），偏好写回 config，下次打开面板还是它。
    /// </summary>
    public async Task ToggleSortAsync(string? key)
    {
        if (!Enum.TryParse<BrowseSortKey>(key, out var parsed) || !IsPreviewOpen)
        {
            return;
        }

        if (parsed == _sortKey)
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortKey = parsed;
            _sortDescending = parsed is BrowseSortKey.Size or BrowseSortKey.Date;
        }

        NotifySortChanged();

        var anchor = CurrentAnchorPath();
        SortSnapshot();
        _browseAnchorPath = anchor;
        RenderBrowsePage(reset: true);

        await SaveSortPreferenceAsync();
    }

    private void NotifySortChanged()
    {
        OnPropertyChanged(nameof(SortNameArrow));
        OnPropertyChanged(nameof(SortTypeArrow));
        OnPropertyChanged(nameof(SortSizeArrow));
        OnPropertyChanged(nameof(SortDateArrow));
    }

    private async Task SaveSortPreferenceAsync()
    {
        _config.Current.BrowseSortBy = _sortKey.ToString();
        _config.Current.BrowseSortDescending = _sortDescending;

        try
        {
            await _config.SaveAsync();
        }
        catch (Exception ex)
        {
            // 偏好存不上不该打断浏览，下次打开回到旧设置而已。
            _logger.LogDebug(ex, "保存浏览排序偏好失败");
        }
    }

    /// <summary>F5 / 刷新按钮：重数当前这一层，保住滚动位置与选中行。</summary>
    [RelayCommand]
    public void RefreshBrowse()
    {
        if (!IsPreviewOpen || _previewPath.Length == 0)
        {
            return;
        }

        _browseAnchorPath = CurrentAnchorPath();
        LoadBrowseSnapshot(_previewPath);
    }

    /// <summary>滚到底时由窗口调用：把下一批行补上。没有更多就是空操作。</summary>
    public void LoadMoreIfNeeded()
    {
        if (!IsPreviewOpen || _browseRendered >= _browseSnapshot.Count)
        {
            return;
        }

        _browseAnchorPath = CurrentAnchorPath();
        RenderBrowsePage(reset: false);
    }

    /// <summary>保住「正在看的那一行」：内容窗格开着就锚内容，否则锚选中行。</summary>
    private string CurrentAnchorPath()
        => FilePreview?.FullPath ?? PreviewItems.FirstOrDefault(entry => entry.IsSelected && entry.HasPath)?.Path ?? string.Empty;

    private void LoadBrowseSnapshot(string path)
    {
        var generation = ++_browseGeneration;
        _browseSnapshot.Clear();
        _browseCapped = false;

        // 上一次加载还没回来的话先放行它：让等着的人往前走，别挂在一份已经作废的结果上。
        _browsePending?.TrySetResult();
        _browsePending = null;

        if (!Directory.Exists(path))
        {
            _browseLoading = false;
            RenderBrowsePage(reset: true);
            AttachBrowseWatcher(null);
            SetBrowseStatus();
            return;
        }

        if (_browseLive)
        {
            // 大目录的列举不进 UI 线程：一次全量 stat 在机械盘上能到几百毫秒，
            // 放这儿等于把面板的点击与动画按住。等待期间先给一行「正在数」，别说成「空目录」。
            _browseLoading = true;
            RenderBrowsePage(reset: true);

            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _browsePending = pending;

            Task.Run(() =>
            {
                var entries = BuildBrowseSnapshot(path);
                _dispatcher.BeginInvoke(() =>
                {
                    if (generation != _browseGeneration)
                    {
                        return; // 人已经走了（切层/关闭），这一份作废
                    }

                    _browseSnapshot.AddRange(entries.Items);
                    _browseCapped = entries.Capped;
                    _browseLoading = false;
                    SortSnapshot();
                    RenderBrowsePage(reset: true);
                    AttachBrowseWatcher(path);
                    SetBrowseStatus();
                    pending.TrySetResult();
                });
            });
            return;
        }

        var sync = BuildBrowseSnapshot(path);
        _browseSnapshot.AddRange(sync.Items);
        _browseCapped = sync.Capped;
        _browseLoading = false;
        SortSnapshot();
        RenderBrowsePage(reset: true);
        AttachBrowseWatcher(path);
        SetBrowseStatus();
    }

    /// <summary>
    /// 等当前这一层的列表加载走完。开了「现场」能力后大目录是后台线程数的，
    /// 界面先画骨架、结果异步回来 —— 自检和调用方要用它替代「拍脑袋等 150ms」。
    /// </summary>
    public Task WaitForBrowsePageAsync() => Volatile.Read(ref _browsePending)?.Task ?? Task.CompletedTask;

    private (List<BrowseEntry> Items, bool Capped) BuildBrowseSnapshot(string path)
    {
        var items = new List<BrowseEntry>();

        try
        {
            foreach (var directory in Directory.EnumerateDirectories(path))
            {
                if (items.Count >= BrowseSnapshotCap)
                {
                    return (items, true);
                }

                DateTime modified;
                try
                {
                    modified = Directory.GetLastWriteTime(directory);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "读取目录时间失败 {Path}", directory);
                    modified = DateTime.MinValue;
                }

                items.Add(new BrowseEntry(directory, new DirectoryInfo(directory).Name, true, 0, modified));
            }

            foreach (var file in Directory.EnumerateFiles(path))
            {
                if (items.Count >= BrowseSnapshotCap)
                {
                    return (items, true);
                }

                long size = 0;
                var modified = DateTime.MinValue;
                try
                {
                    var info = new FileInfo(file);
                    size = info.Length;
                    modified = info.LastWriteTime;
                }
                catch (Exception ex)
                {
                    // 单个条目 stat 不了（重解析环、瞬时占用）不影响整层：列出来，值留空。
                    _logger.LogDebug(ex, "读取预览条目大小失败 {Path}", file);
                }

                items.Add(new BrowseEntry(file, Path.GetFileName(file), false, size, modified));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "预览目录失败 {Path}", path);
            OnNotice($"读不到该目录：{ex.Message}");
        }

        return (items, false);
    }

    private void SortSnapshot()
        => _browseSnapshot.Sort(BrowseSorter.ComparerFor<BrowseEntry>(
            _sortKey,
            _sortDescending,
            entry => new BrowseSorter.Item(entry.Name, Path.GetExtension(entry.Name), entry.IsDirectory, entry.SizeBytes, entry.Modified)));

    private void RenderBrowsePage(bool reset)
    {
        // 后台列举回来时，「正在看内容的那个文件」就是该锚住的行 —— PreviewFile 是先把内容挂上、
        // 再等这一层的行回来的，不兜这一下的话高亮会丢。
        var anchor = _browseAnchorPath.Length > 0
            ? _browseAnchorPath
            : FilePreview?.FullPath ?? string.Empty;
        _browseAnchorPath = string.Empty;

        if (reset)
        {
            PreviewItems.Clear();
            _rowSelection.Clear();
            _rowAnchorPath = string.Empty;
            _browseRendered = 0;
        }
        else if (PreviewItems.Count > _browseRendered)
        {
            // 末尾那条提示行只是「还剩多少」的说明，补批之前先摘掉，补完再按新余量重挂。
            PreviewItems.RemoveAt(PreviewItems.Count - 1);
        }

        var from = _browseRendered;
        var take = Math.Min(BrowsePageSize, _browseSnapshot.Count - from);
        for (var index = from; index < from + take; index++)
        {
            PreviewItems.Add(CreatePreviewRow(_browseSnapshot[index]));
            _browseRendered++;
        }

        if (_browseLoading)
        {
            // 现场路径还在数盘：给一行「正在数」，这时候说「空目录」是句错话。
            PreviewItems.Add(new PreviewEntry(this, "正在数这一层…", string.Empty, false));
            return;
        }

        if (_browseRendered == 0)
        {
            PreviewItems.Add(new PreviewEntry(this, "（空目录或无读取权限）", string.Empty, false));
            return;
        }

        AppendBrowseTailHint();

        if (anchor.Length > 0)
        {
            MarkSelected(anchor);

            if (reset)
            {
                // 让窗口把这一行滚回视野：重举把行对象全换了，WPF 自己不知道该停在哪。
                if (PreviewItems.Any(entry => entry.HasPath && SamePath(entry.Path, anchor)))
                {
                    ScrollToEntryRequested?.Invoke(this, anchor);
                }
            }
            else
            {
                _browseAnchorPath = anchor;
            }
        }

        RestoreFocusByPath();
    }

    /// <summary>
    /// 末尾那句「还有多少」必须说：只画一批而不告诉后面还有，用户会认为这个目录就这么大。
    /// </summary>
    private void AppendBrowseTailHint()
    {
        if (_browseCapped)
        {
            PreviewItems.Add(new PreviewEntry(
                this, $"这一层超过 {BrowseSnapshotCap} 项，只数到这里 · 双击卡片可在资源管理器里看全部", string.Empty, false));
        }
        else if (_browseRendered < _browseSnapshot.Count)
        {
            PreviewItems.Add(new PreviewEntry(
                this, $"还有 {_browseSnapshot.Count - _browseRendered} 项 · 往下滚动继续加载", string.Empty, false));
        }
    }

    private PreviewEntry CreatePreviewRow(BrowseEntry entry)
    {
        var row = new PreviewEntry(this, entry.Name, entry.Path, entry.IsDirectory, entry.SizeBytes, entry.Modified)
        {
            // 预览行也能收藏，建行时就把现值带上，星星不许先画成空心再等异步回填。
            IsFavorite = _folders.IsFavorite(entry.Path),
            SizeText = entry.IsDirectory ? string.Empty : FileText.Size(entry.SizeBytes),
            ModifiedText = entry.Modified == DateTime.MinValue ? string.Empty : FileText.Modified(entry.Modified),
        };

        _ = row.LoadIconAsync(RowIconSize);
        return row;
    }

    private void SetBrowseStatus()
    {
        if (IsPreviewOpen || _previewPath.Length > 0)
        {
            SetStatus(_browseSnapshot.Count switch
            {
                var count when count == 0 => "这一层是空的",
                var count when _browseCapped => $"这一层至少 {count} 项（已数到上限）",
                var count when count > BrowsePageSize => $"{count} 项 · 已列 {Math.Min(_browseRendered, count)}，往下滚动看剩下的",
                var count => $"{count} 项",
            });
        }
    }

    // ==================== 磁盘变化监听 ====================

    /// <summary>
    /// 换层/退出时重挂 watcher。挂不上（网络盘、权限）不报错：
    /// 有 <see cref="_browseLive"/> 时退到 60 秒兜底重举，手动 F5 永远可用。
    /// </summary>
    private void AttachBrowseWatcher(string? path)
    {
        _browseWatcher?.Dispose();
        _browseWatcher = null;
        _browseDebounce?.Stop();

        if (path is null)
        {
            _browseFallback?.Stop();
            return;
        }

        try
        {
            _browseWatcher = new FileSystemWatcher(path)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            _browseWatcher.Changed += OnBrowseDiskChanged;
            _browseWatcher.Created += OnBrowseDiskChanged;
            _browseWatcher.Deleted += OnBrowseDiskChanged;
            _browseWatcher.Renamed += OnBrowseDiskChanged;
            _browseWatcher.Error += (_, _) => EnableBrowseFallback();
            _browseWatcher.EnableRaisingEvents = true;
            _browseFallback?.Stop();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "浏览列表监听失败，退到定时兜底 {Path}", path);
            _browseWatcher = null;
            EnableBrowseFallback();
        }
    }

    private void OnBrowseDiskChanged(object sender, FileSystemEventArgs e)
    {
        if (!_browseLive)
        {
            return;
        }

        // watcher 回调在线程池线程上，防抖计时器必须回 UI 线程起。
        _dispatcher.BeginInvoke(() =>
        {
            _browseDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(BrowseRefreshDebounceMs) };
            _browseDebounce.Stop();
            _browseDebounce.Tick -= OnBrowseDebounceTick;
            _browseDebounce.Tick += OnBrowseDebounceTick;
            _browseDebounce.Start();
        });
    }

    private void OnBrowseDebounceTick(object? sender, EventArgs e)
    {
        _browseDebounce?.Stop();

        // 别的程序在动盘上的文件时，用户可能正翻到第 300 行：锚点保住，重举不甩位置。
        if (IsPreviewOpen && _previewPath.Length > 0 && !IsCreateEntryOpen)
        {
            _browseAnchorPath = CurrentAnchorPath();
            LoadBrowseSnapshot(_previewPath);
        }
    }

    private void EnableBrowseFallback()
    {
        if (_browseFallback is null)
        {
            _browseFallback = new DispatcherTimer { Interval = BrowsePollInterval };
            _browseFallback.Tick += (_, _) => RefreshBrowse();
        }

        _browseFallback.Stop();
        _browseFallback.Start();
    }

    /// <summary>面包屑那几项都是从 <see cref="_previewPath"/> 与栈里现算的，改了要一起通知。</summary>
    private void RaiseBrowseChanged()
    {
        OnPropertyChanged(nameof(BrowsePath));
        OnPropertyChanged(nameof(Breadcrumbs));
        OnPropertyChanged(nameof(IsAddressSegmentsVisible));
        OnPropertyChanged(nameof(IsAddressPlainTextVisible));
        OnPropertyChanged(nameof(CanGoForwardPreview));
        OnPropertyChanged(nameof(CanGoUpPreview));
        OnPropertyChanged(nameof(ShowBatchActionBar));
        OnPropertyChanged(nameof(BatchSelectionLabel));
    }

    /// <summary>把一个路径拆成「盘符 → … → 当前层」的面包屑段。</summary>
    private static IReadOnlyList<BreadcrumbItem> BuildBreadcrumbs(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return [];
        }

        var chain = new List<(string Display, string Path)>();

        try
        {
            var current = new DirectoryInfo(path.TrimEnd('\\', '/'));

            while (current is not null)
            {
                chain.Add((current.Name, current.FullName));
                current = current.Parent;
            }
        }
        catch (Exception)
        {
            // 路径怪（非法字符、被移走的网络盘）：宁可不给面包屑，也别让主区崩掉。
            return [];
        }

        chain.Reverse();

        // 最后一段就是当前层，它后面不该再拖一个「›」。
        return [.. chain.Select((crumb, index) => new BreadcrumbItem(crumb.Display, crumb.Path, index == chain.Count - 1))];
    }

    /// <summary>点面包屑的某一段 = 直接跳到那一层。</summary>
    [RelayCommand]
    public void BrowseTo(BreadcrumbItem? item)
    {
        if (item is null)
        {
            return;
        }

        if (IsPreviewOpen && SamePath(_previewPath, item.Path))
        {
            return;
        }

        if (!Directory.Exists(item.Path))
        {
            OnNotice($"这一层已经打不开了：{item.Path}", ToastKind.Info);
            return;
        }

        var direction = PathDepth(item.Path) < PathDepth(_previewPath)
            ? BrowseNavigationDirection.Back
            : BrowseNavigationDirection.Forward;
        RaiseNavigating(IsPreviewOpen ? direction : BrowseNavigationDirection.EnterBrowse);

        // 栈按「目标层的祖先链」重建，而不是把刚才那层压进去：跳完之后 ← 才是继续往上退，
        // 而不是被弹回刚才深钻的那个角落里。
        _previewBack.Clear();

        foreach (var crumb in BuildBreadcrumbs(item.Path).SkipLast(1))
        {
            _previewBack.Push(crumb.Path);
        }

        ShowPreview(item.Path);
    }

    private void RaiseNavigating(BrowseNavigationDirection direction) => BrowseNavigating?.Invoke(this, direction);

    private static int PathDepth(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return 0;
        }

        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var count = 0;
        foreach (var ch in trimmed)
        {
            if (ch == Path.DirectorySeparatorChar || ch == Path.AltDirectorySeparatorChar)
            {
                count++;
            }
        }

        return count;
    }

    private static string LeafName(string path)
    {
        var name = new DirectoryInfo(path).Name;
        return name.Length > 0 ? name : path;
    }

    // ==================== 文件内容预览 ====================

    /// <summary>
    /// 看一个文件的内容：只在右边开内容窗格，**不动左边那一页**。
    /// 左边摆什么取决于用户原来在看什么 —— 从收藏 / 桌面分类 / 搜索结果点进来时，
    /// 左边就该继续是那一页（把主区换成文件所在的桌面，等于把人正在看的收藏列表顶掉了）；
    /// 只有本来就在浏览某个文件夹时，那块列表才是它的家。
    /// </summary>
    public void PreviewFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            OnNotice("这个文件已经打不开了（可能被移走或删掉）。", ToastKind.Info);
            return;
        }

        var directory = Path.GetDirectoryName(path) ?? string.Empty;

        // 本来就在浏览、而且文件不在这层：换层并压栈（← 才退得回来）。
        // 同一层里翻文件不压栈，胶囊条与 ◀ ▶ 都不该多出一个「返回」台阶。
        if (IsPreviewOpen && !SamePath(_previewPath, directory))
        {
            _previewBack.Push(_previewPath);
            ShowPreview(directory);
        }

        var preview = new FilePreviewViewModel(this, _logger, path);

        FilePreview = preview;
        PreviewTitle = $"{Path.GetFileName(path)}　·　{directory}";
        RaiseBrowseChanged();
        MarkSelected(path);

        // 焦点落到刚看的那一行（如果它就在当前列表里）：接着按方向键应该从它继续走。
        SetFocus(FindByPath(PreviewItems, path) ?? _focused);

        preview.SetSiblings(SiblingFilesOf(directory));
        preview.Load();
    }

    /// <summary>
    /// 把列表里正在看内容的那一行标成选中。列表和内容现在同时出现，
    /// 不标的话右边那块内容对不上「它是列表里的哪一个」。
    /// <para>
    /// 多选的那几行也照样亮着：正在看的文件如果本来就在选区里，不能把同伴的高亮擦掉
    /// （ Ctrl 点两个文件再切下一首，列表只剩一个亮、Ctrl+C 却拷两个，看着就是错的 ）。
    /// </para>
    /// </summary>
    private void MarkSelected(string path)
    {
        foreach (var entry in PreviewItems)
        {
            entry.IsSelected = entry.HasPath
                && (SamePath(entry.Path, path) || _rowSelection.Contains(entry.Path));
        }
    }

    /// <summary>收起右边的内容窗格（主区的列表不动）。</summary>
    [RelayCommand]
    public void CloseContent()
    {
        if (FilePreview is { } preview)
        {
            PreviewFolderOf(preview);
        }
    }

    /// <summary>面包屑那行的「在资源管理器里打开这一层」：想跳出到系统里时用这一下。</summary>
    [RelayCommand]
    public void OpenBrowseInExplorer()
    {
        if (_previewPath.Length == 0)
        {
            return;
        }

        try
        {
            _launcher.OpenInExplorer(_previewPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "在资源管理器里打开失败 {Path}", _previewPath);
            OnNotice($"打不开资源管理器：{ex.Message}");
        }
    }

    /// <summary>
    /// 收起内容窗格。左边如果是某个文件夹的列表就留着（← 的第一下），
    /// 如果本来就是收藏 / 分类 / 搜索结果那一页，那更不能动 —— 收起窗格不该顺手换页。
    /// </summary>
    public void PreviewFolderOf(FilePreviewViewModel preview)
    {
        preview.ReleasePdf();
        FilePreview = null;

        if (!IsPreviewOpen)
        {
            return;
        }

        PreviewTitle = $"{LeafName(_previewPath)}　·　{_previewPath}";
        RaiseBrowseChanged();
    }

    /// <summary>内容页里的「打开」：交给系统关联程序，与在资源管理器里双击一致。</summary>
    public void OpenPreviewedFile(FilePreviewViewModel preview) => OpenExternally(preview.FullPath, preview.Name);

    /// <summary>内容页里的「在资源管理器中显示」。</summary>
    public void RevealPreviewedFile(FilePreviewViewModel preview)
    {
        try
        {
            _launcher.OpenInExplorer(preview.FullPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "定位预览中的文件失败 {Path}", preview.FullPath);
            OnNotice($"跳不到它的位置：{ex.Message}");
        }
    }

    /// <summary>把内容放大成独立窗口（窄栏里看不下的长文与 PDF 用它）。</summary>
    public void RequestFilePopout(FilePreviewViewModel preview) => FilePopoutRequested?.Invoke(this, preview);

    /// <summary>
    /// 同层里可以翻的文件。跳过隐藏/系统项与 desktop.ini 这类系统自己维护的文件 ——
    /// 翻到它们上面对谁都没用。
    /// </summary>
    private static IReadOnlyList<string> SiblingFilesOf(string directory)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return [];
        }

        try
        {
            return Directory.EnumerateFiles(directory)
                .Where(path => !DesktopFileRules.ShouldIgnore(
                    Path.GetFileName(path),
                    new FileInfo(path).Attributes))
                .OrderBy(path => Path.GetFileName(path), StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch (Exception)
        {
            // 没权限、或者目录正好被人删了：翻不了就不给按钮，别把异常甩到界面上。
            return [];
        }
    }

    /// <summary>F2：改选中那一张卡片的显示名。</summary>
    [RelayCommand]
    public void RenameSelected()
    {
        var card = Cards.FirstOrDefault(entry => _selection.Contains(entry.Id));
        if (card is null)
        {
            OnNotice("先选一张卡片，再按 F2。", ToastKind.Info);
            return;
        }

        if (_selection.Count > 1)
        {
            OnNotice("改名一次只能对一张卡片，先单击选中它。", ToastKind.Info);
            return;
        }

        BeginRename(card);
    }

    /// <summary>右键：开始重命名显示名。</summary>
    public void BeginRename(FolderCardViewModel card)
    {
        SetContextCard(card);
        _renameTarget = card;
        RenameText = card.DisplayName;
        IsRenameOpen = true;
    }

    /// <summary>提交重命名（只改显示名）。</summary>
    [RelayCommand]
    public async Task CommitRenameAsync()
    {
        if (_renameTarget is null)
        {
            return;
        }

        try
        {
            await _folders.RenameDisplayAsync(_renameTarget.Id, RenameText);
            _renameTarget.DisplayName = string.IsNullOrWhiteSpace(RenameText)
                ? new DirectoryInfo(_renameTarget.RealPath).Name
                : RenameText.Trim();
            OnNotice($"显示名已改成「{_renameTarget.DisplayName}」，磁盘上的文件夹名不变", ToastKind.Success);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "重命名失败");
            OnNotice($"重命名失败：{ex.Message}");
        }
        finally
        {
            IsRenameOpen = false;
            _renameTarget = null;
        }
    }

    /// <summary>取消重命名。</summary>
    [RelayCommand]
    public void CancelRename()
    {
        IsRenameOpen = false;
        _renameTarget = null;
    }

    /// <summary>
    /// 右键：移除引用（磁盘目录不动）。选中多张时先问一句 ——
    /// 一次点掉十几条引用不该是无声无息发生的。
    /// </summary>
    [RelayCommand]
    public async Task RemoveContextCardAsync()
    {
        var targets = CurrentTargets();
        if (targets.Count == 0)
        {
            return;
        }

        if (targets.Count > 1)
        {
            BatchDeleteRequested?.Invoke(this, targets.Count);
            return;
        }

        await RemoveAsync(targets);
    }

    /// <summary>确认后（或键盘 Delete 之后）移除当前选中的那些引用。</summary>
    public Task RemoveSelectedAsync() => RemoveAsync(CurrentTargets());

    /// <summary>键盘 Delete：删掉选中的引用；只选一张就直接删，多张先问。</summary>
    [RelayCommand]
    public Task DeleteSelectionAsync()
    {
        var targets = CurrentTargets();

        switch (targets.Count)
        {
            case 0:
                OnNotice("先选一张卡片（单击即可，Ctrl 加选、Shift 连选）。", ToastKind.Info);
                return Task.CompletedTask;
            case 1:
                return RemoveAsync(targets);
            default:
                BatchDeleteRequested?.Invoke(this, targets.Count);
                return Task.CompletedTask;
        }
    }

    /// <summary>上一次移除那几条引用的原样快照，供「撤销」放回去（只保一次，且只在本次会话内）。</summary>
    private IReadOnlyList<FolderItem>? _removedSnapshot;

    private async Task RemoveAsync(IReadOnlyList<FolderCardViewModel> targets)
    {
        // 先抓快照：删完 _all 就没了，撤销要的是「原来那个 Id、原来那个位置」。
        _removedSnapshot = _all.Where(item => targets.Any(card => card.Id == item.Id)).ToList();

        foreach (var card in targets)
        {
            if (!await GuardAsync("移除失败", () => _folders.RemoveAsync(card.Id)))
            {
                return;
            }
        }

        // 桌面上的文件夹被移除时记一笔：刷新会自动收桌面文件夹，不能把用户刚移除的又加回来。
        var ignored = new HashSet<string>(
            _config.Current.IgnoredDesktopFolders.Select(NormalizeFolderPath),
            StringComparer.OrdinalIgnoreCase);
        var addedIgnores = false;
        foreach (var card in targets.Where(card => IsOnDesktop(card.RealPath)))
        {
            if (ignored.Add(NormalizeFolderPath(card.RealPath)))
            {
                _config.Current.IgnoredDesktopFolders.Add(card.RealPath);
                addedIgnores = true;
            }
        }

        if (addedIgnores)
        {
            try
            {
                await _config.SaveAsync();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "记录桌面忽略列表失败");
            }
        }

        ClearSelection();
        InvalidateFootprints();
        RebuildSource();
        RebuildTabs();
        ApplyFilter();
        _contextCard = null;

        OnNotice(
            targets.Count == 1
                ? $"已移除「{targets[0].DisplayName}」，磁盘上的目录没有改动"
                : $"已移除 {targets.Count} 条引用，磁盘上的目录一个都没动",
            ToastKind.Success,
            "撤销",
            () => _ = RestoreRemovedAsync());
    }

    /// <summary>
    /// 撤销刚才那批移除：把快照按原 Id、原顺序放回配置。
    /// 一次点掉十几条引用本来是「看着删掉了、想回来要一个个重加」的操作，这条把它变回可逆。
    /// </summary>
    private async Task RestoreRemovedAsync()
    {
        var snapshot = _removedSnapshot;

        if (snapshot is null || snapshot.Count == 0)
        {
            return;
        }

        _removedSnapshot = null;

        await _folders.RestoreAsync(snapshot);

        await RebuildViewsAsync();

        OnNotice($"已撤销：{snapshot.Count} 条引用回到了原来的位置", ToastKind.Success);
    }

    /// <summary>
    /// 改动没写进磁盘时的统一收场。配置服务在写失败时已经把内存退回磁盘上那份
    /// （云盘占用、磁盘满、文件被别的程序锁住都会这样），这里重载列表并把话说清楚：
    /// 「看着删掉了、重启又回来」比直接报错更难理解。
    /// </summary>
    private async Task<bool> GuardAsync(string failurePrefix, Func<Task> action)
    {
        try
        {
            await action();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Prefix}", failurePrefix);
            OnNotice($"{failurePrefix}：{ex.Message}，已退回改动前的样子");
            await LoadAsync();
            return false;
        }
    }

    /// <summary>浏览列表里被选中的那些行（按路径记，重画之后还能认得回来）。</summary>
    private readonly HashSet<string> _rowSelection = new(StringComparer.OrdinalIgnoreCase);

    private string _rowAnchorPath = string.Empty;

    private readonly HashSet<string> _selection = new(StringComparer.OrdinalIgnoreCase);
    private string? _selectionAnchorId;
    private string _baseStatus = string.Empty;

    /// <summary>请窗口确认「移除这 N 条引用」。一次点掉十几条不该是无声的。</summary>
    public event EventHandler<int>? BatchDeleteRequested;

    /// <summary>当前选中几张卡片。</summary>
    public int SelectedCount => _selection.Count;

    /// <summary>
    /// 单击卡片：普通单击是单选 + 开预览，Ctrl 加选/去选，Shift 从上次的位置连选。
    /// 把八个文件夹归进一个组要右键八次，是这套面板最劝退的地方。
    /// </summary>
    public void HandleCardClick(FolderCardViewModel card, bool ctrl, bool shift)
    {
        SetFocus(card);
        if (shift && _selectionAnchorId is not null)
        {
            var ids = Cards.Select(entry => entry.Id).ToList();
            var from = ids.IndexOf(_selectionAnchorId);
            var to = ids.IndexOf(card.Id);

            if (from >= 0 && to >= 0)
            {
                if (!ctrl)
                {
                    _selection.Clear();
                }

                for (var index = Math.Min(from, to); index <= Math.Max(from, to); index++)
                {
                    _selection.Add(ids[index]);
                }

                SyncSelection();
                return;
            }
        }

        if (ctrl)
        {
            if (!_selection.Remove(card.Id))
            {
                _selection.Add(card.Id);
            }

            _selectionAnchorId = card.Id;
            SyncSelection();
            return;
        }

        // 单击就是「选中这张卡片」：无条件收成单选，与资源管理器一致。
        // 不在单击时直接进入浏览态，双击或按回车才进入。
        _selection.Clear();
        _selection.Add(card.Id);
        _selectionAnchorId = card.Id;

        SyncSelection();
    }

    /// <summary>单击桌面分类或搜索结果里的文件：选中并可在右侧预览内容（双击才打开）。</summary>
    public void SelectDesktopFile(DesktopFileItemViewModel file, bool preview)
    {
        foreach (var entry in DesktopFiles)
        {
            entry.IsSelected = ReferenceEquals(entry, file);
        }

        foreach (var hit in SearchHits.OfType<DesktopFileItemViewModel>())
        {
            hit.IsSelected = ReferenceEquals(hit, file);
        }

        SetFocus(file);
        if (preview)
        {
            PreviewFile(file.Path);
        }
    }

    /// <summary>单击「★ 收藏」卡片：选中高亮；如果是文件则顺便在右侧看内容，目录等双击再进。</summary>
    public void SelectFavorite(FavoriteCardViewModel card, bool previewIfFile)
    {
        foreach (var entry in FavoriteCards)
        {
            entry.IsSelected = ReferenceEquals(entry, card);
        }

        SetFocus(card);
        if (previewIfFile && !Directory.Exists(card.FullPath) && File.Exists(card.FullPath))
        {
            PreviewFile(card.FullPath);
        }
    }

    /// <summary>单击「此电脑」里的位置卡片：选中高亮，双击或按回车再进入。</summary>
    public void SelectPlace(PlaceEntry place)
    {
        foreach (var entry in Places)
        {
            entry.IsSelected = ReferenceEquals(entry, place);
        }

        SetFocus(place);
    }

    /// <summary>Ctrl+A：选中当前视图里能看见的全部卡片。</summary>
    [RelayCommand]
    public void SelectAllCards()
    {
        _selection.Clear();
        foreach (var card in Cards)
        {
            _selection.Add(card.Id);
        }

        _selectionAnchorId = Cards.LastOrDefault()?.Id;
        SyncSelection();
    }

    /// <summary>
    /// 接下来右键会作用在几条上（自检与单测用它确认「批量」真的是批量）。
    /// </summary>
    public int BatchTargetCount => CurrentTargets().Count;

    /// <summary>右键那一下会作用到的真实路径（自检用它确认「批量」没漏条）。</summary>
    public IReadOnlyList<string> BatchTargetPaths() => [.. CurrentTargets().Select(card => card.RealPath)];

    /// <summary>清掉选中状态（Esc、批量操作之后）。</summary>
    public void ClearSelection()
    {
        _selection.Clear();
        _selectionAnchorId = null;
        SyncSelection();
    }

    private void SyncSelection()
    {
        foreach (var card in Cards)
        {
            card.IsSelected = _selection.Contains(card.Id);
        }

        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(ShowBatchActionBar));
        OnPropertyChanged(nameof(BatchSelectionLabel));
        SetStatus(_baseStatus);
    }

    /// <summary>状态栏文字。选中卡片时追加一句，让「接下来右键会作用在几个上」一目了然。</summary>
    private void SetStatus(string text)
    {
        _baseStatus = text;
        StatusText = _selection.Count > 0
            ? $"{text} · 已选 {_selection.Count} 张，右键可批量处理"
            : _rowSelection.Count > 1
                ? $"{text} · 已选 {_rowSelection.Count} 项，可一次拖出或右键批量处理"
                // 单选也要说一声：不然单击之后界面上只有一圈高亮，人不知道「现在能按 Ctrl+C 了」。
                : _rowSelection.Count == 1
                    ? $"{text} · 已选 1 项 · Ctrl+C 复制，右键更多操作"
                    : text;
    }

    /// <summary>
    /// 操作对象。三种进来路都要能落到正确的卡片上：
    /// 多选后右键其中一张（整批）、多选后走键盘（整批）、只选中一张或只右键一张（那一张）。
    /// </summary>
    /// <summary>
    /// 拖到 DeskMate 外面（微信、浏览器上传区、资源管理器）时要带走的路径：
    /// 选中了多张就一次拖多个，否则只拖按住的那一张。
    /// </summary>
    /// <summary>拖到分组 Tab 上要一起带走的那批卡片 id：多选后拖其中一张 = 整批一起归组。</summary>
    public string[] DragIdsFor(FolderCardViewModel card)
        => _selection.Count > 1 && _selection.Contains(card.Id)
            ? Cards.Where(entry => _selection.Contains(entry.Id)).Select(entry => entry.Id).ToArray()
            : [card.Id];

    public IReadOnlyList<string> DragPathsFor(FolderCardViewModel card)
        => _selection.Count > 1 && _selection.Contains(card.Id)
            ? Cards.Where(entry => _selection.Contains(entry.Id)).Select(entry => entry.RealPath).ToArray()
            : [card.RealPath];

    private IReadOnlyList<FolderCardViewModel> CurrentTargets()
    {
        if (_selection.Count > 1)
        {
            return Cards.Where(card => _selection.Contains(card.Id)).ToList();
        }

        if (_contextCard is not null)
        {
            return [_contextCard];
        }

        var only = Cards.FirstOrDefault(card => _selection.Contains(card.Id));
        return only is null ? [] : [only];
    }

    /// <summary>右键：设置颜色标签；传 null 清除。选中多张时一起改。</summary>
    [RelayCommand]
    public async Task ApplyColorAsync(string? color)
    {
        var targets = CurrentTargets();

        foreach (var card in targets)
        {
            if (!await GuardAsync("设置颜色失败", () => _folders.UpdateColorAsync(card.Id, color)))
            {
                return;
            }

            card.Color = color;
        }

        if (targets.Count > 1)
        {
            OnNotice(
                color is null
                    ? $"已清除 {targets.Count} 张卡片的颜色标签"
                    : $"已给 {targets.Count} 张卡片加上颜色标签",
                ToastKind.Success);
        }
    }

    /// <summary>右键：换分组。TabId 为 "none" 表示未分组。选中多张时一起挪。</summary>
    [RelayCommand]
    public async Task ApplyGroupAsync(GroupTab? tab)
    {
        var targets = CurrentTargets();
        if (targets.Count == 0 || tab is null)
        {
            return;
        }

        var groupId = tab.Id is AllTabId or UngroupedTabId ? null : tab.Id;

        foreach (var card in targets)
        {
            if (!await GuardAsync("换分组失败", () => _folders.UpdateGroupAsync(card.Id, groupId)))
            {
                return;
            }

            card.GroupId = groupId;
        }

        RebuildTabs();
        ApplyFilter();

        if (targets.Count > 1)
        {
            OnNotice($"已把 {targets.Count} 个文件夹归到「{tab.Name}」", ToastKind.Success);
        }
    }

    /// <summary>
    /// 拖到分组 Tab 上 = 把拖着的这批卡片归进那个组。
    /// 「全部 / ★收藏 / 桌面分类」不是组，落上去只会让人以为归成功了其实没有，所以挡下来并说明原因。
    /// </summary>
    public async Task MoveToGroupAsync(string tabId, IReadOnlyList<string> cardIds)
    {
        if (cardIds.Count == 0)
        {
            return;
        }

        var isBuiltInView = tabId is AllTabId or FavoritesTabId || DesktopFileRules.IsCategoryTab(tabId);

        if (isBuiltInView)
        {
            OnNotice("「全部」「★ 收藏」和桌面分类不是一个组，卡片不能拖进去。要归组请拖到某个分组上，或拖到「未分组」移出。", ToastKind.Info);
            return;
        }

        var groupId = tabId == UngroupedTabId ? null : tabId;
        var targets = Cards.Where(card => cardIds.Contains(card.Id)).ToList();

        if (targets.Count == 0)
        {
            return;
        }

        foreach (var card in targets)
        {
            if (!await GuardAsync("归组失败", () => _folders.UpdateGroupAsync(card.Id, groupId)))
            {
                return;
            }

            card.GroupId = groupId;
        }

        RebuildTabs();
        ApplyFilter();

        // 落完就切到目标 Tab：所见即所得。留在原来那一组的话，卡片刚从屏幕上消失，
        // 用户读成「拖没了」而不是「拖进去了」。
        SelectedTabId = tabId;

        var name = _folders.GetGroups().FirstOrDefault(group => group.Id == groupId)?.Name;
        OnNotice(
            groupId is null
                ? $"已把 {targets.Count} 个文件夹移出分组（磁盘上的位置没变）"
                : $"已把 {targets.Count} 个文件夹归到「{name}」（磁盘上的位置没变）",
            ToastKind.Success);
    }

    /// <summary>拖拽悬停时把落点那枚 Tab 亮起来；传 null 表示全部熄掉。</summary>
    public void HighlightDropTab(string? tabId)
    {
        foreach (var tab in Tabs)
        {
            tab.IsDropTarget = tab.Id == tabId;
        }
    }

    /// <summary>新建分组。</summary>
    [RelayCommand]
    public void BeginCreateGroup()
    {
        NewGroupName = string.Empty;
        IsNewGroupOpen = true;
    }

    /// <summary>取消新建分组。</summary>
    [RelayCommand]
    public void CancelCreateGroup() => IsNewGroupOpen = false;

    /// <summary>确认新建分组：名字去首尾空格后写进配置，并把视图切到新分组上。</summary>
    [RelayCommand(CanExecute = nameof(CanCommitGroup))]
    public async Task CommitGroupAsync()
    {
        var name = GroupNameRules.Normalize(NewGroupName);
        var error = GroupNameRules.Validate(name, TakenGroupNames());
        if (error is not null)
        {
            OnNotice(error);
            return;
        }

        var group = await _folders.AddGroupAsync(name);
        RebuildTabs();
        ApplyFilter();
        SelectedTabId = group.Id;
        OnNotice($"已新建分组「{group.Name}」", ToastKind.Success);

        IsNewGroupOpen = false;
        NewGroupName = string.Empty;
    }

    private bool CanCommitGroup()
        => GroupNameRules.Validate(GroupNameRules.Normalize(NewGroupName), TakenGroupNames()) is null;

    // 「全部」「未分组」是内置视图，允许重名就会出现两个一模一样的 Tab，所以一并算占用。
    private IEnumerable<string> TakenGroupNames(string? excluding = null)
        => ReservedViewNames.Concat(_folders.GetGroups()
            .Where(group => group.Id != excluding)
            .Select(group => group.Name));

    private static readonly string[] ReservedViewNames = ["全部", "未分组", "★ 收藏"];

    /// <summary>右键 Tab 或点「重命名当前分组」：把浮层打开并填上现名。</summary>
    [RelayCommand]
    public void BeginRenameGroup(GroupTabViewModel? tab)
    {
        var target = tab?.Id ?? SelectedTabId;

        if (tab is null && SelectedTabId.Length > 0)
        {
            target = SelectedTabId;
        }

        if (target is AllTabId or UngroupedTabId or FavoritesTabId || DesktopFileRules.IsCategoryTab(target))
        {
            OnNotice("「全部」「★ 收藏」「未分组」和桌面分类都是内置视图，不能改名。", ToastKind.Info);
            return;
        }

        var group = _folders.GetGroups().FirstOrDefault(item => item.Id == target);
        if (group is null)
        {
            OnNotice("这个分组已经不在了。", ToastKind.Info);
            return;
        }

        _renameGroupTargetId = group.Id;
        RenameGroupText = group.Name;
        IsRenameGroupOpen = true;
    }

    /// <summary>取消改名。</summary>
    [RelayCommand]
    public void CancelRenameGroup()
    {
        IsRenameGroupOpen = false;
        _renameGroupTargetId = string.Empty;
    }

    /// <summary>提交分组改名。组内卡片记的是分组 Id，所以不需要动任何文件夹。</summary>
    [RelayCommand(CanExecute = nameof(CanCommitGroupRename))]
    public async Task CommitGroupRenameAsync()
    {
        var name = GroupNameRules.Normalize(RenameGroupText);
        var error = GroupNameRules.Validate(name, TakenGroupNames(excluding: _renameGroupTargetId));
        if (error is not null)
        {
            OnNotice(error);
            return;
        }

        try
        {
            await _folders.RenameGroupAsync(_renameGroupTargetId, name);
            RebuildTabs();
            OnNotice($"分组已改名为「{name}」，组里的文件夹一个都没动", ToastKind.Success);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "重命名分组失败");
            OnNotice($"重命名分组失败：{ex.Message}");
        }
        finally
        {
            IsRenameGroupOpen = false;
            _renameGroupTargetId = string.Empty;
        }
    }

    private bool CanCommitGroupRename()
        => GroupNameRules.Validate(
            GroupNameRules.Normalize(RenameGroupText),
            TakenGroupNames(excluding: _renameGroupTargetId)) is null;

    /// <summary>
    /// 请求删除分组。视图模型只负责判断能不能删、报出会影响到几个文件夹，
    /// 「要不要删」由窗口弹窗问用户。
    /// </summary>
    [RelayCommand]
    public void RequestDeleteGroup(GroupTabViewModel? tab)
    {
        var target = tab?.Id ?? SelectedTabId;

        if (target is AllTabId or UngroupedTabId or FavoritesTabId)
        {
            OnNotice("「全部」「★ 收藏」「未分组」是内置视图，不能删除。", ToastKind.Info);
            return;
        }

        // 桌面分类也是内置视图，而且它压根不是分组，走到 RemoveGroupAsync 只会白跑一趟。
        if (DesktopFileRules.IsCategoryTab(target))
        {
            OnNotice("桌面文件分类是内置视图，不能删除。", ToastKind.Info);
            return;
        }

        var group = _folders.GetGroups().FirstOrDefault(item => item.Id == target);
        if (group is null)
        {
            OnNotice("这个分组已经不在了。", ToastKind.Info);
            return;
        }

        GroupDeleteConfirmRequested?.Invoke(
            this,
            new GroupDeleteRequest(group.Id, group.Name, _all.Count(item => item.GroupId == group.Id)));
    }

    /// <summary>用户确认之后真正删除，并把这一步记成可撤销。</summary>
    public async Task DeleteGroupAsync(string groupId)
    {
        var group = _folders.GetGroups().FirstOrDefault(item => item.Id == groupId);
        if (group is null)
        {
            return;
        }

        var members = _all.Where(item => item.GroupId == groupId).Select(item => item.Id).ToList();

        if (!await GuardAsync("删除分组失败", () => _folders.RemoveGroupAsync(groupId)))
        {
            return;
        }

        if (SelectedTabId == groupId)
        {
            SelectedTabId = AllTabId;
        }

        RebuildSource();
        RebuildTabs();
        ApplyFilter();

        _deletedGroup = (group.Name, members);
        OnNotice(
            $"已删除分组「{group.Name}」，组内 {members.Count} 个文件夹退到未分组（文件夹本身没动）",
            ToastKind.Success,
            "撤销",
            RestoreDeletedGroup);
    }

    private async void RestoreDeletedGroup()
    {
        var snapshot = _deletedGroup;
        if (snapshot is null)
        {
            return;
        }

        _deletedGroup = null;
        var (name, members) = snapshot.Value;

        var group = await _folders.AddGroupAsync(name);
        foreach (var id in members)
        {
            await _folders.UpdateGroupAsync(id, group.Id);
        }

        RebuildSource();
        RebuildTabs();
        ApplyFilter();
        SelectedTabId = group.Id;

        OnNotice($"已撤销：分组「{group.Name}」和它的 {members.Count} 个文件夹都回来了", ToastKind.Success);
    }

    /// <summary>拖拽排序后回写顺序。</summary>
    public async Task ReorderAsync(IReadOnlyList<string> orderedIds)
    {
        if (!await GuardAsync("保存顺序失败", () => _folders.ReorderAsync(orderedIds)))
        {
            return;
        }

        RebuildSource();
        ApplyFilter();
    }

    /// <summary>右键菜单弹出时记住是哪张卡片。</summary>
    public void SetContextCard(FolderCardViewModel card) => _contextCard = card;

    private void RebuildSource()
    {
        _all.Clear();
        _all.AddRange(_folders.GetAll());
    }

    private void RebuildTabs()
    {
        var groups = _folders.GetGroups();
        var counts = CountDesktopFiles();

        // 「全部」「★ 收藏」固定显示（0 项也在）：Tab 忽多忽少会让同一位置的点击落空，
        // 星星是新功能，标签少了会让人找不到刚收藏的东西去哪了。
        var wanted = new List<(string Id, string Name)>
        {
            (AllTabId, $"全部 {_all.Count}"),
            (FavoritesTabId, $"★ 收藏 {_folders.GetFavorites().Count}"),
            (ThisPcTabId, "此电脑"),
        };

        // 常用类型紧跟「全部」：桌面上散落的图片/文档/压缩包是最想一眼找到的，
        // 且 0 个文件也照样显示。
        foreach (var category in DesktopFileRules.OrderedCategories)
        {
            counts.TryGetValue(category, out var taken);
            wanted.Add((
                DesktopFileRules.TabId(category),
                $"{DesktopFileRules.DisplayName(category)} {taken}"));
        }

        // 分组也带数量，和桌面分类同一套写法：一眼能看出哪个组还是空的。
        wanted.Add((UngroupedTabId, $"未分组 {_all.Count(item => item.GroupId is null)}"));
        foreach (var group in groups)
        {
            wanted.Add((group.Id, $"{group.Name} {_all.Count(item => item.GroupId == group.Id)}"));
        }

        // Tab 换名字不换取对象：整排 Clear/Add 会连容器一起重建，
        // 而打开面板的那一拍正缺这几十毫秒（动画会被整段吞掉）。
        if (Tabs.Count != wanted.Count || !Tabs.Zip(wanted).All(pair => pair.First.Id == pair.Second.Id))
        {
            Tabs.Clear();
            foreach (var tab in wanted)
            {
                Tabs.Add(new GroupTabViewModel(this, tab.Id, tab.Name));
            }
        }
        else
        {
            foreach (var (tab, next) in Tabs.Zip(wanted))
            {
                tab.Name = next.Name;
            }
        }

        SyncTabSelection();

        GroupMenu.Clear();
        GroupMenu.Add(new GroupTab(UngroupedTabId, "未分组"));
        foreach (var group in groups)
        {
            GroupMenu.Add(new GroupTab(group.Id, group.Name));
        }

        if (!IsDesktopView && !IsSearchView && !IsThisPcView)
        {
            SetStatus($"{Tabs.Count} 个视图 · {_all.Count} 个文件夹");
        }
    }

    private Dictionary<DesktopFileCategory, int> CountDesktopFiles()
        => _desktopFiles.Files.GroupBy(file => file.Category).ToDictionary(group => group.Key, group => group.Count());

    private void SyncTabSelection()
    {
        foreach (var tab in Tabs)
        {
            tab.IsSelected = tab.Id == SelectedTabId;
        }
    }

    private void ApplyFilter()
    {
        var key = Keyword.Trim();

        // 搜索优先于当前 Tab：输入了词就是要找东西，不该先问「你现在停在哪个视图上」。
        if (IsSearchView)
        {
            ApplySearch(key);
            return;
        }

        if (DesktopFileRules.IsCategoryTab(SelectedTabId))
        {
            ApplyDesktopFilter(key);
            return;
        }

        if (SelectedTabId == FavoritesTabId)
        {
            ApplyFavoritesFilter(key);
            return;
        }

        if (SelectedTabId == ThisPcTabId)
        {
            ApplyThisPc();
            return;
        }

        DesktopFiles.Clear();
        IsDesktopEmpty = false;
        FavoriteCards.Clear();
        IsFavoritesEmpty = false;
        SearchHits.Clear();
        IsSearchEmpty = false;

        IEnumerable<FolderItem> query = SelectedTabId switch
        {
            AllTabId => _all,
            UngroupedTabId => _all.Where(item => item.GroupId is null),
            _ => _all.Where(item => item.GroupId == SelectedTabId),
        };

        if (key.Length > 0)
        {
            query = query.Where(item => Matches(item, key));
        }

        var wanted = query.ToList();

        if (SameCardsOnScreen(wanted))
        {
            // 成员与顺序一个没变：只把容易变的字段写回原来那批卡片，容器一个都不重建。
            // Clear/Add 会让 WPF 把整片卡片重新生成一遍，实测在打开面板的头 340ms 里吃掉 135ms，
            // 淡入动画被整段吞掉 —— 用户读成「打开很僵、卡卡的」。
            foreach (var (card, item) in Cards.Zip(wanted))
            {
                card.DisplayName = item.DisplayName;
                card.GroupId = item.GroupId;
                card.Color = item.Color;
                card.IsValid = item.Valid;
                card.IsFavorite = _folders.IsFavorite(item.RealPath);
            }
        }
        else
        {
            Cards.Clear();
            foreach (var item in wanted)
            {
                Cards.Add(CreateCard(item));
            }
        }

        // 搜完清空时状态栏不能留着「搜索「xxx」：N 个文件夹 · M 个文件」那句 —— 它说的已经不是屏幕上这些了。
        SetStatus($"当前视图 {Cards.Count} 个文件夹");
        RestoreFocusByPath();
        WarmMissingTimes();
    }

    /// <summary>屏幕上这一批卡片和要显示的完全同一批（Id 与顺序都没变）。</summary>
    private bool SameCardsOnScreen(IReadOnlyList<FolderItem> wanted)
        => Cards.Count == wanted.Count
           && Cards.Zip(wanted).All(pair => pair.First.Id == pair.Second.Id);

    /// <summary>
    /// 这一类条目在 Windows 里的默认图标（目录=文件夹，文件=关联类型的图标）。
    /// 行与卡片都问这一处：图标服务按类型缓存，一屏同类型文件只问一次 Shell。
    /// </summary>
    public Task<BitmapSource?> TypeIconAsync(string path, bool isDirectory, int size)
        => _icons.GetTypeIconAsync(path, isDirectory, size);

    /// <summary>桌面文件卡片：建出来就带上收藏状态，星星不能先画成空心再等异步回填。</summary>
    private DesktopFileItemViewModel CreateFileCard(DesktopFile file)
    {
        var card = new DesktopFileItemViewModel(this, file)
        {
            IsFavorite = _folders.IsFavorite(file.Path),
        };

        _ = card.LoadIconAsync(CardIconSize);
        return card;
    }

    private FolderCardViewModel CreateCard(FolderItem item)
    {
        var card = new FolderCardViewModel(this, item.Id, item.DisplayName, item.RealPath, item.GroupId, item.Color, item.Valid);

        // 星星的初值必须一次到位：先画成空心再等异步回填，用户会以为刚收藏的东西没生效。
        card.IsFavorite = _folders.IsFavorite(item.RealPath);

        // 问过的目录立即回填：桌面监听一刷新就重建全部卡片，不回填的话已经有日期的卡片
        // 会集体退回空白，看着像工具没在动。
        if (_modified.TryGetValue(item.RealPath, out var when))
        {
            ApplyModified(card, when);
        }

        if (_footprints.TryGetValue(item.RealPath, out var footprint))
        {
            ApplyFootprint(card, footprint);
        }

        _ = card.LoadIconAsync(CardIconSize);
        return card;
    }

    /// <summary>搜索结果里桌面文件最多显示这么多条，超了就说明并指向全局搜索。</summary>
    private const int SearchFileCap = 60;

    /// <summary>一条都没搜到（空面板要有句话）。</summary>
    [ObservableProperty]
    private bool _isSearchEmpty;

    /// <summary>
    /// 面板内搜索：受管文件夹 + 桌面文件一起找。以前这里只筛当前 Tab 的文件夹，
    /// 于是「我记得桌面上有个 xxx.pdf」在面板里搜不出来，像工具坏了。
    /// </summary>
    private void ApplySearch(string key)
    {
        Cards.Clear();
        DesktopFiles.Clear();
        FavoriteCards.Clear();
        IsDesktopEmpty = false;
        IsFavoritesEmpty = false;
        SearchHits.Clear();

        var folders = _all.Where(item => Matches(item, key)).ToList();
        var files = _desktopFiles.Files
            .Where(file => PinyinMatcher.Score(file.Name, key, file.Path) > PinyinMatcher.NoMatch)
            .ToList();

        foreach (var item in folders)
        {
            SearchHits.Add(CreateCard(item));
        }

        foreach (var file in files.Take(SearchFileCap))
        {
            SearchHits.Add(CreateFileCard(file));
        }

        IsSearchEmpty = SearchHits.Count == 0;

        var summary = $"搜索「{key}」：{folders.Count} 个文件夹 · {files.Count} 个桌面文件";
        if (files.Count > SearchFileCap)
        {
            summary += $"（文件太多，只显示前 {SearchFileCap} 个）";
        }

        SetStatus(IsSearchEmpty ? $"{summary} · 没找到" : summary);
        RestoreFocusByPath();
        WarmMissingTimes();
    }

    /// <summary>当前分类里一个文件都没有（空面板要有句话，不然看着像坏了）。</summary>
    [ObservableProperty]
    private bool _isDesktopEmpty;

    /// <summary>
    /// 桌面分类视图：条目是从桌面现场读出来的虚拟分类，与文件夹引用（config.json 里的路径）互斥显示，
    /// 所以这边填充时要把卡片列表清空，反过来也一样。
    /// </summary>
    private void ApplyDesktopFilter(string key)
    {
        var category = DesktopFileRules.CategoryOfTab(SelectedTabId);
        var files = _desktopFiles.Files;

        Cards.Clear();
        DesktopFiles.Clear();
        FavoriteCards.Clear();
        SearchHits.Clear();
        IsSearchEmpty = false;
        IsFavoritesEmpty = false;

        if (category is null)
        {
            IsDesktopEmpty = true;
            return;
        }

        foreach (var file in files)
        {
            if (file.Category != category
                || (key.Length > 0 && PinyinMatcher.Score(file.Name, key, file.Path) <= PinyinMatcher.NoMatch))
            {
                continue;
            }

            DesktopFiles.Add(CreateFileCard(file));
        }

        SetStatus($"{DesktopFileRules.DisplayName(category.Value)} {DesktopFiles.Count} 个 · 桌面共 {files.Count} 个文件");
        IsDesktopEmpty = DesktopFiles.Count == 0;
        RestoreFocusByPath();
    }

    /// <summary>
    /// 「此电脑」视图：列本机磁盘 + 桌面/下载/文档这些系统文件夹，点一个就进浏览态。
    /// 有了这一页，面板不再只管桌面与几个受管目录 —— 任何一块盘都能从这里走进去。
    /// </summary>
    private void ApplyThisPc()
    {
        Cards.Clear();
        DesktopFiles.Clear();
        FavoriteCards.Clear();
        SearchHits.Clear();
        IsDesktopEmpty = false;
        IsFavoritesEmpty = false;
        IsSearchEmpty = false;

        RefreshPlaces();
        SetStatus($"{Places.Count} 个位置 · 点一个就走进去");
        ApplyFocus(null);
    }

    /// <summary>重读磁盘与系统文件夹列表（工具栏刷新、窗口回到前台时也会调）。</summary>
    public void RefreshPlaces()
    {
        Places.Clear();

        AddPlace("桌面", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        AddPlace("下载", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
        AddPlace("文档", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        AddPlace("图片", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        AddPlace("音乐", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
        AddPlace("视频", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                var letter = drive.Name.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!drive.IsReady)
                {
                    Places.Add(new PlaceEntry(letter, drive.Name, "未就绪 · 接好后按 F5 刷新", "\uEDA2"));
                    continue;
                }

                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                    ? DriveKind(drive.DriveType)
                    : drive.VolumeLabel;
                var detail = $"{DriveKind(drive.DriveType)} · {FileText.Size(drive.AvailableFreeSpace)} 可用，共 {FileText.Size(drive.TotalSize)}";
                Places.Add(new PlaceEntry($"{label} ({letter})", drive.Name, detail, "\uEDA2"));
            }
            catch (Exception ex)
            {
                // 光驱空着、网络盘掉线都会在这里抛：跳过这一块，别的盘照常列。
                _logger.LogDebug(ex, "读取磁盘信息失败 {Drive}", drive.Name);
            }
        }
    }

    /// <summary>「此电脑」里双击或回车打开一个位置：进入浏览态。</summary>
    public void OpenPlace(PlaceEntry? place)
    {
        if (place is null)
        {
            return;
        }

        if (!Directory.Exists(place.Path))
        {
            OnNotice($"这个位置现在打不开：{place.Path}", ToastKind.Info);
            return;
        }

        SetFocus(place);
        RaiseNavigating(IsPreviewOpen ? BrowseNavigationDirection.Forward : BrowseNavigationDirection.EnterBrowse);
        _previewBack.Clear();
        _previewCard = null;
        ShowPreview(place.Path);
    }

    private void AddPlace(string name, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return;
        }

        Places.Add(new PlaceEntry(name, path, path, "\uE8B7"));
    }

    private static string DriveKind(DriveType type) => type switch
    {
        DriveType.Fixed => "本地磁盘",
        DriveType.Removable => "可移动磁盘",
        DriveType.Network => "网络驱动器",
        DriveType.CDRom => "光盘",
        _ => "磁盘",
    };

    // 面板、启动台、全局搜索用同一套匹配规则：在启动台能打「jsq」找到计算器，换个窗口就打不开，
    // 用户只会认为这个搜索坏了。
    private static bool Matches(FolderItem item, string key)
        => PinyinMatcher.Score(item.DisplayName, key, item.RealPath) > PinyinMatcher.NoMatch;

    /// <summary>
    /// 启动后的空闲预热：把卡片列表与 Tab 铺出来，让第一次真正打开时只剩校验与读时间。
    /// 首开那次「建 40 张卡片 + 铺容器」实测 200ms 上下，正好压在开场动画中间 —— 动画会被整段吞掉。
    /// 读目录时间不在这里做：那是磁盘活，留到人真的打开面板时再开始。
    /// </summary>
    public void PreWarm()
    {
        _holdTimes = true;
        try
        {
            RebuildSource();
            RebuildTabs();
            ApplyFilter();
        }
        finally
        {
            _holdTimes = false;
        }
    }

    private bool _holdTimes;

    /// <summary>
    /// 这一轮重画里还有没读过日期的卡片就补一轮。
    /// 走 <see cref="LoadModifiedTimesAsync"/> 那条串行队列（一次一张），不并发扫盘 —— 桌面监听每隔几秒
    /// 就会重画一次，并发版等于把盘反复碾过去。
    /// </summary>
    private void WarmMissingTimes()
    {
        if (_holdTimes)
        {
            return;
        }

        if (NeedsTime(Cards) || NeedsTime(SearchHits.OfType<FolderCardViewModel>()))
        {
            _ = LoadModifiedTimesAsync();
        }

        static bool NeedsTime(IEnumerable<FolderCardViewModel> cards)
            => cards.Any(card => card.IsValid && card.ModifiedText.Length == 0);
    }

    private async Task LoadModifiedTimesAsync()
    {
        _timeCts?.Cancel();
        _timeCts?.Dispose();

        var cts = new CancellationTokenSource();
        _timeCts = cts;

        // 搜索视图下卡片混在 SearchHits 里，日期一样要补。
        foreach (var card in Cards.Concat(SearchHits.OfType<FolderCardViewModel>()).ToList())
        {
            if (cts.IsCancellationRequested)
            {
                return;
            }

            await LoadModifiedForAsync(card);
        }
    }

    private async Task LoadModifiedForAsync(FolderCardViewModel card)
    {
        if (!card.IsValid)
        {
            return;
        }

        if (_modified.TryGetValue(card.RealPath, out var known))
        {
            ApplyModified(card, known);
            return;
        }

        try
        {
            TimeProbes++;

            // 一次 stat，不遍历树：卡片上不显示文件数之后，数一遍盘就没有任何观众了。
            var when = await _folders.LastModifiedAsync(card.RealPath);
            _modified[card.RealPath] = when;
            ApplyModified(card, when);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "读取目录时间失败 {Path}", card.RealPath);
        }
    }

    private static void ApplyModified(FolderCardViewModel card, DateTime when)
        => card.ModifiedText = when == DateTime.MinValue ? string.Empty : FileText.Modified(when);

    private static void ApplyFootprint(FolderCardViewModel card, FolderFootprint footprint)
    {
        // 称重带回来的顺手信息：日期与总大小。文件数不再往卡片上写 —— 那一行已经撤了。
        if (footprint.HasModified)
        {
            card.ModifiedText = FileText.Modified(footprint.Modified);
        }

        if (footprint.SizeMeasured)
        {
            card.SizeText = FileText.Size(footprint.SizeBytes);
        }
    }

    /// <summary>
    /// 右键「计算总大小」：整棵树称重。默认不算是因为它要对每个文件 stat 一次，
    /// 首屏十几张卡并发扫盘就是「面板一打开就卡」；用户问了才算，算完记住。
    /// </summary>
    public async Task MeasureSizeAsync(string path, FolderCardViewModel card)
    {
        card.IsSizeLoading = true;

        try
        {
            var footprint = await MeasureAsync(path);
            card.SizeText = footprint.SizeMeasured
                ? FileText.Size(footprint.SizeBytes)
                : $"超过 {FileText.Size(FolderFootprint.SizeCap)}，没数完";
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "计算总大小失败 {Path}", path);
            card.SizeText = "读不到";
        }
        finally
        {
            card.IsSizeLoading = false;
        }
    }

    /// <summary>收藏页的「计算总大小」：同一份缓存，结果写进那一行副标题。</summary>
    public async Task MeasureSizeAsync(string path, FavoriteCardViewModel card)
    {
        var previous = card.MetaText;
        card.MetaText = "正在称重…";

        try
        {
            var footprint = await MeasureAsync(path);
            var weight = footprint.SizeMeasured ? FileText.Size(footprint.SizeBytes) : $"超过 {FileText.Size(FolderFootprint.SizeCap)}";
            var count = footprint.FileCount >= FolderFootprint.FileCountCap ? "10000+ 个文件" : $"{footprint.FileCount} 个文件";

            card.MetaText = $"{weight} · {count}";
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "计算总大小失败 {Path}", path);
            card.MetaText = previous.Length > 0 ? previous : "读不到";
        }
    }

    private async Task<FolderFootprint> MeasureAsync(string path)
    {
        if (_footprints.TryGetValue(path, out var cached) && cached.SizeMeasured)
        {
            return cached;
        }

        FootprintProbes++;
        var footprint = await _folders.MeasureAsync(path, wantSize: true);

        // 称过的结果并把旧的「只数过个数」那份换掉：下次同一目录直接命中。
        _footprints[path] = footprint;
        return footprint;
    }

    /// <summary>磁盘上的东西动了：足迹缓存整份作废（改哪一层数不清，宁可重算也别报旧数）。</summary>
    private void InvalidateFootprints()
    {
        _footprints.Clear();
        _modified.Clear();
    }

    // ==================== 收藏 ====================

    /// <summary>收藏页一条都没有（空面板要有句话）。</summary>
    [ObservableProperty]
    private bool _isFavoritesEmpty;

    private CancellationTokenSource? _favoriteCts;

    private void ApplyFavoritesFilter(string key)
    {
        Cards.Clear();
        DesktopFiles.Clear();
        IsDesktopEmpty = false;
        FavoriteCards.Clear();
        SearchHits.Clear();
        IsSearchEmpty = false;

        var paths = _folders.GetFavorites();

        if (key.Length > 0)
        {
            paths = paths
                .Where(path => PinyinMatcher.Score(LeafName(path), key, path) > PinyinMatcher.NoMatch)
                .ToList();
        }

        foreach (var path in paths)
        {
            var managed = _all.FirstOrDefault(item => SamePath(item.RealPath, path));
            FavoriteCards.Add(new FavoriteCardViewModel(this, path, managed?.DisplayName ?? LeafName(path), managed is not null));
        }

        IsFavoritesEmpty = FavoriteCards.Count == 0;
        SetStatus(IsFavoritesEmpty
            ? "还没有收藏 · 点文件夹卡片右下角的 ☆ 收进来"
            : $"收藏 {FavoriteCards.Count} 项");
        RestoreFocusByPath();

        _ = LoadFavoriteDetailsAsync();
    }

    private async Task LoadFavoriteDetailsAsync()
    {
        _favoriteCts?.Cancel();
        _favoriteCts?.Dispose();

        var cts = new CancellationTokenSource();
        _favoriteCts = cts;

        foreach (var card in FavoriteCards.ToList())
        {
            if (cts.IsCancellationRequested)
            {
                return;
            }

            try
            {
                // 收藏的路径可能在外接盘或网络盘上，Exists 和递归统计都不能压在 UI 线程。
                var detail = await Task.Run(() => Describe(card), cts.Token);

                if (cts.IsCancellationRequested)
                {
                    return;
                }

                (card.IsDirectory, card.IsValid, card.Badge, card.MetaText) = detail;

                // 图标要等详情回来才知道按目录还是按文件问，所以排在这里而不是建卡时。
                _ = card.LoadIconAsync(CardIconSize);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "读取收藏条目详情失败 {Path}", card.FullPath);
                card.MetaText = "读不到";
            }
        }
    }

    // 字段名按接收方 (IsDirectory, IsValid, Badge, MetaText) 的顺序写：
    // 上一版这里叫 (Exists, IsDirectory, …)，解构时按位置串了一位，
    // 于是收藏的文件被当成「目录 + 路径失效」，卡片上的大小日期整行标红。
    private (bool IsDirectory, bool IsValid, string Badge, string Meta) Describe(FavoriteCardViewModel card)
    {
        if (Directory.Exists(card.FullPath))
        {
            // 收藏页可以一次摆几十条，逐条递归数文件就是打开这一页先卡一下。
            // 默认只报「多大的一坨」里最便宜的那一半：日期；要数字与大小，右键「计算总大小」。
            var modified = Directory.GetLastWriteTime(card.FullPath);
            return (true, true, string.Empty, $"目录 · {FileText.Modified(modified)}");
        }

        if (File.Exists(card.FullPath))
        {
            var info = new FileInfo(card.FullPath);
            var extension = info.Extension.TrimStart('.').ToUpperInvariant();
            var badge = extension.Length > 4 ? extension[..4] : extension;

            return (false, true, badge.Length > 0 ? badge : "文件",
                $"{FileText.Size(info.Length)} · {FileText.Modified(info.LastWriteTime)}");
        }

        return (false, false, string.Empty, "路径不存在");
    }

    /// <summary>点文件夹卡片右下角的星星：收藏 / 取消收藏。</summary>
    public Task ToggleFavoriteAsync(FolderCardViewModel card)
        => ToggleFavoriteAsync(card.RealPath, card.DisplayName);

    /// <summary>
    /// 切换收藏（路径版）。文件夹卡片、桌面文件卡片、预览里的每一行都走这一条 ——
    /// 收藏本来就只是「一条路径引用」，不该要求它必须先是一张受管文件夹卡片。
    /// </summary>
    public async Task ToggleFavoriteAsync(string path, string displayName)
    {
        // 预览列表末尾「还有 N 项 / 超过上限」那类提示行不是路径，星星按钮已经藏了，这里再兜一道。
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var added = false;

        try
        {
            added = await _folders.ToggleFavoriteAsync(path);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "切换收藏失败 {Path}", path);
            OnNotice($"收藏没写进去：{ex.Message}");
            return;
        }

        SyncFavoriteStars(path, added);
        RebuildTabs();

        // 收藏页正开着的话列表要立刻跟上，否则点了星星看不出变化。
        if (IsFavoritesView)
        {
            ApplyFilter();
        }

        OnNotice(
            added ? $"已把「{displayName}」加入收藏" : $"已从收藏移出「{displayName}」",
            ToastKind.Success,
            "撤销",
            () => _ = RestoreFavoriteAsync(path, added));
    }

    /// <summary>
    /// 同一个路径可以同时出现在文件夹卡片、桌面文件卡片、搜索结果和预览行上。
    /// 星星绑的是各自的条目，不一起刷新的话，在这里收藏完，另一处的星星还停在旧状态。
    /// </summary>
    private void SyncFavoriteStars(string path, bool state)
    {
        foreach (var card in Cards.Where(item => SamePath(item.RealPath, path)))
        {
            card.IsFavorite = state;
        }

        foreach (var file in DesktopFiles.Where(item => SamePath(item.Path, path)))
        {
            file.IsFavorite = state;
        }

        foreach (var hit in SearchHits)
        {
            switch (hit)
            {
                case FolderCardViewModel folder when SamePath(folder.RealPath, path):
                    folder.IsFavorite = state;
                    break;
                case DesktopFileItemViewModel file when SamePath(file.Path, path):
                    file.IsFavorite = state;
                    break;
            }
        }

        foreach (var entry in PreviewItems.Where(item => item.HasPath && SamePath(item.Path, path)))
        {
            entry.IsFavorite = state;
        }
    }

    private async Task RestoreFavoriteAsync(string path, bool wasAdded)
    {
        // 撤销只把状态拧回去，不再报一条：用户刚点的就是这个按钮，再回一句是重复话。
        if (wasAdded)
        {
            await _folders.RemoveFavoriteAsync(path);
        }
        else
        {
            await _folders.AddFavoritesAsync([path]);
        }

        RebuildTabs();
        ApplyFilter();
    }

    /// <summary>收藏页上点实心星星或右键「取消收藏」。</summary>
    public async Task UnfavoriteAsync(FavoriteCardViewModel card)
    {
        try
        {
            await _folders.RemoveFavoriteAsync(card.FullPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "取消收藏失败 {Path}", card.FullPath);
            OnNotice($"取消收藏没写进去：{ex.Message}");
            return;
        }

        RebuildTabs();
        ApplyFilter();

        var path = card.FullPath;
        OnNotice($"已从收藏移出「{card.Title}」", ToastKind.Success, "撤销", () => _ = AddFavoriteBackAsync(path));
    }

    private async Task AddFavoriteBackAsync(string path)
    {
        await _folders.AddFavoritesAsync([path]);
        RebuildTabs();
        ApplyFilter();
    }

    /// <summary>收藏页的「＋ 收藏文件 / 压缩包」：让窗口弹挑文件框。</summary>
    [RelayCommand]
    public void RequestPickFile() => PickFileRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>把用户挑中的文件收进收藏（目录用卡片星星，这里补上其余类型）。</summary>
    public async Task AddFavoritePathsAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        int added;
        try
        {
            added = await _folders.AddFavoritesAsync(paths);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "批量收藏失败");
            OnNotice($"收藏没写进去：{ex.Message}");
            return;
        }

        RebuildTabs();
        ApplyFilter();

        var skipped = paths.Count - added;
        OnNotice(
            added == 0
                ? "这些已经在收藏里了"
                : $"已收藏 {added} 项" + (skipped > 0 ? $"，{skipped} 项已在收藏里" : string.Empty),
            added == 0 ? ToastKind.Info : ToastKind.Success);
    }

    /// <summary>双击收藏卡片：目录进资源管理器，文件走系统关联程序，与在资源管理器里双击一致。</summary>
    public void OpenFavorite(FavoriteCardViewModel card) => OpenExternally(card.FullPath, card.Title);

    /// <summary>
    /// 单击收藏卡片：先看，不开。目录就列出它里面的内容，文件就直接看它的内容 ——
    /// 和主视图「单击卡片预览」同一个意思，双击才是打开。
    /// </summary>
    public void PreviewFavorite(FavoriteCardViewModel card)
    {
        SetFocus(card);
        // 自己判断是不是目录，不用卡片上那个 IsDirectory：详情是后台慢慢填的，
        // 收藏刚点亮就点卡片的话它还是 false，目录会被当成文件、预览到上一层去。
        if (Directory.Exists(card.FullPath))
        {
            RaiseNavigating(IsPreviewOpen ? BrowseNavigationDirection.Forward : BrowseNavigationDirection.EnterBrowse);
            _previewBack.Clear();
            _previewCard = null;
            ShowPreview(card.FullPath);
            return;
        }

        if (File.Exists(card.FullPath))
        {
            _previewBack.Clear();
            _previewCard = null;
            PreviewFile(card.FullPath);
            return;
        }

        OnNotice($"所在位置已经打不开：{card.FullPath}", ToastKind.Info);
    }

    /// <summary>右键：在资源管理器中选中它。</summary>
    public void RevealFavorite(FavoriteCardViewModel card)
    {
        try
        {
            _launcher.OpenInExplorer(card.FullPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "打开收藏条目所在位置失败 {Path}", card.FullPath);
            OnNotice($"打不开所在位置：{ex.Message}");
        }
    }

    private static bool SamePath(string left, string right)
        => string.Equals(
            left.TrimEnd('\\', '/'),
            right.TrimEnd('\\', '/'),
            StringComparison.OrdinalIgnoreCase);

    // ==================== 新建文件夹 / 文件 ====================

    /// <summary>新建浮层是否打开。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CommitCreateEntryCommand))]
    [NotifyPropertyChangedFor(nameof(CreateEntryPreview))]
    [NotifyPropertyChangedFor(nameof(IsCreateEntryVisible))]
    [NotifyPropertyChangedFor(nameof(IsAnyOverlayVisible))]
    private bool _isCreateEntryOpen;

    /// <summary>是否有任意模态浮层处于打开状态（用于显示半透明遮罩并拦截背景误触）。</summary>
    public bool IsAnyOverlayVisible => IsRenameVisible || IsNewGroupVisible || IsRenameGroupVisible || IsCreateEntryVisible;

    /// <summary>点击遮罩空白处或按 Esc 时统一关闭当前浮层。</summary>
    [RelayCommand]
    private void DismissOverlays()
    {
        if (IsRenameVisible)
        {
            CancelRename();
        }

        if (IsNewGroupVisible)
        {
            CancelCreateGroup();
        }

        if (IsRenameGroupVisible)
        {
            CancelRenameGroup();
        }

        if (IsCreateEntryVisible)
        {
            CancelCreateEntry();
        }
    }

    /// <summary>浮层绑的是这个（与其他三个浮层同一套写法）。名字对不上时绑定是静默失败的，
    /// Visibility 会停在默认值 Visible —— 表现就是「一打开面板就挂着新建框，点取消也收不掉」。</summary>
    public bool IsCreateEntryVisible => IsCreateEntryOpen;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CommitCreateEntryCommand))]
    [NotifyPropertyChangedFor(nameof(CreateEntryPreview))]
    [NotifyPropertyChangedFor(nameof(CreateEntryError))]
    private string _createEntryText = string.Empty;

    /// <summary>
    /// 新建落在哪个目录。三个入口给的答案不一样：卡片上的「＋」= 那个目录，
    /// 工具栏的「＋ 新建」= 桌面，预览面板的「＋」= 正在看的那一层。浮层里也允许临时换地方。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CreateEntryPreview))]
    [NotifyCanExecuteChangedFor(nameof(CommitCreateEntryCommand))]
    private string _createEntryDirectory = string.Empty;

    private FolderCardViewModel? _createEntryCard;

    /// <summary>浮层里可选的新建类型（文件夹 / Word / Excel / PPT / Markdown / 文本 / 自己写后缀）。</summary>
    public IReadOnlyList<NewEntryOptionViewModel> CreateEntryTypes { get; }

    /// <summary>当前选中的类型，默认「文件夹」。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CreateEntryPreview))]
    [NotifyCanExecuteChangedFor(nameof(CommitCreateEntryCommand))]
    private NewEntryOption _selectedCreateEntryType = NewEntryCatalog.Options[0];

    partial void OnSelectedCreateEntryTypeChanged(NewEntryOption value)
    {
        // 选中项可以从两边动：点按钮（IsSelected 写回来）或重开浮层（这里重置成「文件夹」），
        // 所以每次都要把各条目的勾选状态对齐一遍，否则会出现两个都亮着。
        foreach (var option in CreateEntryTypes)
        {
            option.IsSelected = ReferenceEquals(option.Option, value);
        }
    }

    /// <summary>点浮层上的某个类型。</summary>
    public void SelectCreateEntryType(NewEntryOption option) => SelectedCreateEntryType = option;

    /// <summary>浮层上点「换个位置…」：让窗口弹目录选择框。</summary>
    public event EventHandler? PickCreateLocationRequested;

    /// <summary>边输边判的原因，空字符串表示这个名字能用。</summary>
    public string CreateEntryError => NewEntryRules.Validate(ResolvedCreateName) ?? string.Empty;

    /// <summary>用户输入的名字 + 选中的类型 = 真正要落盘的名字。</summary>
    private string ResolvedCreateName => NewEntryCatalog.ResolveName(CreateEntryText, SelectedCreateEntryType);

    /// <summary>
    /// 把「建成什么类型、叫什么、落在哪」写在输入框下面。选类型这条口径要让人看见结果，
    /// 尤其「Word 文档 + 报告」会自动补成 <c>报告.docx</c>，不写出来用户不知道自己建的是什么。
    /// </summary>
    public string CreateEntryPreview
    {
        get
        {
            var name = ResolvedCreateName;
            if (CreateEntryDirectory.Length == 0 || name.Length == 0)
            {
                return SelectedCreateEntryType.Shape == NewEntryShape.FreeForm
                    ? "不带后缀建文件夹，带后缀（如 main.c）建文件"
                    : $"建一个{SelectedCreateEntryType.Label}";
            }

            var kind = SelectedCreateEntryType.Shape == NewEntryShape.Folder
                ? "文件夹"
                : SelectedCreateEntryType.Shape == NewEntryShape.Fixed
                    ? SelectedCreateEntryType.Label
                    : NewEntryRules.Classify(name) == NewEntryKind.Folder ? "文件夹" : "文件";

            return $"将新建{kind}：{Path.Combine(CreateEntryDirectory, name)}";
        }
    }

    private void OpenCreateOverlay(string directory, FolderCardViewModel? card)
    {
        if (!Directory.Exists(directory))
        {
            OnNotice($"这个目录已经不在了：{directory}", ToastKind.Info);
            return;
        }

        // 别的浮层还开着就先收掉：两层叠在一起，Esc 该收谁说不清。
        CancelRename();
        CancelCreateGroup();
        CancelRenameGroup();
        ClosePreview();

        _createEntryCard = card;
        CreateEntryDirectory = directory;
        CreateEntryText = string.Empty;
        SelectedCreateEntryType = NewEntryCatalog.Options[0];
        IsCreateEntryOpen = true;
    }

    /// <summary>点卡片上的「＋」：建在这个卡片对应的目录里。</summary>
    public void BeginCreateEntry(FolderCardViewModel card)
    {
        if (!card.IsValid)
        {
            OnNotice("这个目录已经不在了，先右键「重新定位到新位置」再新建。", ToastKind.Info);
            return;
        }

        OpenCreateOverlay(card.RealPath, card);
    }

    /// <summary>工具栏的「＋ 新建」：默认落在桌面上（用户实际的桌面目录，可能被重定向到别处）。</summary>
    [RelayCommand]
    public void BeginCreateOnDesktop() => OpenCreateOverlay(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        card: null);

    /// <summary>预览面板里的「＋」：建在你正在看的那一层目录里，下钻进去也算。</summary>
    [RelayCommand]
    public void BeginCreateInPreview()
    {
        if (_previewPath.Length == 0)
        {
            OnNotice("先单击一张卡片打开目录预览，再在这里新建。", ToastKind.Info);
            return;
        }

        OpenCreateOverlay(_previewPath, _previewCard);
    }

    /// <summary>换个位置：让窗口挑目录，挑完回填到浮层（浮层保持打开）。</summary>
    [RelayCommand]
    public void RequestPickCreateLocation() => PickCreateLocationRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>窗口挑完目录回来。不存在就不改，并说清楚为什么。</summary>
    public void SetCreateEntryDirectory(string directory)
    {
        if (!Directory.Exists(directory))
        {
            OnNotice($"那个位置现在打不开，还是建在「{CreateEntryDirectory}」", ToastKind.Info);
            return;
        }

        // 换地方之后要刷的是新位置对应的卡片（不在当前视图里就没有要刷的）。
        _createEntryCard = Cards.FirstOrDefault(card => SamePath(card.RealPath, directory));

        CreateEntryDirectory = directory;
    }

    [RelayCommand]
    public void CancelCreateEntry()
    {
        IsCreateEntryOpen = false;
        _createEntryCard = null;
    }

    private bool CanCommitCreateEntry() =>
        CreateEntryDirectory.Length > 0 && NewEntryRules.Validate(ResolvedCreateName) is null;

    /// <summary>确认新建。只放用户当场命名的新条目，同名一律拒绝，绝不覆盖已有内容。</summary>
    [RelayCommand(CanExecute = nameof(CanCommitCreateEntry))]
    public async Task CommitCreateEntryAsync()
    {
        var directory = CreateEntryDirectory;
        var option = SelectedCreateEntryType;
        var name = ResolvedCreateName;
        string created;

        try
        {
            created = await _folders.CreateEntryAsync(directory, name, option);

            // 新建改了父目录的内容与个数：缓存里那份「N 个文件」当场作废。
            InvalidateFootprints();
        }
        catch (Exception ex)
        {
            // 这里的消息本身就是给人看的完整一句话（重名、非法名、目录不在了、路径太长），
            // 别再加前缀，加上去反而读不通。
            _logger.LogWarning(ex, "新建失败 {Parent}\\{Name}", directory, name);
            OnNotice(ex.Message);
            return;
        }

        var card = _createEntryCard;
        CancelCreateEntry();

        if (card is not null)
        {
            // 刚在里面建过东西：这个目录的写入时间变了，重问一次（缓存已在上面清掉）。
            await LoadModifiedForAsync(card);
        }

        var label = option.Shape == NewEntryShape.Folder
            ? "文件夹"
            : option.Shape == NewEntryShape.Fixed
                ? option.Label
                : NewEntryRules.Classify(name) == NewEntryKind.Folder ? "文件夹" : "文件";

        // 建完就走进这一层并把新条目落焦点：下一个动作几乎总是「改个名」，
        // 让用户再点一次它才能 F2，等于把这条最顺手的路径扔了。
        var landedOnNewEntry = false;

        if (Directory.Exists(directory) && Path.Exists(created))
        {
            _previewBack.Clear();
            ShowPreview(directory);
            SetFocus(FindByPath(PreviewItems, created));
            landedOnNewEntry = _focused is not null;
        }

        OnNotice(
            landedOnNewEntry
                ? $"已新建{label}「{name}」· 已选中，按 F2 可改名"
                : $"已新建{label}「{name}」",
            ToastKind.Success,
            "打开",
            () =>
            {
                try
                {
                    _launcher.Launch(created);
                }
                catch (Exception ex)
                {
                    OnNotice($"打不开「{name}」：{ex.Message}");
                }
            });
    }

    private void OnNotice(
        string message,
        ToastKind kind = ToastKind.Error,
        string? actionLabel = null,
        Action? action = null)
        => UserNotice?.Invoke(this, new NoticeEventArgs(message, kind, actionLabel, action));

    // ==================== 跨目录拖拽暂存区（Shelf） ====================

    /// <summary>当前视图下的多选数量。</summary>
    public int MultiSelectionCount => IsPreviewOpen ? _rowSelection.Count : _selection.Count;

    /// <summary>选中 ≥ 2 项时在底部浮出批量操作栏。</summary>
    public bool ShowBatchActionBar => MultiSelectionCount >= 2;

    /// <summary>批量操作栏左侧文案。</summary>
    public string BatchSelectionLabel => $"已选 {MultiSelectionCount} 项";

    /// <summary>批量操作栏：全部加入暂存区。</summary>
    [RelayCommand]
    private void BatchAddToShelf()
    {
        var paths = CurrentCopyPaths();
        if (paths.Count == 0)
        {
            return;
        }

        AddToShelf(paths);
        OnNotice($"已将 {paths.Count} 项加入暂存区", ToastKind.Success);
    }

    /// <summary>批量操作栏：复制选中项路径。</summary>
    [RelayCommand]
    private void BatchCopyPaths()
    {
        var paths = CurrentCopyPaths();
        if (paths.Count == 0)
        {
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText(string.Join(Environment.NewLine, paths));
            OnNotice($"已复制 {paths.Count} 条路径", ToastKind.Success);
        }
        catch (Exception ex)
        {
            OnNotice($"复制路径失败：{ex.Message}");
        }
    }

    /// <summary>批量操作栏：复制文件到剪贴板。</summary>
    [RelayCommand]
    private void BatchCopyFiles() => CopySelectionToClipboard();

    /// <summary>批量操作栏：移到回收站（仅浏览态）。</summary>
    [RelayCommand]
    private void BatchRecycle()
    {
        if (IsPreviewOpen)
        {
            RequestSelectedRowsRecycle();
        }
    }

    /// <summary>批量操作栏：取消多选。</summary>
    [RelayCommand]
    private void BatchClearSelection()
    {
        if (IsPreviewOpen)
        {
            ClearRowSelection();
        }
        else
        {
            ClearSelection();
        }
    }

    /// <summary>暂存区里的文件/文件夹条目。</summary>
    public ObservableCollection<ShelfEntryViewModel> ShelfItems { get; } = [];

    /// <summary>暂存区里是否有条目。</summary>
    public bool HasShelfItems => ShelfItems.Count > 0;

    /// <summary>暂存区提示/计数文案。</summary>
    public string ShelfSummary => ShelfItems.Count == 0
        ? "暂存区 · 拖文件到这里跨目录暂存，可一次性拖出"
        : $"暂存区 ({ShelfItems.Count})";

    /// <summary>把一批路径加入暂存区（自动去重）。</summary>
    public void AddToShelf(IEnumerable<string> paths)
    {
        var added = 0;
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw) || (!File.Exists(raw) && !Directory.Exists(raw)))
            {
                continue;
            }

            if (ShelfItems.Any(item => SamePath(item.FullPath, raw)))
            {
                continue;
            }

            var name = Path.GetFileName(raw.TrimEnd('\\', '/'));
            var entry = new ShelfEntryViewModel(string.IsNullOrEmpty(name) ? raw : name, raw);
            ShelfItems.Add(entry);
            added++;
            _ = LoadShelfIconAsync(entry);
        }

        if (added > 0)
        {
            RaiseShelfChanged();
        }
    }

    private async Task LoadShelfIconAsync(ShelfEntryViewModel entry)
    {
        try
        {
            entry.Icon = await _icons.GetIconAsync(entry.FullPath, 20);
        }
        catch
        {
        }
    }

    /// <summary>从暂存区移除单条。</summary>
    [RelayCommand]
    private void RemoveFromShelf(ShelfEntryViewModel? item)
    {
        if (item is not null && ShelfItems.Remove(item))
        {
            RaiseShelfChanged();
        }
    }

    /// <summary>清空暂存区。</summary>
    [RelayCommand]
    private void ClearShelf()
    {
        if (ShelfItems.Count == 0)
        {
            return;
        }

        ShelfItems.Clear();
        RaiseShelfChanged();
    }

    /// <summary>把暂存区全部条目复制到当前正在浏览的目录。</summary>
    [RelayCommand]
    private async Task CopyShelfToCurrentFolderAsync() => await TransferShelfToCurrentFolderAsync(move: false);

    /// <summary>把暂存区全部条目移动到当前正在浏览的目录。</summary>
    [RelayCommand]
    private async Task MoveShelfToCurrentFolderAsync() => await TransferShelfToCurrentFolderAsync(move: true);

    private async Task TransferShelfToCurrentFolderAsync(bool move)
    {
        if (!IsPreviewOpen || string.IsNullOrWhiteSpace(_previewPath) || !Directory.Exists(_previewPath) || ShelfItems.Count == 0)
        {
            return;
        }

        var targetDir = _previewPath;
        var sources = ShelfItems.Select(x => x.FullPath).ToList();
        var succeeded = 0;

        await Task.Run(() =>
        {
            foreach (var src in sources)
            {
                try
                {
                    if (SamePath(Path.GetDirectoryName(src) ?? string.Empty, targetDir))
                    {
                        continue;
                    }

                    var dest = UniqueDestinationPath(targetDir, Path.GetFileName(src.TrimEnd('\\', '/')));
                    if (File.Exists(src))
                    {
                        if (move)
                        {
                            File.Move(src, dest);
                        }
                        else
                        {
                            File.Copy(src, dest);
                        }

                        succeeded++;
                    }
                    else if (Directory.Exists(src))
                    {
                        if (move)
                        {
                            Directory.Move(src, dest);
                        }
                        else
                        {
                            CopyDirectoryRecursive(src, dest);
                        }

                        succeeded++;
                    }
                }
                catch
                {
                }
            }
        });

        if (move && succeeded > 0)
        {
            ShelfItems.Clear();
            RaiseShelfChanged();
        }

        if (succeeded > 0)
        {
            ShowPreview(targetDir);
            OnNotice(move ? $"已移动 {succeeded} 项到当前目录" : $"已复制 {succeeded} 项到当前目录", ToastKind.Success);
        }
        else
        {
            OnNotice("没有可转移的项目（可能已在当前目录或无权限）", ToastKind.Info);
        }
    }

    private static string UniqueDestinationPath(string targetDir, string fileName)
    {
        var candidate = Path.Combine(targetDir, fileName);
        if (!File.Exists(candidate) && !Directory.Exists(candidate))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 1; i < 1000; i++)
        {
            var next = Path.Combine(targetDir, $"{stem} ({i}){ext}");
            if (!File.Exists(next) && !Directory.Exists(next))
            {
                return next;
            }
        }

        return Path.Combine(targetDir, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)));
        }

        foreach (var subDir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectoryRecursive(subDir, Path.Combine(destinationDir, Path.GetFileName(subDir)));
        }
    }

    private void RaiseShelfChanged()
    {
        OnPropertyChanged(nameof(HasShelfItems));
        OnPropertyChanged(nameof(ShelfSummary));
    }
}

/// <summary>暂存区里的一条文件/文件夹芯片。</summary>
public sealed partial class ShelfEntryViewModel : ObservableObject
{
    public ShelfEntryViewModel(string name, string fullPath)
    {
        Name = name;
        FullPath = fullPath;
    }

    public string Name { get; }
    public string FullPath { get; }

    [ObservableProperty]
    private System.Windows.Media.Imaging.BitmapSource? _icon;
}

/// <summary>
/// 行级「重命名 / 移到回收站」作用在谁身上。
/// 浏览列表、收藏页、桌面分类、搜索结果里的行都换算成它 —— 用户批准的口径是
/// 「任何看得见的路径行」，只在浏览列表那一页给这两个命令会让人搞不清「换个入口就没了」。
/// </summary>
/// <param name="Path">真实路径。</param>
/// <param name="Name">显示名（提示语与确认框里要说清是谁）。</param>
/// <param name="IsDirectory">目录还是文件：确认框要额外提醒目录会连里面的东西一起进回收站。</param>
public sealed record EntryTarget(string Path, string Name, bool IsDirectory);

/// <summary>请窗口确认的「删掉这个分组」。</summary>
/// <param name="GroupId">分组 Id。</param>
/// <param name="GroupName">分组名，弹窗要说清删的是哪一个。</param>
/// <param name="FolderCount">组内文件夹数，删掉之后它们会退到未分组。</param>
public sealed record GroupDeleteRequest(string GroupId, string GroupName, int FolderCount);
