using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using CuktechTray;

namespace CuktechTrayLinux;

/// <summary>四路功率曲线。点从 PowerHistory 读，不写盘。</summary>
internal sealed class ChartView : Control
{
    public string HistoryKey { get; set; } = "";
    public int WindowSeconds { get; set; } = 60;

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        if (size.Width < 8 || size.Height < 8) return;
        context.FillRectangle(Ui.Brush(Ui.Card), new Rect(size));

        var pts = PowerHistory.Snapshot(HistoryKey, WindowSeconds);
        const double padL = 8, padR = 8, padT = 10, padB = 8;
        double w = Math.Max(1, size.Width - padL - padR);
        double h = Math.Max(1, size.Height - padT - padB);

        double max = 20;
        foreach (var p in pts)
        {
            for (int i = 0; i < 4; i++)
            {
                double v = p.At(i);
                if (v > max) max = v;
            }
        }
        max = Math.Ceiling(max / 10) * 10;

        var grid = new Pen(Ui.Brush(Color.FromArgb(40, 232, 234, 237)), 1);
        for (int i = 1; i <= 3; i++)
        {
            double y = padT + h * i / 4;
            context.DrawLine(grid, new Point(padL, y), new Point(padL + w, y));
        }

        if (pts.Count < 2)
        {
            var hint = new FormattedText("还没有曲线", System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, new Typeface(Ui.Font), 13, Ui.Brush(Ui.Faint));
            context.DrawText(hint, new Point(padL + 8, padT + h / 2 - 8));
            return;
        }

        double t0 = pts[0].T;
        double t1 = pts[^1].T;
        double span = Math.Max(0.001, t1 - t0);
        for (int series = 0; series < 4; series++)
        {
            var pen = new Pen(Ui.Brush(Ui.PortColors[series]), 1.6);
            Point? prev = null;
            foreach (var p in pts)
            {
                double v = p.At(series);
                if (v < 0) { prev = null; continue; }
                double x = padL + (p.T - t0) / span * w;
                double y = padT + (1 - Math.Clamp(v / max, 0, 1)) * h;
                var cur = new Point(x, y);
                if (prev is Point a) context.DrawLine(pen, a, cur);
                prev = cur;
            }
        }
    }
}
