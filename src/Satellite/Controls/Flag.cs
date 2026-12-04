using System.Windows;
using System.Windows.Media;

namespace Satellite.Controls;

/// <summary>A small 20×14 flag for a language code (en, pt, es), drawn like the website's flags.</summary>
public sealed class Flag : FrameworkElement
{
    public static readonly DependencyProperty CodeProperty = DependencyProperty.Register(
        nameof(Code), typeof(string), typeof(Flag),
        new FrameworkPropertyMetadata("en", FrameworkPropertyMetadataOptions.AffectsRender));

    public string Code { get => (string)GetValue(CodeProperty); set => SetValue(CodeProperty, value); }

    public Flag()
    {
        Width = 20;
        Height = 14;
        SnapsToDevicePixels = true;
    }

    private static Brush B(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;

    private static readonly Brush UsRed = Freeze(B("#b22234")), UsBlue = Freeze(B("#3c3b6e")),
        BrGreen = Freeze(B("#009c3b")), BrYellow = Freeze(B("#ffdf00")), BrBlue = Freeze(B("#002776")),
        EsRed = Freeze(B("#aa151b")), EsYellow = Freeze(B("#f1bf00")), Edge = Freeze(B("#14000000"));

    private static Brush Freeze(Brush b) { b.Freeze(); return b; }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        double sx = w / 20, sy = h / 14;
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h), 2 * sx, 2 * sy));
        dc.PushTransform(new ScaleTransform(sx, sy));

        switch (Code)
        {
            case "pt":
                dc.DrawRectangle(BrGreen, null, new Rect(0, 0, 20, 14));
                dc.DrawGeometry(BrYellow, null, Geometry.Parse("M10,1.6 L18,7 L10,12.4 L2,7 Z"));
                dc.DrawEllipse(BrBlue, null, new Point(10, 7), 3.1, 3.1);
                dc.DrawGeometry(null, new Pen(Brushes.White, 0.5), Geometry.Parse("M7.1,6.3 C9.1,5.8 11.1,6.1 12.9,7.2"));
                break;
            case "es":
                dc.DrawRectangle(EsRed, null, new Rect(0, 0, 20, 14));
                dc.DrawRectangle(EsYellow, null, new Rect(0, 3.5, 20, 7));
                break;
            default:
                dc.DrawRectangle(UsRed, null, new Rect(0, 0, 20, 14));
                foreach (var y in new[] { 1.6, 3.7, 5.9, 8.1, 10.3, 12.4 })
                    dc.DrawRectangle(Brushes.White, null, new Rect(0, y - 0.54, 20, 1.08));
                dc.DrawRectangle(UsBlue, null, new Rect(0, 0, 9, 7.5));
                break;
        }

        dc.Pop();
        dc.DrawRectangle(null, new Pen(Edge, 1), new Rect(0.5, 0.5, w - 1, h - 1));
        dc.Pop();
    }
}
