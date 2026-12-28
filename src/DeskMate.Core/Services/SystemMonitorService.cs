using DeskMate.Core.Interfaces;
using DeskMate.Core.Models;
using DeskMate.Interop;

namespace DeskMate.Core.Services;

/// <summary>
/// 轻量系统资源监控实现：CPU 走 <c>GetSystemTimes</c>，内存走 <c>GlobalMemoryStatusEx</c>，
/// GPU 走 PDH 英文计数器 <c>\GPU Engine(*)\Utilization Percentage</c>。
/// </summary>
public sealed class SystemMonitorService : ISystemMonitorService
{
    private const double BytesPerGb = 1024.0 * 1024.0 * 1024.0;

    private readonly object _lock = new();
    private readonly SystemMonitorInterop.GpuUsageSampler _gpu = new();
    private SystemMonitorInterop.CpuTimeSample? _previousCpu;
    private bool _disposed;

    /// <inheritdoc />
    public SystemStats Sample()
    {
        double cpuPercent = 0;
        double memoryPercent = 0;
        double usedGb = 0;
        double totalGb = 0;
        double? gpuPercent;

        lock (_lock)
        {
            if (_disposed)
            {
                return new SystemStats(0, 0, 0, 0, null);
            }

            if (SystemMonitorInterop.TryGetCpuTimes(out var cpuSample))
            {
                if (_previousCpu is { } prev)
                {
                    cpuPercent = SystemMonitorInterop.ComputeCpuUsage(prev, cpuSample);
                }

                _previousCpu = cpuSample;
            }

            if (SystemMonitorInterop.TryGetMemoryStatus(out var mem))
            {
                totalGb = mem.TotalPhysicalBytes / BytesPerGb;
                var usedBytes = mem.TotalPhysicalBytes >= mem.AvailablePhysicalBytes
                    ? mem.TotalPhysicalBytes - mem.AvailablePhysicalBytes
                    : 0UL;
                usedGb = usedBytes / BytesPerGb;
                memoryPercent = mem.TotalPhysicalBytes > 0
                    ? Math.Clamp(usedBytes * 100.0 / mem.TotalPhysicalBytes, 0.0, 100.0)
                    : mem.LoadPercent;
            }

            gpuPercent = _gpu.Sample();
        }

        return new SystemStats(cpuPercent, memoryPercent, usedGb, totalGb, gpuPercent);
    }

    /// <inheritdoc />
    public Task<MemoryOptimizeResult> OptimizeMemoryAsync(CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            double beforePercent = 0;
            ulong beforeAvail = 0;
            if (SystemMonitorInterop.TryGetMemoryStatus(out var before))
            {
                beforePercent = ReadMemoryPercent(before);
                beforeAvail = before.AvailablePhysicalBytes;
            }

            var trimmed = SystemMonitorInterop.TrimAccessibleWorkingSets();

            // 短暂让出时间片，等待内核完成工作集页面回收后再读真实可用内存。
            Thread.Sleep(180);

            double afterPercent = beforePercent;
            ulong afterAvail = beforeAvail;
            if (SystemMonitorInterop.TryGetMemoryStatus(out var after))
            {
                afterPercent = ReadMemoryPercent(after);
                afterAvail = after.AvailablePhysicalBytes;
            }

            var freedBytes = afterAvail > beforeAvail ? (long)(afterAvail - beforeAvail) : 0L;
            return new MemoryOptimizeResult(freedBytes, trimmed, beforePercent, afterPercent);
        }, cancellationToken);

    private static double ReadMemoryPercent(SystemMonitorInterop.MemoryStatusSample mem)
    {
        if (mem.TotalPhysicalBytes == 0)
        {
            return mem.LoadPercent;
        }

        var usedBytes = mem.TotalPhysicalBytes >= mem.AvailablePhysicalBytes
            ? mem.TotalPhysicalBytes - mem.AvailablePhysicalBytes
            : 0UL;
        return Math.Clamp(usedBytes * 100.0 / mem.TotalPhysicalBytes, 0.0, 100.0);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _gpu.Dispose();
        }
    }
}
