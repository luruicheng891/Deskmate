namespace DeskMate.Core.Models;

/// <summary>
/// 一个正在运行、且有主窗口的应用。Dock 的运行区用它作为数据源。
/// </summary>
/// <param name="ExecutablePath">规范化的真实 exe 路径（长路径、大写盘符原样），同时用作去重键。</param>
/// <param name="DisplayName">显示名，取文件版本信息里的描述，取不到就用进程名。</param>
/// <param name="StartedAt">进程启动时间，用于稳定排序；受保护进程可能读不到。</param>
/// <param name="WindowCount">当前可见且可切换的顶层窗口总数（跨同路径进程累计）。</param>
/// <param name="IsForeground">该应用的某个窗口当前是否位于系统前台。</param>
/// <param name="AncestorPaths">直接父/祖父进程的可执行文件路径（最多两代），供启动器/子宿主进程归并到固定项。</param>
public sealed record RunningApp(
    string ExecutablePath,
    string DisplayName,
    DateTime? StartedAt,
    int WindowCount = 1,
    bool IsForeground = false,
    IReadOnlyList<string>? AncestorPaths = null);
