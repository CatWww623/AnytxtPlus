using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AnytxtPlus.App;

internal sealed class IndexIcon : Decorator
{
    internal static readonly Geometry Drive = Parse("M2,9 L4,3 H12 L14,9 V13 H2 Z M2,9 H14 M10,11 H12");
    internal static readonly Geometry Folder = Parse("M1,5 V3 H6 L8,5 H15 V13 H1 Z");
    private static readonly Geometry File = Parse("M4,1 H10 L13,4 V15 H4 Z M10,1 V4 H13 M6,8 H11 M6,11 H11");
    public IndexIcon() : this(File) { }

    internal IndexIcon(Geometry icon)
    {
        Width = 16;
        Height = 16;
        Margin = new Thickness(0, 0, 7, 0);
        VerticalAlignment = VerticalAlignment.Center;
        var path = new Path { Data = icon, StrokeThickness = 1.25, StrokeLineJoin = PenLineJoin.Round };
        path.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
        Child = path;
    }

    private static Geometry Parse(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }
}
