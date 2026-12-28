using System.Windows.Media;
using DeskMate.Interop;

namespace DeskMate.App.Services;

/// <summary>
/// 小组件的一套配色，全部由它所在那块的壁纸像素推导出来。
/// </summary>
/// <param name="Card">卡片底色（半透明，带壁纸的平均色相）。</param>
/// <param name="Surface">按钮/封面底座色。</param>
/// <param name="TextPrimary">主文字色。</param>
/// <param name="TextSecondary">次要文字色。</param>
/// <param name="Accent">当前歌词的高亮色。</param>
/// <param name="Border">描边色。</param>
internal sealed record WidgetPalette(
    Color Card,
    Color Surface,
    Color TextPrimary,
    Color TextSecondary,
    Color Accent,
    Color Border)
{
    /// <summary>
    /// 从壁纸窗口里裁出小组件所在区域，算出平均色并生成一套配色。
    /// 取不到（锁屏、安全桌面、动态壁纸不响应 PrintWindow）时返回 null，由窗口退回主题色。
    /// </summary>
    public static WidgetPalette? Sample(IntPtr windowHwnd, int screenWidth, int screenHeight)
    {
        if (windowHwnd == IntPtr.Zero
            || !WindowInterop.TryGetWindowRect(windowHwnd, out var rect)
            || rect.Right <= rect.Left
            || rect.Bottom <= rect.Top)
        {
            return null;
        }

        foreach (var host in WindowInterop.WallpaperHosts(screenWidth, screenHeight))
        {
            var band = ScreenCapture.GrabBandFromWindow(
                host,
                rect.Left,
                rect.Top,
                rect.Right - rect.Left,
                rect.Bottom - rect.Top);
            if (band is null || band.IsBlank)
            {
                continue;
            }

            if (TryAverage(band, out var red, out var green, out var blue))
            {
                return Build(red, green, blue);
            }
        }

        return null;
    }

    /// <summary>平均色。隔几个像素采样一次，一块 300×150 的面板一帧就够，不必逐像素累加。</summary>
    private static bool TryAverage(BandPixels band, out double red, out double green, out double blue)
    {
        red = green = blue = 0;
        var stepX = Math.Max(1, band.Width / 48);
        var stepY = Math.Max(1, band.Height / 24);
        var count = 0;

        for (var y = 0; y < band.Height; y += stepY)
        {
            var row = y * band.Stride;
            for (var x = 0; x < band.Width; x += stepX)
            {
                var index = row + x * 4;
                if (index + 2 >= band.Pixels.Length)
                {
                    continue;
                }

                // DIB 是 BGRA。
                blue += band.Pixels[index];
                green += band.Pixels[index + 1];
                red += band.Pixels[index + 2];
                count++;
            }
        }

        if (count == 0)
        {
            return false;
        }

        red /= count;
        green /= count;
        blue /= count;
        return true;
    }

    private static WidgetPalette Build(double red, double green, double blue)
    {
        var luminance = (0.2126 * red + 0.7152 * green + 0.0722 * blue) / 255d;
        var onLight = luminance >= 0.55;

        // 卡片不是一块不透明底板：深色壁纸上压暗一点，浅色壁纸上提亮一点，
        // 既保留壁纸的色相，又保证文字有对比度。
        var card = onLight
            ? WithAlpha(Mix(red, green, blue, 255, 255, 255, 0.45), 136)
            : WithAlpha(Mix(red, green, blue, 0, 0, 0, 0.38), 136);

        var surface = onLight
            ? Color.FromArgb(40, 0, 0, 0)
            : Color.FromArgb(52, 255, 255, 255);
        var border = onLight
            ? Color.FromArgb(54, 0, 0, 0)
            : Color.FromArgb(58, 255, 255, 255);

        var accent = BoostSaturation(red, green, blue, 1.5);
        accent = onLight
            ? SetLuminance(accent, 0.34)
            : SetLuminance(accent, 0.74);

        return new WidgetPalette(
            card,
            surface,
            onLight ? Color.FromRgb(20, 22, 26) : Colors.White,
            onLight ? Color.FromRgb(62, 70, 80) : Color.FromRgb(214, 220, 228),
            accent,
            border);
    }

    private static Color Mix(double r, double g, double b, byte r2, byte g2, byte b2, double weight)
        => Color.FromRgb(
            (byte)Math.Clamp(r * (1 - weight) + r2 * weight, 0, 255),
            (byte)Math.Clamp(g * (1 - weight) + g2 * weight, 0, 255),
            (byte)Math.Clamp(b * (1 - weight) + b2 * weight, 0, 255));

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    /// <summary>把颜色的饱和度推高一点，让高亮歌词保留壁纸色相但不至于灰成一片。</summary>
    private static Color BoostSaturation(double red, double green, double blue, double factor)
    {
        var mean = (red + green + blue) / 3;
        return Color.FromRgb(
            (byte)Math.Clamp(mean + (red - mean) * factor, 0, 255),
            (byte)Math.Clamp(mean + (green - mean) * factor, 0, 255),
            (byte)Math.Clamp(mean + (blue - mean) * factor, 0, 255));
    }

    /// <summary>把颜色线性缩放到目标亮度，用于保证高亮歌词在深浅壁纸上都看得清。</summary>
    private static Color SetLuminance(Color color, double target)
    {
        var luminance = (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) / 255d;
        if (luminance <= 0.001)
        {
            var value = (byte)Math.Round(target * 255);
            return Color.FromRgb(value, value, value);
        }

        var scale = target / luminance;
        return Color.FromRgb(
            (byte)Math.Clamp(color.R * scale, 0, 255),
            (byte)Math.Clamp(color.G * scale, 0, 255),
            (byte)Math.Clamp(color.B * scale, 0, 255));
    }
}
