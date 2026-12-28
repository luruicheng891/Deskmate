using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using DeskMate.Interop;
using Microsoft.Extensions.Logging;

namespace DeskMate.App.Views;

/// <summary>
/// 屏幕最底边的任务栏空白带（Dock 左右两侧、原来 Windows 任务栏的位置）。
/// <para>
/// 这条带子在「保留托盘」模式下是一块纯壁纸：没有窗口接管它，右键就会穿透到桌面，
/// 弹出「查看 / 排序方式 / 刷新」那套桌面菜单。真实任务栏的空白处右键给的是任务栏菜单，
/// 这里用一个完全透明的窗口把那条带子接住，只提供两个最常用的入口。
/// </para>
/// <para>
/// 窗口不是置顶的：Dock 是置顶窗口，会自然压在它上面，图标点击不受影响。
/// </para>
/// </summary>
public sealed partial class TaskbarBandWindow : Window
{
    private const string TaskbarClassName = "Shell_TrayWnd";

    /// <summary>取不到任务栏矩形时的兜底高度（DIP），与自建任务栏那条一致。</summary>
    private const double FallbackHeight = 40;

    private readonly Action _openSettings;
    private readonly ILogger _logger;

    /// <summary>构造底边带。保持整条透明，只挂右键菜单。</summary>
    public TaskbarBandWindow(Action openSettings, ILogger logger)
    {
        InitializeComponent();

        _openSettings = openSettings;
        _logger = logger;

        SourceInitialized += (_, _) =>
        {
            // 点这条带子不该把用户当前正在用的窗口踢到后台；菜单照样能弹。
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                WindowInterop.ApplyNoActivateStyle(hwnd);
            }
        };
    }

    /// <summary>由 AppShell 下发：自建任务栏生效且不在全屏时显示。</summary>
    public void SetVisible(bool visible)
    {
        if (!visible)
        {
            if (IsVisible)
            {
                Hide();
            }

            return;
        }

        if (!ApplyGeometry())
        {
            if (IsVisible)
            {
                Hide();
            }

            return;
        }

        if (!IsVisible)
        {
            Show();
        }
    }

    /// <summary>退出时真关。</summary>
    public void CloseFromShell() => Close();

    /// <summary>
    /// 按原生任务栏的实际矩形落位。宽度只到托盘左缘为止：托盘、时钟仍然归系统任务栏，
    /// 盖上去会把它们的右键抢走。返回 false 表示现在没有任务栏可对齐。
    /// </summary>
    private bool ApplyGeometry()
    {
        var taskbar = WindowInterop.FindWindow(TaskbarClassName);
        if (taskbar == IntPtr.Zero
            || !WindowInterop.TryGetWindowRect(taskbar, out var taskbarRect)
            || taskbarRect.Height < 8)
        {
            return false;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var height = Math.Round(taskbarRect.Height / dpi.DpiScaleY);
        var width = SystemParameters.PrimaryScreenWidth;

        var notify = WindowInterop.FindChildWindow(taskbar, WindowInterop.TrayNotifyClassName);
        if (notify != IntPtr.Zero && WindowInterop.TryGetWindowRect(notify, out var trayRect))
        {
            width = Math.Min(width, Math.Round(trayRect.Left / dpi.DpiScaleX));
        }

        if (width < 40 || height < 8)
        {
            _logger.LogDebug("任务栏底边带：可用宽度只有 {Width}，跳过", width);
            return false;
        }

        Width = width;
        Height = height;
        Left = 0;
        Top = Math.Round(SystemParameters.PrimaryScreenHeight - height);
        return true;
    }

    private void OnTaskManagerClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "taskmgr.exe",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "打开任务管理器失败");
        }
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e) => _openSettings();
}
