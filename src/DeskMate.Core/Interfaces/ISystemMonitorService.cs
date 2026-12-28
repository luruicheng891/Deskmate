using DeskMate.Core.Models;

namespace DeskMate.Core.Interfaces;

/// <summary>系统资源监控（CPU / 内存 / GPU）与内存优化服务。</summary>
public interface ISystemMonitorService : IDisposable
{
    /// <summary>采集一次实时 CPU / 内存 / GPU 使用情况。</summary>
    SystemStats Sample();

    /// <summary>执行一次安全的内存工作集整理，返回前后真实释放量。</summary>
    Task<MemoryOptimizeResult> OptimizeMemoryAsync(CancellationToken cancellationToken = default);
}
