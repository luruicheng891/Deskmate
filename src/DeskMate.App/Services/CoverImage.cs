using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskMate.App.Services;

/// <summary>
/// 封面字节 → 位图。Dock 的音乐控件与桌面小组件共用一份解码与圆角裁剪逻辑，
/// 免得同一张封面在两处被裁成不同的形状。
/// </summary>
internal static class CoverImage
{
    /// <summary>解码封面；失败返回 null，调用方自行退化到占位图。</summary>
    /// <param name="bytes">SMTC 给的原图字节。</param>
    /// <param name="decodePixelWidth">解码宽度：按显示尺寸取，避免一张 4K 封面占几 MB 内存。</param>
    /// <param name="cornerRatio">圆角半径占短边的比例；Dock 图标用 22%，小组件用更小的值以露出封面边角的文字。</param>
    public static BitmapSource? Decode(byte[]? bytes, int decodePixelWidth = 128, double cornerRatio = 0.22)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return null;
        }

        try
        {
            var image = new BitmapImage();
            using var stream = new MemoryStream(bytes);
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = decodePixelWidth;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            // 封面是满幅方图，应用图标自带透明圆角画布——把封面也裁成同样的圆角，排在一起才协调。
            return RoundCorners(image, cornerRatio);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>位图四角裁圆；比例由调用方按显示尺寸选择。</summary>
    private static BitmapSource RoundCorners(BitmapSource source, double cornerRatio)
    {
        var width = source.PixelWidth;
        var height = source.PixelHeight;
        var radius = Math.Min(width, height) * Math.Clamp(cornerRatio, 0, 0.5);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.PushClip(new RectangleGeometry(new Rect(0, 0, width, height), radius, radius));
            context.DrawImage(source, new Rect(0, 0, width, height));
            context.Pop();
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}
