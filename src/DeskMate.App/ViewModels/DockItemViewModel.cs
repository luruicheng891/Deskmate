using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace DeskMate.App.ViewModels;

/// <summary>Dock 图标底部/侧边运行指示器的视觉状态。</summary>
public enum DockIndicatorKind
{
    /// <summary>未运行。</summary>
    None,

    /// <summary>冷启动拉起中：进程/窗口尚未就绪，呼吸脉冲提示。</summary>
    ColdStarting,

    /// <summary>进程在跑但窗口全部缩回托盘：空心/弱化指示。</summary>
    TrayHidden,

    /// <summary>单个正常窗口运行中（后台或最小化）。</summary>
    Open,

    /// <summary>同时开了多个可见窗口。</summary>
    MultiWindow,

    /// <summary>当前正处于系统前台聚焦状态。</summary>
    Foreground,
}

/// <summary>
/// Dock 上一个图标的视图模型。命令都委托回 <see cref="DockViewModel"/>，
/// 让「写配置」这件事只有一个出口。
/// </summary>
public sealed partial class DockItemViewModel : ObservableObject
{
    private readonly DockViewModel _owner;

    /// <summary>构造 Dock 项。</summary>
    public DockItemViewModel(DockViewModel owner, string id, string displayName, string targetPath, bool isPinned)
    {
        _owner = owner;
        Id = id;
        TargetPath = targetPath;
        _displayName = displayName;
        _isPinned = isPinned;
    }

    /// <summary>音乐控件标记：Dock 上唯一一个不是「应用」的格子，点击/滚轮语义都不一样。</summary>
    public bool IsMusicWidget { get; init; }

    /// <summary>目标是不是文件夹或文档文件（用于在 Dock 上显示名称角标以区分同类图标）。</summary>
    public bool ShowNameBadge { get; init; }

    /// <summary>配置里的稳定 Id。</summary>
    public string Id { get; }

    /// <summary>启动目标（exe 或 lnk）。</summary>
    public string TargetPath { get; }

    /// <summary>解析后的真实 exe，用于运行状态判定与「打开文件位置」。</summary>
    public string ExecutablePath { get; set; } = "";

    /// <summary>取图标实际用的路径：设了自定义图标就是那个文件，否则是启动目标。</summary>
    public string IconSource { get; set; } = "";

    /// <summary>有没有设过自定义图标。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IconRestoreVisibility))]
    private bool _hasIconOverride;

    /// <summary>「恢复自动图标」只在真的自定义过时出现。</summary>
    public Visibility IconRestoreVisibility => HasIconOverride ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    private string _displayName;

