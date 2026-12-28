using System.Windows;
using DeskMate.App.Views;
using DeskMate.Core.Interfaces;
using DeskMate.Core.Models;

namespace DeskMate.App.Services;

/// <summary>
/// 便签应用管理器：统一管理多张便签窗口的生命周期（类似独立应用）。
/// <para>
/// 支持：单击 Dock 打开/恢复/置前或收纳隐藏、双击 Dock 新建一张便签、
/// 单张便签最小化隐藏到 Dock、置顶、关闭以及持久化恢复。
/// </para>
/// </summary>
public sealed class StickyNoteManager
{
    private const double CascadeStep = 28;
    private const double ScreenMargin = 22;

    private readonly IConfigService _config;
    private readonly IAiPolishService _aiPolish;
    private readonly ToastService _toast;
    private readonly Dictionary<string, StickyNoteWindow> _windows = new(StringComparer.OrdinalIgnoreCase);

    private bool _initialized;
    private bool _syncingConfig;

    /// <summary>打开设置页的回调（由 AppShell 注入，供未配置 AI Key 时直达设置）。</summary>
    public Action? OpenSettingsRequested { get; set; }

    /// <summary>便签数量或可见/隐藏状态变化时触发，供 Dock 指示点与托盘菜单刷新。</summary>
    public event EventHandler? StateChanged;

    /// <summary>构造便签管理器。</summary>
    public StickyNoteManager(IConfigService config, IAiPolishService aiPolish, ToastService toast)
    {
        _config = config;
        _aiPolish = aiPolish;
        _toast = toast;
    }

    /// <summary>当前保存的便签总数。</summary>
    public int TotalCount => _config.Current.StickyNotes.Count;

    /// <summary>当前在桌面上可见的便签数量。</summary>
    public int VisibleCount => _windows.Values.Count(w => w.IsVisible);

    /// <summary>当前有便签处于隐藏/最小化到 Dock 状态。</summary>
    public bool HasHiddenNotes => _config.Current.StickyNotes.Any(n => n.IsHidden);

    /// <summary>启动时初始化：迁移旧版单便签数据并按配置恢复可见便签。</summary>
    public void Initialize()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        MigrateLegacyNoteIfNeeded();

        if (_config.Current.StickyNoteEnabled)
        {
            var toShow = _config.Current.StickyNotes.Where(n => !n.IsHidden).ToList();
            if (toShow.Count == 0 && _config.Current.StickyNotes.Count > 0)
            {
                toShow.Add(_config.Current.StickyNotes[0]);
                toShow[0].IsHidden = false;
            }

            foreach (var note in toShow)
            {
                ShowNoteWindow(note, activate: false);
            }
        }

