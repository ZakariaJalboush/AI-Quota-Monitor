using System.Windows;
using System.Windows.Media;

namespace AiQuotaMonitor.Presentation;

public sealed class QuotaRing : FrameworkElement
{
    public static readonly DependencyProperty PercentProperty = DependencyProperty.Register(
        nameof(Percent), typeof(double), typeof(QuotaRing),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ColorProperty = DependencyProperty.Register(
        nameof(Color), typeof(Brush), typeof(QuotaRing),
        new FrameworkPropertyMetadata(Brushes.SlateGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Percent { get => (double)GetValue(PercentProperty); set => SetValue(PercentProperty, value); }
    public Brush Color { get => (Brush)GetValue(ColorProperty); set => SetValue(ColorProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        double size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 2) return;

        double thickness = size * 0.092;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        double radius = (size - thickness) / 2 - 1.5;
        if (radius <= 1) return;

        var accent = (Color as SolidColorBrush)?.Color ?? System.Windows.Media.Color.FromRgb(0x87, 0x96, 0xAC);

        // Smoked dark-glass interior with a gentle tint from the active quota tone.
        var glass = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.85),
            GradientOrigin = new Point(0.5, 0.85),
            RadiusX = 0.78,
            RadiusY = 0.85
        };
        glass.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x24, accent.R, accent.G, accent.B), 0.0));
        glass.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x10, accent.R, accent.G, accent.B), 0.48));
        glass.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x9C, 0x0A, 0x15, 0x2B), 1.0));
        glass.Freeze();
        dc.DrawEllipse(glass, null, center, radius, radius);

        // Background track ring for the consumed portion.
        var trackPen = new Pen((Brush)FindResource("Track"), thickness);
        trackPen.Freeze();
        dc.DrawEllipse(null, trackPen, center, radius, radius);

        if (Percent <= 0) return;

        // Subtle, refined neon halo along the remaining percentage arc.
        var glowBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x22, accent.R, accent.G, accent.B));
        glowBrush.Freeze();
        var glowPen = new Pen(glowBrush, thickness * 1.48) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        glowPen.Freeze();

        var mainPen = new Pen(Color, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        mainPen.Freeze();

        // Delicate glass sheen along the center of the arc.
        var sheenBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
        sheenBrush.Freeze();
        var sheenPen = new Pen(sheenBrush, Math.Max(0.9, thickness * 0.24)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        sheenPen.Freeze();

        if (Percent >= 100)
        {
            dc.DrawEllipse(null, glowPen, center, radius, radius);
            dc.DrawEllipse(null, mainPen, center, radius, radius);
            dc.DrawEllipse(null, sheenPen, center, radius, radius);
            return;
        }

        double angle = Math.PI * Percent / 50;
        var end = new Point(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle));
        var arc = new StreamGeometry();
        using (var c = arc.Open())
        {
            c.BeginFigure(new Point(center.X, center.Y - radius), false, false);
            c.ArcTo(end, new Size(radius, radius), 0, Percent > 50, SweepDirection.Clockwise, true, false);
        }
        arc.Freeze();

        dc.DrawGeometry(null, glowPen, arc);
        dc.DrawGeometry(null, mainPen, arc);
        dc.DrawGeometry(null, sheenPen, arc);
    }
}
