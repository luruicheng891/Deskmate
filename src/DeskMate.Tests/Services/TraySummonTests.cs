using DeskMate.Core.Models;
using DeskMate.Core.Services;
using DeskMate.Interop;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeskMate.Tests.Services;

/// <summary>
/// 托盘唤回的两处纯判定：
/// 1. 托盘气泡提示算不算这个应用的（微信的提示是「微信」，版本信息里却叫 Weixin）；
/// 2. 刚启动的应用该把哪个窗口抬到前台（微信 4 会先冒一个空白的 KxExplorerMessageWindow）。
/// 点图标、SendInput 这些要真鼠标与真托盘的动作不在单测范围。
/// </summary>
public sealed class TraySummonTests
{
    private readonly WindowService _windows = new(NullLogger<WindowService>.Instance);

    // —— 托盘气泡提示的匹配 ——

    [Fact]
    public void Tooltip_MatchesTheLocalizedDisplayName()
    {
        // 微信的托盘提示是「微信」，Dock 显示名对得上、英文产品名 Weixin 对不上。
        Assert.True(TraySummon.MatchesTooltip("微信", new[] { "微信", "Weixin" }));
    }

    [Fact]
    public void Tooltip_WithUnreadBadge_StillMatchesByContainment()
    {
        Assert.True(TraySummon.MatchesTooltip("微信 (3)", new[] { "微信", "Weixin" }));
    }

    [Fact]
    public void Tooltip_OfAnotherApp_DoesNotMatch()
    {
        Assert.False(TraySummon.MatchesTooltip("KxExplorerMessageWindow", new[] { "微信", "Weixin" }));
        Assert.False(TraySummon.MatchesTooltip("网络", new[] { "微信", "Weixin" }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("微")]
    public void Tooltip_TooShortOrEmpty_NeverMatches(string? tooltip)
    {
        // 防「网」被「网络」包含这种一个字的误报。
        Assert.False(TraySummon.MatchesTooltip(tooltip, new[] { "网络", "微信" }));
    }

    [Fact]
    public void Tooltip_EmptyHints_NeverMatch()
    {
        Assert.False(TraySummon.MatchesTooltip("微信", new string?[] { null, "", "微" }));
    }

    // —— 启动后要抬哪个窗口 ——

    [Fact]
    public void InternalHelperWindow_IsSkippedInFavorOfTheRealOne()
    {
        // 微信 4 实测：起动初期 Z 序最上面是空白的 KxExplorerMessageWindow，
        // 真界面（「微信」）在它后面。抬错了用户看到的就是一块白板。
        var whiteBox = new AppWindowInfo(0x111, 1, "KxExplorerMessageWindow");
        var real = new AppWindowInfo(0x222, 1, "微信");

        var target = _windows.PickRaiseTarget([whiteBox, real], "微信");

        Assert.Equal(real, target);
    }

    [Fact]
    public void InternalLookingTitle_IsSkippedEvenWithoutHint()
    {
        var whiteBox = new AppWindowInfo(0x111, 1, "KxExplorerMessageWindow");
        var sentence = new AppWindowInfo(0x222, 1, "Changes (1 file) - DeskMate - Kiro");

        var target = _windows.PickRaiseTarget([whiteBox, sentence], null);

        // 标题像类名的（纯 ASCII、无空格、带 Window 字眼）不像真界面，跳过它。
        Assert.Equal(sentence, target);
    }

    [Fact]
    public void NormalApp_KeepsTheTopmostWindow()
    {
        var topmost = new AppWindowInfo(0x111, 1, "记事本");
        var behind = new AppWindowInfo(0x222, 1, "微信");

        var target = _windows.PickRaiseTarget([topmost, behind], null);

        Assert.Equal(topmost, target);
    }

    [Fact]
    public void NoWindows_ReturnsNothing()
    {
        Assert.Null(_windows.PickRaiseTarget([], null));
    }

    [Fact]
    public void OnlyInternalWindows_FallsBackToTheFirst()
    {
        var whiteBox = new AppWindowInfo(0x111, 1, "KxExplorerMessageWindow");

        // 全是辅助窗时不能谁都不抬 —— 退回 Z 序第一个，保持老行为兜底。
        Assert.Equal(whiteBox, _windows.PickRaiseTarget([whiteBox], null));
    }

    // —— 托盘唤回匹配与内部辅助窗识别 ——

    [Fact]
    public void FindMatchingWindow_ReturnsNull_WhenNoWindowTitleMatches()
    {
        var helper = new AppWindowInfo(0x111, 1, "WxTrayIconMessageWindow");
        var transition = new AppWindowInfo(0x222, 1, "Weixin");

        // AppWindowInfo 是值类型，以前直接 FirstOrDefault 赋给 AppWindowInfo? 会得到 Handle=0 的非空值，
        // 导致永远走不进宽限期兜底与双击重试。
        var matched = WindowService.FindMatchingWindow([helper, transition], "微信");

        Assert.Null(matched);
    }

    [Fact]
    public void FindMatchingWindow_FindsLocalizedWindow_AmongHelperWindows()
    {
        var helper = new AppWindowInfo(0x111, 1, "WxTrayIconMessageWindow");
        var real = new AppWindowInfo(0x222, 1, "微信");

        var matched = WindowService.FindMatchingWindow([helper, real], "微信");

        Assert.Equal(real, matched);
    }

    [Theory]
    [InlineData("WxTrayIconMessageWindow", true)]
    [InlineData("QTrayIconMessageWindow", true)]
    [InlineData("KxExplorerMessageWindow", true)]
    [InlineData("微信", false)]
    [InlineData("Weixin", false)]
    [InlineData("记事本", false)]
    public void IsInternalWindowTitle_IdentifiesWeChatAndQtTrayHelperWindows_ButKeepsRealTitles(
        string title, bool expectedInternal)
    {
        Assert.Equal(expectedInternal, WindowDiscovery.IsInternalWindowTitle(title));
    }

    [Theory]
    [InlineData("微信", "Qt672QWindowIcon", false)]
    [InlineData("微信", "xWechatWindow", false)]
    [InlineData("Weixin", "Qt672QWindowIcon", false)]
    [InlineData("", "WxTrayIconMessageWindowClass", true)]
    [InlineData("", "QTrayIconMessageWindowClass", true)]
    [InlineData("WxTrayIconMessageWindow", "Qt672QWindowIcon", true)]
    [InlineData("KxExplorerMessageWindow", "Qt672QWindowIcon", true)]
    public void IsInternalWindow_DoesNotMisclassifyQtMainWindows_ByClassName(
        string title, string className, bool expectedInternal)
    {
        // Qt6 主窗口类名（如 Qt672QWindowIcon）自带 "Window" 字样，不能拿类名套用标题启发式规则误杀微信主窗口。
        Assert.Equal(expectedInternal, WindowDiscovery.IsInternalWindow(title, className));
    }
}
