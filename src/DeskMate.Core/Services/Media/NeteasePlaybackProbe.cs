using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace DeskMate.Core.Services.Media;

/// <summary>
/// 读取网易云音乐的播放进度。
/// <para>
/// 移植自 AF-Media-Bar 的 <c>NetEase</c> 读取器（同样来自 Kxnrl/NetEase-Cloud-Music-DiscordRPC 的特征码思路）：
/// 网易云的 SMTC 时间轴恒为 0，只有进程内存里的 AudioPlayer / AudioSchedule 能给出真实进度和时长。
/// 这里只搬了「进度 + 时长 + 播放状态」，元数据仍由 SMTC 提供，读到不可信的值就返回 false 交给上层兜底。
/// </para>
/// <para>
/// 全程只读（PROCESS_QUERY_INFORMATION | PROCESS_VM_READ），不写目标进程、不注入代码。
/// 首次挂接需要扫描模块特征码，放在后台线程；之后每次读取只是两次 ReadProcessMemory。
/// </para>
/// </summary>
public sealed class NeteasePlaybackProbe : IDisposable
{
    private const string ModuleName = "cloudmusic.dll";

    /// <summary>AudioPlayer 的签名（AF 实测版本）。</summary>
    private const string AudioPlayerPattern
        = "48 8D 0D ? ? ? ? E8 ? ? ? ? 48 8D 0D ? ? ? ? E8 ? ? ? ? 90 48 8D 0D ? ? ? ? E8 ? ? ? ? 48 8D 05 ? ? ? ? 48 8D A5 ? ? ? ? 5F 5D C3 CC CC CC CC CC 48 89 4C 24 ? 55 57 48 81 EC ? ? ? ? 48 8D 6C 24 ? 48 8D 7C 24";

    /// <summary>AudioSchedule（当前播放秒数）的签名。</summary>
    private const string AudioSchedulePattern = "66 0F 2E 0D ? ? ? ? 7A ? 75 ? 66 0F 2E 15";

    private const int PlayerStatusOffset = 0x60;
    private const int PlayerDurationOffset = 0xa8;
    private const int PlayerSongInfoOffset = 0x50;
    private const int SongIdStringOffset = 0x10;
    private const long RetryIntervalMilliseconds = 10_000;
    private const long MetadataBackoffMilliseconds = 1_000;

    private readonly object _gate = new();
    private readonly ILogger<NeteasePlaybackProbe> _logger;
    private ProcessMemory? _memory;
    private IntPtr _playerPointer;
    private IntPtr _schedulePointer;
    private int _processId;
    private long _lastAttempt;
    private int _attaching;
    private bool _disposed;

    private string _cachedId = string.Empty;
    private NeteaseTrackInfo _cachedInfo;
    private string _rejectedId = string.Empty;
    private long _rejectedAt;

    /// <summary>构造探测服务。</summary>
    public NeteasePlaybackProbe(ILogger<NeteasePlaybackProbe> logger) => _logger = logger;

    /// <summary>
    /// 提前把读取器挂上（后台扫描特征码）。小组件一显示就调用，
    /// 这样第一首切歌时不用再等 ~0.7s 的模块扫描。
    /// </summary>
    public void WarmUp()
    {
        lock (_gate)
        {
            if (_memory is null)
            {
                RequestAttachLocked();
            }
        }
    }

    /// <summary>
    /// 读取当前播放位置（秒）。返回 false 表示网易云没在跑、版本特征码对不上，或读到的时间轴不可信。
    /// </summary>
    public bool TryGetPosition(out double position)
    {
        position = 0;
        lock (_gate)
        {
            if (_memory is null)
            {
                RequestAttachLocked();
                return false;
            }

            if (TryReadLocked(out position))
            {
                return true;
            }

            // 进程退出或换版本后句柄失效：释放，等下一次节流重挂。
            DetachLocked();
            RequestAttachLocked();
            return false;
        }
    }

    /// <summary>
    /// 读取当前曲目信息（曲名/歌手/专辑/时长）：内存里的歌曲 id + 客户端的 playingList/fmPlay 文件。
    /// 切歌当下 SMTC 往往还没更新标题，这条路径能让小组件先一步拿到新信息；失败返回 false。
    /// </summary>
    public bool TryGetNowPlaying(string? expectedTitle, out NeteaseTrackInfo info)
    {
        info = default;
        lock (_gate)
        {
            if (_memory is null)
            {
                RequestAttachLocked();
                return false;
            }

            var identity = ReadSongIdLocked();
            if (identity.Length == 0)
            {
                return false;
            }

            if (string.Equals(identity, _cachedId, StringComparison.Ordinal))
            {
                info = _cachedInfo;
                return !string.IsNullOrWhiteSpace(info.Title);
            }

            // 客户端异步重写文件，切歌瞬间可能还读不到新 id；1 秒内不反复读同一个失效 id。
            if (string.Equals(identity, _rejectedId, StringComparison.Ordinal)
                && Environment.TickCount64 - _rejectedAt < MetadataBackoffMilliseconds)
            {
                return false;
            }

            if (!NeteaseMetadataReader.TryRead(identity, expectedTitle, out var read))
            {
                _rejectedId = identity;
                _rejectedAt = Environment.TickCount64;
                return false;
            }

            _cachedId = identity;
            _cachedInfo = read;
            _rejectedId = string.Empty;
            info = read;
            _logger.LogDebug("网易云内存曲目：id={Id} → {Title} / {Artists}", identity, read.Title, read.Artists);
            return true;
        }
    }

