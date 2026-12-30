using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Shalala;

public sealed class SpectrumWindow : Window
{
    private static readonly Brush Ink = MakeBrush(0xfffaf0f3);
    private static readonly Brush Muted = MakeBrush(0xffb69aa7);
    private readonly AudioEngine player;
    private readonly SpectrumDisplay display = new();
    private readonly DispatcherTimer timer;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly TextBlock track;
    private readonly TextBlock artist;
    private readonly TextBlock status;
    private readonly Button fullscreenButton;
    private Rect restoreBounds;
    private WindowState restoreState;
    private bool fullscreen;
    private long revision = -1;
    private double previousFrame, lastSample;
    private readonly double[] bands = new double[SpectrumDisplay.BandCount];

    public SpectrumWindow(AudioEngine player)
    {
        this.player = player;
        Title = "Визуализатор · Shalala";
        Width = 1040;
        Height = 620;
        MinWidth = 540;
        MinHeight = 340;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = MakeBrush(0xff100c13);
        Foreground = Ink;
        FontFamily = new FontFamily("Segoe UI");
        UseLayoutRounding = true;

        var layout = new Grid { Margin = new Thickness(32, 24, 32, 18) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 20) };
        fullscreenButton = new Button
        {
            Content = "На весь экран",
            Padding = new Thickness(14, 8, 14, 8),
            Margin = new Thickness(16, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Background = MakeBrush(0xff332332),
            Foreground = Ink,
            BorderBrush = MakeBrush(0xff6d3e53),
            Cursor = Cursors.Hand,
            ToolTip = "На весь экран (F11)"
        };
        fullscreenButton.Click += (_, _) => ToggleFullscreen();
        DockPanel.SetDock(fullscreenButton, Dock.Right);
        header.Children.Add(fullscreenButton);
        var metadata = new StackPanel();
        track = new TextBlock { FontSize = 30, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        artist = new TextBlock { FontSize = 14, Foreground = Muted, TextTrimming = TextTrimming.CharacterEllipsis };
        metadata.Children.Add(track);
        metadata.Children.Add(artist);
        header.Children.Add(metadata);
        layout.Children.Add(header);

        Grid.SetRow(display, 1);
        layout.Children.Add(display);

        status = new TextBlock { Foreground = Muted, FontSize = 12, Margin = new Thickness(0, 10, 0, 0) };
        Grid.SetRow(status, 2);
        layout.Children.Add(status);

        Content = layout;
        SetTrack("", "");
        timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(1000.0 / 60)
        };
        timer.Tick += RenderFrame;
        Loaded += (_, _) =>
        {
            player.Spectrum.SetEnabled(true);
            previousFrame = clock.Elapsed.TotalSeconds;
            timer.Start();
        };
        Closed += (_, _) =>
        {
            timer.Stop();
            player.Spectrum.SetEnabled(false);
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
            else if (e.Key == Key.F11)
            {
                e.Handled = true;
                ToggleFullscreen();
            }
        };
    }

    public void SetTrack(string title, string artist)
    {
        track.Text = string.IsNullOrWhiteSpace(title) ? "Спектр звука" : title;
        this.artist.Text = artist;
        this.artist.Visibility = string.IsNullOrWhiteSpace(artist) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RenderFrame(object? sender, EventArgs e)
    {
        var now = clock.Elapsed.TotalSeconds;
        var delta = Math.Clamp(now - previousFrame, 0, .1);
        previousFrame = now;
        var playing = player.IsPlaying;
        if (playing && player.Spectrum.TryReadBands(bands, ref revision))
            lastSample = now;
        var live = playing && now - lastSample < .28;
        var state = playing ? "Воспроизведение" : player.Source is null ? "Ожидание воспроизведения" : "Пауза";
        if (status.Text != state) status.Text = state;
        display.Advance(bands, live, delta);
    }

    private void ToggleFullscreen()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (fullscreen)
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            Left = restoreBounds.Left;
            Top = restoreBounds.Top;
            Width = restoreBounds.Width;
            Height = restoreBounds.Height;
            WindowState = restoreState;
        }
        else
        {
            var monitor = MonitorFromWindow(handle, 2);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info)) return;
            restoreState = WindowState;
            restoreBounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, ActualWidth, ActualHeight)
                : RestoreBounds;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            var bounds = info.Monitor;
            SetWindowPos(handle, IntPtr.Zero, bounds.Left, bounds.Top, bounds.Right - bounds.Left,
                bounds.Bottom - bounds.Top, 0x0040);
        }

        fullscreen = !fullscreen;
        fullscreenButton.Content = fullscreen ? "Выйти из полноэкранного режима" : "На весь экран";
        fullscreenButton.ToolTip = fullscreen ? "Выйти из полноэкранного режима (F11)" : "На весь экран (F11)";
    }

    internal static SolidColorBrush MakeBrush(uint argb)
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16),
            (byte)(argb >> 8), (byte)argb));
        brush.Freeze();
        return brush;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}

