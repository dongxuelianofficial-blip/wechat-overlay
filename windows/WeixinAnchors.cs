using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

internal sealed class WeixinAnchors
{
    internal Point? LeftMic, RightVoice, Pin;
    internal bool Dark;
    internal Color LeftSurface, RightSurface, TitleSurface;

    internal static WeixinAnchors Find(Bitmap title, Point titleOffset, Bitmap composer,
        Point composerOffset, Size windowSize, double scale)
    {
        var result = new WeixinAnchors();
        if (title != null)
        {
            var pixels = new Pixels(title);
            var pin = Match.Find(pixels, Glyph.Pin.At(scale),
                Search(titleOffset, windowSize.Width - 278 * scale, 8 * scale, 79 * scale, 36 * scale), 0.60);
            if (pin.Valid && Match.Near(pixels, Glyph.Close.At(scale),
                pin.Center.X + Round(197 * scale), pin.Center.Y, Round(9 * scale), 0.60))
            {
                result.Pin = Add(pin.Center, titleOffset);
                result.TitleSurface = pixels.ColorAt(pin.Center.X - Round(64 * scale), pin.Center.Y);
            }
        }

        if (composer != null)
        {
            var pixels = new Pixels(composer);
            var voice = Match.Find(pixels, Glyph.Voice.At(scale),
                Search(composerOffset, windowSize.Width - 197 * scale,
                    windowSize.Height - 112 * scale, 84 * scale, 82 * scale), 0.58);
            if (voice.Valid)
            {
                result.RightVoice = Add(voice.Center, composerOffset);
                result.RightSurface = pixels.ColorAt(voice.Center.X + Round(22 * scale), voice.Center.Y - Round(17 * scale));
                result.Dark = Luma(result.RightSurface) < 128;
                var band = new Rectangle(0, voice.Center.Y - Round(4 * scale),
                    Math.Max(0, voice.Center.X - Round(62 * scale)), Math.Max(2, Round(9 * scale)));
                var mic = Match.Find(pixels, Glyph.Microphone.At(scale), band, 0.65, delegate(Point p)
                {
                    return Match.Near(pixels, Glyph.Scissors.At(scale), p.X - Round(75 * scale),
                        p.Y, Round(4 * scale), 0.43);
                });
                if (mic.Valid)
                {
                    result.LeftMic = Add(mic.Center, composerOffset);
                    result.LeftSurface = pixels.ColorAt(mic.Center.X + Round(24 * scale), mic.Center.Y - Round(17 * scale));
                }
            }
        }
        return result;
    }

    internal static int Round(double n) { return (int)Math.Round(n); }
    private static Point Add(Point a, Point b) { return new Point(a.X + b.X, a.Y + b.Y); }
    private static int Luma(Color c) { return (77 * c.R + 150 * c.G + 29 * c.B) >> 8; }

    private static Rectangle Search(Point offset, double x, double y, double width, double height)
    {
        return new Rectangle(Round(x) - offset.X, Round(y) - offset.Y, Round(width), Round(height));
    }

    private sealed class Pixels
    {
        internal readonly int Width, Height;
        internal readonly byte[] Gray;
        private readonly byte[] rgb;
        private readonly int stride;
        private readonly long[] sum, squares;

        internal Pixels(Bitmap image)
        {
            Width = image.Width;
            Height = image.Height;
            using (var bmp = new Bitmap(Width, Height, PixelFormat.Format24bppRgb))
            {
                var bounds = new Rectangle(0, 0, Width, Height);
                using (var g = Graphics.FromImage(bmp))
                    g.DrawImage(image, bounds, bounds, GraphicsUnit.Pixel);
                var data = bmp.LockBits(bounds, ImageLockMode.ReadOnly, bmp.PixelFormat);
                try
                {
                    stride = data.Stride;
                    rgb = new byte[stride * Height];
                    Marshal.Copy(data.Scan0, rgb, 0, rgb.Length);
                }
                finally { bmp.UnlockBits(data); }
            }
            Gray = new byte[Width * Height];
            sum = new long[(Width + 1) * (Height + 1)];
            squares = new long[sum.Length];
            for (int y = 0; y < Height; y++)
            {
                long rowSum = 0, rowSquares = 0;
                int betterStride = Width + 1;
                for (int x = 0; x < Width; x++)
                {
                    int offset = y * stride + 3 * x;
                    int luma = (77 * rgb[offset + 2] + 150 * rgb[offset + 1] + 29 * rgb[offset]) >> 8;
                    Gray[y * Width + x] = (byte)luma;
                    rowSum += luma;
                    rowSquares += luma * luma;
                    int index = (y + 1) * betterStride + x + 1;
                    sum[index] = sum[index - betterStride] + rowSum;
                    squares[index] = squares[index - betterStride] + rowSquares;
                }
            }
        }

