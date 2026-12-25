using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AudioSwitch.AudioCore;

/// <summary>Picks a vivid dominant color from a (small, already decoded) album-art bitmap.</summary>
internal static class AlbumColorExtractor
{
    private const int HueBuckets = 24;
    private static readonly object CacheLock = new();
    private static WeakReference<BitmapSource>? _cachedSource;
    private static Color? _cachedColor;

    /// <summary>Maps an output peak level [0..1] to center-outward horizontal beam scale [0.18..1.0].</summary>
    public static double ComputeReactiveScale(double level)
    {
        double clamped = Math.Clamp(level, 0.0, 1.0);
        return Math.Clamp(0.18 + 0.82 * Math.Pow(clamped, 0.42), 0.18, 1.0);
    }

    public static Color? Extract(BitmapSource? source)
    {
        if (source == null) return null;

        lock (CacheLock)
        {
            if (_cachedSource != null && _cachedSource.TryGetTarget(out var prev) && ReferenceEquals(prev, source))
            {
                return _cachedColor;
            }
        }

        Color? extracted = ExtractCore(source);
        lock (CacheLock)
        {
            _cachedSource = new WeakReference<BitmapSource>(source);
            _cachedColor = extracted;
        }
        return extracted;
    }

    private static Color? ExtractCore(BitmapSource source)
    {
        try
        {
            var converted = source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int w = converted.PixelWidth;
            int h = converted.PixelHeight;
            if (w <= 0 || h <= 0) return null;

            int stride = w * 4;
            var pixels = new byte[stride * h];
            converted.CopyPixels(pixels, stride, 0);

            Span<double> weight = stackalloc double[HueBuckets];
            Span<double> sumR = stackalloc double[HueBuckets];
            Span<double> sumG = stackalloc double[HueBuckets];
            Span<double> sumB = stackalloc double[HueBuckets];

            for (int y = 0; y < h; y += 2)
            {
                int row = y * stride;
                for (int x = 0; x < w; x += 2)
                {
                    int i = row + x * 4;
                    if (pixels[i + 3] < 128) continue;

                    double b = pixels[i] / 255.0;
                    double g = pixels[i + 1] / 255.0;
                    double r = pixels[i + 2] / 255.0;
                    RgbToHsv(r, g, b, out double hue, out double sat, out double val);

                    // Ignore near-black, near-white and gray pixels; they make dull glows.
                    if (sat < 0.28 || val < 0.22) continue;

                    int bucket = Math.Min(HueBuckets - 1, (int)(hue / 360.0 * HueBuckets));
                    double wgt = sat * sat * val;
                    weight[bucket] += wgt;
                    sumR[bucket] += r * wgt;
                    sumG[bucket] += g * wgt;
                    sumB[bucket] += b * wgt;
                }
            }

            int best = -1;
            double bestW = 0;
            for (int k = 0; k < HueBuckets; k++)
            {
                // Merge a bucket with its neighbours so a hue straddling a boundary still wins.
                double w3 = weight[k] + weight[(k + 1) % HueBuckets] * 0.5 + weight[(k + HueBuckets - 1) % HueBuckets] * 0.5;
                if (w3 > bestW)
                {
                    bestW = w3;
                    best = k;
                }
            }

            if (best < 0 || weight[best] <= 0.0001) return null;

            double ar = sumR[best] / weight[best];
            double ag = sumG[best] / weight[best];
            double ab = sumB[best] / weight[best];
            RgbToHsv(ar, ag, ab, out double hh, out double ss, out double vv);

            // Make it glow on a dark title bar.
            ss = Math.Clamp(ss, 0.62, 1.0);
            vv = Math.Clamp(vv, 0.88, 1.0);
            HsvToRgb(hh, ss, vv, out byte rr, out byte gg, out byte bb);
            return Color.FromRgb(rr, gg, bb);
        }
        catch
        {
            return null;
        }
    }

    internal static void RgbToHsv(double r, double g, double b, out double h, out double s, out double v)
    {
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double d = max - min;
        v = max;
        s = max <= 0 ? 0 : d / max;

        if (d <= 1e-9)
        {
            h = 0;
        }
        else if (max == r)
        {
            h = 60 * (((g - b) / d) % 6);
        }
        else if (max == g)
        {
            h = 60 * (((b - r) / d) + 2);
        }
        else
        {
            h = 60 * (((r - g) / d) + 4);
        }

        if (h < 0) h += 360;
    }

    internal static void HsvToRgb(double h, double s, double v, out byte r, out byte g, out byte b)
    {
        double c = v * s;
        double hp = (h % 360) / 60.0;
        double x = c * (1 - Math.Abs(hp % 2 - 1));
        double r1 = 0, g1 = 0, b1 = 0;

        if (hp < 1) { r1 = c; g1 = x; }
        else if (hp < 2) { r1 = x; g1 = c; }
        else if (hp < 3) { g1 = c; b1 = x; }
        else if (hp < 4) { g1 = x; b1 = c; }
        else if (hp < 5) { r1 = x; b1 = c; }
        else { r1 = c; b1 = x; }

        double m = v - c;
        r = (byte)Math.Round((r1 + m) * 255);
        g = (byte)Math.Round((g1 + m) * 255);
        b = (byte)Math.Round((b1 + m) * 255);
    }
}
