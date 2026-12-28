using System.Windows.Interop;
using DeskMate.Core.Interfaces;
using DeskMate.Interop;
using Microsoft.Extensions.Logging;

namespace DeskMate.Core.Services;

/// <summary>
/// 全局快捷键服务。真正的 P/Invoke 与 WM_HOTKEY 分发在 <see cref="HotkeyManager"/>，
/// 本类只负责把托盘隐藏窗口的 <see cref="HwndSource"/> 交出去并记录冲突原因。
/// </summary>
public sealed class HotkeyService : IHotkeyService, IDisposable
{
    private readonly ILogger<HotkeyService> _logger;

    /// <summary>本服务自己建的宿主（只有真的配了快捷键才会建）；托盘窗口接手时不重复建。</summary>
    private HwndSource? _host;

    /// <summary>构造快捷键服务。</summary>
    public HotkeyService(ILogger<HotkeyService> logger) => _logger = logger;

    /// <inheritdoc />
    public string? LastError { get; private set; }

    /// <summary>
    /// 确保有一个窗口接 WM_HOTKEY。没有任何快捷键要注册时不该建：
    /// 一个 0×0 的 <see cref="HwndSource"/> 也要付 WPF 首次创建 Win32 窗口的 ~200ms，
    /// 而它完全可以排到 Dock 出来以后再付。
    /// </summary>
    public void EnsureHost()
    {
        if (HotkeyManager.IsAttached)
        {
            return;
        }

        _host = new HwndSource(0, 0, 0, 0, 0, "DeskMate.HotkeyHost", IntPtr.Zero);
        AttachSource(_host);
    }

    /// <summary>
    /// 绑定快捷键宿主窗口。必须由有消息泵的 UI 线程调用，通常在建好托盘隐藏窗口后执行一次。
    /// </summary>
    public void AttachSource(HwndSource source)
    {
        HotkeyManager.Attach(source);
        _logger.LogInformation("快捷键宿主已就绪");
    }

    /// <inheritdoc />
    public bool Register(string hotkey, Action callback)
    {
        var ok = HotkeyManager.Register(hotkey, callback, out var error);
        LastError = error;

        if (ok)
        {
            _logger.LogInformation("全局快捷键 {Hotkey} 已注册", hotkey);
        }
        else
        {
            _logger.LogWarning("全局快捷键 {Hotkey} 注册失败：{Error}", hotkey, error);
        }

        return ok;
    }

    /// <inheritdoc />
    public void Unregister() => HotkeyManager.Unregister();

    /// <summary>释放自己建的宿主（容器释放时调用）。</summary>
    public void Dispose()
    {
        HotkeyManager.Detach();
        _host?.Dispose();
        _host = null;
    }
}
