using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DeskMate.Interop;

/// <summary>
/// 系统资源采样与安全内存优化互操作（CPU / 内存 / GPU，零第三方依赖）。
/// </summary>
public static class SystemMonitorInterop
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;

    /// <summary>CPU 时间快照（100ns 单位）。</summary>
    public readonly record struct CpuTimeSample(ulong Idle, ulong Kernel, ulong User);

    /// <summary>物理内存状态快照。</summary>
    public readonly record struct MemoryStatusSample(
        uint LoadPercent,
        ulong TotalPhysicalBytes,
        ulong AvailablePhysicalBytes);

    /// <summary>读取系统累计 CPU 时间（Idle / Kernel / User）。</summary>
    public static bool TryGetCpuTimes(out CpuTimeSample sample)
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
        {
            sample = default;
            return false;
        }

        sample = new CpuTimeSample(idle.ToUInt64(), kernel.ToUInt64(), user.ToUInt64());
        return true;
    }

    /// <summary>根据两次 CPU 时间快照计算总使用率（0~100）。</summary>
    public static double ComputeCpuUsage(CpuTimeSample previous, CpuTimeSample current)
    {
        var idleDelta = current.Idle >= previous.Idle ? current.Idle - previous.Idle : 0UL;
        var kernelDelta = current.Kernel >= previous.Kernel ? current.Kernel - previous.Kernel : 0UL;
        var userDelta = current.User >= previous.User ? current.User - previous.User : 0UL;

        // Windows 的 Kernel 时间包含 Idle 时间。
        var total = kernelDelta + userDelta;
        if (total == 0)
        {
            return 0;
        }

        var busy = total > idleDelta ? total - idleDelta : 0UL;
        return Math.Clamp(busy * 100.0 / total, 0.0, 100.0);
    }

    /// <summary>读取系统物理内存总量、可用量与负载百分比。</summary>
    public static bool TryGetMemoryStatus(out MemoryStatusSample sample)
    {
        var status = new MEMORYSTATUSEX
        {
            dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>(),
        };

        if (!GlobalMemoryStatusEx(ref status))
        {
            sample = default;
            return false;
        }

        sample = new MemoryStatusSample(
            status.dwMemoryLoad,
            status.ullTotalPhys,
            status.ullAvailPhys);
        return true;
    }

    /// <summary>
    /// 尝试回收当前用户可访问进程及本进程的空闲工作集页（安全无弹窗，不需管理员权限）。
    /// 返回成功整理的进程数。
    /// </summary>
    public static int TrimAccessibleWorkingSets()
    {
        var trimmed = 0;

        try
        {
            // 先回收自身托管堆与未引用的大对象
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);

            using var self = Process.GetCurrentProcess();
            if (EmptyWorkingSet(self.Handle))
            {
                trimmed++;
            }
        }
        catch
        {
        }

        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return trimmed;
        }

        var selfPid = Environment.ProcessId;
        foreach (var process in processes)
        {
            using (process)
            {
                try
                {
                    if (process.Id <= 4 || process.Id == selfPid)
                    {
                        continue;
                    }

                    if (EmptyWorkingSet(process.Handle))
                    {
                        trimmed++;
                    }
                }
                catch
                {
                    // 系统进程或权限不足的受保护进程直接跳过。
                }
            }
        }

        return trimmed;
    }

    /// <summary>
    /// 基于 Windows PDH <c>\GPU Engine(*)\Utilization Percentage</c> 的轻量 GPU 使用率采样器。
    /// 支持 NVIDIA / AMD / Intel（使用英文计数器名，兼容中文系统）。
    /// </summary>
    public sealed class GpuUsageSampler : IDisposable
    {
        private IntPtr _query;
        private IntPtr _counter;
        private bool _primed;
        private bool _unavailable;
        private bool _disposed;

        /// <summary>采样一次 GPU 总体使用率（0~100）；不可用或首次预热时返回 null。</summary>
        public double? Sample()
        {
            if (_disposed || _unavailable)
            {
                return null;
            }

            if (!EnsureOpen())
            {
                return null;
            }

            if (PdhCollectQueryData(_query) != 0)
            {
                return null;
            }

            if (!_primed)
            {
                // PDH 百分比计数器需要两次采样才能算出差值。
                _primed = true;
                return null;
            }

            uint bufferSize = 0;
            uint itemCount = 0;
            var status = PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref bufferSize, ref itemCount, IntPtr.Zero);
            if (status != PdhMoreData || bufferSize == 0 || itemCount == 0)
            {
                return null;
            }

            var buffer = Marshal.AllocHGlobal((int)bufferSize);
            try
            {
                status = PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref bufferSize, ref itemCount, buffer);
                if (status != 0 || itemCount == 0)
                {
                    return null;
                }

                // 按 (显卡实例, 引擎类型) 累加所有进程的占比，每组钳制 100%，再取最大值（对齐任务管理器口径）。
                var stride = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
                var byEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

                for (var i = 0; i < itemCount; i++)
                {
                    var itemPtr = IntPtr.Add(buffer, i * stride);
                    var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(itemPtr);
                    if (item.FmtValue.CStatus is not (0 or 1))
                    {
                        continue;
                    }

                    var value = item.FmtValue.doubleValue;
                    if (value <= 0 || double.IsNaN(value) || double.IsInfinity(value))
                    {
                        continue;
                    }

                    var name = item.szName != IntPtr.Zero ? Marshal.PtrToStringUni(item.szName) : null;
                    var key = NormalizeEngineKey(name);
                    byEngine[key] = byEngine.TryGetValue(key, out var existing) ? existing + value : value;
                }

                if (byEngine.Count == 0)
                {
                    return 0.0;
                }

                var max = 0.0;
                foreach (var total in byEngine.Values)
                {
                    if (total > max)
                    {
                        max = total;
                    }
                }

                return Math.Clamp(max, 0.0, 100.0);
            }
            catch
            {
                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private bool EnsureOpen()
        {
            if (_query != IntPtr.Zero && _counter != IntPtr.Zero)
            {
                return true;
            }

            try
            {
                if (PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0)
                {
                    _unavailable = true;
                    return false;
                }

                if (PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _counter) != 0)
                {
                    DisposeQuery();
                    _unavailable = true;
                    return false;
                }

                return true;
            }
            catch
            {
                DisposeQuery();
                _unavailable = true;
                return false;
            }
        }

        /// <summary>
        /// 去掉实例名里的进程 PID 前缀（例如 <c>pid_1234_luid_0x0_0x123_phys_0_eng_0_engtype_3D</c>
        /// → <c>luid_0x0_0x123_phys_0_engtype_3D</c>），以便按显卡引擎合并各进程占用。
        /// </summary>
        public static string NormalizeEngineKey(string? instanceName)
        {
            if (string.IsNullOrEmpty(instanceName))
            {
                return "default";
            }

            var luidIndex = instanceName.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
            var trimmed = luidIndex >= 0 ? instanceName[luidIndex..] : instanceName;

            var engIndex = trimmed.IndexOf("_eng_", StringComparison.OrdinalIgnoreCase);
            var typeIndex = trimmed.IndexOf("_engtype_", StringComparison.OrdinalIgnoreCase);
            if (engIndex >= 0 && typeIndex > engIndex)
            {
                return trimmed[..engIndex] + trimmed[typeIndex..];
            }

            return trimmed;
        }

        private void DisposeQuery()
        {
            if (_query != IntPtr.Zero)
            {
                _ = PdhCloseQuery(_query);
                _query = IntPtr.Zero;
                _counter = IntPtr.Zero;
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DisposeQuery();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;

        public readonly ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE
    {
        public uint CStatus;
        public double doubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM
    {
        public IntPtr szName;
        public PDH_FMT_COUNTERVALUE FmtValue;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(
        IntPtr hCounter,
        uint dwFormat,
        ref uint lpdwBufferSize,
        ref uint lpdwItemCount,
        IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);
}
