using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VibeCode.UI;

/// <summary>Three small robot heads: two above, one centered below. Uses the button's foreground in every theme.</summary>
public sealed class AgentSwarmGlyph : Control
{
    public AgentSwarmGlyph()
    {
        Width = 24;
        Height = 24;
        Focusable = false;
        IsHitTestVisible = false;
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var ink = Foreground;
        var pen = new Pen(ink, 1.1);
        void Robot(double x, double y)
        {
            drawing.DrawLine(pen, new Point(x + 4.5, y), new Point(x + 4.5, y + 2));
            drawing.DrawRoundedRectangle(null, pen, new Rect(x + 1, y + 2, 7, 6), 1.3, 1.3);
            drawing.DrawEllipse(ink, null, new Point(x + 3, y + 4.4), .6, .6);
            drawing.DrawEllipse(ink, null, new Point(x + 6, y + 4.4), .6, .6);
            drawing.DrawLine(pen, new Point(x + 3, y + 6.5), new Point(x + 6, y + 6.5));
            drawing.DrawLine(pen, new Point(x, y + 4), new Point(x, y + 6));
            drawing.DrawLine(pen, new Point(x + 9, y + 4), new Point(x + 9, y + 6));
        }
        Robot(1, 1);
        Robot(14, 1);
        Robot(7.5, 13);
    }
}
