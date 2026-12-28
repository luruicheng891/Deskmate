using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeskMate.App.Services;
using DeskMate.Core.Interfaces;
using DeskMate.Core.Models;
using Microsoft.Extensions.Logging;

namespace DeskMate.App.ViewModels;

/// <summary>资源负载分级，驱动进度条与状态徽章颜色。</summary>
public enum UsageSeverity
{
    Normal,
    Warning,
    Critical,
}

/// <summary>
/// 桌面系统监控小组件视图模型：定时在后台采集 CPU / 内存 / GPU，
/// 维护最近 24 次趋势折线点，并提供安全的一键内存优化。
/// </summary>
public sealed partial class SystemMonitorViewModel : ObservableObject
{
    private const int SampleIntervalMs = 1500;
    private const int HistoryCapacity = 24;
    private const double SparklineWidth = 72;
    private const double SparklineHeight = 16;

    private readonly ISystemMonitorService _monitor;
    private readonly IConfigService _config;
    private readonly ToastService _toast;
    private readonly ILogger<SystemMonitorViewModel> _logger;
    private readonly DispatcherTimer _timer;
    private readonly Queue<double> _cpuHistory = new(HistoryCapacity);
    private readonly Queue<double> _memHistory = new(HistoryCapacity);
    private readonly Queue<double> _gpuHistory = new(HistoryCapacity);

    private int _sampling;
    private bool _running;

