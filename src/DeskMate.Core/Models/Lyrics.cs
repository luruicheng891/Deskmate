namespace DeskMate.Core.Models;

/// <summary>
/// 一行歌词：起始/结束秒数与文本。结束时间由解析器补齐（下一行起点或曲目时长），
/// 呈现层只按位置选行，不再自行推断窗口。
/// </summary>
public sealed record LyricLine(double Start, double End, string Text);

/// <summary>
/// 一首曲目的歌词文档。移植自 AF-Media-Bar 的 <c>LyricDocument</c>，去掉了逐字/译文等小组件用不到的部分。
/// </summary>
/// <param name="Lines">按起始时间升序的歌词行；无时间轴歌词的 Start/End 都是 0。</param>
/// <param name="IsSynced">是否有时间轴（LRC 等）；纯文本歌词为 false。</param>
/// <param name="Source">来源标识，只用于诊断（如 LRCLIB）。</param>
public sealed record LyricDocument(IReadOnlyList<LyricLine> Lines, bool IsSynced, string Source)
{
    /// <summary>没有歌词时的空文档。</summary>
    public static LyricDocument Empty { get; } = new([], false, "none");

    /// <summary>是否有可显示的歌词行。</summary>
    public bool HasLines => Lines.Count > 0;

    /// <summary>
    /// 按播放位置找当前行：最后一个 Start &lt;= <paramref name="seconds"/> 的行。
    /// 没有时间轴或还没到第一行时返回 -1；呈现层据此决定是否高亮。
    /// </summary>
    public int FindActiveIndex(double seconds)
    {
        if (!IsSynced || Lines.Count == 0)
        {
            return -1;
        }

        var low = 0;
        var high = Lines.Count - 1;
        var result = -1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (Lines[middle].Start <= seconds)
            {
                result = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return result;
    }
}