    [ObservableProperty]
    private BitmapSource? _icon;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CloseVisibility))]
    [NotifyPropertyChangedFor(nameof(KillVisibility))]
    [NotifyPropertyChangedFor(nameof(IndicatorKind))]
    [NotifyPropertyChangedFor(nameof(TooltipText))]
    private bool _isRunning;

    [ObservableProperty]
    private bool _isPinned;

    /// <summary>目标还在不在。软件被卸载或换目录后，图标不能还是一副「一切正常」的样子。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InvalidVisibility))]
    [NotifyPropertyChangedFor(nameof(TooltipText))]
    private bool _isValid = true;

    /// <summary>
    /// 进程在跑、但一个「算任务」的窗口都没有 —— 缩回托盘的那类应用（微信、QQ）。
    /// 点它等于重新拉起，不标出来用户只会认为「我明明开着，怎么又开一个」。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IndicatorKind))]
    [NotifyPropertyChangedFor(nameof(TooltipText))]
    private bool _isHiddenInTray;

    /// <summary>当前应用是否正拥有系统前台激活窗口。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IndicatorKind))]
    [NotifyPropertyChangedFor(nameof(TooltipText))]
    private bool _isForeground;

    /// <summary>该应用当前可见且可切换的顶层窗口数。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IndicatorKind))]
    [NotifyPropertyChangedFor(nameof(TooltipText))]
    private int _windowCount;

    /// <summary>用户刚点击启动、窗口尚在加载中的过渡态，用来驱动呼吸脉冲反馈。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IndicatorKind))]
    [NotifyPropertyChangedFor(nameof(TooltipText))]
    private bool _isColdStarting;

    /// <summary>计算当前应呈现给用户的运行指示器形态。</summary>
    public DockIndicatorKind IndicatorKind
    {
        get
        {
            if (IsMusicWidget)
            {
                return DockIndicatorKind.None;
            }

            if (IsColdStarting && WindowCount <= 0)
            {
                return DockIndicatorKind.ColdStarting;
            }

            if (!IsRunning)
            {
                return DockIndicatorKind.None;
            }

            if (IsForeground)
            {
                return DockIndicatorKind.Foreground;
            }

            if (IsHiddenInTray)
            {
                return DockIndicatorKind.TrayHidden;
            }

            return WindowCount >= 2
                ? DockIndicatorKind.MultiWindow
                : DockIndicatorKind.Open;
        }
    }

    /// <summary>失效标记的显示控制。</summary>
    public Visibility InvalidVisibility => IsValid ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>悬停文字：把当前窗口、前台激活、多窗口与托盘缩回状态说清楚。</summary>
    public string TooltipText => IsMusicWidget
        ? MusicTooltip
        : !IsValid
            ? $"{DisplayName} · 目标已不存在，右键可重新选择目标"
            : IsColdStarting && WindowCount <= 0
                ? $"{DisplayName} · 正在启动中…"
                : IsHiddenInTray
                    ? $"{DisplayName} · 正在运行，但窗口缩回了托盘 · 点图标会重新打开它"
                    : IsForeground
                        ? WindowCount > 1
                            ? $"{DisplayName} · 当前活动应用（{WindowCount} 个窗口）"
                            : $"{DisplayName} · 当前活动应用"
                        : WindowCount > 1
                            ? $"{DisplayName} · 正在运行（{WindowCount} 个窗口）"
                            : DisplayName;

    /// <summary>音乐控件的悬停文字：随曲目变化，由 <see cref="DockViewModel"/> 更新。</summary>
    [ObservableProperty]
    private string _musicTooltip = "音乐控件 · 有播放器放歌时会显示封面\n单击：暂停 / 播放 · 滚轮：上一首 / 下一首";

    [ObservableProperty]
    private double _iconSize = 56;

    /// <summary>是否在这一项左边画分隔线：只有运行区与固定区之间那一项为 true。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SeparatorVisibility))]
    private bool _showSeparator;

    /// <summary>给 XAML 用：分隔线要不要显示。</summary>
    public Visibility SeparatorVisibility => ShowSeparator ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>运行区的临时项不在配置里，「从 Dock 移除」对它没意义。</summary>
    public Visibility RemoveVisibility => IsPinned ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>只有还没固定的运行项才需要「固定到 Dock」。</summary>
    public Visibility PinVisibility => IsPinned ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>「关闭窗口」只对当下真的在跑的图标有意义（一个窗口都没有的话，那是一条点下去没反应的菜单）。</summary>
    public Visibility CloseVisibility => IsRunning ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>「结束进程」与「关闭窗口」同条件出现：没在跑就没有进程可杀。</summary>
    public Visibility KillVisibility => IsRunning ? Visibility.Visible : Visibility.Collapsed;

    partial void OnIsPinnedChanged(bool value)
    {
        OnPropertyChanged(nameof(RemoveVisibility));
        OnPropertyChanged(nameof(PinVisibility));
    }

    /// <summary>左键点击图标：切回已开窗口，没开则启动；音乐控件则是暂停/播放切换。</summary>
    [RelayCommand]
    public async Task LaunchAsync()
    {
        if (IsMusicWidget)
        {
            await _owner.ToggleMusicAsync();
            return;
        }

        await _owner.LaunchItemAsync(Id);
    }

    /// <summary>滚轮：音乐控件切歌（向上上一首、向下下一首），其它图标不消费滚轮。</summary>
    public void ScrollMusic(int delta) => _owner.SkipMusic(delta);

    /// <summary>右键：把运行中的临时图标钉成固定项。</summary>
    [RelayCommand]
    public async Task PinToDockAsync() => await _owner.PinItemAsync(Id);

    /// <summary>右键：从 Dock 移除。</summary>
    [RelayCommand]
    public async Task RemoveAsync() => await _owner.RemoveItemAsync(Id);

    /// <summary>右键：打开文件位置。</summary>
    [RelayCommand]
    public void OpenLocation() => _owner.OpenLocation(Id);

    /// <summary>右键：固定到最前。</summary>
    [RelayCommand]
    public async Task PinToFrontAsync() => await _owner.PinToFrontAsync(Id);

    /// <summary>右键「关闭窗口」：关掉这个应用当前所有窗口，等价于逐个点它们标题栏的 ×。</summary>
    [RelayCommand]
    public Task CloseAsync() => _owner.CloseAllWindowsAsync(Id);

    /// <summary>右键「结束进程」：强制结束这个应用的所有进程，未保存的数据直接丢。</summary>
    [RelayCommand]
    public Task KillAsync() => _owner.KillProcessAsync(Id);

    /// <summary>右键：目标不在了，重新挑一个。</summary>
    [RelayCommand]
    public void Relocate() => _owner.BeginRelocate(Id);

    /// <summary>右键：改这个图标在 Dock 上显示的名字（不影响磁盘上的文件名）。</summary>
    [RelayCommand]
    public void Rename() => _owner.BeginRename(Id);

    /// <summary>右键：换一个图标来源。</summary>
    [RelayCommand]
    public void ChangeIcon() => _owner.BeginChangeIcon(Id);

    /// <summary>右键：取消自定义图标，回到用目标自己的。</summary>
    [RelayCommand]
    public Task RestoreIconAsync() => _owner.RestoreIconAsync(Id);

    /// <summary>右键：切换窗口置顶状态。</summary>
    [RelayCommand]
    public Task ToggleTopmostAsync() => _owner.ToggleTopmostAsync(Id);

    /// <summary>右键：贴靠左半屏。</summary>
    [RelayCommand]
    public Task SnapLeftAsync() => _owner.SnapWindowAsync(Id, DeskMate.Interop.WindowSnapKind.LeftHalf);

    /// <summary>右键：贴靠右半屏。</summary>
    [RelayCommand]
    public Task SnapRightAsync() => _owner.SnapWindowAsync(Id, DeskMate.Interop.WindowSnapKind.RightHalf);

    /// <summary>右键：居中 72% 窗口。</summary>
    [RelayCommand]
    public Task SnapCenterAsync() => _owner.SnapWindowAsync(Id, DeskMate.Interop.WindowSnapKind.Center70);
}
