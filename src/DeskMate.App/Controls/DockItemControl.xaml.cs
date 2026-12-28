using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DeskMate.App.ViewModels;

namespace DeskMate.App.Controls;

/// <summary>
/// 悬停事件参数。<b>必须自带来源控件</b>：路由过程中 WPF 会把 <see cref="RoutedEventArgs.Source"/>
/// 改写成外层容器（实测变成 ItemsControl），而挂在本控件父级上的处理器拿到的 sender 又是父级本身，
/// 于是靠 sender / Source 找图标永远找不到，悬停预览会静默失效。
/// </summary>
public sealed class DockItemHoverEventArgs : RoutedEventArgs
{
    /// <summary>构造悬停事件参数。</summary>
    public DockItemHoverEventArgs(DockItemControl source)
        : base(DockItemControl.HoverChangedEvent, source) => Control = source;

    /// <summary>状态发生变化的图标控件。</summary>
    public DockItemControl Control { get; }
}

/// <summary>
/// Dock 上的一个图标单元：负责自身悬停缩放，并把悬停状态冒泡给
/// <see cref="DockWindow"/>，由窗口统一计算相邻图标的让位位移。
/// </summary>
public partial class DockItemControl : System.Windows.Controls.UserControl
{
    /// <summary>悬停状态变化（冒泡），携带本控件作为 Source。</summary>
    public static readonly RoutedEvent HoverChangedEvent = EventManager.RegisterRoutedEvent(
        nameof(HoverChanged), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(DockItemControl));

    /// <summary>当前鼠标是否在本图标范围内。</summary>
    public bool IsPointerOver { get; private set; }

    /// <summary>悬停放大倍率：与原先 XAML 触发器里的值保持一致。</summary>
    private const double HoverScale = 1.35;

    /// <summary>按下时回缩到的倍率。</summary>
    private const double PressedScale = 1.15;

    /// <summary>真正被动画的那一份缩放。必须是本地实例：样式里的 Freezable 会被冻结并被所有按钮共用。</summary>
    private ScaleTransform? _glyphScale;

    private bool _hovered;
    private bool _pressed;
    private DockItemViewModel? _boundItem;
    private DockViewModel? _boundDock;
    private bool _isPulsing;

    /// <summary>
    /// 加进 Dock 时是否跳过入场动画。删除动画的「幽灵」要跳过：
    /// 它本身就是从 1 淡出到 0，再叠一个 0 到 1 的入场会闪一下。
    /// </summary>
    public bool SuppressEntranceAnimation { get; set; }

    /// <summary>入场动画只播一次：容器被 ItemsControl 复用/重挂时会再次 Loaded，重播会让图标反复弹。</summary>
    private bool _entrancePlayed;

    /// <summary>构造 Dock 图标控件。</summary>
    public DockItemControl()
    {
        InitializeComponent();
        // 音乐控件靠滚轮切歌；其它图标不消费滚轮，让事件继续冒泡。
        PreviewMouseWheel += OnItemPreviewMouseWheel;
        // 音乐控件不是应用，右键菜单（启动/固定/移除）对它没有意义，整个摘掉。
        DataContextChanged += OnItemDataContextChanged;
        // 菜单关闭逻辑见 OnContextMenuOpened。
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        // 缩放状态自己维护：WPF 的 IsMouseOver 在「点了图标、启动的应用窗口抢走鼠标」之后会停住，
        // 之后再也不会触发 Enter/Exit 动画，按下时的 1.15 就被 HoldEnd 冻在身上了。
        GlyphButton.PreviewMouseLeftButtonDown += (_, _) => SetPressed(true);
        GlyphButton.PreviewMouseLeftButtonUp += (_, _) => SetPressed(false);
        GlyphButton.LostMouseCapture += (_, _) => SetPressed(false);
        GlyphButton.PreviewMouseUp += OnGlyphMiddleMouseUp;
    }