    /// <summary>构造系统监控视图模型。</summary>
    public SystemMonitorViewModel(
        ISystemMonitorService monitor,
        IConfigService config,
        ToastService toast,
        ILogger<SystemMonitorViewModel> logger)
    {
        _monitor = monitor;
        _config = config;
        _toast = toast;
        _logger = logger;

        _isPinned = _config.Current.SystemMonitorPinned;
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(SampleIntervalMs),
        };
        _timer.Tick += (_, _) => _ = SampleOnceAsync();
    }

    [ObservableProperty]
    private double _cpuPercent;

    [ObservableProperty]
    private string _cpuText = "0%";

    [ObservableProperty]
    private UsageSeverity _cpuSeverity = UsageSeverity.Normal;

    [ObservableProperty]
    private PointCollection _cpuSparkline = new();

    [ObservableProperty]
    private double _memoryPercent;

    [ObservableProperty]
    private string _memoryText = "0%";

    [ObservableProperty]
    private string _memoryDetail = "已用 -- / -- GB";

    [ObservableProperty]
    private UsageSeverity _memorySeverity = UsageSeverity.Normal;

    [ObservableProperty]
    private PointCollection _memorySparkline = new();

    [ObservableProperty]
    private double _gpuPercent;

    [ObservableProperty]
    private string _gpuText = "--";

    [ObservableProperty]
    private string _gpuDetail = "正在采集…";

    [ObservableProperty]
    private UsageSeverity _gpuSeverity = UsageSeverity.Normal;

    [ObservableProperty]
    private PointCollection _gpuSparkline = new();

    [ObservableProperty]
    private string _statusBadgeText = "流畅";

    [ObservableProperty]
    private UsageSeverity _overallSeverity = UsageSeverity.Normal;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinGlyph))]
    [NotifyPropertyChangedFor(nameof(PinHint))]
    private bool _isPinned;

    [ObservableProperty]
    private bool _isOptimizing;

    [ObservableProperty]
    private string _optimizeButtonText = "优化内存";

    [ObservableProperty]
    private string _optimizeHint = "回收各应用空闲工作集";

    /// <summary>图钉图标。</summary>
    public string PinGlyph => IsPinned ? "\uE840" : "\uE718";

    /// <summary>图钉悬停说明。</summary>
    public string PinHint => IsPinned ? "已置顶，点击回到桌面层" : "置顶显示在所有窗口前方";

    /// <summary>上次拖动保存的位置。</summary>
    public (double Left, double Top)? SavedPlacement
        => _config.Current.SystemMonitorLeft is { } left && _config.Current.SystemMonitorTop is { } top
            ? (left, top)
            : null;

    /// <summary>保存拖动后的窗口位置。</summary>
    public void SavePlacement(double left, double top)
    {
        _config.Current.SystemMonitorLeft = Math.Round(left);
        _config.Current.SystemMonitorTop = Math.Round(top);
        _ = _config.SaveAsync();
    }

    /// <summary>启动定时采样。</summary>
    public void Start()
    {
        if (_running)
        {
            return;
        }

        _running = true;
        IsPinned = _config.Current.SystemMonitorPinned;
        _ = SampleOnceAsync();
        _timer.Start();
    }

    /// <summary>停止定时采样（隐藏时调用，零后台开销）。</summary>
    public void Stop()
    {
        _running = false;
        _timer.Stop();
    }

    /// <summary>切换置顶状态。</summary>
    [RelayCommand]
    private async Task TogglePinAsync()
    {
        IsPinned = !IsPinned;
        _config.Current.SystemMonitorPinned = IsPinned;
        await _config.SaveAsync();
    }

    /// <summary>安全优化内存：回收当前用户可访问进程与 DeskMate 自身的空闲工作集。</summary>
    [RelayCommand]
    private async Task OptimizeMemoryAsync()
    {
        if (IsOptimizing)
        {
            return;
        }

        IsOptimizing = true;
        OptimizeButtonText = "优化中…";
        OptimizeHint = "正在整理空闲内存页…";

        try
        {
            var result = await _monitor.OptimizeMemoryAsync();
            var freedText = FormatBytes(result.FreedBytes);
            OptimizeHint = result.FreedBytes > 0
                ? $"已释放 {freedText} · 整理 {result.TrimmedProcesses} 项"
                : $"已整理 {result.TrimmedProcesses} 项 · 当前已很精简";

            _toast.Show(
                result.FreedBytes > 0
                    ? $"内存优化完成：释放约 {freedText}（{result.BeforeMemoryPercent:0}% → {result.AfterMemoryPercent:0}%）"
                    : $"内存优化完成：已整理 {result.TrimmedProcesses} 个进程的工作集",
                ToastKind.Success);

            // 立刻刷新一次面板数值与折线，让用户马上看到变化。
            await SampleOnceAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "优化内存失败");
            OptimizeHint = "优化失败，请稍后重试";
            _toast.Warning($"内存优化失败：{ex.Message}");
        }
        finally
        {
            IsOptimizing = false;
            OptimizeButtonText = "优化内存";
        }
    }

    /// <summary>在后台采集一次系统资源并刷新属性。</summary>
    private async Task SampleOnceAsync()
    {
        if (Interlocked.Exchange(ref _sampling, 1) == 1)
        {
            return;
        }

        try
        {
            var stats = await Task.Run(() => _monitor.Sample());
            ApplyStats(stats);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "系统监控采样失败");
        }
        finally
        {
            Interlocked.Exchange(ref _sampling, 0);
        }
    }

    /// <summary>把采样结果应用到 UI 绑定属性（亦便于单元测试直接校验）。</summary>
    internal void ApplyStats(SystemStats stats)
    {
        CpuPercent = Math.Clamp(stats.CpuPercent, 0, 100);
        CpuText = $"{CpuPercent:0}%";
        CpuSeverity = Classify(CpuPercent);
        CpuSparkline = PushAndBuildPoints(_cpuHistory, CpuPercent);

        MemoryPercent = Math.Clamp(stats.MemoryPercent, 0, 100);
        MemoryText = $"{MemoryPercent:0}%";
        MemoryDetail = stats.MemoryTotalGb > 0
            ? $"已用 {stats.MemoryUsedGb:0.0} / {stats.MemoryTotalGb:0.0} GB"
            : "已用 -- / -- GB";
        MemorySeverity = Classify(MemoryPercent);
        MemorySparkline = PushAndBuildPoints(_memHistory, MemoryPercent);

        if (stats.GpuPercent is { } gpu)
        {
            GpuPercent = Math.Clamp(gpu, 0, 100);
            GpuText = $"{GpuPercent:0}%";
            GpuDetail = "实时综合负载";
            GpuSeverity = Classify(GpuPercent);
            GpuSparkline = PushAndBuildPoints(_gpuHistory, GpuPercent);
        }
        else
        {
            GpuPercent = 0;
            GpuText = "--";
            GpuDetail = _gpuHistory.Count == 0 ? "等待采样 / 暂不可用" : "当前显卡计数器不可用";
            GpuSeverity = UsageSeverity.Normal;
        }

        var peak = Math.Max(CpuPercent, Math.Max(MemoryPercent, stats.GpuPercent ?? 0));
        OverallSeverity = Classify(peak);
        StatusBadgeText = OverallSeverity switch
        {
            UsageSeverity.Critical => "紧张",
            UsageSeverity.Warning => "偏高",
            _ => "流畅",
        };
    }

    internal static UsageSeverity Classify(double percent) => percent switch
    {
        >= 85 => UsageSeverity.Critical,
        >= 65 => UsageSeverity.Warning,
        _ => UsageSeverity.Normal,
    };

    internal static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L)
        {
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB";
        }

        return $"{Math.Max(0, bytes) / (1024.0 * 1024.0):0} MB";
    }

    private static PointCollection PushAndBuildPoints(Queue<double> history, double value)
    {
        history.Enqueue(Math.Clamp(value, 0, 100));
        while (history.Count > HistoryCapacity)
        {
            history.Dequeue();
        }

        var points = new PointCollection(Math.Max(2, history.Count));
        if (history.Count == 1)
        {
            var y = SparklineHeight - (value / 100.0 * (SparklineHeight - 2)) - 1;
            points.Add(new Point(0, y));
            points.Add(new Point(SparklineWidth, y));
            points.Freeze();
            return points;
        }

        var step = SparklineWidth / (HistoryCapacity - 1);
        var startX = SparklineWidth - ((history.Count - 1) * step);
        var index = 0;
        foreach (var sample in history)
        {
            var x = startX + (index * step);
            var y = SparklineHeight - (sample / 100.0 * (SparklineHeight - 2)) - 1;
            points.Add(new Point(x, y));
            index++;
        }

        points.Freeze();
        return points;
    }
}