        internal Color ColorAt(int x, int y)
        {
            if (x < 0 || y < 0 || x >= Width || y >= Height) return Color.Empty;
            int index = y * stride + x * 3;
            return Color.FromArgb(rgb[index + 2], rgb[index + 1], rgb[index]);
        }

        internal double Variance(int x, int y, int width, int height)
        {
            long total = Area(sum, x, y, width, height);
            return Area(squares, x, y, width, height) - (double)total * total / (width * height);
        }

        private long Area(long[] table, int x, int y, int width, int height)
        {
            int pitch = Width + 1;
            return table[(y + height) * pitch + x + width] - table[(y + height) * pitch + x]
                - table[y * pitch + x + width] + table[y * pitch + x];
        }
    }

    private sealed class Glyph
    {
        internal static readonly Glyph Pin = new Glyph("pin");
        internal static readonly Glyph Close = new Glyph("close");
        internal static readonly Glyph Voice = new Glyph("voice");
        internal static readonly Glyph Microphone = new Glyph("mic");
        internal static readonly Glyph Scissors = new Glyph("scissors");
        private readonly Bitmap image;
        private double lastScale;
        private Pattern last;

        private Glyph(string key)
        {
            using (Stream stream = typeof(Glyph).Assembly.GetManifestResourceStream("WeixinAnchor." + key))
            using (var original = new Bitmap(stream))
                image = new Bitmap(original);
        }

        internal Pattern At(double factor)
        {
            if (factor == lastScale && last != null) return last;
            int w = Math.Max(7, Round(image.Width * factor));
            int h = Math.Max(7, Round(image.Height * factor));
            using (var scaled = new Bitmap(image, w, h))
            {
                var pixels = new Pixels(scaled);
                double total = 0;
                foreach (byte pixel in pixels.Gray) total += pixel;
                double avg = total / pixels.Gray.Length;
                var centered = new float[pixels.Gray.Length];
                double variance = 0;
                for (int i = 0; i < centered.Length; i++)
                {
                    centered[i] = (float)(pixels.Gray[i] - avg);
                    variance += centered[i] * centered[i];
                }
                lastScale = factor;
                last = new Pattern(w, h, centered, variance);
                return last;
            }
        }
    }

    private sealed class Pattern
    {
        internal readonly int Width, Height;
        internal readonly float[] Values;
        internal readonly double Variance;
        internal Pattern(int width, int height, float[] values, double variance)
        { Width = width; Height = height; Values = values; Variance = variance; }

        internal double Compare(Pixels pixels, int centerX, int centerY)
        {
            int left = centerX - Width / 2, top = centerY - Height / 2;
            if (left < 0 || top < 0 || left + Width > pixels.Width || top + Height > pixels.Height)
                return 0;
            double strength = pixels.Variance(left, top, Width, Height);
            if (strength < Width * Height * 46) return 0;
            double product = 0;
            int templateIndex = 0;
            for (int y = 0; y < Height; y++)
            {
                int start = (top + y) * pixels.Width + left;
                for (int x = 0; x < Width; x++)
                    product += pixels.Gray[start + x] * Values[templateIndex++];
            }
            return Math.Abs(product) / Math.Sqrt(Variance * strength);
        }
    }

    private struct Match
    {
        internal Point Center;
        internal bool Valid;

        internal static Match Find(Pixels pixels, Pattern pattern, Rectangle range, double minimum, Predicate<Point> validate = null)
        {
            range.Intersect(new Rectangle(0, 0, pixels.Width, pixels.Height));
            double best = minimum;
            Point center = Point.Empty;
            var peaks = new List<KeyValuePair<Point, double>>();
            for (int y = range.Top; y < range.Bottom; y++)
            for (int x = range.Left; x < range.Right; x++)
            {
                double score = pattern.Compare(pixels, x, y);
                if (score < minimum) continue;
                var point = new Point(x, y);
                if (validate != null && !validate(point)) continue;
                peaks.Add(new KeyValuePair<Point, double>(point, score));
                if (score <= best) continue;
                best = score;
                center = point;
            }
            if (center.IsEmpty) return new Match();
            foreach (var peak in peaks)
                if (peak.Value > best - 0.07 && Far(peak.Key, center)) return new Match();
            return new Match { Center = center, Valid = true };
        }

        private static bool Far(Point a, Point b) { return Math.Abs(a.X - b.X) > 5 || Math.Abs(a.Y - b.Y) > 5; }

        internal static bool Near(Pixels pixels, Pattern pattern, int x, int y, int radius, double threshold)
        {
            for (int dy = -radius; dy <= radius; dy++)
            for (int dx = -radius; dx <= radius; dx++)
                if (pattern.Compare(pixels, x + dx, y + dy) >= threshold) return true;
            return false;
        }
    }
}



