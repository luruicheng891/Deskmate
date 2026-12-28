using System.Collections.Concurrent;
using System.Net.Http;

namespace DeskMate.App.Services;

/// <summary>
/// 下载网易云元数据里给出的封面地址。
/// SMTC 的缩略图要等播放器把新封面推送过来，切歌瞬间常常还是上一首的；memory 里的 URL 是当下的，
/// 用它先把封面补上，SMTC 随后到达时再用同一张图覆盖也无妨。
/// </summary>
internal static class CoverDownloader
{
    private const int CacheLimit = 32;
    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(4),
    };

    private static readonly ConcurrentDictionary<string, byte[]> Cache = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task<byte[]?> DownloadAsync(string url, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        if (Cache.TryGetValue(url, out var cached))
        {
            return cached;
        }

        try
        {
            var bytes = await Client.GetByteArrayAsync(uri, cancellationToken);
            if (bytes.Length == 0)
            {
                return null;
            }

            if (Cache.Count >= CacheLimit)
            {
                Cache.Clear();
            }

            Cache[url] = bytes;
            return bytes;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