    private void OnGlyphMiddleMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || _boundItem is null || _boundDock is null || _boundItem.IsMusicWidget)
        {
            return;
        }

        _ = _boundDock.MiddleClickItemAsync(_boundItem.Id);
        e.Handled = true;
    }

    /// <summary>
    /// 由窗口按指针位置下发悬停状态（不再依赖 <see cref="UIElement.IsMouseOver"/>）。
    /// 状态真的变了才动动画，鼠标在 Dock 上来回划不会反复重启时钟。
    /// </summary>
    public void SetHovered(bool hovered)
    {
        // 指针都不在图标上了，按下的状态不可能还成立 —— 这正是之前图标冻在 1.15 的那条路。
        if (!hovered)
        {
            _pressed = false;
        }

        if (_hovered == hovered && IsPointerOver == hovered)
        {
            return;
        }

        _hovered = hovered;
        PushScale();
        UpdateIndicatorVisual(animate: IsLoaded);

        if (IsPointerOver != hovered)
        {
            IsPointerOver = hovered;
            RaiseEvent(new DockItemHoverEventArgs(this));
        }
    }

    /// <summary>按下 / 松手：松手后回到「悬停 1.35 / 普通 1」的可重算状态。</summary>
    public void SetPressed(bool pressed)
    {
        if (_pressed == pressed)
        {
            return;
        }

        _pressed = pressed;
        PushScale();
    }

    /// <summary>把当前状态（悬停 / 按下 / 都没有）落到缩放上。</summary>
    private void PushScale()
    {
        if (_glyphScale is null)
        {
            _glyphScale = new ScaleTransform(1, 1);
            GlyphButton.RenderTransform = _glyphScale;
        }

        var target = _pressed ? PressedScale : _hovered ? HoverScale : 1.0;
        var duration = new Duration(TimeSpan.FromMilliseconds(_hovered && !_pressed ? 180 : 160));
        var ease = _hovered
            ? new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.45 }
            : (IEasingFunction)new CircleEase { EasingMode = EasingMode.EaseOut };

        _glyphScale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(target, duration) { EasingFunction = ease });
        _glyphScale.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new DoubleAnimation(target, duration) { EasingFunction = ease });
    }

    /// <summary>
    /// 被移出视觉树时把入场动画的残留值清干净：动画时钟没了 Completed 可能不触发，
    /// 缩放值就会留在身上，重新挂上来时图标看起来比原来大一截。
    /// </summary>
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopPulseAnimation();
        DetachItem();
        DetachDock();

        if (!SuppressEntranceAnimation)
        {
            ReleaseEntranceTransform(null);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachDock(Window.GetWindow(this)?.DataContext as DockViewModel);
        AttachItem(DataContext as DockItemViewModel);
        ApplyDockOrientation();
        UpdateIndicatorVisual(animate: false);

        if (GlyphButton.ContextMenu is { } menu)
        {
            menu.Opened -= OnContextMenuOpened;
            menu.Opened += OnContextMenuOpened;
            menu.Closed -= OnContextMenuClosed;
            menu.Closed += OnContextMenuClosed;
        }

        if (!SuppressEntranceAnimation && !_entrancePlayed)
        {
            _entrancePlayed = true;
            PlayEntranceAnimation();
        }
    }

    /// <summary>
    /// 加入 Dock 的入场：从 55% 大小弹到原尺寸 + 淡入。旋转中心跟着 Dock 方向摆，
    /// 看起来像从停靠的屏幕边缘「长」出来，而不是凭空亮一下。
    /// </summary>
    private void PlayEntranceAnimation()
    {
        var scale = new ScaleTransform(0.55, 0.55);
        RenderTransformOrigin = CurrentAnchorOrigin();
        RenderTransform = scale;

        var duration = TimeSpan.FromMilliseconds(220);
        var pop = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };

        scale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(1, duration) { EasingFunction = pop });

        var settle = new DoubleAnimation(1, duration) { EasingFunction = pop };
        settle.Completed += (_, _) => ReleaseEntranceTransform(scale);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, settle);

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        fade.Completed += (_, _) =>
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = 1;
        };
        BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>
    /// 动画结束后把 RenderTransform/Opacity 彻底还原成「没有动画」的状态。
    /// 不清理的话，播放中途被卸载/重挂的图标会把当时的缩放值留在身上（看起来就是比原来大一圈），
    /// 而且 BackEase 有一个超过 1 的过冲值，冻在那儿尤其明显。
    /// </summary>
    private void ReleaseEntranceTransform(ScaleTransform? scale)
    {
        if (scale is not null && !ReferenceEquals(RenderTransform, scale))
        {
            return;
        }

        RenderTransform = null;
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;
    }

    /// <summary>
    /// 菜单打开时交给 <see cref="DockMenuDismisser"/>：Dock 是 NOACTIVATE 窗口，
    /// 点桌面/别的应用时进程收不到点击，WPF 自带的「点外面就关」不生效。
    /// </summary>
    private void OnContextMenuOpened(object? sender, RoutedEventArgs e)
    {
        ToolTipService.SetIsEnabled(GlyphButton, false);
        if (sender is ContextMenu menu)
        {
            DockMenuDismisser.Track(menu);
        }
    }

    private void OnContextMenuClosed(object? sender, RoutedEventArgs e)
    {
        ToolTipService.SetIsEnabled(GlyphButton, true);
    }

    private void OnItemPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (DataContext is DockItemViewModel item && item.IsMusicWidget)
        {
            e.Handled = true;
            item.ScrollMusic(e.Delta);
        }
    }

    private void OnItemDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        var item = e.NewValue as DockItemViewModel;
        AttachItem(item);

        if (item is { IsMusicWidget: true })
        {
            GlyphButton.ContextMenu = null;
        }

        UpdateIndicatorVisual(animate: false);
    }

    private void AttachItem(DockItemViewModel? item)
    {
        if (ReferenceEquals(_boundItem, item))
        {
            return;
        }

        DetachItem();
        _boundItem = item;
        if (_boundItem is not null)
        {
            _boundItem.PropertyChanged += OnItemPropertyChanged;
        }
    }

    private void DetachItem()
    {
        if (_boundItem is not null)
        {
            _boundItem.PropertyChanged -= OnItemPropertyChanged;
            _boundItem = null;
        }
    }

    private void AttachDock(DockViewModel? dock)
    {
        if (ReferenceEquals(_boundDock, dock))
        {
            return;
        }

        DetachDock();
        _boundDock = dock;
        if (_boundDock is not null)
        {
            _boundDock.PropertyChanged += OnDockPropertyChanged;
        }
    }

    private void DetachDock()
    {
        if (_boundDock is not null)
        {
            _boundDock.PropertyChanged -= OnDockPropertyChanged;
            _boundDock = null;
        }
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DockItemViewModel.IndicatorKind)
            or nameof(DockItemViewModel.WindowCount)
            or nameof(DockItemViewModel.IsForeground)
            or nameof(DockItemViewModel.IsHiddenInTray)
            or nameof(DockItemViewModel.IsColdStarting)
            or nameof(DockItemViewModel.IsRunning))
        {
            UpdateIndicatorVisual(animate: IsLoaded);
        }
    }

    private void OnDockPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DockViewModel.DockPosition) or nameof(DockViewModel.IsVertical))
        {
            ApplyDockOrientation();
            UpdateIndicatorVisual(animate: false);
        }
    }

    private string CurrentDockPosition() => _boundDock?.DockPosition ?? "Bottom";

    private Point CurrentAnchorOrigin() => CurrentDockPosition() switch
    {
        "Left" => new Point(0.0, 0.5),
        "Right" => new Point(1.0, 0.5),
        _ => new Point(0.5, 1.0),
    };

    /// <summary>
    /// 按 Dock 停靠位置（底/左/右）调整图标与指示条的留白方向与悬停放大锚点：
    /// 指示条永远贴在靠近屏幕边缘那一侧外 6px 处，竖向停靠时也不会和相邻图标打架。
    /// </summary>
    private void ApplyDockOrientation()
    {
        var position = CurrentDockPosition();
        GlyphButton.RenderTransformOrigin = CurrentAnchorOrigin();

        switch (position)
        {
            case "Left":
                GlyphButton.Margin = new Thickness(7, 0, 0, 0);
                IndicatorHost.Orientation = Orientation.Vertical;
                IndicatorHost.HorizontalAlignment = HorizontalAlignment.Left;
                IndicatorHost.VerticalAlignment = VerticalAlignment.Center;
                IndicatorHost.Width = 6;
                IndicatorHost.Height = double.NaN;
                break;
            case "Right":
                GlyphButton.Margin = new Thickness(0, 0, 7, 0);
                IndicatorHost.Orientation = Orientation.Vertical;
                IndicatorHost.HorizontalAlignment = HorizontalAlignment.Right;
                IndicatorHost.VerticalAlignment = VerticalAlignment.Center;
                IndicatorHost.Width = 6;
                IndicatorHost.Height = double.NaN;
                break;
            default:
                GlyphButton.Margin = new Thickness(0, 0, 0, 7);
                IndicatorHost.Orientation = Orientation.Horizontal;
                IndicatorHost.HorizontalAlignment = HorizontalAlignment.Center;
                IndicatorHost.VerticalAlignment = VerticalAlignment.Bottom;
                IndicatorHost.Width = double.NaN;
                IndicatorHost.Height = 6;
                break;
        }
    }

    /// <summary>
    /// 方案 1（体量反差 + 克制底托）：未启动应用轻微收敛（0.90 缩放 / 0.84 透明度，悬停时恢复饱满），
    /// 已运行应用全尺寸饱满站立，仅当前前台应用点亮柔和无硬边玻璃底托，配合底边/侧边多态小点提示。
    /// </summary>
    private void UpdateIndicatorVisual(bool animate)
    {
        var item = _boundItem;
        var kind = item?.IndicatorKind ?? DockIndicatorKind.None;
        var isMusic = item is { IsMusicWidget: true };
        var vertical = CurrentDockPosition() is "Left" or "Right";

        // 1. 仅前台当前活动应用显示柔和玻璃底托，避免一排应用同时套框造成视觉噪点
        var tileOpacity = kind == DockIndicatorKind.Foreground ? 0.88 : 0.0;
        AnimateDouble(ActiveTile, OpacityProperty, tileOpacity, animate ? 160 : 0);

        // 2. 图标体量与明度反差：未启动内敛、托盘稳重、已开饱满、前台微抬
        var glyphScale = isMusic
            ? 1.0
            : kind switch
            {
                DockIndicatorKind.None => _hovered ? 1.0 : 0.90,
                DockIndicatorKind.TrayHidden => _hovered ? 1.0 : 0.96,
                DockIndicatorKind.Foreground => 1.02,
                _ => 1.0,
            };
        var glyphOpacity = isMusic
            ? 1.0
            : kind switch
            {
                DockIndicatorKind.None => _hovered ? 1.0 : 0.84,
                DockIndicatorKind.TrayHidden => _hovered ? 1.0 : 0.92,
                _ => 1.0,
            };

        var glyphDuration = animate ? 160 : 0;
        AnimateDouble(IconStateScale, ScaleTransform.ScaleXProperty, glyphScale, glyphDuration);
        AnimateDouble(IconStateScale, ScaleTransform.ScaleYProperty, glyphScale, glyphDuration);

        if (kind == DockIndicatorKind.ColdStarting)
        {
            PrimaryPill.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            PrimaryPill.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
            PrimaryPill.BorderThickness = new Thickness(0.8);
            PrimaryPill.CornerRadius = new CornerRadius(2);
            SetBarDimensions(PrimaryPill, length: 7.0, thickness: 3.5, vertical, animate);
            StartPulseAnimation();
            HideSecondaryDot();
            return;
        }

        StopPulseAnimation();
        AnimateDouble(IconGlyph, OpacityProperty, glyphOpacity, glyphDuration);

        if (kind == DockIndicatorKind.None)
        {
            AnimateDouble(PrimaryPill, OpacityProperty, 0.0, animate ? 140 : 0);
            AnimateDouble(PrimaryPill, WidthProperty, 0.0, animate ? 140 : 0);
            AnimateDouble(PrimaryPill, HeightProperty, 0.0, animate ? 140 : 0);
            HideSecondaryDot();
            return;
        }

        if (kind == DockIndicatorKind.TrayHidden)
        {
            PrimaryPill.Background = Brushes.Transparent;
            PrimaryPill.SetResourceReference(Border.BorderBrushProperty, "TextSecondaryBrush");
            PrimaryPill.BorderThickness = new Thickness(1.4);
            PrimaryPill.CornerRadius = new CornerRadius(3);
            AnimateDouble(PrimaryPill, WidthProperty, 6.0, animate ? 150 : 0);
            AnimateDouble(PrimaryPill, HeightProperty, 6.0, animate ? 150 : 0);
            AnimateDouble(PrimaryPill, OpacityProperty, 0.9, animate ? 150 : 0);
            HideSecondaryDot();
            return;
        }

        PrimaryPill.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        PrimaryPill.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        PrimaryPill.BorderThickness = new Thickness(0.8);
        PrimaryPill.CornerRadius = new CornerRadius(2);

        var multiWindow = (item?.WindowCount ?? 0) >= 2;
        if (kind == DockIndicatorKind.Foreground)
        {
            var pillLength = multiWindow ? 12.0 : 16.0;
            SetBarDimensions(PrimaryPill, pillLength, thickness: 3.5, vertical, animate);
            AnimateDouble(PrimaryPill, OpacityProperty, 1.0, animate ? 150 : 0);

            if (multiWindow)
            {
                ShowSecondaryDot(vertical, animate, opacity: 0.95);
            }
            else
            {
                HideSecondaryDot();
            }

            return;
        }

        if (kind == DockIndicatorKind.MultiWindow)
        {
            SetBarDimensions(PrimaryPill, length: 4.5, thickness: 3.5, vertical, animate);
            AnimateDouble(PrimaryPill, OpacityProperty, 0.92, animate ? 150 : 0);
            ShowSecondaryDot(vertical, animate, opacity: 0.92);
            return;
        }

        // Open（单窗口后台或最小化）
        SetBarDimensions(PrimaryPill, length: 6.0, thickness: 3.5, vertical, animate);
        AnimateDouble(PrimaryPill, OpacityProperty, 0.9, animate ? 150 : 0);
        HideSecondaryDot();
    }

    private void ShowSecondaryDot(bool vertical, bool animate, double opacity)
    {
        SecondaryDot.Visibility = Visibility.Visible;
        SecondaryDot.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        SecondaryDot.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        SecondaryDot.BorderThickness = new Thickness(0.8);
        SecondaryDot.CornerRadius = new CornerRadius(2);
        SecondaryDot.Margin = vertical ? new Thickness(0, 2, 0, 0) : new Thickness(2, 0, 0, 0);
        SetBarDimensions(SecondaryDot, length: 4.0, thickness: 3.5, vertical, animate);
        AnimateDouble(SecondaryDot, OpacityProperty, opacity, animate ? 150 : 0);
    }

    private void HideSecondaryDot()
    {
        if (SecondaryDot.Visibility != Visibility.Visible)
        {
            return;
        }

        SecondaryDot.BeginAnimation(OpacityProperty, null);
        SecondaryDot.BeginAnimation(WidthProperty, null);
        SecondaryDot.BeginAnimation(HeightProperty, null);
        SecondaryDot.Opacity = 0;
        SecondaryDot.Width = 0;
        SecondaryDot.Height = 0;
        SecondaryDot.Visibility = Visibility.Collapsed;
    }

    private static void SetBarDimensions(FrameworkElement element, double length, double thickness, bool vertical, bool animate)
    {
        var durationMs = animate ? 150 : 0;
        var width = vertical ? thickness : length;
        var height = vertical ? length : thickness;
        AnimateDouble(element, WidthProperty, width, durationMs);
        AnimateDouble(element, HeightProperty, height, durationMs);
    }

    private void StartPulseAnimation()
    {
        if (_isPulsing)
        {
            return;
        }

        _isPulsing = true;
        var pillPulse = new DoubleAnimation(0.28, 1.0, TimeSpan.FromMilliseconds(420))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        PrimaryPill.BeginAnimation(OpacityProperty, pillPulse);

        var iconPulse = new DoubleAnimation(0.72, 1.0, TimeSpan.FromMilliseconds(420))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        IconGlyph.BeginAnimation(OpacityProperty, iconPulse);
    }

    private void StopPulseAnimation()
    {
        if (!_isPulsing)
        {
            return;
        }

        _isPulsing = false;
        PrimaryPill.BeginAnimation(OpacityProperty, null);
        IconGlyph.BeginAnimation(OpacityProperty, null);
    }

    private static void AnimateDouble<T>(T element, DependencyProperty property, double target, int durationMs)
        where T : DependencyObject, IAnimatable
    {
        if (durationMs <= 0)
        {
            element.BeginAnimation(property, null);
            element.SetValue(property, target);
            return;
        }

        var animation = new DoubleAnimation(target, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        element.BeginAnimation(property, animation);
    }

    /// <summary>悬停状态变化事件。</summary>
    public event RoutedEventHandler HoverChanged
    {
        add => AddHandler(HoverChangedEvent, value);
        remove => RemoveHandler(HoverChangedEvent, value);
    }

    /// <summary>
    /// 硬复位：丢掉动画时钟、缩回原尺寸、悬停/按下状态一起清掉。
    /// 拖动结束、Dock 收起这类「指针状态已经不可信」的场合用它；
    /// 之后由窗口按指针位置重新下发 <see cref="SetHovered"/>。
    /// </summary>
    public void ResetHoverScale()
    {
        _hovered = false;
        _pressed = false;
        IsPointerOver = false;
        _glyphScale = new ScaleTransform(1, 1);
        GlyphButton.RenderTransform = _glyphScale;
        UpdateIndicatorVisual(animate: false);
    }
}
