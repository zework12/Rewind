using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Rewind.Services;

namespace Rewind.Editing;

/// <summary>
/// Builds the picture of a text, subtitle or sticker item at frame size. The preview shows this element and the
/// exporter renders the very same element to PNG, so captions look identical in both.
/// </summary>
public static class OverlayVisual
{
    /// <summary>Base sticker size at 1080p before the item's own scale.</summary>
    public const double StickerSize = 260;

    private static readonly Dictionary<string, BitmapSource?> Images = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The item's picture without placement (no scale, rotation or position), sized for a frame <paramref name="frameH"/> high.</summary>
    public static FrameworkElement Build(Overlay o, double frameH)
    {
        var k = frameH / 1080.0;
        return o.Kind switch
        {
            OverlayKind.Sticker => BuildSticker(o, k),
            _ => BuildText(o, k),
        };
    }

    private static Brush Brush(string hex, Color fallback)
    {
        try
        {
            return (Brush)new BrushConverter().ConvertFromString(hex)!;
        }
        catch (FormatException)
        {
            return new SolidColorBrush(fallback);
        }
    }

    private static FrameworkElement BuildText(Overlay o, double k)
    {
        var text = string.IsNullOrWhiteSpace(o.Text) ? " " : o.Text;
        var family = new FontFamily(o.Font + ", Segoe UI");
        var face = new Typeface(family, o.Italic ? FontStyles.Italic : FontStyles.Normal,
            o.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
        var size = Math.Max(4, o.Size * k);
        var ft = new FormattedText(text, CultureInfo.GetCultureInfo("ru-RU"), FlowDirection.LeftToRight, face, size,
            Brushes.White, 1) { TextAlignment = TextAlignment.Center };
        // Centre-aligned lines are laid out around x = 0; move them into positive space.
        var geo = ft.BuildGeometry(new Point(ft.Width / 2, 0));

        var stroke = o.StrokeWidth > 0 ? o.StrokeWidth * k : 0;
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(Brushes.Transparent, null,
            new RectangleGeometry(new Rect(-stroke, -stroke, ft.Width + stroke * 2, ft.Height + stroke * 2))));
        if (stroke > 0)
            group.Children.Add(new GeometryDrawing(null,
                new Pen(Brush(o.Stroke, Colors.Black), stroke * 2) { LineJoin = PenLineJoin.Round }, geo));
        group.Children.Add(new GeometryDrawing(Brush(o.Fill, Colors.White), null, geo));
        group.Freeze();

        var image = new Image { Source = new DrawingImage(group), Stretch = Stretch.None, SnapsToDevicePixels = true };
        FrameworkElement root = image;
        if (!string.IsNullOrEmpty(o.Plate))
        {
            root = new Border
            {
                Background = Brush(o.Plate, Color.FromArgb(0xCC, 0, 0, 0)),
                CornerRadius = new CornerRadius(12 * k),
                Padding = new Thickness(24 * k, 10 * k, 24 * k, 12 * k),
                Child = image,
            };
        }
        if (o.Shadow)
            root.Effect = new DropShadowEffect
            {
                Color = Colors.Black, BlurRadius = 18 * k, ShadowDepth = 3 * k, Direction = 270, Opacity = 0.7,
            };
        return root;
    }

    private static FrameworkElement BuildSticker(Overlay o, double k)
    {
        ImageSource? source = null;
        if (!string.IsNullOrEmpty(o.ImagePath)) source = LoadImage(o.ImagePath);
        else if (Catalog.Sticker(o.Sticker) is { } def)
        {
            var d = def.Draw();
            d.Freeze();
            source = new DrawingImage(d);
        }
        var size = StickerSize * k;
        return new Image
        {
            Source = source,
            Width = size,
            Height = source is BitmapSource b ? size * b.PixelHeight / Math.Max(1, b.PixelWidth) : size,
            Stretch = Stretch.Uniform,
        };
    }

    private static BitmapSource? LoadImage(string path)
    {
        lock (Images)
        {
            if (Images.TryGetValue(path, out var cached)) return cached;
            BitmapSource? img = null;
            try
            {
                if (File.Exists(path))
                {
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.UriSource = new Uri(path, UriKind.Absolute);
                    bi.EndInit();
                    bi.Freeze();
                    img = bi;
                }
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or UnauthorizedAccessException)
            {
                Logger.Warn($"Sticker image '{path}' unreadable: {ex.Message}");
            }
            Images[path] = img;
            return img;
        }
    }

    /// <summary>
    /// Renders the item with its own scale and rotation to a transparent PNG. Returns the picture's size in frame
    /// pixels; the item's centre is the centre of the picture.
    /// </summary>
    public static (int W, int H) RenderPng(Overlay o, double frameH, string path)
    {
        var visual = Build(o, frameH);
        var host = new Grid
        {
            LayoutTransform = new TransformGroup
            {
                Children =
                {
                    new ScaleTransform(Math.Max(0.05, o.Scale), Math.Max(0.05, o.Scale)),
                    new RotateTransform(o.Rotation),
                },
            },
            Children = { visual },
        };
        var outer = new Grid { Children = { host } };
        outer.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = outer.DesiredSize;
        // Room for the drop shadow on every side.
        var pad = 24 * frameH / 1080.0;
        outer.Margin = new Thickness(pad);
        outer.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var w = (int)Math.Ceiling(size.Width + pad * 2);
        var h = (int)Math.Ceiling(size.Height + pad * 2);
        w += w % 2;
        h += h % 2;
        outer.Arrange(new Rect(0, 0, w, h));
        outer.UpdateLayout();
        var bmp = new RenderTargetBitmap(Math.Max(2, w), Math.Max(2, h), 96, 96, PixelFormats.Pbgra32);
        bmp.Render(outer);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
        return (Math.Max(2, w), Math.Max(2, h));
    }
}
