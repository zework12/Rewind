using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace Rewind.Editing;

/// <summary>
/// Visible area of a clip (crop and mask shape) drawn once as a white-on-transparent picture. The preview uses it
/// as an opacity mask and the export turns the same picture into the clip's alpha, so both cut identically.
/// </summary>
public static class MaskImage
{
    private static readonly Dictionary<string, BitmapSource> Cache = new();

    private static string Key(ClipLook l, int w, int h) => FormattableString.Invariant(
        $"{w}x{h}|{l.CropL}|{l.CropT}|{l.CropR}|{l.CropB}|{l.Mask}|{l.MaskX}|{l.MaskY}|{l.MaskSize}|{l.MaskRotation}|{l.MaskFeather}|{l.MaskInvert}");

    /// <summary>Mask for a clip frame of <paramref name="w"/>×<paramref name="h"/> pixels.</summary>
    public static BitmapSource Render(ClipLook l, int w, int h)
    {
        var key = Key(l, w, h);
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var hit)) return hit;
        }

        var full = new Rect(0, 0, w, h);
        Geometry visible = new RectangleGeometry(new Rect(l.CropL * w, l.CropT * h,
            Math.Max(1, w * (1 - l.CropL - l.CropR)), Math.Max(1, h * (1 - l.CropT - l.CropB))));
        if (Shape(l, w, h) is { } shape)
        {
            if (l.MaskInvert) shape = Geometry.Combine(new RectangleGeometry(full), shape, GeometryCombineMode.Exclude, null);
            visible = Geometry.Combine(visible, shape, GeometryCombineMode.Intersect, null);
        }

        var dv = new DrawingVisual();
        var feather = Math.Clamp(l.MaskFeather, 0, 1) * Math.Min(w, h) * 0.12;
        if (feather > 0.5 && !string.IsNullOrEmpty(l.Mask)) dv.Effect = new BlurEffect { Radius = feather, KernelType = KernelType.Gaussian };
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Transparent, null, full);
            dc.DrawGeometry(Brushes.White, null, visible);
        }
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);
        bmp.Freeze();
        lock (Cache)
        {
            if (Cache.Count > 32) Cache.Clear();
            Cache[key] = bmp;
        }
        return bmp;
    }

    private static Geometry? Shape(ClipLook l, int w, int h)
    {
        if (string.IsNullOrEmpty(l.Mask)) return null;
        var cx = l.MaskX * w;
        var cy = l.MaskY * h;
        var size = Math.Max(0.02, l.MaskSize) * Math.Min(w, h);
        var big = (w + h) * 2.0;
        Geometry g = l.Mask switch
        {
            // keeps everything above a line through the centre
            "linear" => new RectangleGeometry(new Rect(cx - big, cy - big, big * 2, big)),
            // a band of the given height through the centre
            "mirror" => new RectangleGeometry(new Rect(cx - big, cy - size / 2, big * 2, size)),
            "circle" => new EllipseGeometry(new Point(cx, cy), size / 2, size / 2),
            "rect" => new RectangleGeometry(new Rect(cx - size * 0.8, cy - size / 2, size * 1.6, size), size * 0.04, size * 0.04),
            "heart" => Scaled("M50,88 C20,66 6,50 6,32 C6,18 17,8 30,8 C40,8 46,14 50,22 C54,14 60,8 70,8 C83,8 94,18 94,32 C94,50 80,66 50,88 Z", cx, cy, size),
            "star" => Scaled("M50,6 L62,36 L94,38 L69,58 L78,90 L50,72 L22,90 L31,58 L6,38 L38,36 Z", cx, cy, size),
            _ => new RectangleGeometry(new Rect(0, 0, w, h)),
        };
        if (l.MaskRotation != 0)
        {
            g = g.Clone();
            g.Transform = new RotateTransform(l.MaskRotation, cx, cy);
        }
        return g;
    }

    private static Geometry Scaled(string data, double cx, double cy, double size)
    {
        var g = Geometry.Parse(data).Clone();
        g.Transform = new MatrixTransform(size / 100, 0, 0, size / 100, cx - size / 2, cy - size / 2);
        return g;
    }

    /// <summary>The mask as a grey picture (white = visible) for ffmpeg's alphamerge.</summary>
    public static void WriteGray(ClipLook l, int w, int h, string path)
    {
        var src = Render(l, w, h);
        var px = new byte[w * h * 4];
        src.CopyPixels(px, w * 4, 0);
        var gray = new byte[w * h];
        for (var i = 0; i < w * h; i++) gray[i] = px[i * 4 + 3];
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Gray8, null, gray, w);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
