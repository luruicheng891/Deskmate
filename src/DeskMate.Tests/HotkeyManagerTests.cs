using DeskMate.Core.Models;
using DeskMate.Core.Services;
using DeskMate.Interop;
using Xunit;

namespace DeskMate.Tests;

public class HotkeyManagerTests
{
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;

    [Theory]
    [InlineData("Alt+Space", ModAlt, 0x20)]
    [InlineData("alt+space", ModAlt, 0x20)]
    [InlineData("Ctrl+Shift+D", ModControl | ModShift, 'D')]
    [InlineData("Ctrl+Alt+1", ModControl | ModAlt, '1')]
    [InlineData("Win+F12", ModWin, 0x7B)]
    [InlineData("Ctrl+Enter", ModControl, 0x0D)]
    [InlineData("  Ctrl  +  F5  ", ModControl, 0x74)]
    public void TryParse_AcceptsCommonForms(string hotkey, uint expectedModifiers, uint expectedVk)
    {
        Assert.True(HotkeyManager.TryParse(hotkey, out var modifiers, out var vk));
        Assert.Equal(expectedModifiers, modifiers);
        Assert.Equal(expectedVk, vk);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Space")]
    [InlineData("J")]
    [InlineData("Alt+Space+Enter")]
    [InlineData("Alt+中文")]
    [InlineData("Ctrl+@")]
    public void TryParse_RejectsInvalidForms(string? hotkey)
        => Assert.False(HotkeyManager.TryParse(hotkey, out _, out _));

    [Fact]
    public void TryParse_RequiresAtLeastOneModifier()
        => Assert.False(HotkeyManager.TryParse("A", out _, out _));

    /// <summary>
    /// 启动优化的回归：热键宿主改成了 App 自己建的裸 HwndSource（托盘窗口晚几百毫秒才建），
    /// 这里确认这种宿主真的能接上并注册成功 —— 光有 HWND、注册却失败的话，用户的快捷键会静默失效。
    /// </summary>
    [Fact]
    public async Task Attach_OnBareHwndSource_RegistersHotkey()
    {
        using var sta = new StaScheduler();
        await sta.RunAsync(() =>
        {
            var source = new System.Windows.Interop.HwndSource(
                0, 0, 0, 0, 0, "DeskMate.HotkeyHost.Test", IntPtr.Zero);
            try
            {
                HotkeyManager.Attach(source);
                Assert.True(HotkeyManager.IsAttached);

                // 挑一个没人用的组合，避免与真实程序或并行测试撞车。
                Assert.True(
                    HotkeyManager.Register("Ctrl+Alt+Shift+F12", () => { }, out var error),
                    error);
            }
            finally
            {
                HotkeyManager.Detach();
                source.Dispose();
            }

            return true;
        });
    }

    /// <summary>
    /// 延迟建宿主的回归：没有任何快捷键时不该建窗口；一旦要注册，EnsureHost 必须能现场建出来，
    /// 否则用户在设置里配的组合键会静默失效（启动时 config 里没热键 = 不建宿主，这是刻意的）。
    /// </summary>
    [Fact]
    public async Task EnsureHost_CreatesUsableHost_WhenNoneIsAttached()
    {
        using var sta = new StaScheduler();
        await sta.RunAsync(() =>
        {
            var service = new HotkeyService(Microsoft.Extensions.Logging.Abstractions
                .NullLogger<HotkeyService>.Instance);
            try
            {
                service.EnsureHost();
                Assert.True(HotkeyManager.IsAttached);
                Assert.True(service.Register("Ctrl+Alt+Shift+F11", () => { }), service.LastError);
            }
            finally
            {
                service.Dispose();
            }

            return true;
        });
    }
}