internal sealed class SpectrumDisplay : FrameworkElement
{
    public const int BandCount = 64;
    private static readonly Brush Background = CreateGradient(0xff201222, 0xff120d18);
    private static readonly Brush Bars = CreateGradient(0xffffadbb, 0xffda355d);
    private static readonly Brush Caps = SpectrumWindow.MakeBrush(0xffffc5cc);
    private static readonly Brush Labels = SpectrumWindow.MakeBrush(0xffa6869b);
    private static readonly Pen GridLine = CreateGridLine();
    private static readonly Typeface AxisTypeface = new("Segoe UI");
    private static readonly (double Hertz, string Label)[] Ticks =
    [
        (40, "40 Гц"),
        (100, "100"),
        (250, "250"),
        (500, "500"),
        (1000, "1 кГц"),
        (2500, "2,5"),
        (5000, "5"),
        (10000, "10"),
        (16000, "16")
    ];
    private readonly double[] levels = new double[BandCount];
    private readonly double[] peaks = new double[BandCount];

    public void Advance(ReadOnlySpan<double> bands, bool live, double delta)
    {
        var changed = false;
        for (var index = 0; index < BandCount; index++)
        {
            var level = levels[index];
            var peak = peaks[index];
            var target = live ? bands[index] : 0;
            var response = target > level ? .034 : .2;
            var next = target + (level - target) * Math.Exp(-delta / response);
            levels[index] = next < .002 ? 0 : next;
            peaks[index] = Math.Max(levels[index], peak - delta * (live ? .29 : .65));
            changed |= levels[index] != level || peaks[index] != peak;
        }

        if (changed) InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 50 || height < 55) return;

        dc.DrawRoundedRectangle(Background, null, new Rect(0, 0, width, height), 12, 12);
        const double left = 20;
        const double top = 20;
        var right = width - 25;
        var bottom = height - 31;
        var plotHeight = bottom - top;
        for (var row = 0; row <= 4; row++)
        {
            var y = top + row * plotHeight / 4;
            dc.DrawLine(GridLine, new Point(left, y), new Point(right, y));
        }

        var slot = (right - left) / BandCount;
        var barWidth = slot * .68;
        for (var index = 0; index < BandCount; index++)
        {
            var x = left + index * slot + (slot - barWidth) / 2;
            var barHeight = Math.Max(1, plotHeight * levels[index]);
            dc.DrawRoundedRectangle(Bars, null, new Rect(x, bottom - barHeight, barWidth, barHeight), 1.5, 1.5);
            if (peaks[index] - levels[index] > .014)
                dc.DrawRoundedRectangle(Caps, null, new Rect(x, bottom - peaks[index] * plotHeight, barWidth, 2), 1, 1);
        }

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var previousRight = double.NegativeInfinity;
        foreach (var (hertz, label) in Ticks)
        {
            var x = left + (right - left) * Math.Log(hertz / 30) / Math.Log(16000.0 / 30);
            var formatted = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                AxisTypeface, 11, Labels, dpi);
            var textLeft = x - formatted.Width / 2;
            if (textLeft < previousRight + 10) continue;
            dc.DrawLine(GridLine, new Point(x, bottom), new Point(x, bottom + 4));
            dc.DrawText(formatted, new Point(textLeft, bottom + 8));
            previousRight = textLeft + formatted.Width;
        }
    }

    private static LinearGradientBrush CreateGradient(uint top, uint bottom)
    {
        var brush = new LinearGradientBrush(SpectrumWindow.MakeBrush(top).Color,
            SpectrumWindow.MakeBrush(bottom).Color, 90);
        brush.Freeze();
        return brush;
    }

    private static Pen CreateGridLine()
    {
        var pen = new Pen(SpectrumWindow.MakeBrush(0xff392639), 1);
        pen.Freeze();
        return pen;
    }
}
