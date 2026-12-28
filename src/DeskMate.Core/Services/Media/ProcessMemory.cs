using System.Runtime.InteropServices;

namespace DeskMate.Core.Services.Media;

/// <summary>
/// 只读进程内存访问（移植自 AF-Media-Bar 的 <c>ProcessMemory</c>）。
/// 只申请查询 + 读取权限，不写目标进程、不注入代码。
/// </summary>
internal sealed class ProcessMemory : IDisposable
{
    private const int ProcessQueryInformation = 0x0400;
    private const int ProcessVmRead = 0x0010;

    private readonly IntPtr _handle;
    private bool _disposed;

    private ProcessMemory(IntPtr handle) => _handle = handle;

    internal IntPtr Handle => _handle;

    internal static ProcessMemory? TryOpen(int processId)
    {
        // VirtualQueryEx 需要 PROCESS_QUERY_INFORMATION；只申请 VM_READ 会让范围扫描静默返回 0 个区域。
        var handle = OpenProcess(ProcessQueryInformation | ProcessVmRead, false, processId);
        return handle == IntPtr.Zero ? null : new ProcessMemory(handle);
    }

    internal bool TryReadInt32(IntPtr address, out int value)
    {
        value = 0;
        if (!TryReadBytes(address, 4, out var bytes))
        {
            return false;
        }

        value = BitConverter.ToInt32(bytes);
        return true;
    }

    internal bool TryReadInt64(IntPtr address, out long value)
    {
        value = 0;
        if (!TryReadBytes(address, 8, out var bytes))
        {
            return false;
        }

        value = BitConverter.ToInt64(bytes);
        return true;
    }

    internal bool TryReadDouble(IntPtr address, out double value)
    {
        value = 0;
        if (!TryReadBytes(address, 8, out var bytes))
        {
            return false;
        }

        value = BitConverter.ToDouble(bytes);
        return true;
    }

    internal bool TryReadBytes(IntPtr address, int size, out byte[] bytes)
    {
        bytes = new byte[size];
        return ReadProcessMemory(_handle, address, bytes, (nuint)size, out var read)
               && read == (nuint)size;
    }

