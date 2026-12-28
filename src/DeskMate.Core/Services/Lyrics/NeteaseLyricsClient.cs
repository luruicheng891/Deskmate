using System.Collections.Concurrent;
using DeskMate.Core.Models;
using Lyricify.Lyrics.Providers.Web.Netease;
using Lyricify.Lyrics.Searchers;
using Microsoft.Extensions.Logging;

namespace DeskMate.Core.Services.Lyrics;

/// <summary>
/// 网易云歌词兜底。
/// <para>
/// 移植自 AF-Media-Bar 的 <c>NetEaseSearchLyricsProvider</c>：先用曲名 + 歌手搜歌曲 id，
/// 再按 id 取行级 LRC。LRCLIB 对中文歌的覆盖不稳，这条兜底让大部分华语曲目也能出词。
/// </para>
/// <para>
/// 与 AF 的差异：小组件只需要正文，不做逐字/译文双端点合并，也不区分「当前播放器是不是网易云」；
/// 搜索和取词各自带 6 秒超时，结果按曲目缓存。
/// </para>
/// </summary>
public sealed class NeteaseLyricsClient
{
    private const string Source = "Netease";
    private const int CacheLimit = 48;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(6);

    private readonly Api _api = new();
    private readonly ISearcher _searcher = Searchers.Netease.GetSearcher();
    private readonly ILogger<NeteaseLyricsClient> _logger;
    private readonly ConcurrentDictionary<string, LyricDocument> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>构造网易云兜底客户端。</summary>
    public NeteaseLyricsClient(ILogger<NeteaseLyricsClient> logger) => _logger = logger;

    /// <summary>按曲名与歌手取词；找不到时返回 null。</summary>
    public async Task<LyricDocument?> GetLyricsAsync(
        string title,
        string artist,
        double? durationSeconds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
        {
            return null;
        }

        var key = CacheKey(title, artist, durationSeconds);
        if (_cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        try
        {
            var document = await SearchAndFetchAsync(title, artist, durationSeconds, cancellationToken);
            if (document is not null)
            {
                Cache(key, document);
            }

            return document;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "网易云取词失败：{Title} / {Artist}", title, artist);
            return null;
        }
    }

    /// <summary>
    /// 已知歌曲 id 时直接取词：省掉一次搜索，切歌后歌词能快一拍。
    /// 网易云内存读取会给出当前 songId，这是首选路径。
    /// </summary>
    public async Task<LyricDocument?> GetLyricsByIdAsync(
        string identity,
        double? durationSeconds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(identity))
        {
            return null;
        }

        var key = $"id:{identity}|{(durationSeconds is > 0 ? (int)Math.Round(durationSeconds.Value) : 0)}";
        if (_cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        try
        {
            var document = await FetchByIdAsync(identity, durationSeconds, cancellationToken);
            if (document is not null)
            {
                Cache(key, document);
            }

            return document;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "网易云按 id 取词失败：{Id}", identity);
            return null;
        }
    }

    private async Task<LyricDocument?> SearchAndFetchAsync(
        string title,
        string artist,
        double? durationSeconds,
        CancellationToken cancellationToken)
    {
        var request = new LyricsRequest(title, artist, string.Empty, durationSeconds);
        var queries = new[]
        {
            $"{title} {artist}".Trim(),
            $"{LyricsMetadataNormalizer.Normalize(title)} {LyricsMetadataNormalizer.Normalize(artist)}".Trim(),
        }.Distinct(StringComparer.Ordinal);

        foreach (var query in queries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            IReadOnlyList<ISearchResult>? candidates;
            try
            {
                candidates = (await _searcher.SearchForResults(query).WaitAsync(RequestTimeout, cancellationToken))
                    ?.ToList();
            }
            catch (TimeoutException)
            {
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "网易云搜索失败：{Query}", query);
                continue;
            }

            var best = PickBest(request, candidates ?? []);
            if (best is null)
            {
                continue;
            }

            var document = await FetchByIdAsync(best.Id, request.DurationSeconds, cancellationToken);
            if (document is not null)
            {
                return document;
            }
        }

        return null;
    }

    private static NeteaseSearchResult? PickBest(LyricsRequest request, IReadOnlyList<ISearchResult> candidates)
    {
        NeteaseSearchResult? best = null;
        var bestScore = 0;
        foreach (var candidate in candidates.OfType<NeteaseSearchResult>())
        {
            if (string.IsNullOrWhiteSpace(candidate.Id))
            {
                continue;
            }

            // 歌手是数组：取与请求最匹配的那一个参与打分，避免「A / B」被当成一个陌生名字。
            var score = candidate.Artists is { Length: > 0 }
                ? candidate.Artists.Max(artist => LyricsMetadataScore.Calculate(
                    request, candidate.Title, artist, candidate.Album, candidate.DurationMs / 1000d))
                : LyricsMetadataScore.Calculate(
                    request, candidate.Title, null, candidate.Album, candidate.DurationMs / 1000d);

            if (score >= LyricsMetadataScore.MinimumScore && score > bestScore)
            {
                best = candidate;
                bestScore = score;
            }
        }

        return best;
    }

    private async Task<LyricDocument?> FetchByIdAsync(
        string identity,
        double? durationSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            var lyric = await _api.GetLyric(identity).WaitAsync(RequestTimeout, cancellationToken);
            if (lyric is not { Code: 200 } || lyric.Nolyric)
            {
                return null;
            }

            var body = lyric.Lrc?.Lyric;
            if (string.IsNullOrWhiteSpace(body))
            {
                return null;
            }

            var document = LyricsTextParser.Parse(
                body,
                durationSeconds,
                filterInfoLines: true,
                Source);
            return document.HasLines ? document : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "网易云取词请求失败：{Id}", identity);
            return null;
        }
    }

    private void Cache(string key, LyricDocument document)
    {
        if (_cache.Count >= CacheLimit)
        {
            _cache.Clear();
        }

        _cache[key] = document;
    }

    private static string CacheKey(string title, string artist, double? durationSeconds)
        => $"{LyricsMetadataNormalizer.Normalize(title)}|{LyricsMetadataNormalizer.Normalize(artist)}|"
           + (durationSeconds is > 0 ? ((int)Math.Round(durationSeconds.Value)).ToString() : "0");
}
