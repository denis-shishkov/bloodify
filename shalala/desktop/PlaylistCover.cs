using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Shalala;

internal static class PlaylistCover
{
    const int MaxEdge = 384;
    const int MaxBytes = 40 * 1024;
    const int MaxEncodedLength = 4 * ((MaxBytes + 2) / 3);

    internal static string Encode(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length > 30 * 1024 * 1024)
            throw new InvalidDataException("Выберите изображение размером до 30 МБ.");
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
        var source = decoder.Frames[0];
        int width = source.PixelWidth, height = source.PixelHeight;
        if (width <= 0 || height <= 0 || (long)width * height > 64_000_000)
            throw new InvalidDataException("Выберите изображение до 64 мегапикселей.");
        int side = Math.Min(width, height);
        BitmapSource square = new CroppedBitmap(source, new Int32Rect((width - side) / 2, (height - side) / 2, side, side));
        if (decoder is JpegBitmapDecoder or TiffBitmapDecoder && source.Metadata is BitmapMetadata metadata)
        {
            object? orientation = metadata.GetQuery(decoder is TiffBitmapDecoder ? "/ifd/{ushort=274}" : "/app1/ifd/{ushort=274}");
            var transform = orientation is ushort code ? code switch
            {
                2 => new Matrix(-1, 0, 0, 1, 0, 0),
                3 => new Matrix(-1, 0, 0, -1, 0, 0),
                4 => new Matrix(1, 0, 0, -1, 0, 0),
                5 => new Matrix(0, 1, 1, 0, 0, 0),
                6 => new Matrix(0, 1, -1, 0, 0, 0),
                7 => new Matrix(0, -1, -1, 0, 0, 0),
                8 => new Matrix(0, -1, 1, 0, 0, 0),
                _ => Matrix.Identity
            } : Matrix.Identity;
            if (!transform.IsIdentity)
                square = new TransformedBitmap(square, new MatrixTransform(transform));
        }

        foreach (int edge in new[] { MaxEdge, 320, 256, 192, 128 })
        {
            int size = Math.Min(side, edge);
            var visual = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
            using (var ctx = visual.RenderOpen())
            {
                var area = new Rect(0, 0, size, size);
                ctx.DrawRectangle(MainWindow.Brush("#24171d"), null, area);
                ctx.DrawImage(square, area);
            }
            var scaled = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            scaled.Render(visual);
            var frame = BitmapFrame.Create(scaled);
            foreach (int quality in new[] { 87, 76, 64, 50 })
            {
                var encoder = new JpegBitmapEncoder { QualityLevel = quality };
                encoder.Frames.Add(frame);
                using var output = new MemoryStream();
                encoder.Save(output);
                if (output.Length <= MaxBytes)
                    return Convert.ToBase64String(output.ToArray()).Replace('+', '-').Replace('/', '_');
            }
        }
        throw new InvalidDataException("Не удалось сжать обложку до 40 КБ.");
    }

    internal static void Set(Border tile, string? cover)
    {
        tile.Background = new LinearGradientBrush(Color.FromRgb(93, 42, 59), Color.FromRgb(48, 25, 38), 120);
        tile.Child = new TextBlock
        {
            Text = "♫", FontSize = tile.Width * .4, Foreground = MainWindow.Brush("#f1a4b5"),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        if (string.IsNullOrEmpty(cover) || cover.Length > MaxEncodedLength) return;
        try
        {
            using var input = new MemoryStream(Convert.FromBase64String(cover.Replace('-', '+').Replace('_', '/')));
            var frame = new JpegBitmapDecoder(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            tile.Background = new ImageBrush(frame) { Stretch = Stretch.UniformToFill };
            tile.Child = null;
        }
        catch (Exception e) when (e is FormatException or IOException or NotSupportedException or ArgumentException or COMException)
        {
            // Keep the placeholder if the service returns an unreadable cover.
        }
    }
}
