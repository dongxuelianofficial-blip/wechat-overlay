param([Parameter(Mandatory = $true)][string]$OutputDir)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
Add-Type -AssemblyName System.Drawing
$source = @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

public static class AnchorArt
{
    private const int Factor = 4;
    private static PointF P(float x, float y) { return new PointF(x, y); }

    public static void Create(string directory)
    {
        Paint(directory, "close", 22, 22, 1.25f, delegate(Graphics g, Pen p) {
            g.DrawLine(p, 4.1f, 4.2f, 17.3f, 17.2f);
            g.DrawLine(p, 17.1f, 4.2f, 4.2f, 17.1f);
        });
        Paint(directory, "pin", 22, 24, 1.2f, delegate(Graphics g, Pen p) {
            g.DrawPolygon(p, new[] { P(6.9f, 4.1f), P(14.8f, 4.1f), P(13.4f, 9.9f),
                P(16.5f, 14.1f), P(5.3f, 14.1f), P(8.5f, 9.9f) });
            g.DrawLine(p, 10.9f, 14.6f, 10.9f, 20.7f);
        });
        Paint(directory, "mic", 25, 32, 1.65f, delegate(Graphics g, Pen p) {
            using (var capsule = new GraphicsPath()) {
                capsule.AddArc(8.5f, 3.7f, 7.5f, 7.5f, 180f, 180f);
                capsule.AddLine(16f, 7.5f, 16f, 16f);
                capsule.AddArc(8.5f, 12.3f, 7.5f, 7.5f, 0f, 180f);
                capsule.CloseFigure();
                g.DrawPath(p, capsule);
            }
            using (var holder = new GraphicsPath()) {
                holder.AddLine(4.4f, 13.2f, 4.4f, 16.5f);
                holder.AddBezier(4.4f, 16.5f, 4.4f, 26f, 20f, 26f, 20f, 16.5f);
                holder.AddLine(20f, 16.5f, 20f, 13.2f);
                g.DrawPath(p, holder);
            }
            g.DrawLine(p, 12.2f, 23.6f, 12.2f, 28.1f);
        });
        Paint(directory, "voice", 30, 31, 1.65f, delegate(Graphics g, Pen p) {
            g.DrawEllipse(p, 3.5f, 3.8f, 22.8f, 22.8f);
            g.DrawArc(p, 9.8f, 12.1f, 4.2f, 6.1f, -54f, 108f);
            g.DrawArc(p, 8.4f, 9.3f, 8.4f, 11.8f, -50f, 100f);
            g.DrawArc(p, 6.4f, 6.8f, 13.4f, 16.4f, -48f, 96f);
        });
        Paint(directory, "scissors", 25, 32, 1.55f, delegate(Graphics g, Pen p) {
            g.DrawLine(p, 8.1f, 2.6f, 16.3f, 19.5f);
            g.DrawLine(p, 17.8f, 2.6f, 8.7f, 19.5f);
            var state = g.Save();
            g.TranslateTransform(6.2f, 23.1f);
            g.RotateTransform(23f);
            g.DrawEllipse(p, -3.1f, -4.8f, 6.2f, 9.5f);
            g.Restore(state);
            g.TranslateTransform(18.4f, 23.2f);
            g.RotateTransform(-24f);
            g.DrawEllipse(p, -3.1f, -4.8f, 6.2f, 9.5f);
        });
    }

    private static void Paint(string directory, string name, int width, int height, float stroke,
        Action<Graphics, Pen> paint)
    {
        using (var large = new Bitmap(width * Factor, height * Factor, PixelFormat.Format24bppRgb))
        using (var small = new Bitmap(width, height, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(large))
            using (var pen = new Pen(Color.FromArgb(58, 69, 64), stroke))
            {
                g.Clear(Color.FromArgb(247, 248, 246));
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.ScaleTransform(Factor, Factor);
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                paint(g, pen);
            }
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(large, new Rectangle(0, 0, width, height),
                    new Rectangle(0, 0, large.Width, large.Height), GraphicsUnit.Pixel);
            }
            small.Save(Path.Combine(directory, "anchor-" + name + ".png"), ImageFormat.Png);
        }
    }
}
'@
Add-Type -TypeDefinition $source -ReferencedAssemblies System.Drawing
[AnchorArt]::Create((Resolve-Path -LiteralPath $OutputDir).Path)
