using DeskMate.Core.Models;
using DeskMate.Core.Services.Lyrics;
using Xunit;

namespace DeskMate.Tests.Services;

/// <summary>
/// 歌词解析与选行。实现移植自 AF-Media-Bar：LRC 交给 Lyricify 解析，
/// 这里钉住小组件依赖的三条规则 —— 时间轴保留、结束时间补齐、署名行过滤。
/// </summary>
public class LyricsTests
{
    [Fact]
    public void Parse_Lrc_KeepsTimelineAndFillsLineEnds()
    {
        const string lrc = """
            [00:01.00]第一句
            [00:03.50]第二句
            [00:06.00]第三句
            """;

        var document = LyricsTextParser.Parse(lrc, durationSeconds: 10);

        Assert.True(document.IsSynced);
        Assert.Equal(3, document.Lines.Count);
        Assert.Equal(1.0, document.Lines[0].Start, 3);
        Assert.Equal(3.5, document.Lines[0].End, 3);
        Assert.Equal(3.5, document.Lines[1].Start, 3);
        Assert.Equal(6.0, document.Lines[1].End, 3);
        // 末行没有下一行时用曲目时长补齐。
        Assert.Equal(10.0, document.Lines[2].End, 3);
    }

    [Fact]
    public void Parse_DropsCreditLines()
    {
        const string lrc = """
            [00:00.00]作词 : 某人
            [00:01.00]作曲 : 某人
            [00:02.00]第一句正文
            [00:05.00]第二句正文
            [00:08.00]第三句正文
            """;

        var document = LyricsTextParser.Parse(lrc, durationSeconds: 12);

        Assert.Equal(
            new[] { "第一句正文", "第二句正文", "第三句正文" },
            document.Lines.Select(line => line.Text).ToArray());
    }

    [Fact]
    public void Parse_PlainText_IsMarkedUnsynced()
    {
        var document = LyricsTextParser.Parse("第一句\n第二句\n\n第三句");

        Assert.False(document.IsSynced);
        Assert.Equal(3, document.Lines.Count);
        Assert.Equal(-1, document.FindActiveIndex(100));
    }

    [Fact]
    public void FindActiveIndex_PicksTheLastLineThatStarted()
    {
        var document = LyricsTextParser.Parse("""
            [00:01.00]A
            [00:03.00]B
            [00:05.00]C
            """, durationSeconds: 8);

        Assert.Equal(-1, document.FindActiveIndex(0.5));
        Assert.Equal(0, document.FindActiveIndex(1.0));
        Assert.Equal(0, document.FindActiveIndex(2.9));
        Assert.Equal(1, document.FindActiveIndex(3.0));
        Assert.Equal(2, document.FindActiveIndex(99));
    }

    [Fact]
    public void EmptyDocument_HasNoLinesAndNoActiveIndex()
    {
        Assert.Empty(LyricDocument.Empty.Lines);
        Assert.False(LyricDocument.Empty.HasLines);
        Assert.Equal(-1, LyricDocument.Empty.FindActiveIndex(10));
    }

    /// <summary>
    /// 播放器不报时间轴（网易云）时靠本地走时推进；暂停必须停住，否则歌词会自己跑。
    /// </summary>
    [Fact]
    public void PlaybackClock_AdvancesWhilePlayingAndStopsWhenPaused()
    {
        var clock = new LyricPlaybackClock();
        clock.Reset(10);

        Assert.Equal(0.25, clock.Advance(10.25, playing: true), 3);
        Assert.Equal(0.50, clock.Advance(10.50, playing: true), 3);

        // 暂停的那一段不累加。
        Assert.Equal(0.50, clock.Advance(15.50, playing: false), 3);
        Assert.Equal(0.75, clock.Advance(15.75, playing: true), 3);
    }

    /// <summary>真实时间轴可用了就校准过去，避免两套时钟各走各的。</summary>
    [Fact]
    public void PlaybackClock_SyncsToThePlayerTimeline()
    {
        var clock = new LyricPlaybackClock();
        clock.Reset(0);
        clock.Advance(1, playing: true);

        clock.Sync(42.5);

        Assert.Equal(42.5, clock.Position, 3);
        // 距离上一次 Advance（1 秒）已经过了 1 秒，本地时钟接着走。
        Assert.Equal(43.5, clock.Advance(2, playing: true), 3);
    }
}
