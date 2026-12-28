using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DeskMate.App.Controls;
using DeskMate.App.Services;
using DeskMate.App.ViewModels;
using DeskMate.Interop;
using Microsoft.Extensions.Logging;

namespace DeskMate.App.Views;

/// <summary>
/// 桌面系统监控小组件（CPU / 内存 / GPU + 一键安全优化内存）。
/// 复用音乐小组件的桌面层、壁纸自适应配色、顶部居中拖动条与图钉置顶设计。
/// </summary>
public sealed partial class SystemMonitorWindow : Window
{
    private const double ScreenMargin = 18;
    private static readonly TimeSpan PaletteInterval = TimeSpan.FromSeconds(15);

    private readonly SystemMonitorViewModel _viewModel;
    private readonly ILogger<SystemMonitorWindow> _logger;
    private readonly DispatcherTimer _paletteTimer;
    private readonly DispatcherTimer _pinGuardTimer;
    private readonly DesktopOrderWatcher _desktopOrder = new();

    private bool _placementApplied;
    private int _samplingPalette;
    private bool _hasWallpaperPalette;

    /// <summary>用户从右键菜单选择隐藏系统监控。</summary>
    public event EventHandler? HideRequested;

    /// <summary>用户从右键菜单选择打开设置。</summary>
    public event EventHandler? SettingsRequested;

    /// <summary>系统或应用主题变化时，若当前使用主题兜底色则同步刷新。</summary>
    public void RefreshThemeFallback()
    {
        if (!_hasWallpaperPalette)
        {
            ApplyFallbackPalette();
        }
    }

    /// <summary>构造系统监控小组件窗口。</summary>
    public SystemMonitorWindow(SystemMonitorViewModel viewModel, ILogger<SystemMonitorWindow> logger)
    {
        InitializeComponent();

        _viewModel = viewModel;
        _logger = logger;
        DataContext = viewModel;

        _paletteTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = PaletteInterval };
        _paletteTimer.Tick += (_, _) => RefreshPalette();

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

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                WindowInterop.ApplyToolWindowStyle(hwnd);
            }
        };

        SizeChanged += (_, _) =>
        {
            if (!_placementApplied)
            {
                Position();
            }
        };

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        ApplyFallbackPalette();

        PreviewMouseUp += (_, _) =>
            Dispatcher.BeginInvoke(DispatcherPriority.Background, SendToDesktopBottom);
    }

    /// <summary>由 AppShell 统一控制可见性；隐藏时停掉采样定时器，零后台占用。</summary>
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

    /// <summary>退出程序时真关。</summary>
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

    /// <summary>默认贴左下角（与右下角音乐小组件对称错开），拖过后优先用保存位置。</summary>
    private void Position()
    {
        if (_placementApplied || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var work = SystemParameters.WorkArea;
        var left = work.Left + ScreenMargin;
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

    private void ApplyLayer()
    {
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

    private void SendToDesktopBottom()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || Topmost)
        {
            return;
        }

        WindowInterop.PlaceAboveDesktop(hwnd, force: true);
    }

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

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemMonitorViewModel.IsPinned))
        {
            ApplyLayer();
        }
    }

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
            _logger.LogDebug(ex, "系统监控小组件取壁纸配色失败，沿用当前颜色");
        }
        finally
        {
            Interlocked.Exchange(ref _samplingPalette, 0);
        }
    }

    private void ApplyPalette(WidgetPalette palette)
    {
        _hasWallpaperPalette = true;
        SetBrush("WidgetCardBrush", palette.Card);
        SetBrush("WidgetSurfaceBrush", palette.Surface);
        SetBrush("WidgetAccentSoftBrush", Color.FromArgb(64, palette.Accent.R, palette.Accent.G, palette.Accent.B));
        SetBrush("WidgetTextBrush", palette.TextPrimary);
        SetBrush("WidgetSecondaryBrush", palette.TextSecondary);
        SetBrush("WidgetAccentBrush", palette.Accent);
        SetBrush("WidgetBorderBrush", palette.Border);
    }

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
