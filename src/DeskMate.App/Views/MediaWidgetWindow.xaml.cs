using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DeskMate.App.Controls;
using DeskMate.App.Services;
using DeskMate.App.ViewModels;
using DeskMate.Interop;
using Microsoft.Extensions.Logging;

namespace DeskMate.App.Views;

/// <summary>
/// 桌面音乐小组件：贴在桌面层的信息卡（壁纸之上、普通窗口之下）。
/// <para>
/// 它不是置顶工具窗：显示后会被压到普通窗口的 Z 序底部，任何应用盖上来都会挡住它；
/// 全屏应用由 <c>AppShell</c> 统一隐藏。配色从卡片下面那块壁纸采样，让卡片看起来是桌面的一部分。
/// </para>
/// </summary>
public sealed partial class MediaWidgetWindow : Window
{
    private const double ScreenMargin = 18;
    private static readonly TimeSpan PaletteInterval = TimeSpan.FromSeconds(15);

    private readonly MediaWidgetViewModel _viewModel;
    private readonly ILogger<MediaWidgetWindow> _logger;
    private readonly DispatcherTimer _paletteTimer;
    private readonly DispatcherTimer _pinGuardTimer;
    private readonly DispatcherTimer _volumeBadgeTimer;
    private readonly DesktopOrderWatcher _desktopOrder = new();

    private bool _placementApplied;
    private int _samplingPalette;
    private bool _draggingProgress;

    /// <summary>给自检用：当前颜色是不是已经从壁纸采样得到（false = 退回主题色）。</summary>
    internal bool HasWallpaperPalette { get; private set; }

    /// <summary>用户从右键菜单选择隐藏小组件。</summary>
    public event EventHandler? HideRequested;

    /// <summary>用户从右键菜单选择打开设置。</summary>
    public event EventHandler? SettingsRequested;

    /// <summary>系统或应用主题变化时，若当前使用主题兜底色则同步刷新。</summary>
    public void RefreshThemeFallback()
    {
        if (!HasWallpaperPalette)
        {
            ApplyFallbackPalette();
        }
    }

    /// <summary>构造小组件窗口。</summary>
    public MediaWidgetWindow(MediaWidgetViewModel viewModel, ILogger<MediaWidgetWindow> logger)
    {
        InitializeComponent();

        _viewModel = viewModel;
        _logger = logger;
        DataContext = viewModel;

        _paletteTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = PaletteInterval };
        _paletteTimer.Tick += (_, _) => RefreshPalette();

        // 钉住时每秒维持 HWND_TOPMOST；未钉住时若被「显示桌面」抬起的 WorkerW 压住，立刻抬回桌面图标层正上方。
        _pinGuardTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _pinGuardTimer.Tick += (_, _) =>
        {
            if (_viewModel.IsPinned)
            {
                KeepPinned();
            }
            else
            {
                EnsureAboveDesktop();
            }
        };

