using System.Windows;
using System.Windows.Media;

namespace Satellite.Controls;

internal static class SpaceInk
{
    public static readonly Brush Blue = Freeze(new SolidColorBrush(Color.FromRgb(0x02, 0x31, 0xCC)));
    public static readonly Brush Green = Freeze(new SolidColorBrush(Color.FromRgb(0xBA, 0xFC, 0x00)));
    public static readonly Brush White = Brushes.White;

    private static Brush Freeze(Brush b) { b.Freeze(); return b; }

    /// <summary>Four-point sparkle star with concave sides.</summary>
    public static Geometry Star(Point c, double r)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(c.X, c.Y - r), true, true);
            ctx.QuadraticBezierTo(c, new Point(c.X + r, c.Y), true, true);
            ctx.QuadraticBezierTo(c, new Point(c.X, c.Y + r), true, true);
            ctx.QuadraticBezierTo(c, new Point(c.X - r, c.Y), true, true);
            ctx.QuadraticBezierTo(c, new Point(c.X, c.Y - r), true, true);
        }
        g.Freeze();
        return g;
    }
}

/// <summary>
/// Page background: green orbit lines, sparkle stars and dots on white.
/// Positions are relative so it scales with the window.
/// </summary>
public sealed class SpaceBackground : FrameworkElement
{
    // (x, y, radius) as fractions of width/height; radius in px
    private static readonly (double X, double Y, double R)[] Stars =
    {
        (0.025, 0.40, 11), (0.93, 0.10, 16), (0.84, 0.46, 8), (0.52, 0.07, 7),
        (0.13, 0.62, 7), (0.96, 0.82, 12), (0.40, 0.93, 6), (0.70, 0.88, 9),
    };

    private static readonly (double X, double Y, double R)[] Dots =
    {
        (0.44, 0.04, 3), (0.62, 0.22, 2.5), (0.22, 0.42, 2.5), (0.76, 0.66, 3.5),
        (0.55, 0.80, 2.5), (0.90, 0.30, 2), (0.08, 0.86, 3),
    };

    public SpaceBackground()
    {
        IsHitTestVisible = false;
        SizeChanged += (_, _) => InvalidateVisual();
        Satellite.Infrastructure.ThemeManager.Changed += InvalidateVisual;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));

        var orbit = new Pen(SpaceInk.Green, 1.6);
        orbit.Freeze();
        var thin = new Pen(SpaceInk.Green, 1.1);
        thin.Freeze();

        // Big sweeping orbits, like the reference art. On the dark theme lime glares, so the lines are softer.
        dc.PushOpacity(Satellite.Infrastructure.ThemeManager.IsDark ? 0.45 : 1);
        Orbit(dc, new Point(w * 0.72, h * 0.30), w * 0.62, h * 0.20, -16, orbit);
        Orbit(dc, new Point(w * 0.30, h * 0.98), w * 0.70, h * 0.22, -8, orbit);
        Orbit(dc, new Point(w * 0.92, h * 0.18), w * 0.22, h * 0.07, 28, thin);
        dc.Pop();

        foreach (var s in Stars)
            dc.DrawGeometry(SpaceInk.Green, null, SpaceInk.Star(new Point(s.X * w, s.Y * h), s.R));

        foreach (var d in Dots)
            dc.DrawEllipse(SpaceInk.Green, null, new Point(d.X * w, d.Y * h), d.R, d.R);

        dc.Pop();
    }

    private static void Orbit(DrawingContext dc, Point c, double rx, double ry, double angle, Pen pen)
    {
        dc.PushTransform(new RotateTransform(angle, c.X, c.Y));
        dc.DrawEllipse(null, pen, c, rx, ry);
        dc.Pop();
    }
}

/// <summary>Blue cratered planet (moon) illustration.</summary>
public sealed class Planet : FrameworkElement
{
    private static readonly (double X, double Y, double R)[] Craters =
    {
        (0.30, 0.28, 0.10), (0.55, 0.20, 0.06), (0.70, 0.42, 0.12), (0.38, 0.55, 0.07),
        (0.22, 0.72, 0.09), (0.56, 0.74, 0.08), (0.80, 0.68, 0.05), (0.46, 0.38, 0.04),
    };

    public Planet() => IsHitTestVisible = false;

    protected override void OnRender(DrawingContext dc)
    {
        double size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0) return;
        var r = size / 2;
        var c = new Point(ActualWidth / 2, ActualHeight / 2);

        dc.DrawEllipse(SpaceInk.Blue, null, c, r, r);
        dc.PushClip(new EllipseGeometry(c, r, r));

        var rim = new Pen(SpaceInk.Blue, Math.Max(1.5, size * 0.012));
        foreach (var k in Craters)
        {
            var p = new Point(c.X - r + k.X * size, c.Y - r + k.Y * size);
            var cr = k.R * size;
            dc.DrawEllipse(SpaceInk.White, rim, p, cr, cr);
            dc.DrawEllipse(SpaceInk.Blue, null, new Point(p.X + cr * 0.18, p.Y + cr * 0.18), cr * 0.62, cr * 0.62);
        }

        // Light-side highlight
        var hl = new Pen(SpaceInk.White, Math.Max(2, size * 0.018)) { DashStyle = new DashStyle(new double[] { 1, 2.4 }, 0) };
        dc.DrawEllipse(null, hl, new Point(c.X - r * 0.08, c.Y - r * 0.08), r * 0.86, r * 0.86);
        dc.Pop();
    }
}
