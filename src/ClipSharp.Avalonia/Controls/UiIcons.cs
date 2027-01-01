using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using PathShape = Avalonia.Controls.Shapes.Path;

namespace ClipSharp.Avalonia.Controls;

/// <summary>Zero-dependency vector icons matching ClipSharp's current brand mark and window controls.</summary>
public static class UiIcons
{
    public const string BrandRing = "M10,2 A8,8 0 1,1 9.99,2 Z";
    public const string BrandCross = "M10,0.8 L10,4.2 M10,15.8 L10,19.2 M0.8,10 L4.2,10 M15.8,10 L19.2,10";
    public const string BrandPlay = "M8.2,6.8 L13.8,10 L8.2,13.2 Z";

    public const string WinMin = "M1.5,6 L10.5,6";
    public const string WinMax = "M1.5,1.5 L10.5,1.5 L10.5,10.5 L1.5,10.5 Z";
    public const string WinRestore = "M3.5,3.5 L3.5,1.5 L10.5,1.5 L10.5,8.5 L8.5,8.5 M1.5,3.5 L8.5,3.5 L8.5,10.5 L1.5,10.5 Z";
    public const string WinClose = "M2,2 L10,10 M10,2 L2,10";
    public const string Check = "M2,6.5 L5,9.5 L10,3";

    public static Control BrandMark(double size = 22)
    {
        var canvas = new Canvas { Width = 20, Height = 20 };
        canvas.Children.Add(new PathShape
        {
            Data = Geometry.Parse(BrandRing),
            [!Shape.StrokeProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Accent"),
            StrokeThickness = 1.6,
            Opacity = 0.5,
        });
        canvas.Children.Add(new PathShape
        {
            Data = Geometry.Parse(BrandCross),
            [!Shape.StrokeProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Accent"),
            StrokeThickness = 1.6,
            StrokeLineCap = PenLineCap.Round,
        });
        canvas.Children.Add(new PathShape
        {
            Data = Geometry.Parse(BrandPlay),
            [!Shape.FillProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Accent"),
        });
        return new Viewbox { Width = size, Height = size, Child = canvas, VerticalAlignment = VerticalAlignment.Center };
    }

    public static Control StrokeDynamic(string data, string brushKey, double size = 12, double thickness = 1.2) => new PathShape
    {
        Data = Geometry.Parse(data),
        [!Shape.StrokeProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(brushKey),
        StrokeThickness = thickness,
        StrokeLineCap = PenLineCap.Round,
        StrokeJoin = PenLineJoin.Round,
        Stretch = Stretch.Uniform,
        Width = size,
        Height = size,
        VerticalAlignment = VerticalAlignment.Center,
    };
}