        _volumeBadgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
        _volumeBadgeTimer.Tick += (_, _) =>
        {
            _volumeBadgeTimer.Stop();
            VolumeBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(220)));
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                // 工具窗样式 + 不抢焦点：既避免被 Win+D 当成普通窗口最小化，也不夺取当前应用焦点。
                WindowInterop.ApplyToolWindowStyle(hwnd);
            }
        };

        SizeChanged += (_, _) =>
        {
            // 高度随歌词/提示变化：位置已经定过的按左上角保持不动，没定过的重新算右下角。
            if (!_placementApplied)
            {
                Position();
            }
        };

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        ApplyFallbackPalette();

        // 点按钮时 Windows 可能把窗口短暂抬到前面；处理完立刻放回桌面层（钉住时不放）。
        PreviewMouseUp += (_, _) =>
            Dispatcher.BeginInvoke(DispatcherPriority.Background, SendToDesktopBottom);
    }

    /// <summary>由 AppShell 下发可见性。隐藏时停掉进度与歌词请求，避免后台空转。</summary>
    public void SetVisible(bool visible)
    {
        if (!visible)
        {
            _paletteTimer.Stop();
            _pinGuardTimer.Stop();
            _desktopOrder.Stop();
            if (IsVisible)
            {
                Hide();
            }

            _viewModel.Stop();
            return;
        }

        if (!IsVisible)
        {
            Show();
        }

        UpdateLayout();
        Position();
        ApplyLayer();
        _viewModel.Start();
        _paletteTimer.Start();
        RefreshPalette();
    }

    /// <summary>退出时真关。</summary>
    public void CloseFromShell()
    {
        _paletteTimer.Stop();
        _pinGuardTimer.Stop();
        _desktopOrder.Stop();
        WindowInterop.ClearDesktopOwner(new WindowInteropHelper(this).Handle);
        _viewModel.Stop();
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        Close();
    }

    /// <summary>
    /// 落位：拖过的位置优先；没拖过就贴右下角。位置始终夹回工作区，
    /// 免得换分辨率或拔掉副屏之后卡片跑到屏幕外面找不回来。
    /// </summary>
    private void Position()
    {
        if (_placementApplied || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var work = SystemParameters.WorkArea;
        var left = work.Right - ActualWidth - ScreenMargin;
        var top = work.Bottom - ActualHeight - ScreenMargin;

        if (_viewModel.SavedPlacement is { } saved)
        {
            left = saved.Left;
            top = saved.Top;
        }

        Left = Math.Round(Math.Clamp(left, work.Left + 4, Math.Max(work.Left + 4, work.Right - ActualWidth - 4)));
        Top = Math.Round(Math.Clamp(top, work.Top + 4, Math.Max(work.Top + 4, work.Bottom - ActualHeight - 4)));
        _placementApplied = true;
    }

    /// <summary>
    /// 按图钉状态决定层级：钉住时置顶，盖住所有窗口；取消后压回普通窗口的 Z 序底部，
    /// 只在桌面上可见。全屏应用期间即使钉住也先降到桌面层 —— 它会被全屏窗口盖住，
    /// 用户回到桌面时不必等检测结果就能重新看到。
    /// </summary>
    private void ApplyLayer()
    {
        // 图钉是用户明确要求「盖住所有界面」：全屏让路不再压它，
        // 否则全屏检测短暂抖动时，用户点了图钉却看不到窗口，表现就是「固定按钮有时失效」。
        if (_viewModel.IsPinned)
        {
            _desktopOrder.Stop();
            WindowInterop.ClearDesktopOwner(new WindowInteropHelper(this).Handle);
            Topmost = true;
            KeepPinned();
            _pinGuardTimer.Start();
            return;
        }

        Topmost = false;
        SendToDesktopBottom();
        _pinGuardTimer.Start();
        _desktopOrder.Start(EnsureAboveDesktop);
    }

    private void EnsureAboveDesktop()
    {
        if (!IsVisible || _viewModel.IsPinned)
        {
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            WindowInterop.PlaceAboveDesktop(hwnd, force: false);
        }
    }

    /// <summary>把已经钉住的窗口重新压回置顶组最上面。</summary>
    private void KeepPinned()
    {
        if (!IsVisible || !_viewModel.IsPinned)
        {
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            WindowInterop.SetTopmost(hwnd, true);
        }
    }

    /// <summary>压到桌面图标层正上方、所有普通应用窗口下方（显示桌面后不被 WorkerW 盖住）。</summary>
    private void SendToDesktopBottom()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || Topmost)
        {
            return;
        }

        WindowInterop.PlaceAboveDesktop(hwnd, force: true);
    }

    /// <summary>仅按住顶部中间小横线可自由拖动小组件；其他区域不响应拖动。</summary>
    private void OnDragArea(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // 鼠标已经松开时会抛，忽略即可。
        }

        var work = SystemParameters.WorkArea;
        Left = Math.Round(Math.Clamp(Left, work.Left + 4, Math.Max(work.Left + 4, work.Right - ActualWidth - 4)));
        Top = Math.Round(Math.Clamp(Top, work.Top + 4, Math.Max(work.Top + 4, work.Bottom - ActualHeight - 4)));

        _viewModel.SavePlacement(Left, Top);
        SendToDesktopBottom();
        RefreshPalette();
    }

    private void OnWidgetMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
        {
            DockMenuDismisser.Track(menu);
        }
    }

    private void OnHideWidgetClick(object sender, RoutedEventArgs e) => HideRequested?.Invoke(this, EventArgs.Empty);

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke(this, EventArgs.Empty);

    private void OnProgressMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_viewModel.HasMedia || ProgressSlider.ActualWidth <= 0)
        {
            return;
        }

        _draggingProgress = true;
        _viewModel.IsSeeking = true;
        ProgressSlider.CaptureMouse();
        UpdateSliderFromPoint(e.GetPosition(ProgressSlider).X);
        e.Handled = true;
    }

    private void OnProgressMouseMove(object sender, MouseEventArgs e)
    {
        if (!_draggingProgress || ProgressSlider.ActualWidth <= 0)
        {
            return;
        }

        UpdateSliderFromPoint(e.GetPosition(ProgressSlider).X);
    }

    private void OnProgressMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_draggingProgress)
        {
            return;
        }

        UpdateSliderFromPoint(e.GetPosition(ProgressSlider).X);
        FinishProgressDrag();
        e.Handled = true;
    }

    private void OnProgressLostCapture(object sender, MouseEventArgs e)
    {
        if (_draggingProgress)
        {
            FinishProgressDrag();
        }
    }

    private void UpdateSliderFromPoint(double x)
    {
        var ratio = Math.Clamp(x / Math.Max(1, ProgressSlider.ActualWidth), 0, 1);
        _viewModel.PreviewSeek(ratio);
    }

    private async void FinishProgressDrag()
    {
        _draggingProgress = false;
        if (ProgressSlider.IsMouseCaptured)
        {
            ProgressSlider.ReleaseMouseCapture();
        }

        var target = ProgressSlider.Value;
        _viewModel.IsSeeking = false;
        var accepted = await _viewModel.CommitSeekAsync(target);
        if (!accepted && _viewModel.HasMedia)
        {
            ShowTransientBadge("当前播放器不支持外部拖动进度");
        }
    }

    private void OnWidgetMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0)
        {
            return;
        }

        var steps = e.Delta > 0 ? 1 : -1;
        if (_viewModel.TryAdjustVolume(steps, out var percent))
        {
            ShowTransientBadge($"音量 {percent}%");
            e.Handled = true;
        }
    }

    private void ShowTransientBadge(string text)
    {
        VolumeBadgeText.Text = text;
        VolumeBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(100)));
        _volumeBadgeTimer.Stop();
        _volumeBadgeTimer.Start();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MediaWidgetViewModel.CurrentLyric) when _viewModel.HasLyricLine:
                PlayLyricTransition();
                break;
            case nameof(MediaWidgetViewModel.IsPinned):
                ApplyLayer();
                break;
        }
    }

    /// <summary>切到新的一句时做一个很短的淡入上移，避免文字硬切。</summary>
    private void PlayLyricTransition()
    {
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        var slide = new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        LyricText.BeginAnimation(OpacityProperty, fade);
        LyricSlide.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    /// <summary>采样壁纸并换色。采样在后台线程做，PrintWindow 一次 10~30ms，不能卡 UI。</summary>
    private async void RefreshPalette()
    {
        if (!IsVisible || Interlocked.Exchange(ref _samplingPalette, 1) == 1)
        {
            return;
        }

        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var dpi = VisualTreeHelper.GetDpi(this);
            var screenWidth = (int)Math.Round(SystemParameters.PrimaryScreenWidth * dpi.DpiScaleX);
            var screenHeight = (int)Math.Round(SystemParameters.PrimaryScreenHeight * dpi.DpiScaleY);

            var palette = await Task.Run(() => WidgetPalette.Sample(hwnd, screenWidth, screenHeight));
            if (palette is not null)
            {
                ApplyPalette(palette);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "音乐小组件取壁纸配色失败，沿用当前颜色");
        }
        finally
        {
            Interlocked.Exchange(ref _samplingPalette, 0);
        }
    }

    private void ApplyPalette(WidgetPalette palette)
    {
        HasWallpaperPalette = true;
        SetBrush("WidgetCardBrush", palette.Card);
        SetBrush("WidgetSurfaceBrush", palette.Surface);
        SetBrush("WidgetAccentSoftBrush", Color.FromArgb(64, palette.Accent.R, palette.Accent.G, palette.Accent.B));
        SetBrush("WidgetTextBrush", palette.TextPrimary);
        SetBrush("WidgetSecondaryBrush", palette.TextSecondary);
        SetBrush("WidgetAccentBrush", palette.Accent);
        SetBrush("WidgetBorderBrush", palette.Border);
    }

    /// <summary>取不到壁纸时退回应用主题色，至少不是一块看不见的透明板。</summary>
    private void ApplyFallbackPalette()
    {
        CopyThemeBrush("WidgetCardBrush", "DockBackgroundBrush");
        CopyThemeBrush("WidgetSurfaceBrush", "SurfaceHoverBrush");
        CopyThemeBrush("WidgetTextBrush", "TextPrimaryBrush");
        CopyThemeBrush("WidgetSecondaryBrush", "TextSecondaryBrush");
        CopyThemeBrush("WidgetAccentBrush", "AccentBrush");
        CopyThemeBrush("WidgetAccentSoftBrush", "AccentBrush", alpha: 64);
        CopyThemeBrush("WidgetBorderBrush", "StrokeBrush");
    }

    private void CopyThemeBrush(string targetKey, string sourceKey, byte? alpha = null)
    {
        if (Application.Current?.TryFindResource(sourceKey) is not SolidColorBrush source)
        {
            return;
        }

        if (alpha is { } value)
        {
            SetBrush(targetKey, Color.FromArgb(value, source.Color.R, source.Color.G, source.Color.B));
            return;
        }

        Resources[targetKey] = source;
    }

    private void SetBrush(string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        Resources[key] = brush;
    }
}
