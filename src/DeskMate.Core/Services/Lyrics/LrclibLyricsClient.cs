using System.Collections.Concurrent;
using DeskMate.Core.Models;
using Lyricify.Lyrics.Providers.Web.LRCLIB;
using Microsoft.Extensions.Logging;

namespace DeskMate.Core.Services.Lyrics;

/// <summary>
/// LRCLIB 取词客户端。
/// <para>
/// 移植自 AF-Media-Bar 的 <c>LrclibLyricsProvider</c>：搜索与候选模型交给 Lyricify（同一个 API），
/// 采纳规则仍是 AF 的那一套 —— 按标题/歌手/专辑/时长算分，低于 60 分不采纳；
/// 标题与歌手各给「原写法 + 归一化写法」两轮，命中即停。
/// </para>
/// <para>
/// 小组件场景的两处适配：
/// 1. AF 的取词由后台协调器带预算调度，这里给每次搜索加 6 秒超时，超时直接放弃，不阻塞播放；
/// 2. 结果按「曲名|歌手|时长」缓存，切歌来回切同一个应用时不重复请求网络。
/// </para>
/// </summary>
public sealed class LrclibLyricsClient
{
    private const string Source = "LRCLIB";
    private const int CacheLimit = 48;

    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(6);

    private readonly Api _api = new();
    private readonly ILogger<LrclibLyricsClient> _logger;
    private readonly ConcurrentDictionary<string, LyricDocument> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>构造取词客户端。</summary>
    public LrclibLyricsClient(ILogger<LrclibLyricsClient> logger) => _logger = logger;

    /// <summary>
    /// 按曲名与歌手取词。返回 null 表示没找到或请求失败；返回的空文档不会进缓存。
    /// </summary>
    public async Task<LyricDocument?> GetLyricsAsync(
        string title,
        string artist,
        double? durationSeconds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var key = CacheKey(title, artist, durationSeconds);
        if (_cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var request = new LyricsRequest(title, artist, string.Empty, durationSeconds);

        foreach (var titleVariant in LyricsSearchQueryPolicy.BuildTitleVariants(request))
        {
            foreach (var artistVariant in LyricsSearchQueryPolicy.BuildArtists(request))
            {
                cancellationToken.ThrowIfCancellationRequested();

                IReadOnlyList<SearchResultItem>? candidates;
                try
                {
                    candidates = await SearchAsync(titleVariant, artistVariant, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "LRCLIB 搜索失败：{Title} / {Artist}", titleVariant, artistVariant);
                    continue;
                }

                var document = Resolve(request, candidates ?? []);
                if (document is null)
                {
                    continue;
                }

                Cache(key, document);
                return document;
            }
        }

        return null;
    }

    private async Task<IReadOnlyList<SearchResultItem>?> SearchAsync(
        string title,
        string artist,
        CancellationToken cancellationToken)
    {
        var search = _api.Search(title, artist);

        // WaitAsync 超时后底层请求仍在跑：挂一个观察器，免得它之后抛的异常变成未观察异常。
        _ = search.ContinueWith(
            task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        try
        {
            return await search.WaitAsync(SearchTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            _logger.LogDebug("LRCLIB 搜索超时：{Title} / {Artist}", title, artist);
            return null;
        }
    }

    /// <summary>在候选里按分数取最高的一条；没有达到门槛的返回 null。</summary>
    private static LyricDocument? Resolve(LyricsRequest request, IReadOnlyList<SearchResultItem> candidates)
    {
        var best = candidates
            .Select(candidate => (Candidate: candidate, Score: LyricsMetadataScore.Calculate(
                request,
                candidate.TrackName,
                candidate.ArtistName,
                candidate.AlbumName,
                candidate.Duration)))
            .Where(item => item.Score >= LyricsMetadataScore.MinimumScore)
            .OrderByDescending(item => item.Score)
            .FirstOrDefault();

        if (best.Candidate is null || best.Candidate.Instrumental)
        {
            return null;
        }

        var body = string.IsNullOrWhiteSpace(best.Candidate.SyncedLyrics)
            ? best.Candidate.PlainLyrics
            : best.Candidate.SyncedLyrics;
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        var document = LyricsTextParser.Parse(body, request.DurationSeconds, filterInfoLines: true, Source);
        return document.HasLines ? document : null;
    }

    private void Cache(string key, LyricDocument document)
    {
        if (_cache.Count >= CacheLimit)
        {
            // 只用于切歌时少发一次请求，攒多了整体清掉即可，不值得做 LRU。
            _cache.Clear();
        }

        _cache[key] = document;
    }

    private static string CacheKey(string title, string artist, double? durationSeconds)
        => $"{LyricsMetadataNormalizer.Normalize(title)}|{LyricsMetadataNormalizer.Normalize(artist)}|"
           + (durationSeconds is > 0 ? ((int)Math.Round(durationSeconds.Value)).ToString() : "0");
}
