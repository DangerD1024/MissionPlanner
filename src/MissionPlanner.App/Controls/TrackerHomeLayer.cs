using System.Globalization;
using Avalonia;
using Avalonia.Media;
using MissionPlanner.App.Core.Localization;
using MissionPlanner.App.Core.Services;

namespace MissionPlanner.App.Controls;

/// <summary>The antenna tracker's position (PLAN map menu > Tracker Home): a blue square labelled "Tracker Home" (DATA and PLAN).</summary>
public sealed class TrackerHomeLayer(TrackerHomeService home) : MapLayer
{
    private static readonly IBrush Fill = new SolidColorBrush(Color.Parse("#1f5fd1"));
    private static readonly IPen Outline = new Pen(Brushes.White, 2);
    private static readonly IPen Mast = new Pen(Brushes.White, 1.5);
    private static readonly IBrush LabelBack = new SolidColorBrush(Color.FromArgb(170, 16, 19, 23));

    public override void Render(DrawingContext ctx, MapViewport vp)
    {
        if (home.Current is not { } p)
            return;
        var at = vp.ToScreen(p.Lat, p.Lng);
        if (at.X < -40 || at.Y < -40 || at.X > vp.Size.Width + 200 || at.Y > vp.Size.Height + 40)
            return;

        ctx.DrawRectangle(Fill, Outline, new Rect(at.X - 7, at.Y - 7, 14, 14), 2, 2);
        // a little dish on a mast
        ctx.DrawLine(Mast, new Point(at.X, at.Y + 4), new Point(at.X, at.Y - 2));
        ctx.DrawLine(Mast, new Point(at.X - 4, at.Y - 4), new Point(at.X + 4, at.Y - 1));

        var text = new FormattedText(L.Tr("Tracker Home"), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 11.5,
            Brushes.White);
        var label = new Point(at.X + 13, at.Y - 8);
        ctx.DrawRectangle(LabelBack, null, new Rect(label.X - 3, label.Y - 1, text.Width + 6, text.Height + 2), 3, 3);
        ctx.DrawText(text, label);
    }
}
