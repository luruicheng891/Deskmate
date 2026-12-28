using System.Text;
using System.Text.RegularExpressions;
using F23.StringSimilarity;

namespace DeskMate.Core.Services.Lyrics;

/// <summary>
/// 一次取词的元数据。字段与 AF-Media-Bar 的 <c>LyricsRequest</c> 对齐，
/// 只保留小组件需要的部分（曲名、歌手、专辑、时长）。
/// </summary>
internal sealed record LyricsRequest(string Title, string Artist, string Album, double? DurationSeconds)
{
    /// <summary>本次取词固定的歌手分隔符；空表示不拆分。</summary>
    public string ArtistSeparators { get; init; } = string.Empty;
}

/// <summary>元数据归一化：NFKC + 空白折叠。与 AF 的 <c>LyricsMetadataNormalizer</c> 相同。</summary>
internal static partial class LyricsMetadataNormalizer
{
    internal static string Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return MultipleWhitespaces().Replace(value.Normalize(NormalizationForm.FormKC), " ").Trim();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultipleWhitespaces();
}

/// <summary>按请求里的自定义分隔符拆分歌手。移植自 AF 的 <c>LyricsArtistPolicy</c>。</summary>
internal static class LyricsArtistPolicy
{
    internal static string[] Split(LyricsRequest request) => Split(request.Artist, request.ArtistSeparators);

    internal static string[] Split(string? artist, string? customSeparators)
    {
        var separators = (customSeparators ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(separator => !string.IsNullOrWhiteSpace(separator))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(separator => separator.Length)
            .ToArray();

        var text = artist ?? string.Empty;
        if (separators.Length == 0)
        {
            return [text];
        }

        var artists = new List<string>();
        var start = 0;
        for (var index = 0; index < text.Length;)
        {
            var separator = separators.FirstOrDefault(value =>
                text.AsSpan(index).StartsWith(value.AsSpan(), StringComparison.OrdinalIgnoreCase));
            if (separator is null)
            {
                index++;
                continue;
            }

            Add(text[start..index]);
            index += separator.Length;
            start = index;
        }

        Add(text[start..]);
        return artists.Count == 0 ? [string.Empty] : artists.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        void Add(string value)
        {
            value = value.Trim();
            if (value.Length > 0)
            {
                artists.Add(value);
            }
        }
    }
}

/// <summary>
/// 搜索词构造：标题与歌手各给「原写法 + 归一化写法」，供 LRCLIB 逐轮重试。
/// 移植自 AF 的 <c>LyricsSearchQueryPolicy</c>。
/// </summary>
internal static partial class LyricsSearchQueryPolicy
{
    internal static IReadOnlyList<string> BuildTitleVariants(LyricsRequest request)
    {
        var title = WithoutTranslation(request.Title);
        return new[] { title, LyricsMetadataNormalizer.Normalize(title) }
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    internal static IReadOnlyList<string> BuildArtists(LyricsRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ArtistSeparators))
        {
            return [WithoutTranslation(request.Artist)];
        }

        var artists = LyricsArtistPolicy.Split(request).Select(WithoutTranslation).ToArray();
        return artists.Prepend(string.Join(" ", artists)).Distinct(StringComparer.Ordinal).ToArray();
    }

    private static string WithoutTranslation(string value)
    {
        var match = TranslationSuffix().Match(value);
        return match.Success && !VersionSuffix().IsMatch(match.Value) ? value[..match.Index].Trim() : value.Trim();
    }

    [GeneratedRegex(@"\s*[（(][^（）()]*[\p{IsCJKUnifiedIdeographs}][^（）()]*[）)]\s*$")]
    private static partial Regex TranslationSuffix();

    [GeneratedRegex("现场|現場|伴奏|翻唱|混音|重制|重製|倍速|live|remix|cover|acoustic|instrumental", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionSuffix();
}

/// <summary>
/// 曲目匹配分：标题 40% + 歌手 40% + 专辑 10% + 时长 10%，低于 60 分不采纳。
/// 权重、阈值与时长衰减曲线全部沿用 AF 的 <c>LyricsMetadataScore</c>。
/// </summary>
internal static partial class LyricsMetadataScore
{
    internal const int MinimumScore = 60;
    private const double TitleWeight = 0.40;
    private const double ArtistWeight = 0.40;
    private const double AlbumWeight = 0.10;
    private const double DurationWeight = 0.10;

    private static readonly JaroWinkler Similarity = new();

    internal static int Calculate(LyricsRequest request, string? title, string? artist, string? album, double? duration)
    {
        var requestArtists = LyricsArtistPolicy.Split(request);
        var candidateArtists = LyricsArtistPolicy.Split(artist, request.ArtistSeparators);
        if (candidateArtists.Length == 0)
        {
            candidateArtists = [string.Empty];
        }

        var titleScore = Compare(request.Title, title);
        var artistScore = (from requestArtist in requestArtists
                           from candidateArtist in candidateArtists
                           select Compare(requestArtist, candidateArtist)).DefaultIfEmpty(0).Max();
        var albumScore = Compare(request.Album, album);
        var durationScore = CompareDuration(request.DurationSeconds, duration);
        var total = 100 * (TitleWeight * titleScore + ArtistWeight * artistScore
                           + AlbumWeight * albumScore + DurationWeight * durationScore);
        return (int)Math.Round(total);
    }

    private static double Compare(string? left, string? right)
    {
        left = LyricsMetadataNormalizer.Normalize(left).ToLowerInvariant();
        right = LyricsMetadataNormalizer.Normalize(right).ToLowerInvariant();
        if (left.Length == 0 && right.Length == 0)
        {
            return 1;
        }

        return left.Length == 0 || right.Length == 0 ? 0 : Similarity.Similarity(left, right);
    }

    private static double CompareDuration(double? local, double? remote)
    {
        if (local is not > 0 || remote is not > 0 || !double.IsFinite(local.Value) || !double.IsFinite(remote.Value))
        {
            return 0;
        }

        var difference = Math.Abs(local.Value - remote.Value);
        if (difference <= 1)
        {
            return 1;
        }

        return difference >= 10 ? 0 : 1 - (difference - 1) / 9;
    }
}
