namespace DeskMate.Core.Models;

/// <summary>便签待办事项的优先级等级。</summary>
public enum StickyTodoPriority
{
    /// <summary>高优先级（紧急/重要，红色）。</summary>
    High = 0,

    /// <summary>中优先级（普通待办，橙色）。</summary>
    Medium = 1,

    /// <summary>低优先级（不急/随手记，蓝色）。</summary>
    Low = 2,
}

/// <summary>单条便签待办事项。</summary>
public class StickyTodoItem
{
    /// <summary>唯一标识。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>待办内容。</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>优先级等级。</summary>
    public StickyTodoPriority Priority { get; set; } = StickyTodoPriority.Medium;

    /// <summary>是否已完成。</summary>
    public bool IsDone { get; set; } = false;
}

/// <summary>
/// 单张桌面便签的持久化数据。
/// </summary>
public class StickyNoteItem
{
    /// <summary>便签唯一标识。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>便签正文内容。</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>窗口左上角 X（DIP）。</summary>
    public double? Left { get; set; }

    /// <summary>窗口左上角 Y（DIP）。</summary>
    public double? Top { get; set; }

    /// <summary>窗口宽度（DIP）。</summary>
    public double Width { get; set; } = 300;

    /// <summary>窗口高度（DIP）。</summary>
    public double Height { get; set; } = 280;

    /// <summary>便签正文字号（DIP），支持 Ctrl + 滚轮缩放。</summary>
    public double FontSize { get; set; } = 13;

    /// <summary>是否置顶显示。</summary>
    public bool IsPinned { get; set; } = false;

    /// <summary>是否隐藏/最小化到 Dock。</summary>
    public bool IsHidden { get; set; } = false;

    /// <summary>便签背景配色键（空串跟随主题；可选 yellow / blue / green / pink）。</summary>
    public string ColorKey { get; set; } = string.Empty;

    /// <summary>是否处于分级待办清单模式。</summary>
    public bool IsTodoMode { get; set; } = false;

    /// <summary>分级待办条目列表。</summary>
    public List<StickyTodoItem> TodoItems { get; set; } = new();
}
