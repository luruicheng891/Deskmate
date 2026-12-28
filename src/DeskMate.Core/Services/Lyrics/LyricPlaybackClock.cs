namespace DeskMate.Core.Services.Lyrics;

/// <summary>
/// 歌词推进用的播放时钟。
/// <para>
/// 正常情况直接用播放器给的 SMTC 时间轴；但有些播放器（实测网易云）始终报 0，
/// 这时退化成「切歌后累计的播放时长」：只在播放中累加，暂停时停住，换歌清零。
/// 抽成纯类型是为了能在测试里钉住这条兜底路径。
/// </para>
/// </summary>
public sealed class LyricPlaybackClock
{
    private double _lastSeconds;
    private double _position;

    /// <summary>当前估算的播放位置（秒）。</summary>
    public double Position => _position;

    /// <summary>换歌时清零，并把计时锚点挪到当前时刻。</summary>
    public void Reset(double nowSeconds)
    {
        _lastSeconds = nowSeconds;
        _position = 0;
    }

    /// <summary>
    /// 推进本地时钟并返回当前估算位置。
    /// </summary>
    /// <param name="nowSeconds">当前时刻（秒），调用方用同一个时间源。</param>
    /// <param name="playing">是否正在播放；暂停时不累加。</param>
    public double Advance(double nowSeconds, bool playing)
    {
        // 界面卡顿或系统睡眠会带来很大的跨度，夹到 1 秒，避免歌词一下跳一大段。
        var delta = Math.Clamp(nowSeconds - _lastSeconds, 0, 1);
        _lastSeconds = nowSeconds;
        if (playing)
        {
            _position += delta;
        }

        return _position;
    }

    /// <summary>用播放器的真实时间轴校准本地时钟。</summary>
    public void Sync(double position) => _position = Math.Max(0, position);
}
