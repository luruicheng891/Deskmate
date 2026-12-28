using DeskMate.Core.Services;
using DeskMate.Interop;
using Xunit;

namespace DeskMate.Tests.Services;

public sealed class SystemMonitorTests
{
    [Fact]
    public void ComputeCpuUsage_ReturnsExpectedPercentage()
    {
        var prev = new SystemMonitorInterop.CpuTimeSample(Idle: 100, Kernel: 200, User: 100);
        // Kernel 增长 200（其中 Idle 增长 100），User 增长 100 → total = 300, busy = 200 → 66.67%
        var curr = new SystemMonitorInterop.CpuTimeSample(Idle: 200, Kernel: 400, User: 200);

        var usage = SystemMonitorInterop.ComputeCpuUsage(prev, curr);

        Assert.InRange(usage, 66.6, 66.7);
    }

    [Fact]
    public void ComputeCpuUsage_ReturnsZero_WhenNoElapsedTime()
    {
        var sample = new SystemMonitorInterop.CpuTimeSample(Idle: 50, Kernel: 100, User: 50);

        Assert.Equal(0, SystemMonitorInterop.ComputeCpuUsage(sample, sample));
    }

    [Fact]
    public void NormalizeEngineKey_StripsPidAndEngineIndex()
    {
        var key = SystemMonitorInterop.GpuUsageSampler.NormalizeEngineKey(
            "pid_1234_luid_0x00000000_0x00010A4F_phys_0_eng_0_engtype_3D");

        Assert.Equal("luid_0x00000000_0x00010A4F_phys_0_engtype_3D", key);
    }

    [Fact]
    public void SystemMonitorService_Sample_ReturnsValidMemoryAndBoundedCpu()
    {
        using var service = new SystemMonitorService();

        var first = service.Sample();
        var second = service.Sample();

        Assert.True(first.MemoryTotalGb > 0);
        Assert.InRange(first.MemoryPercent, 0, 100);
        Assert.InRange(second.CpuPercent, 0, 100);
        Assert.True(second.GpuPercent is null or (>= 0 and <= 100));
    }
}