        RaiseStateChanged();
    }

    /// <summary>由 AppShell 在配置变更时调用，同步外部开关（设置页/托盘菜单）。</summary>
    public void SyncFromConfig()
    {
        if (_syncingConfig)
        {
            return;
        }

        if (!_initialized)
        {
            Initialize();
            return;
        }

        if (_config.Current.StickyNoteEnabled && VisibleCount == 0)
        {
            _ = ShowAllAsync(activate: true);
        }
        else if (!_config.Current.StickyNoteEnabled && VisibleCount > 0)
        {
            _ = HideAllAsync();
        }
    }

    /// <summary>
    /// Dock 单击行为（模拟应用图标）：
    /// 1) 还没有便签 -> 新建并打开；
    /// 2) 有便签被隐藏/最小化 -> 全部恢复显示并激活；
    /// 3) 全部可见且当前正在前台 -> 全部隐藏到 Dock；
    /// 4) 全部可见但在后台 -> 全部提到前台并激活。
    /// </summary>
    public async Task HandleDockClickAsync()
    {
        EnsureInitialized();

        var notes = _config.Current.StickyNotes;
        if (notes.Count == 0)
        {
            await CreateNewNoteAsync();
            return;
        }

        var visibleWindows = _windows.Values.Where(w => w.IsVisible).ToList();
        var hasHidden = notes.Any(n => n.IsHidden) || visibleWindows.Count < notes.Count;

        if (hasHidden)
        {
            await ShowAllAsync(activate: true);
            return;
        }

        if (visibleWindows.Any(w => w.IsActive))
        {
            await HideAllAsync();
            return;
        }

        // 所有便签都可见但在其他窗口后面：全部提到前台
        StickyNoteWindow? last = null;
        foreach (var note in notes)
        {
            last = ShowNoteWindow(note, activate: false);
        }

        last?.BringToFrontAndFocus();
        RaiseStateChanged();
    }

    /// <summary>
    /// Dock 双击（或右键新建）：额外新建并打开一张新便签，位置自动错开。
    /// </summary>
    public async Task CreateNewNoteAsync()
    {
        EnsureInitialized();

        var work = SystemParameters.WorkArea;
        var notes = _config.Current.StickyNotes;

        double left;
        double top;
        if (notes.Count == 0)
        {
            left = work.Right - 300 - ScreenMargin;
            top = work.Top + ScreenMargin;
        }
        else
        {
            var anchor = notes[^1];
            var baseLeft = anchor.Left ?? (work.Right - 300 - ScreenMargin);
            var baseTop = anchor.Top ?? (work.Top + ScreenMargin);
            left = baseLeft - CascadeStep;
            top = baseTop + CascadeStep;

            if (left < work.Left + ScreenMargin)
            {
                left = work.Right - 300 - ScreenMargin;
            }

            if (top + 280 > work.Bottom - ScreenMargin)
            {
                top = work.Top + ScreenMargin;
            }
        }

        var item = new StickyNoteItem
        {
            Left = Math.Round(left),
            Top = Math.Round(top),
            IsHidden = false,
        };

        notes.Add(item);
        var window = ShowNoteWindow(item, activate: true);
        window.BringToFrontAndFocus();

        await SaveStateAsync();
    }

    /// <summary>显示并恢复所有便签；如果没有便签则新建一张。</summary>
    public async Task ShowAllAsync(bool activate = true)
    {
        EnsureInitialized();

        var notes = _config.Current.StickyNotes;
        if (notes.Count == 0)
        {
            await CreateNewNoteAsync();
            return;
        }

        StickyNoteWindow? last = null;
        foreach (var note in notes)
        {
            note.IsHidden = false;
            last = ShowNoteWindow(note, activate: false);
        }

        if (activate)
        {
            last?.BringToFrontAndFocus();
        }

        await SaveStateAsync();
    }

    /// <summary>将所有便签隐藏/收纳到 Dock 栏。</summary>
    public async Task HideAllAsync()
    {
        EnsureInitialized();

        foreach (var note in _config.Current.StickyNotes)
        {
            note.IsHidden = true;
        }

        foreach (var window in _windows.Values)
        {
            if (window.IsVisible)
            {
                window.Hide();
            }
        }

        await SaveStateAsync();
    }

    /// <summary>将单张便签最小化/隐藏到 Dock。</summary>
    public async Task MinimizeNoteAsync(StickyNoteItem item)
    {
        item.IsHidden = true;
        if (_windows.TryGetValue(item.Id, out var window) && window.IsVisible)
        {
            window.Hide();
        }

        await SaveStateAsync();
    }

    /// <summary>
    /// 关闭单张便签：直接移除该便签并真正关闭其窗口（不再伪装成隐藏/最小化）。
    /// 若关闭前包含正文内容，则弹出非模态「撤销」提示以便误点时一键恢复。
    /// </summary>
    public async Task CloseNoteAsync(StickyNoteItem item, bool windowAlreadyClosing = false)
    {
        var notes = _config.Current.StickyNotes;
        var index = notes.FindIndex(n => string.Equals(n.Id, item.Id, StringComparison.OrdinalIgnoreCase));
        var hadContent = !string.IsNullOrWhiteSpace(item.Content) || item.TodoItems.Count > 0;
        var snapshot = hadContent
            ? new StickyNoteItem
            {
                Id = item.Id,
                Content = item.Content,
                Left = item.Left,
                Top = item.Top,
                Width = item.Width,
                Height = item.Height,
                FontSize = item.FontSize,
                IsPinned = item.IsPinned,
                IsHidden = false,
                ColorKey = item.ColorKey,
                IsTodoMode = item.IsTodoMode,
                TodoItems = item.TodoItems.Select(t => new StickyTodoItem
                {
                    Id = t.Id,
                    Text = t.Text,
                    Priority = t.Priority,
                    IsDone = t.IsDone,
                }).ToList(),
            }
            : null;

        notes.RemoveAll(n => string.Equals(n.Id, item.Id, StringComparison.OrdinalIgnoreCase));
        if (_windows.TryGetValue(item.Id, out var window))
        {
            _windows.Remove(item.Id);
            if (!windowAlreadyClosing)
            {
                window.CloseFromShell();
            }
        }

        await SaveStateAsync();

        if (snapshot is not null)
        {
            var insertIndex = index >= 0 ? index : notes.Count;
            _toast.Show("已关闭便签", ToastKind.Info, "撤销", () => _ = RestoreNoteAsync(snapshot, insertIndex));
        }
    }

    private async Task RestoreNoteAsync(StickyNoteItem snapshot, int insertIndex)
    {
        EnsureInitialized();

        var notes = _config.Current.StickyNotes;
        if (notes.Any(n => string.Equals(n.Id, snapshot.Id, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        snapshot.IsHidden = false;
        notes.Insert(Math.Clamp(insertIndex, 0, notes.Count), snapshot);

        var window = ShowNoteWindow(snapshot, activate: true);
        window.BringToFrontAndFocus();

        await SaveStateAsync();
    }

    /// <summary>保存单张便签的改动（文字/位置/尺寸/置顶）。</summary>
    public Task SaveNoteChangeAsync() => SaveStateAsync(notifyStateChanged: false);

    /// <summary>打开设置页（供便签内点击配置 AI 使用）。</summary>
    public void RequestOpenSettings() => OpenSettingsRequested?.Invoke();

    /// <summary>退出程序时真关全部便签窗口。</summary>
    public void CloseAllFromShell()
    {
        foreach (var window in _windows.Values.ToList())
        {
            window.CloseFromShell();
        }

        _windows.Clear();
    }

    private StickyNoteWindow ShowNoteWindow(StickyNoteItem item, bool activate)
    {
        if (!_windows.TryGetValue(item.Id, out var window))
        {
            window = new StickyNoteWindow(item, this, _aiPolish, _toast);
            _windows[item.Id] = window;
        }

        window.ShowNote(activate);
        return window;
    }

    private void EnsureInitialized()
    {
        if (!_initialized)
        {
            Initialize();
        }
    }

    private void MigrateLegacyNoteIfNeeded()
    {
        var current = _config.Current;
        if (current.StickyNotes.Count > 0)
        {
            return;
        }

        if (!string.IsNullOrEmpty(current.StickyNoteText) || current.StickyNoteEnabled)
        {
            current.StickyNotes.Add(new StickyNoteItem
            {
                Content = current.StickyNoteText ?? string.Empty,
                Left = current.StickyNoteLeft,
                Top = current.StickyNoteTop,
                IsPinned = current.StickyNotePinned,
                IsHidden = !current.StickyNoteEnabled,
            });
        }
    }

    private async Task SaveStateAsync(bool notifyStateChanged = true)
    {
        _syncingConfig = true;
        try
        {
            var current = _config.Current;
            current.StickyNoteEnabled = VisibleCount > 0;
            if (current.StickyNotes.Count > 0)
            {
                // 同步第一张便签到旧字段，保证配置降级兼容
                var first = current.StickyNotes[0];
                current.StickyNoteText = first.Content;
                current.StickyNoteLeft = first.Left;
                current.StickyNoteTop = first.Top;
                current.StickyNotePinned = first.IsPinned;
            }
            else
            {
                // 全部关闭后清空旧字段，避免下次启动误触发旧版数据迁移把已关闭便签复活
                current.StickyNoteText = string.Empty;
                current.StickyNoteLeft = null;
                current.StickyNoteTop = null;
                current.StickyNotePinned = false;
            }

            await _config.SaveAsync();
        }
        finally
        {
            _syncingConfig = false;
        }

        if (notifyStateChanged)
        {
            RaiseStateChanged();
        }
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);
}
