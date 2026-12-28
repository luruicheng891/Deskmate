namespace DeskMate.Core.Models;

/// <summary>一次系统资源采样快照。</summary>
public sealed record SystemStats(
    double CpuPercent,
    double MemoryPercent,
    double MemoryUsedGb,
    double MemoryTotalGb,
    double? GpuPercent);

/// <summary>一次内存优化结果。</summary>
public sealed record MemoryOptimizeResult(
    long FreedBytes,
    int TrimmedProcesses,
    double BeforeMemoryPercent,
    double AfterMemoryPercent);
