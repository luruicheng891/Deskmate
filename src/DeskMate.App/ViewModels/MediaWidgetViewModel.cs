using System.Diagnostics;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeskMate.App.Services;
using DeskMate.Core.Interfaces;
using DeskMate.Core.Models;
using DeskMate.Core.Services.Lyrics;
using DeskMate.Core.Services.Media;
using Microsoft.Extensions.Logging;

namespace DeskMate.App.ViewModels;

/// <summary>
/// 桌面音乐小组件的视图模型：SMTC 摘要（封面/标题/歌手/播放状态）来自 <see cref="MediaSmtcWatcher"/>，
/// 歌词来自 AF-Media-Bar 的取词实现（LRCLIB 优先、网易云兜底），进度靠 SMTC 时间轴按需拉取。
/// <para>
/// 小组件只显示「当前正在唱的那一句」：250ms 问一次播放位置，按行起始时间推进，
/// 不展示上一句/下一句，也不做整段歌词滚动，视觉上更像贴在桌面上的信息，而不是一个播放器面板。
/// </para>
/// </summary>
public sealed partial class MediaWidgetViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan PositionInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan LyricsDebounce = TimeSpan.FromMilliseconds(300);

    /// <summary>已知网易云 songId 时的等待：无需等时长稳定，尽早发出请求。</summary>
    private static readonly TimeSpan LyricsDebounceFast = TimeSpan.FromMilliseconds(120);

    private readonly MediaSmtcWatcher _media;
    private readonly LrclibLyricsClient _lrclib;
    private readonly NeteaseLyricsClient _netease;
    private readonly NeteasePlaybackProbe _neteaseProbe;
    private readonly IConfigService _config;
    private readonly ILogger<MediaWidgetViewModel> _logger;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _positionTimer;
    private readonly DispatcherTimer _lyricsTimer;

    private LyricDocument _document = LyricDocument.Empty;
    private CancellationTokenSource? _lyricsCts;
    private string _trackKey = string.Empty;
    private string _sourceAppId = string.Empty;
    private long _trackChangedAt;
    private double? _neteaseDuration;
    private string _neteaseSongId = string.Empty;
    private string _coverUrl = string.Empty;
    private CancellationTokenSource? _coverCts;
    private string _pendingTitle = string.Empty;
    private string _pendingArtist = string.Empty;
    private string _pendingKey = string.Empty;
    private int _activeIndex = -2;
    private bool _readingPosition;
    private bool _running;
    private bool _disposed;
    private bool _savingPlacement;

    /// <summary>
    /// 本地走时。有些播放器（实测网易云）的 SMTC 时间轴始终是 0，位置靠不住，
    /// 这时用「切歌后累计的播放时长」推进歌词；暂停时不累加，恢复后接着走。
    /// </summary>
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly LyricPlaybackClock _playback = new();
    private int _clockLogCounter;

    /// <summary>构造小组件视图模型。</summary>
    public MediaWidgetViewModel(
        MediaSmtcWatcher media,
        LrclibLyricsClient lrclib,
        NeteaseLyricsClient netease,
        NeteasePlaybackProbe neteaseProbe,
        IConfigService config,
        ILogger<MediaWidgetViewModel> logger)
    {
        _media = media;
        _lrclib = lrclib;
        _netease = netease;
        _neteaseProbe = neteaseProbe;
        _config = config;
        _logger = logger;
        _dispatcher = Dispatcher.CurrentDispatcher;

        _positionTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = PositionInterval };
        _positionTimer.Tick += OnPositionTick;

        _lyricsTimer = new DispatcherTimer { Interval = LyricsDebounce };
        _lyricsTimer.Tick += OnLyricsTick;

        _isPinned = _config.Current.MediaWidgetPinned;
        _isLocked = _config.Current.MediaWidgetLocked;
        _media.NowPlayingChanged += OnNowPlayingChanged;
    }

    /// <summary>封面；没有会话或封面读不到时为 null，界面显示音符占位。</summary>
    [ObservableProperty]
    private BitmapSource? _cover;

    /// <summary>曲名。</summary>
    [ObservableProperty]
    private string _trackTitle = "没有正在播放的音乐";

    /// <summary>歌手。</summary>
    [ObservableProperty]
    private string _trackArtist = string.Empty;

    /// <summary>当前是否有媒体会话。</summary>
    [ObservableProperty]
    private bool _hasMedia;

    /// <summary>当前是否在播放（决定播放/暂停按钮的图标）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayPauseGlyph))]
    private bool _isPlaying;

    /// <summary>播放进度 0~1，供进度条使用。</summary>
    [ObservableProperty]
    private double _progress;

    /// <summary>已播放时间，格式 mm:ss。</summary>
    [ObservableProperty]
    private string _positionText = "00:00";

    /// <summary>总时长，格式 mm:ss；未知时为 --:--。</summary>
    [ObservableProperty]
    private string _durationText = "--:--";

    /// <summary>上一句歌词（淡化显示，填充底部空间）。</summary>
    [ObservableProperty]
    private string _previousLyric = string.Empty;

    /// <summary>下一句歌词（淡化显示）。</summary>
    [ObservableProperty]
    private string _nextLyric = string.Empty;

    private double _durationSeconds;

    /// <summary>用户是否正在拖动进度条；拖动期间暂停定时器回写，避免滑块跳回旧位置。</summary>
    public bool IsSeeking { get; set; }

    /// <summary>当前是否有一句可显示的歌词（有时间轴且已经唱到第一句之后）。</summary>
    [ObservableProperty]
    private bool _hasLyricLine;

    /// <summary>当前正在唱的那一句。</summary>
    [ObservableProperty]
    private string _currentLyric = string.Empty;

    /// <summary>没有歌词或正在加载时的提示（有时间轴但还没到第一句时显示一个音符占位）。</summary>
    [ObservableProperty]
    private string _lyricsHint = "打开播放器放首歌，这里会显示封面与歌词";

    /// <summary>是否显示提示文字。</summary>
    [ObservableProperty]
    private bool _hasHint = true;

    /// <summary>是否钉在最上层（盖住所有窗口）；关掉时回到桌面层。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinGlyph))]
    [NotifyPropertyChangedFor(nameof(PinHint))]
    private bool _isPinned;

    /// <summary>位置是否已锁定；锁定后卡片不可拖动。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LockGlyph))]
    [NotifyPropertyChangedFor(nameof(LockHint))]
    private bool _isLocked;

    /// <summary>播放/暂停按钮的图标：播放中显示暂停，暂停时显示播放。</summary>
    public string PlayPauseGlyph => IsPlaying ? "\uE769" : "\uE768";

    /// <summary>图钉图标：钉住后高亮同一枚图钉。</summary>
    public string PinGlyph => "\uE718";

    /// <summary>图钉按钮的提示。</summary>
    public string PinHint => IsPinned ? "取消置顶，回到桌面层" : "钉在最上层，盖住所有窗口";

    /// <summary>锁定按钮的图标：锁定 = 锁，未锁 = 开锁。</summary>
    public string LockGlyph => IsLocked ? "\uE72E" : "\uE785";

    /// <summary>锁定按钮的提示。</summary>
    public string LockHint => IsLocked ? "已锁定位置，点击解锁后可拖动" : "锁定位置，防止误拖动";

    /// <summary>上次保存的位置（DIP）；没拖过时为 null。</summary>
    public (double Left, double Top)? SavedPlacement =>
        _config.Current.MediaWidgetLeft is { } left && _config.Current.MediaWidgetTop is { } top
            ? (left, top)
            : null;

    /// <summary>小组件显示时调用：开始跟随 SMTC 与播放进度。</summary>
    public void Start()
    {
        if (_running || _disposed)
        {
            return;
        }

        _running = true;
        _media.Start();
        _neteaseProbe.WarmUp();
        ApplyNowPlaying(_media.Current);
        _positionTimer.Start();
    }

    /// <summary>小组件隐藏时调用：停掉计时器并取消在途取词，别在后台空转。</summary>
    public void Stop()
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        _positionTimer.Stop();
        _lyricsTimer.Stop();
        CancelLyrics();
        CancelCoverLoad();

        // 下次显示要重新对齐当前歌曲：不然 _trackKey 还在，ApplyNowPlaying 会以为「同一首歌，
        // 不用再取词」，面板就永远停在「正在加载歌词…」。
        _trackKey = string.Empty;
    }

    /// <summary>上一首。</summary>
    [RelayCommand]
    private Task PreviousAsync() => _media.PreviousAsync();

    /// <summary>下一首。</summary>
    [RelayCommand]
    private Task NextAsync() => _media.NextAsync();

    /// <summary>点击封面：暂停 / 播放。先本地切图标，状态最终以 SMTC 事件为准。</summary>
    [RelayCommand]
    private async Task ToggleAsync()
    {
        // 乐观更新：按钮立刻反映用户动作；之后播放器的状态事件会把真实值再同步回来。
        // 不再做「延时回滚」——网易云的状态事件常常比真实暂停/播放晚，回滚会把正确的图标改错。
        IsPlaying = !IsPlaying;
        await _media.ToggleAsync();
    }

    /// <summary>图钉：钉住时盖住所有窗口，取消后回到桌面层。</summary>
    [RelayCommand]
    private async Task TogglePinAsync()
    {
        IsPinned = !IsPinned;
        _config.Current.MediaWidgetPinned = IsPinned;
        await SaveQuietlyAsync("置顶状态");
    }

    /// <summary>锁定 / 解锁拖动（与图钉的置顶是两个独立开关）。</summary>
    [RelayCommand]
    private async Task ToggleLockAsync()
    {
        IsLocked = !IsLocked;
        _config.Current.MediaWidgetLocked = IsLocked;
        await SaveQuietlyAsync("锁定状态");
    }

    /// <summary>拖动结束后记下位置，下次启动还在原处。</summary>
    public void SavePlacement(double left, double top)
    {
        _config.Current.MediaWidgetLeft = Math.Round(left);
        _config.Current.MediaWidgetTop = Math.Round(top);
        _ = SavePlacementAsync();
    }

    private async Task SavePlacementAsync()
    {
        if (_savingPlacement)
        {
            return;
        }

        _savingPlacement = true;
        try
        {
            await SaveQuietlyAsync("位置");
        }
        finally
        {
            _savingPlacement = false;
        }
    }

    private async Task SaveQuietlyAsync(string what)
    {
        try
        {
            await _config.SaveAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "保存音乐小组件{What}失败", what);
        }
    }

    private void OnNowPlayingChanged(MusicNowPlaying? playing)
        => _dispatcher.BeginInvoke(() => ApplyNowPlaying(playing));

    private void ApplyNowPlaying(MusicNowPlaying? playing)
    {
        if (playing is null)
        {
            HasMedia = false;
            IsPlaying = false;
            Cover = null;
            TrackTitle = "没有正在播放的音乐";
            TrackArtist = string.Empty;
            _trackKey = string.Empty;
            _coverUrl = string.Empty;
            CancelCoverLoad();
            ResetLyrics("打开播放器放首歌，这里会显示封面与歌词");
            return;
        }

        HasMedia = true;
        IsPlaying = playing.IsPlaying;
        _sourceAppId = playing.SourceAppId;

        var title = playing.Title;
        var artist = playing.Artist;
        double? duration = null;
        string? songId = null;
        string? coverUrl = null;

        // 网易云的 SMTC 在切歌后要过一会儿才更新标题；内存里的歌曲 id 是当下就变的，
        // 直接读 playingList/fmPlay 能先把新信息显示出来，歌词也立刻按新曲目去取。
        var usedMemoryTrack = false;
        if (IsNeteaseSource() && _neteaseProbe.TryGetNowPlaying(playing.Title, out var memoryTrack))
        {
            title = memoryTrack.Title;
            artist = memoryTrack.Artists;
            duration = memoryTrack.DurationSeconds > 0 ? memoryTrack.DurationSeconds : null;
            songId = memoryTrack.Identity;
            coverUrl = memoryTrack.CoverUrl;
            usedMemoryTrack = !string.Equals(playing.Title, title, StringComparison.Ordinal)
                              || !string.Equals(playing.Artist, artist, StringComparison.Ordinal);
        }

        // SMTC 还在报上一首时，它的封面也是上一首的：这时不能拿它覆盖刚换成的新封面。
        if (!usedMemoryTrack)
        {
            Cover = CoverImage.Decode(playing.Cover, 192, cornerRatio: 0.14);
        }

        UpdateTrack(title, artist, duration, songId, coverUrl);
    }

    private bool IsNeteaseSource() => _sourceAppId.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 把一处「当前曲目」落到界面上：同一首歌只更新播放状态，换歌才重置歌词并重新取词。
    /// SMTC 与网易云内存两条来源都走这里，谁先发现新曲目谁先生效。
    /// </summary>
    private void UpdateTrack(string title, string artist, double? duration, string? songId = null, string? coverUrl = null)
    {
        var key = title + "|" + artist;
        if (string.Equals(key, _trackKey, StringComparison.Ordinal))
        {
            _neteaseDuration = duration ?? _neteaseDuration;

            // 元数据比 SMTC 晚到时，这里补一次封面；否则封面会一直等 SMTC 推送。
            if (!string.IsNullOrWhiteSpace(coverUrl) && !string.Equals(coverUrl, _coverUrl, StringComparison.Ordinal))
            {
                StartCoverLoad(coverUrl, key);
            }

            if (!string.IsNullOrWhiteSpace(songId) && !string.Equals(songId, _neteaseSongId, StringComparison.Ordinal))
            {
                var newlyKnown = string.IsNullOrWhiteSpace(_neteaseSongId);
                _neteaseSongId = songId;

                // 启动时 SMTC 事件可能比内存挂接更早，先用搜索发起过一轮；songId 到手后
                // 换成按 id 取能快不少，歌词还没落地就重新排一次。
                if (newlyKnown && !HasLyricLine && _running)
                {
                    ScheduleLyrics(key, title, artist);
                }
            }

            return;
        }

        _trackKey = key;
        _trackChangedAt = Stopwatch.GetTimestamp();
        _neteaseDuration = duration;
        _neteaseSongId = songId ?? string.Empty;
        _coverUrl = coverUrl ?? string.Empty;
        TrackTitle = title;
        TrackArtist = artist;
        _logger.LogInformation("切歌：{Title} / {Artist}", title, artist);
        ResetLyrics("正在加载歌词…");

        if (!string.IsNullOrWhiteSpace(coverUrl))
        {
            StartCoverLoad(coverUrl, key);
        }

        ScheduleLyrics(key, title, artist);
    }

    /// <summary>
    /// 用元数据里的封面地址先把封面换掉（SMTC 缩略图要等播放器推送，通常慢一拍）。
    /// 下载在后台线程；回来时如果已经切到别的歌，直接丢弃。
    /// </summary>
    private void StartCoverLoad(string url, string trackKey)
    {
        CancelCoverLoad();
        var cts = new CancellationTokenSource();
        _coverCts = cts;
        _coverUrl = url;
        _logger.LogDebug("封面改走元数据地址：{Url}", url);

        _ = Task.Run(async () =>
        {
            var bytes = await CoverDownloader.DownloadAsync(url, cts.Token);
            if (bytes is null || cts.IsCancellationRequested)
            {
                return;
            }

            _ = _dispatcher.BeginInvoke(() =>
            {
                if (!cts.IsCancellationRequested && string.Equals(trackKey, _trackKey, StringComparison.Ordinal))
                {
                    Cover = CoverImage.Decode(bytes, 192, cornerRatio: 0.14);
                    _logger.LogDebug("封面已由元数据地址更新：{Bytes}B", bytes.Length);
                }
            });
        });
    }

    private void CancelCoverLoad()
    {
        if (_coverCts is null)
        {
            return;
        }

        try
        {
            _coverCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _coverCts.Dispose();
        _coverCts = null;
    }

    /// <summary>每 250ms 对一次网易云内存里的曲目：比 SMTC 的事件更早发现换歌。</summary>
    private void SyncNeteaseTrack()
    {
        if (!IsNeteaseSource() || !_neteaseProbe.TryGetNowPlaying(TrackTitle, out var track))
        {
            return;
        }

        UpdateTrack(
            track.Title,
            track.Artists,
            track.DurationSeconds > 0 ? track.DurationSeconds : null,
            track.Identity,
            track.CoverUrl);
    }

    private void ScheduleLyrics(string key, string title, string artist)
    {
        CancelLyrics();
        _lyricsCts = new CancellationTokenSource();
        _pendingKey = key;
        _pendingTitle = title;
        _pendingArtist = artist;

        // 有网易云 songId 时不需要等 SMTC 时长稳定，直接按 id 取词，多等无益。
        _lyricsTimer.Interval = string.IsNullOrWhiteSpace(_neteaseSongId)
            ? LyricsDebounce
            : LyricsDebounceFast;
        _lyricsTimer.Stop();
        _lyricsTimer.Start();
    }

    private async void OnLyricsTick(object? sender, EventArgs e)
    {
        _lyricsTimer.Stop();
        if (_lyricsCts is not { } cts)
        {
            return;
        }

        try
        {
            // 时长用于候选打分：网易云优先用 playingList 里的真实时长，
            // 其它播放器再问 SMTC；拿不到就按无时长匹配，不能因此放弃取词。
            double? duration = _neteaseDuration;
            if (duration is not > 0)
            {
                var position = await _media.TryGetPositionAsync();
                duration = position is { Duration: > 0 } known ? known.Duration : null;
            }

            // 两个源并行取，谁先给出「带时间轴」的结果就先用谁：
            // LRCLIB 有时只给纯文本且响应较慢，先 await 它会把网易云的快结果一起拖住。
            var lrclibTask = _lrclib.GetLyricsAsync(_pendingTitle, _pendingArtist, duration, cts.Token);
            var neteaseTask = string.IsNullOrWhiteSpace(_neteaseSongId)
                ? _netease.GetLyricsAsync(_pendingTitle, _pendingArtist, duration, cts.Token)
                : _netease.GetLyricsByIdAsync(_neteaseSongId, duration, cts.Token);

            var pending = new List<Task<LyricDocument?>>(2) { lrclibTask, neteaseTask };
            LyricDocument? document = null;
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending);
                pending.Remove(finished);

                var candidate = await finished;
                if (candidate is { IsSynced: true })
                {
                    document = candidate;
                    break;
                }

                document ??= candidate;
            }

            if (cts.IsCancellationRequested || !string.Equals(_pendingKey, _trackKey, StringComparison.Ordinal))
            {
                return;
            }

            ApplyLyrics(document);
        }
        catch (OperationCanceledException)
        {
            // 切歌取消：正常路径。
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载歌词失败：{Title} / {Artist}", _pendingTitle, _pendingArtist);
            if (string.Equals(_pendingKey, _trackKey, StringComparison.Ordinal))
            {
                ResetLyrics("歌词加载失败，稍后会自动重试");
            }
        }
    }

    private void ApplyLyrics(LyricDocument? document)
    {
        _document = document ?? LyricDocument.Empty;
        _activeIndex = -2;
        CurrentLyric = string.Empty;
        HasLyricLine = false;

        if (!_document.HasLines)
        {
            HasHint = true;
            LyricsHint = "这首暂时没有找到歌词";
            _logger.LogInformation("歌词未命中：{Title} / {Artist}", TrackTitle, TrackArtist);
            return;
        }

        _logger.LogInformation(
            "歌词已加载：{Title} / {Artist}，来源 {Source}，{Count} 行，时间轴 {Synced}，切歌后 {Elapsed}ms",
            TrackTitle,
            TrackArtist,
            _document.Source,
            _document.Lines.Count,
            _document.IsSynced,
            (long)Stopwatch.GetElapsedTime(_trackChangedAt).TotalMilliseconds);

        if (!_document.IsSynced)
        {
            // 只有纯文本歌词时没有「当前句」，不硬凑一句贴上去。
            HasHint = true;
            LyricsHint = "这首歌没有时间轴歌词";
            return;
        }

        // 有时间轴但还没唱到第一句（前奏）时留一个音符，避免面板看起来像坏了。
        HasHint = true;
        LyricsHint = "\u266A";
        AdvanceLyric(-1);
    }

    private void ResetLyrics(string hint)
    {
        _document = LyricDocument.Empty;
        _activeIndex = -2;
        CurrentLyric = string.Empty;
        HasLyricLine = false;
        HasHint = true;
        LyricsHint = hint;
        PreviousLyric = string.Empty;
        NextLyric = string.Empty;
        Progress = 0;
        PositionText = "00:00";
        _durationSeconds = 0;

        // 换歌从 0 开始重新计时；本地走时只服务「播放器不给时间轴」的兜底路径。
        _playback.Reset(_clock.Elapsed.TotalSeconds);
    }

    private async void OnPositionTick(object? sender, EventArgs e)
    {
        if (_readingPosition || !HasMedia || IsSeeking)
        {
            return;
        }

        // 本地计时不依赖歌词是否已经取到：网易云这类没有时间轴的播放器，
        // 从切歌那一刻就开始累计，歌词晚几秒到也不会从 0 重新开始。
        var estimated = _playback.Advance(_clock.Elapsed.TotalSeconds, IsPlaying);

        // 先对一次曲目：SMTC 的事件有时比内存晚，等事件会白白慢一拍。
        SyncNeteaseTrack();

        if (++_clockLogCounter % 40 == 0)
        {
            _logger.LogDebug(
                "歌词时钟：playing={Playing} synced={Synced} pos={Position:F1} index={Index} timer={Timer}",
                IsPlaying,
                _document.IsSynced,
                estimated,
                _activeIndex,
                _positionTimer.IsEnabled);
        }

        _readingPosition = true;
        try
        {
            var position = await _media.TryGetPositionAsync();

            double seconds;
            if (_sourceAppId.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase)
                && _neteaseProbe.TryGetPosition(out var memoryPosition))
            {
                // 网易云：SMTC 时间轴是 0，但内存里能读到真实进度（AF 的做法），暂停时也能定位到当前句。
                seconds = memoryPosition;
                _playback.Sync(seconds);
            }
            else if (position is { Duration: > 0 } known)
            {
                // 其他播放器：时长非 0 说明时间轴可信，以它为准（也用于校准本地走时）。
                seconds = known.Position;
                _durationSeconds = known.Duration;
                _playback.Sync(seconds);
            }
            else
            {
                // 没有时间轴、也读不到内存：用本地走时推进。
                seconds = estimated;
            }

            if (_neteaseDuration is > 0)
            {
                _durationSeconds = _neteaseDuration.Value;
            }

            UpdateProgress(seconds);

            if (_document.IsSynced)
            {
                AdvanceLyric(_document.FindActiveIndex(seconds));
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "刷新歌词位置失败");
        }
        finally
        {
            _readingPosition = false;
        }
    }

    /// <summary>拖动进度条过程中实时预览时间文本。</summary>
    public void PreviewSeek(double normalizedProgress)
    {
        if (_durationSeconds <= 0)
        {
            return;
        }

        var clamped = Math.Clamp(normalizedProgress, 0, 1);
        Progress = clamped;
        PositionText = FormatTime(clamped * _durationSeconds);
    }

    /// <summary>松开进度条后提交跳转；返回播放器是否支持并接受了此次跳转。</summary>
    public async Task<bool> CommitSeekAsync(double normalizedProgress)
    {
        if (_durationSeconds <= 0)
        {
            return false;
        }

        var targetSeconds = Math.Clamp(normalizedProgress, 0, 1) * _durationSeconds;
        var accepted = await _media.SeekAsync(targetSeconds);
        if (accepted)
        {
            UpdateProgress(targetSeconds);
            _playback.Sync(targetSeconds);
            if (_document.IsSynced)
            {
                AdvanceLyric(_document.FindActiveIndex(targetSeconds));
            }
        }

        return accepted;
    }

    /// <summary>滚轮微调系统音量（每格 ±2%）。</summary>
    public bool TryAdjustVolume(int deltaSteps, out int newPercent)
    {
        newPercent = 0;
        if (!DeskMate.Interop.AudioEndpoint.TryGetVolume(out var current, out _))
        {
            return false;
        }

        var target = Math.Clamp(current + deltaSteps * 2, 0, 100);
        if (!DeskMate.Interop.AudioEndpoint.TrySetVolume(target))
        {
            return false;
        }

        if (target > 0)
        {
            _ = DeskMate.Interop.AudioEndpoint.TrySetMute(false);
        }

        newPercent = target;
        return true;
    }

    /// <summary>刷新进度条与两端时间；总时长未知时只更新时间、进度留 0。</summary>
    private void UpdateProgress(double seconds)
    {
        var position = Math.Max(0, seconds);
        PositionText = FormatTime(position);
        if (_durationSeconds <= 0)
        {
            Progress = 0;
            DurationText = "--:--";
            return;
        }

        Progress = Math.Clamp(position / _durationSeconds, 0, 1);
        DurationText = FormatTime(_durationSeconds);
    }

    private static string FormatTime(double seconds)
    {
        var value = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return value.TotalHours >= 1
            ? $"{(int)value.TotalHours}:{value.Minutes:D2}:{value.Seconds:D2}"
            : $"{(int)value.TotalMinutes:D2}:{value.Seconds:D2}";
    }

    /// <summary>推进到当前行。只有行号真的变了才改界面，避免每 250ms 触发一次无意义的属性通知。</summary>
    private void AdvanceLyric(int index)
    {
        if (index == _activeIndex)
        {
            return;
        }

        _activeIndex = index;
        var text = index >= 0 && index < _document.Lines.Count ? _document.Lines[index].Text : string.Empty;
        HasLyricLine = !string.IsNullOrWhiteSpace(text);
        HasHint = !HasLyricLine && LyricsHint.Length > 0;

        // 前后各留一句淡化显示，既填充底部空间，也能看出歌词走向。
        PreviousLyric = index > 0 && index - 1 < _document.Lines.Count
            ? _document.Lines[index - 1].Text
            : string.Empty;
        NextLyric = index + 1 >= 0 && index + 1 < _document.Lines.Count
            ? _document.Lines[index + 1].Text
            : string.Empty;

        // 先翻可见性再改文本：窗口靠 CurrentLyric 的变化触发淡入，
        // 顺序反了会在第一句时因为「行还不可见」而丢掉那次动画。
        CurrentLyric = text;
    }

    private void CancelLyrics()
    {
        _lyricsTimer.Stop();
        if (_lyricsCts is null)
        {
            return;
        }

        try
        {
            _lyricsCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已经释放过，忽略。
        }

        _lyricsCts.Dispose();
        _lyricsCts = null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
        _media.NowPlayingChanged -= OnNowPlayingChanged;
    }
}
