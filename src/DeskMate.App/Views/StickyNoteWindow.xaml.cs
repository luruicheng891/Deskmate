using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using DeskMate.App.Services;
using DeskMate.Core.Interfaces;
using DeskMate.Core.Models;
using DeskMate.Interop;

namespace DeskMate.App.Views;

/// <summary>
/// 单张便签窗口：像独立应用一样支持置顶、最小化隐藏到 Dock、多开、AI 文本润色与一键撤销。
/// </summary>
public partial class StickyNoteWindow : Window
{
    private const double ScreenMargin = 22;
    private const double MaxNoteWidth = 900;
    private const double MaxNoteHeight = 800;
    private const double MinNoteFontSize = 10;
    private const double MaxNoteFontSize = 32;
    private const double DefaultNoteFontSize = 13;

    private enum ResizeCorner
    {
        None,
        BottomLeft,
        BottomRight,
    }

    private readonly StickyNoteItem _item;
    private readonly StickyNoteManager _manager;
    private readonly IAiPolishService _aiPolish;
    private readonly ToastService _toast;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _fontHintTimer;
    private readonly DispatcherTimer _desktopGuardTimer;
    private readonly DesktopOrderWatcher _desktopOrder = new();

    private bool _placementApplied;
    private bool _loading;
    private bool _closingFromShell;
    private bool _polishing;
    private string? _textBeforePolish;
    private List<StickyTodoItem>? _todosBeforePolish;
    private CancellationTokenSource? _polishCts;

    private readonly ObservableCollection<TodoRowViewModel> _todoRows = new();
    private StickyTodoPriority _newTodoPriority = StickyTodoPriority.Medium;
    private TodoRowViewModel? _contextTodoRow;

    private ResizeCorner _resizeCorner;
    private WindowInterop.WinPoint _resizeStartCursor;
    private DpiScale _resizeDpi;
    private double _resizeStartRight;
    private double _resizeStartWidth;
    private double _resizeStartHeight;

    /// <summary>构造便签窗口。</summary>
    public StickyNoteWindow(
        StickyNoteItem item,
        StickyNoteManager manager,
        IAiPolishService aiPolish,
        ToastService toast)
    {
        InitializeComponent();
        _item = item;
        _manager = manager;
        _aiPolish = aiPolish;
        _toast = toast;

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _saveTimer.Tick += async (_, _) =>
        {
            _saveTimer.Stop();
            await _manager.SaveNoteChangeAsync();
        };

        _fontHintTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
        _fontHintTimer.Tick += (_, _) =>
        {
            _fontHintTimer.Stop();
            FontSizeHintText.Visibility = Visibility.Collapsed;
        };

        _desktopGuardTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        _desktopGuardTimer.Tick += (_, _) =>
        {
            if (!IsVisible)
            {
                return;
            }

            if (_item.IsPinned)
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

        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                _desktopGuardTimer.Stop();
                _desktopOrder.Stop();
            }
            else
            {
                ApplyLayer();
            }
        };