    /// <summary>内存里的歌曲 id：std::string 形如 <c>123456_…</c>，取第一个下划线之前的数字。</summary>
    private string ReadSongIdLocked()
    {
        var memory = _memory;
        if (memory is null)
        {
            return string.Empty;
        }

        if (!memory.TryReadInt64(IntPtr.Add(_playerPointer, PlayerSongInfoOffset), out var playInfo) || playInfo == 0)
        {
            return string.Empty;
        }

        if (!memory.TryReadStdString(new IntPtr(playInfo) + SongIdStringOffset, 256, out var raw)
            || raw.Length == 0)
        {
            return string.Empty;
        }

        var separator = raw.IndexOf('_');
        var identity = (separator > 0 ? raw[..separator] : raw).Trim();
        return identity.Length is > 0 and <= 32 && identity.All(char.IsAsciiDigit) ? identity : string.Empty;
    }

    private bool TryReadLocked(out double position)
    {
        position = 0;
        var memory = _memory;
        if (memory is null)
        {
            return false;
        }

        if (!memory.TryReadInt32(IntPtr.Add(_playerPointer, PlayerStatusOffset), out var status)
            || status is not (1 or 2))
        {
            return false;
        }

        if (!memory.TryReadDouble(IntPtr.Add(_playerPointer, PlayerDurationOffset), out var duration)
            || !double.IsFinite(duration) || duration <= 0 || duration > 86_400)
        {
            return false;
        }

        if (!memory.TryReadDouble(_schedulePointer, out var schedule)
            || !double.IsFinite(schedule) || schedule < 0 || schedule > duration + 2)
        {
            return false;
        }

        position = Math.Clamp(schedule, 0, duration);
        return true;
    }

    /// <summary>首次挂接与失败重试都要节流：扫描特征码不便宜，不能每 250ms 来一遍。</summary>
    private void RequestAttachLocked()
    {
        if (_disposed || Interlocked.Exchange(ref _attaching, 1) == 1)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (now - _lastAttempt < RetryIntervalMilliseconds)
        {
            Interlocked.Exchange(ref _attaching, 0);
            return;
        }

        _lastAttempt = now;
        _ = Task.Run(() =>
        {
            try
            {
                Attach();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "网易云内存读取器挂接失败，继续使用本地计时");
            }
            finally
            {
                Interlocked.Exchange(ref _attaching, 0);
            }
        });
    }

    private void Attach()
    {
        foreach (var process in Process.GetProcessesByName("cloudmusic"))
        {
            try
            {
                if (process.MainModule is not { } main
                    || !string.Equals(Path.GetFileName(main.FileName), "cloudmusic.exe", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var module = process.Modules.Cast<ProcessModule>()
                    .FirstOrDefault(candidate => ModuleName.Equals(candidate.ModuleName, StringComparison.OrdinalIgnoreCase));
                if (module is null)
                {
                    continue;
                }

                var memory = ProcessMemory.TryOpen(process.Id);
                if (memory is null)
                {
                    continue;
                }

                try
                {
                    var playerMatch = FindUniquePattern(memory, module, AudioPlayerPattern, "AudioPlayer");
                    var scheduleMatch = FindUniquePattern(memory, module, AudioSchedulePattern, "AudioSchedule");
                    if (playerMatch == IntPtr.Zero || scheduleMatch == IntPtr.Zero)
                    {
                        memory.Dispose();
                        continue;
                    }

                    var player = ResolveRipPointer(memory, playerMatch, 3);
                    var schedule = ResolveRipPointer(memory, scheduleMatch, 4);
                    if (player == IntPtr.Zero || schedule == IntPtr.Zero)
                    {
                        memory.Dispose();
                        continue;
                    }

                    lock (_gate)
                    {
                        if (_disposed)
                        {
                            memory.Dispose();
                            return;
                        }

                        _memory?.Dispose();
                        _memory = memory;
                        _playerPointer = player;
                        _schedulePointer = schedule;
                        _processId = process.Id;
                    }

                    _logger.LogInformation("网易云内存读取已挂接：pid={Pid}", process.Id);
                    return;
                }
                catch
                {
                    memory.Dispose();
                    throw;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "尝试读取网易云进程 {Pid} 失败", process.Id);
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    private static IntPtr FindUniquePattern(ProcessMemory memory, ProcessModule module, string pattern, string name)
    {
        var matches = MemoryPatternScanner.Find(memory, module.BaseAddress, module.ModuleMemorySize, pattern);
        if (matches.Count != 1)
        {
            return IntPtr.Zero;
        }

        return matches[0];
    }

    private static IntPtr ResolveRipPointer(ProcessMemory memory, IntPtr match, int displacementOffset)
    {
        var textAddress = match + displacementOffset;
        if (!memory.TryReadInt32(textAddress, out var displacement))
        {
            return IntPtr.Zero;
        }

        return textAddress + displacement + sizeof(int);
    }

    private void DetachLocked()
    {
        _memory?.Dispose();
        _memory = null;
        _playerPointer = IntPtr.Zero;
        _schedulePointer = IntPtr.Zero;
        _processId = 0;
        _cachedId = string.Empty;
        _cachedInfo = default;
        _rejectedId = string.Empty;
    }

    /// <summary>当前挂接的进程号，诊断用。</summary>
    public int AttachedProcessId
    {
        get
        {
            lock (_gate)
            {
                return _processId;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            DetachLocked();
        }
    }
}
