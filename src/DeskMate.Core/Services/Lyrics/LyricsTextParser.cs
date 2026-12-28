using System.Text.RegularExpressions;
using DeskMate.Core.Models;
using Lyricify.Lyrics.Helpers;
using Lyricify.Lyrics.Helpers.Optimization;
using Lyricify.Lyrics.Models;

namespace DeskMate.Core.Services.Lyrics;

/// <summary>
/// 把在线歌词文本解析成 <see cref="LyricDocument"/>。
/// <para>
/// 移植自 AF-Media-Bar 的 <c>LyricsTextParser</c>：格式识别与行模型交给 Lyricify（与 AF 同一个库），
/// 这里保留 AF 的两条关键规则 —— 丢掉「作词/作曲/制作」等信息行、给缺失的结束时间补上下一行起点。
/// 小组件只展示正文，因此逐字时间轴、译文与音译没有一起搬过来。
/// </para>
/// </summary>
public static partial class LyricsTextParser
{
    /// <summary>末行既没有结束时间也没有曲目时长时使用的尾部时长（秒），与 AF 一致。</summary>
    public const double DefaultTailSeconds = 5;

    /// <summary>
    /// 解析歌词文本。
    /// </summary>
    /// <param name="rawText">LRC（带时间轴）或纯文本歌词。</param>
    /// <param name="durationSeconds">曲目时长，用于补齐末行结束时间。</param>
    /// <param name="filterInfoLines">是否丢弃作者、作曲、制作等信息行。</param>
    /// <param name="source">来源标识，写进文档用于诊断。</param>
    public static LyricDocument Parse(
        string? rawText,
        double? durationSeconds = null,
        bool filterInfoLines = true,
        string source = "LRCLIB")
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return LyricDocument.Empty;
        }

        if (!HasTimestamps().IsMatch(rawText))
        {
            // 纯文本歌词：没有时间轴，按行静态展示，不参与滚动选行。
            var plain = rawText
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Where(line => line.Length > 0)
                .Select(line => new LyricLine(0, 0, line))
                .ToArray();
            return new LyricDocument(plain, false, source);
        }

        LyricsData? data;
        try
        {
            data = ParseHelper.ParseLyrics(rawText, LyricsRawTypes.Lrc);
        }
        catch (Exception)
        {
            // 解析失败时退回逐行文本，至少让用户看到歌词，而不是一片空白。
            return ParsePlainFallback(rawText, source);
        }

        if (data?.Lines is not { Count: > 0 })
        {
            return ParsePlainFallback(rawText, source);
        }

        var dropMask = filterInfoLines ? ResolveDropMask(data.Lines, durationSeconds) : new bool[data.Lines.Count];
        var drafts = new List<(double Start, double? End, string Text)>(data.Lines.Count);

        for (var i = 0; i < data.Lines.Count; i++)
        {
            var line = data.Lines[i];
            if (line.StartTime is not { } startMilliseconds || (i < dropMask.Length && dropMask[i]))
            {
                continue;
            }

            var text = (line.SubLine is not null ? line.FullText : line.Text)?.Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            drafts.Add((
                startMilliseconds / 1000d,
                line.EndTime is { } endMilliseconds ? endMilliseconds / 1000d : null,
                text));
        }

        if (drafts.Count == 0)
        {
            // 整首都只有信息行时宁可全显示，也不要给用户一个空面板。
            return filterInfoLines
                ? Parse(rawText, durationSeconds, filterInfoLines: false, source)
                : LyricDocument.Empty;
        }

        return new LyricDocument(ResolveLines(drafts, durationSeconds), true, source);
    }

    /// <summary>
    /// 行草稿规范化：排序并补齐结束时间。规则与 AF 的 <c>LyricTimingPolicy</c> 相同：
    /// 显式结束时间优先，其次下一行起点，再次曲目时长，最后固定尾部 5 秒。
    /// </summary>
    private static List<LyricLine> ResolveLines(List<(double Start, double? End, string Text)> drafts, double? durationSeconds)
    {
        var trackDuration = durationSeconds is { } value && double.IsFinite(value) && value > 0 ? value : 0;
        var ordered = drafts.OrderBy(draft => draft.Start).ToList();
        var lines = new List<LyricLine>(ordered.Count);

        for (var i = 0; i < ordered.Count; i++)
        {
            var (start, explicitEnd, text) = ordered[i];
            double end;
            if (explicitEnd is { } candidate && candidate > start)
            {
                end = candidate;
            }
            else if (i + 1 < ordered.Count && ordered[i + 1].Start > start)
            {
                end = ordered[i + 1].Start;
            }
            else if (trackDuration > start)
            {
                end = trackDuration;
            }
            else
            {
                end = start + DefaultTailSeconds;
            }

            lines.Add(new LyricLine(start, end, text));
        }

        return lines;
    }

    /// <summary>信息行判定失败只是显示优化，不能据此清空歌词。</summary>
    private static bool[] ResolveDropMask(List<ILineInfo> lines, double? durationSeconds)
    {
        try
        {
            var track = new TrackMetadata { DurationMs = ToDurationMilliseconds(durationSeconds) };
            var flagged = InfoLines.CheckInfoLines(lines, track);
            return flagged.Count == lines.Count ? LyricsInfoLinePolicy.ResolveDropMask(flagged) : new bool[lines.Count];
        }
        catch (Exception)
        {
            return new bool[lines.Count];
        }
    }

    private static int? ToDurationMilliseconds(double? seconds) =>
        seconds is { } value && double.IsFinite(value) && value > 0 ? (int)Math.Round(value * 1000) : null;

    private static LyricDocument ParsePlainFallback(string rawText, string source)
    {
        var lines = rawText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !HasTimestamps().IsMatch(line))
            .Select(line => new LyricLine(0, 0, line))
            .ToArray();
        return new LyricDocument(lines, false, source);
    }

    [GeneratedRegex(@"\[\d{1,3}:\d{1,2}([.:]\d{1,3})?\]")]
    private static partial Regex HasTimestamps();
}

/// <summary>
/// 信息行过滤阈值：与 AF 的 <c>LyricInfoLinePolicy</c> 完全一致 ——
/// 被判为信息行的比例超过一半、或者过滤后一行不剩时，整体放弃过滤。
/// </summary>
internal static class LyricsInfoLinePolicy
{
    internal const double MaximumDropRatio = 0.5;

    internal static bool[] ResolveDropMask(IReadOnlyList<bool> flaggedLines)
    {
        if (flaggedLines.Count == 0)
        {
            return [];
        }

        var flagged = flaggedLines.Count(value => value);
        if (flagged == 0 || flagged == flaggedLines.Count || flagged > flaggedLines.Count * MaximumDropRatio)
        {
            return new bool[flaggedLines.Count];
        }

        return flaggedLines.ToArray();
    }
}