        SizeChanged += OnWindowSizeChanged;
        TodoListHost.ItemsSource = _todoRows;
        LoadFromItem();
    }

    /// <summary>对应的便签数据项。</summary>
    public StickyNoteItem Item => _item;

    /// <summary>显示便签窗口，并可选激活到前台。</summary>
    public void ShowNote(bool activate)
    {
        ApplyPlacement();
        ApplyPinState();

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        ApplyLayer();

        if (activate)
        {
            BringToFrontAndFocus();
        }
    }

    /// <summary>将窗口提到前台并聚焦编辑框。</summary>
    public void BringToFrontAndFocus()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        // 未置顶时用一次瞬时 Topmost 翻转，确保从后台可靠浮到最前面
        if (!Topmost)
        {
            Topmost = true;
            Topmost = false;
        }

        Activate();
        NoteBox.Focus();
        NoteBox.CaretIndex = NoteBox.Text.Length;
    }

    /// <summary>退出程序或管理器移除时真关。</summary>
    public void CloseFromShell()
    {
        _closingFromShell = true;
        _saveTimer.Stop();
        _fontHintTimer.Stop();
        _desktopGuardTimer.Stop();
        _desktopOrder.Stop();
        WindowInterop.ClearDesktopOwner(new WindowInteropHelper(this).Handle);
        _polishCts?.Cancel();
        _polishCts?.Dispose();
        _polishCts = null;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_closingFromShell)
        {
            // Alt+F4 等外部关闭直接走管理器移除与收尾，避免重入调用 Close() 抛异常
            _closingFromShell = true;
            _saveTimer.Stop();
            _fontHintTimer.Stop();
            _desktopGuardTimer.Stop();
            _desktopOrder.Stop();
            WindowInterop.ClearDesktopOwner(new WindowInteropHelper(this).Handle);
            _polishCts?.Cancel();
            _polishCts?.Dispose();
            _polishCts = null;
            _ = _manager.CloseNoteAsync(_item, windowAlreadyClosing: true);
        }

        base.OnClosing(e);
    }

    private static readonly string[] ColorOrder = ["", "yellow", "blue", "green", "pink"];

    private void LoadFromItem()
    {
        _loading = true;
        try
        {
            Width = Math.Clamp(_item.Width, MinWidth, 900);
            Height = Math.Clamp(_item.Height, MinHeight, 800);
            var fontSize = _item.FontSize > 0 ? _item.FontSize : DefaultNoteFontSize;
            NoteBox.FontSize = Math.Clamp(fontSize, MinNoteFontSize, MaxNoteFontSize);
            NoteBox.Text = _item.Content ?? string.Empty;
            PlaceholderText.Visibility = string.IsNullOrEmpty(NoteBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            ApplyNoteColor();
            ApplyTodoModeVisual();
            RefreshTodoRows();
            UpdateWordCount();
            ApplyPinState();
        }
        finally
        {
            _loading = false;
        }
    }

    private void ApplyNoteColor()
    {
        var key = (_item.ColorKey ?? string.Empty).Trim().ToLowerInvariant();
        if (key.Length == 0)
        {
            ShadowBorder.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            ShadowBorder.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
            CardBorder.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            CardBorder.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
            TitleText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimaryBrush");
            NoteBox.SetResourceReference(System.Windows.Controls.TextBox.ForegroundProperty, "TextPrimaryBrush");
            NoteBox.SetResourceReference(System.Windows.Controls.TextBox.CaretBrushProperty, "TextPrimaryBrush");
            PlaceholderText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
            if (_item.IsTodoMode)
            {
                RefreshTodoRows();
            }
            return;
        }

        var (bgHex, borderHex, fgHex) = key switch
        {
            "yellow" => ("#FEF9C3", "#FDE047", "#422006"),
            "blue" => ("#E0F2FE", "#BAE6FD", "#0C4A6E"),
            "green" => ("#DCFCE7", "#BBF7D0", "#14532D"),
            "pink" => ("#FCE7F3", "#FBCFE8", "#831843"),
            _ => ("#FEF9C3", "#FDE047", "#422006"),
        };

        var bg = new SolidColorBrush((Color)ColorConverter.ConvertFromString(bgHex));
        var border = new SolidColorBrush((Color)ColorConverter.ConvertFromString(borderHex));
        var fg = new SolidColorBrush((Color)ColorConverter.ConvertFromString(fgHex));
        bg.Freeze();
        border.Freeze();
        fg.Freeze();

        ShadowBorder.Background = bg;
        ShadowBorder.BorderBrush = border;
        CardBorder.Background = bg;
        CardBorder.BorderBrush = border;
        TitleText.Foreground = fg;
        NoteBox.Foreground = fg;
        NoteBox.CaretBrush = fg;
        PlaceholderText.Foreground = fg;
        if (_item.IsTodoMode)
        {
            RefreshTodoRows();
        }
    }

    private async void OnColorDotClick(object sender, RoutedEventArgs e)
    {
        var idx = Array.IndexOf(ColorOrder, (_item.ColorKey ?? string.Empty).ToLowerInvariant());
        _item.ColorKey = ColorOrder[(idx + 1) % ColorOrder.Length];
        ApplyNoteColor();
        await _manager.SaveNoteChangeAsync();
    }

    private void OnColorDotRightClick(object sender, MouseButtonEventArgs e)
    {
        if (ColorDotButton.ContextMenu is { } menu)
        {
            menu.PlacementTarget = ColorDotButton;
            menu.IsOpen = true;
            e.Handled = true;
        }
    }

    private async void OnSelectColorClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string colorKey })
        {
            _item.ColorKey = colorKey;
            ApplyNoteColor();
            await _manager.SaveNoteChangeAsync();
        }
    }

    private void ApplyPlacement()
    {
        if (_placementApplied)
        {
            return;
        }

        var work = SystemParameters.WorkArea;
        var left = _item.Left ?? (work.Right - Width - ScreenMargin);
        var top = _item.Top ?? (work.Top + ScreenMargin);

        Left = Math.Round(Math.Clamp(left, work.Left + 4, Math.Max(work.Left + 4, work.Right - Width - 4)));
        Top = Math.Round(Math.Clamp(top, work.Top + 4, Math.Max(work.Top + 4, work.Bottom - Height - 4)));
        _placementApplied = true;
    }

    private void ApplyPinState()
    {
        PinButton.Content = _item.IsPinned ? "\uE840" : "\uE718";
        PinButton.ToolTip = _item.IsPinned ? "已置顶，点击取消置顶" : "置顶显示在所有窗口前方";
        PinButton.SetResourceReference(ForegroundProperty, _item.IsPinned ? "AccentBrush" : "TextSecondaryBrush");
        ApplyLayer();
    }

    /// <summary>
    /// 同步便签的桌面层/置顶层：未置顶时将桌面图标宿主设为 Owner，
    /// 确保按 Win+D /「显示桌面」回到桌面瞬间便签直接可见，无需再点鼠标。
    /// </summary>
    private void ApplyLayer()
    {
        if (!IsVisible)
        {
            Topmost = _item.IsPinned;
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (_item.IsPinned)
        {
            _desktopOrder.Stop();
            if (hwnd != IntPtr.Zero)
            {
                WindowInterop.ClearDesktopOwner(hwnd);
            }

            Topmost = true;
            KeepPinned();
            _desktopGuardTimer.Start();
            return;
        }

        Topmost = false;
        EnsureAboveDesktop();
        _desktopGuardTimer.Start();
        _desktopOrder.Start(EnsureAboveDesktop);
    }

    private void EnsureAboveDesktop()
    {
        if (!IsVisible || _item.IsPinned)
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
        if (!IsVisible || !_item.IsPinned)
        {
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            WindowInterop.SetTopmost(hwnd, true);
        }
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_loading || !IsVisible)
        {
            return;
        }

        _item.Width = Math.Round(ActualWidth);
        _item.Height = Math.Round(ActualHeight);
        ScheduleSave();
    }

    private void OnDragArea(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        // 如果点在标题栏右侧的按钮上，不拦截
        if (e.OriginalSource is DependencyObject source && FindAncestorButton(source) is not null)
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

        _item.Left = Math.Round(Left);
        _item.Top = Math.Round(Top);
        _ = _manager.SaveNoteChangeAsync();
    }

    private void OnBottomLeftResizeDown(object sender, MouseButtonEventArgs e)
        => BeginResize(sender as UIElement, ResizeCorner.BottomLeft, e);

    private void OnBottomRightResizeDown(object sender, MouseButtonEventArgs e)
        => BeginResize(sender as UIElement, ResizeCorner.BottomRight, e);

    private void BeginResize(UIElement? handle, ResizeCorner corner, MouseButtonEventArgs e)
    {
        if (handle is null || e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        if (!WindowInterop.TryGetCursorPhysicalPosition(out var cursor))
        {
            return;
        }

        _resizeCorner = corner;
        _resizeStartCursor = cursor;
        _resizeDpi = VisualTreeHelper.GetDpi(this);
        _resizeStartWidth = ActualWidth > 0 ? ActualWidth : Width;
        _resizeStartHeight = ActualHeight > 0 ? ActualHeight : Height;
        _resizeStartRight = Left + _resizeStartWidth;

        handle.CaptureMouse();
        e.Handled = true;
    }

    private void OnResizeMouseMove(object sender, MouseEventArgs e)
    {
        if (_resizeCorner == ResizeCorner.None)
        {
            return;
        }

        if (!WindowInterop.TryGetCursorPhysicalPosition(out var cursor))
        {
            return;
        }

        var dx = (cursor.X - _resizeStartCursor.X) / Math.Max(_resizeDpi.DpiScaleX, 0.01);
        var dy = (cursor.Y - _resizeStartCursor.Y) / Math.Max(_resizeDpi.DpiScaleY, 0.01);

        var nextHeight = Math.Clamp(_resizeStartHeight + dy, MinHeight, MaxNoteHeight);
        if (_resizeCorner == ResizeCorner.BottomRight)
        {
            Width = Math.Round(Math.Clamp(_resizeStartWidth + dx, MinWidth, MaxNoteWidth));
            Height = Math.Round(nextHeight);
        }
        else if (_resizeCorner == ResizeCorner.BottomLeft)
        {
            var nextWidth = Math.Round(Math.Clamp(_resizeStartWidth - dx, MinWidth, MaxNoteWidth));
            Left = Math.Round(_resizeStartRight - nextWidth);
            Width = nextWidth;
            Height = Math.Round(nextHeight);
        }

        e.Handled = true;
    }

    private void OnResizeMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_resizeCorner == ResizeCorner.None)
        {
            return;
        }

        if (sender is UIElement handle && handle.IsMouseCaptured)
        {
            handle.ReleaseMouseCapture();
        }
        else
        {
            FinishResize();
        }

        e.Handled = true;
    }

    private void OnResizeLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_resizeCorner != ResizeCorner.None)
        {
            FinishResize();
        }
    }

    private void FinishResize()
    {
        _resizeCorner = ResizeCorner.None;
        _item.Left = Math.Round(Left);
        _item.Width = Math.Round(ActualWidth > 0 ? ActualWidth : Width);
        _item.Height = Math.Round(ActualHeight > 0 ? ActualHeight : Height);
        _ = _manager.SaveNoteChangeAsync();
    }

    private static Button? FindAncestorButton(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is Button button)
            {
                return button;
            }

            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void OnNoteTextChanged(object sender, TextChangedEventArgs e)
    {
        PlaceholderText.Visibility = string.IsNullOrEmpty(NoteBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        UpdateWordCount();
        if (_loading)
        {
            return;
        }

        _item.Content = NoteBox.Text;
        ScheduleSave();
    }

    private void OnNotePreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control)
        {
            return;
        }

        e.Handled = true;
        var step = e.Delta > 0 ? 1 : -1;
        var next = Math.Clamp(Math.Round(NoteBox.FontSize + step), MinNoteFontSize, MaxNoteFontSize);
        if (Math.Abs(next - NoteBox.FontSize) < 0.01)
        {
            ShowFontSizeHint(next);
            return;
        }

        NoteBox.FontSize = next;
        _item.FontSize = next;
        foreach (var row in _todoRows)
        {
            row.FontSize = next;
        }

        ShowFontSizeHint(next);
        UpdateWordCount();
        ScheduleSave();
    }

    private void UpdateWordCount()
    {
        if (_item.IsTodoMode)
        {
            var total = _item.TodoItems.Count;
            var done = _item.TodoItems.Count(t => t.IsDone);
            WordCountText.Text = total == 0 ? "0 项" : $"已完成 {done}/{total}";
            WordCountText.ToolTip = $"共 {total} 条待办（已完成 {done} 条）· 按 高→中→低→已完成 自动排序 · Ctrl+滚轮缩放字号（当前 {NoteBox.FontSize:0}px）";
            return;
        }

        var count = 0;
        var text = NoteBox.Text;
        if (!string.IsNullOrEmpty(text))
        {
            foreach (var ch in text)
            {
                if (!char.IsWhiteSpace(ch))
                {
                    count++;
                }
            }
        }

        WordCountText.Text = $"{count} 字";
        WordCountText.ToolTip = $"不含空白字符（共 {text.Length} 字符）· Ctrl+滚轮缩放字号（当前 {NoteBox.FontSize:0}px）";
    }

    private void ShowFontSizeHint(double size)
    {
        FontSizeHintText.Text = $"{size:0}px";
        FontSizeHintText.Visibility = Visibility.Visible;
        _fontHintTimer.Stop();
        _fontHintTimer.Start();
    }

    private void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private async void OnTogglePinClick(object sender, RoutedEventArgs e)
    {
        _item.IsPinned = !_item.IsPinned;
        ApplyPinState();
        await _manager.SaveNoteChangeAsync();
    }

    private async void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        await _manager.MinimizeNoteAsync(_item);
    }

    private async void OnNewNoteClick(object sender, RoutedEventArgs e)
    {
        await _manager.CreateNewNoteAsync();
    }

    private async void OnCloseClick(object sender, RoutedEventArgs e)
    {
        await _manager.CloseNoteAsync(_item);
    }

    // ==================== 分级待办清单 ====================

    private static readonly SolidColorBrush HighBrush = FreezeBrush("#EF4444");
    private static readonly SolidColorBrush HighBgBrush = FreezeBrush("#20EF4444");
    private static readonly SolidColorBrush MediumBrush = FreezeBrush("#F59E0B");
    private static readonly SolidColorBrush MediumBgBrush = FreezeBrush("#20F59E0B");
    private static readonly SolidColorBrush LowBrush = FreezeBrush("#3B82F6");
    private static readonly SolidColorBrush LowBgBrush = FreezeBrush("#203B82F6");
    private static readonly SolidColorBrush DoneBrush = FreezeBrush("#94A3B8");
    private static readonly SolidColorBrush DoneBgBrush = FreezeBrush("#1294A3B8");

    private static SolidColorBrush FreezeBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush BrushForPriority(StickyTodoPriority priority) => priority switch
    {
        StickyTodoPriority.High => HighBrush,
        StickyTodoPriority.Low => LowBrush,
        _ => MediumBrush,
    };

    private static StickyTodoPriority NextPriority(StickyTodoPriority current) => current switch
    {
        StickyTodoPriority.High => StickyTodoPriority.Medium,
        StickyTodoPriority.Medium => StickyTodoPriority.Low,
        _ => StickyTodoPriority.High,
    };

    private void ApplyTodoModeVisual()
    {
        var todoMode = _item.IsTodoMode;
        TextModeHost.Visibility = todoMode ? Visibility.Collapsed : Visibility.Visible;
        TodoModeHost.Visibility = todoMode ? Visibility.Visible : Visibility.Collapsed;

        TodoToggleButton.SetResourceReference(
            BackgroundProperty, todoMode ? "AccentSoftBrush" : "SurfaceHoverBrush");
        TodoToggleButton.SetResourceReference(
            ForegroundProperty, todoMode ? "AccentBrush" : "TextSecondaryBrush");

        UpdateNewTodoPriorityDot();
        UpdateWordCount();
    }

    private void UpdateNewTodoPriorityDot()
    {
        if (NewTodoPriorityButton.Template?.FindName("NewPriorityDot", NewTodoPriorityButton) is Ellipse dot)
        {
            dot.Fill = BrushForPriority(_newTodoPriority);
        }

        var label = _newTodoPriority switch
        {
            StickyTodoPriority.High => "高（红）",
            StickyTodoPriority.Low => "低（蓝）",
            _ => "中（橙）",
        };
        NewTodoPriorityButton.ToolTip = $"新待办默认优先级：{label}（点击切换）";
    }

    private async void OnToggleTodoModeClick(object sender, RoutedEventArgs e)
    {
        if (!_item.IsTodoMode)
        {
            // 进入待办模式：如果还没有待办条目且文本区有内容，自动按行转换
            if (_item.TodoItems.Count == 0 && !string.IsNullOrWhiteSpace(NoteBox.Text))
            {
                _item.TodoItems = ParseLinesToTodos(NoteBox.Text);
            }

            _item.IsTodoMode = true;
            ApplyTodoModeVisual();
            RefreshTodoRows();
            NewTodoBox.Focus();
        }
        else
        {
            // 退出待办模式：把待办项序列化回纯文本，不丢任何记录
            _item.IsTodoMode = false;
            var text = FormatTodosToText(_item.TodoItems);
            _loading = true;
            try
            {
                NoteBox.Text = text;
                PlaceholderText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
            }
            finally
            {
                _loading = false;
            }

            _item.Content = text;
            ApplyTodoModeVisual();
            NoteBox.Focus();
        }

        await _manager.SaveNoteChangeAsync();
    }

    private void RefreshTodoRows()
    {
        var sorted = _item.TodoItems
            .OrderBy(t => t.IsDone ? 1 : 0)
            .ThenBy(t => (int)t.Priority)
            .ToList();

        _item.TodoItems = sorted;
        _todoRows.Clear();

        var fontSize = NoteBox.FontSize > 0 ? NoteBox.FontSize : DefaultNoteFontSize;
        var hasCustomColor = !string.IsNullOrWhiteSpace(_item.ColorKey);
        var activeTextBrush = hasCustomColor
            ? NoteBox.Foreground
            : (TryFindResource("TextPrimaryBrush") as Brush ?? NoteBox.Foreground);

        foreach (var model in sorted)
        {
            _todoRows.Add(new TodoRowViewModel(model, fontSize, activeTextBrush));
        }

        TodoEmptyHint.Visibility = _todoRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateWordCount();
    }

    private void OnCycleNewTodoPriorityClick(object sender, RoutedEventArgs e)
    {
        _newTodoPriority = NextPriority(_newTodoPriority);
        UpdateNewTodoPriorityDot();
    }

    private void OnNewTodoBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        NewTodoPlaceholder.Visibility = string.IsNullOrEmpty(NewTodoBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnNewTodoBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        var text = NewTodoBox.Text.Trim();
        if (text.Length == 0)
        {
            return;
        }

        e.Handled = true;
        _item.TodoItems.Add(new StickyTodoItem
        {
            Text = text,
            Priority = _newTodoPriority,
            IsDone = false,
        });

        NewTodoBox.Text = string.Empty;
        RefreshTodoRows();
        await _manager.SaveNoteChangeAsync();
    }

    private async void OnToggleTodoDoneClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TodoRowViewModel row)
        {
            return;
        }

        row.Model.IsDone = !row.Model.IsDone;
        RefreshTodoRows();
        await _manager.SaveNoteChangeAsync();
    }

    private async void OnCycleTodoPriorityClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TodoRowViewModel row)
        {
            return;
        }

        row.Model.Priority = NextPriority(row.Model.Priority);
        RefreshTodoRows();
        await _manager.SaveNoteChangeAsync();
    }

    private void OnTodoRowRightClick(object sender, MouseButtonEventArgs e)
    {
        _contextTodoRow = (sender as FrameworkElement)?.DataContext as TodoRowViewModel;
    }

    private async void OnSetTodoPriorityMenuClick(object sender, RoutedEventArgs e)
    {
        if (_contextTodoRow is null || sender is not MenuItem { Tag: string tag })
        {
            return;
        }

        _contextTodoRow.Model.Priority = tag switch
        {
            "High" => StickyTodoPriority.High,
            "Low" => StickyTodoPriority.Low,
            _ => StickyTodoPriority.Medium,
        };
        RefreshTodoRows();
        await _manager.SaveNoteChangeAsync();
    }

    private async void OnDeleteTodoClick(object sender, RoutedEventArgs e)
    {
        var target = (sender as FrameworkElement)?.DataContext as TodoRowViewModel ?? _contextTodoRow;
        if (target is null)
        {
            return;
        }

        _item.TodoItems.Remove(target.Model);
        RefreshTodoRows();
        await _manager.SaveNoteChangeAsync();
    }

    private void OnTodoTextMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount >= 2 && (sender as FrameworkElement)?.DataContext is TodoRowViewModel row)
        {
            row.BeginEdit();
            e.Handled = true;
        }
    }

    private void OnTodoEditVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && sender is TextBox box)
        {
            box.Focus();
            box.CaretIndex = box.Text.Length;
        }
    }

    private async void OnTodoEditKeyDown(object sender, KeyEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TodoRowViewModel row)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await CommitTodoEditAsync(row);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            row.CancelEdit();
        }
    }

    private async void OnTodoEditLostFocus(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TodoRowViewModel row && row.IsEditing)
        {
            await CommitTodoEditAsync(row);
        }
    }

    private async Task CommitTodoEditAsync(TodoRowViewModel row)
    {
        var trimmed = (row.EditText ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            row.CancelEdit();
            return;
        }

        row.CommitEdit(trimmed);
        await _manager.SaveNoteChangeAsync();
    }

    private static List<StickyTodoItem> ParseLinesToTodos(string text)
    {
        var result = new List<StickyTodoItem>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var isDone = false;
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
            {
                line = line[2..].TrimStart();
            }

            if (line.StartsWith("[x]", StringComparison.OrdinalIgnoreCase))
            {
                isDone = true;
                line = line[3..].TrimStart();
            }
            else if (line.StartsWith("[ ]", StringComparison.Ordinal))
            {
                line = line[3..].TrimStart();
            }
            else if (line.StartsWith("☑", StringComparison.Ordinal))
            {
                isDone = true;
                line = line[1..].TrimStart();
            }
            else if (line.StartsWith("☐", StringComparison.Ordinal))
            {
                line = line[1..].TrimStart();
            }

            var priority = StickyTodoPriority.Medium;
            if (line.StartsWith("[!]", StringComparison.Ordinal) || line.StartsWith("[高]", StringComparison.Ordinal) || line.StartsWith("高：", StringComparison.Ordinal) || line.StartsWith("高:", StringComparison.Ordinal))
            {
                priority = StickyTodoPriority.High;
                line = line.StartsWith("[", StringComparison.Ordinal) ? line[3..].TrimStart() : line[2..].TrimStart();
            }
            else if (line.StartsWith("[~]", StringComparison.Ordinal) || line.StartsWith("[中]", StringComparison.Ordinal) || line.StartsWith("中：", StringComparison.Ordinal) || line.StartsWith("中:", StringComparison.Ordinal))
            {
                priority = StickyTodoPriority.Medium;
                line = line.StartsWith("[", StringComparison.Ordinal) ? line[3..].TrimStart() : line[2..].TrimStart();
            }
            else if (line.StartsWith("[-]", StringComparison.Ordinal) || line.StartsWith("[低]", StringComparison.Ordinal) || line.StartsWith("低：", StringComparison.Ordinal) || line.StartsWith("低:", StringComparison.Ordinal))
            {
                priority = StickyTodoPriority.Low;
                line = line.StartsWith("[", StringComparison.Ordinal) ? line[3..].TrimStart() : line[2..].TrimStart();
            }

            if (line.Length == 0)
            {
                continue;
            }

            result.Add(new StickyTodoItem
            {
                Text = line,
                Priority = priority,
                IsDone = isDone,
            });
        }

        return result;
    }

    private static string FormatTodosToText(IEnumerable<StickyTodoItem> items)
    {
        var lines = new List<string>();
        foreach (var item in items)
        {
            var check = item.IsDone ? "[x]" : "[ ]";
            var level = item.Priority switch
            {
                StickyTodoPriority.High => "[!] ",
                StickyTodoPriority.Low => "[-] ",
                _ => string.Empty,
            };
            lines.Add($"- {check} {level}{item.Text}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private sealed class TodoRowViewModel : INotifyPropertyChanged
    {
        private double _fontSize;
        private bool _isEditing;
        private string _editText = string.Empty;
        private readonly Brush _activeTextBrush;

        public TodoRowViewModel(StickyTodoItem model, double fontSize, Brush activeTextBrush)
        {
            Model = model;
            _fontSize = fontSize;
            _activeTextBrush = activeTextBrush;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public StickyTodoItem Model { get; }

        public string Text => Model.Text;

        public double FontSize
        {
            get => _fontSize;
            set
            {
                if (Math.Abs(_fontSize - value) < 0.01)
                {
                    return;
                }

                _fontSize = value;
                OnPropertyChanged();
            }
        }

        public bool IsEditing
        {
            get => _isEditing;
            private set
            {
                _isEditing = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayVisibility));
                OnPropertyChanged(nameof(EditVisibility));
            }
        }

        public string EditText
        {
            get => _editText;
            set
            {
                _editText = value;
                OnPropertyChanged();
            }
        }

        public Visibility DisplayVisibility => IsEditing ? Visibility.Collapsed : Visibility.Visible;
        public Visibility EditVisibility => IsEditing ? Visibility.Visible : Visibility.Collapsed;
        public Visibility CheckMarkVisibility => Model.IsDone ? Visibility.Visible : Visibility.Collapsed;

        public Brush LevelBrush => Model.IsDone ? DoneBrush : BrushForPriority(Model.Priority);
        public Brush CheckFillBrush => Model.IsDone ? DoneBrush : Brushes.Transparent;
        public Brush RowBackgroundBrush => Model.IsDone
            ? DoneBgBrush
            : Model.Priority switch
            {
                StickyTodoPriority.High => HighBgBrush,
                StickyTodoPriority.Low => LowBgBrush,
                _ => MediumBgBrush,
            };

        public Brush TextBrush => Model.IsDone ? DoneBrush : _activeTextBrush;
        public TextDecorationCollection? TextDecorations => Model.IsDone ? System.Windows.TextDecorations.Strikethrough : null;
        public double ContentOpacity => Model.IsDone ? 0.62 : 1.0;

        public string LevelTooltip => Model.Priority switch
        {
            StickyTodoPriority.High => "高优先级（红）· 点击切换为中",
            StickyTodoPriority.Low => "低优先级（蓝）· 点击切换为高",
            _ => "中优先级（橙）· 点击切换为低",
        };

        public void BeginEdit()
        {
            EditText = Model.Text;
            IsEditing = true;
        }

        public void CancelEdit() => IsEditing = false;

        public void CommitEdit(string newText)
        {
            Model.Text = newText;
            IsEditing = false;
            OnPropertyChanged(nameof(Text));
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    // ==================== AI 润色 ====================

    private async void OnAiPolishClick(object sender, RoutedEventArgs e)
        => await RunAiPolishAsync(AiPolishMode.Polish);

    private void OnAiPolishRightClick(object sender, MouseButtonEventArgs e)
    {
        if (AiPolishButton.ContextMenu is { } menu)
        {
            menu.PlacementTarget = AiPolishButton;
            menu.IsOpen = true;
            e.Handled = true;
        }
    }

    private async void OnAiModePolishClick(object sender, RoutedEventArgs e)
        => await RunAiPolishAsync(AiPolishMode.Polish);

    private async void OnAiModeConciseClick(object sender, RoutedEventArgs e)
        => await RunAiPolishAsync(AiPolishMode.Concise);

    private async void OnAiModeTodoClick(object sender, RoutedEventArgs e)
        => await RunAiPolishAsync(AiPolishMode.TodoList);

    private async void OnAiModeExpandClick(object sender, RoutedEventArgs e)
        => await RunAiPolishAsync(AiPolishMode.Expand);

    private void OnOpenAiSettingsClick(object sender, RoutedEventArgs e)
        => _manager.RequestOpenSettings();

    private void OnCancelAiClick(object sender, RoutedEventArgs e)
    {
        _polishCts?.Cancel();
    }

    private async void OnUndoAiClick(object sender, RoutedEventArgs e)
    {
        if (_todosBeforePolish is not null)
        {
            _item.TodoItems = _todosBeforePolish;
            _item.IsTodoMode = true;
            _todosBeforePolish = null;
            _textBeforePolish = null;
            ApplyTodoModeVisual();
            RefreshTodoRows();
            HideAiStatus();
            await _manager.SaveNoteChangeAsync();
            return;
        }

        if (_textBeforePolish is null)
        {
            return;
        }

        NoteBox.Text = _textBeforePolish;
        NoteBox.CaretIndex = NoteBox.Text.Length;
        _textBeforePolish = null;
        HideAiStatus();
    }

    private async Task RunAiPolishAsync(AiPolishMode mode)
    {
        if (_polishing)
        {
            return;
        }

        var original = _item.IsTodoMode
            ? FormatTodosToText(_item.TodoItems)
            : NoteBox.Text;
        if (string.IsNullOrWhiteSpace(original))
        {
            _toast.Info("先在便签里写点内容，再让 AI 润色吧。");
            return;
        }

        if (!_aiPolish.IsConfigured)
        {
            _toast.Show(
                "尚未配置 AI 润色接口，请先填写 API Key 与模型。",
                ToastKind.Warning,
                "去设置",
                () => _manager.RequestOpenSettings());
            return;
        }

        _polishing = true;
        _polishCts?.Cancel();
        _polishCts?.Dispose();
        _polishCts = new CancellationTokenSource();

        var modeLabel = mode switch
        {
            AiPolishMode.Concise => "精简提炼",
            AiPolishMode.TodoList => "整理待办",
            AiPolishMode.Expand => "扩写完善",
            _ => "润色优化",
        };

        AiPolishButton.IsEnabled = false;
        NoteBox.IsReadOnly = true;
        ShowAiProgress($"AI 正在{modeLabel}…");

        try
        {
            var result = await _aiPolish.PolishAsync(original, mode, _polishCts.Token);
            if (!result.Success)
            {
                HideAiStatus();
                if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
                {
                    _toast.Show(result.ErrorMessage, ToastKind.Warning);
                }

                return;
            }

            if (_item.IsTodoMode || mode == AiPolishMode.TodoList)
            {
                _todosBeforePolish = _item.TodoItems.Select(t => new StickyTodoItem
                {
                    Id = t.Id,
                    Text = t.Text,
                    Priority = t.Priority,
                    IsDone = t.IsDone,
                }).ToList();
                _textBeforePolish = original;

                _item.TodoItems = ParseLinesToTodos(result.Text);
                _item.IsTodoMode = true;
                ApplyTodoModeVisual();
                RefreshTodoRows();
                await _manager.SaveNoteChangeAsync();
            }
            else
            {
                _todosBeforePolish = null;
                _textBeforePolish = original;
                NoteBox.Text = result.Text;
                NoteBox.CaretIndex = NoteBox.Text.Length;
                _item.Content = result.Text;
                await _manager.SaveNoteChangeAsync();
            }

            ShowAiUndo($"已完成{modeLabel}");
        }
        finally
        {
            _polishing = false;
            AiPolishButton.IsEnabled = true;
            NoteBox.IsReadOnly = false;
        }
    }

    private void ShowAiProgress(string message)
    {
        AiStatusText.Text = message;
        AiCancelButton.Visibility = Visibility.Visible;
        AiUndoButton.Visibility = Visibility.Collapsed;
        AiStatusBar.Visibility = Visibility.Visible;
    }

    private void ShowAiUndo(string message)
    {
        AiStatusText.Text = message;
        AiCancelButton.Visibility = Visibility.Collapsed;
        AiUndoButton.Visibility = Visibility.Visible;
        AiStatusBar.Visibility = Visibility.Visible;
    }

    private void HideAiStatus()
    {
        AiStatusBar.Visibility = Visibility.Collapsed;
        AiCancelButton.Visibility = Visibility.Collapsed;
        AiUndoButton.Visibility = Visibility.Collapsed;
    }
}
