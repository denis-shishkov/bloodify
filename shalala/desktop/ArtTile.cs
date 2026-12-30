using System.Windows;
using System.Windows.Media;

namespace Shalala;

internal sealed class ArtTile(int index) : FrameworkElement
{
    private static readonly (string Light, string Dark)[] Palettes =
    [
        ("#fc435e", "#8d0329"),
        ("#9f70df", "#3a226a"),
        ("#ffac6f", "#be383b"),
        ("#39adc0", "#153972"),
        ("#d8739c", "#622850"),
        ("#4bbd94", "#16493d")
    ];

    internal static Brush Gradient(int index)
    {
        var (light, dark) = Palettes[index % Palettes.Length];
        return new LinearGradientBrush(ColorFrom(light), ColorFrom(dark), 120);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var area = new Rect(RenderSize);
        if (area.IsEmpty || area.Width <= 0 || area.Height <= 0) return;
        var bounds = new RectangleGeometry(area, 8, 8);
        dc.PushClip(bounds);
        dc.DrawRectangle(Gradient(index + 3), null, area);
        if (index % 2 == 0) DrawWaves(dc, area);
        else DrawSpiral(dc, area);
        dc.Pop();
    }

    private void DrawWaves(DrawingContext dc, Rect area)
    {
        var moon = new Point(area.Width * .55, area.Height * .42);
        var radius = Math.Min(area.Width, area.Height) * .19;
        dc.DrawEllipse(MainWindow.Brush("#fff0bd"), null, moon, radius, radius);
        for (var line = 33; line >= 0; line--)
        {
            var height = area.Height * (.47 + line * .016);
            var amplitude = area.Height * (.09 + line * .003);
            var geometry = new StreamGeometry();
            using (var points = geometry.Open())
            {
                points.BeginFigure(new Point(0, height), true, true);
                for (var step = 1; step <= 36; step++)
                {
                    var x = step / 36d;
                    var y = height + amplitude * Math.Sin(x * Math.PI * 2.2 + line * .053);
                    points.LineTo(new Point(x * area.Width, y), true, false);
                }
                points.LineTo(new Point(area.Width, area.Height + 50), false, false);
                points.LineTo(new Point(0, area.Height + 50), false, false);
            }
            var tint = index % 4 == 0 ? Color.FromArgb(110, 31, 134, 140) : Color.FromArgb(105, 107, 46, 135);
            dc.DrawGeometry(new SolidColorBrush(tint), new Pen(MainWindow.Brush("#38ffe9e8"), .6), geometry);
        }
    }

    private static void DrawSpiral(DrawingContext dc, Rect area)
    {
        var center = new Point(area.Width * .5, area.Height * .5);
        var distance = Math.Sqrt(area.Width * area.Width + area.Height * area.Height) * .58;
        for (var i = 0; i < 48; i++)
        {
            var radius = distance * Math.Pow(.925, i);
            var geometry = new StreamGeometry();
            using (var points = geometry.Open())
            {
                for (var corner = 0; corner < 4; corner++)
                {
                    var angle = corner * Math.PI / 2 + i * .093;
                    var point = new Point(center.X + Math.Cos(angle) * radius, center.Y + Math.Sin(angle) * radius);
                    if (corner == 0) points.BeginFigure(point, false, true);
                    else points.LineTo(point, true, false);
                }
            }
            dc.DrawGeometry(null, new Pen(MainWindow.Brush("#75ffe6d2"), .8), geometry);
        }
    }

    private static Color ColorFrom(string color) => (Color)ColorConverter.ConvertFromString(color);
}
