using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskMate.Core.Services.Media;

/// <summary>从网易云元数据文件里解析出的一首曲目。</summary>
public readonly record struct NeteaseTrackInfo(
    string Identity,
    string Title,
    string Artists,
    string Album,
    double DurationSeconds,
    string CoverUrl);

/// <summary>
/// 读取网易云客户端的 playingList / fmPlay，按内存里读到的歌曲 id 找当前曲目。
/// <para>
/// 移植自 AF-Media-Bar 的 <c>NetEaseTrackMetadataReader</c>：SMTC 在切歌后要过一会儿才更新标题，
/// 而客户端在切歌当下就把曲目写进了这两个文件；直接读文件能让小组件的信息几乎立刻跟上。
/// </para>
/// <para>
/// 私人FM 不会写 playingList，当前曲目只在 fmPlay 的 <c>currentIndex</c> 上；按索引兜底时必须与 SMTC 的曲名对得上，
/// 否则宁可不用，也不要把另一首歌的信息挂到当前曲目上。
/// </para>
/// </summary>
internal static class NeteaseMetadataReader
{
    private static readonly string FileDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NetEase",
        "CloudMusic",
        "WebData",
        "file");

    internal static bool TryRead(string identity, string? expectedTitle, out NeteaseTrackInfo info)
    {
        info = default;
        if (string.IsNullOrWhiteSpace(identity))
        {
            return false;
        }

        return TryReadPlayingList(identity, out info) || TryReadFmQueue(identity, expectedTitle, out info);
    }

    private static bool TryReadPlayingList(string identity, out NeteaseTrackInfo info)
    {
        info = default;
        var json = ReadFile(Path.Combine(FileDirectory, "playingList"));
        if (json is null)
        {
            return false;
        }

        NeteasePlaylist? playlist;
        try
        {
            playlist = JsonSerializer.Deserialize<NeteasePlaylist>(json);
        }
        catch (JsonException)
        {
            // 客户端正在写这个文件：内容被截断，等下一轮。
            return false;
        }

        var item = playlist?.List?.FirstOrDefault(candidate => candidate.Identity == identity);
        if (item?.Track is not { } track || string.IsNullOrWhiteSpace(track.Name))
        {
            return false;
        }

        info = new NeteaseTrackInfo(
            identity,
            track.Name,
            string.Join(',', track.Artists.Select(artist => artist.Name).Where(name => !string.IsNullOrWhiteSpace(name))),
            track.Album?.Name ?? string.Empty,
            ResolveDuration(track.Duration, track.Dt),
            track.Album?.ResolvedCover ?? string.Empty);
        return true;
    }

    private static bool TryReadFmQueue(string identity, string? expectedTitle, out NeteaseTrackInfo info)
    {
        info = default;
        var json = ReadFile(Path.Combine(FileDirectory, "fmPlay"));
        if (json is null)
        {
            return false;
        }

        NeteaseFmQueue? queue;
        try
        {
            queue = JsonSerializer.Deserialize<NeteaseFmQueue>(json);
        }
        catch (JsonException)
        {
            return false;
        }

        if (queue?.Queue is not { Count: > 0 } tracks)
        {
            return false;
        }

        var track = tracks.FirstOrDefault(candidate => string.Equals(candidate.Identity, identity, StringComparison.Ordinal));
        if (track is null)
        {
            if (queue.CurrentIndex < 0 || queue.CurrentIndex >= tracks.Count)
            {
                return false;
            }

            track = tracks[queue.CurrentIndex];
            if (!TitlesDescribeTheSameTrack(expectedTitle, track.Name))
            {
                return false;
            }
        }

        info = new NeteaseTrackInfo(
            identity,
            track.Name,
            string.Join(',', (track.Artists ?? []).Select(artist => artist.Name).Where(name => !string.IsNullOrWhiteSpace(name))),
            track.Album?.Name ?? string.Empty,
            ResolveDuration(track.Duration, track.Dt),
            track.Album?.ResolvedCover ?? string.Empty);
        return !string.IsNullOrWhiteSpace(info.Title);
    }

    private static string? ReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static bool TitlesDescribeTheSameTrack(string? expectedTitle, string? queueTitle)
    {
        if (string.IsNullOrWhiteSpace(expectedTitle) || string.IsNullOrWhiteSpace(queueTitle))
        {
            return false;
        }

        var expected = expectedTitle.Trim();
        var actual = queueTitle.Trim();
        return expected.Contains(actual, StringComparison.OrdinalIgnoreCase)
               || actual.Contains(expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>元数据里的时长可能是毫秒或秒，按量级择一；超出播放器合理范围时返回 0。</summary>
    private static double ResolveDuration(double duration, double dt)
    {
        var value = duration > 0 ? duration : dt;
        if (value <= 0 || value >= 86_400_000)
        {
            return 0;
        }

        var seconds = value < 1000 ? value : value / 1000.0;
        return seconds is > 0 and < 86_400 ? seconds : 0;
    }
}

file sealed record NeteasePlaylistArtist([property: JsonPropertyName("name")] string Name);

file sealed record NeteasePlaylistAlbum(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("cover")] string? Cover,
    [property: JsonPropertyName("picUrl")] string? PicUrl)
{
    public string ResolvedCover => !string.IsNullOrWhiteSpace(Cover) ? Cover : PicUrl ?? string.Empty;
}

file sealed record NeteasePlaylistTrack(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("artists")] NeteasePlaylistArtist[] Artists,
    [property: JsonPropertyName("album")] NeteasePlaylistAlbum? Album,
    [property: JsonPropertyName("duration")] double Duration = 0,
    [property: JsonPropertyName("dt")] double Dt = 0);

file sealed record NeteasePlaylistItem(
    [property: JsonPropertyName("id")] string Identity,
    [property: JsonPropertyName("track")] NeteasePlaylistTrack? Track);

file sealed record NeteasePlaylist([property: JsonPropertyName("list")] List<NeteasePlaylistItem>? List);

file sealed record NeteaseFmTrack(
    [property: JsonPropertyName("id")] string Identity,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("artists")] NeteasePlaylistArtist[]? Artists,
    [property: JsonPropertyName("album")] NeteasePlaylistAlbum? Album,
    [property: JsonPropertyName("duration")] double Duration = 0,
    [property: JsonPropertyName("dt")] double Dt = 0);

file sealed record NeteaseFmQueue(
    [property: JsonPropertyName("currentIndex")] int CurrentIndex,
    [property: JsonPropertyName("queue")] List<NeteaseFmTrack>? Queue);