    /// <summary>
    /// 读取 MSVC std::string（32 字节布局：数据指针/容量/长度）；长度与容量必须自洽。
    /// 移植自 AF 的 <c>ProcessMemory.TryReadStdString</c>。
    /// </summary>
    internal bool TryReadStdString(IntPtr address, int maximumLength, out string value)
    {
        value = string.Empty;
        if (maximumLength <= 0 || !TryReadBytes(address, 0x20, out var header))
        {
            return false;
        }

        var length = BitConverter.ToInt64(header, 0x10);
        var capacity = BitConverter.ToInt64(header, 0x18);
        if (length <= 0 || length > maximumLength || capacity < length)
        {
            return false;
        }

        byte[] data;
        if (length <= 15)
        {
            data = header[..(int)length];
        }
        else
        {
            var pointer = BitConverter.ToInt64(header, 0);
            if (pointer == 0 || !TryReadBytes((IntPtr)pointer, (int)length, out data))
            {
                return false;
            }
        }

        try
        {
            value = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(data);
            return value.Length > 0 && !value.Contains('\0');
        }
        catch (System.Text.DecoderFallbackException)
        {
            value = string.Empty;
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CloseHandle(_handle);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, nuint size, out nuint read);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>在目标进程模块里查找带通配符的字节模式（移植自 AF 的 <c>MemoryPatternScanner</c>）。</summary>
internal static class MemoryPatternScanner
{
    private const int ChunkBytes = 1024 * 1024;
    private const uint MemCommit = 0x1000;
    private const uint PageGuard = 0x100;
    private const uint PageNoAccess = 0x01;
    private const uint ImageSizeLimit = 512u * 1024 * 1024;

    internal static IReadOnlyList<IntPtr> Find(
        ProcessMemory memory,
        IntPtr moduleBase,
        int moduleSize,
        string pattern,
        int maxMatches = 2,
        int maxBytes = 64 * 1024 * 1024)
    {
        var matches = new List<IntPtr>();
        var bytes = ParsePattern(pattern);
        if (bytes.Length == 0 || moduleBase == IntPtr.Zero || moduleSize <= 0 || moduleSize > ImageSizeLimit)
        {
            return matches;
        }

        var moduleEnd = moduleBase + moduleSize;
        var cursor = moduleBase;
        var scanned = 0;
        while (cursor < moduleEnd && matches.Count < maxMatches && scanned < maxBytes)
        {
            if (VirtualQueryEx(memory.Handle, cursor, out var region, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0)
            {
                break;
            }

            var regionBase = region.BaseAddress;
            var regionEnd = regionBase + (IntPtr)(long)region.RegionSize;
            if (regionEnd <= cursor)
            {
                break;
            }

            var start = (IntPtr)Math.Max((long)cursor, (long)regionBase);
            var end = (IntPtr)Math.Min((long)moduleEnd, (long)regionEnd);
            if (region.State == MemCommit && (region.Protect & PageGuard) == 0
                && (region.Protect & 0xFF) != PageNoAccess && IsReadable(region.Protect))
            {
                ScanRange(memory, start, end, bytes, matches, maxMatches, maxBytes, ref scanned);
            }

            cursor = regionEnd;
        }

        return matches;
    }

    private static void ScanRange(
        ProcessMemory memory,
        IntPtr start,
        IntPtr end,
        byte[] pattern,
        List<IntPtr> matches,
        int maxMatches,
        int maxBytes,
        ref int scanned)
    {
        if (start >= end)
        {
            return;
        }

        var overlap = pattern.Length - 1;
        var position = start;
        byte[]? carry = null;
        while (position < end && matches.Count < maxMatches && scanned < maxBytes)
        {
            var remaining = (long)(end - position);
            var chunkSize = (int)Math.Min(ChunkBytes, remaining);
            if (!memory.TryReadBytes(position, chunkSize, out var chunk))
            {
                position += chunkSize;
                scanned += chunkSize;
                continue;
            }

            var combined = carry is { Length: > 0 } ? new byte[carry.Length + chunk.Length] : chunk;
            if (carry is { Length: > 0 })
            {
                Buffer.BlockCopy(carry, 0, combined, 0, carry.Length);
                Buffer.BlockCopy(chunk, 0, combined, carry.Length, chunk.Length);
            }

            var combinedBase = position - (carry?.Length ?? 0);
            for (var index = 0; index + pattern.Length <= combined.Length && matches.Count < maxMatches; index++)
            {
                if (combined[index] != pattern[0])
                {
                    continue;
                }

                var found = true;
                for (var offset = 1; offset < pattern.Length; offset++)
                {
                    if (pattern[offset] != 0xFF && combined[index + offset] != pattern[offset])
                    {
                        found = false;
                        break;
                    }
                }

                if (found)
                {
                    matches.Add(combinedBase + index);
                }
            }

            if (combined.Length > overlap)
            {
                carry ??= new byte[overlap];
                Buffer.BlockCopy(combined, combined.Length - overlap, carry, 0, overlap);
            }
            else
            {
                carry = combined;
            }

            position += chunkSize;
            scanned += chunkSize;
        }
    }

    private static bool IsReadable(uint protect)
    {
        var value = protect & 0xFF;
        return value is 0x02 or 0x04 or 0x08 or 0x20 or 0x40 or 0x80;
    }

    private static byte[] ParsePattern(string pattern)
    {
        var parts = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var result = new byte[parts.Length];
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            result[index] = part is "?" or "??" ? (byte)0xFF : Convert.ToByte(part, 16);
        }

        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQueryEx(IntPtr process, IntPtr address, out MemoryBasicInformation information, nuint length);
}
