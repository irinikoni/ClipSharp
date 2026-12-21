using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PathShape = Avalonia.Controls.Shapes.Path;

namespace ClipSharp.Avalonia.Controls;

/// <summary>Zero-dependency vector icons matching the WebView2 ClipSharp UI.</summary>
public static class UiIcons
{
    public const string Crosshair = "M12,2 A10,10 0 1,1 11.99,2 M12,5 A7,7 0 1,0 12.01,5 M12,1 L12,7 M12,17 L12,23 M1,12 L7,12 M17,12 L23,12";
    public const string WinMin = "M1,6 L11,6";
    public const string WinMax = "M1.5,1.5 L10.5,1.5 L10.5,10.5 L1.5,10.5 Z";
    public const string WinClose = "M2,2 L10,10 M10,2 L2,10";
    public const string Download = "M12,3 L12,15 M7,10 L12,15 L17,10 M4,20 L20,20";

    public static Control Stroke(string data, string hex, double size = 14, double thickness = 1.6) => new PathShape
    {
        Data = Geometry.Parse(data),
        Stroke = new SolidColorBrush(Color.Parse(hex)),
        StrokeThickness = thickness,
        StrokeLineCap = PenLineCap.Round,
        StrokeJoin = PenLineJoin.Round,
        Stretch = Stretch.Uniform,
        Width = size,
        Height = size,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static Control Fill(string data, string hex, double size = 14) => new PathShape
    {
        Data = Geometry.Parse(data),
        Fill = new SolidColorBrush(Color.Parse(hex)),
        Stretch = Stretch.Uniform,
        Width = size,
        Height = size,
        VerticalAlignment = VerticalAlignment.Center,
    };
}
